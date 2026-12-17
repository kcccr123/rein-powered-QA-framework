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

## 2026-12-07: Preliminary 10-update run (`runs/pcg/1207-131258`)

Fixed image, game `156f0f3`, framework `2b74cfa`; 96 levels per update, PPO settings as in `pcg-catacombs.yaml`.

| Update | Mean reward | Clear rate | Time fit | Median clear steps | Generation failures |
|---|---|---|---|---|---|
| 1 | 1.632 | 0.94 | 0.46 | 1476 | 1 |
| 2 | 1.628 | 0.96 | 0.42 | 1395 | 0 |
| 3 | 1.640 | 0.97 | 0.44 | 1355 | 1 |
| 4 | 1.611 | 0.96 | 0.41 | 1800 | 0 |
| 5 | 1.708 | 0.95 | 0.53 | 1568 | 1 |
| 6 | 1.755 | 0.95 | 0.56 | 1618 | 0 |
| 7 | 1.593 | 0.93 | 0.42 | 1506 | 0 |
| 8 | 1.618 | 0.93 | 0.45 | 1791 | 0 |
| 9 | 1.571 | 0.93 | 0.40 | 1357 | 0 |
| 10 | 1.626 | 0.92 | 0.47 | 1444 | 0 |

No learning. The rise at updates 5-6 reverted. One level's reward has a standard deviation of 0.55, so a 96-level
mean is only good to about +/-0.06 (1 SE): every update is within noise of the first. Action means stayed within
+/-0.25 of zero and the spread stayed near 0.55; the policy wandered rather than converged.

Across all 960 levels the actions explain 1% of reward variance in a linear fit. Grid width and height do move level
length (correlation with log steps +0.30 and +0.25), but reward barely depends on them, because the pacing band
rewards a middle length and today's levels already sit near it (median about 1500 against a 1700 target). Most
reward variance comes from the seed and the agent, not the settings.

Before longer runs, measure how much the seed alone varies the steps: play the zero action on 30 or more seeds. If
that spread already covers the band, pacing per level is mostly out of the generator's control and the reward needs
to score settings over several seeds, or the band needs a target the current levels miss.

## 2026-12-07: Seed spread vs settings (`runs/pcg/seeds-1207-140639`)

The same 32 seeds played with three settings: zero action, smallest grid (grid actions -1) and largest grid (+1).

| Settings | Clears | Clear steps p10-p90 | Median | Clears in 1400-2000 | Mean reward |
|---|---|---|---|---|---|
| Small grid | 29 (2 `invalid_key_layout`, 1 timeout) | 158-1421 | 404 | 7% | 1.17 |
| Zero action | 30 (2 timeouts) | 529-2647 | 1629 | 27% | 1.74 |
| Large grid | 30 (2 timeouts) | 1289-4294 | 2702 | 27% | 1.59 |

- **The seed spread is wide.** At fixed settings the middle 80% of clears span roughly 5x in steps, and only 27% land
  in the full-credit band. One level says little about whether its settings were good.
- **The settings still matter.** Grid size moves the median from about 400 to 1600 to 2700 steps; on the same seed the
  large grid was longer than the zero action on 75% of seeds. Averaged over 32 seeds the three are clearly apart.
- **The zero action is already the best of the three for this reward.** Its median sits next to the 1700 target.
  The 10-update run had nothing better nearby to find, and single-seed scoring could not resolve the small
  differences it explored. The loop works; the objective was already met by the current levels.

## Decisions (2026-12-07)

1. **Condition the PCG model on the player.** A fixed pacing target gives nothing to learn. The model's input becomes
   a player state computed from that player's recent rounds; the output stays the 8 level settings. Levels shift as
   the state shifts.
2. **Per-level reward first (option B).** Each level is scored on its own against what suits that player
   (`gamma` 0); the history only shapes the input. Whole-session reward (option A: one episode per session, `gamma`
   near 1, so the model can plan, e.g. an easy level before a hard one) comes later. It needs a reward that depends
   on the future (skill growth, not quitting) and far more data, and starts from option B's weights.
3. **Persistent simulated players, one round per update.** A population of players (e.g. 96), each with a profile,
   a history and a state. Each update plays every player's next level in parallel, then updates their states.
4. **Player state from measures that describe the player, not the level.** Raw completion time partly reflects the
   level the model chose, which risks a feedback loop (big level, slow time, judged a slow player, small level, ...).
   Prefer steps per room or per explored tile, clear rate, keys per level, damage per enemy encounter, or time
   relative to a reference time on the same level.
5. **Score settings on several seeds** (e.g. 4 per setting) so that seed luck averages out.

## Next work

1. **Player types from one QA model.** Expose skill settings in the trial (reaction delay or attack probability for
   combat, movement noise via `policy_action_std`, possibly a speed or decision-delay factor) instead of training
   separate agents. Check they give clearly different players on fixed levels, the way grid size gave clearly
   different lengths. This includes test 1 of the combat plan above.
2. **Player state logic** in the driver: a deterministic summary of each player's last N rounds (decision 4).
   Done 2026-12-09 as a module; wiring it into the driver is step 4 (see below).
3. **Players that change over a session.** The frozen QA agent never improves, so a player's state only drifts with
   noise. Schedule skill changes (e.g. combat skill rising every few rounds) so the model sees players who improve
   or struggle.
4. **Driver changes:** persistent players, the state as the observation, per-player reward, several seeds per
   setting.
5. **Open: the per-player reward.** What a good level for a player means still needs choosing, e.g. completion time
   in a band relative to that player's own pace, a target clear rate, or some damage without death.

## 2026-12-07: Player skill settings (next work, step 1)

Each candidate can now carry a `player` profile; leaving it out gives today's agent. Code:
`Assets/Trials/DungeonNavigationTrial.cs` (hooks `AttackThisStep()` and `MoveSpeedScale`, defaults unchanged for
every trial) and `fixtures/catacombs/CatacombsTrial.cs` (reads the profile per level, records it as `player_id`,
`player_reaction_seconds`, `player_move_speed_scale` and `attacks_withheld`).

- `reaction_seconds`: attack only once an enemy has stayed within 2 units (the player's reach) for this long.
- `move_speed_scale`: fraction of full speed, applied after normalizing the move so diagonals slow equally.

Both sweeps played 12 profiles on the same 8 zero-action levels (seeds 1500000-1500007).

**Movement noise was tried first and dropped** (`runs/pcg/players-1207-154945`). Scaling the QA model's sampling
noise by 0.5, 1 or 2 changed each level's steps a lot but in no consistent direction (x0.5 was faster on half the
levels, slower on the other half): it reshuffles the path rather than making a worse player.

**Reaction delay x speed** (`runs/pcg/players-1207-160421`):

| Profile | Median clear steps | Steps per room | Mean damage | Levels with damage | Deaths / timeouts |
|---|---|---|---|---|---|
| reaction 0, speed 1 (today) | 1013 | 55 | 0.0 | 0% | 0 / 0 |
| reaction 0, speed 0.75 | 1377 | 75 | 0.3 | 12% | 0 / 0 |
| reaction 0, speed 0.5 | 1664 | 98 | 0.1 | 12% | 0 / 1 |
| reaction 0.3, speed 1 | 1013 | 55 | 0.5 | 38% | 0 / 0 |
| reaction 0.6, speed 1 | 1013 | 55 | 3.9 | 88% | 0 / 0 |
| reaction 1.0, speed 1 | 1013 | 55 | 4.6 | 88% | 0 / 0 |
| reaction 1.0, speed 0.75 | 1096 | 58 | 6.9 | 100% | 2 / 0 |

- **The two settings are close to independent axes.** Speed sets pace (median 1013 to 1377 to 1664 steps; slower
  on 6 of 8 levels at 0.75 and 7 of 8 at 0.5) and barely changes damage. Reaction sets damage (about 0, 0.5, 4, 5-7)
  and never changes time: on a given level the steps are identical at every reaction delay, because enemies do not
  slow the player.
- The defaults reproduce today's agent exactly (same per-level steps as the noise sweep's default profile).
- Speed is not a clean 1/speed scaling: steps per room rose 1.8x at half speed, and single levels still swing (seed
  1500007: 2097, 5446, 2774 steps at speed 1, 0.75, 0.5). One timeout at speed 0.5 (seed 1500005), none at 1.
- Deaths stay rare (2 of 96, both at reaction 1.0): health 10 against 3-8 damage on most levels. A death axis needs
  harsher players or levels.
- The combat result settles test 1 of the combat plan: the zero damage earlier came from a perfect reflex fighter.
  Damage now varies with the player; whether it varies with the enemy settings (test 2) is still open.

## 2026-12-09: Player state (next work, step 2)

Code: `Training/player_state.py` in the game repo (tests in `test_player_state.py`). It is not wired into the
driver yet; that is step 4. A `Player` keeps its hidden profile and every round it played. Its state is computed
from the last 4 rounds (`history_rounds`), with each feature mapped to [-1, 1]:

| Feature | Computed from the evidence | Measures |
|---|---|---|
| `move_rate` | median over rounds of distance moved per step / 0.4 (full speed 4 units/s x 0.1 s) | pace |
| `hit_rate` | total damage taken / total enemy attacks started (pooled over rounds) | reaction |
| `clear_rate` | fraction of rounds that reached the exit | survival |
| `history` | rounds available / 4 | how much to trust the rest |

