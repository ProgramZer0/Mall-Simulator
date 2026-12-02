#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tools > Mall Sim > Stores > Make Wall Panels: finds each store's own walls and covers each straight run with a
/// thin paintable StoreWallPanel, instead of making a box per wall by hand.
///
/// How: along every side of the store's floor boxes (base areas and segments), every 20 cm at chest height, a
/// ray goes out from just inside the store. Hits on a wall facing back in are grouped into straight runs (same
/// wall, same distance, same angle, no gap; shelves and items in front are looked past); each run of at least 40 cm becomes a panel 1 cm thick just in front
/// of the wall, from the floor up to the ceiling above it, wearing the material of the wall it covers (so nothing
/// looks different until it's painted). Skipped: doorways and openings (nothing hit), the storefront, doors,
/// items, built walls, anything networked, and sides inside another of the store's boxes, except a segment's
/// false wall, whose panel goes when that segment is bought.
///
/// Run it again whenever the room changes: it removes the panels it made before (untick Generated on a panel to
/// keep it). Undo works. Only the outside walls are found; a wall standing inside the room needs a panel by hand.
/// </summary>
public static class StoreWallPanelMaker
{
    private const float Step = 0.2f, Inset = 0.6f, Reach = 1.2f, ChestHeight = 1.2f, MinRun = 0.4f, Thickness = 0.01f;

    [MenuItem("Tools/Mall Sim/Stores/Make Wall Panels (Selected Stores)")]
    private static void Selected()
    {
        var plots = Selection.gameObjects.Select(g => g.GetComponentInParent<StorePlot>()).Where(p => p != null).Distinct().ToList();
        if (plots.Count == 0) { EditorUtility.DisplayDialog("Make Wall Panels", "Select one or more stores (StorePlot) first.", "OK"); return; }
        Run(plots);
    }

