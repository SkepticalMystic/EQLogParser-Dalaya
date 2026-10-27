using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace EQLogParser.Wpf.Test
{
  /*
   * The Raid Damage window end to end, hosted for real: the view in a Window, the sources added the way the Add button adds them
   * (including a player whose night is split across several files), the merged fights selected, and the three embedded panes read back.
   * It proves the wiring the engine tests cannot: the panes paint from builders of their own while the main window's engine is not
   * running (SummaryTable's session guard), every pane gets its numbers, and a pane on a tab that was never shown paints when shown.
   *
   * Reads the raid logs a developer keeps under F:\Dalaya\Logs\RaidLogs (the same ones the Baseline tests were captured from); with
   * them absent the test reports Inconclusive, like the Baseline tests do.
   */
  [TestClass]
  public class RaidDamageViewTest
  {
    private const string LogFolder = @"F:\Dalaya\Logs\RaidLogs\Raid Night - 7-20";

    [TestMethod]
    public void RealRaidLogs_PopulateAllThreePanes()
    {
      if (!Directory.Exists(LogFolder))
      {
        Assert.Inconclusive($"raid logs not found at {LogFolder}");
      }

      var files = Directory.GetFiles(LogFolder, "eqlog_*.txt").OrderBy(f => f, StringComparer.Ordinal).ToList();
      Assert.IsTrue(files.Count >= 2, "need at least two raid logs");

      Sta.Run(() =>
      {
        Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
        CombatRecordLookup.ClassLabelByEnumName = name => Resource.ResourceManager.GetString(name, System.Globalization.CultureInfo.InvariantCulture);
        EQDataStore.Instance = new EQDataStore();
        EnsureAppResources();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        var view = new RaidDamageView();
        var window = new Window { Content = view, Width = 1600, Height = 900, ShowInTaskbar = false };
        window.Show();

        // All files at once, the way a zip import starts them: different players parse side by side, one player's files in order.
        var loads = files.Select(view.AddLogFileAsync).ToList();
        PumpUntil(() => loads.All(t => t.IsCompleted), 50_000, "adding the logs");
        loads.ForEach(t => t.GetAwaiter().GetResult());

        var players = files.Select(f => FightMerger.TryParsePlayerNameFromLogFile(f)).Distinct().ToList();
        Assert.AreEqual(players.Count, view.Sources.Count, "one source per player, however many files");
        foreach (var source in view.Sources)
        {
          Assert.IsNotNull(source.Data, $"{source.SourcePlayer} parsed");
          Assert.IsTrue(source.Fights.Count > 0, $"{source.SourcePlayer} has fights");
          Assert.AreEqual(files.Count(f => FightMerger.TryParsePlayerNameFromLogFile(f) == source.SourcePlayer), source.FilePaths.Count);
        }

        Assert.IsTrue(view.MergedFights.Count > 0, "merged fights listed");
        view.SelectAllMergedFights();
        view.RefreshSummaries();   // an unrendered grid does not raise SelectionChanged for SelectAll; the handler is this call

        // The Damage tab is the one showing, so it has subscribed and paints at once - from a builder of its own, while the main
        // window's engine is not running.
        PumpUntil(() => view.DamagePane.CurrentStats != null, 20_000, "the DPS pane painting");
        Assert.IsNull(view.LastBuildError, $"a summary build threw: {view.LastBuildError}");
        var damage = view.DamagePane.CurrentStats;
        Assert.IsTrue(damage.StatsList.Count > 3, "several players");
        Assert.AreEqual(view.MergedFights.Sum(f => f.Damage), damage.RaidStats.Total, "the DPS pane totals exactly the merged fights it was given");
        Assert.IsNull(DamageStatsBuilder.Instance.GetLastStats(), "nothing reached the main window's damage board");

        // The other two tabs have never been shown, so nothing subscribed there; showing them replays the builder's last answer.
        view.SelectTab(1);
        PumpUntil(() => view.TankingPane.CurrentStats != null, 20_000, "the Tanking pane painting");
        Assert.IsTrue(view.TankingPane.CurrentStats.RaidStats.Total > 0, "tanking total");

        view.SelectTab(2);
        PumpUntil(() => view.HealingPane.CurrentStats != null, 20_000, "the Healing pane painting");
        var healed = view.HealingPane.CurrentStats;
        var allHeals = RaidHealMerger.Merge(view.Sources.Select(s => ((IEnumerable<(double, HealRecord)>)s.Data.Heals, s.TimeOffsetSeconds)))
          .Sum(h => (long)h.Record.Total);
        Assert.IsTrue(healed.RaidStats.Total > 0 && healed.RaidStats.Total <= allHeals,
          $"healing total {healed.RaidStats.Total:N0} should be some of the night's {allHeals:N0} merged heals");
        Assert.IsTrue(healed.StatsList.Count > 3, "several healed players");

        TestContext?.WriteLine($"damage {damage.RaidStats.Total:N0} ({damage.StatsList.Count} rows), tanking {view.TankingPane.CurrentStats.RaidStats.Total:N0}, " +
          $"healing {healed.RaidStats.Total:N0} of {allHeals:N0}");
        Assert.IsTrue(damage.StatsList.Any(s => !string.IsNullOrEmpty(s.ClassName)), "the Class column is populated from the sources' registries");

        view.HideContent();
        window.Close();
      });
    }

    public TestContext? TestContext { get; set; }

    // The few App.xaml keys the view and its panes resolve statically, as inert stand-ins (the real App's brushes are thread-bound, so a test
    // process cannot share one across the STA threads these tests each get). Same approach as the other hosted-pane tests.
    private static void EnsureAppResources()
    {
      // Closing this test's window must not shut the process-wide Application down, so one made here is told so; WPF only lets the creating
      // thread say it, which is why an Application another test already made is left as it is.
      _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
      var res = Application.Current!.Resources;
      res["EQTitleStyle"] ??= new Style(typeof(System.Windows.Controls.Label));
      res["EQIconStyle"] ??= new Style(typeof(System.Windows.Controls.Image));
      res["CustomCheckBoxTemplate"] ??= new ControlTemplate(typeof(System.Windows.Controls.CheckBox));
      res["TemplateToolTip"] ??= new DataTemplate();
      res["BooleanToVisibilityConverter"] ??= new BooleanToVisibilityConverter();
      // The column-header tool tips are App.xaml data templates, one key each.
      foreach (var key in new[]
      {
        "HeaderBestSecondTemplateToolTip", "HeaderBusyTemplateToolTip", "HeaderDPSTemplateToolTip", "HeaderHPSTemplateToolTip",
        "HeaderMeleeAccRateTemplateToolTip", "HeaderMeleeAttemptsTemplateToolTip", "HeaderMeleeHitRateTemplateToolTip",
        "HeaderOverHealPercentTemplateToolTip", "HeaderOverHealTemplateToolTip", "HeaderPHPSTemplateToolTip", "HeaderRampageTemplateToolTip",
        "HeaderSDPSTemplateToolTip", "HeaderSHPSTemplateToolTip", "HeaderSecondsTemplateToolTip", "HeaderSpecialTemplateToolTip",
        "HeaderTotalTemplateToolTip", "PotentialHealTemplateToolTip"
      })
      {
        res[key] ??= new DataTemplate();
      }
    }

    // Runs the dispatcher until the condition holds (continuations after await resume on this thread through it) or the budget runs out.
    private static void PumpUntil(Func<bool> done, int timeoutMs, string what)
    {
      var started = DateTime.UtcNow;
      var frame = new DispatcherFrame();
      var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
      timer.Tick += (_, _) =>
      {
        if (done() || (DateTime.UtcNow - started).TotalMilliseconds > timeoutMs)
        {
          frame.Continue = false;
        }
      };
      timer.Start();
      Dispatcher.PushFrame(frame);
      timer.Stop();
      Assert.IsTrue(done(), $"timed out waiting for {what}");
    }
  }
}
