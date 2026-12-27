using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tools > Mall Sim > Mall Setup: building a mall's stores quickly, and checking the map for mistakes.
///
/// Fit: drop a small BoxCollider anywhere inside a room and Fit grows it out to the room's walls, floor
/// and ceiling (things for sale, other stores' areas, docks, for-sale and renovation walls don't stop it).
/// Put down a store's segment walls (its False Walls) first and each area stops at them, so the base area
/// and every expansion fill their own part. Areas go to the middle of a segment wall (not its face), and a
/// segment's own areas right through its wall, so once the wall's gone with the expansion bought there's no strip
/// of floor between them that isn't the store's.
/// "Fit Store" refits every area box of the selected stores. Fill L Shapes: a room that isn't a rectangle
/// (an L, a side room) gets more boxes until it's covered (found on a 25 cm floor grid; walls stop it).
///
/// Find fills in a store's Storefront Walls (CuttableWalls along its edge) and Floor Renderers.
/// Raise stretches a store's segment walls (False Walls) and Storefront Walls up to the ceiling: the top of the
/// store's own areas less the Ceiling Buffer (so Fit the stores first), or rays up for a store with no areas.
///
/// Prices: sets each store's and segment's price from its floor space, and starter stores' Starting
/// Money from what's left of the starting cash (Keep Price on a store or segment leaves it alone).
///
/// Check: looks over the whole open scene for setup mistakes (stores with no door or open/closed button, overlapping stores,
/// shipment areas outside any dock, docks no store uses, missing managers...) and lists them; click one
/// to select what it's about.
/// </summary>
public class MallSetupWindow : EditorWindow
{
    [MenuItem("Tools/Mall Sim/Mall Setup", priority = 0)]
    private static void Open() => GetWindow<MallSetupWindow>("Mall Setup");

    [MenuItem("Tools/Mall Sim/Check Mall Setup", priority = 1)]
    private static void OpenAndCheck()
    {
        var w = GetWindow<MallSetupWindow>("Mall Setup");
        w.tab = 2;
        w.RunCheck();
    }

    private int tab;
    private Vector2 scroll;

    // Fit settings (kept between sessions).
    private LayerMask wallMask = ~0;
    private float defaultHeight = 3f;
    private float maxReach = 60f;
    private float wallBuffer = 0.1f;
    private float ceilingBuffer = 0.25f;
    private bool fillShape = true;
    private float minFill = 0.5f;
    private float lowCeiling = 1.5f;

    // Price settings (kept between sessions).
    private float pricePerSqFt = 10f;
    private float segmentDiscount = 0.25f;
    private int roundTo = 100;
    private int startCash = 50000;
    private int minStartMoney = 1000;
    private int dockDoorBonus = 500;
    private Vector2 priceScroll;

    private void OnEnable()
    {
        pricePerSqFt = EditorPrefs.GetFloat("MallSetup.PricePerSqFt", 10f);
        segmentDiscount = EditorPrefs.GetFloat("MallSetup.SegmentDiscount", 0.25f);
        roundTo = EditorPrefs.GetInt("MallSetup.RoundTo", 100);
        startCash = EditorPrefs.GetInt("MallSetup.StartCash", 50000);
        minStartMoney = EditorPrefs.GetInt("MallSetup.MinStartMoney", 1000);
        dockDoorBonus = EditorPrefs.GetInt("MallSetup.DockDoorBonus", 500);
        wallMask = EditorPrefs.GetInt("MallSetup.WallMask", ~0);
        defaultHeight = EditorPrefs.GetFloat("MallSetup.DefaultHeight", 3f);
        maxReach = EditorPrefs.GetFloat("MallSetup.MaxReach", 60f);
        wallBuffer = EditorPrefs.GetFloat("MallSetup.WallBuffer", 0.1f);
        ceilingBuffer = EditorPrefs.GetFloat("MallSetup.CeilingBuffer", 0.25f);
        fillShape = EditorPrefs.GetBool("MallSetup.FillShape", true);
        minFill = EditorPrefs.GetFloat("MallSetup.MinFill", 0.5f);
        lowCeiling = EditorPrefs.GetFloat("MallSetup.LowCeiling", 1.5f);
    }

    private void OnGUI()
    {
        tab = GUILayout.Toolbar(tab, new[] { "Fit Stores", "Prices", "Check Mall" });
        EditorGUILayout.Space();
        // Rays hit mesh colliders from behind too while the tools work, so a floor or ceiling whose faces point
        // the wrong way (flipped normals, a mirrored scale in Blender) still stops them. (Logged when it happens.)
        bool backfaces = Physics.queriesHitBackfaces;
        Physics.queriesHitBackfaces = true;
        try
        {
            if (tab == 0) FitGUI(); else if (tab == 1) PricesGUI(); else CheckGUI();
        }
        finally { Physics.queriesHitBackfaces = backfaces; }
    }

    // Why a ray found nothing: everything it passes through, on any layer, and what kept each from counting.
    private void LogWhatsThere(Vector3 from, Vector3 dir, float max, BoxCollider self, HashSet<Collider> ignored, string what)
    {
        var hits = Physics.RaycastAll(from, dir, max, ~0, QueryTriggerInteraction.Collide);
        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
        var sb = new System.Text.StringBuilder($"[Mall Setup] {what}: a ray {(dir.y < 0 ? "down" : "up")} from {from} ({max:0} m) passes ");
        if (hits.Length == 0) sb.Append("nothing at all (no colliders there: is the floor's / ceiling's Mesh Collider missing, or its mesh?)");
        foreach (var h in hits)
        {
            var c = h.collider;
            string why = c == self ? "the box itself"
                       : dir.y > 0.7f && areaPlot.TryGetValue(c, out var owner) && (self == null || !areaPlot.TryGetValue(self, out var mine) || owner != mine)
                           ? $"another store's area ('{owner.name}'): counts as a ceiling going up"
                       : c.isTrigger ? "a trigger" : ignored.Contains(c) ? "ignored (area, dock, item, panel...)"
                       : (wallMask.value & (1 << c.gameObject.layer)) == 0 ? $"its layer '{LayerMask.LayerToName(c.gameObject.layer)}' isn't in Wall Layers"
                       : "counts";
            bool behind = Vector3.Dot(h.normal, dir) > 0f;
            sb.Append($"\n  {h.distance:0.00} m: '{c.name}' ({c.GetType().Name}){(behind ? " FROM BEHIND (its faces point the other way)" : "")}: {why}");
        }
        Debug.LogWarning(sb.ToString(), self);
    }

    /* ========================= PRICES ========================= */

    private const float SqFtPerSqM = 10.7639f;

    private void PricesGUI()
    {
        EditorGUILayout.HelpBox(
            "Prices from floor space (the store's area boxes, seen from above; overlaps count once, and floor that's also another store's doesn't count):\n" +
            "- A store's Price: its base area x the price per square foot.\n" +
            "- Each segment: its area x the price, less the segment discount, plus the dock door bonus if it has a dock door.\n" +
            "- A starter store's Starting Money: the starting cash less its Price (never below the minimum), so " +
            "a bigger starter store means less cash.\n" +
            "Everything's rounded. Tick Keep Price on a store or segment to leave a price you've set by hand.", MessageType.Info);

        EditorGUI.BeginChangeCheck();
        pricePerSqFt = Mathf.Max(0f, EditorGUILayout.FloatField(new GUIContent("Price per sq ft ($)"), pricePerSqFt));
        segmentDiscount = EditorGUILayout.Slider(new GUIContent("Segment discount", "Off segments' price (0.25 = 25% off)."), segmentDiscount, 0f, 0.95f);
        roundTo = Mathf.Max(1, EditorGUILayout.IntField(new GUIContent("Round to ($)", "Prices are rounded to the nearest of this."), roundTo));
        startCash = Mathf.Max(0, EditorGUILayout.IntField(new GUIContent("Starting cash ($)",
            "What each team would have before paying for its starter store."), startCash));
        minStartMoney = Mathf.Max(0, EditorGUILayout.IntField(new GUIContent("Min starting money ($)",
            "A starter store never leaves its team with less than this."), minStartMoney));
        dockDoorBonus = Mathf.Max(0, EditorGUILayout.IntField(new GUIContent("Dock door bonus ($)",
            "Added to a segment's price when it has a dock door: a DoorNet whose Owner Store is the store and whose " +
            "Owner Segment is that segment."), dockDoorBonus));
        if (EditorGUI.EndChangeCheck())
        {
            EditorPrefs.SetInt("MallSetup.DockDoorBonus", dockDoorBonus);
            EditorPrefs.SetFloat("MallSetup.PricePerSqFt", pricePerSqFt);
            EditorPrefs.SetFloat("MallSetup.SegmentDiscount", segmentDiscount);
            EditorPrefs.SetInt("MallSetup.RoundTo", roundTo);
            EditorPrefs.SetInt("MallSetup.StartCash", startCash);
            EditorPrefs.SetInt("MallSetup.MinStartMoney", minStartMoney);
        }
        EditorGUILayout.Space();

        var all = Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .OrderBy(p => p.name).ToList();
        var selected = Selection.gameObjects.Select(g => g.GetComponentInParent<StorePlot>()).Where(p => p != null).Distinct().ToList();
        EditorGUILayout.BeginHorizontal();
        using (new EditorGUI.DisabledScope(all.Count == 0))
            if (GUILayout.Button($"Set prices: every store ({all.Count})", GUILayout.Height(26))) SetPrices(all);
        using (new EditorGUI.DisabledScope(selected.Count == 0))
            if (GUILayout.Button($"Selected stores ({selected.Count})", GUILayout.Height(26))) SetPrices(selected);
        EditorGUILayout.EndHorizontal();

        // What it would set (and what's there now).
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Preview (now → new)", EditorStyles.boldLabel);
        priceScroll = EditorGUILayout.BeginScrollView(priceScroll);
        var areasOf = all.ToDictionary(p => p, p => AreasOf(p).Where(b => b != null).ToList());
        FindDockDoors();
        foreach (var plot in all)
        {
            var so = new SerializedObject(plot);
            bool starter = so.FindProperty("isStarterPlot").boolValue, keep = so.FindProperty("keepPrice").boolValue;
            var others = all.Where(p => p != plot).SelectMany(p => areasOf[p]).ToList();
            var baseBoxes = Objects<BoxCollider>(so.FindProperty("baseAreas")).ToList();
            float ft = SqFt(baseBoxes, others);
            int newPrice = Round(ft * pricePerSqFt);
            string line = $"{so.FindProperty("displayName").stringValue} ({plot.name}): {ft:N0} sq ft, price " +
                          (keep ? $"{so.FindProperty("price").intValue:N0} (kept)" : $"{so.FindProperty("price").intValue:N0} → {newPrice:N0}");
            if (starter)
                line += keep ? $", start money {so.FindProperty("startingMoney").intValue:N0} (kept)"
                             : $", start money {so.FindProperty("startingMoney").intValue:N0} → {StartMoney(newPrice):N0}";
            var segs = so.FindProperty("segments");
            for (int i = 0; segs != null && i < segs.arraySize; i++)
            {
                var seg = segs.GetArrayElementAtIndex(i);
                float sft = SegmentSqFt(seg, others.Concat(baseBoxes));
                bool skeep = seg.FindPropertyRelative("keepPrice").boolValue;
                int now = seg.FindPropertyRelative("price").intValue;
                bool dock = HasDockDoor(plot, i);
                line += $"\n    {seg.FindPropertyRelative("name").stringValue}: {sft:N0} sq ft{(dock ? " + dock door" : "")}, " +
                        (skeep ? $"{now:N0} (kept)" : $"{now:N0} → {SegmentPrice(sft, dock):N0}");
            }
            if (GUILayout.Button(line, EditorStyles.helpBox)) { Selection.activeObject = plot; EditorGUIUtility.PingObject(plot); }
        }
        EditorGUILayout.EndScrollView();
    }

    private int Round(float dollars) => Mathf.Max(0, Mathf.RoundToInt(dollars / roundTo) * roundTo);
    private int SegmentPrice(float sqFt, bool dockDoor) =>
        Round(sqFt * pricePerSqFt * (1f - segmentDiscount)) + (dockDoor ? dockDoorBonus : 0);

