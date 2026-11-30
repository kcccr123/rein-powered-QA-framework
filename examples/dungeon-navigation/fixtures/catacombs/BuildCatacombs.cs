using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class BuildCatacombs
{
    public static void Build()
    {
        const string scene = "Assets/Scenes/Catacombs.unity";
        var settings = AssetDatabase.LoadAssetAtPath<GenerationSettings>("Assets/PCGDungeon/Settings/Settings.asset");
        settings.generation.dungeonType = DungeonType.Catacombs;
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
            throw new InvalidOperationException("The Catacombs scene has no QA adapter.");
        PlayerSettings.productName = "Catacombs QA Trial";
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
        var build = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = "Build/Linux/CatacombsTrials.x86_64",
            target = BuildTarget.StandaloneLinux64,
            options = BuildOptions.None,
            extraScriptingDefines = new[] { "APP_UI_EDITOR_ONLY" }
        });
        if (build.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Catacombs build failed: " + build.summary.result);
    }
}
