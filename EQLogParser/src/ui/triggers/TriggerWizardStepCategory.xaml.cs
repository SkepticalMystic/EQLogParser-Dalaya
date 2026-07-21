using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace EQLogParser
{
  // Category Trigger creation step (project_trigger_creation_wizard). Redesigned from the
  // first draft, which reused SpellPickerPanel wholesale and buried the Category combo as
  // one filter among several — for this trigger type the category IS the entire choice, so
  // it's now the largest, first control on the step. Class/Search are secondary refinements;
  // the spell grid is a read-only preview of what will match, not something to select from.
  public partial class TriggerWizardStepCategory
  {
    private const string AllCategories = "All";
    private const string AllClasses = "All Classes";

    internal event Action ValidityChanged;

    private readonly List<SpellData> _allSpells;
    private bool _loaded;

    public TriggerWizardStepCategory()
    {
      InitializeComponent();
      _allSpells = [.. EQDataStore.Instance.GetSpellsForPicker()];

      categoryCombo.Items.Add(AllCategories);
      foreach (var category in EQDataStore.Instance.GetAllCategories())
      {
        categoryCombo.Items.Add(category);
      }
      categoryCombo.SelectedIndex = 0;

      classFilter.Items.Add(AllClasses);
      foreach (var className in EQDataStore.Instance.GetClassList())
      {
        classFilter.Items.Add(className);
      }
      classFilter.SelectedIndex = 0;

      Loaded += (_, _) =>
      {
        _loaded = true;
        ApplyFilter();
      };
    }

    internal bool IsValid => FilteredSpells().Count > 0;

    // Used by the wizard to name the created node — null falls back to a generic name.
    internal string SelectedCategoryName => categoryCombo.SelectedItem as string is { } c && c != AllCategories ? c : null;

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
      if (_loaded)
      {
        ApplyFilter();
      }
    }

    private void TypeChanged(object sender, RoutedEventArgs e)
    {
      // castRadio's IsChecked="True" in XAML fires this Checked handler synchronously
      // during InitializeComponent, before casterLabel/casterBox/casterHint (declared
      // later in the same XAML) are connected to their fields — referencing them here
      // NullReferenceExceptions and aborts the whole constructor, leaving step2Host's
      // content unset. Bail out until Loaded; the XAML defaults (castRadio checked,
      // caster fields visible) already match what this handler would set anyway.
      if (!_loaded)
      {
        return;
      }

      var isCast = castRadio.IsChecked == true;
      casterLabel.Visibility = isCast ? Visibility.Visible : Visibility.Collapsed;
      casterBox.Visibility = isCast ? Visibility.Visible : Visibility.Collapsed;
      casterHint.Visibility = isCast ? Visibility.Visible : Visibility.Collapsed;

      ApplyFilter();
    }

    private List<SpellData> FilteredSpells()
    {
      var category = categoryCombo.SelectedItem as string;
      if (category == AllCategories)
      {
        category = null;
      }

      var className = classFilter.SelectedItem as string;
      var classFlag = string.IsNullOrEmpty(className) || className == AllClasses
        ? (SpellClass?)null
        : EQDataStore.Instance.GetSpellClassByName(className);

      return SpellPickerFilter.Apply(_allSpells, searchBox.Text, classFlag, category).ToList();
    }

    private void ApplyFilter()
    {
      var spells = FilteredSpells();
      previewGrid.ItemsSource = spells;

      if (landingRadio.IsChecked == true)
      {
        var withLanding = spells.Count(s => !string.IsNullOrWhiteSpace(s.LandsOnOther));
        previewHint.Text = withLanding == 0
          ? "No landing messages found for the filtered spells."
          : $"{withLanding} spell{(withLanding == 1 ? "" : "s")} with landing text (of {spells.Count} matching).";
      }
      else
      {
        previewHint.Text = spells.Count == 0
          ? "No spells match the current filters."
          : $"{spells.Count} spell{(spells.Count == 1 ? "" : "s")} will be matched.";
      }

      ValidityChanged?.Invoke();
    }

    internal SpellPickerDialog.CategoryRegex GetCategoryRegex()
    {
      var spells = FilteredSpells();
      var result = castRadio.IsChecked == true
        ? CategoryRegexBuilder.BuildCastMode(spells, casterBox.Text.Trim())
        : CategoryRegexBuilder.BuildLandingMode(spells);

      if (result.ErrorHint != null)
      {
        previewHint.Text = result.ErrorHint;
        return null;
      }

      return new SpellPickerDialog.CategoryRegex(result.Pattern, result.SpellNameLookup);
    }
  }
}
