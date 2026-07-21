using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace EQLogParser
{
  // Trigger-creation wizard (project_trigger_creation_wizard). Replaces the blank
  // "New Trigger" property grid with a guided pane: pick a type from 4 explained
  // cards (Step 1), fill in a curated form for that type (Step 2), then Create
  // Trigger persists the node for the first time. Hosted by TriggersView in the
  // same cell as the normal property-grid tab control, toggling visibility with it.
  public partial class TriggerWizardPanel
  {
    internal enum WizardType { Text, Timer, SpellTimer, Category }

    // FolderId + Name are enough to call TriggerStateDB.CreateTrigger; Populate is
    // handed the freshly created TriggerNode so the type-specific step can fill in
    // its own fields (Pattern, timer settings, etc.) without TriggerWizardPanel
    // needing to know what any particular type requires.
    internal sealed record TriggerCreationRequest(string FolderId, string Name, Action<TriggerNode> Populate);

    internal event Action<TriggerCreationRequest> Completed;
    internal event Action Cancelled;

    private TriggerTreeViewNode _rootFolderNode;
    private WizardType? _selectedType;
    private Border _selectedCard;

    private sealed record FolderOption(string Id, string Name, int Depth)
    {
      public override string ToString() =>
        new string(' ', Depth * 3) + (Depth > 0 ? "└ " : string.Empty) + Name;
    }

    private bool _previewsInitialized;

    public TriggerWizardPanel()
    {
      InitializeComponent();
      Loaded += async (_, _) => await InitCardPreviews();
    }

    // Live previews using the app's real TimerBar control (same one used for the
    // property grid's "Example Timer Bar" preview) so the card matches whatever
    // overlay style/theme the user actually has, instead of a static screenshot.
    //
    // TimerBar.Init(overlayId) wires the bar's height/colors/fonts to dynamic resources
    // keyed "TimerBar*-{overlayId}" — those only exist once TriggerUtil.LoadOverlayStyles()
    // (run at app startup) has registered them for a REAL overlay id. Init(null) resolves
    // to the literal key "TimerBar*-" (trailing dash, empty id), which nothing registers,
    // so the bar rendered with no height/color — text only. Using the app's default timer
    // overlay's id instead gives it real, already-registered styling.
    private async System.Threading.Tasks.Task InitCardPreviews()
    {
      if (_previewsInitialized) return;
      _previewsInitialized = true;

      var defaultOverlayId = (await TriggerStateDB.Instance.GetDefaultTimerOverlay())?.Id;

      timerCardPreview.Init(defaultOverlayId);
      timerCardPreview.Update("High Dreadguard Enrage", "0:45", 90.0, new TimerData());
      timerCardPreview.Visibility = Visibility.Visible;

      // Heat Blood is a real Dalaya DoT — its own gem icon demonstrates the Spell Timer
      // type's auto-icon behavior (TriggerBundleApplier sets IconSource from the picked
      // spell, same as this card's icon comes from EQDataStore's live spell data).
      var spell = EQDataStore.Instance.GetSpellByName("Heat Blood");
      var spellIcon = spell != null ? UiElementUtil.CreateBitmap(SpellIconCache.GetIconPath(spell.IconId)) : null;

      spellCardPreview.Init(defaultOverlayId);
      spellCardPreview.Update("Heat Blood", "0:12", 20.0, new TimerData { TimerIcon = spellIcon });
      spellCardPreview.Visibility = Visibility.Visible;
    }

    // rootFolderNode is the already-loaded tree root (TriggersTreeView.GetRootFolderNode()) —
    // reused rather than re-querying the DB so the folder list always matches what's on screen.
    internal void Start(TriggerTreeViewNode rootFolderNode, string initialFolderId)
    {
      _rootFolderNode = rootFolderNode;
      _selectedType = null;
      ResetCardSelection();
      PopulateFolderCombo(initialFolderId);
      ShowStep1();
    }

    private void PopulateFolderCombo(string initialFolderId)
    {
      folderCombo.Items.Clear();
      var options = new List<FolderOption>();
      CollectFolders(_rootFolderNode, 0, options);
      foreach (var option in options)
      {
        folderCombo.Items.Add(option);
      }

      var match = options.FirstOrDefault(o => o.Id == initialFolderId) ?? options.FirstOrDefault();
      folderCombo.SelectedItem = match;
    }

    private static void CollectFolders(TriggerTreeViewNode node, int depth, List<FolderOption> results)
    {
      if (node == null || !node.IsDir())
      {
        return;
      }

      var name = depth == 0 ? "(Top Level)" : node.SerializedData?.Name;
      results.Add(new FolderOption(node.SerializedData?.Id, name, depth));

      foreach (var child in node.ChildNodes.Cast<TriggerTreeViewNode>().Where(c => c.IsDir()))
      {
        CollectFolders(child, depth + 1, results);
      }
    }

    private void CardClick(object sender, MouseButtonEventArgs e)
    {
      if (sender is not Border card)
      {
        return;
      }

      ResetCardSelection();
      _selectedCard = card;
      card.BorderBrush = (Brush)FindResource("PrimaryDarken");
      card.Background = (Brush)FindResource("ContentBackgroundAlt3");

      _selectedType = (card.Tag as string) switch
      {
        "Text" => WizardType.Text,
        "Timer" => WizardType.Timer,
        "SpellTimer" => WizardType.SpellTimer,
        "Category" => WizardType.Category,
        _ => null
      };

      nextButton.IsEnabled = _selectedType != null;
    }

    private void ResetCardSelection()
    {
      foreach (var card in new[] { textCard, timerCard, spellCard, categoryCard })
      {
        card.ClearValue(BorderBrushProperty);
        card.SetResourceReference(BackgroundProperty, "ContentBackgroundAlt2");
      }

      _selectedCard = null;
      nextButton.IsEnabled = false;
    }

    private async void NextClick(object sender, RoutedEventArgs e)
    {
      if (step2Host.Visibility != Visibility.Visible)
      {
        await ShowStep2();
      }
      else
      {
        TryComplete();
      }
    }

    private void BackClick(object sender, RoutedEventArgs e) => ShowStep1();

    private void CancelClick(object sender, RoutedEventArgs e) => Cancelled?.Invoke();

    private void ShowStep1()
    {
      stepTitle.Text = "What kind of trigger do you want to create?";
      typeCardsPanel.Visibility = Visibility.Visible;
      step2Host.Visibility = Visibility.Collapsed;
      folderRow.Visibility = Visibility.Visible;
      backButton.Visibility = Visibility.Collapsed;
      nextButton.Content = "Next";
      nextButton.IsEnabled = _selectedType != null;
    }

    private async System.Threading.Tasks.Task ShowStep2()
    {
      typeCardsPanel.Visibility = Visibility.Collapsed;
      step2Host.Visibility = Visibility.Visible;
      backButton.Visibility = Visibility.Visible;
      nextButton.Content = "Create Trigger";
      nextButton.IsEnabled = false;

      stepTitle.Text = _selectedType switch
      {
        WizardType.Text => "Text Trigger",
        WizardType.Timer => "Timer Trigger",
        WizardType.SpellTimer => "Spell Timer",
        WizardType.Category => "Category Trigger",
        _ => string.Empty
      };

      switch (_selectedType)
      {
        case WizardType.Text or WizardType.Timer:
          var basic = new TriggerWizardStep2Basic();
          basic.ValidityChanged += () => nextButton.IsEnabled = basic.IsValid;
          step2Host.Content = basic;
          await basic.SetType(_selectedType.Value);
          nextButton.IsEnabled = basic.IsValid;
          break;
        case WizardType.SpellTimer:
          var picker = new SpellPickerPanel();
          picker.Initialize(SpellPickerMode.FixedBundle);
          picker.ResultRequested += TryComplete;
          step2Host.Content = picker;
          // No live per-keystroke validity here — clicking with nothing selected shows
          // the panel's own inline hint (matches the existing SpellPickerDialog UX)
          // rather than gating the button ahead of time.
          nextButton.IsEnabled = true;
          break;
        case WizardType.Category:
          var category = new TriggerWizardStepCategory();
          category.ValidityChanged += () => nextButton.IsEnabled = category.IsValid;
          step2Host.Content = category;
          nextButton.IsEnabled = category.IsValid;
          break;
      }
    }

    private void TryComplete()
    {
      var folderId = (folderCombo.SelectedItem as FolderOption)?.Id;

      switch (step2Host.Content)
      {
        case TriggerWizardStep2Basic basic when basic.IsValid:
          Completed?.Invoke(new TriggerCreationRequest(folderId, basic.TriggerName, basic.Populate));
          break;

        case SpellPickerPanel picker when picker.GetBundle() is { } bundle:
          var spellName = picker.GetSelectedSpellName() ?? "Spell Timer";
          Completed?.Invoke(new TriggerCreationRequest(folderId, spellName,
            node => TriggerBundleApplier.ApplyBundle(node.TriggerData, bundle)));
          break;

        case TriggerWizardStepCategory category when category.GetCategoryRegex() is { } categoryRegex:
          var categoryName = category.SelectedCategoryName;
          var name = !string.IsNullOrEmpty(categoryName) ? $"{categoryName} Trigger" : "Category Trigger";
          Completed?.Invoke(new TriggerCreationRequest(folderId, name,
            node => TriggerBundleApplier.ApplyCategoryRegex(node.TriggerData, categoryRegex)));
          break;
      }
    }
  }
}
