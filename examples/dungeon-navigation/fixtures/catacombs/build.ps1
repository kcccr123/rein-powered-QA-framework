# -Level Cathedral builds the same trial on the cathedral (scene Cathedral), e.g.
#   build.ps1 -Level Cathedral -Image qa-cathedral:arenas
# -Level Hell builds it on the Hell level (HellGenerationSettings), -Level Caves on the Caves (CavesSettings). -GameRevision overrides the pinned game commit.
# Add -CavesGuards to -Level Caves for the nine-output policy instead of the flooded Caves.
param([string] $Image = 'qa-catacombs-key-search-local:local', [ValidateSet('Catacombs', 'Cathedral', 'Hell', 'Caves')][string] $Level = 'Catacombs',
      [string] $GameRevision = '', [switch] $WindowsPlayer, [switch] $CavesGuards)
$ErrorActionPreference = 'Stop'
$example = (Resolve-Path "$PSScriptRoot/../..").Path
$game = (Resolve-Path "$example/../../../kawaii-power-little-adventure").Path
# Game sources for the Player: PCG candidate decoding and chest loot counts need this revision or later;
# the exit key and enemy count actions need 00aaf89 or later; phase 1 (arena actions, the 20-feature player
# state measures, basic-enemy arenas) needs f00903a or later; the cathedral (CathedralPolicyMapping, budded
# arenas and puzzle rooms, the cathedral exit gate) needs 3ac9462 or later; phase 2 (the full-game QA agent with
# player-skill hooks, trial parameter gameplay_agent, move rate from distance_walked) needs cd5f411 or later; Hell
# (HellPolicyMapping, which the trial now references for every level) needs 980d379 (hell-pcg-training) or later;
# the Caves (CavesPolicyMapping and LavaSplashes, which the trial references for every level) need 8240ed9
# (final-demo) or later. The unified 19-output Caves mapping includes optional entrance guards.
$revision = '37e72a59d0dbf447a974892342d5f8cb04521c1f'
if ($CavesGuards) {
    if ($Level -ne 'Caves') { throw '-CavesGuards requires -Level Caves' }
    $revision = '4ddefe12acae36c67d44a047005a1e201e3f0d07'
}
if ($GameRevision) { $revision = $GameRevision }
$buildName = if ($CavesGuards) { 'caves-build' } else { 'catacombs-build' }
$buildRoot = (New-Item -ItemType Directory -Force -Path "$example/runs/$buildName").FullName
$dockerProject = Join-Path $buildRoot 'UnityProject'
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Edit-Source($Path, $Original, $Replacement) {
    $source = [IO.File]::ReadAllText($Path)
    if ($source.Contains($Replacement)) { return }
    if (!$source.Contains($Original)) { throw "Could not find expected source in $Path" }
    [IO.File]::WriteAllText($Path, $source.Replace($Original, $Replacement), $utf8)
}

if (!(Test-Path "$example/ProjectSettings/ProjectVersion.txt") -or
    !(Test-Path "$example/Assets/PCGDungeon/Scripts/QA/ModelSensorSnapshot.cs")) {
    & "$example/build.ps1" -PrepareOnly
}

# Keep the Unity import path short while retaining the compiled fixture under runs.
$drives = [IO.Directory]::GetLogicalDrives()
$drive = 90..68 | ForEach-Object { ([char]$_).ToString() + ':' } |
    Where-Object { ($_ + [IO.Path]::DirectorySeparatorChar) -notin $drives } | Select-Object -First 1
