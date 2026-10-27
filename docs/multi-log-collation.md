# Multi-log collation (Raid Damage window)

> **Purpose:** Feature deep-dive for the Raid Damage multi-log merge — 3-layer alignment, dedup, ModifiersMask handling, and surrounding architecture. Read when touching `FightMerger`, `RaidDamageView`, `RaidSourceLoader`, or related parsers/merge logic.

Shipped in 1.1.0 (2026-05-13). Foundation + alignment + drift compensation + order-pair dedup + cross-TZ ModifiersMask collapse merged to master. Verified cross-TZ end-to-end with a 4-source / 4-fight Dalaya raid sample — Iskkath's Experiment, Kara'Kadar, Old Overgrowth, and Skoal the Malignant all land within ~1% of dev-stated boss HP. Healing tab still blocked on `RecordsStore` DI refactor.

## Problem

Each player's log is incomplete due to proximity constraints. DS damage is only visible to the tank. Melee fighters near the boss see more melee hits but fewer ranged hits. No single log gives an accurate picture of raid damage.

## Cross-source alignment (3-layer correction)

EQ logs use each player's local clock, with three sources of misalignment that the merge has to peel off before deduping. They're correctable in this order:

**Layer 1 — Constant timezone offset.** [FightOffsetDetector.cs](../src/control/managers/FightOffsetDetector.cs) bins per-pair fight-start time deltas into 15-minute buckets, picks the modal bucket as the offset. Snaps to whole-hour-or-fraction-of-hour real-world timezone differences (1h, 30m for India/SA, 45m for Nepal). Anchor for offset = source with the most fights (most complete log). Stored as `FightSource.TimeOffsetSeconds` and `RaidDamageSource.TimeOffsetSeconds`. UI: auto-detected on each `Add Source`, manually overridable via right-click → "Set time offset…", or re-runnable via the "Detect" toolbar button. Displays as `+1h`, `-30m`, `+1h 30m` next to source name.

**Layer 2 — Self-reference resolution.** Each player's log writes their own spell hits as `"X has taken N damage from your Spell"` (Dalaya self format), while observers see `"X has taken N damage from PlayerName by Spell"`. Without per-context resolution, both would parse to `Attacker = ConfigUtil.PlayerName` (the live user), so a non-active source's self-cast damage gets mis-attributed and won't dedup against the third-person observation. `RaidDamageView.AddSourceClick` sets `source.Context.PlayerRegistry.PlayerName = sourcePlayer` after constructing each isolated context. The 4 damage/cast/misc/healing parsers read `_playerRegistry.PlayerName` (and the new instance `_playerRegistry.ReplacePlayer(name, alt)` method) instead of `ConfigUtil.PlayerName` everywhere `"you/your"` is resolved. Without this, every source's `"X has taken N from your Spell"` would resolve to whoever was running the app, double-attributing damage and breaking cross-source dedup.

**Layer 3 — Linear drift compensation.** Real-world Dalaya two-player logs show clock drift growing within a single fight (observed up to 40+ seconds across a 3-minute boss). [FightDriftDetector.cs](../src/control/managers/FightDriftDetector.cs) runs per-cluster: pairs `DamageRecord` observations between sources by record-identity + sequence (≥5 pairs required; |slope| > 0.5 rejected as implausible) and fits ordinary least squares `drift(t) = a + b·(t − t0)` in target-time domain. [DriftFunction.cs](../src/control/managers/DriftFunction.cs) wraps the fit; `Correct(t) = t − Predict(t)` pulls the source's timestamps into the merged frame. **Drift anchor selection differs from offset anchor** — drift anchor is the source with the *smallest mean event time* (the fastest clock, closest to physical real time); using the offset anchor (largest source) pushes correction the wrong direction when the larger source is slower. Drift correction applies only to non-anchor sources; anchor events pass through unchanged. Without drift correction, lone-source events (e.g. tank-only-visible pet melee) inflated the merged fight duration by however many seconds the source had drifted by then.

## Cross-source dedup

After the three correction layers, [FightMerger.MergeBlocks](../src/control/managers/FightMerger.cs) does **order-pair dedup**: for each unique `DamageRecord`, the N-th observation across each source's sorted timestamp list pairs into a single emit. Each iteration consumes one entry from every source that still has observations and emits at `min(consumed times)`. Total emits per record = max observations from any one source.

This replaced an earlier time-bucket clustering approach. Time bounds (3s, then 10s) couldn't keep up with the observed drift growth, leaving late-fight ticks un-deduped → 2× damage. Order pairing is invariant to drift size, at the cost of under-counting genuinely-distinct same-record events that two sources independently miss disjointly (rare — variable damage rolls usually distinguish ticks across recasts).

**ModifiersMask wildcard collapse** (shipped in 1.1.0): the dedup key includes `ModifiersMask`, which would split the same physical hit into two buckets when one source captured a crit/lucky/twincast announcement and another didn't. The pairing of `"X scores a critical hit! (N)"` to a damage line uses a 1-second window in `DamageLineParser`, and EQ's 1-second log granularity means intra-second line ordering varies per client. Before emit, `CollapseModifierMaskVariants` groups perRecord entries by everything *except* `ModifiersMask`, OR's all concrete (`>= 0`) masks together, and treats `-1` (unparsed sentinel) as a wildcard. Closed >90% of the cross-TZ over-count.

