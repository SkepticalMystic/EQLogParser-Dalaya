namespace EQLogParser;

// Raid Damage sources parse on isolated lanes. These tests pin two things: that a source is parsed the way Dalaya's rules say (the
// numbers the pre-engine Raid Damage window produced for the same logs), and that nothing about it leaks into - or out of - the live
// session. The real-log parity cases need Dalaya raid logs on this machine and report Inconclusive without them.
[TestClass]
public class RaidSourceLoaderTest
{
  private const string Dir = @"F:\Dalaya\Logs\RaidLogs\Raid Night - 7-20\";
  private const string EzranLog = Dir + "eqlog_Ezran_dalaya-RaidRecord_2026-07-19_2036.txt";
  private const string JamessLog = Dir + "eqlog_Jamess_dalaya-RaidRecord_2026-07-19_2035.txt";

  private static void NeedLogs()
  {
    if (!File.Exists(EzranLog) || !File.Exists(JamessLog))
    {
      Assert.Inconclusive("Dalaya raid-night logs are not on this machine.");
    }
  }

  private static IEnumerable<DamageRecord> Records(RaidSource source) =>
    source.Fights.SelectMany(f => f.DamageBlocks.SelectMany(b => b.Actions)).OfType<DamageRecord>();

  private static long Sum(RaidSource source, string attacker, string type) =>
    Records(source).Where(r => r.Attacker == attacker && r.Type == type).Sum(r => r.Total);

  [TestInitialize]
  public void Setup()
  {
    PipelineHarness.EnsureDataStore();
  }

  // What the pre-engine window produced for the same two logs (measured on master before the merge).
  [TestMethod]
  public void RealLogsMatchWhatDalayaRulesProduced()
  {
    NeedLogs();
    var ezran = RaidSourceLoader.LoadFiles("Ezran", [EzranLog]);
    var jamess = RaidSourceLoader.LoadFiles("Jamess", [JamessLog]);

    // Self-cast DoTs ("from your Spell") and the two-line damage shield come from Dalaya-only rules; they matched exactly.
    Assert.AreEqual(1_561_164L, Sum(ezran, "Ezran", Labels.Dot));
    Assert.AreEqual(1_755L, Sum(ezran, "Ezran", Labels.Ds));
    Assert.AreEqual(184_598L, Sum(jamess, "Jamess", Labels.Dot));
    Assert.AreEqual(295L, Sum(jamess, "Jamess", Labels.Ds));

    // Whole-source damage lands within a few percent of the old window's totals (the rest is the engine's own victim
    // classification; see the Raid Damage rebuild notes).
    AssertNear(22_784_624L, Records(ezran).Sum(r => r.Total), 0.03);
    AssertNear(21_609_485L, Records(jamess).Sum(r => r.Total), 0.03);

    Assert.IsTrue(ezran.Heals.Count > 0 && jamess.Heals.Count > 0, "heals are materialized with the source");
    Assert.AreEqual("Ezran", ezran.Player);
  }

  private static void AssertNear(long expected, long actual, double tolerance) =>
    Assert.IsTrue(Math.Abs(actual - expected) <= expected * tolerance,
      $"expected within {tolerance:P0} of {expected:N0}, got {actual:N0} ({(double)(actual - expected) / expected:P2})");