    [MenuItem("Tools/Mall Sim/Stores/Make Wall Panels (All Stores)")]
    private static void All() => Run(Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None).ToList());

    private static void Run(List<StorePlot> plots)
    {
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();
        int total = 0;
        foreach (var plot in plots) total += Make(plot);
        Undo.CollapseUndoOperations(group);
        Debug.Log($"[WallPanels] Made {total} panel(s) in {plots.Count} store(s).");
    }

    private struct Sample
    {
        public int side;
        public float t;          // along the side (m)
        public float dist;       // from the side line out to the wall
        public Vector3 normal;
        public Collider collider;
        public GameObject falseWall;
    }

    private static int Make(StorePlot plot)
    {
        var so = new SerializedObject(plot);
        var panelsProp = so.FindProperty("wallPanels");

        // Out with the panels made last time (so the rays don't hit them).
        var keep = new List<StoreWallPanel>();
        for (int i = 0; i < panelsProp.arraySize; i++)
        {
            var p = panelsProp.GetArrayElementAtIndex(i).objectReferenceValue as StoreWallPanel;
            if (p == null) continue;
            if (p.generated) Undo.DestroyObjectImmediate(p.gameObject);
            else keep.Add(p);
        }
        Physics.SyncTransforms();

        // The store's boxes, and which segment's false walls each belongs to.
        var boxes = new List<(BoxCollider box, GameObject[] falseWalls)>();
        foreach (var b in Objects<BoxCollider>(so.FindProperty("baseAreas"))) boxes.Add((b, null));
        var segs = so.FindProperty("segments");
        var allFalse = new List<GameObject>();
        for (int i = 0; i < segs.arraySize; i++)
        {
            var seg = segs.GetArrayElementAtIndex(i);
            var fw = Objects<GameObject>(seg.FindPropertyRelative("falseWalls")).ToArray();
            allFalse.AddRange(fw);
            foreach (var b in Objects<BoxCollider>(seg.FindPropertyRelative("areas"))) boxes.Add((b, fw));
            var old = seg.FindPropertyRelative("area").objectReferenceValue as BoxCollider;
            if (old != null) boxes.Add((old, fw));
        }
        var areaColliders = new HashSet<Collider>(Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .SelectMany(AreasOf));
        var storefront = new HashSet<CuttableWall>(Objects<CuttableWall>(so.FindProperty("storefrontWalls")));
        // The panels wear the store's front wall material (so the inside matches the front); none: the wall behind.
        var front = storefront.FirstOrDefault(w => w != null && w.GetComponent<Renderer>() is Renderer fr && fr.sharedMaterial != null);
        Material frontMaterial = front != null ? front.GetComponent<Renderer>().sharedMaterial : null;
        float textureMeters = front != null ? front.TextureMeters : 1f;

        Transform holder = plot.transform.Find("Wall Panels");
        if (holder == null)
        {
            holder = new GameObject("Wall Panels").transform;
            Undo.RegisterCreatedObjectUndo(holder.gameObject, "Make Wall Panels");
            holder.SetParent(plot.transform, false);
        }
        int wallsLayer = LayerMask.NameToLayer("walls");
        if (wallsLayer < 0) wallsLayer = LayerMask.NameToLayer("Wall");
        float floorY = plot.FloorHeight, maxHeight = plot.FullWallHeight;

        var made = new List<StoreWallPanel>();
        var misses = new Dictionary<string, int>(); // why rays found no wall (for the log)
        foreach (var (box, falseWalls) in boxes)
        {
            if (box == null) continue;
            var bt = box.transform;
            Vector3 c = box.center, h = box.size * 0.5f;
            // The four sides in the box's own frame: (start corner, end corner, outward normal), at floor level.
            var sides = new[]
            {
                (new Vector3(c.x - h.x, c.y - h.y, c.z + h.z), new Vector3(c.x + h.x, c.y - h.y, c.z + h.z), Vector3.forward),
                (new Vector3(c.x + h.x, c.y - h.y, c.z + h.z), new Vector3(c.x + h.x, c.y - h.y, c.z - h.z), Vector3.right),
                (new Vector3(c.x + h.x, c.y - h.y, c.z - h.z), new Vector3(c.x - h.x, c.y - h.y, c.z - h.z), Vector3.back),
                (new Vector3(c.x - h.x, c.y - h.y, c.z - h.z), new Vector3(c.x - h.x, c.y - h.y, c.z + h.z), Vector3.left),
            };
            for (int s = 0; s < 4; s++)
            {
                var (la, lb, ln) = sides[s];
                Vector3 a = bt.TransformPoint(la), b = bt.TransformPoint(lb);
                a.y = b.y = floorY + ChestHeight;
                Vector3 outward = bt.TransformDirection(ln);
                outward.y = 0f;
                outward.Normalize();
                Vector3 along = b - a;
                float len = along.magnitude;
                if (len < MinRun) continue;
                along /= len;

                var samples = new List<Sample>();
                for (float t = Step * 0.5f; t < len; t += Step)
                {
                    Vector3 p = a + along * t;
                    // Inside another of this store's boxes (and not a false wall): an inner side, no wall there.
                    bool inner = boxes.Any(o => o.box != null && o.box != box && Inside(o.box, p + outward * 0.05f));
                    if (!Cast(plot, p - outward * Inset, outward, Inset + Reach, areaColliders, storefront, out RaycastHit hit, out string why))
                    {
                        misses[why] = misses.TryGetValue(why, out int n) ? n + 1 : 1;
                        continue;
                    }
                    GameObject fw = allFalse.FirstOrDefault(w => w != null && hit.collider.transform.IsChildOf(w.transform));
                    if (inner && fw == null) continue;
                    samples.Add(new Sample { side = s, t = t, dist = hit.distance - Inset, normal = hit.normal, collider = hit.collider, falseWall = fw });
                }

                // Straight runs.
                int start = 0;
                for (int i = 1; i <= samples.Count; i++)
                {
                    bool breakHere = i == samples.Count;
                    if (!breakHere)
                    {
                        var x = samples[i - 1]; var y = samples[i];
                        breakHere = y.t - x.t > Step * 1.6f || Mathf.Abs(y.dist - x.dist) > 0.04f ||
                                    Vector3.Angle(x.normal, y.normal) > 8f || x.falseWall != y.falseWall;
                    }
                    if (!breakHere) continue;
                    var run = samples.GetRange(start, i - start);
                    start = i;
                    float t0 = Mathf.Max(0f, run[0].t - Step * 0.5f), t1 = Mathf.Min(len, run[^1].t + Step * 0.5f);
                    if (t1 - t0 < MinRun) continue;
                    float dist = run.Average(r => r.dist);
                    var panel = MakePanel(plot, holder, a, along, outward, t0, t1, dist, floorY, maxHeight, run[run.Count / 2], wallsLayer, frontMaterial, textureMeters);
                    if (panel == null) misses["a run too low under the ceiling"] = misses.TryGetValue("a run too low under the ceiling", out int lo) ? lo + 1 : 1;
                    if (panel != null) made.Add(panel);
                }
            }
        }

        // The store's list: the kept ones, then the new.
        var list = keep.Concat(made).ToList();
        panelsProp.arraySize = list.Count;
        for (int i = 0; i < list.Count; i++) panelsProp.GetArrayElementAtIndex(i).objectReferenceValue = list[i];
        so.ApplyModifiedProperties();
        string missText = misses.Count == 0 ? "" :
            " Rays that found no wall: " + string.Join(", ", misses.OrderByDescending(m => m.Value).Select(m => $"{m.Value} {m.Key}")) + ".";
        if (boxes.Count == 0) missText = " It has no floor boxes (Base Areas / segment Areas) to search from.";
        string msg = $"[WallPanels] {plot.name}: {made.Count} panel(s) made, {keep.Count} kept.{missText}";
        if (made.Count + keep.Count == 0) Debug.LogWarning(msg, plot); else Debug.Log(msg, plot);
        return made.Count;
    }

    private static StoreWallPanel MakePanel(StorePlot plot, Transform holder, Vector3 a, Vector3 along, Vector3 outward,
                                            float t0, float t1, float dist, float floorY, float maxHeight, Sample mid, int layer,
                                            Material material, float textureMeters)
    {
        float length = t1 - t0;
        Vector3 inward = -outward;
        Vector3 wallMid = a + along * ((t0 + t1) * 0.5f) + outward * dist; // on the wall's face, at chest height
        // Up to the ceiling just in front of the wall.
        float height = maxHeight;
        Vector3 upFrom = new(wallMid.x, floorY + 0.3f, wallMid.z);
        upFrom += inward * 0.15f;
        foreach (var hit in Physics.RaycastAll(upFrom, Vector3.up, maxHeight + 1f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
        {
            if (IsThingInStore(hit.collider, plot)) continue;
            height = Mathf.Min(maxHeight, hit.point.y - floorY);
            break;
        }
        if (height < 0.5f) return null;

        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Undo.RegisterCreatedObjectUndo(go, "Make Wall Panels");
        go.name = $"Wall Panel ({length:0.0} m)";
        if (layer >= 0) go.layer = layer;
        go.transform.SetParent(holder, false);
        Vector3 center = new Vector3(wallMid.x, floorY + height * 0.5f, wallMid.z) + inward * (Thickness * 0.5f + 0.003f);
        go.transform.SetPositionAndRotation(center, Quaternion.LookRotation(inward, Vector3.up)); // +Z into the store
        go.transform.localScale = Vector3.one;
        var s = holder.lossyScale;
        go.transform.localScale = new Vector3(length / s.x, height / s.y, Thickness / s.z);
        GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.BatchingStatic | StaticEditorFlags.ContributeGI |
                                                   StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic |
                                                   StaticEditorFlags.ReflectionProbeStatic);

        // The front wall's material, or else looks like the wall it covers.
        Renderer wallRenderer = null;
        if (mid.collider != null)
        {
            wallRenderer = mid.collider.GetComponent<Renderer>();
            if (wallRenderer == null) wallRenderer = mid.collider.GetComponentInParent<Renderer>();
        }
        var r = go.GetComponent<MeshRenderer>();
        if (material != null) r.sharedMaterial = material;
        else if (wallRenderer != null && wallRenderer.sharedMaterial != null) r.sharedMaterial = wallRenderer.sharedMaterial;

        var panel = go.AddComponent<StoreWallPanel>();
        panel.generated = true;
        panel.length = length;
        panel.showWith = mid.falseWall;
        panel.textureMeters = textureMeters;
        panel.RebuildTiledMesh(); // the texture repeats along the panel instead of stretching
        return panel;
    }

    // The first thing out there that's a wall of the room, facing back in. Why not, when there isn't one.
    private static bool Cast(StorePlot plot, Vector3 from, Vector3 dir, float distance, HashSet<Collider> areas,
                             HashSet<CuttableWall> storefront, out RaycastHit wall, out string why)
    {
        wall = default;
        why = "nothing hit within reach (an opening, or the wall's further than 1.2 m out from the floor box)";
        foreach (var hit in Physics.RaycastAll(from, dir, distance, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
        {
            var col = hit.collider;
            if (areas.Contains(col)) continue;
            if (col.GetComponentInParent<StoreWallPanel>() != null) continue;
            var cut = col.GetComponentInParent<CuttableWall>();
            if (cut != null && (storefront.Contains(cut) || cut.IsStorefront)) { why = "the storefront"; return false; }
            if (col.GetComponentInParent<DoorMotion>() != null) { why = "a door"; return false; }
            if (col.GetComponentInParent<BuiltWallPiece>() != null) { why = "a built wall"; return false; }
            if (IsThingInStore(col, plot)) continue; // shelves and things in front of the wall: look past them
            if (Vector3.Dot(hit.normal, dir) > -0.7f) { why = "a surface not facing into the store"; continue; }
            wall = hit;
            return true;
        }
        return false;
    }

    // Shelves, items and other networked things (not the store's own object: walls under the StorePlot are
    // the room, and its NetworkObject used to make every one of them count as "something in front").
    private static bool IsThingInStore(Collider col, StorePlot plot)
    {
        if (col.GetComponentInParent<ItemPickupNet>() != null) return true;
        if (col.attachedRigidbody != null && !col.attachedRigidbody.isKinematic) return true;
        var no = col.GetComponentInParent<NetworkObject>();
        return no != null && no.gameObject != plot.gameObject && no.GetComponent<StorePlot>() == null;
    }

    private static bool Inside(BoxCollider box, Vector3 world)
    {
        Vector3 p = box.transform.InverseTransformPoint(world) - box.center;
        Vector3 h = box.size * 0.5f;
        return Mathf.Abs(p.x) <= h.x && Mathf.Abs(p.z) <= h.z && Mathf.Abs(p.y) <= h.y + 0.5f;
    }

    private static IEnumerable<Collider> AreasOf(StorePlot plot)
    {
        var so = new SerializedObject(plot);
        foreach (var b in Objects<BoxCollider>(so.FindProperty("baseAreas"))) yield return b;
        var segs = so.FindProperty("segments");
        for (int i = 0; i < segs.arraySize; i++)
        {
            foreach (var b in Objects<BoxCollider>(segs.GetArrayElementAtIndex(i).FindPropertyRelative("areas"))) yield return b;
            var old = segs.GetArrayElementAtIndex(i).FindPropertyRelative("area").objectReferenceValue as BoxCollider;
            if (old != null) yield return old;
        }
    }

    private static IEnumerable<T> Objects<T>(SerializedProperty arr) where T : Object
    {
        if (arr == null || !arr.isArray) yield break;
        for (int i = 0; i < arr.arraySize; i++)
            if (arr.GetArrayElementAtIndex(i).objectReferenceValue is T o && o != null) yield return o;
    }
}
#endif
