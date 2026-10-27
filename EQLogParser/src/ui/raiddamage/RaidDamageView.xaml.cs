using log4net;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace EQLogParser
{
  /*
   * Raid Damage: several players' logs of the same fights, merged. Each source is parsed by the derive engine on a lane of its own
   * (RaidSourceLoader), the sources' fights are merged with FightMerger (offsets from FightOffsetDetector), and the merged fights and
   * merged heals feed the same three summary panes the main window has - each pane given a builder of its own, so nothing here touches
   * the main window's parse. See docs/RaidDamageParity.md for how the numbers compare with the pre-engine window.
   */
  public partial class RaidDamageView : UserControl, IDocumentContent
  {
    private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()?.DeclaringType);

    private readonly ObservableCollection<RaidDamageSource> _sources = [];
    private readonly ObservableCollection<MergedFightRow> _fights = [];

    // The builders the three embedded panes read, and the lane they bind while building: a registry holding what every source (and the
    // live session) knows about classes and pets, so the Class column and the pet roll-ups work the way they do on the main tabs.
    private readonly DamageStatsBuilder _damageBuilder = new();
    private readonly TankingStatsBuilder _tankingBuilder = new();
    private readonly HealingStatsBuilder _healingBuilder = new();
    private readonly ParseLane _displayLane = new()
    {
      Isolated = true,
      Registry = PlayerRegistry.CreateIsolated(),
      Records = RecordsStore.CreateIsolated(),
      CastTracker = new SpellCastTracker(),
      Adps = new AdpsTracker()
    };

    // One build at a time; a selection change that arrives while one runs supersedes everything queued behind it.
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    private int _buildGeneration;

    // The last build that threw (the log has it too); tests read it, since a build runs off the UI thread.
    internal Exception LastBuildError { get; private set; }

    private readonly DamageSummary _damageSummary;
    private readonly TankingSummary _tankingSummary;
    private readonly HealingSummary _healingSummary;

    public RaidDamageView()
    {
      InitializeComponent();
      sourcesGrid.ItemsSource = _sources;
      fightsGrid.ItemsSource = _fights;

      _damageBuilder.DisplayLane = _displayLane;
      _tankingBuilder.DisplayLane = _displayLane;
      _healingBuilder.DisplayLane = _displayLane;

      _damageSummary = new DamageSummary(_damageBuilder, EmbeddedSummaryHost.Instance, "RaidDamageSummaryColumns");
      summaryHost.Content = _damageSummary;

      _tankingSummary = new TankingSummary(_tankingBuilder, _healingBuilder, EmbeddedSummaryHost.Instance, "RaidDamageTankingSummaryColumns");
      tankingHost.Content = _tankingSummary;

      // The cross-healer comparison is the reason multi-log healing matters: the merged view attributes each healer's output to
      // themselves in a way no single healer's log can.
      _healingSummary = new HealingSummary(_healingBuilder, EmbeddedSummaryHost.Instance, "RaidDamageHealingSummaryColumns");
      healingHost.Content = _healingSummary;

      UpdateFooterStatus();
      RebuildMergedFights();
    }

    // The DockingManager calls this when the tab is closed; forwarding tears down each embedded pane's subscriptions.
    public void HideContent()
    {
      Interlocked.Increment(ref _buildGeneration);
      _damageSummary?.HideContent();
      _tankingSummary?.HideContent();
      _healingSummary?.HideContent();
    }

    // Tab selection itself doesn't trigger a rebuild - all three builders are populated together on every fight-selection change, so
    // switching tabs is instant.
    private void RaidViewTabChanged(object sender, SelectionChangedEventArgs e) { }

    private async void AddSourceClick(object sender, RoutedEventArgs e)
    {
      var dialog = new OpenFileDialog
      {
        Filter = "EQ Log or Zip (eqlog_*.txt;*.zip)|eqlog_*.txt;*.zip|Text files (*.txt)|*.txt|Zip files (*.zip)|*.zip|All files (*.*)|*.*",
        Title = "Add Log Source"
      };

      if (dialog.ShowDialog() != true)
      {
        return;
      }

      var filePath = dialog.FileName;
      if (string.Equals(Path.GetExtension(filePath), ".zip", StringComparison.OrdinalIgnoreCase))
      {
        await AddZipSource(filePath);
        return;
      }

      await AddLogFileAsync(filePath);
    }

    // Preserve ReadWrite|Delete sharing -- the live EQ client may still be writing this file if the user copied it out from an active
    // session folder.
    internal Task AddLogFileAsync(string filePath)
    {
      long length = 0;
      try
      {
        length = new FileInfo(filePath).Length;
      }
      catch (IOException)
      {
        // the open reports the real problem
      }

      return AddLogEntry(filePath, filePath,
        () => new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), length,
        warnOnDuplicate: true);
    }

    // For tests: the merged fights grid and the three embedded panes.
    internal IReadOnlyList<MergedFightRow> MergedFights => _fights;
    internal IReadOnlyList<RaidDamageSource> Sources => _sources;
    internal void SelectAllMergedFights() => fightsGrid.SelectAll();
    internal void SelectTab(int index) => raidTabs.SelectedIndex = index;
    internal void RefreshSummaries() => UpdatePerPlayerSummary();
    internal DamageSummary DamagePane => _damageSummary;
    internal TankingSummary TankingPane => _tankingSummary;
    internal HealingSummary HealingPane => _healingSummary;

    // A zip may bundle logs from several players (or several session clips from one player) into a single upload. Each entry takes the
    // same create-or-append path a plain .txt pick would.
    private async Task AddZipSource(string zipPath)
    {
      // Buffer each entry up front, while the archive is open, rather than keeping a ZipArchive/file handle alive across the awaited
      // parse. Raid logs are plain text -- even a full night per player is a few MB, so buffering the whole zip is cheap.
      var buffered = new List<(string EntryName, byte[] Bytes)>();
      try
      {
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries.Where(e => e.Length > 0))
        {
          using var entryStream = entry.Open();
          using var ms = new MemoryStream();
          entryStream.CopyTo(ms);
          buffered.Add((entry.FullName, ms.ToArray()));
        }
      }
      catch (Exception ex)
      {
        new MessageWindow($"Failed to open zip {Path.GetFileName(zipPath)}:\n{ex.Message}", "Raid Damage").ShowDialog();
        return;
      }

      // Different players' logs parse side by side (each on its own lane); one player's clips go in order, since each appends to the
      // same source. Continuations all run back on the UI thread.
      var perPlayer = buffered.GroupBy(b => FightMerger.TryParsePlayerNameFromLogFile(b.EntryName) ?? string.Empty);
      await Task.WhenAll(perPlayer.Select(async group =>
      {
        foreach (var (entryName, bytes) in group)
        {
          await AddLogEntry($"{zipPath}::{entryName}", entryName, () => new MemoryStream(bytes, writable: false), bytes.Length);
        }
      }));
    }

    // Shared create-or-append path for one log's worth of content -- used for both a plain file pick and each entry inside a zip.
    // `identifier` is what dedup/FilePaths tracks against (a real path for a plain file, "zip::entry" for a zip member); `displayName`
    // is what the player-name regex and status/error text see.
    private async Task AddLogEntry(string identifier, string displayName, Func<Stream> openStream, long length, bool warnOnDuplicate = false)
    {
      var sourcePlayer = FightMerger.TryParsePlayerNameFromLogFile(displayName);
      if (string.IsNullOrEmpty(sourcePlayer))
      {
        new MessageWindow(
          $"Could not extract a source player name from the filename.\n\nExpected format: eqlog_PlayerName_server.txt\n\nFile: {Path.GetFileName(displayName)}",
          "Raid Damage").ShowDialog();
        return;
      }

      // Block the exact same identifier under any source -- that's always a double-load. Only the single-file pick warns; re-adding a
      // zip whose entries were already loaded (or a zip with a duplicate internal name) skips quietly rather than popping one dialog
      // per entry.
      if (_sources.Any(s => s.FilePaths.Any(p => string.Equals(p, identifier, StringComparison.OrdinalIgnoreCase))))
      {
        if (warnOnDuplicate)
        {
          new MessageWindow($"This file is already loaded:\n{Path.GetFileName(displayName)}", "Raid Damage").ShowDialog();
        }
        return;
      }

      // Another file for this same player is already loaded: append to that source so it reads as one observer. Users splitting one
      // player's raid night across per-fight clips (or a zip mixing players) need this. The source is parsed again with all of its
      // files, in the order they were added - a parse is one pass over a stream of lines, so a second file cannot be bolted on after.
      var source = _sources.FirstOrDefault(s => string.Equals(s.SourcePlayer, sourcePlayer, StringComparison.Ordinal));
      var appending = source != null;
      if (!appending)
      {
        source = new RaidDamageSource { FilePath = identifier, SourcePlayer = sourcePlayer, IsSelected = true };
        _sources.Add(source);
      }

      source.FilePaths.Add(identifier);
      source.Openers.Add((openStream, length));
      var version = ++source.LoadVersion;
      source.StatusText = appending ? $"(parsing {Path.GetFileName(displayName)}...)" : "(parsing...)";
      UpdateFooterStatus();

      try
      {
        var openers = source.Openers.ToList();
        var loaded = await Task.Run(() => RaidSourceLoader.Load(sourcePlayer, openers.Select(o => o.Open), openers.Sum(o => o.Length)));

        // A later add for this player (or a removal) overtook this load; its result is the one that counts.
        if (version != source.LoadVersion || source.Removed)
        {
          return;
        }

        source.SetData(loaded);
        source.StatusText = FormatSourceStatus(source);
      }
      catch (Exception ex)
      {
        Log.Error($"Raid Damage: parsing {displayName} failed", ex);
        if (version != source.LoadVersion || source.Removed)
        {
          return;
        }

        source.StatusText = appending ? "(append failed)" : "(parse failed)";
        new MessageWindow($"Failed to parse {Path.GetFileName(displayName)}:\n{ex.Message}", "Raid Damage").ShowDialog();
        return;
      }

      // Auto-detect offsets once there are two or more sources with fights, on every add, so a newly loaded log gets aligned against
      // the existing anchor without the user having to think about it. An explicit Detect click is always available after an override.
      if (_sources.Count(s => s.Fights.Count > 0) >= 2)
      {
        ApplyDetectedOffsets();
      }

      RebuildMergedFights();
      UpdateFooterStatus();
    }

    private void ApplyDetectedOffsets()
    {
      var ready = _sources.Where(s => s.Fights.Count > 0).ToList();
      if (ready.Count < 2)
      {
        return;
      }

      var detected = FightOffsetDetector.DetectAll(ready.Select(s => (s.SourcePlayer, (IList<Fight>)s.Fights)));
      foreach (var s in ready)
      {
        if (detected.TryGetValue(s.SourcePlayer, out var offset))
        {
          s.TimeOffsetSeconds = offset;
        }
      }
    }

    private void DetectOffsetsClick(object sender, RoutedEventArgs e)
    {
      ApplyDetectedOffsets();
      RebuildMergedFights();
    }

    private void SetOffsetMenuClick(object sender, RoutedEventArgs e)
    {
      var source = ResolveSourceFromMenu(sender);
      if (source == null)
      {
        return;
      }

      var dialog = new RaidOffsetDialog(source.SourcePlayer, source.TimeOffsetSeconds);
      dialog.ShowDialog();
      if (!dialog.IsOkClicked)
      {
        return;
      }

      source.TimeOffsetSeconds = dialog.OffsetSeconds;
      RebuildMergedFights();
    }

    private void ResetOffsetMenuClick(object sender, RoutedEventArgs e)
    {
      var source = ResolveSourceFromMenu(sender);
      if (source == null)
      {
        return;
      }

      source.TimeOffsetSeconds = 0;
      RebuildMergedFights();
    }

    // Context menu items live inside the row's cell template, so DataContext walks up to the RaidDamageSource for the row the user
    // right-clicked.
    private static RaidDamageSource ResolveSourceFromMenu(object sender) =>
      sender is FrameworkElement { DataContext: RaidDamageSource rds } ? rds : null;

    private static string FormatSourceStatus(RaidDamageSource source)
    {
      var fightAndDmg = $"{source.FightCount} fights, {FormatDamage(source.TotalDamage)}";
      return source.FilePaths.Count > 1
        ? $"({source.FilePaths.Count} files: {fightAndDmg})"
        : $"({fightAndDmg})";
    }

    private void RemoveSourceClick(object sender, RoutedEventArgs e)
    {
      var selected = sourcesGrid.SelectedItems?.Cast<RaidDamageSource>().ToList();
      if (selected == null || selected.Count == 0)
      {
        return;
      }

      foreach (var source in selected)
      {
        source.Removed = true;
        _sources.Remove(source);
      }

      RebuildMergedFights();
      UpdateFooterStatus();
    }

    private void SourcesSelectionChanged(object sender, Syncfusion.UI.Xaml.Grid.GridSelectionChangedEventArgs e)
    {
      removeSourceButton.IsEnabled = sourcesGrid.SelectedItems is { Count: > 0 };
    }

    private void SourceCheckboxClick(object sender, RoutedEventArgs e)
    {
      Dispatcher.BeginInvoke(() =>
      {
        RebuildMergedFights();
        UpdateFooterStatus();
      });
    }

    private void FightsSelectionChanged(object sender, Syncfusion.UI.Xaml.Grid.GridSelectionChangedEventArgs e)
    {
      UpdatePerPlayerSummary();
    }

    // Runs the merger and repopulates the middle fights grid. Also refreshes the right pane (with no fights selected the panes show
    // their "No NPCs" state).
    private void RebuildMergedFights()
    {
      _fights.Clear();

      var selectedSources = _sources.Where(s => s.IsSelected && s.Fights.Count > 0).ToList();
      if (selectedSources.Count == 0)
      {
        fightsTitle.Text = _sources.Count == 0
          ? "Merged Fights — No Sources Loaded"
          : "Merged Fights — No Sources Selected";
        UpdatePerPlayerSummary();
        return;
      }

      var fightSources = selectedSources
        .Select(s => new FightSource
        {
          SourcePlayer = s.SourcePlayer,
          Fights = s.Fights,
          TimeOffsetSeconds = s.TimeOffsetSeconds
        })
        .ToList();
      var merged = FightMerger.MergeFromSources(fightSources);

      // Match the Fight List's default (Tanking unchecked): only fights with at least one player-damage hit. Otherwise pure-tanking
      // encounters (NPCs hit you, you didn't hit back) inflate the count and don't contribute to a DPS merge anyway.
      foreach (var f in merged.Where(f => f.DamageHits > 0).OrderByDescending(f => f.BeginTime))
      {
        _fights.Add(new MergedFightRow(f));
      }

      fightsTitle.Text = $"Merged Fights — {_fights.Count} ({selectedSources.Count} source{(selectedSources.Count == 1 ? "" : "s")})";
      UpdatePerPlayerSummary();
    }

    // Called whenever fight selection changes, or after a merger rebuild. With nothing selected each pane is driven to its "No NPCs"
    // state by an empty build.
    private void UpdatePerPlayerSummary()
    {
      var selectedFights = fightsGrid.SelectedItems?.Cast<MergedFightRow>().Select(r => r.Fight).ToList() ?? [];
      var contributing = _sources.Where(s => s.IsSelected && s.Fights.Count > 0)
        .Select(s => (s.Data, s.TimeOffsetSeconds)).ToList();
      var generation = Interlocked.Increment(ref _buildGeneration);

      if (selectedFights.Count == 0)
      {
        mergeStatus.Text = "";
        // An empty selection still carries an (empty) range set: the healing builder reads it before it decides there is nothing to do.
        GenerateStatsOptions Empty() => new() { Source = "raid damage (no selection)", AllRanges = new TimeRange(), Heals = [] };
        _ = RunBuildsAsync(generation, () => (Empty(), Empty(), Empty()));
        return;
      }

      // Assign unique Ids so the builders can rank/group fights. Merged Fight objects start with Id=0, which collides in the stats
      // computation.
      var id = 1;
      foreach (var f in selectedFights)
      {
        f.Id = id++;
      }

      var ranges = new TimeRange();
      foreach (var f in selectedFights)
      {
        if (!double.IsNaN(f.BeginDamageTime) && !double.IsNaN(f.LastDamageTime))
        {
          ranges.Add(new TimeSegment(f.BeginDamageTime, f.LastDamageTime));
        }
      }

      // Class and pet knowledge for the Class column and the pet roll-ups: the live session first, then each source. Pet and roster rows are
      // overwritten by the later source; a class history is replaced only by a longer one (PlayerRegistry.MergeFrom).
      var display = _displayLane.Registry;
      display.MergeFrom(PlayerRegistry.Instance);
      foreach (var (data, _) in contributing)
      {
        display.MergeFrom(data.Registry);
      }

      mergeStatus.Text = $"{selectedFights.Count} fight{(selectedFights.Count == 1 ? "" : "s")} selected";

      // Each builder mutates the options it is given, so each gets its own. Heal records do not ride on the merged fights: they are
      // unioned across the sources (offset-aligned, deduped by RaidHealMerger) and handed to the healing builder directly.
      _ = RunBuildsAsync(generation, () =>
      {
        GenerateStatsOptions Make(string source)
        {
          var o = new GenerateStatsOptions { Source = source, AllRanges = ranges };
          o.Npcs.AddRange(selectedFights);
          return o;
        }

        var healing = Make("raid damage (healing)");
        healing.Heals = [.. RaidHealMerger.Merge(contributing.Select(c => ((IEnumerable<(double, HealRecord)>)c.Data.Heals, c.TimeOffsetSeconds)))
          .OrderBy(h => h.Time)];
        return (Make("raid damage (damage)"), Make("raid damage (tanking)"), healing);
      });
    }

    private async Task RunBuildsAsync(int generation, Func<(GenerateStatsOptions Damage, GenerateStatsOptions Tanking, GenerateStatsOptions Healing)> options)
    {
      try
      {
        await _buildGate.WaitAsync();
        try
        {
          if (generation != Volatile.Read(ref _buildGeneration))
          {
            return;
          }

          await Task.Run(() =>
          {
            var (damage, tanking, healing) = options();
            Task.WaitAll(
              Task.Run(() => _damageBuilder.BuildTotalStats(damage)),
              Task.Run(() => _tankingBuilder.BuildTotalStats(tanking)),
              Task.Run(() => _healingBuilder.BuildTotalStats(healing)));
          });
        }
        finally
        {
          _buildGate.Release();
        }
      }
      catch (Exception ex)
      {
        Log.Error("Raid Damage: building the summaries failed", ex);
        LastBuildError = ex;
      }
    }

    private void UpdateFooterStatus()
    {
      var selectedCount = _sources.Count(s => s.IsSelected);
      sourcesStatus.Text = _sources.Count == 0
        ? "No sources. Click Add to load an exported log."
        : $"{_sources.Count} source{(_sources.Count == 1 ? "" : "s")} • {selectedCount} selected";

      detectOffsetsButton.IsEnabled = _sources.Count(s => s.Fights.Count > 0) >= 2;
    }

    private static string FormatDamage(long damage)
    {
      if (damage >= 1_000_000_000) return $"{damage / 1_000_000_000.0:F2}B";
      if (damage >= 1_000_000) return $"{damage / 1_000_000.0:F2}M";
      if (damage >= 1_000) return $"{damage / 1_000.0:F1}K";
      return damage.ToString();
    }
  }

  internal class MergedFightRow(Fight fight)
  {
    public Fight Fight { get; } = fight;
    public string BeginTimeString => Fight.BeginTimeString;
    public string Name => Fight.Name;
    public long Damage => Fight.DamageTotal;

    public string DamageString
    {
      get
      {
        var d = Damage;
        if (d >= 1_000_000_000) return $"{d / 1_000_000_000.0:F2}B";
        if (d >= 1_000_000) return $"{d / 1_000_000.0:F2}M";
        if (d >= 1_000) return $"{d / 1_000.0:F1}K";
        return d.ToString();
      }
    }

    public string DurationString
    {
      get
      {
        if (double.IsNaN(Fight.BeginDamageTime) || double.IsNaN(Fight.LastDamageTime)) return "";
        var s = (int)Math.Round(Fight.LastDamageTime - Fight.BeginDamageTime);
        if (s < 0) s = 0;
        if (s >= 60) return $"{s / 60}m {s % 60}s";
        return $"{s}s";
      }
    }
  }

  internal class RaidDamageSource : INotifyPropertyChanged
  {
    // The first log file added for this player. Additional files appended via Add land in FilePaths but keep this as the primary path.
    public string FilePath { get; set; }
    public string SourcePlayer { get; set; }

    // What the engine made of this player's files; null until the first parse finishes.
    public RaidSource Data { get; private set; }
    public List<Fight> Fights => Data?.Fights ?? [];

    // All log files contributing to this source (>=1), as re-openable streams in the order they were added. One player may provide
    // several partial logs (e.g. per-fight clips) that are parsed together so the merger sees them as one observer.
    public List<string> FilePaths { get; } = [];
    public List<(Func<Stream> Open, long Length)> Openers { get; } = [];

    // Bumped by every add for this player: only the newest parse's result is applied. Removed marks a source taken off the list while
    // a parse of it was still running.
    public int LoadVersion { get; set; }
    public bool Removed { get; set; }

    private bool _isSelected;
    public bool IsSelected
    {
      get => _isSelected;
      set { _isSelected = value; OnPropertyChanged(); }
    }

    private string _statusText = "";
    public string StatusText
    {
      get => _statusText;
      set { _statusText = value; OnPropertyChanged(); }
    }

    // Subtracted from this source's timestamps to align with the merged frame. Set by FightOffsetDetector after parsing or manually by
    // the user via the "Set time offset..." menu.
    private double _timeOffsetSeconds;
    public double TimeOffsetSeconds
    {
      get => _timeOffsetSeconds;
      set
      {
        if (Math.Abs(_timeOffsetSeconds - value) < 0.5) return;
        _timeOffsetSeconds = value;
        OnPropertyChanged();
        OnPropertyChanged(nameof(OffsetDisplay));
      }
    }

    // Compact display for the source row. Empty for zero offset (the common case -- the anchor source and any aligned-clock sources).
    // Examples: "+1h", "-30m", "+1h 30m".
    public string OffsetDisplay
    {
      get
      {
        var seconds = (long)Math.Round(_timeOffsetSeconds);
        if (seconds == 0) return "";

        var sign = seconds < 0 ? "-" : "+";
        var abs = Math.Abs(seconds);
        var hours = abs / 3600;
        var minutes = abs % 3600 / 60;

        if (hours > 0 && minutes > 0) return $"{sign}{hours}h {minutes}m";
        if (hours > 0) return $"{sign}{hours}h";
        return $"{sign}{minutes}m";
      }
    }

    public int FightCount => Fights.Count;
    public long TotalDamage => Fights.Sum(f => f.DamageTotal);

    internal void SetData(RaidSource data)
    {
      Data = data;
      OnPropertyChanged(nameof(FightCount));
      OnPropertyChanged(nameof(TotalDamage));
    }

    public event PropertyChangedEventHandler PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string name = null)
    {
      PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
  }
}
