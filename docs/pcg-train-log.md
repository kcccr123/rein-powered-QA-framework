# PCG training log

Findings from Catacombs PCG training runs, and tests to run before training on the signals they affect.

## 2026-12-05: Catacombs candidate contract and enemy check

Setup: game `68edb72` plus the `CatacombsPolicyMapping` and `TreasureChest.ItemCount` changes later committed as
`407f75f`, built through a working copy of `examples/dungeon-navigation/fixtures/catacombs` (since folded into it and
pinned to `407f75f`), image `qa-catacombs:current`. QA agent: `models/cathedral-ppo/mean.onnx`
with the Catacombs holdout settings (`action_limit` 7200, key objectives, gate anchor and trail).

### Candidate smoke (`qa-run-ca72a4f64a43479aba36e1ebf49966a7`)

Eight candidates, each an 8-value action decoded as bounded residuals around the settings' `CatacombsParameters`.

- All eight generated and cleared; no `generation_failed`. The failure path is still unexercised.
- A zero action reproduces the current levels: seeds 833000 and 833001 took 739 and 1033 steps, as before the change.
- The action moves level length a lot: 277 to 7131 steps. All -1 (35x35 grid, 6-tile rooms, 1-tile spacing) took
  7131 steps, near the 7200 limit, so very cramped levels are slow for this agent despite being small.
- `loot_spawned` was 6 everywhere (2 chests x 3 items, no loose loot): the settings fix the treasure room count at 2,
  so `TreasureRoomChance` does not change it. The agent opened chests in 6 of 8 episodes but collected none of the
  spilled items (`treasure_collected` 0). A loot-rate reward term cannot be learned from this agent.
- The collect finalizer failed on a 262-character trial path. Fixed in `qa_framework/platform/finalizer.py`
  (extended-length paths); covered by `test_dataset_reads_trials_past_max_path`.

### Enemy check (`qa-run-0fd77fd6c49d47e2b650c2ed2ed5ac4f`)

`damage_taken` was 0 in all 16 episodes of the two runs before this. The same four default levels were played with
`use_combat_and_loot` on and off; the trial now records `enemies_spawned`, `enemy_engaged_seconds` (time any enemy is
chasing or attacking) and `enemy_attacks_started`.

| Level | Combat on | Combat off |
|---|---|---|
| 833000 | exit, 739 steps, 2 attacks started, 0 damage | death at 664, 23 attacks, 10 damage |
| 833001 | exit, 1033 steps, 1 attack, 0 damage | death at 1345, 17 attacks, 10 damage |
| 833003 | exit, 368 steps, 0 attacks, 0 damage | timeout, 11 attacks, 8 damage |
| 833004 | exit, 435 steps, 1 attack, 0 damage | death at 1433, 17 attacks, 10 damage |

- Outrunning enemies does not protect the agent: it moves at 4 and enemies at 2, but it follows waypoints toward
  keys and the gate, often through enemy rooms. With combat off it died in 3 of 4 levels.
- With combat on, the trial presses attack on every step (base range 1.25, base damage 1 against 3 enemy health). Enemies die inside their 0.4 s
  windup, so no strike lands.
- The agent is either untouchable or usually dead. Damage and deaths therefore do not vary with level design, and
  `EnemySightRange` / `EnemyChasePastRoom` cannot affect a reward built on them.

### Tests to run before using combat signals in the reward

1. **Combat skill setting.** Replace the on/off attack flag with a graded setting in the trial's action code, e.g. a
   reaction delay (attack only after an enemy has been within reach for N steps) or a per-step attack probability.
   Sweep 3-4 values on seeds 833000, 833001, 833003 and 833004 with a zero action. Look for a value where damage is
   nonzero on most levels and deaths are rare.
2. **Enemy knobs move damage.** At that setting, play the same seeds with `EnemySightRange` and `EnemyChasePastRoom`
   at -1, 0 and +1 (all other actions 0). Damage should rise with both; if it does not, drop them from the action.
3. **Loot.** Collecting spilled chest items needs a loot-seeking behaviour first; until then keep loot out of the
   reward. To make loot a level-design choice, the treasure room count (fixed at 2) would also need to be an action.

The combat setting is also the natural skill axis for a population of player types.

### Why the QA agent does not attack on its own

`cathedral-ppo` has two outputs, movement only (`QaLocalMovementPolicyMapping.ActionSize` = 2; its decoder leaves
attack and interact false). Every attack and chest opening comes from the trial: with `use_combat_and_loot` on,
`DungeonNavigationTrial.ApplyAction` sets attack and interact on every step. "Combat on" therefore means a perfect,
reflexive fighter, not the agent's skill; that is why test 1 above changes the trial, not the model.

