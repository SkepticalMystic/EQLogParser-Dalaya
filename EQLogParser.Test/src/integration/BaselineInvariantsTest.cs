using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using EQLogParser;

namespace EQLogParserTest.Integration
{
  // Full-pipeline regression tests: drive the real parsers -> derive engine -> FightMerger chain (RaidSourceLoader) with
  // in-memory synthetic logs (no fixtures needed). Behavioral invariants from the upstream merge protocol live here so every
  // developer gets regression coverage without needing local raid log fixtures.
  //
  // Captured-value baselines (boss HP totals, top-N rankings) live in BaselineCapturedTest and require local fixtures under
  // Resources/baseline-logs/ - see memory `project_baseline_regression_test`.
  [TestClass]
  public class BaselineInvariantsTest
  {
    private static readonly DateTime Origin = new(2026, 7, 19, 20, 0, 0);

    [TestInitialize]
    public void Setup()
    {
      // A source runs on its own lane with its own local player; pin the live one so any fallback is deterministic.
      PipelineHarness.EnsureDataStore();
      ConfigUtil.PlayerName = "Selfie";
    }

    [TestMethod]
    public void Pipeline_NamedPet_AppearsAsSingleAttackerAcrossHitTypes()
    {
      // The integration regression for the named-pet trim sites (see CLAUDE.md trim-site inventory). A pet with the trailing-space
      // signal does spell DD + melee + non-melee DD + miss. Without the trim at one of the sites, that branch's records key under
      // "TestPetAlpha " (with trailing space) while other branches use "TestPetAlpha" - two rows in PlayerDamageTotals. Pin the
      // aggregate: exactly one key with no trailing-space variant.
      var source = RunSource("Tester", new[]
      {
        // Spell `byIndex` branch - also marks the pet as verified via the trailing-space signal.
        (1000.0, "A test boss has taken 500 damage from TestPetAlpha  by Gale of Blades."),
        // Melee branch - same trailing-space pattern via the verb path.
        (1001.0, "TestPetAlpha  crushes a test boss for 200 points of damage."),
        // Non-melee DD branch.
        (1002.0, "TestPetAlpha  hit a test boss for 100 points of non-melee damage."),
        // Miss/INVULNERABLE branch - damage=0 record still attributes the attacker, so a "TestPetAlpha " key would surface here.
        (1003.0, "TestPetAlpha  tries to crush a test boss, but a test boss is INVULNERABLE!")
      });

      Assert.AreEqual(1, source.Fights.Count, "Single boss -> single fight");
      var fight = source.Fights[0];

      var petKeys = fight.PlayerDamageTotals.Keys.Where(k => k.StartsWith("TestPetAlpha")).ToList();
      CollectionAssert.AreEquivalent(new[] { "TestPetAlpha" }, petKeys,
        $"Named pet must appear under exactly the trimmed name across all hit types. Got: [{string.Join(", ", petKeys.Select(k => $"'{k}'"))}]");

      // Time segments are populated for every record, even misses. A "TestPetAlpha " key in DamageSegments would mean the
      // miss/INVULNERABLE trim regressed.
      var segmentKeys = fight.DamageSegments.Keys.Where(k => k.StartsWith("TestPetAlpha")).ToList();
      CollectionAssert.AreEquivalent(new[] { "TestPetAlpha" }, segmentKeys,
        "Time segments must use the trimmed name (catches miss/INVULNERABLE trim regressions)");
    }

    [TestMethod]
    public void Pipeline_NamedPet_NotAutoAttributedToOwner()
    {
      // The spell `byIndex` branch must NOT auto-attribute the named pet to the source's player. Earlier code did this and silently
      // corrupted raid logs where another player's named pet appeared (Kateila parsing -> her Bonaparte rows would absorb someone
      // else's pet). Real ownership comes from the identity ledger / petmapping.txt, chat "My leader is X", or the operator -
      // never from auto-attribution at parse time.
      var source = RunSource("Tester", new[] { (1000.0, "A test boss has taken 500 damage from TestPetBravo  by Gale of Blades.") });

      Assert.IsTrue(source.Registry.IsVerifiedPet("TestPetBravo"), "Pet should be verified via the trailing-space signal");

      var owner = source.Registry.GetPlayerFromPet("TestPetBravo");
      Assert.IsTrue(string.IsNullOrEmpty(owner) || owner == Labels.Unassigned,
        $"Spell byIndex branch must not auto-attribute the pet's owner. Got: '{owner}'");
    }

    [TestMethod]
    public void Pipeline_SelfCast_ResolvesPerSource_DedupsAcrossSources()
    {
      // Two sources observe the SAME physical hit from different angles:
      //   Alice's log: "X has taken N damage from your Ice Comet." (self-cast format)
      //   Bob's log:   "X has taken N damage from Alice by Ice Comet." (third-person Dalaya format)
      // For dedup to collapse these to one record, "your" in Alice's log must resolve to "Alice" (her source player), not to the
      // live local player ("Selfie" here). If a future change reads the live player for "you/your", the keys differ and dedup fails -
      // surfaces as inflated multi-source damage totals.
      var alice = RunSource("Alice", new[] { (1000.0, "A test boss has taken 500 damage from your Ice Comet.") });
      var bob = RunSource("Bob", new[] { (1000.0, "A test boss has taken 500 damage from Alice by Ice Comet.") });

      var merged = FightMerger.MergeFromSources(new[]
      {
        new FightSource { SourcePlayer = "Alice", Fights = alice.Fights },
        new FightSource { SourcePlayer = "Bob", Fights = bob.Fights }
      });

      Assert.AreEqual(1, merged.Count, "Same boss -> one merged fight");
      var fight = merged[0];

      var damageRecords = fight.DamageBlocks.SelectMany(b => b.Actions.OfType<DamageRecord>()).ToList();
      Assert.AreEqual(1, damageRecords.Count,
        "Self-cast + third-person observation of the same physical hit must dedup to one record");
      Assert.AreEqual("Alice", damageRecords[0].Attacker,
        "Self-cast 'your' resolved per source - Alice's log resolves 'your' to Alice, not the live player");
      Assert.AreEqual(500L, fight.DamageTotal);
    }

