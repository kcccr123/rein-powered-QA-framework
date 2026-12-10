using System;
using System.Collections.Generic;
using System.IO;
using Kcccr.QaFramework;
using UnityEngine;

public sealed class CatacombsTrial : DungeonNavigationTrial
{
    [SerializeField] private PcgDungeonManager manager;
    [SerializeField] private Generator generator;
    private int seedOffset;
    private QaPlayerController actor;
    private ExitKeyGate gate;
    private int requiredKeys;
    private bool invalidKeyLayout;
    private bool keyObjectives;
    private bool widenKeySearch;
    private readonly HashSet<int> pickedUpKeys = new();
    private readonly Dictionary<int, int> retryKeyAfter = new();
    private QaDiscoveryMemory.Record activeKey;
    private ModelSensorPackage perception;
    private float bestKeyDistance;
    private int keyProgressStep;
    private int keyGoalsAssigned, keyGoalsDeferred;
    private int searchWindowStep, searchWindowOpenCells;
    private bool searchNewArea;
    private int allKeysStep, lastKeyStep;
    private Vector2 searchActionStd;
    private Vector2? returnActionStd, stalledSearchActionStd;
    private bool useGateAnchor, useGateTrail, returningToAnchor, gateAnchorUsed;
    private Vector3? gateAnchor;
    private Vector3 observedGatePosition;
    private float gateAnchorRange, closestReturnDistance;
    private int returnProgressStep, anchorStartStep, gateRecoveryAttempts, maxGateRecoveryAttempts;
    private float lateKeySearchSeparation;
    private readonly List<Vector3> gateTrail = new();
    private int returnTrailIndex, trailTargetStart;
    private Candidate[] candidates;
    private Candidate candidate;
    private CatacombsParameters generated;
    private bool generationFailed;
    private TreasureChest[] chests;
    private int looseLootSpawned;
    private EnemyBrain[] enemies;
    private string[] enemyStates;
    private int enemyAttacksStarted;
    private float enemyEngagedSeconds;

    [Serializable] private sealed class Assignment { public TrialEnvironment environment; }
    [Serializable] private sealed class TrialEnvironment { public Parameters parameters; }
    // One PCG candidate per episode: the level seed, the policy's raw action and who plays it.
    [Serializable] private sealed class Candidate
    {
        public string id;
        public int seed;
        public float[] action;
        public PlayerProfile player;
    }
    // A simulated player's skill. Zero values keep today's agent: attack every step, full speed.
    [Serializable] private sealed class PlayerProfile
    {
        public string id;
        // Attack only once an enemy has stayed within reach this long (enemy windup is 0.4 s).
        public float reaction_seconds;
        // Fraction of full movement speed, in (0, 1]; 0 or unset means 1.
        public float move_speed_scale;
    }
    // Player attack reach: the hit sphere sits range/2 ahead with radius range (1.25), about 1.9 in all.
    private const float EnemyReach = 2f;
    private PlayerProfile player;
    private int reactionSteps, enemyInReachSteps, attacksWithheld;
    [Serializable] private sealed class Parameters
    {
        public Candidate[] candidates;
        public int seed_offset, action_limit, stall_memory_actions;
        public bool use_combat_and_loot, explore_known_floor, key_objectives, widen_key_search;
        public bool use_gate_anchor, use_gate_trail;
        public int max_gate_recovery_attempts;
        public float late_key_search_separation;
        public float[] policy_action_std;
        public float[] return_policy_action_std, stalled_key_search_policy_action_std;
    }

    private void Awake()
    {
        manager.RemoteControlActive = true;
        GridCellWidth = 0.25f;
        RejectByApproach = true;
        AssistStalledWaypoints = true;
        CollectBlockingLoot = true;
    }

