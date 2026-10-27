namespace EQLogParser;

// Dalaya's exceptional-heal crit announcements ("X performs an exceptional heal! (N)" / "You perform an exceptional heal!")
// pair to the heal they describe in either order inside a one-second window; a heal that comes first finds its announcement by
// reading ahead in the batch LogProcessor is parsing.
[TestClass]
public class DalayaHealingPairingTest
{
    private const string Stamp = "[Sun Jul 19 20:36:10 2026] "; // the 27-character prefix LogProcessor slices off

    // Feeds the lines through HealingLineParser.Process the way LogProcessor does, with the batch visible for read-ahead.
    private static List<HealRecord> Run(params (string line, double t)[] lines)
    {
        PipelineHarness.EnsureDataStore();
        var got = new List<HealRecord>();
        Action<HealProcessedEvent> h = e => got.Add(e.Record);
        HealingLineParser.ResetParseState();
        ConfigUtil.PlayerName = "Drucilla";
        var lane = ParseLane.Current;
        lane.LookAheadBatch = lines.Select(l => new LogReaderItem(Stamp + l.line, l.t, false)).ToArray();
        HealingLineParser.EventsHealProcessed += h;
        try
        {
            for (var i = 0; i < lines.Length; i++)
            {
                lane.LookAheadIndex = i;
                HealingLineParser.Process(new LineData { Action = lines[i].line, BeginTime = lines[i].t });
            }
        }
        finally
        {
            HealingLineParser.EventsHealProcessed -= h;
            HealingLineParser.ResetParseState();
        }

        return got;
    }

    [TestMethod] public void AnnouncementBeforeHeal()
    {
        var r = Run(("Cleric performs an exceptional heal! (1234)", 100), ("Cleric healed Tank for 1234 hit points by Divine Light.", 100));
        Assert.AreEqual(1, r.Count); Assert.IsTrue(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void HealBeforeAnnouncement()
    {
        var r = Run(("Cleric healed Tank for 1234 hit points by Divine Light.", 100), ("Cleric performs an exceptional heal! (1234)", 100));
        Assert.AreEqual(1, r.Count); Assert.IsTrue(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void AnAnnouncementMarksOnlyOneHeal()
    {
        // The announcement is used by the heal in front of it; the identical heal after it must not be marked as well.
        var r = Run(("Cleric healed Tank for 1234 hit points by Divine Light.", 100), ("Cleric performs an exceptional heal! (1234)", 100),
            ("Cleric healed Tank for 1234 hit points by Divine Light.", 100));
        Assert.AreEqual(2, r.Count);
        Assert.IsTrue(LineModifiersParser.IsCrit(r[0].ModifiersMask));
        Assert.IsFalse(LineModifiersParser.IsCrit(r[1].ModifiersMask));
    }

    [TestMethod] public void MismatchedAmountNotPaired()
    {
        var r = Run(("Cleric healed Tank for 1234 hit points by Divine Light.", 100), ("Cleric performs an exceptional heal! (999)", 100));
        Assert.AreEqual(1, r.Count); Assert.IsFalse(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void OutOfWindowNotPaired()
    {
        var r = Run(("Cleric healed Tank for 1234 hit points by Divine Light.", 100), ("Cleric performs an exceptional heal! (1234)", 102));
        Assert.AreEqual(1, r.Count); Assert.IsFalse(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void DifferentHealerNotPaired()
    {
        var r = Run(("Cleric healed Tank for 1234 hit points by Divine Light.", 100), ("Shaman performs an exceptional heal! (1234)", 100));
        Assert.AreEqual(1, r.Count); Assert.IsFalse(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void FirstPersonPairsToNextSelfHeal()
    {
        var r = Run(("You perform an exceptional heal!", 100), ("Your Circle of Soothing healed Tank for 302 damage.", 100));
        Assert.AreEqual(1, r.Count); Assert.AreEqual("Drucilla", r.First().Healer); Assert.IsTrue(LineModifiersParser.IsCrit(r[0].ModifiersMask));
    }

    [TestMethod] public void HealsAreHandedOverInArrivalOrder()
    {
        var r = Run(("A healed B for 10 hit points by X.", 100), ("C healed D for 20 hit points by Y.", 100.5), ("E healed F for 30 hit points by Z.", 103));
        CollectionAssert.AreEqual(new long[] { 10, 20, 30 }, r.Select(x => x.Total).ToArray());
    }
}