    [TestMethod]
    public void Pipeline_DamageShield_KeptOnlyFromHolderSource_AfterMerge()
    {
      // DS damage is logged only in the DS holder's log (the player wearing the buff). The parser pairs the DS proc line with the
      // NPC's *next melee on the holder* within ~1s. The emitted record is Attacker=holder, Defender=NPC, Type=Ds. The merger then
      // keeps DS records only from the source whose SourcePlayer matches the DS record's Attacker - without that filter, multi-source
      // raids would inflate DS damage by N.
      //
      // Setup: Tank's log has the DS proc + the NPC's melee that pairs it + Tank's offensive hit. Other's log only sees Tank's
      // offensive hit. After merge, exactly one DS record remains, attributed to Tank.
      var tank = RunSource("Tank", new[]
      {
        (1000.0, "A test boss was hit by non-melee for 50 points of damage."),
        (1000.0, "A test boss crushes Tank for 300 points of damage."),
        (1001.0, "Tank crushes a test boss for 200 points of damage.")
      });
      var other = RunSource("Other", new[] { (1001.0, "Tank crushes a test boss for 200 points of damage.") });

      var merged = FightMerger.MergeFromSources(new[]
      {
        new FightSource { SourcePlayer = "Tank", Fights = tank.Fights },
        new FightSource { SourcePlayer = "Other", Fights = other.Fights }
      });

      Assert.AreEqual(1, merged.Count);
      var dsRecords = merged[0].DamageBlocks.SelectMany(b => b.Actions.OfType<DamageRecord>()).Where(r => r.Type == Labels.Ds).ToList();
      Assert.AreEqual(1, dsRecords.Count, "Exactly one DS record after merge (only from the holder's source)");
      Assert.AreEqual("Tank", dsRecords[0].Attacker, "DS record's Attacker = DS holder");
    }

    [TestMethod]
    public void Pipeline_AllFights_HaveNonWhitespaceName()
    {
      // Guards against re-introducing a blanket TrimEnd on attacker/defender inside CreateDamageRecord. The earlier attempt did that and
      // turned legitimate trailing-space pet attackers (the trim-site signal) into whitespace-only fields, manufacturing phantom
      // Fights. Trim happens at each specific attacker-assembly site instead.
      var source = RunSource("Tester", new[]
      {
        (1000.0, "Tester crushes a test boss for 100 points of damage."),
        (1001.0, "A test boss has taken 200 damage from TestPetCharlie  by Gale of Blades."),
        (1002.0, "TestPetCharlie  hit a test boss for 50 points of non-melee damage."),
        (1003.0, "Tester hit a test boss for 300 points of magic damage by Ice Comet.")
      });

      Assert.IsTrue(source.Fights.Count > 0, "At least one fight expected from the mixed-line feed");
      foreach (var f in source.Fights)
      {
        Assert.IsFalse(string.IsNullOrWhiteSpace(f.Name), $"Phantom Fight produced with empty/whitespace name: '{f.Name}'");
      }
    }

    [TestMethod]
    public void Pipeline_BlankTargetLines_FromRealPlayers_AreNotManufacturedIntoPhantoms()
    {
      // Dalaya logs certain nameless mobs (Mistress Saitha's "wand" adds) with the target field blanked, so melee lines read
      // "Attacker hits     for N points of damage." Before the engine, FightManager named the fight by that whitespace defender and the
      // baselines carried two such fights (13- and 12-player rosters). The derive engine does not open a row for a nameless defender
      // at all - a documented difference, see docs/RaidDamageParity.md - so the invariant that matters is the one that survives: such
      // lines must never be turned into a phantom fight under a real attacker's name or a degenerate single-attacker row.
      var source = RunSource("Tester", new[]
      {
        (1000.0, "Warone hits     for 100 points of damage."),
        (1000.0, "Wartwo crushes     for 80 points of damage."),
        (1001.0, "Warthree slashes     for 120 points of damage.")
      });

      foreach (var f in source.Fights)
      {
        Assert.IsFalse(f.PlayerDamageTotals.Count < 2 && string.IsNullOrWhiteSpace(f.Name),
          "a whitespace-named fight must never be a degenerate single-attacker phantom");
        CollectionAssert.DoesNotContain(new[] { "Warone", "Wartwo", "Warthree" }, f.Name, "blank-target lines must not be renamed after an attacker");
      }
    }

    // ---- helpers ----

    // One in-memory log for one player, parsed as a Raid Damage source. Times are seconds from a fixed origin.
    private static RaidSource RunSource(string player, IEnumerable<(double Seconds, string Action)> lines)
    {
      var text = new StringBuilder();
      foreach (var (seconds, action) in lines)
      {
        text.Append('[').Append(Origin.AddSeconds(seconds).ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)).Append("] ")
          .AppendLine(action);
      }

      var bytes = Encoding.UTF8.GetBytes(text.ToString());
      return RaidSourceLoader.Load(player, [() => new MemoryStream(bytes)]);
    }
  }
}
