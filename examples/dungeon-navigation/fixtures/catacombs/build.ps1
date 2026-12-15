# -Level Cathedral builds the same trial on the cathedral (scene Cathedral), e.g.
#   build.ps1 -Level Cathedral -Image qa-cathedral:arenas
param([string] $Image = 'qa-catacombs-key-search-local:local', [ValidateSet('Catacombs', 'Cathedral')][string] $Level = 'Catacombs')
$ErrorActionPreference = 'Stop'
$example = (Resolve-Path "$PSScriptRoot/../..").Path
$game = (Resolve-Path "$example/../../../kawaii-power-little-adventure").Path
# Game sources for the Player: PCG candidate decoding and chest loot counts need this revision or later;
# the exit key and enemy count actions need 00aaf89 or later; phase 1 (arena actions, the 20-feature player
# state measures, basic-enemy arenas) needs f00903a or later; the cathedral (CathedralPolicyMapping, budded
# arenas and puzzle rooms, the cathedral exit gate) needs 3ac9462 or later.
$revision = '3ac9462ada073278c586e246da9acebac84e1114'
$buildRoot = (New-Item -ItemType Directory -Force -Path "$example/runs/catacombs-build").FullName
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
    Copy-Item -LiteralPath "$example/Assets/Trials/CathedralTrial.cs.meta" -Destination "$assets/Trials/CatacombsTrial.cs.meta"
    Copy-Item -LiteralPath "$PSScriptRoot/BuildCatacombs.cs" -Destination "$assets/Editor"
    Copy-Item -LiteralPath "$example/Assets/Trials/DungeonNavigationTrial.cs" -Destination "$assets/Trials"
    foreach ($file in 'ModelSensorGrid', 'ModelSensorPackage', 'ModelSensorSnapshot', 'ModelSensorTarget', 'QaDiscoveryMemory', 'QaMapNavigation', 'QaWaypointMapSearch', 'QaWaypointClearance', 'IQaNavigator', 'QaSemanticTarget', 'QaNavigationCoordinator') {
        Copy-Item -Path "$example/Assets/PCGDungeon/Scripts/QA/$file.cs*" -Destination $qa
    }
    Copy-Item -Path "$game/Assets/PCGDungeon/Scripts/QA/QaNavigator4.cs*" -Destination $qa
    foreach ($file in 'QaWaypointPolicyMapping', 'QaLocalMovementPolicyMapping') {
        Copy-Item -Path "$example/Assets/PCGDungeon/Scripts/Policy/$file.cs*" -Destination "$assets/PCGDungeon/Scripts/Policy"
    }
    # Start from the pinned gameplay controller before applying the trial's adapter changes.
    $controllerArchive = Join-Path $project 'qa-controller.tar'
    git -C $game -c "safe.directory=$($game.Replace('\','/'))" archive "--output=$controllerArchive" $revision -- Assets/PCGDungeon/Scripts/QA/QaPlayerController.cs
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the Catacombs player controller' }
    tar.exe -xf $controllerArchive -C $project
    if ($LASTEXITCODE -ne 0) { throw 'Could not restore the Catacombs player controller' }
    New-Item -ItemType Directory -Force -Path "$assets/BuildSupport" | Out-Null
    Copy-Item -Path "$example/Assets/BuildSupport/*" -Destination "$assets/BuildSupport" -Recurse -Force
    Copy-Item -Path "$example/Assets/Settings/AppUISettings.asset*" -Destination "$assets/Settings" -Force
    Copy-Item -Path "$example/Assets/Scenes/Bootstrap.unity*" -Destination "$assets/Scenes" -Force
    # The trial scene is named after the level; either way it holds the CatacombsTrial adapter.
    Copy-Item -LiteralPath "$example/Assets/Scenes/Cathedral.unity" -Destination "$assets/Scenes/$Level.unity" -Force
    Edit-Source "$assets/Scenes/$Level.unity" 'Cathedral' 'Catacombs'
    # The pinned revision already has the Wall/LevelEnd schema and HitId constructor; only key reach differs.
    Edit-Source "$qa/QaPlayerController.cs" '        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <=' '        if (hit is MeshCollider mesh && !mesh.convex) return System.Array.IndexOf(Physics.OverlapSphere(transform.position, interactRange), hit) >= 0 && CollectLoot(hit); // key meshes are non-convex
        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <='
    Edit-Source "$qa/QaPlayerController.cs" 'private const float StepDurationSeconds' 'public const float StepDurationSeconds'
    $playerController = "$qa/QaPlayerController.cs"
    Edit-Source $playerController '    public QaEpisodeMetrics Metrics => metrics;' @'
    public QaEpisodeMetrics Metrics => metrics;
    public event Action<QaLootPickup> ItemCollected;
'@
    $playerSource = [IO.File]::ReadAllText($playerController)
    if (!$playerSource.Contains('ItemCollected?.Invoke(loot);')) {
        $playerSource = [regex]::Replace($playerSource, '(?m)^([ ]*)UseItem\(loot\.Item\);', '$1UseItem(loot.Item);' + "`n" + '$1ItemCollected?.Invoke(loot);')
        [IO.File]::WriteAllText($playerController, $playerSource, $utf8)
    }
    Edit-Source "$qa/ModelSensorPackage.cs" '            Vector3 destination = collider.ClosestPoint(origin);' @'
            // Catacombs keys use non-convex meshes, whose nearest point Unity does not support.
            Vector3 destination;
            if (collider is MeshCollider mesh && !mesh.convex)
                destination = collider.bounds.ClosestPoint(origin);
            else
                destination = collider.ClosestPoint(origin);
'@
    Edit-Source "$assets/Trials/DungeonNavigationTrial.cs" '        public int cave_walkable_tiles;' @'
        public int exit_keys_collected, exit_keys_required, exit_keys_placed, keys_seen, key_goals_assigned, key_goals_deferred, all_keys_step;
        public bool gate_anchor_used;
        public string candidate_id;
        public float[] candidate_action;
        public CatacombsParameters catacombs;
        public CathedralParameters cathedral;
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
'@

    $unity = 'C:/Program Files/Unity/Hub/Editor/6000.3.4f1/Editor/Unity.exe'
    $manifest = "$project/Packages/manifest.json"
    [IO.File]::WriteAllText($manifest, [IO.File]::ReadAllText($manifest), $utf8)
    $log = Join-Path $buildRoot 'unity-build.log'
    $arguments = "-batchmode -nographics -quit -projectPath `"$project`" -buildTarget Linux64 -executeMethod BuildCatacombs.Build -qaLevel $Level -logFile `"$log`""
    $editor = Start-Process -FilePath $unity -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    if ($editor.ExitCode -ne 0) { throw "Unity build failed ($($editor.ExitCode)). See $log" }
}
finally {
    subst.exe $drive /D
}

docker build --file "$PSScriptRoot/Dockerfile" --tag $Image "$dockerProject/Build/Linux"
if ($LASTEXITCODE -ne 0) { throw "$Level image build failed." }
