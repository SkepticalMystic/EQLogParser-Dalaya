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

    public TriggerWizardPanel()
    {
      InitializeComponent();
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
        default:
          // Placeholder — Phase 3 replaces this with TriggerWizardStepSpell / TriggerWizardStepCategory.
          step2Host.Content = new TextBlock
          {
            Margin = new Thickness(8),
            TextWrapping = TextWrapping.Wrap,
            Text = $"{stepTitle.Text} form coming soon.",
            FontSize = (double)FindResource("EQContentSize")
          };
          break;
      }
    }

    private void TryComplete()
    {
      if (step2Host.Content is not TriggerWizardStep2Basic basic || !basic.IsValid)
      {
        return;
      }

      var folderId = (folderCombo.SelectedItem as FolderOption)?.Id;
      Completed?.Invoke(new TriggerCreationRequest(folderId, basic.TriggerName, basic.Populate));
    }
  }
}
