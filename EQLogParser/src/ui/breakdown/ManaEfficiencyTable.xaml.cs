using Syncfusion.UI.Xaml.Grid;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace EQLogParser
{
  // Per-spell damage-per-mana / healing-per-mana for a single player, scoped to the
  // active fight selection (mirrors HotEffectivenessTable's CurrentGroups pattern).
  // Cast counts come from SpellCountBuilder — the same source the Spell Counts window
  // uses — scoped by raidStats' time segments rather than by ActionGroup, so it covers
  // the same selection as the damage/heal totals without needing its own tracking.
  //
  // Rows arrive pre-sorted from ManaEfficiencyAggregator (best per-mana first,
  // unknown/excluded last); AllowSorting lets the user re-sort by any column.
  public partial class ManaEfficiencyTable : UserControl
  {
    private PlayerStats _playerStats;
    private List<List<ActionGroup>> _groups;
    private PlayerStats _raidStats;
    private bool _isHealing;

    public ManaEfficiencyTable()
    {
      InitializeComponent();
      SyncFusionUtil.ConfigureFrozenCellAnimations(dataGrid);
      BuildColumns();
    }

    private void BuildColumns()
    {
      dataGrid.Columns.Add(new GridTemplateColumn
      {
        MappingName = "SpellName",
        HeaderText = "Spell",
        ColumnSizer = GridLengthUnitType.Star,
        CellTemplate = SpellNameTemplate()
      });

      var kindLower = _isHealing ? "healing" : "damage";
      AddNumeric("SharePercent", "% of " + (_isHealing ? "Heal" : "Dmg"),
        "This spell's share of the player's total " + kindLower + " in the selection.", 1);
      AddNumeric("TotalAmount", _isHealing ? "Healing" : "Damage",
        "Total " + kindLower + " from this spell across the active fight selection.", 0);
      AddNumeric("HitCount", "Ticks",
        "Number of individual " + kindLower + " records (DoT/HoT ticks or hits) summed into the total.", 0);
      AddNumeric("CastCount", "Casts",
        "Begin-casting lines observed for this spell in the selection. Blank when none were seen (procs, AA, item clicks).", 0);
      AddNumeric("ManaCost", "Mana / Cast",
        "Spellbook mana cost per cast. Blank for procs, AA, item clicks, spells missing from spells.txt, or excluded spells.", 0);
      AddNumeric("TotalManaSpent", "Mana Spent", "Casts x Mana / Cast.", 0);
      AddNumeric("PerCast", (_isHealing ? "Heal" : "Dmg") + " / Cast", "Total / Casts.", 1);
      AddNumeric("PerMana", (_isHealing ? "Heal" : "Dmg") + " / Mana",
        "Total / Mana Spent — the headline efficiency number. Blank when mana or casts are unknown.", 2);
    }

    private static DataTemplate SpellNameTemplate()
    {
      var tb = new FrameworkElementFactory(typeof(TextBlock));
      tb.SetBinding(TextBlock.TextProperty, new Binding("SpellName"));
      tb.SetBinding(TextBlock.ToolTipProperty, new Binding("ComponentsLabel"));
      tb.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
      tb.SetBinding(TextBlock.OpacityProperty, new Binding("Excluded")
      {
        Converter = ExcludedOpacityConverter.Instance
      });
      return new DataTemplate { VisualTree = tb };
    }

    private void AddNumeric(string mapping, string header, string tooltip, int decimalDigits)
    {
      var tb = new FrameworkElementFactory(typeof(TextBlock));
      tb.SetValue(TextBlock.TextProperty, header);
      tb.SetValue(TextBlock.ToolTipProperty, tooltip);
      tb.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);

      dataGrid.Columns.Add(new GridNumericColumn
      {
        MappingName = mapping,
        HeaderText = header,
        TextAlignment = TextAlignment.Right,
        NumberDecimalDigits = decimalDigits,
        NumberGroupSizes = [3],
        HeaderTemplate = new DataTemplate { VisualTree = tb }
      });
    }

    // isHealing selects HealRecord vs DamageRecord from the ActionGroup stream and
    // drives the title/caster-selector; the aggregation and columns are identical
    // either way since both record types share HitRecord's Total/SubType.
    internal void Init(PlayerStats playerStats, List<List<ActionGroup>> groups, PlayerStats raidStats, bool isHealing)
    {
      if (playerStats == null) return;

      // Rebuild columns the first time the kind is known (constructor runs before Init).
      if (dataGrid.Columns.Count == 0 || _isHealing != isHealing)
      {
        _isHealing = isHealing;
        dataGrid.Columns.Clear();
        BuildColumns();
      }

      _playerStats = playerStats;
      _groups = groups;
      _raidStats = raidStats;
      _isHealing = isHealing;

      Rebuild();
    }

    private void Rebuild()
    {
      if (_playerStats == null) return;

      var kind = _isHealing ? "Healing" : "Damage";
      titleLabel.Content = $"Mana Efficiency ({kind}) — {_playerStats.Name}";

      var playerName = _playerStats.OrigName ?? _playerStats.Name;
      var dataStore = EQDataStore.Instance;

      IEnumerable<HitRecord> records = _isHealing
        ? (_groups ?? []).SelectMany(fight => fight ?? []).SelectMany(ag => ag?.Actions ?? Enumerable.Empty<IAction>()).OfType<HealRecord>()
        : (_groups ?? []).SelectMany(fight => fight ?? []).SelectMany(ag => ag?.Actions ?? Enumerable.Empty<IAction>()).OfType<DamageRecord>();

      IReadOnlyDictionary<string, uint> castCounts = null;
      if (_raidStats != null)
      {
        var spellCounts = SpellCountBuilder.GetSpellCounts([playerName], _raidStats);
        spellCounts.PlayerCastCounts.TryGetValue(playerName, out var counts);
        castCounts = counts;
      }

      Func<HitRecord, string> casterSelector = _isHealing
        ? r => ((HealRecord)r).Healer
        : r => ((DamageRecord)r).Attacker;

      var result = ManaEfficiencyAggregator.Aggregate(records, casterSelector, playerName, castCounts,
        dataStore, _playerStats.Total, ManaEfficiencyExclusions.Get());

      dataGrid.ItemsSource = result.Rows.Select(r => new ManaEfficiencyRowView(r)).ToList();
      summaryText.Text = BuildSummary(result);
    }

    private string BuildSummary(ManaEfficiencyResult result)
    {
      var verb = _isHealing ? "heal" : "dmg";
      if (result.OverallPerMana is not { } perMana || result.TotalManaSpent <= 0)
      {
        return "No spells with a known mana cost in this selection.";
      }

      var covered = result.PlayerTotalAmount > 0
        ? $" · covers {result.Coverage:P0} of {_playerStats.Name}'s {Format(result.PlayerTotalAmount)} {(_isHealing ? "healing" : "damage")}"
        : "";
      return $"Overall: {perMana:N1} {verb}/mana · {Format(result.TotalManaSpent)} mana → {Format(result.CoveredAmount)} {verb}{covered}";
    }

    private static string Format(long value) => value switch
    {
      >= 1_000_000 => (value / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "M",
      >= 10_000 => (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "K",
      _ => value.ToString("N0", CultureInfo.InvariantCulture)
    };

    private void ContextMenuOpened(object sender, RoutedEventArgs e)
    {
      var row = dataGrid.SelectedItem as ManaEfficiencyRowView;
      menuItemToggleExclude.IsEnabled = row != null;
      menuItemToggleExclude.Header = row is { Excluded: true }
        ? "Include in Mana Efficiency"
        : "Exclude from Mana Efficiency";
    }

    private void ToggleExcludeClick(object sender, RoutedEventArgs e)
    {
      if (dataGrid.SelectedItem is not ManaEfficiencyRowView row || string.IsNullOrEmpty(row.SpellName)) return;
      ManaEfficiencyExclusions.Toggle(row.SpellName);
      Rebuild();
    }
  }

  // View wrapper: exposes the aggregator row for grid binding plus a components
  // tooltip label. Kept separate so ManaEfficiencyRow stays a pure data record.
  internal sealed class ManaEfficiencyRowView
  {
    private readonly ManaEfficiencyRow _row;

    public ManaEfficiencyRowView(ManaEfficiencyRow row)
    {
      _row = row;
      ComponentsLabel = row.Components.Count > 0
        ? "Combines: " + string.Join(" + ", row.Components)
        : null;
    }

    public string SpellName => _row.SpellName;
    public long TotalAmount => _row.TotalAmount;
    public int HitCount => _row.HitCount;
    public double SharePercent => _row.ShareOfTotal * 100.0;
    public int? CastCount => _row.CastCount;
    public int? ManaCost => _row.ManaCost;
    public long? TotalManaSpent => _row.TotalManaSpent;
    public double? PerCast => _row.PerCast;
    public double? PerMana => _row.PerMana;
    public bool Excluded => _row.Excluded;
    public string ComponentsLabel { get; }
  }

  internal sealed class ExcludedOpacityConverter : IValueConverter
  {
    public static readonly ExcludedOpacityConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
      value is true ? 0.5 : 1.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
      throw new NotSupportedException();
  }
}
