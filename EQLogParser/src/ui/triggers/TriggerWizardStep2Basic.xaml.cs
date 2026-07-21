using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace EQLogParser
{
  // Curated creation form for Text Trigger / Timer Trigger (project_trigger_creation_wizard
  // Phase 2). Deliberately NOT a filtered PropertyGrid — PropertyGridUtil.EnableCategories
  // only toggles whole categories, and Name/Pattern/Display Text/Overlay all share one
  // "Basic Trigger Options" category alongside a dozen unrelated fields. This is a small,
  // standalone form instead, bound directly to plain controls and written into a freshly
  // created TriggerNode at Populate() time.
  public partial class TriggerWizardStep2Basic
  {
    internal event Action ValidityChanged;

    private TriggerWizardPanel.WizardType _type;

    private sealed record OverlayOption(string Id, string Name)
    {
      public override string ToString() => Name;
    }

    public TriggerWizardStep2Basic()
    {
      InitializeComponent();

      // Pattern is set via the control's DependencyProperty (typing or the "Spell..."
      // button), not the TextChanged event this form otherwise validates from.
      System.ComponentModel.DependencyPropertyDescriptor
        .FromProperty(PatternInputControl.PatternProperty, typeof(PatternInputControl))
        .AddValueChanged(patternInput, (_, _) => ValidityChanged?.Invoke());
    }

    internal async System.Threading.Tasks.Task SetType(TriggerWizardPanel.WizardType type)
    {
      _type = type;
      var isTimer = type == TriggerWizardPanel.WizardType.Timer;

      durationLabel.Visibility = isTimer ? Visibility.Visible : Visibility.Collapsed;
      durationBox.Visibility = isTimer ? Visibility.Visible : Visibility.Collapsed;
      endEarlyLabel.Visibility = isTimer ? Visibility.Visible : Visibility.Collapsed;
      endEarlyPatternInput.Visibility = isTimer ? Visibility.Visible : Visibility.Collapsed;

      overlayCombo.Items.Clear();
      overlayCombo.Items.Add(new OverlayOption(null, "(none)"));
      var all = await TriggerStateDB.Instance.GetAllOverlays();
      var filtered = all.Where(o => isTimer ? o.OverlayData.IsTimerOverlay : o.OverlayData.IsTextOverlay);
      foreach (var overlay in filtered)
      {
        overlayCombo.Items.Add(new OverlayOption(overlay.Id, overlay.Name));
      }

      overlayCombo.SelectedIndex = 0;
    }

    internal bool IsValid =>
      !string.IsNullOrWhiteSpace(nameBox.Text) &&
      !string.IsNullOrWhiteSpace(patternInput.Pattern) &&
      (_type != TriggerWizardPanel.WizardType.Timer || (double.TryParse(durationBox.Text, out var seconds) && seconds > 0));

    internal string TriggerName => nameBox.Text.Trim();

    internal void Populate(TriggerNode node)
    {
      node.TriggerData.Pattern = patternInput.Pattern;
      node.TriggerData.UseRegex = patternInput.UseRegex;
      node.TriggerData.TextToDisplay = displayTextBox.Text;

      if (overlayCombo.SelectedItem is OverlayOption { Id: { } overlayId })
      {
        node.TriggerData.SelectedOverlays = [overlayId];
      }

      if (_type == TriggerWizardPanel.WizardType.Timer)
      {
        node.TriggerData.EnableTimer = true;
        node.TriggerData.TimerType = 1;
        node.TriggerData.DurationSeconds = double.TryParse(durationBox.Text, out var seconds) ? seconds : 0;
        node.TriggerData.EndEarlyPattern = endEarlyPatternInput.Pattern;
        node.TriggerData.EndUseRegex = endEarlyPatternInput.UseRegex;
      }
    }

    private void FieldChanged(object sender, TextChangedEventArgs e) => ValidityChanged?.Invoke();
  }
}
