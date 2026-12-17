using System;
using System.Collections.Generic;
using System.IO;
using Kcccr.QaFramework;
using UnityEngine;

// Plays PCG candidates on the Catacombs, or on the Cathedral, Hell or Caves when the build sets the settings' level to it
// (build.ps1 -Level Cathedral|Hell|Caves). All share the player-state measures.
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
    private bool cathedral, hell, caves;
    private CatacombsParameters generated;
    private CathedralParameters generatedCathedral;
    private HellParameters generatedHell;
#if !CAVES_GUARDS
    private CaveParameters generatedCaves;
#endif
    private bool generationFailed;
    private TreasureChest[] chests;
    private int looseLootSpawned;
    private EnemyBrain[] enemies;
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
        // Curriculum phase 1: arenas spawn the original Enemy at this health instead of the Hell champions.
        public bool arena_basic_enemies;
        public float arena_basic_enemy_health;
        // Cathedral phase 1: no puzzle rooms (the QA agent cannot pull levers).
        public bool no_puzzle_rooms;
        // Cathedral: steer through doorways as the cathedral-ppo holdout does.
        public bool geometric_door_steering;
        // Play with the game's full-game QA agent (QaGameplayAgent: keys, levers, arenas, combat with
        // dodging and blocking) instead of the navigation trial's own loop. The navigation settings above
        // then only matter for the old loop.
        public bool gameplay_agent;
        // Curriculum phase 2: lever puzzle rooms per level (0 keeps the decoded count) and the Imp, Brute
        // and Caster weights (empty keeps the settings' enemies).
        public int puzzle_room_count;
        public float[] monster_weights;
    }
    private bool arenaBasicEnemies;
    private float arenaBasicEnemyHealth;
    private bool noPuzzleRooms;
    private bool useGameplayAgent;
    private int puzzleRoomCount;
    private float[] monsterWeights;
    private QaGameplayAgent agent;
    private bool fell;

    // Player-state measures (Training/player_state.py in the game repo). Enemies include arena monsters,
    // which only spawn when their arena starts.
    // How far enemies see, so the player counts as seeing them as far: the Catacombs EnemySightRange (10),
    // or the cathedral enemies' own 6.
    private float EnemySightDistance => cathedral ? 6f : 10f;   // Hell: as the Catacombs
    private const float PuzzleParSeconds = 10f;     // a lever room: walk to the lever and pull it
    private readonly List<EnemyBrain> trackedEnemies = new();
    private readonly Dictionary<EnemyBrain, string> trackedStates = new();
    private readonly HashSet<EnemyBrain> engagedEnemies = new(), seenEnemies = new();
    private float damageThreatened;
    private BossRoomEncounter[] encounters;
    private bool[] encounterStarted;
    private int[] encounterTracked;   // monsters of each arena tracked so far (later waves spawn mid-fight)
    private int arenasEntered, arenaEnemiesSpawned;
    private Room[] rooms;
    private Bounds[] roomBounds;
    private readonly HashSet<int> visitedRooms = new();
    private PuzzleRoom[] puzzles;
    private bool[] puzzleLocked;
    private float puzzleSeconds, puzzleParSeconds;
    private readonly HashSet<Vector2Int> floorCells = new();
    private Vector3 lastPosition, lastObjective;
    private float walked, walkedToObjective, shortestToObjective;
    private int sightCheckStep;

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
            arenaBasicEnemies = parameters.arena_basic_enemies;
            arenaBasicEnemyHealth = parameters.arena_basic_enemy_health;
            noPuzzleRooms = parameters.no_puzzle_rooms;
            GeometricDoorSteering = parameters.geometric_door_steering;
            useGameplayAgent = parameters.gameplay_agent;
            puzzleRoomCount = parameters.puzzle_room_count;
            monsterWeights = parameters.monster_weights;
            if (monsterWeights != null && monsterWeights.Length != 0 && monsterWeights.Length != 3)
                throw new ArgumentException("monster_weights needs three values: Imp, Brute, Caster");
            if (useGameplayAgent)
            {
                // The gameplay agent reads keys natively and does not use the navigation trial's door steering.
                keyObjectives = false;
                GeometricDoorSteering = false;
            }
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
        agent = null;
        fell = false;
        var settings = generator.GenerationSettings;
        cathedral = settings.generation.dungeonType == DungeonType.Cathedral;
        hell = settings.generation.dungeonType == DungeonType.Hell;
        caves = settings.generation.dungeonType == DungeonType.Caves;
        if (!cathedral && !hell && !caves && settings.generation.dungeonType != DungeonType.Catacombs)
            throw new InvalidOperationException("The trial scene is not set to generate catacombs, a cathedral, hell or caves");
        PcgGenerationParameters parametersForSeed;
        if (candidates.Length > 0)
        {
            if (episodeIndex >= candidates.Length)
                throw new InvalidOperationException("Episode " + episodeIndex + " has no candidate; "
                    + candidates.Length + " were assigned");
            candidate = candidates[episodeIndex];
            Seed = candidate.seed;
            parametersForSeed = LevelParameters(Seed, candidate.action);
        }
        else
        {
            candidate = null;
            Seed = checked(830000 + seedOffset + episodeIndex);
            if (cathedral || hell || caves)
                parametersForSeed = LevelParameters(Seed, null);
            else
            {
                UnityEngine.Random.InitState(Seed);
                int roomCount = UnityEngine.Random.Range(PcgPolicyMapping.MinRooms, PcgPolicyMapping.MaxRooms + 1);
                parametersForSeed = PcgPolicyMapping.Parameters(Seed, roomCount, settings);
            }
        }
        generated = cathedral || hell || caves ? null : parametersForSeed.Catacombs ?? settings.generation.catacombs;
        generatedCathedral = cathedral ? parametersForSeed.Cathedral : null;
        generatedHell = hell ? parametersForSeed.Hell : null;