    // Segments with a door behind them (a DoorNet set to the store and that segment), gathered once per use.
    private static HashSet<(StorePlot, int)> dockDoors = new();

    private static void FindDockDoors()
    {
        dockDoors = new HashSet<(StorePlot, int)>();
        foreach (var d in Object.FindObjectsByType<DoorNet>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            var so = new SerializedObject(d);
            if (so.FindProperty("ownerStore").objectReferenceValue is StorePlot p && so.FindProperty("ownerSegment").intValue >= 0)
                dockDoors.Add((p, so.FindProperty("ownerSegment").intValue));
        }
    }

    private static bool HasDockDoor(StorePlot plot, int segment) => dockDoors.Contains((plot, segment));
    private int StartMoney(int storePrice) => Mathf.Max(minStartMoney, Round(startCash - storePrice));

    // Floor space of some boxes, seen from above, in square feet: the floor they cover together, sampled on
    // a 10 cm grid, so where boxes overlap (an L filled with two, boxes crossing) it counts once. Floor that's
    // also in Exclude (other stores' areas; for a segment, the store's base) doesn't count. Cached until a box
    // moves or changes size.
    private const float AreaStep = 0.1f;
    private static readonly Dictionary<int, float> areaCache = new();

    private static float SqFt(IEnumerable<BoxCollider> boxes, IEnumerable<BoxCollider> exclude = null)
    {
        var list = boxes.Where(b => b != null).Distinct().ToList();
        if (list.Count == 0) return 0f;
        var ex = exclude?.Where(b => b != null && !list.Contains(b)).Distinct().ToList() ?? new List<BoxCollider>();

        int key = 17;
        foreach (var b in list.Concat(ex))
        {
            key = key * 31 + b.GetInstanceID();
            key = key * 31 + b.transform.localToWorldMatrix.GetHashCode();
            key = key * 31 + b.center.GetHashCode();
            key = key * 31 + b.size.GetHashCode();
        }
        key = key * 31 + list.Count;
        if (areaCache.TryGetValue(key, out float cached)) return cached;

        var bounds = WorldBounds(list[0]);
        foreach (var b in list) bounds.Encapsulate(WorldBounds(b));
        ex = ex.Where(b => WorldBounds(b).Intersects(bounds)).ToList();
        int cells = 0;
        for (float x = bounds.min.x + AreaStep * 0.5f; x < bounds.max.x; x += AreaStep)
            for (float z = bounds.min.z + AreaStep * 0.5f; z < bounds.max.z; z += AreaStep)
            {
                bool inside = false;
                foreach (var b in list) if (InsideFromAbove(b, x, z)) { inside = true; break; }
                if (!inside) continue;
                foreach (var b in ex) if (InsideFromAbove(b, x, z)) { inside = false; break; }
                if (inside) cells++;
            }
        float ft = cells * AreaStep * AreaStep * SqFtPerSqM;
        if (areaCache.Count > 500) areaCache.Clear();
        areaCache[key] = ft;
        return ft;
    }

    // A spot (seen from above) inside a box's footprint.
    private static bool InsideFromAbove(BoxCollider b, float x, float z)
    {
        var t = b.transform;
        Vector3 c = t.TransformPoint(b.center);
        Vector3 local = t.InverseTransformPoint(new Vector3(x, c.y, z)) - b.center;
        return Mathf.Abs(local.x) <= b.size.x * 0.5f && Mathf.Abs(local.z) <= b.size.z * 0.5f;
    }

    // Every other store's areas (what a store's floor space mustn't include).
    private static List<BoxCollider> OtherStoresAreas(StorePlot plot) =>
        Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(p => p != plot).SelectMany(AreasOf).Where(b => b != null).ToList();

    private static float SegmentSqFt(SerializedProperty seg, IEnumerable<BoxCollider> exclude)
    {
        var boxes = new List<BoxCollider>(Objects<BoxCollider>(seg.FindPropertyRelative("areas")));
        var old = seg.FindPropertyRelative("area").objectReferenceValue as BoxCollider;
        if (old != null && !boxes.Contains(old)) boxes.Add(old);
        return SqFt(boxes, exclude);
    }

    private void SetPrices(List<StorePlot> plots)
    {
        int changed = 0;
        FindDockDoors();
        foreach (var plot in plots)
        {
            var so = new SerializedObject(plot);
            var others = OtherStoresAreas(plot);
            var baseBoxes = Objects<BoxCollider>(so.FindProperty("baseAreas")).ToList();
            if (!so.FindProperty("keepPrice").boolValue)
            {
                int p = Round(SqFt(baseBoxes, others) * pricePerSqFt);
                so.FindProperty("price").intValue = p;
                if (so.FindProperty("isStarterPlot").boolValue) so.FindProperty("startingMoney").intValue = StartMoney(p);
            }
            var segs = so.FindProperty("segments");
            for (int i = 0; segs != null && i < segs.arraySize; i++)
            {
                var seg = segs.GetArrayElementAtIndex(i);
                if (!seg.FindPropertyRelative("keepPrice").boolValue)
                    seg.FindPropertyRelative("price").intValue = SegmentPrice(SegmentSqFt(seg, others.Concat(baseBoxes)), HasDockDoor(plot, i));
            }
            if (so.ApplyModifiedProperties()) changed++; // (recorded for Undo)
        }
        Debug.Log($"[Mall Setup] Prices set on {changed} of {plots.Count} store(s).");
    }

    /* ========================= FIT ========================= */

    private void FitGUI()
    {
        EditorGUILayout.HelpBox(
            "1. Make an empty child of the store with a small BoxCollider inside the room (Add Area Box does it).\n" +
            "2. Put down segment walls (each Segment's False Walls) where expansions start.\n" +
            "3. Fit: each box grows to the walls, floor and ceiling around it. With Fill L shapes on, any part of the room " +
            "it doesn't reach (an L, a side room) gets more boxes, added to the same list.\n" +
            "Things for sale, store areas, docks, for-sale and renovation walls don't stop it.", MessageType.Info);

        EditorGUI.BeginChangeCheck();
        wallMask = LayerMaskField("Wall layers", wallMask);
        defaultHeight = EditorGUILayout.FloatField(new GUIContent("Height if no ceiling", "Meters above the floor."), defaultHeight);
        maxReach = EditorGUILayout.FloatField(new GUIContent("Max reach", "Furthest a side grows (meters)."), maxReach);
        wallBuffer = EditorGUILayout.FloatField(new GUIContent("Wall buffer",
            "How far the box goes past the walls (meters), so things right against a wall are inside. " +
            "Negative: a gap. (Segment walls: to their middle, or right through for the segment's own areas, plus 5 cm so " +
            "the boxes either side overlap.)"), wallBuffer);
        ceilingBuffer = EditorGUILayout.FloatField(new GUIContent("Ceiling buffer",
            "How far the boxes go past the ceiling (meters), so ceiling lights and signs are inside. Raised walls go " +
            "this far past it too, so no gap shows."), ceilingBuffer);
        fillShape = EditorGUILayout.Toggle(new GUIContent("Fill L shapes",
            "After fitting, find any part of the room the box doesn't reach (an L, a side room) and add more boxes " +
            "until it's covered."), fillShape);
        if (fillShape)
            minFill = Mathf.Max(0.1f, EditorGUILayout.FloatField(new GUIContent("  Smallest gap to fill (m²)",
                "Uncovered floor smaller than this is left (and shown in red in the Scene view for 20 s)."), minFill));
        if (fillShape)
            lowCeiling = Mathf.Max(0.2f, EditorGUILayout.FloatField(new GUIContent("  Stop under low ceilings (m)",
                "Filling doesn't go under a ceiling this much lower than the room's: a doorway's header, a dock door's " +
                "bay or a low back corridor isn't the store's floor."), lowCeiling));
        if (EditorGUI.EndChangeCheck())
        {
            EditorPrefs.SetFloat("MallSetup.MinFill", minFill);
            EditorPrefs.SetFloat("MallSetup.LowCeiling", lowCeiling);
            EditorPrefs.SetBool("MallSetup.FillShape", fillShape);
            EditorPrefs.SetInt("MallSetup.WallMask", wallMask);
            EditorPrefs.SetFloat("MallSetup.DefaultHeight", defaultHeight);
            EditorPrefs.SetFloat("MallSetup.MaxReach", maxReach);
            EditorPrefs.SetFloat("MallSetup.WallBuffer", wallBuffer);
            EditorPrefs.SetFloat("MallSetup.CeilingBuffer", ceilingBuffer);
        }
        EditorGUILayout.Space();

        var boxes = Selection.gameObjects.SelectMany(g => g.GetComponents<BoxCollider>()).ToList();
        var plots = Selection.gameObjects.Select(g => g.GetComponentInParent<StorePlot>()).Where(p => p != null).Distinct().ToList();

        using (new EditorGUI.DisabledScope(boxes.Count == 0))
            if (GUILayout.Button($"Fit selected box{(boxes.Count == 1 ? "" : "es")} to walls ({boxes.Count})"))
                Fit(boxes);
        using (new EditorGUI.DisabledScope(plots.Count == 0))
        {
            if (GUILayout.Button($"Fit every area of the selected store{(plots.Count == 1 ? "" : "s")} ({plots.Count})"))
                Fit(plots.SelectMany(AreasOf).ToList());
            if (GUILayout.Button("Add Area Box (in front of the Scene view camera)")) AddAreaBox(plots[0]);
            if (GUILayout.Button(new GUIContent("Raise segment and storefront walls to the ceiling",
                    "Stretches each False Wall and Storefront Wall of the selected stores up to the store's ceiling: the top of " +
                    "its fitted areas less Ceiling Buffer (Fit first). A store with no areas: rays up (or Height if no ceiling). " +
                    "Its bottom stays where it is; each wall's ceiling and where it came from is in the Console.")))
                RaiseWalls(plots);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Find Storefront Walls")) foreach (var p in plots) FindStorefrontWalls(p);
            if (GUILayout.Button("Find Floor Renderers")) foreach (var p in plots) FindFloorRenderers(p);
            EditorGUILayout.EndHorizontal();
        }
        if (plots.Count == 0)
            EditorGUILayout.HelpBox("Select a store (or something in it) for the store buttons.", MessageType.None);

        // Docks: their boxes fitted like a store's (Fill L shapes doesn't add boxes to docks).
        EditorGUILayout.Space();
        var docks = Selection.gameObjects.Select(g => g.GetComponentInParent<LoadingDockZone>()).Where(d => d != null).Distinct().ToList();
        bool allDocks = docks.Count == 0;
        if (allDocks) docks = Object.FindObjectsByType<LoadingDockZone>(FindObjectsInactive.Include, FindObjectsSortMode.None).ToList();
        using (new EditorGUI.DisabledScope(docks.Count == 0))
            if (GUILayout.Button(new GUIContent(allDocks ? $"Fit every dock's boxes ({docks.Count} docks)" : $"Fit the selected dock{(docks.Count == 1 ? "" : "s")}' boxes ({docks.Count})",
                    "Each Loading Dock Zone's Areas boxes grow to the walls, floor and ceiling around them, like a store's. " +
                    "Select docks (or something in one) to fit only those.")))
                Fit(docks.SelectMany(DockBoxes).ToList());
    }

    private static IEnumerable<BoxCollider> DockBoxes(LoadingDockZone dock) =>
        Objects<BoxCollider>(new SerializedObject(dock).FindProperty("areas")).Where(b => b != null);

    /* ========================= WALLS TO THE CEILING ========================= */

