using System.Collections.Generic;
using System.Windows;

namespace EQLogParser
{
  // Trigger spell picker (project-trigger-spell-picker Phases 1-5; extracted into
  // SpellPickerPanel in project_trigger_creation_wizard Phase 3). Thin modal wrapper
  // around SpellPickerPanel — owns the window chrome and the Insert/Cancel action bar;
  // all filtering/mode logic lives in the panel so it can also be embedded directly in
  // the trigger-creation wizard's Spell Timer / Category Trigger steps.
  public partial class SpellPickerDialog
  {
    // Insert mode: the chosen message text, valid when IsOkClicked && BundleResult == null.
    public string SelectedText { get; private set; }
    public bool IsOkClicked { get; private set; }

    // Bundle mode (P4/P5): all fields needed to configure the current trigger.
    // Non-null only when the user clicked Generate in bundle mode.
    public record TriggerBundle(
      string Pattern,
      bool UseRegex,
      string PreviousPattern,
      double PreviousLineWindowSeconds,
      int TimerType,
      double DurationSeconds,
      string EndEarlyPattern,
      string EndEarlyPattern2,
      string AltTimerName,
      string OverlayId,
      string IconSource = null
    );

    public TriggerBundle BundleResult { get; private set; }

    // Category regex mode (P5): only Pattern is returned; caller sets UseRegex = true.
    // SpellNameLookup is non-null for landing-mode triggers only: maps each matched
    // "lands on other" text back to the canonical spell name for {SpellName} substitution.
    public record CategoryRegex(string Pattern, Dictionary<string, string> SpellNameLookup = null);
    public CategoryRegex CategoryRegexResult { get; private set; }

    public SpellPickerDialog(bool enableBundleMode = false)
    {
      ThemeConfig.SetCurrentTheme(this);
      InitializeComponent();
      Owner = MainActions.GetOwner();

      spellPickerPanel.Initialize(enableBundleMode ? SpellPickerMode.AllModes : SpellPickerMode.InsertOnly);
      spellPickerPanel.ModeVisualsChanged += () =>
        insertButton.Content = spellPickerPanel.CurrentResultMode == SpellPickerResultMode.Insert ? "Insert" : "Generate";
      spellPickerPanel.ResultRequested += () => TryConfirm();
    }

    private void InsertClick(object sender, RoutedEventArgs e) => TryConfirm();

    private void CancelClick(object sender, RoutedEventArgs e)
    {
      IsOkClicked = false;
      Close();
    }

    private void TryConfirm()
    {
      switch (spellPickerPanel.CurrentResultMode)
      {
        case SpellPickerResultMode.CategoryRegex:
          if (spellPickerPanel.GetCategoryRegex() is { } categoryRegex)
          {
            CategoryRegexResult = categoryRegex;
            IsOkClicked = true;
            Close();
          }
          break;
        case SpellPickerResultMode.Bundle:
          if (spellPickerPanel.GetBundle() is { } bundle)
          {
            BundleResult = bundle;
            IsOkClicked = true;
            Close();
          }
          break;
        default:
          if (spellPickerPanel.GetInsertText() is { } text)
          {
            SelectedText = text;
            IsOkClicked = true;
            Close();
          }
          break;
      }
    }
  }
}
