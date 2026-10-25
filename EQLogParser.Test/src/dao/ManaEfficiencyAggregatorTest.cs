using System.Collections.Generic;
using System.Linq;
using EQLogParser;

namespace EQLogParserTest
{
  // Tests for ManaEfficiencyAggregator. Uses the real EQDataStore.Instance (spells.txt
  // + spell-effects.json loaded from the test output directory's data\ folder) so
  // spell.Mana lookups and SPA-153 autocast slots reflect shipped data. Records and
  // cast-counts are synthesized in-memory.
  [TestClass]
  public class ManaEfficiencyAggregatorTest
  {
    // Complete Healing (id 13): confirmed 350 mana in data/spells.txt.
    private const string CompleteHealing = "Complete Healing";
    private const string CompleteHealingId = "13";

    // Runic: Grip of Kaezul (id 3996, 745 mana): SPA-153 autocasts Relic: Hand of
    // Kaezul (2103) and Relic: Spirit of Kaezul (1068). The cast logs under the
    // parent; the damage ticks log under the two child names.
    private const string GripId = "3996";
    private const string GripName = "Runic: Grip of Kaezul";
    private const string HandName = "Relic: Hand of Kaezul";
    private const string SpiritName = "Relic: Spirit of Kaezul";

    private static HealRecord Heal(string healer, string spell, uint total) => new()
    {
      Type = Labels.Heal,
      Healer = healer,
      Healed = healer,
      SubType = spell,
      Total = total,
      ModifiersMask = -1
    };

    private static DamageRecord Dmg(string attacker, string spell, uint total) => new()
    {
      Type = Labels.Dot,
      Attacker = attacker,
      Defender = "Target",
      SubType = spell,
      Total = total,
      ModifiersMask = -1
    };

    private static string HealerOf(HitRecord r) => ((HealRecord)r).Healer;
    private static string AttackerOf(HitRecord r) => ((DamageRecord)r).Attacker;

    private static ManaEfficiencyResult Aggregate(
      IEnumerable<HitRecord> records, System.Func<HitRecord, string> caster, string player,
      IReadOnlyDictionary<string, uint> castCounts, long playerTotal = 0,
      IReadOnlySet<string> excluded = null) =>
      ManaEfficiencyAggregator.Aggregate(records, caster, player, castCounts, EQDataStore.Instance, playerTotal, excluded);

    [TestMethod]
    public void EmptyInputs_EmptyOutput()
    {
      var result = Aggregate(new List<HealRecord>(), HealerOf, "Drucilla", null);
      Assert.AreEqual(0, result.Rows.Count);
      Assert.AreEqual(0, result.TotalManaSpent);
      Assert.IsNull(result.OverallPerMana);
    }

    [TestMethod]
    public void NullInputs_HandledDefensively()
    {
      Assert.AreEqual(0, Aggregate(null, HealerOf, "X", null).Rows.Count);
      Assert.AreEqual(0, Aggregate([], null, "X", null).Rows.Count);
      Assert.AreEqual(0, Aggregate([], HealerOf, null, null).Rows.Count);
      Assert.AreEqual(0, ManaEfficiencyAggregator.Aggregate([], HealerOf, "X", null, null, 0).Rows.Count);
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

      var result = Aggregate(records, HealerOf, "Drucilla", castCounts, playerTotal: 3800);

      Assert.AreEqual(1, result.Rows.Count);
      var row = result.Rows[0];
      Assert.AreEqual(CompleteHealing, row.SpellName);
      Assert.AreEqual(2, row.CastCount);
      Assert.AreEqual(350, row.ManaCost);
      Assert.AreEqual(700, row.TotalManaSpent);
      Assert.AreEqual(3800, row.TotalAmount);
      Assert.AreEqual(2, row.HitCount);
      Assert.AreEqual(1900d, row.PerCast);
      Assert.AreEqual(3800d / 700d, row.PerMana.Value, 0.0001);
      Assert.AreEqual(1.0, row.ShareOfTotal, 0.0001);

      Assert.AreEqual(700, result.TotalManaSpent);
      Assert.AreEqual(3800, result.CoveredAmount);
      Assert.AreEqual(3800d / 700d, result.OverallPerMana.Value, 0.0001);
      Assert.AreEqual(1.0, result.Coverage, 0.0001);
    }

    [TestMethod]
    public void SpellWithNoObservedCasts_ShownWithoutARate()
    {
      // Total healing exists but the cast-count map has no entry — the spellbook
      // mana cost can still be shown, but nothing that needs a cast count
      // (Mana Spent / per-cast / per-mana) is, and the source must not vanish.
      var records = new List<HealRecord> { Heal("Drucilla", CompleteHealing, 2000) };

      var result = Aggregate(records, HealerOf, "Drucilla", new Dictionary<string, uint>(), playerTotal: 2000);

      Assert.AreEqual(1, result.Rows.Count);
      var row = result.Rows[0];
      Assert.AreEqual(CompleteHealing, row.SpellName);
      Assert.AreEqual(2000, row.TotalAmount);
      Assert.IsNull(row.CastCount);
      Assert.AreEqual(350, row.ManaCost);
      Assert.IsNull(row.TotalManaSpent);
      Assert.IsNull(row.PerCast);
      Assert.IsNull(row.PerMana);
      Assert.AreEqual(0, result.TotalManaSpent);
      Assert.IsNull(result.OverallPerMana);
    }

