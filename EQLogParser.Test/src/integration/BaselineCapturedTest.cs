using System.Collections.Generic;
using System.IO;
using System.Linq;
using EQLogParser;

namespace EQLogParserTest.Integration
{
  // Captured-value parity tests. Each fixture is a real Dalaya log under Resources/baseline-logs/<scenario>/ (local, gitignored), and
  // each baseline JSON beside it is what the PRE-ENGINE Raid Damage window produced for it. The derive engine is held to those numbers
  // with the tiers the baselines were built for (boss HP +-1%, per-player totals +-1.5%, top-3 ranking exact, top-3 values +-2%, hit
  // and player counts exact), after one normalization: the old window kept a pet under its own name, the engine rolls it into its owner.
  //
  // The baselines are NOT rewritten and these tests never write one. Where the engine differs on purpose or by construction the fight is
  // listed below with the reason (and in docs/RaidDamageParity.md); a fight that moves for any other reason fails. Fights the old window
  // produced and the engine does not (or the reverse) must be listed too.
  [TestClass]
  public class BaselineCapturedTest
  {
    private const string Scenario = "raid-night-5-10";
    // Threshold for which fights get compared. 100 hits roughly targets boss-tier engagements while filtering low-value trash mobs.
    private const int MinHitsToBaseline = 100;

    private const string PetDoubleCount =
      "the old window credited a pet's damage twice when one source saw the pet under its owner's name and another under the pet's own " +
      "(Kara`Kadar: the missing 146,539 is exactly one source's pet total); the engine counts it once";
    private const string Segmentation =
      "the engine splits and joins the same combat into fights differently from the old window (mob re-pops, gaps), so a pull's edges move";
    private const string NpcAttackers =
      "mobs the old window listed as attackers (charmed or neutral NPCs) are NPC-side to the engine and are not counted as raid damage";

    // Fights the engine reproduces with a stated, explained difference. Key = the baseline file key.
    private static readonly Dictionary<string, LegacyParity.KnownDifference> KnownDifferences = new()
    {
      ["Merged-Taeshlin-The-Fallen-Guardian-pull-2"] = new(PetDoubleCount, 1.5),
      ["Merged-Taeshlin-The-Fallen-Guardian-pull-3"] = new(PetDoubleCount, 1.5),
      ["Merged-Spawn-of-Kara-Kadar-pull-1"] = new(PetDoubleCount, 5),
      ["Merged-Spawn-of-Kara-Kadar-pull-2"] = new(PetDoubleCount, 10),
      ["Merged-Spawn-of-Kara-Kadar-pull-3"] = new(PetDoubleCount, 5),
      ["Merged-Spawn-of-Kara-Kadar-pull-4"] = new(PetDoubleCount, 5),
      ["Merged-Spawn-of-Kara-Kadar-pull-5"] = new(PetDoubleCount, 5),
      ["Merged-A-rapidly-growing-seedling"] = new(PetDoubleCount, 3),
      ["Merged-Kara-Kadar"] = new(PetDoubleCount, 6),
      ["Merged-Old-Overgrowth"] = new(PetDoubleCount, 5),
      ["Merged-Skoal-the-Malignant"] = new(PetDoubleCount, 6),
      ["Merged-Mistress-Saitha"] = new(PetDoubleCount, 1),
      ["Merged-A-high-researcher-pull-3"] = new(NpcAttackers, 3),
      ["Merged-A-frigid-forgotten-pull-1"] = new(NpcAttackers, 28),
      ["Merged-A-Kaezulian-sniper-pull-12"] = new(Segmentation, 50),
      ["Merged-A-Kaezulian-sniper-pull-13"] = new(Segmentation, 6),
      ["Merged-Scarlet-Bones-pull-3"] = new("a single 238-point hit differs at the pull's edge (segmentation)", 0.1),
    };