A feature with no data yet sits at 0, so a fresh player is `[0, 0, 0, -1]`. A level with no steps played (failed
generation, too few keys) is not a round. All four can be computed for a human in the showcase game (distance per
second / move speed for `move_rate`); that game will need the same logic in C#.

**Why these measures** (checked on runs that already existed; no new runs):

- **Steps per room leaks the level.** For the same default player on the same 32 seeds
  (`runs/pcg/seeds-1207-140639`), the median was 45 steps per room on the small grid vs 87 on the zero action and 85
  on the large grid. One level's value also swings widely (sd of log about 0.6, i.e. +-60%). Steps per viewed cell
  and steps per grid area did no better. Per-level seed luck is as large as the whole gap between speed 1 and 0.5,
  so no level-only normalizer was used.
- **Distance per step does not leak the level.** Same player, same seeds: 0.31 / 0.33 / 0.34 units per step on
  the small / zero / large grids. Across players (`runs/pcg/players-1207-160421`) it was 0.354 / 0.261 / 0.183 at
  speed 1 / 0.75 / 0.5, and the per-level ranges did not overlap (0.31-0.38, 0.23-0.28, 0.18-0.19). It needs no
  new evidence: each step's position is already recorded in `movement`.
- **Damage per enemy attack is independent of speed and enemy count.** Pooled over 8 levels: 0.00-0.19 at reaction
  0 or 0.3, and 0.46-0.58 at 0.6 or 1.0, at every speed.

**Replaying the player sweep through the state** (each profile's 8 levels in seed order):

- `move_rate` separates the three speeds from round 1 (+0.89 / +0.40 / -0.05) and stays there.
- `hit_rate` needs a few rounds. After round 1 it is noisy: a slow reactor's first level may have no hits. After
  round 4 every fast reactor (reaction 0 or 0.3) sits at -0.78 or below and every slow one (0.6 or 1.0) at +0.14 or
  above. The window over rounds 5-8 is closer (-0.58 to -0.90 vs -0.23 to -0.03) but still apart. It only reaches
  about +0.5, because at most about 60% of enemy attacks land.
- `clear_rate` dips only on the timeouts and the 2 deaths.

**Still open:**

- The reward. The state now says how fast a player is, so a fixed completion-time target per player becomes a
  learnable task: a slow player needs a smaller level to land in the band. Whether the target is fixed (e.g.
  1700 steps for everyone) or relative to the player's pace is decision 5.
- Reaction does not change completion time, so with a time-only reward `hit_rate` cannot affect the level. It
  matters once damage or death enters the reward, or once the enemy settings are shown to change damage (test 2).

## 2026-12-09: First player-conditioned run (`runs/pcg/1209-194109`, step 4)

Driver (game repo `ace4c5b`):
- 48 persistent players (12 profiles x 4 copies). Each update, a player's state picks one setting, which is played
  on 2 seeds (96 levels per update).
- The player's reward is the mean of those 2 level scores, with the same 1400-2000 step band for everyone.
- Histories restart every 5 updates. PPO batch size 24, `gamma` 0.
- A 1-update dry run (`1209-193540`) confirmed every level ran with its player's profile (96 of 96 match).

20 updates, about 5 minutes each.

- **The reward did not clearly rise:** 1.45-1.57 over updates 1-15 and 1.53-1.62 over 16-20. One update's mean
  moves about +-0.05 by chance.
- **Sampled actions are too noisy to read per update.** Each speed group's mean grid action moves about +-0.15 by
  chance, and median steps for half-speed players ranged from 1258 to 2974 between updates.
- **The model's mean action** (`update-0020`, typical states from the sweep replay):

  | State | Grid (mean of width, height) | Room size | Hallway width |
  |---|---|---|---|
  | Fresh player | +0.08 | -0.17 | +0.28 |
  | Speed 1 | -0.16 | +0.24 | -0.29 |
  | Speed 0.75 | -0.21 | +0.20 | -0.39 |
  | Speed 0.5 | -0.25 | +0.16 | -0.46 |

  At update 1 all three were about +0.03; at update 10, -0.14 / -0.15 / -0.16.
- **Conditioning has started, in the right direction, but it is tiny.** Slower players get smaller grids and
  narrower hallways. The gap from speed 1 to 0.5 is only 0.09 in grid action, about 3% of grid size. The fresh
  state is treated differently from every known state.
- **The shared shift is partly wrong for fast players.** Speed 1 players clear the zero-action level in about 1000
  steps, below the band, so they need larger grids (about +0.8 by the seed-spread numbers), not -0.16. Slow players
  (about 1660 at zero action) are already in the band near 0.
- **The action spread never narrowed** (std 0.59-0.61 for all 8 actions), so the model is still mostly exploring.
  Five of the eight actions (treasure, enemy sight, chase, spacing, hallway) barely change completion time. They
  add noise to every sample without being able to earn reward.

Likely fixes, in order:
1. Train only the size actions (grid width, grid height, room size) and hold the other five at 0.
2. Start with less spread, or use a higher learning rate.
3. Run more updates.

## 2026-12-10: Size-only run (`runs/pcg/1209-214113`)

Game repo `46040be`, all three fixes:
- The model outputs only grid width, grid height and room size. The driver sets the other five actions to 0, so
  the exported ONNX has 3 outputs and deployment must place them the same way.
- `log_std_init` -1.0 (spread about 0.37).
- 40 updates, about 5-6 minutes each. ONNX exported.

**Model mean action by state** (from the probe of typical states):

| State | Update 10 grid / room | Update 20 grid / room | Update 40 grid (width, height) / room |
|---|---|---|---|
| Fresh player | 0.00 / -0.13 | -0.09 / -0.01 | -0.11 (-0.36, +0.13) / -0.20 |
| Speed 1 | +0.11 / +0.27 | +0.15 / +0.21 | +0.26 (+0.49, +0.03) / +0.52 |
| Speed 0.75 | +0.09 / +0.23 | +0.12 / +0.17 | +0.19 (+0.44, -0.05) / +0.45 |
| Speed 0.5 | +0.07 / +0.18 | +0.10 / +0.13 | +0.13 (+0.38, -0.13) / +0.37 |

- **Conditioning is in the right direction and growing.** The fast-slow gap in mean grid action was 0.04 at update
  10, 0.05 at 20 and 0.13 at 40. Room size shows the same order (+0.52 vs +0.37). Fast players get the largest
  levels, which they need: about 1000 steps at the zero action is below the band.
- **The level is still too large for slow players.** Slow players were already in the band near the zero action,
  but every known state gets larger rooms and wider grids. The model learned the order but not yet the right level
  for each group.
- **Grid height barely moves** (+0.13 to -0.13) and only width tracks speed. Width and height probably do the same
  job, so either one can carry it.
- **The action spread stayed at 0.36**, and the reward did not clearly rise: 1.41-1.66 per update, about 1.53 over
  both the first and the last five. Per-update reward cannot show whether the conditioned levels are better: it mixes
  fresh and partial histories with seed noise.

**Not yet measured:** whether the trained model's levels fit each speed better than today's levels. That needs an
evaluation: the mean action for each profile vs the zero action, on the same seeds, several seeds each.

## 2026-12-10: Evaluation of the size-only model (`runs/pcg/eval-1210-012415`)

Method:
- Players with speed 1, 0.75 and 0.5 (reaction 0), each with its typical full-history state.
- Each played the same 16 seeds (1600000-1600015) twice: once with `update-0040`'s mean action, once with the zero
  action. 96 levels, one suite run.

| Speed | Levels | Reward | Time fit | Clears | Median clear steps | Clears in 1400-2000 | Model - zero, paired |
|---|---|---|---|---|---|---|---|
| 1 | today (50x50, room 10) | 1.67 | 0.56 | 14 | 1634 | 4 | |
| 1 | model (57x51, room 12) | 1.62 | 0.43 | 15 | 1275 | 2 | -0.06 +- 0.21, better on 7/16 |
| 0.75 | today | 1.70 | 0.53 | 15 | 2056 | 4 | |
| 0.75 | model (57x49, room 12) | 1.75 | 0.50 | 16 | 1844 | 3 | +0.05 +- 0.20, better on 8/16 |
| 0.5 | today | 1.50 | 0.32 | 15 | 2883 | 1 | |
| 0.5 | model (56x48, room 11) | 1.39 | 0.36 | 13 | 1871 | 2 | -0.11 +- 0.23, better on 7/16 |

- **No measurable improvement.** Every paired difference is within one standard error of zero. The three speeds'
  levels differ by only 1-3 tiles of grid.
- **Correction to the two run entries above.** They said speed 1 players take about 1000 steps at the zero action.
  That came from the 8-seed sweep, which happened to have short levels. On 32 seeds (seed spread) and these 16, the
  zero action gives about 1630 for speed 1, already in the band. Speed 0.5 takes about 2900 and needs smaller
  levels. So the right conditioning is about 0 for fast players and smaller for slow ones, not larger levels for
  fast players.
- **A larger max room size may make levels shorter.** At all three speeds, the model's levels (slightly wider grid,
  room size 10 to 11-12) had fewer median steps than today's: 1634 to 1275, 2056 to 1844, 2883 to 1871. Fewer,
  larger rooms may mean fewer doors to find. This is 16 seeds per speed and not tested separately.
- **The main limit is sample efficiency.** The effects that matter (about 2x in steps between speeds, a few tiles
  of grid) are smaller than the single-level noise. PPO's per-update gradient from 48 noisy rewards moved the
  policy slowly and partly in the wrong direction.