    [TestMethod]
    public void UnknownSpell_RowShown_ManaUnresolved()
    {
      var records = new List<HealRecord> { Heal("Drucilla", "Not A Real Spell Name", 2000) };
      var castCounts = new Dictionary<string, uint> { ["999999"] = 1 };

      var result = Aggregate(records, HealerOf, "Drucilla", castCounts, playerTotal: 2000);

      Assert.AreEqual(1, result.Rows.Count);
      Assert.IsNull(result.Rows[0].ManaCost);
      Assert.IsFalse(result.Rows[0].NoManaData, "unresolved lookup is not the same as a known 0-mana spell");
    }

    [TestMethod]
    public void ExcludedSpell_RowShown_NotCountedInTotals()
    {
      var records = new List<HealRecord>
      {
        Heal("Drucilla", CompleteHealing, 2000),
        Heal("Drucilla", CompleteHealing, 2000),
      };
      var castCounts = new Dictionary<string, uint> { [CompleteHealingId] = 2 };
      var excluded = (IReadOnlySet<string>)new HashSet<string> { CompleteHealing };

      var result = Aggregate(records, HealerOf, "Drucilla", castCounts, playerTotal: 4000, excluded: excluded);

      Assert.AreEqual(1, result.Rows.Count);
      Assert.IsTrue(result.Rows[0].Excluded);
      Assert.IsNull(result.Rows[0].ManaCost);
      Assert.IsNull(result.Rows[0].PerMana);
      Assert.AreEqual(0, result.TotalManaSpent);
      Assert.IsNull(result.OverallPerMana);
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

      var result = Aggregate(records, HealerOf, "Drucilla", castCounts, playerTotal: 2000);

      Assert.AreEqual(1, result.Rows.Count);
      Assert.AreEqual(2000, result.Rows[0].TotalAmount);
    }

    [TestMethod]
    public void SortOrder_KnownRateFirst_ThenNull_ThenExcluded()
    {
      // Complete Healing: priced. Superior Healing (id 9, 250 mana): priced but
      // worse per-mana. A no-cast spell: null rate. An excluded spell: last.
      var records = new List<HealRecord>
      {
        Heal("Drucilla", CompleteHealing, 4000),        // 4000 / (1*350) = 11.4 per mana
        Heal("Drucilla", "Superior Healing", 1000),     // 1000 / (1*250) = 4.0 per mana
        Heal("Drucilla", "Chloroplast", 900),           // no cast entry -> null
        Heal("Drucilla", "Sylvan Infusion", 5000),      // excluded
      };
      var castCounts = new Dictionary<string, uint>
      {
        [CompleteHealingId] = 1,
        ["9"] = 1,
      };
      var excluded = (IReadOnlySet<string>)new HashSet<string> { "Sylvan Infusion" };

      var result = Aggregate(records, HealerOf, "Drucilla", castCounts, playerTotal: 10900, excluded: excluded);

      var names = result.Rows.Select(r => r.SpellName).ToList();
      Assert.AreEqual(CompleteHealing, names[0]);
      Assert.AreEqual("Superior Healing", names[1]);
      Assert.AreEqual("Chloroplast", names[2]);
      Assert.AreEqual("Sylvan Infusion", names[3]);
    }

    // --- SPA-153 combined-spell folding ---------------------------------------

    [TestMethod]
    public void CombinedSpell_FoldsChildDamageIntoParentRow()
    {
      var records = new List<DamageRecord>
      {
        Dmg("Ezran", HandName, 1555),
        Dmg("Ezran", HandName, 3111),
        Dmg("Ezran", SpiritName, 1555),
        Dmg("Ezran", SpiritName, 3111),
      };
      var castCounts = new Dictionary<string, uint> { [GripId] = 2 };

      var result = Aggregate(records, AttackerOf, "Ezran", castCounts, playerTotal: 9332);

      Assert.AreEqual(1, result.Rows.Count, "children fold into one synthetic parent row");
      var row = result.Rows[0];
      Assert.AreEqual(GripName, row.SpellName);
      Assert.AreEqual(2, row.CastCount);
      Assert.AreEqual(745, row.ManaCost);
      Assert.AreEqual(1490, row.TotalManaSpent);
      Assert.AreEqual(9332, row.TotalAmount);
      Assert.AreEqual(4, row.HitCount);
      CollectionAssert.AreEquivalent(new[] { HandName, SpiritName }, row.Components.ToList());
      Assert.IsFalse(result.Rows.Any(r => r.SpellName == HandName || r.SpellName == SpiritName));
    }

    [TestMethod]
    public void CombinedSpell_ParentNotCast_ChildShownStandalone()
    {
      var records = new List<DamageRecord> { Dmg("Ezran", HandName, 1555) };

      // Grip not in castCounts -> no fold, Hand shows on its own (blank mana, since
      // it has no begin-casting line of its own here).
      var result = Aggregate(records, AttackerOf, "Ezran", new Dictionary<string, uint>(), playerTotal: 1555);

      Assert.AreEqual(1, result.Rows.Count);
      Assert.AreEqual(HandName, result.Rows[0].SpellName);
      Assert.AreEqual(0, result.Rows[0].Components.Count);
    }

    [TestMethod]
    public void CombinedSpell_ZeroChildDamage_StillShowsWastedMana()
    {
      // Grip cast but every child tick resisted (no damage records).
      var castCounts = new Dictionary<string, uint> { [GripId] = 3 };

      var result = Aggregate(new List<DamageRecord>(), AttackerOf, "Ezran", castCounts, playerTotal: 0);

      Assert.AreEqual(1, result.Rows.Count);
      var row = result.Rows[0];
      Assert.AreEqual(GripName, row.SpellName);
      Assert.AreEqual(3, row.CastCount);
      Assert.AreEqual(2235, row.TotalManaSpent);
      Assert.AreEqual(0, row.TotalAmount);
      Assert.AreEqual(0d, row.PerMana);
    }
  }
}
