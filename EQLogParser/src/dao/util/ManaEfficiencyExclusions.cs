using System;
using System.Collections.Generic;
using System.Linq;

namespace EQLogParser
{
  // Per-server list of spell names the user has excluded from the Mana Efficiency
  // view -- item clicks and other casts whose logged "begin casting" line can't be
  // distinguished from a real memmed cast, so SpellData.Mana over-bills them.
  // Stored as a single '|'-delimited setting (spell names contain ':' and spaces
  // but never '|'). Shared by the Damage and Healing views -- a clicky is a clicky
  // either way. ConfigUtil is already scoped per server.
  internal static class ManaEfficiencyExclusions
  {
    private const string Key = "ManaEfficiencyExcludedSpells";
    private const char Delim = '|';

    public static IReadOnlySet<string> Get()
    {
      var raw = ConfigUtil.GetSetting(Key);
      var set = new HashSet<string>(StringComparer.Ordinal);
      if (!string.IsNullOrEmpty(raw))
      {
        foreach (var name in raw.Split(Delim, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
          set.Add(name);
        }
      }

      return set;
    }

    public static bool IsExcluded(string spellName) =>
      !string.IsNullOrEmpty(spellName) && Get().Contains(spellName);

    // Adds or removes a spell name; returns the new excluded state.
    public static bool Toggle(string spellName)
    {
      if (string.IsNullOrEmpty(spellName))
      {
        return false;
      }

      var set = new HashSet<string>(Get(), StringComparer.Ordinal);
      var nowExcluded = set.Add(spellName);
      if (!nowExcluded)
      {
        set.Remove(spellName);
      }

      ConfigUtil.SetSetting(Key, string.Join(Delim, set.OrderBy(n => n, StringComparer.Ordinal)));
      return nowExcluded;
    }
  }
}
