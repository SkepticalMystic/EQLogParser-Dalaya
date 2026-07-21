using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace EQLogParser
{
  // Pure regex-alternation builder for "match any spell in this set" triggers.
  // Extracted from SpellPickerPanel.GetCategoryRegex (project_trigger_creation_wizard)
  // so both the modal SpellPickerDialog (AllModes category-regex mode) and the wizard's
  // dedicated TriggerWizardStepCategory share one implementation.
  internal static class CategoryRegexBuilder
  {
    internal readonly record struct Result(string Pattern, Dictionary<string, string> SpellNameLookup, string ErrorHint);

    internal static Result BuildCastMode(IEnumerable<SpellData> spells, string casterName)
    {
      var list = spells.ToList();
      if (list.Count == 0)
      {
        return new Result(null, null, "No spells match the current filters.");
      }

      // The (?<SpellName>...) group captures the spell name directly from the log line.
      var alt = string.Join("|", list.Select(s => Regex.Escape(s.Name)).Distinct().OrderBy(x => x));
      var pattern = string.IsNullOrEmpty(casterName)
        ? $@"{{S1}} begins casting (?<SpellName>{alt})\."
        : $@"{Regex.Escape(casterName)} begins casting (?<SpellName>{alt})\.";

      return new Result(pattern, null, null);
    }

    internal static Result BuildLandingMode(IEnumerable<SpellData> spells)
    {
      var landingSpells = spells
        .Select(s => (Text: s.LandsOnOther?.Trim(), s.Name))
        .Where(x => !string.IsNullOrEmpty(x.Text))
        .ToList();

      if (landingSpells.Count == 0)
      {
        return new Result(null, null, "No landing messages found for the filtered spells.");
      }

      // Build lookup before escaping so keys match the raw log text.
      var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (var (text, name) in landingSpells)
      {
        lookup.TryAdd(text, name);
      }

      var texts = landingSpells
        .Select(x => Regex.Escape(x.Text))
        .Distinct()
        .OrderBy(x => x)
        .ToList();

      // (?<SpellName>...) captures the landing text; TriggerProcessor resolves it to
      // the spell name via SpellNameLookup at match time.
      var pattern = $"(?<SpellName>{string.Join("|", texts)})";
      return new Result(pattern, lookup, null);
    }
  }
}