Next: the 40 training updates already hold 3,840 levels with varied actions and player speeds. Fitting steps
against speed and the three actions on that data shows each action's real effect (including the room size sign)
and the best setting per speed, with no new runs. That says whether a better optimizer or a better objective is
needed.

## 2026-12-10: What the size actions do (fit on `runs/pcg/1209-214113`)

Least squares on the run's 3,821 generated levels (3,413 cleared). Inputs: the three actions and log2 of player
speed. Effects are for +1 action, the top of each range: grid +30%, max room size 10 to 14 tiles.

| Outcome | Grid width +1 | Grid height +1 | Max room size +1 | Half speed |
|---|---|---|---|---|
| Rooms (mean 19.6) | +5.6 | +5.9 | **-3.2** | 0 |
| Floor area the generator fills (`MinFloorTiles`, about 900) | +311 | +307 | **0** | 0 |
| Clear steps | x1.49 | x1.51 | **x0.88** | x1.60 |
| Step the exit is first seen | x1.59 | x1.41 | **x0.84** | x1.77 |
| Step all keys are held | x1.56 | x1.60 | **x0.85** | x1.63 |
| Steps per room | x1.11 | x1.11 | x1.03 (+-0.03) | x1.58 |

Standard errors are about 0.04 in log2 steps (about 3%).

- **Larger rooms make the level shorter, not bigger.** The floor area to fill is set by the grid alone
  (`CatacombsPolicyMapping` sets `MinFloorTiles` from the grid area). A larger max room size splits about the same
  floor into fewer, larger rooms, so there are fewer doorways to find. Time per room barely changes, so total time
  follows the room count down. Larger rooms also show more at once: the exit is first seen about 16% sooner and the
  keys are collected about 15% sooner. "Room size" is therefore a fragmentation setting, not a size setting.
- **The grid is the real size setting.** Both dimensions together multiply clear steps by about 2.25 at +1.
- **Speed works as expected:** half speed takes about 1.6x the steps.
- **Seed luck dominates:** the fit explains 15% of the variance in log steps. Clear rate barely depends on the
  actions (88-89%, slightly lower on larger grids).
- **The evaluation's "shorter at every speed" was mostly noise.** By this fit the model's evaluation levels (grid
  about +0.13, room about +0.4) should be slightly longer, not 10-35% shorter. 16 seeds per speed cannot resolve
  it.
- `doorways_crossed` is always 0 in Catacombs (the doorway tracker is only set up in Cathedral), so doorways were
  not measured directly.

**Grid action that puts the typical (geometric mean) clear at 1700 steps**, with room size at 0:

| Speed | Typical clear at zero action | Grid action |
|---|---|---|
| 1 | 1246 | +0.38 |
| 0.75 | 1514 | +0.14 |
| 0.5 | 1993 | -0.20 |

The geometric mean sits below the median (1630 at speed 1 on the evaluation seeds), so these settings show
direction and spread more than exact values. The useful spread between fast and slow players is about 0.6 in grid
action; the PPO model learned 0.13. The effects are real and large enough to condition on. The bottleneck is how
slowly PPO extracts them from noisy single-level rewards.

## 2026-12-10: Completion time is too noisy to tailor; what the settings do control

**Predictor of completion time** (`Training/level_model.py`, game repo, uncommitted):
- Least squares on state, action and state x action. Held-out R2 0.12 (fit on updates 1-30, tested on 31-40).
- Even the best tailoring it finds raises the expected score (clear + time band) only from 1.26-1.42 to about 1.50.
- Its best settings are corners that the data barely covers, so they are partly extrapolation.

**Why completion time cannot be tailored per level:**
- A single level's length varies about 2x either way at fixed settings, which is wider than the band.
- Layout facts known before play (room count, spawn-exit distance) raise R2 only from 0.15 to 0.19.
- On the same layouts at different speeds, 5 of 8 levels scaled smoothly but 3 swung 0.46x-6.7x: the agent took a
  different route.

**Decision (user, 2026-12-10):** "tailored" no longer means hitting a completion time. It means level properties
that the settings measurably control (e.g. exit keys, room size and count, enemies), chosen for the player.

**What each setting controls** (`runs/pcg/1209-194109`, all 8 actions varied with spread about 0.57; 1,913 levels):

| Outcome (mean) | Grid W +1 | Grid H +1 | Room size +1 | Spacing +1 | Treasure +1 | Sight / chase +1 | Reaction +1 s | R2 |
|---|---|---|---|---|---|---|---|---|
| Rooms (19.1) | +5.9 | +5.9 | -3.4 | -1.5 | -1.0 | 0 | 0 | **0.75** |
| Enemies spawned (8.5) | +2.8 | +2.9 | -1.6 | -0.8 | -0.4 | 0 | 0 | **0.49** |
| Enemy attacks started (6.5) | +2.2 | +2.2 | -1.7 | -0.6 | -0.5 | 0 | +7.9 | 0.45 |
| Damage taken (2.5 of 10) | +0.8 | +0.7 | -0.5 | -0.3 | -0.3 | 0 | +5.8 | **0.55** |
| Died (5%) | +4 pts | +5 pts | -4 pts | 0 | 0 | 0 | +15 pts | 0.12 |
| Cleared (90%) | -6 pts | -7 pts | +7 pts | 0 | 0 | 0 | -11 pts | 0.07 |
| Chests spawned (2.0) | 0 | 0 | 0 | 0 | **0** | 0 | 0 | 0.03 |
| log2 clear steps | +0.57 | +0.55 | -0.24 | 0 | 0 | 0 | 0 | 0.23 |

Hallway width changed only rooms (-0.4) and steps a little. Values shown as 0 were within 3 standard errors of 0.

- **Reliably controlled:** room count (R2 0.75) and enemy count (0.49; about 0.45 enemies per room), and through
  them combat. Damage depends on the level (bigger grid, more damage) and strongly on the player's reaction.
- **Treasure room chance changes no chest or loot count** (about 2 chests whatever the action). It only removes
  about one room. Either chests are placed separately from treasure rooms or the setting does not reach them.
  Needs a look before it is used.
- **Enemy sight and chase range have no measurable effect** on attacks, damage or deaths, which answers combat test
  2: the enemy settings in the mapping do not move damage. Only enemy count does.
- **Exit key count** (`ExitKeyCount`, 3) is a generator setting not yet in the action mapping. It would be an exact,
  visible control.

## 2026-12-10: Reward v2, "as much challenge as the player can handle"

Decisions (user, 2026-12-10):
- Tailoring means level content chosen for the player, as much as they can handle.
- The completion-time predictor is dropped (deleted, never committed). The new reward is built from outcomes the
  settings control far better than time, so plain PPO on real plays comes first. A predictor only comes back if
  learning is slow again.

Game changes (game repo):
- `CatacombsParameters.EnemyCountScale` (default 1) multiplies each room's enemy draw (settings: 0 or 1 per room).
  At 1 nothing extra is drawn, so today's levels stay identical. Otherwise the leftover fraction becomes one more
  enemy by chance, so the expected count scales linearly.
- `CatacombsPolicyMapping` appends two actions, so `ActionSize` goes from 8 to 10. Earlier checkpoints do not load.
  - `ExitKeyCount` (index 8): 3 +- 2 keys, at least 1.
  - `EnemyCount` (index 9): enemy scale 1 +- 0.75.

Driver (`pcg_qa_loop.py`):
- Trained actions: grid width, grid height, max room size, exit key count, enemy count (5 outputs).
- Reward per level:
  - generation failure -1; death -0.5; timeout 0;
  - a clear earns 1 plus pressure plus content:
    - **pressure**, 0-1: full for 2-6 damage taken (health 10), falling to 0 at no damage and at 9;
    - **content**, 0-1.5:
      - rooms / 35 (today about 19), weight 0.5;
      - (keys - 1) / 4, weight 0.5;
      - enemies / 20 (today about 8.5), weight 0.5;
      - multiplied by an in-time factor: full up to 3400 steps, 0 at 5400.
  - Maximum 3.5. Today's level for a quick-reflex player earns about 1.7.
- What should emerge: slow-reaction players get fewer enemies and smaller levels (or they die, or take more than 6
  damage). Quick-reflex players get more of everything until damage, deaths or the time cap stop it. Slow movers
  hit the time cap sooner.
- Reaction 0 players take almost no damage anywhere, so they can never earn pressure credit. That is a constant
  for them and does not change their best level.

**Image and trial fixes found while checking:**
- `fixtures/catacombs/build.ps1` builds the game sources of a pinned game commit, not the working copy, so the
  new actions needed the game commit first. The pin moves from `407f75f` to `00aaf89`; between them the game repo
  only changed `Training/`. The first rebuild silently kept the old 8-value mapping, and every episode failed with
  "Catacombs actions need 8 values".
- `CatacombsTrial` checked placed keys against the settings' `ExitKeyCount` (3), not the candidate's. Every
  level with another key count was flagged `invalid_key_layout`, although the generator had placed the requested
  keys. It now checks the decoded count.

**Check** (`runs/pcg/v2check-1210-025347`): one player (reaction 0, speed 1) on seeds 1500000-1500007, 6 settings.

| Setting | Keys | Rooms | Enemies | Mean steps | Ends |
|---|---|---|---|---|---|
| Zero action | 3 | 19.4 | 8.5 | 1202 | 8 exits |
| Keys -1 | 1 | 19.4 | 9.4 | 1276 | 8 exits |
| Keys +1 | 5 | 19.4 | 9.9 | 2427 | 7 exits, 1 timeout |
| Enemies -1 | 3 | 19.4 | 2.0 | 1232 | 8 exits |
| Enemies +1 | 3 | 19.4 | 12.0 | 2002 | 7 exits, 1 timeout |
| Grid, keys and enemies +1 | 5 | 31.5 | 25.6 | 3776 | 7 exits, 1 timeout |

