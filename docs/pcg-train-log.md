# PCG training log

Findings from Catacombs PCG training runs, and tests to run before training on the signals they affect.

## 2026-12-07: Catacombs candidate contract and enemy check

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
