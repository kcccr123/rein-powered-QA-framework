param([Parameter(Mandatory = $true)][string] $Project, [Parameter(Mandatory = $true)][string] $Revision)
$ErrorActionPreference = 'Stop'
$example = (Resolve-Path "$PSScriptRoot/../..").Path
$framework = (Resolve-Path "$example/../..").Path
$game = (Resolve-Path "$framework/../kawaii-power-little-adventure").Path
$rl = (Resolve-Path "$framework/../unity-reinforcement-learning").Path
New-Item -ItemType Directory -Force -Path $project, "$project/Assets/Trials", "$project/Assets/Scenes", "$project/Assets/Editor", "$project/Assets/BuildSupport", "$project/Packages" | Out-Null
$archive = Join-Path $project 'catacombs-source.tar'
git -C $game -c "safe.directory=$($game.Replace('\','/'))" archive "--output=$archive" $Revision -- Assets/PCGDungeon Assets/PCGDungeon.meta 'Assets/Rust Key' 'Assets/Rust Key.meta' Assets/Settings Assets/DemoModels Assets/DemoModels.meta
if ($LASTEXITCODE -ne 0) { throw 'Could not archive Catacombs sources' }
tar.exe -xf $archive -C $project
if ($LASTEXITCODE -ne 0) { throw 'Could not expand Catacombs sources' }
Remove-Item -LiteralPath $archive
Copy-Item -LiteralPath "$example/ProjectSettings" -Destination $project -Force -Recurse
Copy-Item -Path "$example/Assets/Trials/DungeonNavigationTrace.cs*", "$example/Assets/Trials/CathedralDoorways.cs*" -Destination "$project/Assets/Trials"
$manifest = Get-Content -Raw "$example/Packages/manifest.json" | ConvertFrom-Json
$manifest.dependencies.'com.kcccr.qa-framework' = 'file:' + (Join-Path $framework 'Unity').Replace('\','/')
$manifest.dependencies.'com.kcccr.unity-reinforcement-learning' = 'file:' + $rl.Replace('\','/')
[IO.File]::WriteAllText("$project/Packages/manifest.json", ($manifest | ConvertTo-Json -Depth 10))
# build.ps1 re-prepares a project whose sources came from another revision.
[IO.File]::WriteAllText("$project/game-revision.txt", $Revision)
