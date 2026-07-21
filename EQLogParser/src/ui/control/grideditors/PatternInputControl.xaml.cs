using log4net;
using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace EQLogParser
{
  // Pattern text + "Use Regex" + "Spell..." button, extracted from PatternEditor so it
  // can be hosted both inside a Syncfusion PropertyGrid (via PatternEditor, unchanged
  // behavior) and directly in the trigger-creation wizard (project_trigger_creation_wizard),
  // which has no PropertyGrid/PropertyViewItem to attach to.
  //
  // Owns the "Spell..." button end-to-end (opening SpellPickerDialog and applying its
  // Pattern/UseRegex result) since that's part of "pattern input." Bundle/category-regex
  // results carry extra fields (duration, end-early, etc.) that aren't part of Pattern
  // itself — those are surfaced via events for the host to apply to whatever it's editing.
  public partial class PatternInputControl
  {
    private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()?.DeclaringType);

    public static readonly DependencyProperty PatternProperty = DependencyProperty.Register(
      nameof(Pattern), typeof(string), typeof(PatternInputControl),
      new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPatternChanged));

    public static readonly DependencyProperty UseRegexProperty = DependencyProperty.Register(
      nameof(UseRegex), typeof(bool), typeof(PatternInputControl),
      new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnUseRegexChanged));

    public string Pattern
    {
      get => (string)GetValue(PatternProperty);
      set => SetValue(PatternProperty, value);
    }

    public bool UseRegex
    {
      get => (bool)GetValue(UseRegexProperty);
      set => SetValue(UseRegexProperty, value);
    }

    // Only the trigger's Pattern field (not PreviousPattern/EndEarlyPattern/etc.) enables
    // bundle/category-regex generation — those act on the trigger being edited as a whole.
    public bool EnableBundleMode { get; set; }

    public event Action<SpellPickerDialog.TriggerBundle> BundleGenerated;
    public event Action<SpellPickerDialog.CategoryRegex> CategoryRegexGenerated;

    private bool _suppressAutoRegex;
    private bool _updatingFromCode;

    public PatternInputControl()
    {
      InitializeComponent();
    }

    public void SetForeground(string resourceKey) => patternTextBox.SetResourceReference(ForegroundProperty, resourceKey);

    private static void OnPatternChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
      if (d is PatternInputControl { patternTextBox: { } box } control && box.Text != (e.NewValue as string ?? string.Empty))
      {
        control._updatingFromCode = true;
        box.Text = e.NewValue as string ?? string.Empty;
        control._updatingFromCode = false;
      }
    }

    private static void OnUseRegexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
      if (d is PatternInputControl control && control.useRegexCheckBox.IsChecked != (bool)e.NewValue)
      {
        control.useRegexCheckBox.IsChecked = (bool)e.NewValue;
      }
    }

    private void PatternTextChanged(object sender, TextChangedEventArgs e)
    {
      if (_updatingFromCode)
      {
        return;
      }

      Pattern = patternTextBox.Text;

      if (!_suppressAutoRegex && TriggerUtil.IsProbRegex(patternTextBox.Text) && useRegexCheckBox.IsChecked is false)
      {
        useRegexCheckBox.IsChecked = true;
      }
    }

    private void UseRegexChanged(object sender, RoutedEventArgs e)
    {
      UseRegex = useRegexCheckBox.IsChecked == true;
      if (useRegexCheckBox.IsChecked is false)
      {
        _suppressAutoRegex = true;
      }
    }

    private void SpellButtonClick(object sender, RoutedEventArgs e)
    {
      try
      {
        var dialog = new SpellPickerDialog(enableBundleMode: EnableBundleMode);
        dialog.ShowDialog();

        if (dialog.BundleResult != null)
        {
          Pattern = dialog.BundleResult.Pattern;
          UseRegex = dialog.BundleResult.UseRegex;
          FocusEnd();
          BundleGenerated?.Invoke(dialog.BundleResult);
        }
        else if (dialog.CategoryRegexResult != null)
        {
          Pattern = dialog.CategoryRegexResult.Pattern;
          UseRegex = true;
          FocusEnd();
          CategoryRegexGenerated?.Invoke(dialog.CategoryRegexResult);
        }
        else if (dialog.IsOkClicked && !string.IsNullOrEmpty(dialog.SelectedText))
        {
          var caret = patternTextBox.CaretIndex;
          patternTextBox.Text = patternTextBox.Text.Insert(caret, dialog.SelectedText);
          patternTextBox.CaretIndex = caret + dialog.SelectedText.Length;
          Pattern = patternTextBox.Text;
          patternTextBox.Focus();
        }
      }
      catch (Exception ex)
      {
        Log.Error("Failed to open spell picker", ex);
      }
    }

    private void FocusEnd()
    {
      patternTextBox.CaretIndex = patternTextBox.Text.Length;
      patternTextBox.Focus();
    }
  }
}
