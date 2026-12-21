using Syncfusion.UI.Xaml.Grid;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace EQLogParser
{
  // How the picker was opened determines which of the three sub-modes (insert / bundle /
  // category-regex) are reachable, and whether the mode toggle itself is even shown:
  //  - InsertOnly: no toggle, insert-mode only (non-Pattern fields' "Spell..." button).
  //  - AllModes: toggle visible, user picks any of the three (existing trigger's Pattern
  //    field "Spell..." button).
  //  - FixedBundle: no toggle, bundle mode locked — the wizard's Spell Timer step already
  //    told the user which they're building. (Category Trigger has its own dedicated step,
  //    TriggerWizardStepCategory, rather than a fixed mode on this panel — Category needs
  //    to be the biggest, first choice on the step, not one filter among several here.)
  internal enum SpellPickerMode { InsertOnly, AllModes, FixedBundle }

  internal enum SpellPickerResultMode { Insert, Bundle, CategoryRegex }

  // Spell-browsing filter row + grid, extracted from SpellPickerDialog (project_trigger_
  // creation_wizard Phase 3) so it can be embedded both in the existing modal dialog and
  // directly in the trigger-creation wizard's Spell Timer / Category Trigger steps. Owns
  // filtering/display and mode-specific fields; does NOT own confirm/cancel buttons —
  // hosts read a result via GetInsertText/GetBundle/GetCategoryRegex on their own action
  // click (or ResultRequested, fired on grid double-click).
  public partial class SpellPickerPanel
  {
    private const string AllClasses    = "All Classes";
    private const string NoClassSpells = "Item / NPC Spells";
    private const string AllCategories = "All";
    private const string AllTypes      = "All";
    private const string AnyEffect     = "Any Effect";
    private const string AnySlot       = "Any Slot";
    private const string NoOverlay     = "No Timer Overlay";

    // Index-aligned with the messageField combo and GetFieldText below.
    private static readonly string[] MessageFieldLabels = ["Lands on You", "Lands on Other", "Wear Off"];

    private readonly List<SpellData> _allSpells;
    private readonly List<SpellData> _noClassSpells;
    private SpellPickerMode _mode = SpellPickerMode.InsertOnly;
    private bool _loaded;
    private bool _resetting;

    internal event System.Action ResultRequested;

    // Fired whenever the active sub-mode changes (AllModes toggle only) so a host that
    // owns its own confirm button (the modal dialog) can relabel it ("Insert"/"Create Trigger").
    internal event System.Action ModeVisualsChanged;

    private sealed record SpaOption(int Spa)
    {
      public override string ToString() => $"{Spa} — {SpellDecoder.GetSpaName(Spa)}";
    }

    private sealed record OverlayOption(string Id, string Name)
    {
      public override string ToString() => Name;
    }

    // Parameterless — instantiated by XAML (SpellPickerDialog.xaml, wizard step controls).
    // Callers set the mode via Initialize() before the panel is shown/loaded.
    public SpellPickerPanel()
    {
      InitializeComponent();
      _allSpells = [.. EQDataStore.Instance.GetSpellsForPicker()];
      _noClassSpells = [.. EQDataStore.Instance.GetNoClassSpellsForPicker()];

      foreach (var label in MessageFieldLabels)
      {
        messageField.Items.Add(label);
      }
      messageField.SelectedIndex = 0;

      classFilter.Items.Add(AllClasses);
      foreach (var className in EQDataStore.Instance.GetClassList())
      {
        classFilter.Items.Add(className);
      }
      classFilter.Items.Add(NoClassSpells);
      classFilter.SelectedIndex = 0;

      categoryFilter.Items.Add(AllCategories);
      foreach (var category in EQDataStore.Instance.GetAllCategories())
      {
        categoryFilter.Items.Add(category);
      }
      categoryFilter.SelectedIndex = 0;

      typeFilter.Items.Add(AllTypes);
      typeFilter.Items.Add("Beneficial");
      typeFilter.Items.Add("Detrimental");
      typeFilter.SelectedIndex = 0;

      hasSpaFilter.Items.Add(AnyEffect);
      foreach (var spa in EQDataStore.Instance.GetUsedSpas())
      {
        hasSpaFilter.Items.Add(new SpaOption(spa));
      }
      hasSpaFilter.SelectedIndex = 0;

      inSlotFilter.Items.Add(AnySlot);
      for (var i = 1; i <= 12; i++)
      {
        inSlotFilter.Items.Add($"Slot {i}");
      }
      inSlotFilter.SelectedIndex = 0;
    }

    // Must be called before the panel loads (i.e. before the host shows/renders it) —
    // PanelLoaded reads _mode to decide the toggle's visibility and any fixed sub-mode.
    internal void Initialize(SpellPickerMode mode) => _mode = mode;

    internal SpellPickerResultMode CurrentResultMode =>
      catRegexModeRadio.IsChecked == true ? SpellPickerResultMode.CategoryRegex :
      bundleModeRadio.IsChecked == true ? SpellPickerResultMode.Bundle :
      SpellPickerResultMode.Insert;

    private async void PanelLoaded(object sender, RoutedEventArgs e)
    {
      _loaded = true;

      modeToggleRow.Visibility = _mode == SpellPickerMode.AllModes ? Visibility.Visible : Visibility.Collapsed;

      // Fixed-mode entry point doesn't show the toggle but still needs the caster
      // row the toggle would otherwise reveal.
      if (_mode == SpellPickerMode.FixedBundle)
      {
        bundleModeRadio.IsChecked = true;
      }

      overlayPicker.Items.Add(NoOverlay);
      foreach (var ov in (await TriggerStateDB.Instance.GetAllOverlays())
                           .Where(o => o.OverlayData.IsTimerOverlay))
      {
        overlayPicker.Items.Add(new OverlayOption(ov.Id, ov.Name));
      }
      overlayPicker.SelectedIndex = 0;

      ApplyFilter();
      UpdateModeVisuals();
      searchBox.Focus();
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
      if (_loaded && !_resetting)
      {
        ApplyFilter();
      }
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
      if (_loaded)
      {
        UpdateModeVisuals();
      }
    }

    private void UpdateModeVisuals()
    {
      var isBundle   = bundleModeRadio.IsChecked == true;
      var isCatRegex = catRegexModeRadio.IsChecked == true;
      var isInsert   = !isBundle && !isCatRegex;

      casterRow.Visibility      = isBundle   ? Visibility.Visible   : Visibility.Collapsed;
      catRegexRow.Visibility    = isCatRegex ? Visibility.Visible   : Visibility.Collapsed;
      insertModeLabel.Visibility = isInsert  ? Visibility.Visible   : Visibility.Collapsed;
      messageField.Visibility   = isInsert   ? Visibility.Visible   : Visibility.Collapsed;

      if (isCatRegex)
        UpdateCatRegexHint();
      else
        hintText.Text = string.Empty;

      ModeVisualsChanged?.Invoke();
    }

    private void CasterTypeChanged(object sender, RoutedEventArgs e)
    {
      if (!_loaded) return;
      otherCasterBox.IsEnabled = otherCastCheck.IsChecked == true;
    }

    private void CatTypeChanged(object sender, RoutedEventArgs e)
    {
      if (!_loaded) return;
      var isCast = castRadio.IsChecked == true;
      catCasterLabel.Visibility = isCast ? Visibility.Visible : Visibility.Collapsed;
      catCasterBox.Visibility   = isCast ? Visibility.Visible : Visibility.Collapsed;
      catCasterHint.Visibility  = isCast ? Visibility.Visible : Visibility.Collapsed;
      UpdateCatRegexHint();
    }

    private void UpdateCatRegexHint()
    {
      var spells = dataGrid.ItemsSource as List<SpellData>;
      var count  = spells?.Count ?? 0;
      if (count == 0)
      {
        hintText.Text = "No spells match the current filters.";
        return;
      }
      if (landingRadio.IsChecked == true)
      {
        var withLanding = spells.Count(s => !string.IsNullOrWhiteSpace(s.LandsOnOther));
        hintText.Text = withLanding == 0
          ? "No landing messages found for the filtered spells."
          : $"{withLanding} spell{(withLanding == 1 ? "" : "s")} with landing text (of {count} matching).";
      }
      else
      {
        hintText.Text = $"{count} spell{(count == 1 ? "" : "s")} will be included.";
      }
    }

    private void ResetClick(object sender, RoutedEventArgs e)
    {
      _resetting = true;
      searchBox.Clear();
      levelMin.Clear();
      levelMax.Clear();
      classFilter.SelectedIndex = 0;
      categoryFilter.SelectedIndex = 0;
      typeFilter.SelectedIndex     = 0;
      hasSpaFilter.SelectedIndex   = 0;
      inSlotFilter.SelectedIndex   = 0;
      _resetting = false;
      ApplyFilter();
    }

    private void ApplyFilter()
    {
      var className = classFilter.SelectedItem as string;
      var noClassOnly = className == NoClassSpells;
      var classFlag = (string.IsNullOrEmpty(className) || className == AllClasses || noClassOnly)
        ? (SpellClass?)null
        : EQDataStore.Instance.GetSpellClassByName(className);

      var category = categoryFilter.SelectedItem as string;
      if (category == AllCategories) category = null;

      bool? beneficial = (typeFilter.SelectedItem as string) switch
      {
        "Beneficial"  => true,
        "Detrimental" => false,
        _             => null
      };

      var hasMin = int.TryParse(levelMin.Text, out var minLevel);
      var hasMax = int.TryParse(levelMax.Text, out var maxLevel);

      var spaOption = hasSpaFilter.SelectedItem as SpaOption;
      var slotStr   = inSlotFilter.SelectedItem as string;
      var slotIdx   = slotStr != null && slotStr != AnySlot
        ? int.Parse(slotStr.Split(' ')[1]) - 1
        : -1;

      dataGrid.ItemsSource = Filter(noClassOnly ? _noClassSpells : _allSpells).ToList();
      if (catRegexModeRadio?.IsChecked == true)
        UpdateCatRegexHint();
      else
        hintText.Text = GetNoClassHint();
      return;

      IEnumerable<SpellData> Filter(List<SpellData> source)
      {
        var query = SpellPickerFilter.Apply(
          source, searchBox.Text, classFlag, category,
          beneficial,
          hasMin ? minLevel : null,
          hasMax ? maxLevel : null);

        if (spaOption == null && slotIdx < 0) return query;

        return query.Where(s =>
        {
          var effects = EQDataStore.Instance.GetSpellEffects(s.Id);
          if (effects?.Slots == null) return false;
          if (spaOption != null && slotIdx >= 0)
            return effects.Slots.Any(e => e.Spa == spaOption.Spa && e.Slot == slotIdx);
          if (spaOption != null)
            return effects.Slots.Any(e => e.Spa == spaOption.Spa);
          return effects.Slots.Any(e => e.Slot == slotIdx);
        });
      }

      // Item clicks aren't in the default list, so a search for one would otherwise just come up empty.
      string GetNoClassHint()
      {
        if (className != AllClasses || string.IsNullOrWhiteSpace(searchBox.Text)) return string.Empty;
        var count = Filter(_noClassSpells).Count();
        return count == 0
          ? string.Empty
          : $"{count} more under Class: {NoClassSpells}.";
      }
    }

    private void SpellSelectionChanged(object sender, GridSelectionChangedEventArgs e)
    {
      if (dataGrid.SelectedItem is SpellData spell)
      {
        for (var i = 0; i < MessageFieldLabels.Length; i++)
        {
          if (!string.IsNullOrEmpty(GetFieldText(spell, i)))
          {
            messageField.SelectedIndex = i;
            break;
          }
        }
      }
    }

    private void SpellCellDoubleTapped(object sender, GridCellDoubleTappedEventArgs e) => ResultRequested?.Invoke();

    private void SpellDetailsClick(object sender, RoutedEventArgs e)
    {
      if (dataGrid.SelectedItem is not SpellData spell)
      {
        hintText.Text = "Select a spell first.";
        return;
      }

      if (SyncFusionUtil.OpenWindow(out var win, typeof(SpellDetailsPopup), "spellDetailsWindow", "Spell Details")
          && win.Content is SpellDetailsPopup viewer) viewer.Init(spell);
    }

    internal string GetInsertText()
    {
      if (dataGrid.SelectedItem is not SpellData spell)
      {
        hintText.Text = "Select a spell first.";
        return null;
      }

      var text = GetFieldText(spell, messageField.SelectedIndex);
      if (string.IsNullOrEmpty(text))
      {
        hintText.Text = "That spell has no text for the selected message.";
        return null;
      }

      return text;
    }

    internal SpellPickerDialog.CategoryRegex GetCategoryRegex()
    {
      var spells = dataGrid.ItemsSource as List<SpellData> ?? [];
      var result = castRadio.IsChecked == true
        ? CategoryRegexBuilder.BuildCastMode(spells, catCasterBox.Text.Trim())
        : CategoryRegexBuilder.BuildLandingMode(spells);

      if (result.ErrorHint != null)
      {
        hintText.Text = result.ErrorHint;
        return null;
      }

      return new SpellPickerDialog.CategoryRegex(result.Pattern, result.SpellNameLookup);
    }

    internal SpellPickerDialog.TriggerBundle GetBundle()
    {
      if (dataGrid.SelectedItem is not SpellData spell)
      {
        hintText.Text = "Select a spell first.";
        return null;
      }

      var isOther    = otherCastCheck.IsChecked == true;
      var otherName  = otherCasterBox.Text.Trim();
      var hasOther   = isOther && !string.IsNullOrEmpty(otherName);

      // "You begin casting" (first person) vs third-person forms.
      var castingLine = !isOther
        ? $"You begin casting {spell.Name}."
        : hasOther
          ? $"{otherName} begins casting {spell.Name}."
          : $"begins casting {spell.Name}.";

      var landsOnOther = spell.LandsOnOther?.Trim();
      var hasLanding   = !string.IsNullOrEmpty(landsOnOther);

      string pattern, previousPattern, endEarlyPattern, endEarlyPattern2, altTimerName;
      bool useRegex;
      double previousLineWindowSeconds;

      // Cast time in seconds; 0 means instant-cast (no "begins casting" log line).
      var castSeconds = spell.CastingTimeMs / 1000.0;

      if (hasLanding)
      {
        // Buff/HoT/DoT tracker: fires when spell lands on target.
        // Prepend {S1} to capture the target name.
        var prefix   = landsOnOther.StartsWith('\'') ? "{S1}" : "{S1} ";
        pattern      = prefix + landsOnOther;
        useRegex     = true;
        altTimerName = $"{spell.Name} - {{S1}}";

        // Instant-cast spells produce no "begins casting" log line.
        if (castSeconds > 0)
        {
          previousPattern           = castingLine;
          previousLineWindowSeconds = castSeconds + 2.0;
        }
        else
        {
          previousPattern           = string.Empty;
          previousLineWindowSeconds = 0;
        }

        // Generic EQ wear-off line — fires when the spell drops off any target.
        endEarlyPattern  = $"Your {spell.Name} spell affecting";
        endEarlyPattern2 = string.Empty;
      }
      else
      {
        // Fallback: no landing message — use casting line as Pattern.
        pattern                   = castingLine;
        useRegex                  = false;
        previousPattern           = string.Empty;
        previousLineWindowSeconds = 0;
        // Interrupt line differs between self and other.
        endEarlyPattern = !isOther
          ? $"Your {spell.Name} spell is interrupted."
          : hasOther
            ? $"{otherName}'s {spell.Name} spell is interrupted."
            : string.Empty;
        endEarlyPattern2 = string.Empty;
        altTimerName     = spell.Name;
      }

      // spell.Duration is already in seconds (loaded as raw ticks × 6 from spells.txt).
      var durationSeconds = (double)spell.Duration;
      var overlayId = overlayPicker.SelectedItem is OverlayOption op ? op.Id : null;

      if (durationSeconds == 0)
      {
        hintText.Text = "Warning: spell has no duration — timer will show 0 seconds.";
      }

      return new SpellPickerDialog.TriggerBundle(
        Pattern:                    pattern,
        UseRegex:                   useRegex,
        PreviousPattern:            previousPattern,
        PreviousLineWindowSeconds:  previousLineWindowSeconds,
        TimerType:                  1,
        DurationSeconds:            durationSeconds,
        EndEarlyPattern:            endEarlyPattern,
        EndEarlyPattern2:           endEarlyPattern2,
        AltTimerName:               altTimerName,
        OverlayId:                  overlayId,
        IconSource:                 SpellIconCache.GetIconPath(spell.IconId)
      );
    }

    // Used by the wizard's Spell Timer step to name the new node — not meaningful
    // outside that fixed mode.
    internal string GetSelectedSpellName() => (dataGrid.SelectedItem as SpellData)?.Name;

    private static string GetFieldText(SpellData spell, int fieldIndex) => fieldIndex switch
    {
      0 => spell.LandsOnYou,
      1 => spell.LandsOnOther,
      2 => spell.WearOff,
      _ => null
    };
  }
}
