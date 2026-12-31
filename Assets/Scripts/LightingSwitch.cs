using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Quick switches for the mall's lighting, to compare looks or win back performance while playing: the baked
/// light, sun shadows, post-processing. Put one in the game scene (Tools > Mall Sim > Lighting > Lighting
/// Switch makes or selects it) and tick or untick the boxes in play mode: changes apply straight away.
/// Everything is on when the scene starts with its boxes ticked.
/// </summary>
public class LightingSwitch : MonoBehaviour
{
    [Tooltip("The baked lighting (bounce light and soft shading from the bake). Off: as if never baked.")]
    public bool bakedLighting = true;
    [Tooltip("The sun casts shadows (the skylights' patterns).")]
    public bool sunShadows = true;
    [Tooltip("Post-processing (color, bloom, vignette): every Volume in the scene.")]
    public bool postProcessing = true;

    private LightmapData[] baked; // the lightmaps, kept while they're switched off
    private bool first = true, wasBaked, wasSun, wasPost;

    private void Start() => Apply();
    private void Update() => Apply();

    private void OnDisable()
    {
        if (baked != null && (LightmapSettings.lightmaps == null || LightmapSettings.lightmaps.Length == 0))
            LightmapSettings.lightmaps = baked; // (put back)
    }

    public void Apply()
    {
        if (!first && bakedLighting == wasBaked && sunShadows == wasSun && postProcessing == wasPost) return;

        if (first || bakedLighting != wasBaked)
        {
            if (!bakedLighting)
            {
                if (LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0) baked = LightmapSettings.lightmaps;
                LightmapSettings.lightmaps = new LightmapData[0];
            }
            else if (baked != null) LightmapSettings.lightmaps = baked;
        }
        if (first || sunShadows != wasSun)
            foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                if (l.type == LightType.Directional) l.shadows = sunShadows ? LightShadows.Soft : LightShadows.None;
        if (first || postProcessing != wasPost)
            foreach (var v in FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                v.enabled = postProcessing;

        first = false;
        wasBaked = bakedLighting;
        wasSun = sunShadows;
        wasPost = postProcessing;
    }
}
