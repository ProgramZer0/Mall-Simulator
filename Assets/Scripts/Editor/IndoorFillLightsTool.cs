using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class IndoorFillLightsTool
{
    private const string RootName = "Indoor Fill Lights";

    [MenuItem("Tools/Mall Sim/Lighting/Add Indoor Fill Lights (stores and docks)")]
    private static void Add()
    {
        var old = GameObject.Find(RootName);
        var keep = old != null ? old.GetComponent<IndoorFillLights>() : null;
        float strength = keep != null ? keep.strength : 3f;
        Color color = keep != null ? keep.color : new Color(1f, 0.96f, 0.9f);
        if (old != null) Undo.DestroyObjectImmediate(old);

        var root = new GameObject(RootName);
        Undo.RegisterCreatedObjectUndo(root, "Indoor Fill Lights");
        var fill = root.AddComponent<IndoorFillLights>();
        fill.strength = strength;
        fill.color = color;

        int made = 0;
        foreach (var store in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var box in store.AllAreaBoxes) made += Place(root.transform, box, store.name);
        foreach (var dock in Object.FindObjectsByType<LoadingDockZone>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (dock.Areas != null)
                foreach (var box in dock.Areas) if (box != null) made += Place(root.transform, box, dock.DisplayName);

        fill.Apply();
        EditorSceneManager.MarkSceneDirty(root.scene);
        Selection.activeObject = root;
        Debug.Log($"Indoor fill lights: {made}. Set Strength on '{RootName}', then bake.");
    }

    private static readonly RaycastHit[] Hits = new RaycastHit[16];

    private static int Place(Transform root, BoxCollider box, string label)
    {
        Bounds b = WorldBounds(box);
        if (b.size.x < 0.5f || b.size.z < 0.5f) return 0;

        // The ceiling: the lowest thing above the middle of the floor that's part of the building, else the box top.
        float floor = b.min.y, ceiling = b.max.y;
        Vector3 from = new Vector3(b.center.x, floor + 0.5f, b.center.z);
        int n = Physics.RaycastNonAlloc(from, Vector3.up, Hits, b.size.y + 2f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        float first = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var c = Hits[i].collider;
            if (c == box || !c.gameObject.isStatic) continue; // (only the building: not shelves, items, players)
            first = Mathf.Min(first, Hits[i].point.y);
        }
        if (first < float.MaxValue && first > floor + 2f) ceiling = first;

        var go = new GameObject("Fill " + label);
        go.transform.SetParent(root, false);
        go.transform.SetPositionAndRotation(new Vector3(b.center.x, ceiling - 0.15f, b.center.z), Quaternion.Euler(90f, 0f, 0f));
        var l = go.AddComponent<Light>();
        l.type = LightType.Rectangle;
        l.lightmapBakeType = LightmapBakeType.Baked;
        l.areaSize = new Vector2(b.size.x * 0.85f, b.size.z * 0.85f);
        l.range = (ceiling - floor) + 6f;
        l.shadows = LightShadows.Soft;
        return 1;
    }

    private static Bounds WorldBounds(BoxCollider box)
    {
        var t = box.transform;
        Bounds w = default;
        for (int i = 0; i < 8; i++)
        {
            Vector3 c = box.center + Vector3.Scale(box.size * 0.5f,
                new Vector3(i % 2 == 0 ? -1f : 1f, (i / 2) % 2 == 0 ? -1f : 1f, i < 4 ? -1f : 1f));
            Vector3 p = t.TransformPoint(c);
            if (i == 0) w = new Bounds(p, Vector3.zero);
            else w.Encapsulate(p);
        }
        return w;
    }
}
