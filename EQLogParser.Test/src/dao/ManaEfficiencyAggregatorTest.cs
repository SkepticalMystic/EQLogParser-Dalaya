using System.Collections.Generic;
using EQLogParser;

namespace EQLogParserTest
{
  // Tests for ManaEfficiencyAggregator. Uses the real EQDataStore.Instance (spells.txt
  // loaded from the test output directory's data\ folder) so spell.Mana lookups reflect
  // shipped data. Records/cast-counts are synthesized in-memory. See BACKLOG
  // "Mana-efficiency analyzer".
  [TestClass]
  public class ManaEfficiencyAggregatorTest
  {
    // Complete Healing (id 13): confirmed 350 mana in data/spells.txt.
    private const string CompleteHealing = "Complete Healing";
    private const string CompleteHealingId = "13";

    private static HealRecord Heal(string healer, string spell, uint total) => new()
    {
      Type = Labels.Heal,
      Healer = healer,
      Healed = healer,
      SubType = spell,
      Total = total,
      ModifiersMask = -1
    };

    private static string HealerOf(HitRecord r) => ((HealRecord)r).Healer;

    [TestMethod]
    public void EmptyInputs_EmptyOutput()
    {
      var rows = ManaEfficiencyAggregator.Aggregate(new List<HealRecord>(), HealerOf, "Drucilla", null, EQDataStore.Instance);
      Assert.AreEqual(0, rows.Count);
    }

    [TestMethod]
    public void NullInputs_HandledDefensively()
    {
      Assert.AreEqual(0, ManaEfficiencyAggregator.Aggregate(null, HealerOf, "X", null, EQDataStore.Instance).Count);
      Assert.AreEqual(0, ManaEfficiencyAggregator.Aggregate([], null, "X", null, EQDataStore.Instance).Count);
      Assert.AreEqual(0, ManaEfficiencyAggregator.Aggregate([], HealerOf, null, null, EQDataStore.Instance).Count);
      Assert.AreEqual(0, ManaEfficiencyAggregator.Aggregate([], HealerOf, "X", null, null).Count);
    }

    [TestMethod]
    public void ComputesPerMana_ForShippedHealSpell()
    {
      var records = new List<HealRecord>
      {
        Heal("Drucilla", CompleteHealing, 2000),
        Heal("Drucilla", CompleteHealing, 1800),
      };
      var castCounts = new Dictionary<string, uint> { [CompleteHealingId] = 2 };

      var rows = ManaEfficiencyAggregator.Aggregate(records, HealerOf, "Drucilla", castCounts, EQDataStore.Instance);

      Assert.AreEqual(1, rows.Count);
      var row = rows[0];
      Assert.AreEqual(CompleteHealing, row.SpellName);
      Assert.AreEqual(2, row.CastCount);
      Assert.AreEqual(350, row.ManaCost);
      Assert.AreEqual(700, row.TotalManaSpent);
      Assert.AreEqual(3800, row.TotalAmount);
      Assert.AreEqual(2, row.HitCount);
      Assert.AreEqual(1900d, row.PerCast);
      Assert.AreEqual(3800d / 700d, row.PerMana, 0.0001);
    }

    [TestMethod]
    public void SkipsSpellWithNoObservedCasts()
    {
      // Total healing exists but the cast-count map has no entry for this spell —
      // can't compute a per-cast/per-mana rate, so the row is dropped rather than
      // showing a misleading divide-by-zero or 0-cast result.
      var records = new List<HealRecord> { Heal("Drucilla", CompleteHealing, 2000) };

      var rows = ManaEfficiencyAggregator.Aggregate(records, HealerOf, "Drucilla", new Dictionary<string, uint>(), EQDataStore.Instance);

      Assert.AreEqual(0, rows.Count);
    }

    [TestMethod]
    public void SkipsUnknownSpell_NoManaData()
    {
      var records = new List<HealRecord> { Heal("Drucilla", "Not A Real Spell Name", 2000) };
      var castCounts = new Dictionary<string, uint> { ["999999"] = 1 };

      var rows = ManaEfficiencyAggregator.Aggregate(records, HealerOf, "Drucilla", castCounts, EQDataStore.Instance);

      Assert.AreEqual(0, rows.Count);
    }

    [TestMethod]
    public void FiltersToRequestedCaster()
    {
      var records = new List<HealRecord>
      {
        Heal("Drucilla", CompleteHealing, 2000),
        Heal("Someoneelse", CompleteHealing, 5000),
      };
      var castCounts = new Dictionary<string, uint> { [CompleteHealingId] = 1 };

      var rows = ManaEfficiencyAggregator.Aggregate(records, HealerOf, "Drucilla", castCounts, EQDataStore.Instance);

      Assert.AreEqual(1, rows.Count);
      Assert.AreEqual(2000, rows[0].TotalAmount);
    }
  }
}