  [TestMethod]
  public void ASourceDoesNotTouchTheLiveSession()
  {
    NeedLogs();
    ConfigUtil.PlayerName = "LivePlayer";
    var liveRegistry = PlayerRegistry.Instance;
    var liveRecords = RecordsStore.Instance;
    var liveTracker = SpellCastTracker.Instance;
    var ezranKnownLive = liveRegistry.IsVerifiedPlayer("Ezran");
    var liveSpellsBefore = liveRecords.GetSpellsDuring(0, double.MaxValue, true).Count();

    var mainDamageEvents = 0;
    void OnMainDamage(DamageProcessedEvent e) => Interlocked.Increment(ref mainDamageEvents);
    DamageLineParser.EventsDamageProcessed += OnMainDamage;
    RaidSource source;
    try
    {
      // Control: a line parsed on the live (Main) lane does reach the subscriber, so the zero below means something.
      DamageLineParser.Process(new LineData { Action = "LivePlayer crushes a control dummy for 10 points of damage.", BeginTime = 1.0 });
      Assert.AreEqual(1, mainDamageEvents, "control line should have raised on the Main lane");
      mainDamageEvents = 0;

      source = RaidSourceLoader.LoadFiles("Ezran", [EzranLog]);
    }
    finally
    {
      DamageLineParser.EventsDamageProcessed -= OnMainDamage;
    }

    Assert.AreEqual("LivePlayer", ConfigUtil.PlayerName, "parsing a source must not change the live local player");
    Assert.AreEqual(0, mainDamageEvents, "a source's events go to its own lane, not to the live session's subscribers");
    Assert.AreSame(liveRegistry, PlayerRegistry.Instance);
    Assert.AreSame(liveRecords, RecordsStore.Instance);
    Assert.AreSame(liveTracker, SpellCastTracker.Instance);

    // The source's pets and players live in the source's registry, not the live one.
    var prior = ParseLane.BindCurrentThread(source.Lane);
    try
    {
      Assert.AreNotSame(liveRegistry, PlayerRegistry.Instance);
      Assert.AreEqual("Ezran", ConfigUtil.PlayerName, "on the source's lane, 'you' is the source's player");
      Assert.IsTrue(PlayerRegistry.Instance.IsVerifiedPlayer("Ezran"));
    }
    finally
    {
      ParseLane.BindCurrentThread(prior);
    }

    Assert.AreEqual(ezranKnownLive, liveRegistry.IsVerifiedPlayer("Ezran"), "the source must not register its player in the live registry");
    Assert.AreEqual(liveSpellsBefore, liveRecords.GetSpellsDuring(0, double.MaxValue, true).Count(), "the source's casts must not land in the live records");
  }

  [TestMethod]
  public void SourcesLoadedAtTheSameTimeGetTheSameAnswersAsOneAtATime()
  {
    NeedLogs();
    var ezranAlone = RaidSourceLoader.LoadFiles("Ezran", [EzranLog]);
    var jamessAlone = RaidSourceLoader.LoadFiles("Jamess", [JamessLog]);

    var both = Task.WhenAll(
      Task.Run(() => RaidSourceLoader.LoadFiles("Ezran", [EzranLog])),
      Task.Run(() => RaidSourceLoader.LoadFiles("Jamess", [JamessLog]))).GetAwaiter().GetResult();

    Assert.AreEqual(Records(ezranAlone).Sum(r => r.Total), Records(both[0]).Sum(r => r.Total));
    Assert.AreEqual(Records(jamessAlone).Sum(r => r.Total), Records(both[1]).Sum(r => r.Total));
    Assert.AreEqual(ezranAlone.Fights.Count, both[0].Fights.Count);
    Assert.AreEqual(jamessAlone.Fights.Count, both[1].Fights.Count);
    Assert.AreEqual(ezranAlone.Heals.Count, both[0].Heals.Count);
  }

  [TestMethod]
  public void AnEmptySourceIsEmptyNotAnError()
  {
    var source = RaidSourceLoader.Load("Nobody", [() => new MemoryStream()]);
    Assert.AreEqual(0, source.Fights.Count);
    Assert.AreEqual(0, source.Lines);
    Assert.IsTrue(double.IsNaN(source.FirstTime));
  }

  [TestMethod]
  public void YouResolvesToTheSourcePlayerForAFixture()
  {
    ConfigUtil.PlayerName = "SomeoneElse";
    var log = string.Join(Environment.NewLine,
      "[Sun Jul 19 20:00:00 2026] You crush a test boss for 100 points of damage.",
      "[Sun Jul 19 20:00:01 2026] You crush a test boss for 200 points of damage.");
    var source = RaidSourceLoader.Load("Srcplayer", [() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(log))]);

    Assert.AreEqual("SomeoneElse", ConfigUtil.PlayerName);
    var records = Records(source).ToList();
    Assert.IsTrue(records.Count > 0, "the fixture should produce damage records");
    Assert.IsTrue(records.All(r => r.Attacker == "Srcplayer"), "'You' is the source's player, not the live one");
  }
}
