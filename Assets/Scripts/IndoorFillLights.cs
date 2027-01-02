using UnityEngine;

/// <summary>
/// The soft ceiling light inside every store and loading dock: one baked rectangle light per area box, facing
/// down from the ceiling. They only count in the bake (no cost in game) and light stores the way the
/// skylights light the mall. Made by Tools > Mall Sim > Lighting > Add Indoor Fill Lights. Change Strength or
/// Color here (all of them follow), then bake. Untick this object and bake to go without them.
/// </summary>
[ExecuteAlways]
public class IndoorFillLights : MonoBehaviour
{
    [Tooltip("How bright the fill is in stores and docks (after a bake).")]
    [Min(0f)] public float strength = 3f;
    public Color color = new Color(1f, 0.96f, 0.9f);

    private void OnValidate() => Apply();

    public void Apply()
    {
        foreach (var l in GetComponentsInChildren<Light>(true))
        {
            l.intensity = strength;
            l.color = color;
        }
    }
}
