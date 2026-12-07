#!/usr/bin/env bash
# macOS/Linux counterpart of prepare.ps1: creates the Catacombs Unity project at $1 from game revision $2.
set -euo pipefail

project="${1:?usage: prepare.sh PROJECT REVISION}"
revision="${2:?usage: prepare.sh PROJECT REVISION}"
here="$(cd "$(dirname "$0")" && pwd)"
example="$(cd "$here/../.." && pwd)"
framework="$(cd "$example/../.." && pwd)"
game="$(cd "$framework/../kawaii-power-little-adventure" && pwd)"
rl="$(cd "$framework/../unity-reinforcement-learning" && pwd)"
mkdir -p "$project" "$project/Assets/Trials" "$project/Assets/Scenes" "$project/Assets/Editor" "$project/Assets/BuildSupport" "$project/Packages"
git -C "$game" archive "$revision" -- Assets/PCGDungeon Assets/PCGDungeon.meta 'Assets/Rust Key' 'Assets/Rust Key.meta' Assets/Settings Assets/DemoModels Assets/DemoModels.meta \
    | tar -xf - -C "$project" || { echo 'Could not archive Catacombs sources' >&2; exit 1; }
cp -R "$example/ProjectSettings" "$project/"
cp "$example"/Assets/Trials/DungeonNavigationTrace.cs* "$example"/Assets/Trials/CathedralDoorways.cs* "$project/Assets/Trials/"
python3 - "$example/Packages/manifest.json" "$project/Packages/manifest.json" "$framework/Unity" "$rl" <<'EOF'
import json, sys
source, target, framework, rl = sys.argv[1:]
manifest = json.load(open(source, encoding="utf-8"))
manifest["dependencies"]["com.kcccr.qa-framework"] = "file:" + framework
manifest["dependencies"]["com.kcccr.unity-reinforcement-learning"] = "file:" + rl
open(target, "w", encoding="utf-8").write(json.dumps(manifest, indent=2))
EOF
# build.sh re-prepares a project whose sources came from another revision.
printf '%s' "$revision" > "$project/game-revision.txt"