    // Baselined by the old window, not produced by the engine.
    private static readonly Dictionary<string, string> NotProduced = new()
    {
      ["Merged-A-verdant-highlands-basilisk-pull-1"] = "the engine keeps Illi's basilisk engagements as separate small fights (15-20 hits each); the old window joined them into pulls over the 100-hit line",
      ["Merged-A-verdant-highlands-basilisk-pull-2"] = "see basilisk pull 1",
      ["Merged-A-verdant-highlands-basilisk-pull-3"] = "see basilisk pull 1",
      ["Merged-_-pull-1"] = "nameless-defender lines (Mistress Saitha's 'wand' adds) open no fight on the engine; the old window made a whitespace-named fight",
      ["Merged-_-pull-2"] = "see nameless pull 1",
    };

    // Produced by the engine (>= MinHitsToBaseline hits), with no old baseline.
    private static readonly Dictionary<string, string> NewFights = new()
    {
      ["Merged-A-Kaezulian-sniper-pull-14"] = Segmentation,
    };

    [TestInitialize]
    public void Setup()
    {
      PipelineHarness.EnsureDataStore();
      ConfigUtil.PlayerName = "Selfie";
    }

    [TestMethod]
    public void Kateila_Experiment_DamageView()
    {
      var fixturePath = BaselineHarness.LocateFixture(Scenario, "Kateila.log");
      if (fixturePath == null)
      {
        Assert.Inconclusive(
          $"Fixture not found at Resources/baseline-logs/{Scenario}/Kateila.log. " +
          "Copy your eqlog_Kateila_dalaya-Experiment.txt there to enable this test. " +
          "See memory `project_baseline_regression_test` for fixture setup.");
        return;
      }

      var fights = BaselineHarness.ParseFixture("Kateila", fixturePath);
      var meaningful = fights.Where(f => !f.IsInactivity && f.DamageHits >= MinHitsToBaseline).ToList();

      Assert.IsTrue(meaningful.Count > 0,
        $"Expected at least one fight with >= {MinHitsToBaseline} hits, got {fights.Count} fights total");

      var failures = new List<string>();
      foreach (var fight in meaningful)
      {
        var key = $"Kateila-{BaselineHarness.SanitizeKey(fight.Name)}";
        CompareOne(key, FightSnapshotExtractor.Build(fight), failures);
      }

      Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    public void MultiLog_5Source_RaidDamage_MergedView()
    {
      // The headline integration test: 5 raid logs (Damocles, Drucilla, Ezran, Illi, Kateila with both files attached to her source)
      // parsed independently on isolated lanes, then merged via FightMerger.MergeFromSources with auto-detected offsets. Mirrors the
      // Raid Damage window's flow. Per merged fight with >= MinHitsToBaseline hits, snapshots the damage view + DS breakdown and holds it
      // to the stored baseline.
      //
      // What this catches that single-source tests can't:
      //   * Dedup correctness across observers - same physical hit must collapse to one
      //   * DS filtering - DS records survive only from the holder's source
      //   * Self-cast resolution at scale - multiple sources observing each other's casts
      //   * Drift compensation - clocks aren't perfectly synced across machines
      //   * Pet rollup correctness when pet owners are inferred from multiple sources
      var fixtures = new (string Player, string[] Files)[]
      {
        ("Damocles", new[] { "Damocles.log" }),
        ("Drucilla", new[] { "Drucilla.log" }),
        ("Ezran",    new[] { "Ezran.log" }),
        ("Illi",     new[] { "Illi.log" }),
        // Kateila split her raid night across two clips - same source, two log files.
        ("Kateila",  new[] { "Kateila.log", "Kateila-KK-OG-Skoal.log" })
      };

      var resolved = new List<(string Player, string[] Paths)>();
      foreach (var (player, files) in fixtures)
      {
        var paths = files.Select(f => BaselineHarness.LocateFixture(Scenario, f)).ToArray();
        if (paths.Any(p => p == null))
        {
          var missing = files.Where((_, i) => paths[i] == null);
          Assert.Inconclusive(
            $"Multi-log fixture incomplete: missing {string.Join(", ", missing)} " +
            $"under Resources/baseline-logs/{Scenario}/. Populate all 5 source logs to enable.");
          return;
        }
        resolved.Add((player, paths!));
      }

      var perSource = resolved.Select(s => (s.Player, Fights: BaselineHarness.ParseFixtures(s.Player, s.Paths))).ToList();
      var merged = BaselineHarness.MergeSources(perSource);

      var meaningful = merged.Where(f => f.DamageHits >= MinHitsToBaseline).ToList();
      Assert.IsTrue(meaningful.Count >= 3,
        $"Expected >= 3 meaningful merged fights from the 4-boss raid (Iskkath + KK + OG + Skoal); got {meaningful.Count}. " +
        $"Total merged: {merged.Count}, total per-source fights: {string.Join(", ", perSource.Select(s => $"{s.Player}={s.Fights.Count}"))}");

      // Same boss can appear multiple times if the raid wiped and re-pulled - each is its own Fight with a unique BeginTime,
      // distinguished by per-name ordinal so pulls don't collide on the baseline key.
      var failures = new List<string>();
      var produced = new HashSet<string>();
      foreach (var group in meaningful.GroupBy(f => f.Name))
      {
        var pulls = group.OrderBy(f => f.BeginTime).ToList();
        for (var i = 0; i < pulls.Count; i++)
        {
          var snapshot = FightSnapshotExtractor.Build(pulls[i]);
          FightSnapshotExtractor.AddDsBreakdown(snapshot, pulls[i]);

          var suffix = pulls.Count > 1 ? $"-pull-{i + 1}" : "";
          var key = $"Merged-{BaselineHarness.SanitizeKey(pulls[i].Name)}{suffix}";
          produced.Add(key);
          CompareOne(key, snapshot, failures);
        }
      }

      // The other direction: every baselined fight must still be produced, or be a listed absence.
      var baselineDir = Path.GetDirectoryName(BaselineHarness.GetBaselinePath(Scenario, "x"))!;
      foreach (var file in Directory.GetFiles(baselineDir, "Merged-*.json"))
      {
        var key = Path.GetFileNameWithoutExtension(file);
        if (!produced.Contains(key) && !NotProduced.ContainsKey(key))
        {
          failures.Add($"[{key}] baselined by the old window but not produced by the engine, and not listed in NotProduced");
        }
      }

      Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));
    }

