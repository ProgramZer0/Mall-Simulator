using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Tools > Mall Sim > Lighting > Quick Bake: a fast, rough bake (low resolution, few samples, no AO) to check
/// how the light falls after a change. The scene's settings are put back after, so a normal Generate Lighting
/// (or Full Bake) still makes the final quality.
/// </summary>
public static class QuickBake
{
    private struct Saved { public float res; public int indirect, direct, env, bounces; public bool ao; }
    private static Saved? saved;

    [MenuItem("Tools/Mall Sim/Lighting/Quick Bake (rough, fast)")]
    private static void Quick()
    {
        if (!Ready(out var ls)) return;
        saved = new Saved
        {
            res = ls.lightmapResolution, indirect = ls.indirectSampleCount, direct = ls.directSampleCount,
            env = ls.environmentSampleCount, bounces = ls.maxBounces, ao = ls.ao,
        };
        ls.lightmapResolution = 2f;
        ls.indirectSampleCount = 32;
        ls.directSampleCount = 8;
        ls.environmentSampleCount = 32;
        ls.maxBounces = 1;
        ls.ao = false;
        Lightmapping.bakeCompleted += PutBack;
        if (!Lightmapping.BakeAsync()) PutBack();
    }

    [MenuItem("Tools/Mall Sim/Lighting/Full Bake (final)")]
    private static void Full()
    {
        if (!Ready(out _)) return;
        Lightmapping.BakeAsync();
    }

    private const string SettingsPath = "Assets/Scenes/Main/MallLighting.lighting";

    /// <summary>
    /// The scene had no Lighting Settings asset, so bakes used Unity's defaults (40 texels/m, 1024 maps: 52
    /// lightmaps, 8 minutes) instead of the mall's. This makes the asset with the mall's settings and gives it
    /// to the open scene (saved with it). Runs by itself before a Quick or Full bake.
    /// </summary>
    [MenuItem("Tools/Mall Sim/Lighting/Use Mall Lighting Settings")]
    private static void UseMallSettings()
    {
        var ls = AssetDatabase.LoadAssetAtPath<LightingSettings>(SettingsPath);
        if (ls == null)
        {
            ls = new LightingSettings { name = "MallLighting" };
            AssetDatabase.CreateAsset(ls, SettingsPath);
        }
        // The mall's settings, put on every time this menu is used (tune them here, or in the Lighting window after).
        ls.bakedGI = true;
        ls.realtimeGI = false;
        ls.mixedBakeMode = MixedLightingMode.Shadowmask;
        ls.lightmapper = LightingSettings.Lightmapper.ProgressiveGPU;
        ls.lightmapResolution = 12f;          // sharper baked shadows (6 was soft)
        ls.lightmapMaxSize = 2048;
        ls.lightmapPadding = 2;
        ls.ao = true;
        ls.aoMaxDistance = 1.5f;
        ls.directionalityMode = LightmapsMode.NonDirectional; // (half the lightmap files; flat low-poly doesn't need it)
        ls.directSampleCount = 64;
        ls.indirectSampleCount = 256;
        ls.environmentSampleCount = 256;
        ls.maxBounces = 3;                    // light reaches further into stores
        ls.indirectScale = 2f;                // brighter bounce: lighter shade in stores
        ls.albedoBoost = 1.25f;
        ls.filteringMode = LightingSettings.FilterMode.Advanced;
        ls.denoiserTypeDirect = LightingSettings.DenoiserType.None; // no blur on direct light and shadows: crisp edges
        ls.filterTypeDirect = LightingSettings.FilterType.None;
        ls.lightmapCompression = LightmapCompression.NormalQuality;
        EditorUtility.SetDirty(ls);
        AssetDatabase.SaveAssets();
        if (!Lightmapping.TryGetLightingSettings(out var now) || now != ls)
        {
            Lightmapping.lightingSettings = ls;
            var scene = EditorSceneManager.GetActiveScene();
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            Debug.Log("Mall lighting settings in use: " + SettingsPath + " (6 texels/m, 2048 maps, AO). Change them in the Lighting window.");
        }
        Selection.activeObject = ls;
    }

    private static bool Ready(out LightingSettings ls)
    {
        ls = null;
        if (Lightmapping.isRunning) { Debug.LogWarning("A bake is already running."); return false; }
        // Wall panels' meshes with lightmap UVs (older saved ones have none).
        foreach (var panel in Object.FindObjectsByType<StoreWallPanel>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            panel.RebuildTiledMesh();
        if (!Lightmapping.TryGetLightingSettings(out ls) || ls == null || AssetDatabase.GetAssetPath(ls) == "")
        {
            UseMallSettings();
            Lightmapping.TryGetLightingSettings(out ls);
        }
        return ls != null;
    }

    private static void PutBack()
    {
        Lightmapping.bakeCompleted -= PutBack;
        if (saved == null || !Lightmapping.TryGetLightingSettings(out var ls) || ls == null) return;
        var s = saved.Value;
        ls.lightmapResolution = s.res;
        ls.indirectSampleCount = s.indirect;
        ls.directSampleCount = s.direct;
        ls.environmentSampleCount = s.env;
        ls.maxBounces = s.bounces;
        ls.ao = s.ao;
        saved = null;
        Debug.Log("Quick bake done (rough). Full Bake or Generate Lighting for the final lightmaps.");
    }
}