    protected override QaPlayerController CreateEpisode(int episodeIndex)
    {
        if (episodeIndex == 0)
        {
            string path = Environment.GetEnvironmentVariable("QA_TRIAL_CONFIG");
            var parameters = JsonUtility.FromJson<Assignment>(File.ReadAllText(path)).environment.parameters;
            seedOffset = parameters.seed_offset;
            MaxActions = parameters.action_limit;
            StallMemoryActions = parameters.stall_memory_actions;
            ExpireAfterExhaustion = StallMemoryActions > 0;
            UseCombatAndLoot = parameters.use_combat_and_loot;
            ExploreKnownFloor = parameters.explore_known_floor;
            keyObjectives = parameters.key_objectives;
            widenKeySearch = parameters.widen_key_search;
            useGateAnchor = parameters.use_gate_anchor;
            useGateTrail = parameters.use_gate_trail;
            maxGateRecoveryAttempts = Math.Max(1, parameters.max_gate_recovery_attempts);
            lateKeySearchSeparation = parameters.late_key_search_separation;
            ConfigurePolicySampling(parameters.policy_action_std);
            searchActionStd = PolicyActionStd;
            returnActionStd = ReadOptionalActionStd(parameters.return_policy_action_std, "return_policy_action_std");
            stalledSearchActionStd = ReadOptionalActionStd(parameters.stalled_key_search_policy_action_std,
                "stalled_key_search_policy_action_std");
            candidates = parameters.candidates ?? Array.Empty<Candidate>();
        }

        PolicyActionStd = searchActionStd;
        player = episodeIndex < candidates.Length ? candidates[episodeIndex].player : null;
        float reaction = player?.reaction_seconds ?? 0f;
        float speed = player?.move_speed_scale ?? 0f;
        if (!float.IsFinite(reaction) || reaction < 0f || !float.IsFinite(speed) || speed < 0f || speed > 1f)
            throw new ArgumentException("Player profile needs reaction_seconds >= 0 and move_speed_scale in [0, 1]");
        reactionSteps = Mathf.RoundToInt(reaction / QaPlayerController.StepDurationSeconds);
        MoveSpeedScale = speed > 0f ? speed : 1f;
        enemyInReachSteps = attacksWithheld = 0;
        var settings = generator.GenerationSettings;
        if (settings.generation.dungeonType != DungeonType.Catacombs)
            throw new InvalidOperationException("The Catacombs scene is not set to generate catacombs");
        PcgGenerationParameters parametersForSeed;
        if (candidates.Length > 0)
        {
            if (episodeIndex >= candidates.Length)
                throw new InvalidOperationException("Episode " + episodeIndex + " has no candidate; "
                    + candidates.Length + " were assigned");
            candidate = candidates[episodeIndex];
            Seed = candidate.seed;
            parametersForSeed = CatacombsPolicyMapping.Parameters(Seed, candidate.action, settings);
        }
        else
        {
            candidate = null;
            Seed = checked(830000 + seedOffset + episodeIndex);
            UnityEngine.Random.InitState(Seed);
            int roomCount = UnityEngine.Random.Range(PcgPolicyMapping.MinRooms, PcgPolicyMapping.MaxRooms + 1);
            parametersForSeed = PcgPolicyMapping.Parameters(Seed, roomCount, settings);
        }
        generated = parametersForSeed.Catacombs ?? settings.generation.catacombs;
        generationFailed = !manager.GenerateDungeon(parametersForSeed);
        if (generationFailed)
        {
            // Report the candidate as a generation failure without playing it. The base trial
            // still needs a level and player to start an episode, so build the default level
            // for the same seed; the episode ends before its first action.
            if (candidate == null || !manager.GenerateDungeon(CatacombsPolicyMapping.Parameters(
                    Seed, new float[CatacombsPolicyMapping.ActionSize], settings)))
                throw new InvalidOperationException("Catacombs generation failed for seed " + Seed);
        }

        var exit = generator.GetComponentInChildren<QaExitZone>();
        gate = exit.GetComponent<ExitKeyGate>();
        if (gate == null) throw new InvalidOperationException("Missing Catacombs key gate for seed " + Seed);
        // The keys this level asked for: the candidate's decoded count, or the settings' count for the
        // default level built after a generation failure.
        requiredKeys = generationFailed ? settings.generation.catacombs.ExitKeyCount : generated.ExitKeyCount;
        invalidKeyLayout = gate.RequiredKeys != requiredKeys;
        // Current generators already tag the exit; add the tag only when it is missing.
        var exitTarget = exit.GetComponent<ModelSensorTarget>() ?? exit.gameObject.AddComponent<ModelSensorTarget>();
        exitTarget.HitId = QaObjectType.LevelEnd;
        Rooms = manager.GeneratedRoomCount;
        ExitPosition = exit.transform.position;
        // Loot available at the start: loose pickups other than exit keys, plus chest contents.
        looseLootSpawned = 0;
        foreach (var pickup in generator.GetComponentsInChildren<QaLootPickup>())
            if (!(pickup.Item is KeyDefinition)) looseLootSpawned++;
        chests = generator.GetComponentsInChildren<TreasureChest>();
        enemies = generator.GetComponentsInChildren<EnemyBrain>();
        enemyStates = new string[enemies.Length];
        enemyAttacksStarted = 0;
        enemyEngagedSeconds = 0f;
        actor = generator.Player.GetComponent<QaPlayerController>();
        if (actor == null) actor = generator.Player.AddComponent<QaPlayerController>();
        if (actor.GetComponent<ModelSensorPackage>() == null)
            actor.gameObject.AddComponent<ModelSensorPackage>();
        if (keyObjectives)
        {
            foreach (var pickup in generator.GetComponentsInChildren<QaLootPickup>())
                if (pickup.Item is KeyDefinition)
                    pickup.gameObject.AddComponent<QaSemanticTarget>().kind = QaDiscoveryKind.Key;
            pickedUpKeys.Clear();
            retryKeyAfter.Clear();
            activeKey = null;
            keyGoalsAssigned = keyGoalsDeferred = 0;
            searchWindowStep = searchWindowOpenCells = 0;
            searchNewArea = false;
            allKeysStep = -1;
            lastKeyStep = 0;
            gateAnchor = null;
            gateTrail.Clear();
            gateAnchorRange = closestReturnDistance = float.PositiveInfinity;
            returningToAnchor = gateAnchorUsed = false;
            gateRecoveryAttempts = 0;
            actor.ItemCollected += RememberPickup;
        }
        actor.BeginTest();
        return actor;
    }

