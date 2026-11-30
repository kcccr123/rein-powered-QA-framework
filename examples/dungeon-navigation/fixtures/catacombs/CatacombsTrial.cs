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

    [Serializable] private sealed class Assignment { public TrialEnvironment environment; }
    [Serializable] private sealed class TrialEnvironment { public Parameters parameters; }
    [Serializable] private sealed class Parameters
    {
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
        }

        PolicyActionStd = searchActionStd;
        Seed = checked(830000 + seedOffset + episodeIndex);
        UnityEngine.Random.InitState(Seed);
        var settings = generator.GenerationSettings;
        int roomCount = UnityEngine.Random.Range(PcgPolicyMapping.MinRooms, PcgPolicyMapping.MaxRooms + 1);
        var parametersForSeed = PcgPolicyMapping.Parameters(Seed, roomCount, settings);
        if (settings.generation.dungeonType != DungeonType.Catacombs || !manager.GenerateDungeon(parametersForSeed))
            throw new InvalidOperationException("Catacombs generation failed for seed " + Seed);

        var exit = generator.GetComponentInChildren<QaExitZone>();
        gate = exit.GetComponent<ExitKeyGate>();
        if (gate == null) throw new InvalidOperationException("Missing Catacombs key gate for seed " + Seed);
        requiredKeys = settings.generation.catacombs.ExitKeyCount;
        invalidKeyLayout = gate.RequiredKeys != requiredKeys;
        exit.gameObject.AddComponent<ModelSensorTarget>().HitId = QaObjectType.LevelEnd;
        Rooms = manager.GeneratedRoomCount;
        ExitPosition = exit.transform.position;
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
        if (invalidKeyLayout) EndUnit();
        else base.FixedUpdate();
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
        return report;
    }

    protected override void CloseEpisode(string reason)
    {
        if (keyObjectives) actor.ItemCollected -= RememberPickup;
    }
}
