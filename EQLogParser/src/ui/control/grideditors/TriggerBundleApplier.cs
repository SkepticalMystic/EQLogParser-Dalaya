namespace EQLogParser
{
  // Shared field-mapping for spell-picker bundle/category-regex results onto a trigger.
  // Extracted from PatternEditor's bundle handling (project_trigger_creation_wizard
  // Phase 3) so both the existing "regenerate an existing trigger's pattern" path
  // (PatternEditor, via a live TriggerPropertyModel) and the new "create a fresh
  // trigger directly from a spell/category" path (the wizard, via a plain Trigger
  // with no PropertyGrid involved) use one implementation.
  //
  // Sets EnableTimer explicitly (TriggerUtil.Copy normally derives it from TimerType
  // at Save time) since the wizard's creation path persists straight to TriggerNode
  // without ever going through TriggerUtil.Copy.
  internal static class TriggerBundleApplier
  {
    internal static void ApplyBundle(Trigger trigger, SpellPickerDialog.TriggerBundle bundle)
    {
      trigger.Pattern                   = bundle.Pattern;
      trigger.UseRegex                  = bundle.UseRegex;
      trigger.PreviousPattern           = bundle.PreviousPattern;
      trigger.PreviousLineWindowSeconds = bundle.PreviousLineWindowSeconds;
      trigger.EnableTimer               = true;
      trigger.TimerType                 = bundle.TimerType;
      trigger.DurationSeconds           = bundle.DurationSeconds;
      trigger.EndEarlyPattern           = bundle.EndEarlyPattern;
      trigger.EndEarlyPattern2          = bundle.EndEarlyPattern2;
      trigger.AltTimerName              = bundle.AltTimerName;

      // Auto-fill the trigger's timer icon from the spell's own gem icon (SpellIconCache)
      // so the user doesn't have to browse for one via the Icon field manually.
      if (bundle.IconSource != null)
      {
        trigger.IconSource = bundle.IconSource;
      }

      if (bundle.OverlayId != null && !trigger.SelectedOverlays.Contains(bundle.OverlayId))
      {
        trigger.SelectedOverlays.Add(bundle.OverlayId);
      }
    }

    internal static void ApplyCategoryRegex(Trigger trigger, SpellPickerDialog.CategoryRegex categoryRegex)
    {
      trigger.Pattern         = categoryRegex.Pattern;
      trigger.UseRegex        = true;
      trigger.SpellNameLookup = categoryRegex.SpellNameLookup;
    }
  }
}