#if !CAVES_GUARDS
        generatedCaves = caves ? parametersForSeed.Caves : null;
#endif
        // The keys this level asks for: the candidate's decoded count. Hell and the Caves have no exit key.
        requiredKeys = hell || caves ? 0 : cathedral ? generatedCathedral.ExitKeyCount : generated.ExitKeyCount;
        generationFailed = !manager.GenerateDungeon(parametersForSeed);
        if (generationFailed)
        {
            // Report the candidate as a generation failure without playing it. The base trial
            // still needs a level and player to start an episode, so build the default level
            // for the same seed; the episode ends before its first action.
            PcgGenerationParameters fallback = LevelParameters(Seed, null);
            if (candidate == null || !manager.GenerateDungeon(fallback))
                throw new InvalidOperationException(settings.generation.dungeonType + " generation failed for seed " + Seed);
            requiredKeys = hell || caves ? 0 : cathedral ? fallback.Cathedral.ExitKeyCount : fallback.Catacombs.ExitKeyCount;
        }

        var exit = generator.GetComponentInChildren<QaExitZone>();
        gate = exit.GetComponent<ExitKeyGate>();
        // Hell's exit waits for its arenas, not for keys; the Caves' exit is open.
        if (gate == null && !hell && !caves) throw new InvalidOperationException("Missing exit key gate for seed " + Seed);
        invalidKeyLayout = (gate != null ? gate.RequiredKeys : 0) != requiredKeys;
        // Current generators already tag the exit; add the tag only when it is missing.
        var exitTarget = exit.GetComponent<ModelSensorTarget>() ?? exit.gameObject.AddComponent<ModelSensorTarget>();
        exitTarget.HitId = QaObjectType.LevelEnd;
        if (cathedral && !useGameplayAgent)
        {
            // As CathedralDungeon does for cathedral-ppo: its columns and arches read as walls, and the
            // door steering follows the generated doorways. The gameplay agent was evaluated without either.
            foreach (Room room in generator.GetComponentsInChildren<Room>())
                foreach (Transform feature in room.transform)
                    if (feature.name == "Column" || feature.name == "Arch")
                        (feature.GetComponent<ModelSensorTarget>() ?? feature.gameObject.AddComponent<ModelSensorTarget>()).HitId = QaObjectType.Wall;
            Doorways = new CathedralDoorways(generator);
        }
        Rooms = manager.GeneratedRoomCount;
        ExitPosition = exit.transform.position;
        // Loot available at the start: loose pickups other than exit keys, plus chest contents.
        looseLootSpawned = 0;
        foreach (var pickup in generator.GetComponentsInChildren<QaLootPickup>())
            if (!(pickup.Item is KeyDefinition)) looseLootSpawned++;
        chests = generator.GetComponentsInChildren<TreasureChest>();
        enemies = generator.GetComponentsInChildren<EnemyBrain>();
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
        BeginMeasures();
        actor.BeginTest();
        return actor;
    }

    // The level's decoded parameters for an action (null: all zero, the settings asset's level), with the
    // trial's curriculum overrides.
    private PcgGenerationParameters LevelParameters(int seed, float[] action)
    {
        var settings = generator.GenerationSettings;
#if CAVES_GUARDS
        if (caves) return CavePolicyMapping.Parameters(seed, settings, action);
#else
        if (caves)
            return CavesPolicyMapping.Parameters(seed, action ?? new float[CavesPolicyMapping.ActionSize], settings);
#endif
        if (hell)
            return HellPolicyMapping.Parameters(seed, action ?? new float[HellPolicyMapping.ActionSize], settings);
        if (cathedral)
        {
            var level = CathedralPolicyMapping.Parameters(seed, action ?? new float[CathedralPolicyMapping.ActionSize], settings);
            CathedralParameters p = level.Cathedral;
            if (arenaBasicEnemies)
            {
                p.ArenaBasicEnemies = true;
                if (arenaBasicEnemyHealth > 0f) p.ArenaBasicEnemyHealth = arenaBasicEnemyHealth;
            }
            // The QA agent cannot open the exit room's locked doors, so the exit itself waits for the keys.
            p.ExitKeyGate = true;
            if (puzzleRoomCount > 0) p.PuzzleRoomCount = puzzleRoomCount;
            if (noPuzzleRooms) p.PuzzleRoomCount = 0;
            if (monsterWeights is { Length: 3 })
                (p.ImpWeight, p.BruteWeight, p.CasterWeight) = (monsterWeights[0], monsterWeights[1], monsterWeights[2]);
            return level;
        }

        var catacombs = CatacombsPolicyMapping.Parameters(seed, action ?? new float[CatacombsPolicyMapping.ActionSize], settings);
        CatacombsParameters c = catacombs.Catacombs;
        if (arenaBasicEnemies)
        {
            c.ArenaBasicEnemies = true;
            if (arenaBasicEnemyHealth > 0f) c.ArenaBasicEnemyHealth = arenaBasicEnemyHealth;
        }
        if (puzzleRoomCount > 0) c.PuzzleRoomCount = puzzleRoomCount;
        if (noPuzzleRooms) c.PuzzleRoomCount = 0;
        if (monsterWeights is { Length: 3 })
            (c.ImpWeight, c.BruteWeight, c.CasterWeight) = (monsterWeights[0], monsterWeights[1], monsterWeights[2]);
        return catacombs;
    }

    private void BeginMeasures()
    {
        trackedEnemies.Clear();
        trackedStates.Clear();
        engagedEnemies.Clear();
        seenEnemies.Clear();
        trackedEnemies.AddRange(enemies);
        damageThreatened = 0f;
#if !CAVES_GUARDS
        // A Caves lava splash threatens its damage like an enemy attack (unsubscribed in CloseEpisode).
        LavaSplashes.SplashStarted -= CountSplash;
        LavaSplashes.SplashStarted += CountSplash;
#endif
        encounters = generator.GetComponentsInChildren<BossRoomEncounter>();
        encounterStarted = new bool[encounters.Length];
        encounterTracked = new int[encounters.Length];
        arenasEntered = arenaEnemiesSpawned = 0;
        rooms = generator.GetComponentsInChildren<Room>();
        roomBounds = new Bounds[rooms.Length];
        for (int i = 0; i < rooms.Length; i++)
        {
            // Room transforms sit at the floor's centre; tiles are 1 unit, so the floor spans size x size.
            Vector2Int size = rooms[i].GeneratedSize;
            roomBounds[i] = new Bounds(rooms[i].transform.position, new Vector3(size.x, 20f, size.y));
        }
        visitedRooms.Clear();
        puzzles = generator.GetComponentsInChildren<PuzzleRoom>();
        puzzleLocked = new bool[puzzles.Length];
        puzzleSeconds = puzzleParSeconds = 0f;
        floorCells.Clear();
        foreach (Transform tile in generator.GetComponentsInChildren<Transform>())
            if (tile.CompareTag("Floor")) floorCells.Add(Cell(tile.position));
        lastPosition = lastObjective = actor.transform.position;
        walked = walkedToObjective = shortestToObjective = 0f;
        sightCheckStep = 0;
        actor.ItemCollected += ReachObjective;
    }

    private static Vector2Int Cell(Vector3 position) => new(Mathf.RoundToInt(position.x), Mathf.RoundToInt(position.z));

    // An exit key is an objective: the route so far counts toward path efficiency.
    private void ReachObjective(QaLootPickup pickup)
    {
        if (pickup.Item is KeyDefinition) MarkObjective();
    }

    private void MarkObjective()
    {
        Vector3 position = actor.transform.position;
        shortestToObjective += ShortestRoute(lastObjective, position);
        walkedToObjective = walked;
        lastObjective = position;
    }

    // Shortest walk over the level's floor tiles (8-way, no corner cutting), Dijkstra on the tile grid.
    // Falls back to the straight line when either end is off the floor.
    private float ShortestRoute(Vector3 from, Vector3 to)
    {
        Vector2Int start = NearestFloor(Cell(from)), goal = NearestFloor(Cell(to));
        float straight = Vector2.Distance(new Vector2(from.x, from.z), new Vector2(to.x, to.z));
        if (!floorCells.Contains(start) || !floorCells.Contains(goal)) return straight;
        var distance = new Dictionary<Vector2Int, float> { [start] = 0f };
        var open = new SortedSet<(float, int, int)> { (0f, start.x, start.y) };
        var steps = new[] { new Vector2Int(1, 0), new Vector2Int(-1, 0), new Vector2Int(0, 1), new Vector2Int(0, -1),
                            new Vector2Int(1, 1), new Vector2Int(1, -1), new Vector2Int(-1, 1), new Vector2Int(-1, -1) };
        while (open.Count > 0)
        {
            var (cost, x, y) = open.Min;
            open.Remove(open.Min);
            var cell = new Vector2Int(x, y);
            if (cell == goal) return cost;
            if (cost > distance[cell]) continue;
            foreach (Vector2Int step in steps)
            {
                Vector2Int next = cell + step;
                if (!floorCells.Contains(next)) continue;
                bool diagonal = step.x != 0 && step.y != 0;
                if (diagonal && (!floorCells.Contains(new Vector2Int(next.x, cell.y)) || !floorCells.Contains(new Vector2Int(cell.x, next.y))))
                    continue;
                float nextCost = cost + (diagonal ? 1.41421356f : 1f);
                if (distance.TryGetValue(next, out float known) && known <= nextCost) continue;
                distance[next] = nextCost;
                open.Add((nextCost, next.x, next.y));
            }
        }
        return straight;
    }

    private Vector2Int NearestFloor(Vector2Int cell)
    {
        if (floorCells.Contains(cell)) return cell;
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
                if (floorCells.Contains(cell + new Vector2Int(dx, dy))) return cell + new Vector2Int(dx, dy);
        return cell;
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
        else if (useGameplayAgent && actor != null && actor.EpisodeActive && actor.transform.position.y < -1.5f)
        {
            // Left the layout: the episode cannot finish, so end it now rather than at the action limit.
            fell = true;
            EndUnit();
        }
        else
        {
            base.FixedUpdate();
            ObserveEnemies();
        }
    }

    // Gameplay agent: it captures the sensors, decides (querying the assigned model) and acts in one step,
    // as QaGameplayEvaluation drives it. The adapter's own model call and action are then unused.
    protected override float[] CollectObservation()
    {
        if (!useGameplayAgent) return base.CollectObservation();
        if (agent == null)
        {
            int keys = gate != null ? gate.RequiredKeys : 0;
            int levers = generator.GetComponentsInChildren<RoomPuzzle>().Length;
            // A full clear needs every key, lever and arena, as in the agent's evaluation.
            agent = new QaGameplayAgent(actor, actor.GetComponent<ModelSensorPackage>(), Predict, Seed,
                QaGameplayAgent.CathedralActionDeviation, keys, levers, encounters.Length,
#if CAVES_GUARDS
                surveyCatacombs: !cathedral && !caves)
#else
                surveyCatacombs: !cathedral)
#endif
            {
                ReactionSeconds = reactionSteps * QaPlayerController.StepDurationSeconds,
                MoveSpeedScale = MoveSpeedScale,
            };
        }
        if (actor.EpisodeActive) agent.Step();
        return new float[ObservationSize];
    }

    protected override void ApplyAction(float[] action)
    {
        if (!useGameplayAgent) base.ApplyAction(action);
    }

    // Enemy behaviour and the player-state measures are not in the player's metrics; sample them per physics step.
    private void ObserveEnemies()
    {
        if (enemies == null || actor == null || !actor.EpisodeActive) return;
        // Arena monsters spawn when their arena starts: track them from then on.
        for (int i = 0; i < encounters.Length; i++)
        {
            if (encounters[i] == null || encounters[i].State == BossRoomEncounter.EncounterState.Waiting) continue;
            if (!encounterStarted[i])
            {
                encounterStarted[i] = true;
                arenasEntered++;
            }
            var bosses = encounters[i].Bosses;
            for (; encounterTracked[i] < bosses.Count; encounterTracked[i]++)
            {
                QaEnemy boss = bosses[encounterTracked[i]];
                if (boss == null || !boss.TryGetComponent(out EnemyBrain brain) || trackedEnemies.Contains(brain)) continue;
                trackedEnemies.Add(brain);
                arenaEnemiesSpawned++;
            }
        }

        Vector3 position = actor.transform.position;
        bool checkSight = ++sightCheckStep % 5 == 0;   // line-of-sight rays five times a second
        bool chasing = false;
        foreach (EnemyBrain enemy in trackedEnemies)
        {
            if (enemy == null) continue;
            string state = enemy.StateName;
            trackedStates.TryGetValue(enemy, out string previous);
            if (state == "Chase" || state == "Attack")
            {
                chasing = true;
                engagedEnemies.Add(enemy);
                seenEnemies.Add(enemy);   // an enemy fighting the player has been seen
            }
            if (state == "Attack" && previous != "Attack")
            {
                enemyAttacksStarted++;
                damageThreatened += enemy.AttackDamage;
            }
            trackedStates[enemy] = state;
            if (checkSight && !seenEnemies.Contains(enemy) && InSight(position, enemy.transform.position))
                seenEnemies.Add(enemy);
        }
        if (chasing) enemyEngagedSeconds += Time.fixedDeltaTime;

        for (int i = 0; i < rooms.Length; i++)
        {
            Bounds bounds = roomBounds[i];
            if (rooms[i] != null && bounds.Contains(new Vector3(position.x, bounds.center.y, position.z))) visitedRooms.Add(i);
        }
        for (int i = 0; i < puzzles.Length; i++)
        {
            if (puzzles[i] == null || !puzzles[i].IsLocked) continue;
            if (!puzzleLocked[i]) puzzleParSeconds += PuzzleParSeconds;
            puzzleLocked[i] = true;
            puzzleSeconds += Time.fixedDeltaTime;
        }
        walked += Vector2.Distance(new Vector2(lastPosition.x, lastPosition.z), new Vector2(position.x, position.z));
        lastPosition = position;
    }

    // Within sight distance with nothing solid in between (enemy and player colliders are triggers).
    private bool InSight(Vector3 from, Vector3 to)
    {
        Vector3 eye = from + Vector3.up * 0.6f, target = to + Vector3.up * 0.6f;
        Vector3 delta = target - eye;
        float distance = delta.magnitude;
        if (distance > EnemySightDistance) return false;
        // Stop half a unit short, so the enemy's own body never counts as cover.
        return distance < 0.6f || !Physics.Raycast(eye, delta / distance, distance - 0.5f, ~0, QueryTriggerInteraction.Ignore);
    }

    // A slower player swings only after an enemy has been in reach for reactionSteps steps in a row.
    protected override bool AttackThisStep()
    {
        if (reactionSteps <= 0) return true;
        bool inReach = false;
        foreach (var enemy in trackedEnemies)   // arena monsters included once their arena starts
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
        report.evidence.exit_keys_placed = gate != null ? gate.RequiredKeys : 0;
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
        report.evidence.cathedral = generatedCathedral;
        report.evidence.hell = generatedHell;
#if !CAVES_GUARDS
        report.evidence.caves = generatedCaves;
        LavaSplashes splashes = generator.GetComponentInChildren<LavaSplashes>();
        report.evidence.lava_splashes = splashes != null ? splashes.Splashes : 0;
        report.evidence.lava_splash_hits = splashes != null ? splashes.Hits : 0;
        report.evidence.lava_splash_damage = splashes != null ? splashes.DamageDealt : 0f;
#endif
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
        report.evidence.attacks_withheld = agent?.AttacksWithheld ?? attacksWithheld;
        report.evidence.gameplay_agent = useGameplayAgent;
        report.evidence.puzzles_solved = actor.PuzzlesSolved;
        if (agent != null)
        {
            report.evidence.agent_policy_actions = agent.PolicyActions;
            report.evidence.agent_combat_actions = agent.CombatActions;
            report.evidence.agent_recovery_actions = agent.RecoveryActions;
            report.evidence.agent_objective = agent.Objective;
        }
        if (fell) report.evidence.end_reason = "fell";
        // The gameplay agent leaves no movement samples; player_state.py reads its move rate from this.
        report.evidence.distance_walked = walked;

        // Player-state measures.
        if (report.evidence.reached_exit) MarkObjective();
        report.evidence.damage_threatened = damageThreatened;
        report.evidence.enemies_engaged = engagedEnemies.Count;
        report.evidence.enemies_seen = seenEnemies.Count;
        report.evidence.rooms_visited = visitedRooms.Count;
        report.evidence.path_shortest = shortestToObjective;
        report.evidence.path_walked = walkedToObjective;
        report.evidence.puzzle_rooms = puzzles.Length;
        report.evidence.puzzle_par_seconds = puzzleParSeconds;
        report.evidence.puzzle_seconds = puzzleSeconds;
        report.evidence.health_left_fraction = actor.MaxHealth > 0f ? Mathf.Clamp01(actor.Health / actor.MaxHealth) : 0f;
        report.evidence.arenas = encounters.Length;
        report.evidence.arenas_entered = arenasEntered;
        foreach (var encounter in encounters)
            if (encounter != null && encounter.IsCleared) report.evidence.arenas_cleared++;
        report.evidence.arena_enemies_spawned = arenaEnemiesSpawned;
        report.evidence.death_place = report.evidence.end_reason == "death" ? DeathPlace(actor.transform.position) : "";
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

#if !CAVES_GUARDS
    private void CountSplash(float damage) => damageThreatened += damage;
#endif

    // Where the player died: an arena, a puzzle room, the exit room, another room, or between rooms.
    private string DeathPlace(Vector3 position)
    {
        for (int i = 0; i < rooms.Length; i++)
        {
            Bounds bounds = roomBounds[i];
            if (rooms[i] == null || !bounds.Contains(new Vector3(position.x, bounds.center.y, position.z))) continue;
            if (rooms[i].GetComponent<BossRoomEncounter>() != null) return "arena";
            if (rooms[i].GetComponent<PuzzleRoom>() != null) return "puzzle";
            return rooms[i].Type == RoomType.Boss ? "exit" : "room";
        }
        return "hallway";
    }

    protected override void CloseEpisode(string reason)
    {
        if (keyObjectives) actor.ItemCollected -= RememberPickup;
        actor.ItemCollected -= ReachObjective;
#if !CAVES_GUARDS
        LavaSplashes.SplashStarted -= CountSplash;
#endif
        // Unsubscribe only: OnUnitEnd still reads the agent's counters, and the next episode replaces it.
        agent?.Dispose();
    }
}