    private void RaiseWalls(List<StorePlot> plots)
    {
        StoreWallPanelMaker.RefreshMeshColliders();
        Physics.SyncTransforms();
        var ignored = Ignored();
        var walls = new List<(GameObject wall, StorePlot plot)>();
        foreach (var plot in plots)
        {
            var so = new SerializedObject(plot);
            foreach (var w in Objects<CuttableWall>(so.FindProperty("storefrontWalls")))
                if (!walls.Exists(x => x.wall == w.gameObject)) walls.Add((w.gameObject, plot));
            var segs = so.FindProperty("segments");
            for (int i = 0; segs != null && i < segs.arraySize; i++)
                foreach (var g in Objects<GameObject>(segs.GetArrayElementAtIndex(i).FindPropertyRelative("falseWalls")))
                    if (!walls.Exists(x => x.wall == g)) walls.Add((g, plot));
        }
        // Every store's segment and storefront walls: one is never another's ceiling (they meet at the corners).
        var anyWall = new HashSet<Collider>(ignored);
        foreach (var p in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var w in WallsOf(p)) foreach (var c in w.GetComponentsInChildren<Collider>(true)) anyWall.Add(c);
        int raised = 0, same = 0;
        foreach (var (w, plot) in walls)
        {
            string why = RaiseWall(w, plot, anyWall);
            if (why == null) raised++;
            else if (why.Length == 0) same++;
            else Debug.LogWarning($"[Mall Setup] Wall '{w.name}' not raised: {why}", w);
        }
        Debug.Log($"[Mall Setup] Raised {raised} of {walls.Count} wall(s) to the ceiling" + (same > 0 ? $" ({same} already reached it)." : "."));
    }

    private static IEnumerable<GameObject> WallsOf(StorePlot plot)
    {
        var so = new SerializedObject(plot);
        foreach (var w in Objects<CuttableWall>(so.FindProperty("storefrontWalls"))) yield return w.gameObject;
        var segs = so.FindProperty("segments");
        for (int i = 0; segs != null && i < segs.arraySize; i++)
            foreach (var g in Objects<GameObject>(segs.GetArrayElementAtIndex(i).FindPropertyRelative("falseWalls"))) yield return g;
    }

    // Null: raised. "": already there. Otherwise why not.
    private string RaiseWall(GameObject wall, StorePlot plot, HashSet<Collider> ignored)
    {
        if (Vector3.Angle(wall.transform.up, Vector3.up) > 1f) return "it's tilted (only upright walls are stretched)";

        // Doors, windows and other items set into it come off while it's stretched, so they keep their shape
        // (and don't count in its height).
        var t = wall.transform;
        var keep = new List<Transform>();
        foreach (var c in t.GetComponentsInChildren<Transform>(true))
            if (c != t && (c.GetComponent<WallOpening>() != null || c.GetComponent<Unity.Netcode.NetworkObject>() != null) &&
                !keep.Exists(k => c.IsChildOf(k)))
                keep.Add(c);
        var parents = new List<Transform>();
        foreach (var k in keep) { parents.Add(k.parent); Undo.SetTransformParent(k, null, "Raise wall to ceiling"); }
        try { return Stretch(wall, plot, ignored); }
        finally
        {
            for (int i = 0; i < keep.Count; i++) Undo.SetTransformParent(keep[i], parents[i], "Raise wall to ceiling");
        }
    }

    private string Stretch(GameObject wall, StorePlot plot, HashSet<Collider> ignored)
    {
        Physics.SyncTransforms();
        if (!TryWallBounds(wall, out Bounds b)) return "no renderer or collider to measure";
        var own = new HashSet<Collider>(wall.GetComponentsInChildren<Collider>(true));
        own.UnionWith(ignored);

        // The ceiling: the store's own areas, fitted to its ceiling (Fit), less the Ceiling Buffer they go past it.
        // The areas by the wall; else any of the store's.
        float ceiling = float.MaxValue;
        string from = "the store's areas";
        float near = float.MinValue, any = float.MinValue;
        var reach = b;
        reach.Expand(new Vector3(1.2f, 0f, 1.2f));
        foreach (var box in AreasOf(plot))
        {
            if (box == null) continue;
            var ab = box.bounds;
            float top = ab.max.y - ceilingBuffer;
            if (top <= b.min.y + 0.5f) continue; // (not this floor's)
            any = Mathf.Max(any, top);
            if (ab.min.x <= reach.max.x && ab.max.x >= reach.min.x && ab.min.z <= reach.max.z && ab.max.z >= reach.min.z) near = Mathf.Max(near, top);
        }
        if (near > float.MinValue) ceiling = near;
        else if (any > float.MinValue) ceiling = any;
        if (ceiling < float.MaxValue)
        {
            // Checked against what's really above the wall: rays up from head height along it. Something lower than
            // the areas (a floor above that Fit went through): the wall stops there, and says so. Nothing at all
            // and a very tall store: everything the ray passes is logged, to show what the ceiling is missing.
            float lowest = RayCeiling(b, b.min.y + 2f, ceiling + 0.5f, own, plot, out Vector3 probe);
            if (lowest < ceiling - 0.3f)
            {
                Debug.LogWarning($"[Mall Setup] '{wall.name}': the store's areas go up to {ceiling:0.00} m, past something above " +
                                 $"the wall at {lowest:0.00} m: raised to that. Fit the store again so its areas stop there too.", wall);
                ceiling = lowest;
                from = "the first thing above it";
            }
            else if (ceiling - b.min.y > TallStore)
                LogWhatsThere(probe, Vector3.up, ceiling - probe.y + 0.5f, null, own,
                    $"'{wall.name}' (store '{plot.name}') goes {ceiling - b.min.y:0.0} m up to its areas' top: nothing in between counted as a ceiling");
        }
        else
        {
            // No areas: rays up from along the top of the wall; the lowest hit wins. (Not other walls, and not
            // anything a ray starts inside: a wall it meets at a corner would read as a ceiling at its own top.)
            from = "rays";
            ceiling = RayCeiling(b, b.max.y - 0.05f, b.max.y + 30f, own, plot, out _);
            if (ceiling == float.MaxValue) { ceiling = b.min.y + defaultHeight; from = "Height if no ceiling"; }
        }
        // Into the ceiling by the Ceiling Buffer, like the store's areas, so no gap shows between wall and ceiling.
        float wallTop = ceiling + Mathf.Max(0f, ceilingBuffer);
        Debug.Log($"[Mall Setup] '{wall.name}': ceiling at {ceiling:0.00} m ({from}), wall {b.min.y:0.00} to {b.max.y:0.00} m, " +
                  $"raised to {wallTop:0.00} m (Ceiling Buffer {ceilingBuffer:0.00} m past it).", wall);
        float height = b.size.y, want = wallTop - b.min.y;
        if (height <= 0.01f || want <= 0.05f) return "can't measure its height";
        if (Mathf.Abs(want - height) < 0.005f) return "";

        var t = wall.transform;
        Undo.RecordObject(t, "Raise wall to ceiling");
        Vector3 ls = t.localScale;
        t.localScale = new Vector3(ls.x, ls.y * want / height, ls.z);
        Physics.SyncTransforms();
        if (TryWallBounds(wall, out Bounds after)) t.position += Vector3.up * (b.min.y - after.min.y); // bottom stays put
        return null;
    }

    // A store taller than this is worth a look (probably through the floor above).
    private const float TallStore = 8f;

    // The lowest thing above a wall that counts as a ceiling, from rays up at height Y along it (not walls, nothing
    // the ray starts inside). float.MaxValue: nothing below Max. Probe: the middle ray's start.
    private float RayCeiling(Bounds b, float y, float max, HashSet<Collider> skip, StorePlot mine, out Vector3 probe)
    {
        bool alongX = b.size.x >= b.size.z;
        float half = (alongX ? b.extents.x : b.extents.z) * 0.5f;
        float lowest = float.MaxValue;
        probe = new Vector3(b.center.x, y, b.center.z);
        for (int i = -1; i <= 1; i++)
        {
            Vector3 start = new(b.center.x + (alongX ? half * i : 0f), y, b.center.z + (alongX ? 0f : half * i));
            // What the ray really starts in (touching its start), not whatever's bounding box holds it: a whole floor's
            // mesh has a box most of the mall tall, and its slab above the wall would never count.
            var startsIn = new HashSet<Collider>(Physics.OverlapSphere(start, 0.02f, wallMask, QueryTriggerInteraction.Ignore));
            foreach (var h in Physics.RaycastAll(start, Vector3.up, Mathf.Max(0.1f, max - y), wallMask, QueryTriggerInteraction.Ignore))
                if (!skip.Contains(h.collider) && !startsIn.Contains(h.collider) && h.distance > 0.01f) lowest = Mathf.Min(lowest, h.point.y);
            // A store above (its area's bottom), even where its floor has no collider.
            float up = Mathf.Max(0.1f, max - y);
            float above = StoreAbove(start, up, mine, out var store);
            if (store != null) lowest = Mathf.Min(lowest, start.y + above);
        }
        return lowest;
    }

    private static bool TryWallBounds(GameObject wall, out Bounds b)
    {
        b = default;
        bool any = false;
        foreach (var r in wall.GetComponentsInChildren<Renderer>())
        {
            if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
        }
        if (any) return true;
        foreach (var c in wall.GetComponentsInChildren<Collider>())
        {
            if (c.isTrigger) continue;
            if (!any) { b = c.bounds; any = true; } else b.Encapsulate(c.bounds);
        }
        return any;
    }

    private static LayerMask LayerMaskField(string label, LayerMask mask)
    {
        var names = Enumerable.Range(0, 32).Select(LayerMask.LayerToName).ToArray();
        var shown = names.Where(n => !string.IsNullOrEmpty(n)).ToArray();
        int compact = 0;
        for (int i = 0; i < shown.Length; i++)
            if ((mask & (1 << LayerMask.NameToLayer(shown[i]))) != 0) compact |= 1 << i;
        compact = EditorGUILayout.MaskField(label, compact, shown);
        int full = 0;
        for (int i = 0; i < shown.Length; i++)
            if ((compact & (1 << i)) != 0) full |= 1 << LayerMask.NameToLayer(shown[i]);
        if (compact == -1) full = ~0;
        return full;
    }

    private static IEnumerable<BoxCollider> AreasOf(StorePlot plot)
    {
        var so = new SerializedObject(plot);
        foreach (var b in Objects<BoxCollider>(so.FindProperty("baseAreas"))) yield return b;
        var segs = so.FindProperty("segments");
        for (int i = 0; segs != null && i < segs.arraySize; i++)
        {
            var seg = segs.GetArrayElementAtIndex(i);
            foreach (var b in Objects<BoxCollider>(seg.FindPropertyRelative("areas"))) yield return b;
            if (seg.FindPropertyRelative("area").objectReferenceValue is BoxCollider old) yield return old;
        }
    }

    private static IEnumerable<T> Objects<T>(SerializedProperty array) where T : Object
    {
        if (array == null || !array.isArray) yield break;
        for (int i = 0; i < array.arraySize; i++)
            if (array.GetArrayElementAtIndex(i).objectReferenceValue is T t && t != null) yield return t;
    }

    // What doesn't stop a box growing: shapes only (store areas, segments, docks, shipment areas), things
    // for sale and placed items, for-sale and renovation walls.
    // Every store's area boxes, by store (filled by Ignored). Going up, another store's area is a ceiling: the store
    // above starts there, even where its floor has no collider.
    private static readonly Dictionary<Collider, StorePlot> areaPlot = new();

    // Up from here (not beyond Max): how far to the bottom of another store's area (a store above). Max if none.
    private static float StoreAbove(Vector3 from, float max, StorePlot mine, out Collider hit)
    {
        hit = null;
        float best = max;
        foreach (var h in Physics.RaycastAll(from, Vector3.up, max, ~0, QueryTriggerInteraction.Collide))
            if (h.distance > 0.01f && h.distance < best && areaPlot.TryGetValue(h.collider, out var p) && p != mine &&
                !h.collider.bounds.Contains(from)) // (a box: its bounds are it)
            { best = h.distance; hit = h.collider; }
        return best;
    }

