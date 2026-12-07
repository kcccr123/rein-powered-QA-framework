#!/usr/bin/env bash
# macOS/Linux counterpart of build.ps1: builds the Catacombs trial Player and image.
#   ./build.sh [IMAGE]   (Editor from $QA_UNITY_EDITOR, else Unity Hub's 6000.3.4f1)
set -euo pipefail

image="${1:-qa-catacombs-key-search-local:local}"
here="$(cd "$(dirname "$0")" && pwd)"
example="$(cd "$here/../.." && pwd)"
game="$(cd "$example/../../../kawaii-power-little-adventure" && pwd)"
unity="${QA_UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.3.4f1/Unity.app/Contents/MacOS/Unity}"
[[ -x "$unity" ]] || { echo "Missing Unity Editor: $unity" >&2; exit 1; }
# Game sources for the Player: PCG candidate decoding and chest loot counts need this revision or later.
revision=407f75fe93c86bfcb56226bb59b6556143250843
build_root="$example/runs/catacombs-build"
# No drive mapping is needed here: macOS has no 260-character path limit.
project="$build_root/UnityProject"
mkdir -p "$build_root"

if [[ ! -f "$example/ProjectSettings/ProjectVersion.txt" || ! -f "$example/Assets/PCGDungeon/Scripts/QA/ModelSensorSnapshot.cs" ]]; then
    "$example/build.sh" --prepare-only
fi
if [[ ! -f "$project/Packages/manifest.json" || "$(cat "$project/game-revision.txt" 2>/dev/null)" != "$revision" ]]; then
    "$here/prepare.sh" "$project" "$revision"
fi

assets="$project/Assets"
qa="$assets/PCGDungeon/Scripts/QA"
cp "$here/CatacombsTrial.cs" "$assets/Trials/"
cp "$example/Assets/Trials/CathedralTrial.cs.meta" "$assets/Trials/CatacombsTrial.cs.meta"
cp "$here/BuildCatacombs.cs" "$assets/Editor/"
cp "$example/Assets/Trials/DungeonNavigationTrial.cs" "$assets/Trials/"
for file in ModelSensorGrid ModelSensorPackage ModelSensorSnapshot ModelSensorTarget QaDiscoveryMemory QaMapNavigation QaWaypointMapSearch QaWaypointClearance IQaNavigator QaSemanticTarget QaNavigationCoordinator; do
    cp "$example/Assets/PCGDungeon/Scripts/QA/$file".cs* "$qa/"
done
cp "$game"/Assets/PCGDungeon/Scripts/QA/QaNavigator4.cs* "$qa/"
for file in QaWaypointPolicyMapping QaLocalMovementPolicyMapping; do
    cp "$example/Assets/PCGDungeon/Scripts/Policy/$file".cs* "$assets/PCGDungeon/Scripts/Policy/"
done
# Start from the pinned gameplay controller before applying the trial's adapter changes.
git -C "$game" archive "$revision" -- Assets/PCGDungeon/Scripts/QA/QaPlayerController.cs | tar -xf - -C "$project" \
    || { echo 'Could not restore the Catacombs player controller' >&2; exit 1; }
mkdir -p "$assets/BuildSupport"
cp -R "$example"/Assets/BuildSupport/* "$assets/BuildSupport/"
cp -f "$example"/Assets/Settings/AppUISettings.asset* "$assets/Settings/"
cp -f "$example"/Assets/Scenes/Bootstrap.unity* "$assets/Scenes/"
cp "$example/Assets/Scenes/Cathedral.unity" "$assets/Scenes/Catacombs.unity"

# Same source edits as build.ps1; each is skipped when already applied.
python3 - "$assets" "$qa" <<'EOF'
import re, sys
assets, qa = sys.argv[1:]

def edit(path, original, replacement):
    source = open(path, encoding="utf-8").read()
    if replacement in source:
        return
    if original not in source:
        sys.exit(f"Could not find expected source in {path}")
    open(path, "w", encoding="utf-8").write(source.replace(original, replacement))

edit(f"{assets}/Scenes/Catacombs.unity", "Cathedral", "Catacombs")
controller = f"{qa}/QaPlayerController.cs"
# The pinned revision already has the Wall/LevelEnd schema and HitId constructor; only key reach differs.
edit(controller, "        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <=",
     "        if (hit is MeshCollider mesh && !mesh.convex) return System.Array.IndexOf(Physics.OverlapSphere(transform.position, interactRange), hit) >= 0 && CollectLoot(hit); // key meshes are non-convex\n"
     "        return hit != null && (hit.ClosestPoint(transform.position) - transform.position).sqrMagnitude <=")
edit(controller, "private const float StepDurationSeconds", "public const float StepDurationSeconds")
edit(controller, "    public QaEpisodeMetrics Metrics => metrics;", """    public QaEpisodeMetrics Metrics => metrics;
    public event Action<QaLootPickup> ItemCollected;""")
source = open(controller, encoding="utf-8").read()
if "ItemCollected?.Invoke(loot);" not in source:
    source = re.sub(r"(?m)^([ ]*)UseItem\(loot\.Item\);", r"\1UseItem(loot.Item);\n\1ItemCollected?.Invoke(loot);", source)
    open(controller, "w", encoding="utf-8").write(source)
edit(f"{qa}/ModelSensorPackage.cs", "            Vector3 destination = collider.ClosestPoint(origin);", """            // Catacombs keys use non-convex meshes, whose nearest point Unity does not support.
            Vector3 destination;
            if (collider is MeshCollider mesh && !mesh.convex)
                destination = collider.bounds.ClosestPoint(origin);
            else
                destination = collider.ClosestPoint(origin);""")
edit(f"{assets}/Trials/DungeonNavigationTrial.cs", "        public int cave_walkable_tiles;", """        public int exit_keys_collected, exit_keys_required, exit_keys_placed, keys_seen, key_goals_assigned, key_goals_deferred, all_keys_step;
        public bool gate_anchor_used;
        public string candidate_id;
        public float[] candidate_action;
        public CatacombsParameters catacombs;
        public bool generation_failed;
        public int loot_spawned, chests_spawned, chests_opened, treasure_collected;
        public int enemies_spawned, enemy_attacks_started;
        public float enemy_engaged_seconds;""")
EOF

log="$build_root/unity-build.log"
# Needs the Editor's "Linux Build Support (Mono)" module.
"$unity" -batchmode -nographics -quit -projectPath "$project" -buildTarget Linux64 -executeMethod BuildCatacombs.Build -logFile "$log" \
    || { echo "Unity build failed ($?). See $log" >&2; exit 1; }

# The Player is x86_64, so Apple Silicon builds and runs it as an amd64 image.
docker build --platform linux/amd64 --file "$here/Dockerfile" --tag "$image" "$project/Build/Linux"
