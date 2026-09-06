using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace EQLogParser
{
  // Resolves "combined" spells: a single cast that fires other spells via SPA 153
  // (Autocast) effect slots. On Dalaya the cast logs under the parent's name and
  // costs the parent's mana, while the damage/heal ticks log under the *child*
  // spell names -- e.g. "Runic: Grip of Kaezul" casts "Relic: Hand of Kaezul" +
  // "Relic: Spirit of Kaezul"; "Runic: Cataclysm" casts "Cataclysm: Flood"; the
  // druid HoT "Runic: Cascading Vim" casts "Relic: Sihala's Empathy".
  //
  // Consumers use the Plan to attribute child-named records back to the parent so
  // a per-cast / per-mana rate can be computed against the real cast count and
  // mana cost. A child claimed by more than one *cast* parent in the same
  // selection is ambiguous and deliberately left unmapped (correct-or-abstain).
  //
  // Data-driven: nothing here is keyed to a specific spell. Any cast spell with a
  // SPA-153 slot is a parent. Non-153 triggers (SPA 85 add-proc, SPA 340
  // chance-to-cast) are out of scope -- those are probabilistic proc mechanics,
  // not deterministic cast-time bundles.
  internal static class AutocastCombiner
  {
    private const int SpaAutocast = 153;

    // Aggregation bucket for one combined-spell parent. Amount/Hits/ComponentNames
    // are filled in by the consumer as it walks the record stream.
    internal sealed class CombinedParent
    {
      public string Name { get; init; }
      public int Mana { get; init; }
      public int CastCount { get; init; }
      public long Amount { get; set; }
      public int Hits { get; set; }
      public SortedSet<string> ComponentNames { get; } = new(StringComparer.Ordinal);
    }

    internal sealed class Plan
    {
      // Child SubType (spell Name and NameAbbrv) -> parent spell Name, only for
      // children autocast by exactly one cast parent in this selection.
      public Dictionary<string, string> ChildToParent { get; } = new(StringComparer.Ordinal);

      // Parent spell Name -> its aggregation bucket. Every cast SPA-153 spell is
      // here, even if none of its children produced an observed record.
      public Dictionary<string, CombinedParent> Parents { get; } = new(StringComparer.Ordinal);

      public bool IsEmpty => Parents.Count == 0;
    }

    // Builds the fold plan from the player's observed per-spell cast counts
    // (keyed by SpellData.Id, as produced by SpellCountBuilder).
    public static Plan Build(IReadOnlyDictionary<string, uint> castCounts, EQDataStore dataStore)
    {
      var plan = new Plan();
      if (castCounts == null || dataStore == null)
      {
        return plan;
      }

      // child SubType key -> set of parent Names (among cast spells) that autocast it
      var claims = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
      var childKeysByParent = new Dictionary<string, List<string>>(StringComparer.Ordinal);

      foreach (var (id, count) in castCounts)
      {
        if (count == 0 || !int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idNum))
        {
          continue;
        }

        var effects = dataStore.GetSpellEffects(id);
        var parentSpell = dataStore.GetSpellById(idNum);
        if (effects?.Slots == null || parentSpell == null || string.IsNullOrEmpty(parentSpell.Name))
        {
          continue;
        }

        var childIds = effects.Slots
          .Where(s => s.Spa == SpaAutocast && s.Base1 > 0)
          .Select(s => s.Base1)
          .Distinct()
          .ToList();
        if (childIds.Count == 0)
        {
          continue;
        }

        var parentName = parentSpell.Name;
        plan.Parents[parentName] = new CombinedParent
        {
          Name = parentName,
          Mana = parentSpell.Mana,
          CastCount = (int)count
        };

        var keys = new List<string>();
        foreach (var childId in childIds)
        {
          var child = dataStore.GetSpellById(childId);
          if (child == null)
          {
            continue;
          }

          foreach (var key in ChildKeys(child))
          {
            keys.Add(key);
            if (!claims.TryGetValue(key, out var set))
            {
              claims[key] = set = new HashSet<string>(StringComparer.Ordinal);
            }
            set.Add(parentName);
          }
        }

        childKeysByParent[parentName] = keys;
      }

      // Keep only child links that exactly one cast parent claims.
      foreach (var (parentName, keys) in childKeysByParent)
      {
        foreach (var key in keys)
        {
          if (claims.TryGetValue(key, out var set) && set.Count == 1)
          {
            plan.ChildToParent[key] = parentName;
          }
        }
      }

      return plan;
    }

    private static IEnumerable<string> ChildKeys(SpellData child)
    {
      if (!string.IsNullOrEmpty(child.Name))
      {
        yield return child.Name;
      }

      if (!string.IsNullOrEmpty(child.NameAbbrv) && !string.Equals(child.NameAbbrv, child.Name, StringComparison.Ordinal))
      {
        yield return child.NameAbbrv;
      }
    }
  }
}