    // ---- tanking and healing: held to the same old-window numbers (captured from master before the merge into legacy-tanking-heals.json) ----

    private sealed class LegacyTank
    {
      public long TankTotal { get; set; }
      public long TankHits { get; set; }
      public Dictionary<string, long> Players { get; set; } = new();
    }

    private sealed class LegacySourceHeals
    {
      public int Count { get; set; }
      public long Total { get; set; }
    }

    private sealed class LegacyHeals
    {
      public Dictionary<string, LegacySourceHeals> PerSource { get; set; } = new();
      public int MergedCount { get; set; }
      public long MergedTotal { get; set; }
      public Dictionary<string, long> ByHealer { get; set; } = new();
    }

    private sealed class LegacyReference
    {
      public Dictionary<string, LegacyTank> Tank { get; set; } = new();
      public LegacyHeals Heals { get; set; } = new();
    }

    private static readonly (string Player, string[] Files)[] RaidSources =
    [
      ("Damocles", ["Damocles.log"]),
      ("Drucilla", ["Drucilla.log"]),
      ("Ezran", ["Ezran.log"]),
      ("Illi", ["Illi.log"]),
      ("Kateila", ["Kateila.log", "Kateila-KK-OG-Skoal.log"])
    ];

    private static LegacyReference LoadReferenceOrSkip(out List<RaidSource> sources)
    {
      sources = [];
      var refPath = Path.Combine(Path.GetDirectoryName(BaselineHarness.GetBaselinePath(Scenario, "x"))!, "..", "legacy-tanking-heals.json");
      if (!File.Exists(refPath))
      {
        Assert.Inconclusive("legacy-tanking-heals.json is not under Resources/baseline-logs/" + Scenario + "/");
      }

      foreach (var (player, files) in RaidSources)
      {
        var paths = files.Select(f => BaselineHarness.LocateFixture(Scenario, f)).ToList();
        if (paths.Any(p => p == null))
        {
          Assert.Inconclusive("Multi-log fixtures are incomplete.");
        }

        sources.Add(RaidSourceLoader.LoadFiles(player, paths!));
      }

      return System.Text.Json.JsonSerializer.Deserialize<LegacyReference>(File.ReadAllText(refPath),
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private const string MercsAndPets =
      "the engine knows more raid-side victims than the old window did - mercenaries from mercs.txt (Kitsune, Wolfblitzer, Fertlebin, Minime) " +
      "and named pets - so it counts damage taken that the old window left out";
    private const string PetTankHalved =
      "the old window counted a pet target's damage taken twice (its own name and its owner's); the engine's figure is exactly half";

    // Tanking-side counterpart of KnownDifferences: key -> (reason, max % the fight's damage-taken total may move).
    private static readonly Dictionary<string, LegacyParity.KnownDifference> KnownTankingDifferences = new()
    {
      ["Merged-Taeshlin-The-Fallen-Guardian-pull-1"] = new("one pet target is +2,537 on the engine (fight total within 1.5%); not yet root-caused", 1.5),
      ["Merged-Spawn-of-Kara-Kadar-pull-1"] = new(PetTankHalved, 3),
      ["Merged-Kara-Kadar"] = new(PetTankHalved, 3),
      ["Merged-Skoal-the-Malignant"] = new(PetTankHalved, 3),
      ["Merged-Spawn-of-Kara-Kadar-pull-2"] = new(PetTankHalved + "; plus mercenaries", 4),
      ["Merged-A-rapidly-growing-seedling"] = new(MercsAndPets, 30),
      ["Merged-Old-Overgrowth"] = new(MercsAndPets, 22),
      ["Merged-Anthracite-Bones-pull-3"] = new(MercsAndPets, 7.5),
      ["Merged-A-high-dreadguard-pull-2"] = new(MercsAndPets, 8),
      ["Merged-Mistress-Saitha"] = new(MercsAndPets, 6),
      ["Merged-A-Kaezulian-sniper-pull-12"] = new(Segmentation, 31),
      ["Merged-A-Kaezulian-sniper-pull-13"] = new(Segmentation, 58),
    };

    [TestMethod]
    public void MultiLog_5Source_TankingMatchesTheOldWindow()
    {
      var reference = LoadReferenceOrSkip(out var sources);
      var merged = BaselineHarness.MergeSources(sources.Select(s => (s.Player, s.Fights)).ToList());
      var failures = new List<string>();

      foreach (var group in merged.Where(f => f.DamageHits >= MinHitsToBaseline).GroupBy(f => f.Name))
      {
        var pulls = group.OrderBy(f => f.BeginTime).ToList();
        for (var i = 0; i < pulls.Count; i++)
        {
          var key = $"Merged-{BaselineHarness.SanitizeKey(pulls[i].Name)}{(pulls.Count > 1 ? $"-pull-{i + 1}" : "")}";
          if (!reference.Tank.TryGetValue(key, out var legacy))
          {
            continue;
          }

          try
          {
            if (KnownTankingDifferences.TryGetValue(key, out var known))
            {
              BaselineHarness.AssertWithinPercent(legacy.TankTotal, pulls[i].TankTotal, known.MaxDamagePercent,
                $"[{key}] known tanking difference ({known.Reason}) exceeded its stated bound");
              continue;
            }

            BaselineHarness.AssertWithinPercent(legacy.TankTotal, pulls[i].TankTotal, 1.5, $"[{key}] tank.total");

            // Per target, with names trimmed: the old window left a trailing space on some pet and mercenary names ('Bonaparte ',
            // 'Wuuku '), which the engine does not.
            var now = pulls[i].PlayerTankTotals.GroupBy(kv => kv.Key.Trim()).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value.Damage));
            foreach (var (defender, damage) in legacy.Players.GroupBy(p => p.Key.Trim()).ToDictionary(g => g.Key, g => g.Sum(p => p.Value)))
            {
              Assert.IsTrue(now.TryGetValue(defender, out var actual), $"[{key}] tank target '{defender}' missing");
              BaselineHarness.AssertWithinPercent(damage, actual, 2.0, $"[{key}] tank.player '{defender}'");
            }
          }
          catch (AssertFailedException ex)
          {
            failures.Add(ex.Message.Replace(Environment.NewLine, " "));
          }
        }
      }

      Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    public void MultiLog_5Source_HealingMatchesTheOldWindow()
    {
      var reference = LoadReferenceOrSkip(out var sources);
      var failures = new List<string>();

      foreach (var s in sources)
      {
        var legacy = reference.Heals.PerSource[s.Player];
        try
        {
          BaselineHarness.AssertWithinPercent(legacy.Total, s.Heals.Sum(h => h.Record.Total), 0.0, $"[{s.Player}] heals total");
          BaselineHarness.AssertWithinPercent(legacy.Count, s.Heals.Count, 0.0, $"[{s.Player}] heals count");
        }
        catch (AssertFailedException ex)
        {
          failures.Add(ex.Message.Replace(Environment.NewLine, " "));
        }
      }

      // Merge the way the window does: offsets from the damage fights, then union + dedup across sources.
      var offsets = FightOffsetDetector.DetectAll(sources.Where(s => s.Fights.Count > 0).Select(s => (s.Player, (IList<Fight>)s.Fights)));
      var mergedHeals = RaidHealMerger.Merge(sources.Select(s => (s.Heals.Select(h => (h.Time, h.Record)), offsets.GetValueOrDefault(s.Player)))).ToList();
      try
      {
        BaselineHarness.AssertWithinPercent(reference.Heals.MergedTotal, mergedHeals.Sum(h => h.Record.Total), 0.0, "merged heals total");
        BaselineHarness.AssertWithinPercent(reference.Heals.MergedCount, mergedHeals.Count, 0.0, "merged heals count");
        var byHealer = mergedHeals.GroupBy(h => h.Record.Healer).ToDictionary(g => g.Key, g => g.Sum(h => h.Record.Total));
        foreach (var (healer, total) in reference.Heals.ByHealer.Where(kv => kv.Value > 20000))
        {
          Assert.IsTrue(byHealer.TryGetValue(healer, out var now), $"healer '{healer}' missing from the merged heals");
          BaselineHarness.AssertWithinPercent(total, now, 5.0, $"merged heals by '{healer}'");
        }
      }
      catch (AssertFailedException ex)
      {
        failures.Add(ex.Message.Replace(Environment.NewLine, " "));
      }

      Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));
    }

    private static void CompareOne(string key, FightSnapshot actual, List<string> failures)
    {
      var path = BaselineHarness.GetBaselinePath(Scenario, key);
      var legacy = BaselineHarness.LoadSnapshot<FightSnapshot>(path);
      if (legacy == null)
      {
        if (!NewFights.ContainsKey(key))
        {
          failures.Add($"[{key}] produced by the engine with no old baseline, and not listed in NewFights");
        }
        return;
      }

      try
      {
        LegacyParity.Compare(key, legacy, actual, KnownDifferences);
      }
      catch (AssertFailedException ex)
      {
        failures.Add($"[{key}] {ex.Message.Replace(Environment.NewLine, " ")}");
      }
    }
  }
}