    private static HashSet<Collider> Ignored()
    {
        var set = new HashSet<Collider>();
        areaPlot.Clear();
        foreach (var plot in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            var so = new SerializedObject(plot);
            foreach (var b in AreasOf(plot)) { set.Add(b); if (b != null) areaPlot[b] = plot; }
            foreach (var b in Objects<BoxCollider>(so.FindProperty("shipmentZones"))) set.Add(b);
            foreach (var g in Objects<GameObject>(so.FindProperty("forSaleWalls"))) foreach (var c in g.GetComponentsInChildren<Collider>(true)) set.Add(c);
            foreach (var g in Objects<GameObject>(so.FindProperty("renovationWalls"))) foreach (var c in g.GetComponentsInChildren<Collider>(true)) set.Add(c);
        }
        foreach (var dock in Object.FindObjectsByType<LoadingDockZone>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var c in dock.GetComponentsInChildren<Collider>(true)) set.Add(c);
        // Storefronts: a door or window set into one has a frame that stands out into the store (Store_20's front
        // door left 0.74 m of floor outside its box, most stores about 0.3 m), so the storefront itself is what stops
        // a side. Elsewhere a door or window counts as part of its wall.
        var fronts = new List<Bounds>();
        foreach (var plot in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var w in Objects<CuttableWall>(new SerializedObject(plot).FindProperty("storefrontWalls")))
                if (w != null) foreach (var c in w.GetComponentsInChildren<Collider>(true)) fronts.Add(c.bounds);
        foreach (var item in Object.FindObjectsByType<ItemPickupNet>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            var cols = item.GetComponentsInChildren<Collider>(true);
            if (item.GetComponent<WallOpening>() != null)
            {
                bool inFront = false;
                foreach (var c in cols)
                {
                    var b = c.bounds;
                    b.Expand(0.1f);
                    if (fronts.Any(f => f.Intersects(b))) { inFront = true; break; }
                }
                if (!inFront) continue; // windows and doors are part of the wall
            }
            foreach (var c in cols) set.Add(c);
        }
        // Doors: their leaves stand out from the wall (and swing), so a side stopped at the door instead of the wall
        // beside it (Dock 8 came up 1.6 m short of its mall wall, and 2 m short at the north door). The walls either
        // side of the doorway still stop it. (A door item set into a wall is part of that wall, as above.)
        foreach (var door in Object.FindObjectsByType<DoorMotion>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (door.GetComponentInParent<WallOpening>() != null) continue;
            foreach (var c in door.GetComponentsInChildren<Collider>(true)) set.Add(c);
        }
        foreach (var n in Object.FindObjectsByType<NoPlaceArea>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var c in n.GetComponentsInChildren<Collider>(true)) set.Add(c);
        // Wall panels (and kits over them) are dressing in front of the walls, not the walls: areas go past them
        // to the wall itself. (A panel on a segment wall is under that wall, so it counted as the wall, and only its
        // own thin box was measured: the segment's area stopped just past the panel, not through the wall.)
        foreach (var p in Object.FindObjectsByType<StoreWallPanel>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var c in p.GetComponentsInChildren<Collider>(true)) set.Add(c);
        foreach (var k in Object.FindObjectsByType<WallKitRow>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            foreach (var c in k.GetComponentsInChildren<Collider>(true)) set.Add(c);
        return set;
    }

    // Segment walls (every store's False Walls): areas go to their middle.
    private HashSet<Collider> segmentWalls = new();

    private static HashSet<Collider> SegmentWalls()
    {
        var set = new HashSet<Collider>();
        foreach (var plot in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            var segs = new SerializedObject(plot).FindProperty("segments");
            for (int i = 0; segs != null && i < segs.arraySize; i++)
                foreach (var g in Objects<GameObject>(segs.GetArrayElementAtIndex(i).FindPropertyRelative("falseWalls")))
                    foreach (var c in g.GetComponentsInChildren<Collider>(true)) set.Add(c);
        }
        return set;
    }

    private void Fit(List<BoxCollider> boxes)
    {
        // Filling again: the boxes an earlier fill added go first (the room's filled afresh), so they don't pile up.
        int removed = fillShape ? RemoveAutoBoxes(boxes) : 0;
        StoreWallPanelMaker.RefreshMeshColliders();
        Physics.SyncTransforms();
        var ignored = Ignored();
        segmentWalls = SegmentWalls();
        int fitted = 0, added = 0;
        var done = new List<BoxCollider>();
        foreach (var box in boxes.Distinct())
        {
            if (box == null) continue;
            Undo.RecordObject(box, "Fit area to walls");
            if (FitBox(box, ignored, out string why)) { fitted++; EditorUtility.SetDirty(box); done.Add(box); }
            else Debug.LogWarning($"[Mall Setup] Couldn't fit '{box.name}': {why}", box);
        }
        if (fillShape)
            foreach (var box in done)
            {
                if (box.GetComponentInParent<LoadingDockZone>() != null) continue; // (a dock: just fitted)
                Physics.SyncTransforms();
                added += FillRoom(box, ignored);
            }
        Debug.Log($"[Mall Setup] Fitted {fitted} of {boxes.Count} area box(es) to the walls" +
                  (removed > 0 ? $", removed the {removed} an earlier fill added" : "") +
                  (added > 0 ? $", and added {added} for the rest of the room." : "."));
    }

    /* ========================= FILLING ODD SHAPES (L shapes, side rooms) ========================= */

    private const float Cell = 0.25f;     // the floor grid for working out the room's shape
    private const int MaxCells = 60000;
    private const int MaxExtraBoxes = 8;

    /// <summary>
    /// Takes the boxes an earlier Fill L shapes added out of their lists and the scene (Undo-able), and out of
    /// Boxes. Those are the ones marked AutoAreaBox, and older ones from before the mark: named like another box
    /// in the same list plus " (n)", with nothing on them but the box.
    /// </summary>
    private static int RemoveAutoBoxes(List<BoxCollider> boxes)
    {
        int removed = 0;
        foreach (var box in boxes.Distinct().ToList())
        {
            if (box == null || !TryFindList(box, out var plot, out string path)) continue;
            var so = new SerializedObject(plot);
            var list = so.FindProperty(path);
            var inList = Objects<BoxCollider>(list).Where(b => b != null).ToList();
            var names = new HashSet<string>(inList.Select(b => b.gameObject.name));
            bool Auto(BoxCollider b)
            {
                if (b.GetComponent<AutoAreaBox>() != null) return true;
                var m = System.Text.RegularExpressions.Regex.Match(b.gameObject.name, @"^(.*) \((\d+)\)$");
                return m.Success && names.Contains(m.Groups[1].Value) && b.transform.childCount == 0 &&
                       b.GetComponents<Component>().Length == 2; // (Transform + BoxCollider)
            }
            var gone = inList.Where(b => b != box && Auto(b)).ToList();
            if (Auto(box) && inList.Any(b => !Auto(b))) gone.Add(box); // (an extra picked along with its seed)
            if (gone.Count == 0) continue;
            for (int i = list.arraySize - 1; i >= 0; i--)
            {
                var b = list.GetArrayElementAtIndex(i).objectReferenceValue as BoxCollider;
                if (b != null && gone.Contains(b))
                {
                    list.GetArrayElementAtIndex(i).objectReferenceValue = null;
                    list.DeleteArrayElementAtIndex(i);
                }
            }
            so.ApplyModifiedProperties();
            Debug.Log($"[Mall Setup] {plot.name}: removed the boxes an earlier fill added ({string.Join(", ", gone.Select(b => b.gameObject.name))}); " +
                      "Undo brings them back.", plot);
            foreach (var b in gone)
            {
                boxes.RemoveAll(x => x == b);
                Undo.DestroyObjectImmediate(b.gameObject);
                removed++;
            }
        }
        return removed;
    }

    // The list a box is in (Base Areas, or a segment's Areas), and its store.
    private static bool TryFindList(BoxCollider box, out StorePlot plot, out string path)
    {
        plot = box.GetComponentInParent<StorePlot>();
        path = null;
        var plots = plot != null ? new[] { plot } : Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        foreach (var p in plots)
        {
            var so = new SerializedObject(p);
            if (Objects<BoxCollider>(so.FindProperty("baseAreas")).Contains(box)) { plot = p; path = "baseAreas"; return true; }
            var segs = so.FindProperty("segments");
            for (int i = 0; segs != null && i < segs.arraySize; i++)
            {
                var seg = segs.GetArrayElementAtIndex(i);
                if (Objects<BoxCollider>(seg.FindPropertyRelative("areas")).Contains(box)) { plot = p; path = $"segments.Array.data[{i}].areas"; return true; }
            }
        }
        return false;
    }

    /// <summary>
    /// The room around a fitted box, on a floor grid (walls stop it, like they stop Fit). Wherever the room
    /// goes that the list's boxes don't cover (more than a sliver), a new box is put in the middle of that
    /// part and fitted, until it's covered. Returns how many boxes it added.
    /// </summary>
    private int FillRoom(BoxCollider seedBox, HashSet<Collider> ignored)
    {
        if (!TryFindList(seedBox, out var plot, out string path))
        {
            Debug.LogWarning($"[Mall Setup] '{seedBox.name}' isn't in a store's Base Areas or a Segment's Areas, so its room isn't filled.", seedBox);
            return 0;
        }
        var t = seedBox.transform;
        Vector3 seed = t.TransformPoint(seedBox.center);
        Vector3 right = t.right, forward = t.forward;
        right.y = 0f; forward.y = 0f;
        if (right.sqrMagnitude < 0.01f || forward.sqrMagnitude < 0.01f) return 0;
        right.Normalize(); forward.Normalize();
        float down = Cast(seed, Vector3.down, 20f, seedBox, ignored);
        if (down >= 20f) return 0;
        float floor = seed.y - down;
        Vector3 origin = new(seed.x, floor, seed.z);

        // The room: cells reachable from the seed without crossing a wall, with floor under them.
        var room = FloodRoom(origin, right, forward, floor, seedBox, ignored, out bool leaked);
        if (leaked)
        {
            ShowCells(room, origin, right, forward);
            Debug.LogWarning($"[Mall Setup] '{seedBox.name}': the room seems open (a doorway with no door, a gap in a wall?), " +
                             "so no extra boxes were added. Close it off or add boxes by hand.", seedBox);
            return 0;
        }

        int added = 0;
        for (int round = 0; round < MaxExtraBoxes; round++)
        {
            var so = new SerializedObject(plot);
            var list = so.FindProperty(path);
            var boxes = Objects<BoxCollider>(list).Where(b => b != null).ToList();
            // The store's other areas (the base, other segments) count as covered: they're not this list's to fill.
            var others = AreasOf(plot).Where(b => b != null && !boxes.Contains(b)).ToList();
            Physics.SyncTransforms();

            // Uncovered cells, ignoring slivers along walls: a cell counts only if its whole neighborhood is room.
            var open = new HashSet<Vector2Int>();
            foreach (var c in room)
            {
                if (!Inner(room, c)) continue;
                Vector3 at = Cell2World(origin, right, forward, c) + Vector3.up * 0.5f;
                if (!boxes.Any(b => Inside(b, at)) && !others.Any(b => Inside(b, at))) open.Add(c);
            }
            if (open.Count == 0)
            {
                Debug.Log($"[Mall Setup] '{seedBox.name}': its room ({room.Count * Cell * Cell:0.#} m²) is covered.", seedBox);
                break;
            }

            // The biggest uncovered part; too small: done (what's left shows in red).
            var part = Biggest(open);
            if (part.Count * Cell * Cell < minFill)
            {
                ShowCells(open, origin, right, forward);
                Debug.Log($"[Mall Setup] '{seedBox.name}': {open.Count * Cell * Cell:0.##} m² of its room isn't covered, in bits " +
                          $"smaller than {minFill} m² (shown in red in the Scene view). Lower Smallest Gap To Fill to fill them.", seedBox);
                break;
            }

            // A new box in its middle (the cell furthest from its edges), fitted like the first.
            var middle = Deepest(part);
            var go = new GameObject($"{seedBox.gameObject.name} ({boxes.Count + 1})");
            Undo.RegisterCreatedObjectUndo(go, "Fill room with area boxes");
            go.transform.SetParent(t.parent, false);
            go.transform.position = Cell2World(origin, right, forward, middle) + Vector3.up * 0.5f;
            go.transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
            go.layer = seedBox.gameObject.layer;
            var box = go.AddComponent<BoxCollider>();
            go.AddComponent<AutoAreaBox>(); // (taken out again the next time the room's filled)
            box.isTrigger = seedBox.isTrigger;
            box.size = Vector3.one * 0.5f;
            list.arraySize++;
            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = box;
            so.ApplyModifiedProperties();
            ignored.Add(box);
            Physics.SyncTransforms();
            if (!FitBox(box, ignored, out string why))
            {
                Debug.LogWarning($"[Mall Setup] Added '{go.name}' for the rest of the room but couldn't fit it: {why}", go);
                break;
            }
            added++;
            Physics.SyncTransforms();
            if (!Inside(box, Cell2World(origin, right, forward, middle) + Vector3.up * 0.5f))
            {
                ShowCells(new HashSet<Vector2Int>(part), origin, right, forward);
                Debug.LogWarning($"[Mall Setup] '{go.name}' was added for an uncovered part of the room but fitted away from it " +
                                 "(shown in red in the Scene view). Move it there and Fit it, or add one by hand.", go);
                break;
            }
        }
        return added;
    }

    // Red crosses on floor cells in the Scene view for a while (what's not covered, or where a room leaked).
    private static void ShowCells(IEnumerable<Vector2Int> cells, Vector3 origin, Vector3 right, Vector3 forward)
    {
        int n = 0;
        foreach (var c in cells)
        {
            if (++n > 20000) break;
            Vector3 p = Cell2World(origin, right, forward, c) + Vector3.up * 0.05f;
            Vector3 a = (right + forward) * (Cell * 0.4f), b = (right - forward) * (Cell * 0.4f);
            Debug.DrawLine(p - a, p + a, Color.red, 20f);
            Debug.DrawLine(p - b, p + b, Color.red, 20f);
        }
        SceneView.RepaintAll();
    }

    private static Vector3 Cell2World(Vector3 origin, Vector3 right, Vector3 forward, Vector2Int c) =>
        origin + right * (c.x * Cell) + forward * (c.y * Cell);

    private static readonly Vector2Int[] Steps = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1) };

    private HashSet<Vector2Int> FloodRoom(Vector3 origin, Vector3 right, Vector3 forward, float floor, BoxCollider self,
                                          HashSet<Collider> ignored, out bool leaked)
    {
        var room = new HashSet<Vector2Int> { Vector2Int.zero };
        var todo = new Queue<Vector2Int>();
        todo.Enqueue(Vector2Int.zero);
        float[] heights = { 0.3f, 1.0f, 1.7f };
        int reach = Mathf.CeilToInt(maxReach / Cell);
        leaked = false;
        // The room's ceiling height where it starts: the flood doesn't go under a ceiling much lower than that (a
        // doorway's header and the dock bay behind it, which got boxes of their own as if they were the store).
        float roomHeight = Cast(origin + Vector3.up * 0.3f, Vector3.up, 30f, self, ignored) + 0.3f;
        bool checkCeiling = roomHeight < 30f;
        while (todo.Count > 0)
        {
            var c = todo.Dequeue();
            Vector3 a = Cell2World(origin, right, forward, c);
            foreach (var step in Steps)
            {
                var n = c + step;
                if (room.Contains(n)) continue;
                if (Mathf.Abs(n.x) > reach || Mathf.Abs(n.y) > reach || room.Count >= MaxCells) { leaked = true; return room; }
                Vector3 b = Cell2World(origin, right, forward, n);
                Vector3 dir = (b - a).normalized;
                bool blocked = false;
                foreach (float y in heights)
                    if (Cast(a + Vector3.up * y, dir, Cell, self, ignored) < Cell) { blocked = true; break; }
                if (blocked) continue;
                // Floor under it, at this floor's height (not a hole, stairs or a drop).
                float d = Cast(b + Vector3.up * 0.5f, Vector3.down, 1.2f, self, ignored);
                if (d >= 1.2f || Mathf.Abs(b.y + 0.5f - d - floor) > 0.3f) continue;
                if (checkCeiling && Cast(b + Vector3.up * 0.3f, Vector3.up, roomHeight, self, ignored) + 0.3f < roomHeight - lowCeiling) continue;
                room.Add(n);
                todo.Enqueue(n);
            }
        }
        return room;
    }

    // Not on the room's edge (its 4 neighbors are room too), so the cell-wide strip along a slanted wall
    // doesn't count.
    private static bool Inner(HashSet<Vector2Int> room, Vector2Int c)
    {
        foreach (var s in Steps) if (!room.Contains(c + s)) return false;
        return true;
    }

    private static bool Inside(BoxCollider b, Vector3 world)
    {
        Vector3 local = b.transform.InverseTransformPoint(world) - b.center;
        Vector3 h = b.size * 0.5f;
        return Mathf.Abs(local.x) <= h.x && Mathf.Abs(local.y) <= h.y && Mathf.Abs(local.z) <= h.z;
    }

    // The biggest connected group of cells.
    private static List<Vector2Int> Biggest(HashSet<Vector2Int> cells)
    {
        var seen = new HashSet<Vector2Int>();
        List<Vector2Int> best = new();
        foreach (var start in cells)
        {
            if (seen.Contains(start)) continue;
            var group = new List<Vector2Int>();
            var q = new Queue<Vector2Int>();
            q.Enqueue(start); seen.Add(start);
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                group.Add(c);
                foreach (var s in Steps)
                {
                    var n = c + s;
                    if (cells.Contains(n) && seen.Add(n)) q.Enqueue(n);
                }
            }
            if (group.Count > best.Count) best = group;
        }
        return best;
    }

    // The cell furthest from the group's edge.
    private static Vector2Int Deepest(List<Vector2Int> group)
    {
        var inGroup = new HashSet<Vector2Int>(group);
        var dist = new Dictionary<Vector2Int, int>();
        var q = new Queue<Vector2Int>();
        foreach (var c in group)
            if (Steps.Any(s => !inGroup.Contains(c + s))) { dist[c] = 0; q.Enqueue(c); }
        Vector2Int deepest = group[0];
        int most = -1;
        while (q.Count > 0)
        {
            var c = q.Dequeue();
            if (dist[c] > most) { most = dist[c]; deepest = c; }
            foreach (var s in Steps)
            {
                var n = c + s;
                if (inGroup.Contains(n) && !dist.ContainsKey(n)) { dist[n] = dist[c] + 1; q.Enqueue(n); }
            }
        }
        return deepest;
    }

    // The first thing (not ignored, not the box itself) along a ray, or Max.
    private float Cast(Vector3 from, Vector3 dir, float max, BoxCollider self, HashSet<Collider> ignored) =>
        Cast(from, dir, max, self, ignored, out _);

    private float Cast(Vector3 from, Vector3 dir, float max, BoxCollider self, HashSet<Collider> ignored, out Collider hit)
    {
        var hits = Physics.RaycastAll(from, dir, max, wallMask, QueryTriggerInteraction.Ignore);
        float best = max;
        hit = null;
        foreach (var h in hits)
            if (h.collider != self && !ignored.Contains(h.collider) && h.distance < best) { best = h.distance; hit = h.collider; }
        if (dir.y > 0.7f)
        {
            // Going up: a store above is the ceiling (its area starts at its floor), even with no collider for that floor.
            var mine = self != null && areaPlot.TryGetValue(self, out var m) ? m : null;
            float above = StoreAbove(from, best, mine, out var store);
            if (store != null) { best = above; hit = store; }
        }
        return best;
    }

    // How thick a wall is along a ray that hit it Distance along (from its far side back), 0 if unknown.
    private static float Thickness(Collider wall, Vector3 from, Vector3 dir, float distance)
    {
        const float beyond = 3f;
        Vector3 far = from + dir * (distance + beyond);
        if (!wall.Raycast(new Ray(far, -dir), out RaycastHit back, beyond + 0.01f)) return 0f;
        return Mathf.Clamp(beyond - back.distance, 0f, 2f);
    }

    // The segment walls of the segment the box being fitted is in (its own): it goes right through those.
    private HashSet<Collider> ownSegmentWalls = new();

    // A segment's area box: the colliders of its own False Walls (empty for a Base Areas box).
    private static HashSet<Collider> OwnSegmentWalls(BoxCollider box)
    {
        var set = new HashSet<Collider>();
        if (!TryFindList(box, out var plot, out string path) || !path.StartsWith("segments")) return set;
        var seg = new SerializedObject(plot).FindProperty(path.Substring(0, path.Length - ".areas".Length));
        if (seg == null) return set;
        foreach (var g in Objects<GameObject>(seg.FindPropertyRelative("falseWalls")))
            if (g != null) foreach (var c in g.GetComponentsInChildren<Collider>(true)) set.Add(c);
        return set;
    }

    private bool FitBox(BoxCollider box, HashSet<Collider> ignored, out string why)
    {
        why = null;
        ownSegmentWalls = OwnSegmentWalls(box);
        var t = box.transform;
        Vector3 seed = t.TransformPoint(box.center);
        Vector3 right = t.right, forward = t.forward;
        right.y = 0f; forward.y = 0f;
        if (right.sqrMagnitude < 0.01f || forward.sqrMagnitude < 0.01f) { why = "it's tipped over (it must stand upright)"; return false; }
        right.Normalize(); forward.Normalize();
        Vector3 oldSize = Vector3.Scale(box.size, new Vector3(Mathf.Abs(t.lossyScale.x), Mathf.Abs(t.lossyScale.y), Mathf.Abs(t.lossyScale.z)));

        // Start low in the box, not in its middle: a box once fitted too tall (through the floor above) has its middle
        // up there, and fitting again from there fitted it into the floor above instead of the store.
        if (oldSize.y > 2f) seed.y = Mathf.Min(seed.y, seed.y - oldSize.y * 0.5f + 1f);
        // And at the store's own floor (its storefront walls stand on it), if the box is well away from it.
        if (StoreFloorOf(box, out float storeFloor) && (seed.y < storeFloor + 0.1f || seed.y > storeFloor + 2.5f))
            seed.y = storeFloor + 1f;

        // Floor and ceiling.
        float down = Cast(seed, Vector3.down, 20f, box, ignored);
        if (down >= 20f)
        {
            LogWhatsThere(seed, Vector3.down, 20f, box, ignored, $"'{box.name}' found no floor");
            why = "there's no floor under it (see the log above for what the ray passed)";
            return false;
        }
        float floor = seed.y - down;
        Vector3 low = new(seed.x, floor + 0.3f, seed.z);
        float up = Cast(low, Vector3.up, 30f, box, ignored);
        // (Not just straight up from the middle: a light, sign or beam right there made the whole box too short.
        // The highest of a few spots around it that hit something.)
        foreach (var off in new[] { right, -right, forward, -forward })
        {
            float u = Cast(low + off * 1f, Vector3.up, 30f, box, ignored);
            if (u < 30f && (up >= 30f || u > up)) up = u;
        }
        float ceiling = up >= 30f ? floor + defaultHeight : low.y + up;

        // The four sides: first from the middle, then across each side's whole width (and a few heights),
        // keeping the nearest wall, a few times so the sides settle on each other (a first ray out through a
        // doorway is pulled back once the side is checked across its width).
        float h = ceiling - floor;
        float[] heights = { Mathf.Min(0.3f, h * 0.2f), h * 0.45f, Mathf.Max(h - 0.3f, h * 0.8f) };
        float pr = Cast(low, right, maxReach, box, ignored), nr = Cast(low, -right, maxReach, box, ignored);
        float pf = Cast(low, forward, maxReach, box, ignored), nf = Cast(low, -forward, maxReach, box, ignored);
        var walls = new SideWall[4];
        for (int pass = 0; pass < 3; pass++)
        {
            pr = Side(seed, floor, heights, right, forward, nf, pf, pr, box, ignored, out walls[0]);
            nr = Side(seed, floor, heights, -right, forward, nf, pf, nr, box, ignored, out walls[1]);
            pf = Side(seed, floor, heights, forward, right, nr, pr, pf, box, ignored, out walls[2]);
            nf = Side(seed, floor, heights, -forward, right, nr, pr, nf, box, ignored, out walls[3]);
        }
        if (pr >= maxReach || nr >= maxReach || pf >= maxReach || nf >= maxReach)
        {
            why = $"a side found no wall within {maxReach} m (an opening in the room?)";
            return false;
        }

        // Walls: Wall Buffer past them. A segment wall: to its middle (the next area comes to it from the other side);
        // a segment's own wall, from its segment's box: right through it (the wall's space is the segment's).
        Debug.Log($"[Mall Setup] '{box.name}' sides stopped at: right {Stopper(walls[0], pr)}, left {Stopper(walls[1], nr)}, " +
                  $"forward {Stopper(walls[2], pf)}, back {Stopper(walls[3], nf)}.", box);
        pr = Edge(pr, walls[0], right); nr = Edge(nr, walls[1], -right);
        pf = Edge(pf, walls[2], forward); nf = Edge(nf, walls[3], -forward);
        // Sanity: a store is never this short, and a box already fitted doesn't suddenly cover more than twice the floor
        // (a side ran out through an opening, or the box was off in the corridor). Left as it was.
        if (ceiling - floor < 1.5f)
        {
            why = $"it came out only {ceiling - floor:0.0} m tall (floor at {floor:0.00} m, ceiling at {ceiling:0.00} m): it's probably " +
                  "between floors. Move it down into the store and Fit again";
            return false;
        }
        float oldArea = oldSize.x * oldSize.z, newArea = (pr + nr + 2f * wallBuffer) * (pf + nf + 2f * wallBuffer);
        if (oldSize.x > 1f && oldSize.z > 1f && newArea > oldArea * 2f)
        {
            why = $"it would grow from {oldArea:0} m² to {newArea:0} m² of floor (a side through an opening, or the box is " +
                  "outside the store?), so it's left as it was. If that's right, scale the box down small and Fit again";
            return false;
        }
        ceiling += ceilingBuffer;
        Vector3 centerWorld = seed + right * (pr - nr) * 0.5f + forward * (pf - nf) * 0.5f;
        centerWorld.y = (floor + ceiling) * 0.5f;
        Vector3 scale = t.lossyScale;
        box.center = t.InverseTransformPoint(centerWorld);
        box.size = new Vector3((pr + nr) / Mathf.Max(1e-4f, Mathf.Abs(scale.x)), (ceiling - floor) / Mathf.Max(1e-4f, Mathf.Abs(scale.y)),
                               (pf + nf) / Mathf.Max(1e-4f, Mathf.Abs(scale.z)));
        return true;
    }

    // The floor of the store a box is an area of: the bottom of its storefront walls (they stand on it). False if
    // the box isn't in a store's areas or the store has no storefront walls.
    private static bool StoreFloorOf(BoxCollider box, out float storeFloor)
    {
        storeFloor = float.MaxValue;
        if (!TryFindList(box, out var plot, out _) || plot == null) return false;
        foreach (var w in Objects<CuttableWall>(new SerializedObject(plot).FindProperty("storefrontWalls")))
            if (w != null && TryWallBounds(w.gameObject, out Bounds wb)) storeFloor = Mathf.Min(storeFloor, wb.min.y);
        return storeFloor < float.MaxValue;
    }

    // For the log: what a side stopped at, and how far out (so a side that's short shows what's in the way).
    private static string Stopper(SideWall w, float distance)
    {
        if (w.wall == null) return $"nothing ({distance:0.00} m)";
        var names = new List<string>();
        for (var t = w.wall.transform; t != null && names.Count < 3; t = t.parent) names.Insert(0, t.name);
        return $"'{string.Join("/", names)}' ({distance:0.00} m)";
    }

    // The wall a side stopped at, and the ray that found it.
    private struct SideWall
    {
        public Collider wall;
        public Vector3 from;
    }

    // A side's distance, to the middle of a segment wall or Wall Buffer past anything else.
    // (A segment wall: a little past its middle, so the boxes from either side overlap instead of just touching:
    // where they only met, the seam showed as a line in edit mode and points right on it fell between them.)
    private const float SegmentOverlap = 0.05f;
    private float Edge(float distance, SideWall w, Vector3 outward)
    {
        if (w.wall == null || !segmentWalls.Contains(w.wall)) return distance + wallBuffer;
        float thickness = Thickness(w.wall, w.from, outward, distance);
        return distance + (ownSegmentWalls.Contains(w.wall) ? thickness : thickness * 0.5f) + SegmentOverlap;
    }

    // How far a side can go: rays along Out from points spread across the side (Across from -AcrossNeg to
    // +AcrossPos, inset a little) at each height; the nearest wall wins.
    private float Side(Vector3 seed, float floor, float[] heights, Vector3 outward, Vector3 across, float acrossNeg,
                       float acrossPos, float current, BoxCollider box, HashSet<Collider> ignored, out SideWall wall)
    {
        float width = acrossNeg + acrossPos;
        int steps = Mathf.Clamp(Mathf.CeilToInt(width / 0.5f), 2, 80);
        float best = maxReach;
        wall = default;
        for (int i = 0; i <= steps; i++)
        {
            float a = Mathf.Lerp(-acrossNeg + 0.1f, acrossPos - 0.1f, i / (float)steps);
            foreach (float y in heights)
            {
                Vector3 from = seed + across * a;
                from.y = floor + y;
                float d = Cast(from, outward, maxReach, box, ignored, out Collider hit);
                if (d < best) { best = d; wall = new SideWall { wall = hit, from = from }; }
            }
        }
        return best;
    }

    private static void AddAreaBox(StorePlot plot)
    {
        var view = SceneView.lastActiveSceneView;
        Vector3 at = view != null ? view.camera.transform.position + view.camera.transform.forward * 5f : plot.transform.position;
        var go = new GameObject("Area");
        Undo.RegisterCreatedObjectUndo(go, "Add area box");
        go.transform.SetParent(plot.transform, true);
        go.transform.position = at;
        go.transform.rotation = plot.transform.rotation;
        var box = go.AddComponent<BoxCollider>();
        box.size = Vector3.one * 0.5f;
        var so = new SerializedObject(plot);
        var areas = so.FindProperty("baseAreas");
        areas.arraySize++;
        areas.GetArrayElementAtIndex(areas.arraySize - 1).objectReferenceValue = box;
        so.ApplyModifiedProperties();
        Selection.activeGameObject = go;
        Debug.Log($"[Mall Setup] Added an area box to '{plot.name}' (Base Areas). Move it into the room and press Fit. " +
                  "For an expansion, drag it into a Segment's Areas instead.", go);
    }

    private static Bounds StoreBounds(StorePlot plot)
    {
        bool any = false;
        var b = new Bounds(plot.transform.position, Vector3.zero);
        foreach (var box in AreasOf(plot))
        {
            var wb = WorldBounds(box);
            if (!any) { b = wb; any = true; } else b.Encapsulate(wb);
        }
        return b;
    }

    private static Bounds WorldBounds(BoxCollider box)
    {
        var t = box.transform;
        Vector3 h = box.size * 0.5f;
        var b = new Bounds(t.TransformPoint(box.center), Vector3.zero);
        for (int i = 0; i < 8; i++)
            b.Encapsulate(t.TransformPoint(box.center + new Vector3((i & 1) == 0 ? -h.x : h.x, (i & 2) == 0 ? -h.y : h.y, (i & 4) == 0 ? -h.z : h.z)));
        return b;
    }

    // CuttableWalls along the store's edge (within half a meter of its areas), not another store's.
    private static void FindStorefrontWalls(StorePlot plot)
    {
        var bounds = StoreBounds(plot);
        bounds.Expand(1f);
        var taken = new HashSet<CuttableWall>();
        foreach (var other in Object.FindObjectsByType<StorePlot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (other != plot)
                foreach (var w in Objects<CuttableWall>(new SerializedObject(other).FindProperty("storefrontWalls"))) taken.Add(w);
        var found = new List<CuttableWall>();
        foreach (var w in Object.FindObjectsByType<CuttableWall>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (taken.Contains(w) || w.GetComponentInParent<ItemPickupNet>() != null) continue;
            var col = w.GetComponent<Collider>();
            var wb = col != null ? col.bounds : new Bounds(w.transform.position, Vector3.one * 0.1f);
            if (!bounds.Intersects(wb)) continue;
            if (NearAreas(plot, wb, 0.5f)) found.Add(w);
        }
        var so = new SerializedObject(plot);
        var prop = so.FindProperty("storefrontWalls");
        prop.arraySize = found.Count;
        for (int i = 0; i < found.Count; i++) prop.GetArrayElementAtIndex(i).objectReferenceValue = found[i];
        so.ApplyModifiedProperties();
        Debug.Log($"[Mall Setup] '{plot.name}': {found.Count} storefront wall(s) found" +
                  (found.Count == 0 ? " (add CuttableWall to the store's front wall boxes first)." : ": " + string.Join(", ", found.Select(w => w.name))), plot);
    }

    private static bool NearAreas(StorePlot plot, Bounds b, float reach)
    {
        foreach (var box in AreasOf(plot))
        {
            var wb = WorldBounds(box);
            wb.Expand(reach * 2f);
            if (wb.Intersects(b)) return true;
        }
        return false;
    }

    // Renderers lying flat on the store's floor, under its areas.
    private static void FindFloorRenderers(StorePlot plot)
    {
        var found = new List<Renderer>();
        var areas = AreasOf(plot).ToList();
        foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (r.GetComponentInParent<ItemPickupNet>() != null) continue;
            var b = r.bounds;
            if (b.size.y > 0.6f) continue; // flat
            foreach (var box in areas)
            {
                var wb = WorldBounds(box);
                Vector3 c = b.center;
                if (Mathf.Abs(b.max.y - wb.min.y) > 0.25f) continue;
                if (c.x < wb.min.x || c.x > wb.max.x || c.z < wb.min.z || c.z > wb.max.z) continue;
                found.Add(r);
                break;
            }
        }
        var so = new SerializedObject(plot);
        var prop = so.FindProperty("floorRenderers");
        prop.arraySize = found.Count;
        for (int i = 0; i < found.Count; i++) prop.GetArrayElementAtIndex(i).objectReferenceValue = found[i];
        so.ApplyModifiedProperties();
        Debug.Log($"[Mall Setup] '{plot.name}': {found.Count} floor renderer(s) found.", plot);
    }

    /* ========================= CHECK ========================= */

    private enum Level { Error, Warning, Note }

    private struct Issue
    {
        public Level level;
        public string text;
        public Object target;
        public StorePlot store; // found while checking this store (for the by-store summary)
    }

    private readonly List<Issue> issues = new();
    private bool showNotes = true;
    private bool checkedOnce;

    private void CheckGUI()
    {
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Check the open scene", GUILayout.Height(26))) RunCheck();
        showNotes = GUILayout.Toggle(showNotes, "Notes", GUILayout.Width(60));
        EditorGUILayout.EndHorizontal();
        if (!checkedOnce) { EditorGUILayout.HelpBox("Looks over the stores, docks and managers for setup mistakes.", MessageType.Info); return; }

        int errors = issues.Count(i => i.level == Level.Error), warnings = issues.Count(i => i.level == Level.Warning);
        EditorGUILayout.LabelField(errors + warnings == 0 ? "No problems found." : $"{errors} error(s), {warnings} warning(s)", EditorStyles.boldLabel);
        scroll = EditorGUILayout.BeginScrollView(scroll);

        // Every store at a glance: ready, or what's left (click one to see only its list).
        byStore = EditorGUILayout.Foldout(byStore, "Stores", true);
        if (byStore)
        {
            var stores = All<StorePlot>().OrderBy(p => p.PlotId).ToList();
            int ready = 0;
            foreach (var p in stores)
            {
                int e = issues.Count(i => i.store == p && i.level == Level.Error), w = issues.Count(i => i.store == p && i.level == Level.Warning);
                if (e + w == 0) ready++;
                EditorGUILayout.BeginHorizontal();
                string label = $"#{p.PlotId} {p.name}{(p.IsStarterPlot ? " (starter)" : "")}";
                string state = e + w == 0 ? "ready" : $"{(e > 0 ? $"{e} error(s) " : "")}{(w > 0 ? $"{w} warning(s)" : "")}";
                var style = new GUIStyle(EditorStyles.label) { fontStyle = onlyStore == p ? FontStyle.Bold : FontStyle.Normal };
                style.normal.textColor = e > 0 ? new Color(0.95f, 0.4f, 0.35f) : w > 0 ? new Color(0.95f, 0.75f, 0.3f) : new Color(0.45f, 0.8f, 0.45f);
                if (GUILayout.Button(label, EditorStyles.label, GUILayout.Width(220))) onlyStore = onlyStore == p ? null : p;
                EditorGUILayout.LabelField(state, style);
                if (GUILayout.Button("Select", GUILayout.Width(52))) { Selection.activeObject = p; EditorGUIUtility.PingObject(p); }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.LabelField($"{ready} of {stores.Count} stores ready" + (onlyStore != null ? $". Showing only {onlyStore.name} (click it again for all)." : "."),
                                       EditorStyles.miniLabel);
            EditorGUILayout.Space();
        }

        foreach (var i in issues)
        {
            if (i.level == Level.Note && !showNotes) continue;
            if (onlyStore != null && i.store != onlyStore) continue;
            EditorGUILayout.BeginHorizontal();
            var type = i.level == Level.Error ? MessageType.Error : i.level == Level.Warning ? MessageType.Warning : MessageType.Info;
            EditorGUILayout.HelpBox(i.text, type);
            using (new EditorGUI.DisabledScope(i.target == null))
                if (GUILayout.Button("Select", GUILayout.Width(52), GUILayout.Height(38)))
                {
                    Selection.activeObject = i.target;
                    EditorGUIUtility.PingObject(i.target);
                    if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
                }
            EditorGUILayout.EndHorizontal();
        }
        EditorGUILayout.EndScrollView();
    }

    /// <summary>The Check tab's results for the open scene, without opening the window (Check Everything).</summary>
    public static List<(string level, string text, Object target, string store)> CheckResults()
    {
        var w = CreateInstance<MallSetupWindow>();
        try
        {
            w.RunCheck();
            return w.issues.Select(i => (i.level.ToString(), i.text, i.target, i.store != null ? i.store.name : null)).ToList();
        }
        finally { DestroyImmediate(w); }
    }

    private void Add(Level level, string text, Object target) =>
        issues.Add(new Issue { level = level, text = text, target = target, store = checkingPlot });

    private StorePlot checkingPlot;
    private bool byStore = true;
    private StorePlot onlyStore;

    private static T[] All<T>() where T : Object => Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);

    private void RunCheck()
    {
        issues.Clear();
        checkedOnce = true;
        shapeFrame = -1;
        Physics.SyncTransforms();
        var plots = All<StorePlot>();
        var docks = All<LoadingDockZone>();

        // Managers.
        void Need<T>(string what) where T : Object
        {
            if (All<T>().Length == 0) Add(Level.Error, $"No {typeof(T).Name} in the scene: {what}.", null);
        }
        Need<MallManager>("stores don't work");
        Need<EconomyManager>("no money or deliveries");
        if (All<Unity.Netcode.NetworkManager>().Length == 0) Add(Level.Error, "No NetworkManager in the scene.", null);
        if (All<CustomerManager>().Length > 0)
        {
            if (All<CustomerSpawnPoint>().Length == 0) Add(Level.Error, "No CustomerSpawnPoint: customers have nowhere to come in.", null);
            if (All<CustomerNavMesh>().Length == 0) Add(Level.Error, "No CustomerNavMesh: customers can't find their way.", null);
        }
        else Add(Level.Warning, "No CustomerManager: no customers.", null);
        if (All<Breakable>().Length > 0 && All<BreakManager>().Length == 0) Add(Level.Error, "There are Breakables but no BreakManager: nothing will ever break.", null);
        if (All<VoteKiosk>().Length > 0 && All<MallVoteManager>().Length == 0) Add(Level.Error, "There are vote kiosks but no MallVoteManager.", null);
        if (All<MallVoteManager>().Length > 0 && All<VoteKiosk>().Length == 0) Add(Level.Warning, "MallVoteManager but no VoteKiosk: nobody can vote.", null);
        if (plots.Length == 0) { Add(Level.Error, "No stores (StorePlot) in the scene.", null); return; }

        int starters = plots.Count(p => p.IsStarterPlot);
        if (starters == 0) Add(Level.Error, "No starter stores: players joining get no store.", null);
        else if (starters < 8) Add(Level.Note, $"{starters} starter store(s): players beyond that are put in a store with someone.", null);

        // Ids and names.
        foreach (var g in plots.GroupBy(p => p.PlotId).Where(g => g.Count() > 1))
            Add(Level.Error, $"{g.Count()} stores share Plot Id {g.Key}: {string.Join(", ", g.Select(p => p.name))}. Each needs its own.", g.First());
        foreach (var g in plots.GroupBy(p => new SerializedObject(p).FindProperty("displayName").stringValue).Where(g => g.Count() > 1))
            Add(Level.Warning, $"{g.Count()} stores are called '{g.Key}': {string.Join(", ", g.Select(p => p.name))}.", g.First());

        var areaBounds = plots.ToDictionary(p => p, p => AreasOf(p).Select(WorldBounds).ToList());
        var allShipment = new List<(StorePlot plot, BoxCollider zone)>();

        foreach (var plot in plots)
        {
            checkingPlot = plot;
            CheckPlot(plot, plots, areaBounds, docks, allShipment);
        }
        checkingPlot = null;

        // Open/closed buttons that belong to no store.
        foreach (var b in All<StoreOpenButton>())
        {
            var bs = new SerializedObject(b).FindProperty("store").objectReferenceValue as StorePlot;
            if (bs != null || b.GetComponentInParent<StorePlot>() != null) continue;
            var at = new Bounds(b.transform.position, Vector3.one * 0.1f);
            if (!plots.Any(p => NearAreas(p, at, 0.3f)))
                Add(Level.Warning, $"Open/closed button '{b.name}' isn't in any store (set its Store, or move it inside one).", b);
        }

        // Docks.
        foreach (var dock in docks)
        {
            var so = new SerializedObject(dock);
            var areas = Objects<BoxCollider>(so.FindProperty("areas")).ToList();
            if (areas.Count == 0) { Add(Level.Error, $"Dock '{dock.name}' has no Areas.", dock); continue; }
            bool used = allShipment.Any(s => areas.Any(a => WorldBounds(a).Intersects(WorldBounds(s.zone))));
            if (!used) Add(Level.Warning, $"Dock '{dock.name}' has no store's shipment area in it: no deliveries come here.", dock);
            foreach (var a in areas) CheckOnFloor(a, $"Dock '{dock.name}' area '{a.name}'");
        }

        // Carts.
        foreach (var cart in All<CartNet>())
            if (new SerializedObject(cart).FindProperty("homeStore").objectReferenceValue == null)
                Add(Level.Warning, $"Cart '{cart.name}' has no Home Store: anyone can push it and Recall doesn't know where it belongs.", cart);

        issues.Sort((a, b) => a.level.CompareTo(b.level));
        Repaint();
    }

    // The store object's own fields: things left empty or at their defaults, empty list slots, wrong parts.
    private void CheckPlotFields(StorePlot plot, SerializedObject so, string n, StorePlot[] plots)
    {
        // Name.
        string display = so.FindProperty("displayName").stringValue;
        if (string.IsNullOrWhiteSpace(display)) Add(Level.Warning, $"{n} has no Display Name: players see a blank name.", plot);
        else if (display.Trim() == "Store") Add(Level.Note, $"{n}'s Display Name is still \"Store\".", plot);
        else if (plots.Count(p => p != plot && string.Equals(new SerializedObject(p).FindProperty("displayName").stringValue?.Trim(),
                                                               display.Trim(), System.StringComparison.OrdinalIgnoreCase)) > 0)
            Add(Level.Note, $"{n}'s Display Name \"{display}\" is used by another store too.", plot);

        // Networking: a StorePlot needs a NetworkObject (on it or above it).
        if (plot.GetComponentInParent<Unity.Netcode.NetworkObject>(true) == null)
            Add(Level.Error, $"{n} has no NetworkObject: the store won't spawn (add one to its object).", plot);

        // Empty slots in its lists.
        foreach (var (field, label) in new[]
                 {
                     ("storefrontWalls", "Storefront Walls"), ("shipmentZones", "Shipment Zones"), ("floorRenderers", "Floor Renderers"),
                     ("renovationWalls", "Renovation Walls"), ("forSaleWalls", "For Sale Walls"), ("ownerOnlyVisuals", "Owner Only Visuals"),
                     ("frontWalls", "Front Walls"),
                 })
        {
            var prop = so.FindProperty(field);
            for (int i = 0; prop != null && i < prop.arraySize; i++)
                if (prop.GetArrayElementAtIndex(i).objectReferenceValue == null) { Add(Level.Warning, $"{n}: {label} has an empty slot.", plot); break; }
        }

        // Segments: at most 32, named, priced, no empty slots.
        var segs = so.FindProperty("segments");
        int count = segs != null ? segs.arraySize : 0;
        if (count > 32) Add(Level.Error, $"{n} has {count} segments: 32 at most (only the first 32 can be bought).", plot);
        var names = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            var seg = segs.GetArrayElementAtIndex(i);
            string sname = seg.FindPropertyRelative("name").stringValue;
            string sn = $"{n} segment {i} ('{sname}')";
            if (string.IsNullOrWhiteSpace(sname)) Add(Level.Warning, $"{n} segment {i} has no name: players see a blank expansion.", plot);
            else if (!names.Add(sname.Trim())) Add(Level.Note, $"{sn}: another segment of this store has the same name.", plot);
            if (seg.FindPropertyRelative("price").intValue <= 0) Add(Level.Warning, $"{sn} costs nothing (Price 0). Prices tab?", plot);
            foreach (var arr in new[] { "areas", "falseWalls" })
            {
                var a = seg.FindPropertyRelative(arr);
                for (int k = 0; a != null && k < a.arraySize; k++)
                    if (a.GetArrayElementAtIndex(k).objectReferenceValue == null) { Add(Level.Warning, $"{sn}: {(arr == "areas" ? "Areas" : "False Walls")} has an empty slot.", plot); break; }
            }
        }

        // Doors set to this store: their segment must exist, and they should be near it.
        foreach (var d in All<DoorNet>())
        {
            var ds = new SerializedObject(d);
            if (ds.FindProperty("ownerStore").objectReferenceValue != plot) continue;
            int seg = ds.FindProperty("ownerSegment").intValue;
            if (seg >= count) Add(Level.Error, $"Door '{d.name}' is set to {n} segment {seg}, but the store has only {count} segment(s).", d);
            var b = StoreBounds(plot);
            b.Expand(8f);
            if (!b.Contains(d.transform.position)) Add(Level.Warning, $"Door '{d.name}' is set to {n} but is far from it.", d);
        }
        // Doors in its Doors list should be doors.
        foreach (var g in Objects<GameObject>(so.FindProperty("doors")))
            if (g.GetComponentInChildren<DoorMotion>(true) == null && g.GetComponentInChildren<DoorNet>(true) == null)
                Add(Level.Note, $"{n}: '{g.name}' in Doors has no DoorMotion or DoorNet (it won't open or shut).", g);

        // Renovation and for-sale walls need something to show.
        foreach (var g in Objects<GameObject>(so.FindProperty("renovationWalls")))
            if (g.GetComponentInChildren<Renderer>(true) == null) Add(Level.Note, $"{n}: renovation wall '{g.name}' has nothing to show (no renderer).", g);
        foreach (var g in Objects<GameObject>(so.FindProperty("forSaleWalls")))
            if (g.GetComponentInChildren<Renderer>(true) == null) Add(Level.Note, $"{n}: for-sale wall '{g.name}' has nothing to show (no renderer).", g);

        // Floor renderers should have a collider to paint them by.
        foreach (var r in Objects<Renderer>(so.FindProperty("floorRenderers")))
            if (r.GetComponentInParent<Collider>() == null && r.GetComponentInChildren<Collider>() == null)
                Add(Level.Note, $"{n}: floor renderer '{r.name}' has no collider: the paint brush can't hit it.", r);
    }

    private void CheckPlot(StorePlot plot, StorePlot[] plots, Dictionary<StorePlot, List<Bounds>> areaBounds,
                           LoadingDockZone[] docks, List<(StorePlot, BoxCollider)> allShipment)
    {
        var so = new SerializedObject(plot);
        string n = $"'{plot.name}'";
        if (plot.PlotId < 0) Add(Level.Error, $"{n}: Plot Id is below 0.", plot);

        // Space.
        var baseAreas = so.FindProperty("baseAreas");
        if (baseAreas == null || baseAreas.arraySize == 0) Add(Level.Error, $"{n} has no Base Areas: it has no floor space.", plot);
        for (int i = 0; baseAreas != null && i < baseAreas.arraySize; i++)
            if (baseAreas.GetArrayElementAtIndex(i).objectReferenceValue == null) Add(Level.Error, $"{n}: Base Areas has an empty slot.", plot);
        foreach (var box in AreasOf(plot))
        {
            var wb = WorldBounds(box);
            if (wb.size.x < 1f || wb.size.z < 1f || wb.size.y < 1.5f)
                Add(Level.Warning, $"{n}: area '{box.name}' is tiny ({wb.size.x:0.0} × {wb.size.y:0.0} × {wb.size.z:0.0} m). Not fitted yet? (Fit Stores)", box);
            CheckOnFloor(box, $"{n} area '{box.name}'");
        }
        foreach (var other in plots)
        {
            if (other == plot || other.GetInstanceID() < plot.GetInstanceID()) continue;
            foreach (var a in areaBounds[plot])
                foreach (var b in areaBounds[other])
                    if (Overlap(a, b) > 0.25f)
                    {
                        Add(Level.Error, $"{n} and '{other.name}' overlap: their areas share space (a spot would belong to both).", plot);
                        goto nextOther;
                    }
            nextOther:;
        }

        // Segments.
        var segs = so.FindProperty("segments");
        for (int i = 0; segs != null && i < segs.arraySize; i++)
        {
            var seg = segs.GetArrayElementAtIndex(i);
            string sn = $"{n} segment {i + 1} '{seg.FindPropertyRelative("name").stringValue}'";
            var areas = Objects<BoxCollider>(seg.FindPropertyRelative("areas")).ToList();
            if (seg.FindPropertyRelative("area").objectReferenceValue is BoxCollider old) areas.Add(old);
            if (areas.Count == 0) Add(Level.Error, $"{sn} has no Areas: buying it adds nothing.", plot);
            var walls = Objects<GameObject>(seg.FindPropertyRelative("falseWalls")).ToList();
            if (walls.Count == 0) Add(Level.Warning, $"{sn} has no False Walls: nothing separates it before it's bought.", plot);
            foreach (var w in walls)
                if (w.GetComponentInChildren<Collider>(true) == null) Add(Level.Warning, $"{sn}: false wall '{w.name}' has no collider (players walk through it).", w);
            bool touches = areas.Any(a => areaBounds[plot].Any(b => b != WorldBounds(a) && Gap(WorldBounds(a), b) < 0.5f));
            if (areas.Count > 0 && !touches) Add(Level.Warning, $"{sn} doesn't touch the rest of the store.", areas[0]);
        }

        // Storefront, door.
        var fronts = Objects<CuttableWall>(so.FindProperty("storefrontWalls")).ToList();
        if (fronts.Count == 0)
            Add(Level.Error, $"{n} has no Storefront Walls: no windows or doors can go in, and customers can't see in (Find Storefront Walls).", plot);
        foreach (var w in fronts)
        {
            var col = w.GetComponent<Collider>();
            if (col != null && !NearAreas(plot, col.bounds, 1f)) Add(Level.Warning, $"{n}: storefront wall '{w.name}' is far from the store.", w);
        }
        bool door = false;
        foreach (var o in All<WallOpening>())
        {
            if (o.PieceKind != WallOpening.Kind.Door) continue;
            var r = o.GetComponentInChildren<Renderer>();
            var ob = r != null ? r.bounds : new Bounds(o.transform.position, Vector3.one * 0.5f);
            if (fronts.Any(w => w.GetComponent<Collider>() is Collider c && Gap(c.bounds, ob) < 0.3f)) { door = true; break; }
        }
        foreach (var m in Objects<WallModule>(so.FindProperty("frontWalls"))) if (m.IsEntrance) door = true;
        if (!door) Add(Level.Error, $"{n} has no door in its storefront: customers (and players) can't get in.", plot);

        // Open/closed button: set to this store, under it, or in its space.
        bool button = false;
        foreach (var b in All<StoreOpenButton>())
        {
            var bs = new SerializedObject(b).FindProperty("store").objectReferenceValue as StorePlot;
            if (bs == plot || (bs == null && (b.GetComponentInParent<StorePlot>() == plot ||
                                              NearAreas(plot, new Bounds(b.transform.position, Vector3.one * 0.1f), 0.3f))))
            { button = true; break; }
        }
        if (!button)
            Add(Level.Warning, $"{n} has no open/closed button (StoreOpenButton): its team can't open or close it " +
                               "(fine if players place one as an item).", plot);

        // Deliveries.
        var zones = Objects<BoxCollider>(so.FindProperty("shipmentZones")).ToList();
        if (zones.Count == 0) Add(Level.Error, $"{n} has no Shipment Zones: its deliveries have nowhere to go.", plot);
        foreach (var z in zones)
        {
            allShipment.Add((plot, z));
            var zb = WorldBounds(z);
            bool inDock = docks.Any(d => Objects<BoxCollider>(new SerializedObject(d).FindProperty("areas")).Any(a => WorldBounds(a).Intersects(zb)));
            bool inStore = areaBounds[plot].Any(b => b.Intersects(zb));
            if (!inDock && !inStore) Add(Level.Warning, $"{n}: shipment zone '{z.name}' is in no dock and not in the store: boxes land where players can't pick them up.", z);
            CheckOnFloor(z, $"{n} shipment zone '{z.name}'");
        }

        // The rest.
        if (!Objects<Renderer>(so.FindProperty("floorRenderers")).Any()) Add(Level.Note, $"{n} has no Floor Renderers: its floor can't be painted (Find Floor Renderers).", plot);
        if (!Objects<GameObject>(so.FindProperty("renovationWalls")).Any()) Add(Level.Warning, $"{n} has no Renovation Walls: nothing covers the storefront in edit mode.", plot);
        var forSale = Objects<GameObject>(so.FindProperty("forSaleWalls")).ToList();
        int price = so.FindProperty("price").intValue;
        if (!plot.IsStarterPlot)
        {
            if (forSale.Count == 0) Add(Level.Error, $"{n} is buy-only but has no For Sale Walls: nobody can buy it.", plot);
            if (price <= 0) Add(Level.Warning, $"{n} is buy-only but its Price is 0.", plot);
        }
        else if (so.FindProperty("startingMoney").intValue <= 0) Add(Level.Warning, $"{n} is a starter store with no Starting Money.", plot);
        foreach (var w in forSale)
            if (w.GetComponentInChildren<Collider>(true) == null) Add(Level.Error, $"{n}: for-sale wall '{w.name}' has no collider: it can't be looked at to buy.", w);
        if (so.FindProperty("spawnPoint").objectReferenceValue is Transform spawnAt)
        {
            var b = StoreBounds(plot);
            b.Expand(16f);
            if (!b.Contains(spawnAt.position)) Add(Level.Warning, $"{n}: its Spawn Point is far from the store.", spawnAt);
        }
        var doorsProp = so.FindProperty("doors");
        for (int i = 0; doorsProp != null && i < doorsProp.arraySize; i++)
            if (doorsProp.GetArrayElementAtIndex(i).objectReferenceValue == null) Add(Level.Warning, $"{n}: Doors has an empty slot.", plot);

        CheckPlotFields(plot, so, n, plots);

        // Things every store needs inside, whoever gets it (a store that's bought later too).
        {
            string kind = plot.IsStarterPlot ? "starter" : "buy-only";
            bool In(Component c) => c != null && areaBounds[plot].Any(b => b.Contains(c.transform.position + Vector3.up * 0.1f));
            int monitors = All<ShopMonitor>().Count(In);
            if (monitors == 0) Add(Level.Error, $"{n} ({kind}) has no shop monitor in it: its owner can't order anything (monitors aren't sold in the shop).", plot);
            else if (monitors > 1) Add(Level.Note, $"{n} has {monitors} shop monitors in it.", plot);
            if (!All<CheckoutCounter>().Any(In)) Add(Level.Warning, $"{n} ({kind}) has no checkout counter in it: customers can't pay until one's bought.", plot);
            var carts = All<CartNet>().Where(c => new SerializedObject(c).FindProperty("homeStore").objectReferenceValue == plot).ToList();
            if (carts.Count == 0) Add(Level.Warning, $"{n} ({kind}) has no cart of its own (a CartNet with Home Store = this store).", plot);
            foreach (var c in carts)
                if (!areaBounds[plot].Any(b => { var e = b; e.Expand(6f); return e.Contains(c.transform.position); }))
                    Add(Level.Note, $"{n}: its cart '{c.name}' starts far from the store.", c);
            var spawn = so.FindProperty("spawnPoint").objectReferenceValue as Transform;
            if (spawn == null) Add(Level.Note, $"{n} has no Spawn Point: players spawn in front of it, worked out automatically.", plot);
            var panels = so.FindProperty("wallPanels");
            if (panels == null || panels.arraySize == 0)
                Add(Level.Note, $"{n} has no Wall Panels: its walls can't be painted or take wall kits (Tools > Mall Sim > Stores > Make Wall Panels).", plot);
            else
                for (int i = 0; i < panels.arraySize; i++)
                    if (panels.GetArrayElementAtIndex(i).objectReferenceValue == null)
                    { Add(Level.Warning, $"{n}: Wall Panels has an empty slot (run Make Wall Panels again).", plot); break; }
        }

        // In reach of the customers' navmesh.
        foreach (var nav in All<CustomerNavMesh>())
        {
            var area = new SerializedObject(nav).FindProperty("area").objectReferenceValue as BoxCollider;
            if (area == null) continue;
            var nb = WorldBounds(area);
            if (!nb.Intersects(StoreBounds(plot))) Add(Level.Warning, $"{n} is outside the CustomerNavMesh area: customers can't walk there.", plot);
        }
    }

    private void CheckOnFloor(BoxCollider box, string what)
    {
        var b = WorldBounds(box);
        Vector3 from = new(b.center.x, b.min.y + 0.3f, b.center.z);
        var hits = Physics.RaycastAll(from, Vector3.down, 3f, ~0, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        foreach (var h in hits)
            if (h.collider != box && !(h.collider is BoxCollider bc && IsShapeBox(bc)) && h.distance < best) best = h.distance;
        if (best == float.MaxValue) { Add(Level.Warning, $"{what} has no floor under it.", box); return; }
        float gap = best - 0.3f; // + : the box starts above the floor; - : below it
        if (gap > 0.25f) Add(Level.Warning, $"{what} floats {gap:0.00} m above the floor.", box);
        else if (gap < -0.25f) Add(Level.Warning, $"{what} starts {-gap:0.00} m under the floor.", box);
    }

    private static readonly HashSet<BoxCollider> shapeBoxes = new();
    private static int shapeFrame = -1;

    // Area-like boxes (store areas, segments, shipment zones, docks): shapes, not floors.
    private static bool IsShapeBox(BoxCollider box)
    {
        if (shapeFrame != Time.frameCount)
        {
            shapeFrame = Time.frameCount;
            shapeBoxes.Clear();
            foreach (var p in All<StorePlot>())
            {
                foreach (var b in AreasOf(p)) shapeBoxes.Add(b);
                foreach (var b in Objects<BoxCollider>(new SerializedObject(p).FindProperty("shipmentZones"))) shapeBoxes.Add(b);
            }
            foreach (var d in All<LoadingDockZone>())
                foreach (var b in Objects<BoxCollider>(new SerializedObject(d).FindProperty("areas"))) shapeBoxes.Add(b);
        }
        return shapeBoxes.Contains(box);
    }

    // Shared volume (cubic meters).
    private static float Overlap(Bounds a, Bounds b)
    {
        float x = Mathf.Min(a.max.x, b.max.x) - Mathf.Max(a.min.x, b.min.x);
        float y = Mathf.Min(a.max.y, b.max.y) - Mathf.Max(a.min.y, b.min.y);
        float z = Mathf.Min(a.max.z, b.max.z) - Mathf.Max(a.min.z, b.min.z);
        return x > 0f && y > 0f && z > 0f ? x * y * z : 0f;
    }

    // How far apart (0: touching or overlapping).
    private static float Gap(Bounds a, Bounds b)
    {
        float x = Mathf.Max(0f, Mathf.Max(a.min.x - b.max.x, b.min.x - a.max.x));
        float y = Mathf.Max(0f, Mathf.Max(a.min.y - b.max.y, b.min.y - a.max.y));
        float z = Mathf.Max(0f, Mathf.Max(a.min.z - b.max.z, b.min.z - a.max.z));
        return Mathf.Sqrt(x * x + y * y + z * z);
    }
}
