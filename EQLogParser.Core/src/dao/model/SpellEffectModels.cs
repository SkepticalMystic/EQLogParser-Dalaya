namespace EQLogParser
{
  // Per-spell 12-slot effect data, sourced from data/spell-effects.json (emitted
  // by tools/spells/convert_spells.py). See memory project_dot_hot_validation
  // Phase 2 for the data carry rationale (sidecar JSON vs spells.txt extension).
  // SPA 254 (Unused marker) is always filtered. SPA 0 (HP change) is kept when
  // non-zero — it carries real heal/nuke/regen effects on classic spells.
  //
  // Dalaya-only: these lived in DataModel.cs until upstream moved the data layer
  // into EQLogParser.Core (2.3.63); kept in their own file so upstream's model
  // files stay untouched.
  internal class SpellSlotEffect
  {
    public int Slot { get; set; }
    public int Spa { get; set; }
    public int Base1 { get; set; }
    public int Base2 { get; set; }
    public int Max { get; set; }
    public int Calc { get; set; }
  }

  internal class SpellEffects
  {
    public string Name { get; set; }
    public int DurationCalc { get; set; }
    public int DurationBase { get; set; }
    public int ClassMask { get; set; }
    // Spell-level "Extra" short-name (pet template / teleport zone), already resolved to a
    // display name where known — see convert_spells.py FRIENDLY_NAMES. Null when the spell
    // has no Extra data. Consumed by SpellEffectDecoder for the summon-pet/teleport SPAs.
    public string Extra { get; set; }
    public List<SpellSlotEffect> Slots { get; set; }
  }

  // Computed expected output of a periodic healing/damage spell, returned by
  // EQDataStore.ComputeHotTickInfo. PerTickAmount is the spell-data base * level
  // scaling (no gear/AA modifiers); TickIntervalSeconds is 6 by default and 2 for
  // Druid HoTs (Dalaya-specific). TickCount = durationSeconds / interval, and
  // TotalExpected = PerTickAmount * TickCount.
  internal readonly record struct HotTickInfo(int PerTickAmount, int TickIntervalSeconds, int TickCount, int TotalExpected);
}