    private static Vector2? ReadOptionalActionStd(float[] deviation, string parameter)
    {
        if (deviation == null || deviation.Length == 0) return null;
        if (deviation.Length != 2 || deviation[0] < 0f || deviation[1] < 0f ||
            !float.IsFinite(deviation[0]) || !float.IsFinite(deviation[1]))
            throw new ArgumentException(parameter + " requires two nonnegative finite values");
        return new Vector2(deviation[0], deviation[1]);
    }

    protected override void FixedUpdate()
    {
        // Keep a generator defect in the seed denominator and continue the batch.
        if (invalidKeyLayout || generationFailed) EndUnit();
        else
        {
            base.FixedUpdate();
            ObserveEnemies();
        }
    }

    // Enemy behaviour is not in the player's metrics; sample each brain's state per physics step.
    private void ObserveEnemies()
    {
        if (enemies == null || actor == null || !actor.EpisodeActive) return;
        bool chasing = false;
        for (int i = 0; i < enemies.Length; i++)
        {
            if (enemies[i] == null) continue;
            string state = enemies[i].StateName;
            if (state == "Chase" || state == "Attack") chasing = true;
            if (state == "Attack" && enemyStates[i] != "Attack") enemyAttacksStarted++;
            enemyStates[i] = state;
        }
        if (chasing) enemyEngagedSeconds += Time.fixedDeltaTime;
    }

    // A slower player swings only after an enemy has been in reach for reactionSteps steps in a row.
    protected override bool AttackThisStep()
    {
        if (reactionSteps <= 0) return true;
        bool inReach = false;
        foreach (var enemy in enemies)
        {
            if (enemy == null) continue;
            Vector3 offset = enemy.transform.position - actor.transform.position;
            offset.y = 0f;
            if (offset.sqrMagnitude <= EnemyReach * EnemyReach) { inReach = true; break; }
        }
        enemyInReachSteps = inReach ? enemyInReachSteps + 1 : 0;
        bool attack = enemyInReachSteps > reactionSteps;
        if (inReach && !attack) attacksWithheld++;
        return attack;
    }

    protected override void ConfigureNavigator(QaNavigator4 navigator, ModelSensorPackage sensors)
    {
        perception = sensors;
        if (keyObjectives) navigator.InteractionObjective = SelectObjective;
    }

    private void RememberPickup(QaLootPickup pickup)
    {
        if (pickup.TryGetComponent(out QaSemanticTarget target) && target.kind == QaDiscoveryKind.Key)
        {
            pickedUpKeys.Add(target.GetInstanceID());
            lastKeyStep = actor.Metrics.StepCount;
            if (actor.Equipment.ExitKeys == gate.RequiredKeys)
                allKeysStep = lastKeyStep;
        }
    }

