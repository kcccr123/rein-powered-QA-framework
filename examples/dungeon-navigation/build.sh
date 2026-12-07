#!/usr/bin/env bash
# macOS/Linux counterpart of build.ps1: builds the Linux trial Player and its Docker image.
#   ./build.sh [--training] [--prepare-only] [--game PATH] [--unity PATH] [--navigation-revision REV]
# The Editor defaults to $QA_UNITY_EDITOR, then Unity Hub's 6000.3.4f1 install.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
game="$here/../../../kawaii-power-little-adventure"
unity="${QA_UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.3.4f1/Unity.app/Contents/MacOS/Unity}"
training=0
prepare_only=0
while (($#)); do
    case "$1" in
        --training) training=1 ;;
        --prepare-only) prepare_only=1 ;;
        --game) game="$2"; shift ;;
        --unity) unity="$2"; shift ;;
        --navigation-revision) navigation_revision="$2"; shift ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

game_root="$(cd "$game" && pwd)"
framework="$(cd "$here/../.." && pwd)"
sample="$framework/examples/actor-control"
assets="$here/Assets"
build="$here/Build"
game_revision='2d4336881f9de9ed5bf4b8d182378a36ed805452'
cathedral_revision='4d97815fff9509e4c540a30066846d2f2af608fa'
caves_revision='c17f1cbe47d290a03786a6a66cdd084e020fe7ec'
# Last training-branch commit before origin/main was merged in.
navigation_revision="${navigation_revision:-b734bf8d0bbc0db6460dcffdedbb56d3f3569ec5}"
[[ -x "$unity" ]] || { echo "Missing Unity Editor: $unity" >&2; exit 1; }

expand_game_sources() {
    local revision="$1"; shift
    git -C "$game_root" archive "$revision" -- "$@" | tar -xf - -C "$here" \
        || { echo "Could not read game sources at $revision." >&2; exit 1; }
}

# Read pinned game sources without switching or modifying the game's checkout.
mkdir -p "$build" "$assets/BuildSupport/Editor" "$assets/Settings"
cp -R "$sample/ProjectSettings" "$here/"
expand_game_sources "$game_revision" \
    'Assets/PCGDungeon' 'Assets/PCGDungeon.meta' 'Assets/Settings' \
    'ProjectSettings/TagManager.asset' 'ProjectSettings/TimeManager.asset' 'ProjectSettings/DynamicsManager.asset' \
    'ProjectSettings/GraphicsSettings.asset' 'ProjectSettings/QualitySettings.asset'
expand_game_sources "$cathedral_revision" \
    'Assets/PCGDungeon/Prefabs/Structure/Cathedral*' \
    'Assets/PCGDungeon/Scripts/Data/CathedralSettings.cs*' \
    'Assets/PCGDungeon/Scripts/Data/GenerationSettings.cs' \
    'Assets/PCGDungeon/Scripts/Generation/Cathedral*.cs*' \
    'Assets/PCGDungeon/Scripts/Generation/*Predungeon*.cs*' \
    'Assets/PCGDungeon/Scripts/Generation/RoomsAndCorridorsGenerator.cs*' \
    'Assets/PCGDungeon/Scripts/Generation/Generator.cs' \
    'Assets/PCGDungeon/Scripts/Generation/PcgGenerationParameters.cs' \
    'Assets/PCGDungeon/Scripts/Generation/Room.cs' \
    'Assets/PCGDungeon/Settings/Cathedral Settings.asset*' \
    'Assets/PCGDungeon/Settings/Settings.asset'
expand_game_sources "$caves_revision" \
    'Assets/PCGDungeon/Materials/Caves*' \
    'Assets/PCGDungeon/Scripts/Gameplay/CaveVisuals.cs*' \
    'Assets/PCGDungeon/Scripts/Generation/CaveLayout.cs*' \
    'Assets/PCGDungeon/Scripts/Generation/Generator.Caves.cs*' \
    'Assets/PCGDungeon/Settings/CavesSettings.asset*'
# Combine the two generation entry points in the example's imported game sources.
example_path='examples/dungeon-navigation'
git -C "$framework" apply --no-index --ignore-space-change "--directory=$example_path" -- "$example_path/fixtures/caves-generation.patch" \
    || { echo 'Could not integrate the pinned Caves generator.' >&2; exit 1; }
# bsdtar (macOS) reads zip archives.
tar -xf "$here/fixtures/qa85-navigation-sources.zip" -C "$here" \
    || { echo 'Could not unpack the historical navigation sources.' >&2; exit 1; }
# Pinned rather than copied from the checkout: after main's shield-blocking merge, the
# current QaPlayerController needs gameplay types the pinned game sources lack.
navigation='Assets/PCGDungeon/Scripts/QA'
expand_game_sources "$navigation_revision" \
    "$navigation/ModelSensorGrid.cs" "$navigation/ModelSensorPackage.cs" "$navigation/QaNavigator4.cs" \
    "$navigation/QaWaypointMapSearch.cs" "$navigation/QaWaypointClearance.cs" "$navigation/QaPlayerController.cs"
cp -f "$sample"/Assets/Settings/AppUISettings.asset* "$assets/Settings/"
cp -f "$sample"/Assets/Editor/CpuSampleShaders.cs* "$assets/BuildSupport/Editor/"
((prepare_only)) && exit 0

method='BuildDungeonTrials.Build'
log="$build/unity-build.log"
if ((training)); then
    method='BuildDungeonTrials.BuildTraining'
    log="$build/unity-training-build.log"
fi
# Needs the Editor's "Linux Build Support (Mono)" module.
"$unity" -batchmode -nographics -quit -projectPath "$here" -buildTarget Linux64 -executeMethod "$method" -logFile "$log" \
    || { echo "Unity build failed ($?). See $log" >&2; exit 1; }

# The Player is x86_64, so Apple Silicon builds and runs it as an amd64 image.
if ((training)); then
    rl="$(cd "$framework/.." && pwd)/unity-reinforcement-learning/PythonEnv"
    docker build --platform linux/amd64 -f "$here/Dockerfile.training" --build-context "unity-rl=$rl" -t qa-cathedral-training:local "$framework"
else
    docker build --platform linux/amd64 -f "$here/Dockerfile" -t qa-dungeon-trials:local "$framework"
fi
