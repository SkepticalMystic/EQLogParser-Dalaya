using System;

namespace EQLogParser
{
  // What the three summary panes (Damage, Tanking, Healing) reach for outside themselves: broadcasting the selection to the rest of
  // the app (parse preview, charts, ADPS/spell windows) and the "Copy Parse to EQ" command. Both act on the MAIN parse, so a summary
  // embedded in another window - the Raid Damage window's tabs - must not drive them.
  //
  // The panes' builders are injected the same way (their constructor overloads take a builder), so an embedded pane reads and writes only
  // its own instance. Everything else a pane subscribes to is a global option or chart signal that is right to share.
  internal interface ISummaryHost
  {
    // Whether the pane also follows the main window's signals (a log closing, a chart opening, the main parse selection). An embedded pane has a
    // capture of its own and must not blank or repaint itself because the main log changed.
    bool FollowsMainWindow { get; }

    void FireDamageSelectionChanged(PlayerStatsSelectionChangedEventArgs args);

    void FireHealingSelectionChanged(PlayerStatsSelectionChangedEventArgs args);

    void FireTankingSelectionChanged(PlayerStatsSelectionChangedEventArgs args);

    void CopyToEq(string label);
  }

  // The main window's panes: forward to the app, exactly as before.
  internal sealed class MainActionsSummaryHost : ISummaryHost
  {
    internal static readonly MainActionsSummaryHost Instance = new();

    public bool FollowsMainWindow => true;

    public void FireDamageSelectionChanged(PlayerStatsSelectionChangedEventArgs args) => MainActions.FireDamageSelectionChanged(args);

    public void FireHealingSelectionChanged(PlayerStatsSelectionChangedEventArgs args) => MainActions.FireHealingSelectionChanged(args);

    public void FireTankingSelectionChanged(PlayerStatsSelectionChangedEventArgs args) => MainActions.FireTankingSelectionChanged(args);

    public void CopyToEq(string label) => MainActions.CopyToEqClick(label);
  }

  // An embedded pane: its selection and copy commands belong to its own window, not to the main parse.
  internal sealed class EmbeddedSummaryHost : ISummaryHost
  {
    internal static readonly EmbeddedSummaryHost Instance = new();

    public bool FollowsMainWindow => false;

    public void FireDamageSelectionChanged(PlayerStatsSelectionChangedEventArgs args)
    {
    }

    public void FireHealingSelectionChanged(PlayerStatsSelectionChangedEventArgs args)
    {
    }

    public void FireTankingSelectionChanged(PlayerStatsSelectionChangedEventArgs args)
    {
    }

    public void CopyToEq(string label)
    {
    }
  }
}