    private (Bounds? Target, bool ExitAvailable, float SearchSeparation) SelectObjective()
    {
        PolicyActionStd = searchActionStd;
        if (actor.Equipment.ExitKeys >= gate.RequiredKeys)
        {
            if (returnActionStd.HasValue) PolicyActionStd = returnActionStd.Value;
            if (useGateTrail && !returningToAnchor && gateRecoveryAttempts < maxGateRecoveryAttempts)
                RecordGateTrail();
            if (useGateAnchor && TryReturnToGateAnchor(out Bounds anchor))
                return (anchor, false, 0f);
            return (null, true, 0f);
        }

        if (useGateAnchor)
        {
            RememberGateApproach();
            if (useGateTrail) RecordGateTrail();
        }
        int step = actor.Metrics.StepCount;
        if (activeKey != null)
        {
            if (pickedUpKeys.Contains(activeKey.Id))
                activeKey = null;
            else
            {
                float distance = QaNavigationCoordinator.Distance(actor.transform.position, activeKey.Position);
                if (distance < bestKeyDistance - 0.25f)
                {
                    keyProgressStep = step;
                    bestKeyDistance = distance;
                }
                else if (step - keyProgressStep >= 120)
                {
                    retryKeyAfter[activeKey.Id] = step + 80;
                    keyGoalsDeferred++;
                    activeKey = null;
                }
            }
        }
        if (activeKey == null)
        {
            bestKeyDistance = float.PositiveInfinity;
            foreach (var record in perception.Memory.Records)
            {
                if (record.Kind != QaDiscoveryKind.Key || pickedUpKeys.Contains(record.Id)) continue;
                if (retryKeyAfter.TryGetValue(record.Id, out int retryAt) && step < retryAt) continue;
                float distance = QaNavigationCoordinator.Distance(actor.transform.position, record.Position);
                if (distance >= bestKeyDistance) continue;
                activeKey = record;
                bestKeyDistance = distance;
            }
            if (activeKey != null)
            {
                keyProgressStep = step;
                keyGoalsAssigned++;
            }
        }
        int openCells = perception.Grid.ViewedOpenCellCount;
        if (activeKey == null)
        {
            if (widenKeySearch && step - searchWindowStep >= 100)
            {
                searchNewArea = openCells - searchWindowOpenCells < 80;
                searchWindowStep = step;
                searchWindowOpenCells = openCells;
            }
            float separation = 0f;
            if (searchNewArea)
            {
                separation = step >= 3600 ? Mathf.Max(3f, lateKeySearchSeparation) : 3f;
                if (stalledSearchActionStd.HasValue && step - lastKeyStep >= 600)
                    PolicyActionStd = stalledSearchActionStd.Value;
            }
            return (null, false, separation);
        }
        searchWindowStep = step;
        searchWindowOpenCells = openCells;
        searchNewArea = false;

        // Approach within normal Interact reach without asking the capsule to touch the pickup.
        return (new Bounds(activeKey.Bounds.center, new Vector3(1.2f, 1f, 1.2f)), false, 0f);
    }

    private void RememberGateApproach()
    {
        foreach (var record in perception.Memory.Records)
        {
            if (record.Kind != QaDiscoveryKind.Exit || record.ObservedAt != Time.fixedTime) continue;
            Vector3 position = actor.transform.position;
            float distance = QaNavigationCoordinator.Distance(position, record.Position);
            if (distance >= gateAnchorRange) continue;
            gateAnchor = position;
            observedGatePosition = record.Position;
            gateAnchorRange = distance;
            gateTrail.Clear();
            if (useGateTrail) gateTrail.Add(position);
        }
    }

    private void RecordGateTrail()
    {
        if (gateTrail.Count == 0) return;
        Vector3 position = actor.transform.position;
        if (Mathf.Abs(position.y - gateTrail[0].y) > 1f ||
            QaNavigationCoordinator.Distance(position, gateTrail[gateTrail.Count - 1]) < 1f) return;
        // Keep only the path that led away from the gate if a detour returns to an earlier position.
        for (int i = 0; i < gateTrail.Count - 1; i++)
        {
            if (QaNavigationCoordinator.Distance(position, gateTrail[i]) >= 0.65f) continue;
            gateTrail.RemoveRange(i + 1, gateTrail.Count - i - 1);
            return;
        }
        gateTrail.Add(position);
    }

