using System;
using System.Collections.Generic;
using System.Linq;

namespace EQLogParser
{
  // One row in the Mana Efficiency table.
  //
  // TotalAmount / HitCount / ShareOfTotal are always populated from observed
  // damage/heal records. The mana-derived fields (CastCount, ManaCost,
  // TotalManaSpent, PerCast, PerMana) are nullable: a spell that dealt damage but
  // whose cast count or mana cost can't be trusted -- item clicks, AA-granted
  // casts, spells missing from spells.txt, user-excluded spells -- still gets a
  // row so the damage source is never hidden, just with blank mana columns
  // instead of a fabricated rate.
  //
  // Components is non-empty only for synthetic "combined spell" rows (see
  // AutocastCombiner): e.g. one "Runic: Grip of Kaezul" row priced at the
  // parent's mana, aggregating what its SPA-153 children logged under their own
  // names.
  internal class ManaEfficiencyRow
  {
    public string SpellName { get; init; }
    public long TotalAmount { get; init; }
    public int HitCount { get; init; }
    public double ShareOfTotal { get; init; }
    public int? CastCount { get; init; }
    public int? ManaCost { get; init; }
    public long? TotalManaSpent { get; init; }
    public double? PerCast { get; init; }
    public double? PerMana { get; init; }
    public bool Excluded { get; init; }
    public bool NoManaData { get; init; }
    public IReadOnlyList<string> Components { get; init; } = [];
  }

  // Summary totals for the header strip. TotalManaSpent / CoveredAmount count only
  // rows with a trustworthy PerMana (mana + casts both known, not excluded), so
  // OverallPerMana is an honest blended rate. Coverage is the fraction of the
  // player's entire damage/heal output that those priced rows explain.
  internal class ManaEfficiencyResult
  {
    public List<ManaEfficiencyRow> Rows { get; init; } = [];
    public long TotalManaSpent { get; init; }
    public long CoveredAmount { get; init; }
    public long PlayerTotalAmount { get; init; }
    public double? OverallPerMana => TotalManaSpent > 0 ? CoveredAmount / (double)TotalManaSpent : null;
    public double Coverage => PlayerTotalAmount > 0 ? CoveredAmount / (double)PlayerTotalAmount : 0;
  }

  // Display order: active rows before user-excluded ones; then Dmg/Mana
  // descending with unknown (null) rates last; then raw amount so no-mana rows
  // still sort sensibly among themselves. Reused by the grid's SortComparer so a
  // user re-sort keeps the same null/excluded placement.
  internal sealed class ManaEfficiencyRowComparer : IComparer<ManaEfficiencyRow>
  {
    public static readonly ManaEfficiencyRowComparer Instance = new();

    public int Compare(ManaEfficiencyRow a, ManaEfficiencyRow b)
    {
      if (ReferenceEquals(a, b)) return 0;
      if (a == null) return 1;
      if (b == null) return -1;
      if (a.Excluded != b.Excluded) return a.Excluded ? 1 : -1;

      var ap = a.PerMana;
      var bp = b.PerMana;
      if (ap.HasValue && bp.HasValue && ap.Value != bp.Value) return bp.Value.CompareTo(ap.Value);
      if (ap.HasValue != bp.HasValue) return ap.HasValue ? -1 : 1;

      return b.TotalAmount.CompareTo(a.TotalAmount);
    }
  }