DS filter (damage records only): kept from the holder's own source log; the parser stores `Attacker = holder, Defender = NPC`.

## Merge diagnostics

`FightMerger.MergeDiagnosticsEnabled` (static field) gates per-cluster `[MergeDiag]` log lines that detect dedup-key splits — records sharing `(Attacker, Defender, Total)` but living in different perRecord buckets due to metadata desync. Off by default. Toggleable from **Help → "Log Merge Diagnostics (Raid Damage)"** in the main window; persisted under `ConfigUtil` key `LogMergeDiagnostics`. Useful when investigating future cross-source over-counts — the diagnostic identifies the desync field (ModifiersMask, AttackerOwner, Type, etc.) and quantifies the excess events + damage per cluster.

## UI

[RaidDamageView.xaml](../src/ui/raiddamage/RaidDamageView.xaml) + [RaidDamageView.xaml.cs](../src/ui/raiddamage/RaidDamageView.xaml.cs) is a three-pane window: source list (with offset badge per row, Add/Remove/Detect toolbar) / merged fights list / tabbed DPS + Tanking + Healing summaries. The summary panes are the real `DamageSummary`, `TankingSummary` and `HealingSummary` controls, each handed a builder of its own (`new DamageStatsBuilder()` ...) through its constructor overload — full feature parity with the main tabs (column chooser, pet rollups, right-click menu, DPS Breakdown drill-in). [RaidOffsetDialog.xaml](../src/ui/raiddamage/RaidOffsetDialog.xaml) is the manual offset-override input.

**Loading:** each source is parsed by `RaidSourceLoader.Load` on a worker thread (see [`docs/RaidDamageParity.md`](RaidDamageParity.md) for how the numbers compare with the pre-engine window). A source with several files is parsed again with all of them, in the order added — a parse is one pass over a stream of lines, so a second file cannot be appended after the fact; `RaidDamageSource.LoadVersion` makes only the newest parse's result count. Different players load side by side.

**Zip support:** `AddSourceClick` accepts `.zip` in addition to plain `.txt`. `AddZipSource` buffers every entry into memory (so no file handle needs to survive the `await`-spanning parse), then routes each entry through the same `AddLogEntry` create-or-append path a single `.txt` pick uses; entries are grouped by player, groups run concurrently, one player's entries in order. `identifier` strings for zip members are `"{zipPath}::{entryName}"` (not real paths) — only used for in-session dedup/`FilePaths` display, never persisted.

## Lanes and scoped builders

The engine keeps its identity memory process-wide and resolves "you" through `ConfigUtil.PlayerName`, which is right live and wrong for parsing somebody else's log. So each source runs on an isolated `ParseLane` (own local player, `PlayerRegistry`, `RecordsStore`, cast/ADPS trackers); the lane-aware `Instance` accessors resolve to it on any thread bound to it (`ParseLane.BindCurrentThread` / `ParseLane.Enter`).

- **`RaidSourceLoader`** (`EQLogParser.Core/src/control/pipeline/`) → `RaidSource { Player, Lane, Fights, Heals, Lines, FirstTime, LastTime, Registry }`.
- **Display lane:** the window keeps one more isolated lane whose registry is `PlayerRegistry.MergeFrom`'d from the live session and every contributing source; the three builders' `DisplayLane` is bound for their entry points so the Class column and pet rollups work. Pet/roster rows are overwritten by the later source; a class history is replaced only by a longer one.
- **Summaries' host:** `ISummaryHost` (`MainActionsSummaryHost` for the main tabs, `EmbeddedSummaryHost` for Raid Damage) routes the selection broadcast and Copy-to-EQ; an embedded pane does not follow the main window's log-closed / chart / selection signals and `SummaryTable.Embedded` skips the main engine's session-id guard. Column choices persist under `RaidDamageSummaryColumns` / `RaidDamageTankingSummaryColumns` / `RaidDamageHealingSummaryColumns`.
- **Healing** doesn't ride on the merged fights: `RaidHealMerger.Merge` (offset-aligned, deduped) over each source's heals feeds `GenerateStatsOptions.Heals`; a scoped healing builder remembers that list for re-slices.

## Data flow

`RaidSourceLoader`: file lines → `LogProcessor` (static parsers, on the source's lane) → `CombatCapture` → fact tables → `RegistrySeed` / `ClassificationRules` / `FightProjection` → `FightSummarySource` (legacy-shape `Fight`s with `DamageBlocks` / `TankingBlocks`) + `HealSummarySource` (heals). `FightMerger.MergeFromSources` merges the sources' fights; the builders read the merged `Fight`s.

## Tests

Multi-log feature tests live in `EQLogParser.Test/src/control/`: `FightMergerTest` (offset, drift, order-pair dedup, DS filter, asymmetric counts, ModifiersMask wildcard collapse), `FightOffsetDetectorTest`, `FightDriftDetectorTest`, `RaidSourceLoaderTest` (lane isolation, per-source "you"), `PlayerRegistryMergeTest`; `src/integration/` holds the Baseline parity tests (see `docs/RaidDamageParity.md`). `EQLogParser.Wpf.Test/src/ui/RaidDamageViewTest.cs` hosts the real view with real raid logs and reads the three panes back. `DalayaDamageLineParserTest` covers `"you/your"` resolution.

## Done

- Healing tab in Raid Damage (2026-06-13; rebuilt on the engine with R3).