- The zero action reproduces the earlier sweep's steps exactly on all 8 seeds, so today's levels are unchanged.
- Enemy +1 gives 1.41x enemies, not the intended 1.75x. Extra draws of Unity's shared random stream shift the
  later per-room draws, so this is likely 8-seed noise on top of fewer 1-draws; not investigated. The effect is
  monotonic and large, which is enough for training.
- Key and enemy changes also shift the layout's later random draws (enemy counts on the keys rows differ from the
  zero action). Expected: only the zero action promises identical levels.

## Challenge-reward run (`runs/pcg/1210-025706`)

40 updates, reward v2, 5 trained actions (grid width, grid height, max room size, exit keys, enemy count), 48
players, 96 levels per update, about 4.8 min per update.

- Mean reward rose from about 1.8 (updates 1-5) to 2.0-2.2 (updates 36-40). Update 40 hit 2.24, clear 0.95.
  Content went from 0.59 to about 0.78; pressure stayed near 0.4. Generation failures stayed at 0-2 per 96.
- Action std fell from 0.37 to 0.36, so the policy is still exploring at nearly the starting width.

**Per reaction time, early = updates 1-5, late = updates 36-40** (levels the players actually got):

| Reaction | Phase | Reward | Death | Damage | Rooms | Keys | Enemies | Median steps |
|---|---|---|---|---|---|---|---|---|
| 0 | early | 1.63 | 0.00 | 0.1 | 19.7 | 3.1 | 8.6 | 1954 |
| 0 | late | 1.94 | 0.00 | 0.3 | 22.4 | 4.2 | 12.8 | 2256 |
| 0.3 | early | 1.58 | 0.00 | 0.4 | 19.3 | 2.9 | 7.9 | 1616 |
| 0.3 | late | 1.92 | 0.00 | 0.5 | 23.8 | 4.4 | 14.5 | 2242 |
| 0.6 | early | 2.20 | 0.04 | 4.4 | 19.1 | 3.2 | 8.3 | 1827 |
| 0.6 | late | 2.27 | 0.03 | 3.5 | 18.6 | 4.0 | 7.3 | 1928 |
| 1.0 | early | 1.96 | 0.14 | 4.8 | 19.3 | 2.9 | 7.5 | 1392 |
| 1.0 | late | 2.01 | 0.11 | 5.0 | 19.3 | 3.8 | 7.8 | 1656 |

**Final policy's mean action at each profile's average late state** (columns: grid w, grid h, room, keys, enemies):

| Profile | State [move, hit, clear, history] | Grid w | Grid h | Room | Keys | Enemies |
|---|---|---|---|---|---|---|
| r0 s1 | [0.55, -0.62, 0.65, 0.4] | -0.12 | +0.20 | -0.77 | +0.77 | +0.44 |
| r0 s0.5 | [-0.11, -0.45, 0.68, 0.4] | -0.10 | +0.19 | -0.65 | +0.63 | +0.43 |
| r0.3 s1 | [0.57, -0.68, 0.68, 0.35] | -0.13 | +0.22 | -0.84 | +0.80 | +0.50 |
| r0.3 s0.5 | [-0.11, -0.74, 0.52, 0.4] | -0.08 | +0.27 | -0.83 | +0.62 | +0.62 |
| r0.6 s1 | [0.52, -0.08, 0.68, 0.38] | -0.12 | +0.00 | -0.28 | +0.64 | +0.01 |
| r0.6 s0.5 | [-0.09, 0.15, 0.72, 0.38] | -0.10 | -0.04 | -0.07 | +0.47 | -0.08 |
| r1 s1 | [0.59, -0.06, 0.4, 0.4] | -0.10 | -0.04 | -0.15 | +0.52 | -0.08 |
| r1 s0.5 | [-0.12, 0.16, 0.58, 0.4] | -0.08 | -0.06 | +0.01 | +0.39 | -0.12 |
| fresh | [0, 0, 0, -1] | -0.09 | +0.02 | -0.41 | +0.29 | +0.19 |

- **First clear tailoring.** The policy splits on hit rate. Players who dodge (hit rate about -0.7) get more
  enemies (+0.5), smaller max rooms (-0.8, which means more rooms) and more keys (+0.8). Players who get hit (hit
  rate about 0) get no extra enemies, today's room size and fewer extra keys. In delivered levels: 13-15 enemies vs
  7-8, and 22-24 rooms vs 19.
- **Speed matters less.** Slow movers get fewer extra keys (+0.6 vs +0.8) and slightly less room shrinking, as the
  time cap predicts. The gap is small.
- Grid size is barely used (-0.1 width, +0.2 height for dodgers). Shrinking max room size is the cheaper way to add
  rooms, since it does not add steps (fit above: x0.88 steps per +1).
- Slow-reaction players already sit in the 2-6 damage band at today's enemy count, so the policy left enemies alone
  for them. Their deaths (0.11 for reaction 1) did not go down.
- Quick-reaction players still take under 1 damage with 13-15 enemies, so they earn no pressure credit. Enemies
  are at 0.65-0.75 of the 20 cap; more enemies would add content but not pressure.
- Keys rose for everyone, including the fresh state. Keys are content with little risk, so this part is more "add
  keys" than tailoring.

## 2026-12-12: New Catacombs generator settings (game repo, no training yet)

The model's 5 actions and 4 inputs were too narrow, so before redesigning them the generator gained new settings
for arenas, puzzle rooms and monsters. They were built on `catacombs-sealed-rooms` (branched off `main` at
`3bc8d08`, pushed, so they can be tried in InitialGenerationScene) and merged into `pcg-training-loop-mac` as
`3109f58`. All the new settings are in `CatacombsParameters` and none is a model action yet. With every new
setting at its default, all 200 checked layouts are identical to before.

**Settings**

| Setting | Default | What it does |
|---|---|---|
| `PuzzleRoomCount` | 0 | Puzzle set rooms per level. Each is a square room with exactly two 1-tile doorways, an entrance and an exit straight across from it. Both close behind the player (the Hell arena barrier) until the lever is pulled. |
| `PuzzleRoomSize` | 5 (min 5) | Side length of a puzzle set room. |
| `ArenaRoomCount` | 0 | Optional arenas: existing rooms with 1-2 doorways and sides of at least `ArenaRoomMinSize`. The doorways close on entry, champions spawn, and the room reopens when they die. Was `SealedRoomCount`. |
| `ArenaRoomMinSize` | 6 | Smallest side an arena may have. Was `SealedRoomMinSize`. |
| `ArenaEnemyMin` / `ArenaEnemyMax` | 1 / 3 | Champions per arena. |
| `ArenaCoverCrates` | 4 | Breakable crates per arena, for cover against shots. |
| `ArenaBasicEnemies` | off | Training curriculum: arenas spawn the settings' original Enemy instead of the champions. |
| `ArenaBasicEnemyHealth` | 7 | Health of each arena Enemy when `ArenaBasicEnemies` is on. The champions average 7 (Imp 5, Brute 10, Caster 6); the original Enemy prefab has 3. |
| `ImpWeight` / `BruteWeight` / `CasterWeight` | 0 | Monster mix for ordinary rooms and arena champions. All 0 keeps the settings' enemy list and the arenas' fixed champion rotation. |
| `EnemyWindupScale` | 1 (0.25-3) | Multiplies every Catacombs enemy's attack windup, champions included. Below 1 gives the player less time to react. |

