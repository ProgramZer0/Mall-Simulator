using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Tools > Mall Sim > Lighting > Place Light Probes: fills the mall with light probes (what moving things, like
/// players, customers, carts and placed items, take the baked light from). Rays straight down over the whole
/// map, every Spacing meters: on every floor they land on (any level), two probes, one low and one at head
/// height. Into a "Light Probes" object (made if missing; its old probes replaced). Then Generate Lighting.
/// </summary>
public static class LightProbePlacer
{
    private const float Spacing = 4f;          // meters between probe columns
    private const float Low = 0.6f, High = 2.4f; // heights above each floor
    private const int RoofLayer = 11;          // (the roof and skylight frame: not a floor)

    [MenuItem("Tools/Mall Sim/Lighting/Place Light Probes")]
    private static void Place()
    {
        var bounds = MapBounds();
        if (bounds.size == Vector3.zero) { Debug.LogWarning("[Light Probes] No map found (Mall_Mesh)."); return; }
        Physics.SyncTransforms();

        var points = new List<Vector3>();
        var seen = new HashSet<Vector3Int>();
        float top = bounds.max.y + 5f;
        int floors = 0;
        for (float x = bounds.min.x; x <= bounds.max.x; x += Spacing)
            for (float z = bounds.min.z; z <= bounds.max.z; z += Spacing)
            {
                var hits = Physics.RaycastAll(new Vector3(x, top, z), Vector3.down, top - bounds.min.y + 5f, ~0, QueryTriggerInteraction.Ignore);
                foreach (var h in hits)
                {
                    if (h.normal.y < 0.7f || h.collider.gameObject.layer == RoofLayer) continue; // walls, roof
                    if (h.collider.GetComponentInParent<PlayerController3D>() != null) continue;
                    // Room to stand there (not the top of a shelf or a wall): nothing just above it.
                    if (Physics.Raycast(h.point + Vector3.up * 0.05f, Vector3.up, 2f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    floors++;
                    Add(points, seen, h.point + Vector3.up * Low);
                    Add(points, seen, h.point + Vector3.up * High);
                }
            }

        var go = GameObject.Find("Light Probes");
        if (go == null) { go = new GameObject("Light Probes"); Undo.RegisterCreatedObjectUndo(go, "Place Light Probes"); }
        if (!go.TryGetComponent<LightProbeGroup>(out var group)) group = Undo.AddComponent<LightProbeGroup>(go);
        Undo.RecordObject(go.transform, "Place Light Probes");
        go.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        go.transform.localScale = Vector3.one;
        Undo.RecordObject(group, "Place Light Probes");
        group.probePositions = points.ToArray();
        EditorUtility.SetDirty(group);
        EditorSceneManager.MarkSceneDirty(go.scene);
        Selection.activeGameObject = go;
        Debug.Log($"[Light Probes] {points.Count} probes over {floors} floor spots ({Spacing} m apart, at {Low} and {High} m). " +
                  "Now Window > Rendering > Lighting > Generate Lighting.", go);
    }

    [MenuItem("Tools/Mall Sim/Lighting/Lighting Switch (quick on and off)")]
    private static void Switch()
    {
        var sw = Object.FindFirstObjectByType<LightingSwitch>();
        if (sw == null)
        {
            var go = new GameObject("Lighting Switch");
            sw = go.AddComponent<LightingSwitch>();
            Undo.RegisterCreatedObjectUndo(go, "Lighting Switch");
            EditorSceneManager.MarkSceneDirty(go.scene);
        }
        Selection.activeObject = sw.gameObject;
        EditorGUIUtility.PingObject(sw.gameObject);
    }

    private static void Add(List<Vector3> points, HashSet<Vector3Int> seen, Vector3 p)
    {
        var key = Vector3Int.RoundToInt(p * 2f); // (half-meter cells: no doubles)
        if (seen.Add(key)) points.Add(p);
    }

    private static Bounds MapBounds()
    {
        var map = GameObject.Find("Mall_Mesh");
        var b = new Bounds();
        bool any = false;
        if (map == null) return b;
        foreach (var r in map.GetComponentsInChildren<Renderer>())
        {
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        return b;
    }
}
