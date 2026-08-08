using System;
using System.Collections.Generic;
using System.Linq;

namespace EQLogParser
{
  // One row in the Mana Efficiency table. CastCount comes from SpellCountBuilder's
  // per-player cast tracking (spells with no "begin casting" log line, e.g. many
  // instant-cast effects, are not observed there and so never produce a row here).
  // ManaCost is SpellData.Mana; rows are skipped entirely when it's 0 (free/no-mana
  // effects, procs, AA-granted casts) since a per-mana rate would be meaningless.
  internal class ManaEfficiencyRow
  {
    public string SpellName { get; init; }
    public int CastCount { get; init; }
    public int ManaCost { get; init; }
    public long TotalManaSpent { get; init; }
    public long TotalAmount { get; init; }
    public int HitCount { get; init; }
    public double PerCast { get; init; }
    public double PerMana { get; init; }
  }

  // Pure-function aggregator. Filters a damage- or heal-record stream to a single
  // player's own casts, groups by spell, and joins the observed total against that
  // spell's mana cost and the player's observed cast count for the same selection.
  // UI is a thin presentation layer over this output; tests assert against this
  // output directly. See BACKLOG "Mana-efficiency analyzer".
  internal static class ManaEfficiencyAggregator
  {
    public static List<ManaEfficiencyRow> Aggregate(
      IEnumerable<HitRecord> records,
      Func<HitRecord, string> casterSelector,
      string playerName,
      IReadOnlyDictionary<string, uint> castCounts,
      EQDataStore dataStore)
    {
      if (records == null || casterSelector == null || string.IsNullOrEmpty(playerName) || dataStore == null)
      {
        return [];
      }

      var bySpell = records
        .Where(r => r != null && !string.IsNullOrEmpty(r.SubType)
                    && string.Equals(casterSelector(r), playerName, StringComparison.Ordinal))
        .GroupBy(r => r.SubType);

      var rows = new List<ManaEfficiencyRow>();
      foreach (var group in bySpell)
      {
        long sum = 0;
        var hitCount = 0;
        foreach (var rec in group)
        {
          sum += rec.Total;
          hitCount++;
        }
        if (sum <= 0) continue;

        var spellData = dataStore.GetSpellByAbbrv(group.Key);
        if (spellData is not { Mana: > 0 }) continue;

        var casts = castCounts != null && castCounts.TryGetValue(spellData.Id, out var c) ? (int)c : 0;
        if (casts <= 0) continue;

        var totalMana = (long)casts * spellData.Mana;
        rows.Add(new ManaEfficiencyRow
        {
          SpellName = group.Key,
          CastCount = casts,
          ManaCost = spellData.Mana,
          TotalManaSpent = totalMana,
          TotalAmount = sum,
          HitCount = hitCount,
          PerCast = sum / (double)casts,
          PerMana = sum / (double)totalMana
        });
      }

      rows.Sort((a, b) => b.PerMana.CompareTo(a.PerMana));
      return rows;
    }
  }
}