  // Pure-function aggregator. Filters a damage- or heal-record stream to a single
  // player's own casts, groups by spell, folds combined-spell children into their
  // parent, and joins each spell's observed total against its mana cost and the
  // player's observed cast count for the same selection. The UI is a thin
  // presentation layer over ManaEfficiencyResult; tests assert against it
  // directly.
  internal static class ManaEfficiencyAggregator
  {
    public static ManaEfficiencyResult Aggregate(
      IEnumerable<HitRecord> records,
      Func<HitRecord, string> casterSelector,
      string playerName,
      IReadOnlyDictionary<string, uint> castCounts,
      EQDataStore dataStore,
      long playerTotalAmount,
      IReadOnlySet<string> excludedSpells = null)
    {
      var playerTotal = Math.Max(playerTotalAmount, 0);
      if (records == null || casterSelector == null || string.IsNullOrEmpty(playerName) || dataStore == null)
      {
        return new ManaEfficiencyResult { PlayerTotalAmount = playerTotal };
      }

      excludedSpells ??= new HashSet<string>();

      // spell SubType -> (summed amount, record count) for this player, this selection
      var observed = new Dictionary<string, (long Sum, int Hits)>(StringComparer.Ordinal);
      foreach (var rec in records)
      {
        if (rec == null || string.IsNullOrEmpty(rec.SubType)
            || !string.Equals(casterSelector(rec), playerName, StringComparison.Ordinal))
        {
          continue;
        }

        observed.TryGetValue(rec.SubType, out var acc);
        observed[rec.SubType] = (acc.Sum + rec.Total, acc.Hits + 1);
      }

      var plan = AutocastCombiner.Build(castCounts, dataStore);
      var rows = new List<ManaEfficiencyRow>();

      foreach (var (subType, acc) in observed)
      {
        if (acc.Sum <= 0)
        {
          continue;
        }

        // Fold child-named records into their combined-spell parent...
        if (plan.ChildToParent.TryGetValue(subType, out var parentName)
            && plan.Parents.TryGetValue(parentName, out var childParent))
        {
          childParent.Amount += acc.Sum;
          childParent.Hits += acc.Hits;
          childParent.ComponentNames.Add(subType);
          continue;
        }

        // ...and fold a parent's own-named records (e.g. its direct-damage slot)
        // into the same bucket.
        if (plan.Parents.TryGetValue(subType, out var selfParent))
        {
          selfParent.Amount += acc.Sum;
          selfParent.Hits += acc.Hits;
          continue;
        }

        rows.Add(BuildRow(subType, acc.Sum, acc.Hits, dataStore.GetSpellByAbbrv(subType),
          castCounts, excludedSpells, playerTotal, components: []));
      }

      // Synthetic row per combined-spell parent, even if no child produced a
      // record (all resisted) -- surfaces wasted mana.
      foreach (var parent in plan.Parents.Values)
      {
        rows.Add(BuildRow(parent.Name, parent.Amount, parent.Hits, spellData: null,
          castCounts: null, excludedSpells, playerTotal,
          components: parent.ComponentNames.ToList(),
          overrideCastCount: parent.CastCount,
          overrideManaCost: parent.Mana));
      }

      rows.Sort(ManaEfficiencyRowComparer.Instance);

      long manaSpent = 0;
      long covered = 0;
      foreach (var row in rows)
      {
        if (!row.Excluded && row.PerMana.HasValue)
        {
          manaSpent += row.TotalManaSpent!.Value;
          covered += row.TotalAmount;
        }
      }

      return new ManaEfficiencyResult
      {
        Rows = rows,
        TotalManaSpent = manaSpent,
        CoveredAmount = covered,
        PlayerTotalAmount = playerTotal
      };
    }

    private static ManaEfficiencyRow BuildRow(
      string spellName, long sum, int hits, SpellData spellData,
      IReadOnlyDictionary<string, uint> castCounts, IReadOnlySet<string> excludedSpells,
      long playerTotal, IReadOnlyList<string> components,
      int? overrideCastCount = null, int? overrideManaCost = null)
    {
      var excluded = excludedSpells.Contains(spellName);

      int? casts = overrideCastCount;
      if (casts == null && spellData != null && castCounts != null
          && castCounts.TryGetValue(spellData.Id, out var c) && c > 0)
      {
        casts = (int)c;
      }

      var rawMana = overrideManaCost ?? spellData?.Mana ?? 0;
      var noManaData = !excluded && rawMana <= 0 && (overrideManaCost != null || spellData != null);
      int? manaCost = excluded || rawMana <= 0 ? null : rawMana;

      long? totalManaSpent = casts is > 0 && manaCost is > 0 ? (long)casts.Value * manaCost.Value : null;
      double? perCast = casts is > 0 ? sum / (double)casts.Value : null;
      double? perMana = totalManaSpent is > 0 ? sum / (double)totalManaSpent.Value : null;

      return new ManaEfficiencyRow
      {
        SpellName = spellName,
        TotalAmount = sum,
        HitCount = hits,
        ShareOfTotal = playerTotal > 0 ? sum / (double)playerTotal : 0,
        CastCount = casts,
        ManaCost = manaCost,
        TotalManaSpent = totalManaSpent,
        PerCast = perCast,
        PerMana = perMana,
        Excluded = excluded,
        NoManaData = noManaData,
        Components = components ?? []
      };
    }
  }
}
