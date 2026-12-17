using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BuildCatacombs
{
    // -qaLevel Catacombs (default), Cathedral, Hell or Caves: the level the settings generate and the scene built.
    private static DungeonType Level()
    {
        string[] args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-qaLevel");
        if (index < 0 || index + 1 >= args.Length) return DungeonType.Catacombs;
        DungeonType level = (DungeonType)Enum.Parse(typeof(DungeonType), args[index + 1]);
        if (level != DungeonType.Catacombs && level != DungeonType.Cathedral && level != DungeonType.Hell && level != DungeonType.Caves)
            throw new ArgumentException("-qaLevel must be Catacombs, Cathedral, Hell or Caves");
        return level;
    }

    public static void Build()
    {
        DungeonType levelType = Level();
        string scene = $"Assets/Scenes/{levelType}.unity";
        // Hell and the Caves have their own settings assets (prefabs, monsters, level settings); the others share
        // Settings.asset.
        string settingsPath = levelType == DungeonType.Hell ? "Assets/PCGDungeon/Settings/HellGenerationSettings.asset"
            : levelType == DungeonType.Caves ? "Assets/PCGDungeon/Settings/CavesSettings.asset"
            : "Assets/PCGDungeon/Settings/Settings.asset";
        var settings = AssetDatabase.LoadAssetAtPath<GenerationSettings>(settingsPath);
        settings.generation.dungeonType = levelType;
        EditorUtility.SetDirty(settings);
        var level = settings.generation;
        foreach (var prefab in level.walls.Concat(level.outerCorners).Concat(level.innerCorners)
                     .Concat(level.uCorners).Concat(level.squareCorners).Select(item => item.gameObject)
                     .Where(prefab => prefab != null && prefab.GetComponent<ModelSensorTarget>() == null).Distinct())
        {
            string path = AssetDatabase.GetAssetPath(prefab);
            using var contents = new PrefabUtility.EditPrefabContentsScope(path);
            contents.prefabContentsRoot.AddComponent<ModelSensorTarget>().HitId = QaObjectType.Wall;
        }
        AssetDatabase.SaveAssets();

        var appUi = AssetDatabase.LoadAssetAtPath<Unity.AppUI.Core.AppUISettings>("Assets/Settings/AppUISettings.asset");
        EditorBuildSettings.AddConfigObject("com.unity.dt.app-ui", appUi, true);
        string[] scenes = { "Assets/Scenes/Bootstrap.unity", scene };
        EditorBuildSettings.scenes = Array.ConvertAll(scenes, path => new EditorBuildSettingsScene(path, true));
        EditorSceneManager.OpenScene(scene);
        if (UnityEngine.Object.FindFirstObjectByType<CatacombsTrial>() == null)
            throw new InvalidOperationException($"The {levelType} scene has no QA adapter.");
        var generator = UnityEngine.Object.FindFirstObjectByType<Generator>();
        // Reload: tagging the wall prefabs above re-imports assets the settings reference (the first Hell
        // build tags Hell's walls), which can leave the instance loaded earlier stale, and a stale reference
        // is saved into the scene as null.
        settings = AssetDatabase.LoadAssetAtPath<GenerationSettings>(settingsPath);
        var generatorProperties = new SerializedObject(generator);
        generatorProperties.FindProperty("generationSettings").objectReferenceValue = settings;
        generatorProperties.ApplyModifiedPropertiesWithoutUndo();
        if (generator.GenerationSettings == null || generator.GenerationSettings.generation.dungeonType != levelType)
            throw new InvalidOperationException($"The {levelType} scene's generator did not take {settingsPath}.");
        EditorSceneManager.SaveScene(generator.gameObject.scene);
        PlayerSettings.productName = $"{levelType} QA Trial";
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
        bool windows = EditorUserBuildSettings.activeBuildTarget == BuildTarget.StandaloneWindows64;
        var build = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = windows ? $"Build/Windows/{levelType}Trials.exe" : "Build/Linux/CatacombsTrials.x86_64",
            target = windows ? BuildTarget.StandaloneWindows64 : BuildTarget.StandaloneLinux64,
            options = BuildOptions.None,
            extraScriptingDefines = new[] { "APP_UI_EDITOR_ONLY" }
        });
        if (build.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException($"{levelType} build failed: " + build.summary.result);
    }
}