## 2026-12-07: Training driver dry run (`Training/pcg_qa_loop.py`, game repo)

One PPO update of 96 candidates (6 containers x 16 levels), run `runs/pcg/1207-122956`.

### Result

The loop works end to end: 96 levels in 268 s, evidence matched to every candidate, checkpoint and
`pcg-catacombs.onnx` written. Update 1: mean reward 1.65, clear rate 0.94, mean time fit 0.47, median steps of
clears 1476, 5 timeouts at 7200, no generation failures reported. These numbers are not a baseline: the step counts
are distorted by the frame-cap issue below.

### Issues found

1. **Exit opens late under load (frame cap).** Clears ended on the same step counts on different levels: 367 (x3),
   700 (x4), 1033 (x5), 1367, 1700 (x2), 2033, a 333-step cadence. In one 1033-step level the agent held all keys
   at step 900, reached the exit at 1010 and pushed against the locked barrier until 1033. Cause:
   `DungeonNavigationTrial.OnUnitStart` set `Time.timeScale = 100` but left `Time.maximumDeltaTime` at Unity's
   default 1/3 s, so a slow frame (six containers sharing the CPU) ran up to 33.3 game-seconds = 333 action steps,
   and `Update`-driven game code ran only between them. `ExitKeyGate` unlocks in `Update`; enemy behaviour may also
   depend on it (unverified). The clear time then depends on machine load, not only the level, which the pacing reward
   would learn. `CathedralTrainingEnvironment` already capped `maximumDeltaTime` at one step; the trial now does too.
   Every Catacombs result before this fix (holdout, both smokes, the enemy check) was measured without the cap.
   It may also explain:
   - the enemy check's "enemies die inside their windup": with combat on, the attacks run every step while enemy
     logic may only update between frames;
   - level `small-wide-833002` taking 277 steps in one run and 292 in another on an identical level.
   Both need re-checking on the fixed image.

   **Verified on the rebuilt image** (run `runs/pcg/1207-130007`, the same 96 seeds and actions, so pairs match
   level for level). The 333-step clusters are gone; the only repeated count is the 7200 timeout. 67 levels took
   exactly the same steps as before, so the simulation is deterministic per seed. Every level that changed ended
   sooner, with all clustered clears moving off the boundary: 367 to 204-311, 700 to 533-664, 1033 to 861-1019,
   1700 to 1553 and 1614. 6 clears still end 7-63 steps after first coming within 2.5 of the exit, at varied counts;
   their tracks show the agent circling at 1.3-2.9 from the exit, so that is navigation, not the gate. Wall clock was
   unchanged (269 s against 268 s for the update). Damage was nonzero in 6 of 96 levels (0.7-3.5) against 4 before
   the fix, so the cap is not the whole story behind the enemy check's zero damage; that still needs the combat
   tests. The `invalid_key_layout` level now counts as a generation failure (reward -1).
   Fixed-image update 1: mean reward 1.63, clear rate 0.94, mean time fit 0.46, median clear 1476.5 steps.
2. **Invalid key layouts scored as neutral.** One candidate ended at step 0 with `end_reason`
   `invalid_key_layout` (the generator placed fewer exit keys than the level requires). The trial does not set
   `generation_failed` for this, so it scored 0 instead of the -1 penalty. The driver now treats it as a generation
   failure.
3. **Trial folders past the Windows path limit.** The first launch failed before any level ran: `[WinError 206] The
   filename or extension is too long` creating a 251-character trial folder. The driver's layout
   (`runs/pcg-catacombs/<yyyymmdd-hhmmss>/updates/update-0001/qa-run-*/...`) nested about 22 characters deeper than
   the holdout runs. Shortened to `runs/pcg/<mmdd-hhmmss>/u0001`, 228 characters, the same depth as runs that worked.
   This only buys room: the framework should create trial folders with extended-length paths, as the collect
   finalizer now does.

### Earlier issues, same day

- **Collect finalizer failed past MAX_PATH** (262-character trial path). Fixed with extended-length paths in
  `finalizer.py`; `test_dataset_reads_trials_past_max_path`.
- **Model conversion dominated short runs.** Converting the QA model to Sentis took 4.6 minutes per run against about
  2 minutes of play. Converted models are now cached across runs (`model_preparation.cache_dir`), keyed by the ONNX
  bytes, the converter source, the inference package version and the Editor path.
- **Damage was always 0.** See the enemy check above; the reward leaves damage, deaths and loot out until the
  combat-skill tests pass.