if (!$drive) { throw 'Unity needs an available drive letter to shorten this project path.' }
subst.exe $drive $buildRoot
if ($LASTEXITCODE -ne 0) { throw "Could not map the Catacombs build to $drive" }
try {
    $project = Join-Path ($drive + [IO.Path]::DirectorySeparatorChar) 'UnityProject'
    $prepared = "$project/game-revision.txt"
    if (!(Test-Path "$project/Packages/manifest.json") -or !(Test-Path $prepared) -or
        [IO.File]::ReadAllText($prepared) -ne $revision) {
        & "$PSScriptRoot/prepare.ps1" -Project $project -Revision $revision
    }
    $assets = Join-Path $project 'Assets'
    $qa = Join-Path $assets 'PCGDungeon/Scripts/QA'
    Copy-Item -LiteralPath "$PSScriptRoot/CatacombsTrial.cs" -Destination "$assets/Trials"
    if ($CavesGuards) {
        # Reproduce the retired nine-output experiment without copying live sibling files.
        if (!$GameRevision) {
            $overlay = "$project/guards.tar"
            $files = @('Generation/CaveParameters.cs', 'Generation/Generator.Caves.cs', 'Generation/CaveLayout.cs',
                       'Policy/CavePolicyMapping.cs', 'Policy/PcgPolicyRunner.cs') | ForEach-Object { "Assets/PCGDungeon/Scripts/$_" }
            git -c "safe.directory=$($game.Replace('\','/'))" -C $game archive "--output=$overlay" 0b61eb3 -- $files Assets/PCGDungeon/Settings/CavesSettings.asset
            if ($LASTEXITCODE) { throw 'Cannot archive the legacy Caves overlays' }
            tar.exe -xf $overlay -C $project
            if ($LASTEXITCODE) { throw 'Cannot unpack the legacy Caves overlays' }
            Remove-Item -LiteralPath $overlay
        }
        $trial = "$assets/Trials/CatacombsTrial.cs"
        [IO.File]::WriteAllText($trial, "#define CAVES_GUARDS`n" + [IO.File]::ReadAllText($trial), $utf8)
    }
    Copy-Item -LiteralPath "$example/Assets/Trials/CathedralTrial.cs.meta" -Destination "$assets/Trials/CatacombsTrial.cs.meta"
    Copy-Item -LiteralPath "$PSScriptRoot/BuildCatacombs.cs" -Destination "$assets/Editor"
    Copy-Item -LiteralPath "$example/Assets/Trials/DungeonNavigationTrial.cs" -Destination "$assets/Trials"
    # From b99ac42 the game's own QA sources (sensors, navigator, player controller, QaGameplayAgent) are a
    # superset of the example's copies and already carry the trial's key-pickup changes, so they are used
    # as archived. Earlier revisions needed the example's sensor files and controller patches.
    New-Item -ItemType Directory -Force -Path "$assets/BuildSupport" | Out-Null
    Copy-Item -Path "$example/Assets/BuildSupport/*" -Destination "$assets/BuildSupport" -Recurse -Force
    Copy-Item -Path "$example/Assets/Settings/AppUISettings.asset*" -Destination "$assets/Settings" -Force
    Copy-Item -Path "$example/Assets/Scenes/Bootstrap.unity*" -Destination "$assets/Scenes" -Force
    # The trial scene is named after the level; either way it holds the CatacombsTrial adapter.
    Copy-Item -LiteralPath "$example/Assets/Scenes/Cathedral.unity" -Destination "$assets/Scenes/$Level.unity" -Force
    Edit-Source "$assets/Scenes/$Level.unity" 'Cathedral' 'Catacombs'
    # The old navigation loop's blocking-loot pickup still needs reach for non-convex key meshes.
    Edit-Source "$qa/QaPlayerController.cs" '        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <=' '        if (hit is MeshCollider mesh && !mesh.convex) return System.Array.IndexOf(Physics.OverlapSphere(transform.position, interactRange), hit) >= 0 && CollectLoot(hit); // key meshes are non-convex
        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <='
    Edit-Source "$assets/Trials/DungeonNavigationTrial.cs" '        public int cave_walkable_tiles;' @'
        public int exit_keys_collected, exit_keys_required, exit_keys_placed, keys_seen, key_goals_assigned, key_goals_deferred, all_keys_step;
        public bool gate_anchor_used;
        public string candidate_id;
        public float[] candidate_action;
        public CatacombsParameters catacombs;
        public CathedralParameters cathedral;
        public HellParameters hell;
        public CaveParameters caves;
        public int lava_splashes, lava_splash_hits;
        public float lava_splash_damage;
        public bool generation_failed;
        public int loot_spawned, chests_spawned, chests_opened, treasure_collected;
        public int enemies_spawned, enemy_attacks_started;
        public float enemy_engaged_seconds;
        public string player_id;
        public float player_reaction_seconds, player_move_speed_scale;
        public int attacks_withheld;
        public float damage_threatened;
        public int enemies_engaged, enemies_seen, rooms_visited;
        public float path_shortest, path_walked;
        public int puzzle_rooms;
        public float puzzle_par_seconds, puzzle_seconds, health_left_fraction;
        public int arenas, arenas_entered, arenas_cleared, arena_enemies_spawned;
        public string death_place;
        public bool gameplay_agent;
        public int puzzles_solved, agent_policy_actions, agent_combat_actions, agent_recovery_actions;
        public string agent_objective;
        public float distance_walked;
'@

    $unity = 'C:/Program Files/Unity/Hub/Editor/6000.3.4f1/Editor/Unity.exe'
    $manifest = "$project/Packages/manifest.json"
    [IO.File]::WriteAllText($manifest, [IO.File]::ReadAllText($manifest), $utf8)
    $log = Join-Path $buildRoot 'unity-build.log'
    $target = if ($WindowsPlayer) { 'Win64' } else { 'Linux64' }
    $arguments = "-batchmode -nographics -quit -projectPath `"$project`" -buildTarget $target -executeMethod BuildCatacombs.Build -qaLevel $Level -logFile `"$log`""
    $editor = Start-Process -FilePath $unity -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    if ($editor.ExitCode -ne 0) { throw "Unity build failed ($($editor.ExitCode)). See $log" }
}
finally {
    subst.exe $drive /D
}

if ($WindowsPlayer) { return }
docker build --file "$PSScriptRoot/Dockerfile" --tag $Image "$dockerProject/Build/Linux"
if ($LASTEXITCODE -ne 0) { throw "$Level image build failed." }
