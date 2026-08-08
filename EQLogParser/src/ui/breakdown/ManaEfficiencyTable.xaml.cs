using Syncfusion.UI.Xaml.Grid;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace EQLogParser
{
  // Per-spell damage-per-mana / healing-per-mana for a single player, scoped to the
  // active fight selection (mirrors HotEffectivenessTable's CurrentGroups pattern).
  // Cast counts come from SpellCountBuilder — the same source the Spell Counts window
  // uses — scoped by raidStats' time segments rather than by ActionGroup, so it covers
  // the same selection as the damage/heal totals without needing its own tracking.
  // See BACKLOG "Mana-efficiency analyzer".
  public partial class ManaEfficiencyTable : UserControl
  {
    public ManaEfficiencyTable()
    {
      InitializeComponent();
      BuildColumns();
    }

    private void BuildColumns()
    {
      dataGrid.Columns.Add(new GridTextColumn { MappingName = "SpellName", HeaderText = "Spell", ColumnSizer = GridLengthUnitType.Star });

      AddNumeric("CastCount", "Casts", "Number of times this spell was cast within the active fight selection, from the same cast tracking used by the Spell Counts window.", 0);
      AddNumeric("ManaCost", "Mana Cost", "Mana cost per cast (spells.txt).", 0);
      AddNumeric("TotalManaSpent", "Total Mana", "Casts x Mana Cost.", 0);
      AddNumeric("TotalAmount", "Total", "Sum of damage or healing from this spell across the active fight selection.", 0);
      AddNumeric("HitCount", "Hits", "Number of individual damage/heal records (ticks) summed into Total.", 0);
      AddNumeric("PerCast", "Per Cast", "Total / Casts.", 1);
      AddNumeric("PerMana", "Per Mana", "Total / Total Mana — the headline efficiency number.", 2);
    }

    private void AddNumeric(string mapping, string header, string tooltip, int decimalDigits)
    {
      var tb = new FrameworkElementFactory(typeof(TextBlock));
      tb.SetValue(TextBlock.TextProperty, header);
      tb.SetValue(TextBlock.ToolTipProperty, tooltip);
      tb.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);

      dataGrid.Columns.Add(new GridNumericColumn
      {
        MappingName = mapping,
        HeaderText = header,
        TextAlignment = TextAlignment.Right,
        NumberDecimalDigits = decimalDigits,
        NumberGroupSizes = [3],
        HeaderTemplate = new DataTemplate { VisualTree = tb }
      });
    }

    // isHealing selects HealRecord vs DamageRecord from the ActionGroup stream and
    // drives the title/caster-selector; the aggregation and columns are identical
    // either way since both record types share HitRecord's Total/SubType.
    internal void Init(PlayerStats playerStats, List<List<ActionGroup>> groups, PlayerStats raidStats, bool isHealing)
    {
      if (playerStats == null) return;

      var kind = isHealing ? "Healing" : "Damage";
      titleLabel.Content = $"Mana Efficiency ({kind}) — {playerStats.Name}";

      var playerName = playerStats.OrigName ?? playerStats.Name;
      var dataStore = EQDataStore.Instance;

      IEnumerable<HitRecord> records = isHealing
        ? (groups ?? []).SelectMany(fight => fight ?? []).SelectMany(ag => ag?.Actions ?? Enumerable.Empty<IAction>()).OfType<HealRecord>()
        : (groups ?? []).SelectMany(fight => fight ?? []).SelectMany(ag => ag?.Actions ?? Enumerable.Empty<IAction>()).OfType<DamageRecord>();

      IReadOnlyDictionary<string, uint> castCounts = null;
      if (raidStats != null)
      {
        var spellCounts = SpellCountBuilder.GetSpellCounts([playerName], raidStats);
        spellCounts.PlayerCastCounts.TryGetValue(playerName, out var counts);
        castCounts = counts;
      }

      Func<HitRecord, string> casterSelector = isHealing
        ? r => ((HealRecord)r).Healer
        : r => ((DamageRecord)r).Attacker;

      var rows = ManaEfficiencyAggregator.Aggregate(records, casterSelector, playerName, castCounts, dataStore);

      dataGrid.ItemsSource = rows;
    }
  }
}