Monsters (from main's hell-level PR): Ash Imp (2 HP, 0.25 s windup, fast), Cinder Brute (7 HP, 1.5 damage, 0.85 s),
Ember Caster (3 HP, ranged, 0.65 s). The original Enemy has 3 HP and a 0.4 s windup.

**How the rooms are made**

- **Arenas** are chosen after the boss and spawn rooms. Two-doorway rooms are tried first. A room is kept only if
  the exit, and enough rooms for every key, are still reachable without entering any arena. Rooms behind an arena
  form an optional branch, and no key is placed in or behind one.
- **Puzzle set rooms** replaced the first version, which turned existing rooms into puzzle rooms; that version did
  not work properly in play. A set room is carved during the room-splitting step. Its lever tile is chosen there,
  one tile in from the walls and off the line between the doorways. The room beyond its exit is the only room that
  branches off it. Hallways and the rooms added to fill empty space may not open a third way in. If a layout ends
  up with fewer puzzle rooms than asked for, it is regenerated (with a fallback warning). A pulled lever always
  reopens the room, so keys and the exit may lie beyond one.

**Checks** (editor scripts `CatacombsSealedRoomVerification` and `CatacombsSealedRoomPlayVerification`; 200 seeds;
same results on both branches)

| Arenas, puzzle rooms asked | Arenas per level | Puzzle rooms per level | Keys per level | Keys only reachable through a puzzle room |
|---|---|---|---|---|
| 1, 0 | 1.00 | 0 | 3.00 | 0 |
| 2, 0 | 2.00 | 0 | 3.00 | 0 |
| 3, 0 | 2.90 | 0 | 3.00 | 0 |
| 0, 1 | 0 | 1.00 | 3.00 | 130 of 600 |
| 0, 2 | 0 | 2.00 | 3.00 | 206 of 600 |
| 0, 3 | 0 | 3.00 | 3.00 | 263 of 600 |
| 2, 2 | 1.84 | 2.00 | 3.00 | 185 of 600 |

- **Puzzle rooms:** every one has the set size, exactly two 1-tile doorways straight across from each other, and
  the lever in the right place. Arenas never block the exit or a key.
- **Play mode** (InitialGenerationScene, 12 levels with 1 arena and 2 puzzle rooms each):
  - All 12 arenas and 24 puzzle rooms start open, close on entry, and reopen once cleared or solved.
  - Each single-weight monster mix spawns only that monster, in rooms and arenas, with windups halved at scale 0.5.
  - With `ArenaBasicEnemies` on, 27 arena enemies were all the original Enemy at 7 HP.
- **Not checked:** the play check moves the player into rooms directly. It does not show that the QA agent can walk
  in, reach the lever, or beat the new monsters.

**Training plan (decided 2026-12-12)**

The QA agent cannot fight the new monsters yet, so training runs in two phases:

1. **Phase 1:** `ArenaBasicEnemies` on, monster weights 0, windup scale 1. The QA agent learns navigation, keys,
   puzzle rooms and arena lockdowns against the original Enemy. The monster settings stay out of the PCG model's
   actions, or are fixed at neutral, so it doesn't learn preferences for settings that do nothing yet.
2. **Phase 2:** continue from the phase 1 checkpoints. Raise the Imp, Brute and Caster weights gradually while
   keeping some original enemies in the mix, then turn `ArenaBasicEnemies` off. Train the QA agent first and the
   PCG model after it, since the PCG reward depends on how well the agent plays. Expect a dip at the Ember Caster,
   because phase 1 never teaches dodging shots or using cover.

**Open items**

- The trial's player measures count enemies when the level loads, so they miss arena champions, which only spawn on
  entry.
- New player measures and a model redesign: new inputs and actions for these settings, and a reward that doesn't
  pay for keys or rooms by themselves.
- Hell level verification fails on `pcg-training-loop-mac` (null player in `QaExitZone.Interact`). This was already
  failing before these changes, and the same check passes on `main`.

## 2026-12-12: Phase 1 training run (20-feature player state, arena actions)

**Setup** (`Training/pcg-catacombs-phase1.yaml`, game f00903a, image `qa-catacombs:arenas`)

- Arenas use the original Enemy at 7 HP; monster weights 0, windup scale 1, no puzzle rooms. QA agent unchanged.
- PCG model inputs: the 20-feature player state (move, hit, kill, fight and clear rates; exploration, chests, path
  efficiency, puzzle speed, health at exit, item use, arena clears, death place, trends, history). Rates are pooled
  over the last 4 levels; unknown values are 0. C# and Python agree on 300 random cases.
- Trained actions: grid width and height, max room size, exit keys, enemy count, arena count, arena enemies.
- Reward v3: clear 1, death -0.5, pressure 1 (bands [2,6] / [0,9]), kills 0.75 (up to 15), arenas cleared 0.5
  (up to 2). Rooms, keys and enemies pay nothing by themselves.
- The trial now reports damage threatened, enemies engaged and seen, rooms visited, shortest and walked path,
  puzzle times, health left, arenas entered and cleared, and death place. Arena enemies count once they spawn.

**Pre-training check** (24 levels, 2 forced arenas each): every measure reported. The QA agent entered 18 of 48
arenas and cleared 14; it skips arenas that don't block a key. Slow-reaction players can get stuck in an arena
until the level times out.

**Result** (run `runs/pcg/1212-011631`, 40 updates, about 6 min each)

- Mean reward about 1.45 over updates 1-10 and about 1.56 over 31-40; clear rate 0.78-0.94, deaths 0.01-0.10.
- Enemy count follows reaction speed: about 11-20 per level for fast players, about 4-10 for slow ones.
- Arenas are almost never placed (0-0.5 per level, usually 0 for slow players). The arena reward is too small
  against the timeout and death risk, and the QA agent rarely enters arenas anyway.
- Next: a bigger arena reward, a penalty for timing out in an arena, or keys behind arenas.

## 2026-12-12: Phase 1 retrain with a bigger arena reward

**Change:** reward `arenas` 0.5 -> 1.5 (0.75 per cleared arena, up to 2), so two cleared arenas pay more than full
kill credit. Everything else as in the first phase 1 run. Fresh start, not resumed.

**Result** (run `runs/pcg/1212-110518`, 40 updates, about 6-9 min each)

- Mean reward about 1.53 over updates 1-10 and about 1.67 over 31-40 (not comparable with the first run's totals,
  since arenas pay more). Clear rate 0.79-0.88, deaths 0.00-0.06, content about 0.27 -> 0.45.
- Arenas now follow reaction speed (last 5 updates, per level): 0 s reaction 1.5-1.8 placed, about 1 cleared;
  0.3 s 1.2-1.5 placed, 0.3-0.7 cleared; 0.6 s and 1.0 s 0.0-0.6 placed, about 0.1 cleared.
- Enemy count still follows reaction: about 12 for fast players, 3-9 for slow ones.
- Weak spots: the QA agent still skips arenas that don't block a key (about 1 of 1.6 entered for fast players);
  r0.3-s0.5 gets 1.2 arenas but clears 0.3; the slowest players have the lowest reward (about 1.0).

## 2026-12-15: Cathedral phase 1 (sealed budded rooms, same recipe as the Catacombs)

**Generator** (game branch `cathedral-pcg-training`, 3ac9462): the main hall spine and room budding are unchanged.
While budding, a room can become an arena (8x8, sealed until its enemies die) or a lever puzzle room (5x5, lever
off every doorway line). An arena is kept only if the exit and enough key rooms stay reachable without entering
any arena. Boss and spawn rooms are never sealed. With both counts at 0, no extra random draws are made.
`CathedralParameters` gained the Catacombs challenge controls (exit keys, enemy count scale, arena enemies and
crates, basic-enemy arenas, monster weights, windup scale) plus `ExitKeyGate`. `CathedralPolicyMapping` trains the
same 7 outputs as the Catacombs, with room size (bud size scale) in place of max room size.

**Checks**

- With 0 arenas and 0 puzzles, all 200 seeds give the old generator's layouts.
- Requested arena and puzzle counts met on 200 seeds per setting, except one level short at 3 arenas + 3 keys.
  Keys and the exit are never behind an arena. Extreme actions (+-1) build 50 of 50 layouts.
- Play-mode checks pass (arena barriers, levers, key counts with doors and gate, basic arenas, monster mix); the
  Catacombs play check still passes.
- Pre-training check (48 levels): plain 22/24 cleared, arena levels 21/24 cleared, 48 arenas placed, 16 entered,
  14 won, no generation failures.

**Setup** (`Training/pcg-cathedral-phase1.yaml`, image `qa-cathedral:arenas`, `build.ps1 -Level Cathedral`):
Catacombs phase 1 retrain settings (reward `arenas` 1.5), plus `geometric_door_steering`, basic-enemy arenas at
7 HP, exit gate instead of locked doors, no puzzle rooms. Fresh start.

**Result** (run `runs/pcg/1214-235544`, 40 updates, about 5 min each)

- Mean reward 1.57 over updates 1-10 and 1.85 over 31-40. Clear rate 0.89 -> 0.84, deaths 0.02 -> 0.03,
  content 0.29 -> 0.59. Arenas per level 0.52 -> 1.57, cleared 0.18 -> 0.65; keys 1.30 -> 1.80.
- Arenas follow reaction speed (last 5 updates, per level): 0 s 2.3 placed / 1.0 cleared, 0.3 s 2.1 / 0.9,
  0.6 s 1.4 / 0.6, 1.0 s 0.8 / 0.3. Keys follow the same order (2.1 -> 1.4).
- Enemy count does not separate players here (8.6-10 for every reaction speed), unlike the Catacombs.
- `pcg-cathedral.onnx` matches the update 40 checkpoint (max difference 6e-8 on 20 random player states).
- Weak spots: the QA agent enters about half the placed arenas; clear rate dropped a little as arenas and keys
  grew; the slowest players have the lowest reward (about 1.6) and the most deaths (0.05).

## 2026-12-16: Catacombs phase 2 (full-game QA agent)

**QA agent:** `QaGameplayAgent` from game branch `qa-updated-levels` (2b9a15e). It plays the whole level: it uses
the frozen waypoint model (the same `cathedral-ppo/mean.onnx`) to move, and adds keys, levers, arenas, and combat
with dodges and blocks. It leaves only after every key, puzzle and arena is done. The player profile now changes
how the agent plays:
- `ReactionSeconds` holds back attacks and dodges until an enemy has been in reach, or winding up, for that long.
- `MoveSpeedScale` shortens each move.

The player state's move rate falls back to `distance_walked / steps` when the agent records no movement samples
(game cd5f411).

**Trial and image** (framework 3bed7cb, game cd5f411, image `qa-catacombs:phase2`):
- The trial has a `gameplay_agent` mode. The agent runs inside the trial and calls the model through
  `QaPlatformAdapter.Predict`.
- 2 lever puzzle rooms per level.
- Arenas use the 3 champion monsters with equal weights, not the 7 HP basic enemy.
- A fall ends the level as "fell".
- New measures: puzzles solved, agent action counts, `attacks_withheld`, `distance_walked`.
- `build.ps1` no longer patches in the old QA files.

**Pre-training check** (48 levels; both runs gave identical results):

| Levels | Cleared | Deaths | Timeouts |
|---|---|---|---|
| Plain | 20/24 | 1 | 2 (+1 invalid key layout) |
| 2 forced arenas | 17/24 | 2 | 5 |

- Arenas: 47 placed, 44 entered, 43 won. The new agent enters almost every arena; the old one entered about a third.
- Puzzles solved: 87 of 96.
- `attacks_withheld` is 0 at 0 s reaction and rises with slower reactions, and the player state now differs by
  profile.

**Setup** (`Training/pcg-catacombs-phase2.yaml`):
- Resumed from the phase 1 retrain (`runs/pcg/1212-110518`, update 40).
- Same players, trained actions and reward v3 (arenas 1.5) as phase 1, but `steps_cap` [4400, 6400] and
  `action_limit` 7200, because the full-game agent takes longer.

**Result** (run `runs/pcg/1216-035159`, 40 updates, about 7-13 min each):

| Updates | Reward | Clear rate | Deaths | Content | Median steps to clear |
|---|---|---|---|---|---|
| 1-5 | 1.61 | 0.74 | 0.027 | 0.46 | 4370 |
| 36-40 | 2.12 | 0.90 | 0.008 | 0.75 | 3310 |

- Every profile improved. The slowest players gained the most: clear rate 0.50 -> 0.78 at 0 s reaction / speed
  0.5, and 0.47 -> 0.80 at 0.6 s / 0.5.
- **Enemies and damage follow reaction speed** (last 5 updates, per level):

  | Reaction | Enemies | Damage taken |
  |---|---|---|
  | 0 s | 7.7-8.6 | about 0.4 |
  | 1.0 s | 5.5-6.3 | about 5.2 |

  The enemy-count action falls with reaction time (correlation -0.88 across profiles), and damage tracks reaction
  (+0.97).
- **Clear rate follows move speed** (+0.73), not reaction speed.
- **Arenas:** 0.6-1.4 per level, and almost every arena placed is entered and won. The model places arenas for
  every profile (arena action +0.41 to +0.64). It places slightly fewer for slow reactions (correlation -0.66) and
  slightly more for fast movers.
- **Layout:** grid height went down for everyone (-0.3 to -0.6), most for slow reactions. Grid width follows move
  speed (+0.65 correlation).
- `pcg-catacombs.onnx` matches the update 40 checkpoint (max difference 9e-8 on 30 random player states).
- **Weak spots:**
  - Generation failures rose (0-3 per update, 33 over the run; first recorded as 21, corrected 2026-12-17), all from key layouts that don't fit. They score
    -1, so the model is learning to avoid them, but they cost reward.
  - The slowest movers (speed 0.5) still have the lowest reward (1.4-2.0) and clear rate (0.72-0.85).
  - Fast-reaction players take almost no damage (about 0.4, below the [2, 6] band), so pressure for them comes
    only from enemy count. The per-player damage band (option 1, being tried on the Cathedral next) is meant to
    fix this.
## 2026-12-16: Cathedral phase 2 (full-game QA agent, per-player damage band)

**Reward change (option 1):** the damage band now depends on the player's profile instead of one band for
everyone. The player's skill is 0.7 × reaction skill + 0.3 × speed skill:
- reaction skill is 1 − reaction / 1.0 s;
- speed skill is 1 at move speed 1.0 and 0 at speed 0.5.

The band is the base band scaled by 0.4 + 0.6 × skill (`band_min_scale`, `band_reaction_weight`,
`band_reaction_max` and `band_speed_min` in `RewardWeights`):
- fastest players keep the full band, damage [2, 6] full, [0, 9] zero;
- slowest players get 0.4 of it, damage [0.8, 2.4] full, [0, 3.6] zero.

This answers the earlier finding that clear rate was flat against enemy count: a skilled player now has to be
hit more before a level counts as pressure.

**Image:** `qa-cathedral:phase2` (framework 8021f10 trial, game 980d379).
- Built from the Hell branch commit, because the trial now references `HellPolicyMapping` for every level. The
  Cathedral and Catacombs code there is the same as in cd5f411.
- `build.ps1` now pins 980d379 (framework d1fa59d).

**Pre-training check** (48 levels):

| Levels | Cleared | Deaths | Timeouts | Mean steps to clear |
|---|---|---|---|---|
| Plain | 23/24 | 1 | 0 | about 2100 |
| 2 forced arenas | 24/24 | 0 | 0 | about 1900 |

- All 48 arenas entered and won, all 96 puzzles solved, no generation failures.
- With the full-game agent, the Cathedral is much easier than the Catacombs (20/24 and 17/24 cleared there).

**Setup** (`Training/pcg-cathedral-phase2.yaml`):
- Resumed from Cathedral phase 1 (`runs/pcg/1214-235544`, update 40).
- Same players and actions as phase 1, gameplay agent, 2 puzzle rooms, champion arenas with equal weights.
- `steps_cap` [4400, 6400].

**Result** (run `runs/pcg/1216-092729`, 40 updates, about 5-7 min each):

| Updates | Reward | Clear rate | Deaths | Content | Arenas per level | Enemies per level | Generation failures |
|---|---|---|---|---|---|---|---|
| 1-5 | 2.79 | 0.90 | 0.042 | 1.55 | 2.1 | 8.8 | 0 |
| 36-40 | 3.28 | 0.95 | 0.021 | 1.85 | 2.7 | 6.9 | 0 |

- **Enemy count now separates players by reaction time** (last 5 updates, per level). In phase 1 it did not
  (8.6-10 for everyone).

  | Reaction | Enemies | Damage taken | Enemy-count action |
  |---|---|---|---|
  | 0-0.3 s | 8.4-9.9 | 0.5-1.6 | +0.55 to +0.73 |
  | 0.6 s | 4.8-7.2 | about 4 | -0.07 to +0.25 |
  | 1.0 s | 2.7-3.4 | about 5.4 | -0.39 to -0.52 |

  The enemy-count action correlates -0.94 with reaction time.
- **Arena enemies, exit keys and grid height** also fall with reaction time (correlations -0.96, -0.90 and
  -0.90).
- **Room size goes the other way:** slower players get bigger rooms (+0.91 correlation), leaving more space to
  dodge.
- **Arenas** are placed for everyone (arena action +0.85 to +0.99, 2.4-2.9 per level). The model is at the top of
  this action for fast players.
- **Clear rate follows move speed** (+0.71). The slowest movers clear 0.85-0.93; everyone else 0.93-1.00.
- **The slowest players gained the most:** reward at 1.0 s reaction 1.7-2.2 -> 2.5-3.0, deaths down.
- `pcg-cathedral.onnx` matches the update 40 checkpoint (max difference 1.2e-7 on 30 random player states).
- **Weak spots:**
  - Fast-reaction players still take little damage (0.5-1.6, under their [2, 6] band). Their challenge comes from
    arena count, which is already at its maximum. More pressure for them would need harder arenas: more waves,
    stronger monsters, or a third arena.
  - Move speed barely changes the actions (correlations of 0.4 or less, except grid width).
## 2026-12-16: Hell parameters and preliminary Hell model

**Generator** (game branch `hell-pcg-training`, c92ddee and 980d379). `HellParameters` gained these controls,
decoded from 11 actions by `HellPolicyMapping`:

| Control | Range | Default (action 0) | How the action maps |
|---|---|---|---|
| Rooms to clear | 2-8 | 4, today's count | base + 4a³, heavily skewed: unchanged for \|a\| < 0.5 |
| Waves per room | 1-4 | 1 | base + 3·max(a, 0); the next wave spawns once the current one is dead |
| Monsters per wave | 1-5 | settings' random 1-3 | 3 + 2a |
| Imp / Brute / Caster weights | 0-2 each | today's fixed rotation | 1 + a each |
| Boss (Warden) rooms | 1-3 | 1 | base + 2·max(a, 0); extra Wardens go in the rooms nearest the end, never the spawn room |
| Enemy windup | ×0.6 to ×1.4 | ×1 | ×(1 + 0.4a) |
| Enemy health | ×0.5 to ×1.5 | ×1 | ×(1 + 0.5a) |
| Cover crates per room | 0-6 | settings' 4 | 4 + 2a |
| Room size | ×0.8 to ×1.2 | ×1 | ×(1 + 0.2a) |

- Past 4 rooms, the layout continues as a two-wide serpentine and the grid grows to fit.

**Checks:**
- 40 baseline levels are identical before and after the change.
- Room counts 2-8 give exactly that many arenas (5 of 5 each).
- Boss-room counts are met.
- 3 waves of 2 stay sealed throughout and spawn 6 monsters.
- The monster mix, health and windup scales and crate count apply.
- Actions of -1, +1 and 20 random actions all build.

**Trial and image** (framework 8021f10, game 980d379, image `qa-hell:prelim`):
- The trial runs Hell levels: no exit keys, and the exit waits for the arenas.
- Monsters from later waves are tracked as they spawn.
- `BuildCatacombs` assigns the level's settings asset to the scene's generator.
- The first Hell image crashed at the start of every level. The scene had saved a null settings reference: the
  build's first-time tagging of the Hell wall prefabs had made the settings it loaded earlier stale. The build
  now reloads the settings after those edits and fails if the generator does not take them (framework aed1fcb).

**Pre-training check** (48 levels, full-game QA agent):

| Levels | Cleared | Deaths | Timeouts | Mean steps to clear |
|---|---|---|---|---|
| Plain | 23/24 | 1 | 0 | about 560 |
| 2 waves per room | 20/24 | 4 | 0 | about 980 |

- 191 of 192 arenas entered, 186 won.
- All 4 two-wave deaths were 1.0 s reaction players.
- The trial's `enemies_spawned` counts only the Warden (1). Arena monsters are reported in
  `arena_enemies_spawned`, and kills include them.

**Setup** (`Training/pcg-hell-prelim.yaml`, Hell branch):
- Fresh start, all 11 actions trained, same players and model inputs as the other levels.
- Reward:
  - clear 1, death -0.5;
  - pressure 1 with the per-player damage band (as in Cathedral phase 2);
  - kills 1.0 up to 24;
  - no arena term, since every Hell room is an arena.

**Result** (run `runs/pcg/1216-133839`, 40 updates, about 2 min each):

| Updates | Reward | Clear rate | Deaths | Kills per level | Damage taken |
|---|---|---|---|---|---|
| 1-5 | 1.51 | 0.79 | 0.21 | 14.8 | 5.1 |
| 36-40 | 1.99 | 0.92 | 0.08 | 17.4 | 3.8 |

**Per profile:**
- The 1.0 s-reaction players improved most: clear rate 0.30-0.50 -> 0.70-0.80.
- Everyone else clears 0.90-1.00.

**Decoded settings in the last 5 updates:**
- **Monsters per wave follow reaction time** (action correlation -0.87): 4 per wave for 0 s reaction, 3 for 1.0 s.
  The enemy-health action also falls with reaction time (-0.65 correlation): about ×1.06 for fast players,
  ×0.93 for the slowest.
- **Kills follow the same order:** 22-26 per level at 0 s reaction (close to the 24-kill cap), 10-13 at 1.0 s.
- **Rooms** stay at 4 for everyone. Room-count actions of -0.35 to +0.35 are inside the skewed dead zone.
- **Waves** stay at 1 and **boss rooms** at 1. Both actions are negative for every profile, which these controls
  treat as no extras. A second wave or Warden kills too many slow players for the kill reward to make up.
- **Windup** is longer for everyone (+0.55 to +0.82, ×1.22-1.33), slightly more for slow players. The model makes
  attacks easier to read rather than removing monsters.
- **Rooms** are slightly smaller (×0.92-0.95). Monster weights move little: fewer Imps, a few more Casters.
- `pcg-hell.onnx` matches the update 40 checkpoint (max difference 1.2e-7 on 30 random player states).

**Weak spots and next steps:**
- 1.0 s players still die 20-30% of the time, despite the model's easiest settings so far. The easier end needs
  more range: fewer monsters per wave than 3 needs an action below -0.5 (not reached), health below ×0.93, or
  fewer rooms (a below -0.8).
- The fast players are near the kill cap, so they get no reason to see extra waves or Wardens. Raising
  `kills_max` or paying for waves and boss rooms cleared would let the model use them.
- Monster type and cover crates barely matter to the reward yet. They need a measure of their own (for example,
  damage taken by monster type) before the model can tune them.
- Preliminary: 40 short updates, one run, not evaluated on held-out seeds.

## 2026-12-16: Hell retrain with recentred monsters per wave

**Mapping fix** (game branch `hell-pcg-training`, 33f5944; image `qa-hell:prelim` rebuilt, framework 6aee464):
- Monsters per wave was `3 + 2a`, so an action near 0 gave 3 per wave, one more than the settings' average of 2
  (random 1-3). Reaching 2 needed an action below -0.25 and reaching 1 needed -0.75, which the first model never
  reached.
- It is now centred on the settings' average: `round(2 + 3a)`, clamped to 1-5. An action of -0.17 or lower
  gives 1, near 0 gives 2, 0.5 gives 4 and 1 gives 5. An action of exactly 0 still keeps today's random roll, so
  untrained levels are unchanged.
- `HellParameterVerification` checks the new values. The 40 baseline levels are still identical.
- The pre-training check on the rebuilt image matched the earlier one: plain levels 23/24, two-wave levels 20/24.

**Training loop fix** (Hell branch, 3a0f3de):
- The first retrain (run `runs/pcg/1216-170243`) stopped at update 6. One of the six game containers saved all 16
  of its levels and then reported "Unity did not exit after the saved acknowledgement", which the loop treated as
  a failed update.
- The loop now keeps an update's results when every level has an episode, even if the suite exits with an error,
  and prints a warning. If episodes are missing, it retries the update once in a `u000Nr` folder before failing.
  A test covers both cases (38 tests pass).
- The restarted run below did not hit the hang, so neither path was used.

**Result** (run `runs/pcg/1216-172859`, same config and seed as `1216-133839`, 40 updates):

| Run | Updates | Reward | Clear rate | Deaths | Kills per level | Damage taken |
|---|---|---|---|---|---|---|
| First model (1216-133839) | 36-40 | 1.99 | 0.92 | 0.08 | 17.4 | 3.8 |
| Retrain (1216-172859) | 1-5 | 1.64 | 0.89 | 0.11 | 11.1 | 4.0 |
| Retrain (1216-172859) | 36-40 | 2.05 | 0.93 | 0.07 | 20.4 | 3.5 |

**Monsters per wave now reach 2 for slow players** (decoded from the mean action of the last 5 updates;
correlation with reaction time -0.87):

| Reaction | Speed 1.0 | Speed 0.75 | Speed 0.5 |
|---|---|---|---|
| 0 s | 4 | 4 | 4 |
| 0.3 s | 4 | 4 | 3 |
| 0.6 s | 4 | 4 | 3 |
| 1.0 s | 2 | 2 | 2 |

The first model gave 4 per wave to fast players and 3 to the slowest.

**1.0 s players, last 5 updates:**

| Speed | Clear rate | Damage taken |
|---|---|---|
| 1.0 | 0.70 | 6.4 |
| 0.75 | 0.78 | 5.2 |
| 0.5 | 0.85 | 5.7 |

The first model cleared 0.70-0.80 for these players.

- They still die 15-30% of the time. The fewer monsters helped little: within one seed this is no clear change
  from the first model.
- Damage taken correlates +0.96 with reaction time. Two monsters per wave over 4 rooms still hurt a 1.0 s player
  more than four hurt a fast one.

**Other decoded settings:**
- **Kills:** 31-33 per level for 0 s players at speed 1.0 and 0.75, above the 24-kill cap, so the cap now limits
  the fast players. 1.0 s players get 9-12.
- **Enemy health** is lower for everyone (×0.81-0.90). This is a change from the first model, which gave fast
  players ×1.06. Fast players now get more, weaker monsters.
- **Windup** is longer for everyone (×1.23-1.32), as before.
- **Rooms** smaller for fast players (×0.89-0.90) than for slow ones (×0.95-0.97).
- **Cover crates:** about 4 for fast players, about 4.5 for slow ones.
- **Rooms to clear** stay at 4, **waves** at 1 and **boss rooms** at 1 for every profile. The slowest profile's
  room-count action (-0.28) is still inside the dead zone.
- `pcg-hell.onnx` matches the update 40 checkpoint (max difference 1.8e-7 on 30 random player states).

**Weak spots and next steps:**
- 1.0 s players need an easier end than 2 monsters per wave. Possible levers:
  - one monster per wave, which needs the model to push below -0.17;
  - fewer rooms, which needs an action below -0.8 under the current skew;
  - a stronger death penalty for those players.
- The fast players pass the kill cap, so raising `kills_max` or rewarding waves and boss rooms is now the next
  step for them.
- Preliminary: one run per mapping, 40 updates, not evaluated on held-out seeds. The two runs' differences outside
  monsters per wave may be noise.

## 2026-12-16: Hell floor check for the slowest players

**Question:** should the Hell model be trained longer? The retrain had levelled off: reward was 1.94 over updates
18-22 and 2.05 over 36-40, and the last 10 updates ranged from 1.68 to 2.28 with no clear trend. Before changing
the reward, these checks measured how low the 1.0 s players' death rate can go.

**Planned steps:**
1. Floor check: play the 1.0 s players on the easiest Hell settings (no training).
2. Reward changes, based on step 1:
   - raise `kills_max` or reward the extra waves and boss rooms cleared;
   - a stronger death penalty for low-skill players;
   - soften the room-count skew at the low end.
3. A longer run (about 80-100 updates), evaluated against the current model on held-out seeds.

**Step 1: floor check** (`runs/pcg/floor-1216-195644`):
- Image `qa-hell:prelim` (game 33f5944), full-game QA agent, the three 1.0 s-reaction players (speed 1.0, 0.75
  and 0.5).
- 8 seeds per player per setup; the same seeds in every setup.

| Setup | Settings | Cleared | Deaths | Damage taken | Median steps to clear |
|---|---|---|---|---|---|
| Plain | All-zero action: today's Hell (4 rooms, random 1-3 monsters, 1 Warden) | 21/24 | 3 | 7.3 | 522 |
| Easiest, 4 rooms | 1 wave of 1 monster, 1 boss room, health ×0.5, windup ×1.4, 6 crates | 24/24 | 0 | 1.2 | 300 |
| Easiest, 2 rooms | As above with 2 rooms | 24/24 | 0 | 0.7 | 99 |

- The QA agent can clear every Hell level at 1.0 s reaction once the level is easy enough. A model can reach a
  death rate of 0 for these players, and fewer rooms are not needed for that.
- All 3 plain deaths came in the last arena, after 3 arenas were won.

**Step 1b: the model's own settings** (`runs/pcg/floor-model-1216-195804`):
- During training, each level's action is sampled around the model's mean. These players' wave and boss-room
  actions average just below 0, so sampled actions above 0 often add a second wave or Warden. The training clear
  rates therefore include that sampling.
- This check plays each 1.0 s profile's mean action over the last 5 updates of `1216-172859`, on the same seeds as
  above. That decodes to 4 rooms, 1 wave of 2 monsters, 1 boss room, health ×0.90, windup ×1.26 and 4 crates
  (speed 1.0 profile; the other two are close).
- This is an approximation: the deployed model's output also depends on each player's recent history.

| Setup | Cleared | Deaths | Damage taken | Kills per level |
|---|---|---|---|---|
| Plain (repeated, identical to step 1) | 21/24 | 3 | 7.3 | 7.2 |
| Model mean settings | 24/24 | 0 | 5.6 | 8.0 |

- With its own settings, the model clears every level for the 1.0 s players. It also lands where the damage band
  aims (more damage than the easiest setup, no deaths) and gets more kills than plain Hell.
- The 15-30% deaths reported for these players during training came from exploration, not from the model's
  choices. With 24 levels at a 15% death rate, about 4 deaths would be expected; 0 happened.

**Revised plan:**
- **Drop** the stronger death penalty and the softer room-count skew. The slow players do not need them.
- **Add an evaluation that does not sample:** play the mean action for each profile on held-out seeds, every few
  updates and at the end. The training clear and death rates overstate how often the deployed model kills slow
  players, so they should not be used to judge it.
- **Keep** the reward change for fast players: they pass the 24-kill cap, so raise `kills_max` or reward the extra
  waves and boss rooms they clear.
- **Then** run longer, judged by the evaluation above.
- Training longer with the current reward alone is not worth it: it has levelled off, and what limits it is the
  kill cap.


## 2026-12-17: Catacombs phase 2 with the per-player damage band (`runs/pcg/1216-211048`)

**Setup.** Resumed from Catacombs phase 2 (`runs/pcg/1216-035159`, update 40) with the same players, actions, trial
and image (`qa-catacombs:phase2`). One change: the reward's damage band now scales with the player profile, as in
Cathedral phase 2 (`band_min_scale: 0.4`, `band_reaction_weight: 0.7`, `band_reaction_max: 1.0`,
`band_speed_min: 0.5`). Config: `Training/pcg-catacombs-phase2-band.yaml` in the game repo. 40 updates,
about 7 minutes each.

**Result** (last 5 updates of each run; the reward differs between the runs, so reward is not compared):

| | Phase 2 | Per-player band |
|---|---|---|
| Training clears | 0.90 | 0.92 |
| Deaths | 0.008 | 0.006 |
| Median steps to clear | 3310 | 3003 |
| Generation failures (whole run) | 33 | 33 |
| Enemy count action vs reaction | -0.88 | -0.93 |
| Arena enemies action vs reaction | -0.42 | -0.92 |
| Damage at 0 s reaction | 0.31-0.58 | 0.39-0.52 |

- The model pushes harder for fast-reaction players: about 9.9 enemies per level at 0 s reaction (8.6 in phase 2)
  and larger arena fights. Players with 1.0 s reaction get 4.6-5.0 enemies and smaller arena fights.
- **The band did not raise damage for fast-reaction players.** The QA agent at 0 s reaction is rarely hit by any
  level the seven trained actions can make. More pressure for them needs a new control (for example enemy
  windup, which the Catacombs parameters have but this model does not set).
- Players with 1.0 s reaction and half speed still clear least (0.85); update 40 had a 0.12 death rate for them.
- The gains over phase 2 are small and may be within training noise; neither run has a held-out evaluation.
- The ONNX export (`pcg-catacombs.onnx`, SHA-256 `4564341E...C83E`) matches the update 40 checkpoint to within
  `1.8e-7` on 30 random player states.
- Generation failures: 33 in each run (phase 2: 33 key layouts that did not fit; this run: 30 key layouts and 3 other
  generation failures). Phase 2's entry above first said 21; corrected.

**Use.** Published as `Assets/DemoModels/PCGCatacombsBand/` on the game branch `final-demo` and used by the PCG tour
demo in place of phase 2.


## 2026-12-17: Flooded Caves and the player-profile Caves contract

**Setup.** Game `final-demo` `8240ed9`: flooded caves (lava fills the cave except chambers around the encounter
areas and winding land paths and bridges between them), monster swarms, the Imp/Brute/Caster mix, loot chests and
telegraphed lava splashes, all in `CaveParameters`; `CavesPolicyMapping` decodes 14 actions around the authored
flooded cave in `CavesSettings.asset`. The trial (`CatacombsTrial.cs`) now plays Caves (`build.ps1 -Level Caves`;
no exit keys; splash evidence `lava_splashes`, `lava_splash_hits`, `lava_splash_damage`; splashes count as
threatened damage). `pcg_qa_loop.py` has a `caves` level and an optional chest reward (`chests`, `chests_max`).
The build is pinned to `8240ed9` (`374b494`), because the trial references `CavesPolicyMapping` and `LavaSplashes`.

**Pre-training check** (`runs/pcg/caves-check-1217-024521`, image `qa-caves:profile`, 3 profiles x 4 seeds):

| Setup | Cleared | Deaths | Damage | Kills | Enemies | Chests opened | Splashes / hits |
|---|---|---|---|---|---|---|---|
| Easy (all actions at the easy end) | 12/12 | 0 | 0.9 | 3.2 | 5.2 | 1.8 | 0 / 0 |
| Authored (all zero) | 11/12 | 0 | 3.8 | 9.8 | 13.7 | 2.2 | 3.7 / 0.2 |
| Hard (all actions at the hard end) | 7/12 | 5 | 7.0 | 16.8 | 35.3 | 0 | 4.7 / 0.1 |

- The fast profile clears every setup (23 kills on hard); all 5 hard deaths are 0.6 s and 1.0 s players, and the
  one authored miss is a 1.0 s / half-speed timeout. No generation failures.
- Splashes rarely hit the QA agent: it walks off the marked tile within the 0.6 s warning.

**Training** started: `Training/pcg-caves-profile.yaml` (fresh start, all 14 actions, reward v3 with the
per-player band, kills up to 20, chests up to 3 at weight 0.5, 40 updates).

## 2026-12-17: Player-profile Caves model (`runs/pcg/1217-024830`)

**Run.** `Training/pcg-caves-profile.yaml`, 40 of 40 updates, exit 0, about 8 hours, 3,840 levels, **0** generation
failures.

| | First 5 updates | Middle 5 | Last 5 |
|---|---|---|---|
| Reward | 1.755 | 1.895 | 1.933 |
| Clears | 0.929 | 0.929 | 0.900 |
| Deaths | 0.035 | 0.048 | 0.058 |
| Pressure | 0.37 | 0.40 | 0.44 |
| Content | 0.47 | 0.59 | 0.62 |
| Enemies / kills per level | 13.9 / 8.7 | 18.4 / 11.4 | 21.8 / 14.0 |
| Damage | 2.31 | 2.96 | 3.17 |
| Chests opened (of 3) | 1.3 | - | 1.7 |

- The model adapts to reaction time. Correlations of the last-5 mean action with reaction: enemy count -0.87, swarm
  count -0.94, caster weight -0.80, loot -0.69, lava flood -0.67, splash damage -0.66, enemy windup +0.74. Enemies per
  level fall from about 25 (0 s) to 16-18 (1.0 s): correlation -0.94. Damage rises with reaction time (+0.95), as
  the per-player band allows.
- Speed matters less; the largest speed effect is fewer brutes for slow movers (-0.77).
- Every profile gets more lava (flood action +0.09 to +0.41) and more loot (+0.13 to +0.57) than the authored cave.
- **Weak spot:** 1.0 s players clear less by the end (0.85 / 0.72 / 0.68 at speed 1 / 0.75 / 0.5, from 0.90 /
  0.82 / 0.82) and account for most deaths. Their reward fell slightly (for example 1.26 to 1.09 at half speed), so the policy
  is trading their clears for content it is rewarded for elsewhere.
- Splash evidence is not kept in `candidates.jsonl`, so training-time splash hits are not known.
- Reward is noisy from update to update (1.57-2.18 over the run).

**Export.** `pcg-caves.onnx` matches `checkpoints/update-0040.zip` to within `1.2e-7`
(`Training/pcg_onnx_check.py`). New-player action is close to zero (largest: swarm count +0.20, lava flood +0.11).
Published on game `final-demo` as `Assets/DemoModels/PCGCavesProfile/` (SHA-256 `B5ABBF70…2193`) and wired into the
PCG tour's Caves slot.

**Tour check** (Caves only, 8 rounds, `-tourLevel 1 -tourRounds 8`):

| Bot | Cleared | Deaths | Kills | Damage |
|---|---|---|---|---|
| Fast, authored cave | 8/8 | 0 | 2-11 | 0 |
| Fast, model | 8/8 | 0 | 10-29 | 0-2.7 |
| Slow, authored cave | 6/8 | 2 | 6-14 | 3-7 |
| Slow, model | 7/8 | 1 | 5-17 | 1.8-10.8 |

The fast bot is pushed to about 1.4x enemies, 3 swarms of 5 and 5 chests by round 8. After the slow bot died in
round 3, the model turned swarm count negative, slowed enemy windup to about 1.3x and cut splash damage. Not yet
evaluated on held-out seeds or with keyboard play.