    private bool TryReturnToGateAnchor(out Bounds anchor)
    {
        anchor = default;
        if (!gateAnchor.HasValue) return false;
        Vector3 position = actor.transform.position;
        int step = actor.Metrics.StepCount;
        float gateDistance = QaNavigationCoordinator.Distance(position, observedGatePosition);
        if (!returningToAnchor && gateDistance < closestReturnDistance - 0.75f)
        {
            closestReturnDistance = gateDistance;
            returnProgressStep = step;
        }

        float anchorDistance = QaNavigationCoordinator.Distance(position, gateAnchor.Value);
        if (!returningToAnchor && gateRecoveryAttempts < maxGateRecoveryAttempts &&
            step - returnProgressStep >= 200 && gateDistance > 5f && anchorDistance > 2f)
        {
            gateAnchorUsed = returningToAnchor = true;
            gateRecoveryAttempts++;
            anchorStartStep = step;
            returnTrailIndex = gateTrail.Count - 1;
            trailTargetStart = step;
        }
        if (!returningToAnchor) return false;
        if (anchorDistance <= 1f || gateDistance <= 3f || step - anchorStartStep >= 600)
        {
            returningToAnchor = false;
            closestReturnDistance = gateDistance;
            returnProgressStep = step;
            return false;
        }

        Vector3 target = gateAnchor.Value;
        if (returnTrailIndex > 0 && useGateTrail)
        {
            if (QaNavigationCoordinator.Distance(position, gateTrail[returnTrailIndex]) <= 0.95f)
            {
                returnTrailIndex--;
                var body = actor.GetComponent<CharacterController>();
                for (int i = Mathf.Max(0, returnTrailIndex - 7); i < returnTrailIndex; i++)
                {
                    if (!perception.CanUseWaypoint(gateTrail[i], body)) continue;
                    returnTrailIndex = i;
                    break;
                }
                trailTargetStart = step;
            }
            if (step - trailTargetStart < 120)
                target = gateTrail[returnTrailIndex];
            else
                returnTrailIndex = 0;
        }
        // The existing planner and movement policy approach this previously visited stance.
        anchor = new Bounds(target, new Vector3(1.4f, 1f, 1.4f));
        return true;
    }

    protected override QaUnitReport OnUnitEnd()
    {
        var report = (EpisodeReport)base.OnUnitEnd();
        report.evidence.exit_keys_collected = actor.Equipment.ExitKeys;
        report.evidence.exit_keys_required = requiredKeys;
        report.evidence.exit_keys_placed = gate.RequiredKeys;
        if (invalidKeyLayout) report.evidence.end_reason = "invalid_key_layout";
        foreach (var record in perception.Memory.Records)
            if (record.Kind == QaDiscoveryKind.Key) report.evidence.keys_seen++;
        report.evidence.key_goals_assigned = keyGoalsAssigned;
        report.evidence.key_goals_deferred = keyGoalsDeferred;
        report.evidence.all_keys_step = allKeysStep;
        report.evidence.gate_anchor_used = gateAnchorUsed;

        report.evidence.candidate_id = candidate?.id ?? "";
        report.evidence.candidate_action = candidate?.action ?? Array.Empty<float>();
        report.evidence.catacombs = generated;
        report.evidence.chests_spawned = chests.Length;
        report.evidence.loot_spawned = looseLootSpawned;
        foreach (var chest in chests)
        {
            if (chest == null) continue;
            report.evidence.loot_spawned += chest.ItemCount;
            if (chest.IsOpen) report.evidence.chests_opened++;
        }
        // loot_collected counts every pickup, exit keys included.
        report.evidence.treasure_collected = report.evidence.loot_collected - report.evidence.exit_keys_collected;
        report.evidence.enemies_spawned = enemies.Length;
        report.evidence.enemy_attacks_started = enemyAttacksStarted;
        report.evidence.enemy_engaged_seconds = enemyEngagedSeconds;
        report.evidence.generation_failed = generationFailed;
        report.evidence.player_id = player?.id ?? "";
        report.evidence.player_reaction_seconds = reactionSteps * QaPlayerController.StepDurationSeconds;
        report.evidence.player_move_speed_scale = MoveSpeedScale;
        report.evidence.attacks_withheld = attacksWithheld;
        if (generationFailed)
        {
            // These describe the stand-in default level, not the candidate.
            report.evidence.end_reason = "generation_failed";
            report.evidence.room_count = report.evidence.exit_keys_placed = 0;
            report.evidence.chests_spawned = report.evidence.loot_spawned = 0;
            report.evidence.keys_seen = report.evidence.enemies_spawned = 0;
        }
        return report;
    }

    protected override void CloseEpisode(string reason)
    {
        if (keyObjectives) actor.ItemCollected -= RememberPickup;
    }
}
