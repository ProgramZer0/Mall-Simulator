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
///
/// Runs on the same wall that overlap or nearly touch are joined into one panel; panels meeting at a corner are
/// lengthened (or shortened) to where their faces cross, so no wall shows at corners; a door gets a panel over
/// it (from its top to the ceiling) that's painted along with the wall panel beside it.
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
        RefreshMeshColliders();
        Physics.SyncTransforms();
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
        // (And every other generated panel under the store: strips over openings aren't in its list.)
        foreach (var leftover in plot.GetComponentsInChildren<StoreWallPanel>(true))
            if (leftover != null && leftover.generated && !keep.Contains(leftover)) Undo.DestroyObjectImmediate(leftover.gameObject);
        Physics.SyncTransforms();

        // The store's boxes, and which segment's false walls each belongs to.
        var boxes = new List<(BoxCollider box, GameObject[] falseWalls)>();
        foreach (var b in Objects<BoxCollider>(so.FindProperty("baseAreas"))) boxes.Add((b, null));
        var segs = so.FindProperty("segments");
        var allFalse = new List<GameObject>();
        segmentOf.Clear();
        for (int i = 0; i < segs.arraySize; i++)
        {
            var seg = segs.GetArrayElementAtIndex(i);
            var fw = Objects<GameObject>(seg.FindPropertyRelative("falseWalls")).ToArray();
            allFalse.AddRange(fw);
            foreach (var w in fw) segmentOf[w] = i;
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

        var misses = new Dictionary<string, int>(); // why rays found no wall (for the log)
        void Miss(string why) => misses[why] = misses.TryGetValue(why, out int n) ? n + 1 : 1;
        Vector3? firstMissFrom = null, firstMissDir = null; // one ray that found nothing, to show what's along it
        var specs = new List<Spec>();
        var doors = new List<Spec>(); // headers to go over doors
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
                var doorSamples = new List<Sample>();
                // Where along this side the wall a run is on stops: On is a point on it, Off one that isn't (or is
                // another wall). Halved down to under a centimeter.
                float WallEdge(float onT, float offT, float wantDist, Vector3 wantNormal)
                {
                    for (int edgeStep = 0; edgeStep < 6; edgeStep++)
                    {
                        float edgeMid = (onT + offT) * 0.5f;
                        Vector3 edgeAt = a + along * edgeMid;
                        bool onWall = Cast(plot, edgeAt - outward * Inset, outward, Inset + Reach, areaColliders, storefront, out RaycastHit edgeHit, out _) &&
                                      Mathf.Abs(edgeHit.distance - Inset - wantDist) <= 0.04f && Vector3.Angle(edgeHit.normal, wantNormal) <= 8f;
                        if (onWall) onT = edgeMid; else offT = edgeMid;
                    }
                    return (onT + offT) * 0.5f;
                }
                for (float t = Step * 0.5f; t < len; t += Step)
                {
                    Vector3 p = a + along * t;
                    // Inside another of this store's boxes (and not a false wall): an inner side, no wall there.
                    bool inner = boxes.Any(o => o.box != null && o.box != box && Inside(o.box, p + outward * 0.05f));
                    if (!Cast(plot, p - outward * Inset, outward, Inset + Reach, areaColliders, storefront, out RaycastHit hit, out string why))
                    {
                        if (why == DoorWhy && !inner) doorSamples.Add(new Sample { side = s, t = t, dist = hit.distance - Inset, collider = hit.collider });
                        if (firstMissFrom == null && !inner && why.StartsWith("nothing hit")) { firstMissFrom = p - outward * Inset; firstMissDir = outward; }
                        Miss(why);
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
                    float dist = run.Average(r => r.dist);
                    // Its ends exactly where the wall stops (or steps in or out): between the last point on it and the
                    // next one (20 cm), not half way (a panel stuck out up to 10 cm past the end of the wall).
                    float t0 = run[0].t - Step * 0.5f, t1 = run[^1].t + Step * 0.5f;
                    if (t0 > 0f) t0 = WallEdge(run[0].t, run[0].t - Step, dist, run[0].normal);
                    if (t1 < len) t1 = WallEdge(run[^1].t, run[^1].t + Step, dist, run[^1].normal);
                    t0 = Mathf.Max(0f, t0); t1 = Mathf.Min(len, t1);
                    if (t1 - t0 < MinRun) continue;
                    var mid = run[run.Count / 2];
                    var runSpec = Spec.On(a, along, outward, t0, t1, dist, mid.collider, mid.falseWall);
                    runSpec.segment = mid.falseWall != null && segmentOf.TryGetValue(mid.falseWall, out int sg) ? sg : -1;
                    specs.Add(runSpec);
                }

                // Doors: a header over each, from the door's top up (its wall found just above it).
                for (int i = 0, ds = 0; i <= doorSamples.Count; i++)
                {
                    // (One door's points, even with a gap between its leaves or a post in the middle: up to 1.2 m apart.)
                    if (i < doorSamples.Count && (i == ds || doorSamples[i].t - doorSamples[i - 1].t <= 1.2f)) continue;
                    var run = doorSamples.GetRange(ds, i - ds);
                    ds = i;
                    if (run.Count == 0) continue;
                    float top = run.Max(r => DoorTop(r.collider));
                    float t0 = Mathf.Max(0f, run[0].t - Step * 0.5f), t1 = Mathf.Min(len, run[^1].t + Step * 0.5f);
                    Vector3 p = a + along * ((t0 + t1) * 0.5f);
                    // The wall above it: looked for from just over the door up (a new door can be shorter than the
                    // hole it's in). None at all (a hole up to the ceiling): the strip starts where the door is, and
                    // goes into the plane of the panels either side (Fit Header), if there are any.
                    float headerDist = run.Min(r => r.dist);
                    Collider headerWall = null;
                    for (float y = top + 0.15f; y < floorY + maxHeight - 0.05f; y += 0.1f)
                    {
                        p.y = y;
                        if (!Cast(plot, p - outward * Inset, outward, Inset + Reach, areaColliders, storefront, out RaycastHit above, out _)) continue;
                        headerDist = above.distance - Inset;
                        headerWall = above.collider;
                        break;
                    }
                    if (headerWall == null) Miss("a door with no wall found above it (strip made from the walls beside it)");
                    var header = Spec.On(a, along, outward, t0, t1, headerDist, headerWall != null ? headerWall : run[0].collider, null);
                    header.bottom = top - floorY;
                    doors.Add(header);
                }
            }
        }

        JoinRuns(specs);   // overlapping or nearly touching runs on the same wall: one panel
        MeetAtCorners(specs);
        foreach (var spec in specs) ReachAhead(spec, plot, areaColliders, allFalse); // up to the front wall (and anything else just past an end)
        // Again: a wall's two halves either side of a segment's false wall now meet in its middle, so they become
        // one panel, painted (and kitted) as one wall once the segment's bought.
        JoinRuns(specs);
        doors.RemoveAll(d => !FitHeader(d, specs, plot, areaColliders, floorY, maxHeight)); // no wall beside it: left alone
        // One strip per opening (two runs of door points could each make the same one, on top of each other).
        for (int i = doors.Count - 1; i > 0; i--)
            for (int j = 0; j < i; j++)
                if (Vector3.Distance(doors[i].f0, doors[j].f0) + Vector3.Distance(doors[i].f1, doors[j].f1) < 0.1f ||
                    Vector3.Distance(doors[i].f0, doors[j].f1) + Vector3.Distance(doors[i].f1, doors[j].f0) < 0.1f)
                { doors.RemoveAt(i); break; }
        // Bits of wall back inside an opening that got a strip (beside a recessed door): no panel of their own.
        foreach (var d in doors)
            specs.RemoveAll(s =>
            {
                if (Vector3.Angle(s.inward, d.inward) > 3f) return false;
                float behind = -d.Off(s.f0);
                if (behind < 0.08f || behind > 3f) return false;
                Vector3 dir = d.Along;
                float a0 = Vector3.Dot(Flat(s.f0 - d.f0), dir), a1 = Vector3.Dot(Flat(s.f1 - d.f0), dir);
                return Mathf.Min(a0, a1) > -0.1f && Mathf.Max(a0, a1) < d.Length + 0.1f;
            });

        // The sides of openings (a doorway's or a recessed door's jambs): a panel down each, from the wall's face
        // back to the door (or through the wall's thickness), painted with the wall it turns off.
        var openingSides = new Dictionary<Spec, Spec>(); // side → the wall panel it's painted with
        foreach (var spec in specs.ToList())
            for (int end = 0; end < 2; end++)
            {
                var side = OpeningSide(spec, end, plot, areaColliders);
                if (side == null) continue;
                // Only a side that runs right up to the ceiling (a gap in the wall, the wall beside a pillar). One with
                // wall over it (a doorway, a dock door's recess) is left bare.
                if (!ReachesCeiling(side, plot, areaColliders, floorY, maxHeight)) { Miss("an opening's side with wall over it (left bare)"); continue; }
                openingSides[side] = spec;
                specs.Add(side);
            }

        var made = new List<StoreWallPanel>();
        var madeFor = new Dictionary<Spec, StoreWallPanel>();
        foreach (var spec in specs)
        {
            var panel = MakePanel(plot, holder, spec, floorY, maxHeight, wallsLayer, frontMaterial, textureMeters);
            if (panel == null) { Miss("a run too low under the ceiling"); continue; }
            made.Add(panel);
            madeFor[spec] = panel;
        }
        int headers = 0;
        var madeStrips = new Dictionary<Spec, StoreWallPanel>();
        foreach (var d in doors)
        {
            var panel = MakePanel(plot, holder, d, floorY, maxHeight, wallsLayer, frontMaterial, textureMeters);
            if (panel == null) continue;
            headers++;
            panel.name = $"Wall Panel over door ({panel.length:0.0} m)";
            panel.overOpening = true;
            madeStrips[d] = panel;
        }

        // One wall: the panels either side of a door and the strip over it (and on along the wall, door after
        // door) are painted, and take a wall kit, as one: the longest panel is listed; the rest follow it.
        var group = new Dictionary<StoreWallPanel, StoreWallPanel>(); // panel → a panel of its wall (union-find)
        StoreWallPanel Root(StoreWallPanel p) { while (group.TryGetValue(p, out var up) && up != p) p = up; return p; }
        void Join(StoreWallPanel a, StoreWallPanel b)
        {
            if (a == null || b == null) return;
            // (Both listed, so both are counted as members of the wall below: the panel on a door's far side
            // never was, and kept its own paint.)
            if (!group.ContainsKey(a)) group[a] = a;
            if (!group.ContainsKey(b)) group[b] = b;
            var ra = Root(a); var rb = Root(b);
            if (ra != rb) group[ra] = rb;
        }
        foreach (var kv in madeStrips)
        {
            var d = kv.Key;
            group[kv.Value] = kv.Value;
            foreach (var side in new[] { d.left, d.right })
                if (side != null && madeFor.TryGetValue(side, out var p) && p.showWith == (d.leader != null && madeFor.TryGetValue(d.leader, out var l) ? l.showWith : null))
                    Join(kv.Value, p);
        }
        foreach (var kv in openingSides)
            if (madeFor.TryGetValue(kv.Key, out var sp) && madeFor.TryGetValue(kv.Value, out var wp)) { sp.name = $"Wall Panel side ({sp.length:0.0} m)"; Join(sp, wp); }
        // The end of a wall (a short panel, under a meter, with a corner at each end: a wall standing out into
        // the room): painted with the longer side it turns to, not on its own (it stayed unpainted between them).
        foreach (var kv in madeFor)
        {
            var e = kv.Key;
            if (e.Length > 1f || e.corner0 == null || e.corner1 == null) continue;
            var side = e.corner0.Length >= e.corner1.Length ? e.corner0 : e.corner1;
            if (side.segment == e.segment && madeFor.TryGetValue(side, out var sp)) Join(kv.Value, sp);
        }
        var walls = new Dictionary<StoreWallPanel, List<StoreWallPanel>>();
        foreach (var p in group.Keys.ToList()) { var r = Root(p); if (!walls.TryGetValue(r, out var w)) walls[r] = w = new List<StoreWallPanel>(); w.Add(p); }
        foreach (var members in walls.Values)
        {
            var lead = members.Where(m => !m.overOpening).OrderByDescending(m => m.length).FirstOrDefault();
            if (lead == null) { made.Add(members[0]); continue; } // (a strip with no panel beside it)
            float total = 0f;
            foreach (var m in members)
            {
                total += m.length;
                if (m == lead) continue;
                m.paintWith = lead;
                m.showWith = lead.showWith;
                made.Remove(m);
            }
            lead.wallLength = total; // the paint and kit fee: the whole wall
        }

        // The store's list: the kept ones, then the new.
        var list = keep.Concat(made).ToList();
        panelsProp.arraySize = list.Count;
        for (int i = 0; i < list.Count; i++) panelsProp.GetArrayElementAtIndex(i).objectReferenceValue = list[i];
        so.ApplyModifiedProperties();
        string missText = misses.Count == 0 ? "" :
            " Rays that found no wall: " + string.Join(", ", misses.OrderByDescending(m => m.Value).Select(m => $"{m.Value} {m.Key}")) + ".";
        if (boxes.Count == 0) missText = " It has no floor boxes (Base Areas / segment Areas) to search from.";
        string msg = $"[WallPanels] {plot.name}: {made.Count} panel(s) made ({headers} over doors), {keep.Count} kept.{missText}" +
                     $" (Floor at {floorY:0.00} m from its floor boxes; rays at {floorY + ChestHeight:0.00} m.)";
        if (made.Count + keep.Count == 0) Debug.LogWarning(msg, plot); else Debug.Log(msg, plot);
        if (firstMissFrom is Vector3 mf && firstMissDir is Vector3 md) LogAlongRay(plot, mf, md, Inset + Reach, areaColliders);
        return made.Count;
    }

    private const string DoorWhy = "a door";

    // Which segment each false wall of the store being made belongs to.
    private static readonly Dictionary<GameObject, int> segmentOf = new();

    // A panel to make: a stretch of wall, by the points at its ends on the panel's front face.
    private class Spec
    {
        public Vector3 f0, f1;       // ends, on the front face (chest height)
        public Vector3 inward;       // into the store
        public float bottom;         // above the floor (a header over a door: the door's top)
        public Collider wall;
        public GameObject falseWall;
        public Spec leader;          // a header: the panel it's painted with
        public Spec left, right;     // a header: the wall panels either side of its door
        public int segment = -1;     // on a segment's false wall: that segment (its false walls all go together)
        public bool met0, met1;      // its ends were joined to another panel at a corner
        public Spec corner0, corner1; // ...and which

        public Vector3 Along => (f1 - f0).normalized;
        public float Length => Vector3.Distance(f0, f1);

        public static Spec On(Vector3 a, Vector3 along, Vector3 outward, float t0, float t1, float dist, Collider wall, GameObject falseWall)
        {
            Vector3 face = outward * (dist - Thickness - FaceGap); // the panel's front, a little in front of the wall
            return new Spec { f0 = a + along * t0 + face, f1 = a + along * t1 + face, inward = -outward, wall = wall, falseWall = falseWall };
        }

        // How far a point is out of this panel's front plane (+: into the store).
        public float Off(Vector3 p) => Vector3.Dot(Flat(p - f0), inward);
    }

    private const float FaceGap = 0.003f;

    private static Vector3 Flat(Vector3 v) => new(v.x, 0f, v.z);

    // Runs on the same wall (same plane, same false wall) that overlap or nearly touch become one: two floor boxes
    // seeing the same wall made two panels on top of each other, and a pillar's edge left gaps.
    private static void JoinRuns(List<Spec> specs)
    {
        for (bool joined = true; joined;)
        {
            joined = false;
            for (int i = 0; i < specs.Count && !joined; i++)
            for (int j = i + 1; j < specs.Count && !joined; j++)
            {
                Spec x = specs[i], y = specs[j];
                // (Same segment, not just the same false wall: two false walls of one segment meeting in line,
                // like Store_21's, are one face and go together.)
                if (x.segment != y.segment || Vector3.Angle(x.inward, y.inward) > 3f) continue;
                if (Mathf.Abs(x.Off(y.f0)) > 0.05f || Mathf.Abs(x.Off(y.f1)) > 0.05f) continue;
                Vector3 dir = x.Along;
                float a0 = 0f, a1 = x.Length;
                float b0 = Vector3.Dot(Flat(y.f0 - x.f0), dir), b1 = Vector3.Dot(Flat(y.f1 - x.f0), dir);
                if (b0 > b1) (b0, b1) = (b1, b0);
                if (b0 > a1 + 0.3f || b1 < a0 - 0.3f) continue; // apart
                float lo = Mathf.Min(a0, b0), hi = Mathf.Max(a1, b1);
                Vector3 origin = x.f0;
                x.f0 = origin + dir * lo;
                x.f1 = origin + dir * hi;
                specs.RemoveAt(j);
                joined = true;
            }
        }
    }

    // Two panels meeting at a corner (ends within 60 cm, walls at an angle): both ends go to where their front
    // faces cross, so an outside corner is closed and an inside one doesn't leave one wall's edge showing.
    private static void MeetAtCorners(List<Spec> specs)
    {
        for (int i = 0; i < specs.Count; i++)
        for (int j = i + 1; j < specs.Count; j++)
        {
            Spec x = specs[i], y = specs[j];
            // A wall and a segment's false wall across it aren't a corner: the wall runs on into the false wall
            // (Reach Ahead) so it's covered where the false wall stood once the segment's bought. Joining them
            // here stopped it at the false wall's face and left a gap as wide as the false wall.
            if (x.segment != y.segment) continue;
            float angle = Vector3.Angle(x.Along, y.Along);
            if (angle < 20f || angle > 160f) continue;
            for (int ex = 0; ex < 2; ex++)
            for (int ey = 0; ey < 2; ey++)
            {
                Vector3 px = ex == 0 ? x.f0 : x.f1, py = ey == 0 ? y.f0 : y.f1;
                if (Vector3.Distance(Flat(px), Flat(py)) > 0.6f) continue;
                if (!Cross(x.f0, x.Along, y.f0, y.Along, out Vector3 at)) continue;
                if (Vector3.Distance(Flat(at), Flat(px)) > 0.8f || Vector3.Distance(Flat(at), Flat(py)) > 0.8f) continue;
                // A couple of millimeters past where they cross: each one's end then sits just proud of the
                // other's face instead of in the same plane (which flickered as a dark seam down the corner).
                Vector3 xOut = (ex == 0 ? -x.Along : x.Along) * 0.002f, yOut = (ey == 0 ? -y.Along : y.Along) * 0.002f;
                at.y = px.y;
                if (ex == 0) { x.f0 = at + xOut; x.met0 = true; x.corner0 = y; } else { x.f1 = at + xOut; x.met1 = true; x.corner1 = y; }
                at.y = py.y;
                if (ey == 0) { y.f0 = at + yOut; y.met0 = true; y.corner0 = x; } else { y.f1 = at + yOut; y.met1 = true; y.corner1 = x; }
            }
        }
    }

    // An end that didn't meet another panel goes on to whatever's just past it (within 60 cm), facing back:
    // the rays stop a step short of the storefront (it's left out), which left a gap at every store's front.
    private static void ReachAhead(Spec spec, StorePlot plot, HashSet<Collider> areas, List<GameObject> falseWalls)
    {
        Vector3 dir = spec.Along;
        for (int end = 0; end < 2; end++)
        {
            if (end == 0 ? spec.met0 : spec.met1) continue;
            Vector3 from = end == 0 ? spec.f0 : spec.f1;
            Vector3 way = end == 0 ? -dir : dir;
            // Ending at (or in) a segment's false wall: on to its middle, so once the segment's bought (and the
            // false wall gone) the wall's covered where it stood; the panel from the other room comes to the
            // middle too. (The ray below can't find a false wall the end is already inside.)
            if (spec.falseWall == null && ToFalseWallMiddle(from, way, falseWalls, out Vector3 middle))
            {
                if (end == 0) spec.f0 = middle; else spec.f1 = middle;
                continue;
            }
            from -= way * 0.05f; // from just inside the panel
            foreach (var hit in Physics.RaycastAll(from, way, 0.65f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
            {
                var col = hit.collider;
                if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
                if (Vector3.Dot(hit.normal, way) > -0.5f) break; // something side-on: leave it
                Vector3 to = hit.point;
                // A segment's false wall across the end of a wall (not a panel on one): on to its middle, so once
                // the segment's bought (and the false wall gone) the wall's covered where it stood. The panel
                // from the other side comes to the middle too.
                if (spec.falseWall == null && falseWalls.Any(w => w != null && col.transform.IsChildOf(w.transform)))
                {
                    const float beyond = 3f;
                    if (col.Raycast(new Ray(hit.point + way * beyond, -way), out RaycastHit far, beyond + 0.01f))
                        to += way * (Mathf.Clamp(beyond - far.distance, 0f, 2f) * 0.5f);
                }
                to.y = from.y;
                if (end == 0) spec.f0 = to; else spec.f1 = to;
                break;
            }
        }
    }

    // The side of an opening at a panel's free end: the wall turning back from the panel's face (a doorway's jamb,
    // the side of a recess a door is set into). Found with short rays across the end, stepping back from the face
    // until the side ends (the wall's back) or the door is reached. Null: nothing there (a corner, a pillar, more
    // wall, or less than 8 cm of it).
    private static Spec OpeningSide(Spec spec, int end, StorePlot plot, HashSet<Collider> areas)
    {
        if (spec.falseWall != null || (end == 0 ? spec.met0 : spec.met1)) return null;
        Vector3 e = end == 0 ? spec.f0 : spec.f1;
        Vector3 way = end == 0 ? -spec.Along : spec.Along; // past the end, into the opening
        Vector3 back = -spec.inward;                         // into the wall
        const float Past = 0.3f;
        // A door anywhere back in the opening (past the end, up to 3 m in): a door's way in, its sides left bare.
        foreach (var hit in Physics.RaycastAll(e + way * Past + spec.inward * 0.1f, back, 3.1f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
        {
            var col = hit.collider;
            if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
            if (col.GetComponentInParent<DoorMotion>() != null) return null;
            break;
        }
        float depth = 0f;
        Vector3 front = default;
        bool any = false;
        for (float k = 0.03f; k < 1.5f; k += 0.05f)
        {
            Vector3 at = e + back * k;
            // The door (its leaves across the opening): the side stops there.
            bool door = false;
            foreach (var hit in Physics.RaycastAll(at + way * 0.02f, way, 4f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
            {
                var col = hit.collider;
                if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
                door = col.GetComponentInParent<DoorMotion>() != null;
                break;
            }
            if (door) return null; // a door's recess: its sides are left as they are (Caleb: no panels in there)
            // The side itself: facing into the opening, right at the end.
            bool found = false;
            foreach (var hit in Physics.RaycastAll(at + way * Past, -way, Past + 0.1f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
            {
                var col = hit.collider;
                if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
                if (col.GetComponentInParent<DoorMotion>() != null || col.GetComponentInParent<BuiltWallPiece>() != null ||
                    Vector3.Dot(hit.normal, way) < 0.7f) break;
                var cut = col.GetComponentInParent<CuttableWall>();
                if (cut != null && cut.IsStorefront) break; // (the storefront's own edge: left as it is)
                if (Mathf.Abs(hit.distance - Past) > 0.1f) break; // not at this end
                found = true;
                Vector3 face = hit.point + way * (Thickness + FaceGap);
                face.y = e.y;
                if (!any) { front = face - back * k; any = true; } // (level with the wall's face)
                depth = k + 0.025f;
                break;
            }
            if (!found) break;
        }
        if (!any || depth < 0.08f) return null;
        return new Spec { f0 = front, f1 = front + back * depth, inward = way, wall = spec.wall, segment = spec.segment };
    }

    // Does a side panel go all the way up to the ceiling? (Rays up from in front of it, at its middle and both ends:
    // the lowest thing over it that isn't the ceiling's height means wall over the opening.)
    private const float SideCeilingSlack = 0.4f;
    private static bool ReachesCeiling(Spec side, StorePlot plot, HashSet<Collider> areas, float floorY, float maxHeight)
    {
        foreach (float f in new[] { 0.15f, 0.5f, 0.85f })
        {
            Vector3 p = Vector3.Lerp(side.f0, side.f1, f) + side.inward * 0.15f;
            p.y = floorY + 1f;
            foreach (var hit in Physics.RaycastAll(p, Vector3.up, maxHeight + 1f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
            {
                var col = hit.collider;
                if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
                if (hit.point.y < floorY + maxHeight - SideCeilingSlack) return false;
                break;
            }
        }
        return true;
    }

    // A false wall right at (or just past, within 70 cm) this end, across it: where the end would be at its middle.
    private static bool ToFalseWallMiddle(Vector3 end, Vector3 way, List<GameObject> falseWalls, out Vector3 middle)
    {
        middle = end;
        foreach (var w in falseWalls)
        {
            if (w == null) continue;
            foreach (var col in w.GetComponentsInChildren<Collider>(true))
            {
                if (col.isTrigger || !col.enabled) continue;
                var b = col.bounds;
                bool there = false;
                for (float k = -0.05f; k <= 0.7f && !there; k += 0.05f) there = b.Contains(end + way * k);
                if (!there) continue;
                // Its middle along this way (half way through it, from the face this end meets).
                float near = float.MaxValue, far = float.MinValue;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                    float d = Vector3.Dot(corner - end, way);
                    near = Mathf.Min(near, d);
                    far = Mathf.Max(far, d);
                }
                float toMiddle = (near + far) * 0.5f;
                if (toMiddle < -0.05f || toMiddle > 0.8f) continue;
                middle = end + way * toMiddle;
                return true;
            }
        }
        return false;
    }

    // Where two lines cross (on the floor plane).
    private static bool Cross(Vector3 p, Vector3 d, Vector3 q, Vector3 e, out Vector3 at)
    {
        at = p;
        float den = d.x * e.z - d.z * e.x;
        if (Mathf.Abs(den) < 1e-4f) return false;
        Vector3 w = q - p;
        float t = (w.x * e.z - w.z * e.x) / den;
        at = p + d * t;
        return true;
    }

    // A door's strip goes where the wall is missing above it: in the plane of the panels either side (not back
    // where the door is, which can be set into the wall), from their ends, and from the lowest point there's
    // wall in that plane above the opening (found with rays straight in) up to the ceiling. Painted with one of
    // them. No panels either side (a door back in a recess): no strip.
    private static bool FitHeader(Spec header, List<Spec> specs, StorePlot plot, HashSet<Collider> areas, float floorY, float maxHeight)
    {
        Vector3 dir = header.Along, o0 = header.f0;
        float length = header.Length;
        // The panel ends near the door's edges (same way round, from level with the door to 2.5 m in front)...
        var near = new List<(Spec s, Vector3 end, float along, float depth)>();
        foreach (var s in specs)
        {
            if (Vector3.Angle(s.inward, header.inward) > 3f) continue;
            float depth = header.Off(s.f0); // how far in front of the door this panel is
            if (depth < -0.08f || depth > 2.5f) continue;
            foreach (var end in new[] { s.f0, s.f1 })
            {
                float along = Vector3.Dot(Flat(end - o0), dir);
                if ((along <= 0.05f && along > -2f) || (along >= length - 0.05f && along < length + 2f)) near.Add((s, end, along, depth));
            }
        }
        if (near.Count == 0) return false; // no wall panel either side (a door back in a recess): nothing
        // ...only the ones in the wall's own plane (the front-most): not bits of wall back inside a recess, which
        // put one end of the strip back there and the other in the wall (a slanted strip, half in the wall).
        float front = near.Max(n => n.depth);
        Spec left = null, right = null;
        Vector3 leftEnd = default, rightEnd = default;
        float bestLeft = float.MaxValue, bestRight = float.MaxValue;
        foreach (var n in near)
        {
            if (front - n.depth > 0.05f) continue;
            if (n.along < length * 0.5f) { if (-n.along < bestLeft) { bestLeft = -n.along; left = n.s; leftEnd = n.end; } }
            else if (n.along - length < bestRight) { bestRight = n.along - length; right = n.s; rightEnd = n.end; }
        }
        var plane = left ?? right;
        if (plane == null) return false;

        // Into the wall's plane, between the panels either side.
        float shift = header.Off(plane.f0);
        header.f0 += header.inward * shift;
        header.f1 += header.inward * shift;
        if (left != null) header.f0 = new Vector3(leftEnd.x, header.f0.y, leftEnd.z);
        if (right != null) header.f1 = new Vector3(rightEnd.x, header.f1.y, rightEnd.z);
        header.leader = plane;
        header.left = left;
        header.right = right;

        // Its bottom: the lowest height (from a meter up) where the wall is there in that plane.
        Vector3 mid = (header.f0 + header.f1) * 0.5f;
        float bottom = -1f;
        for (float y = 1f; y < maxHeight - 0.05f; y += 0.05f)
        {
            Vector3 from = new Vector3(mid.x, floorY + y, mid.z) + header.inward * 0.6f;
            foreach (var hit in Physics.RaycastAll(from, -header.inward, 0.8f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
            {
                var col = hit.collider;
                if (areas.Contains(col) || col.GetComponentInParent<StoreWallPanel>() != null || IsThingInStore(col, plot)) continue;
                if (col.GetComponentInParent<DoorMotion>() != null) break; // the door itself (even flush with the wall): not wall
                if (hit.distance < 0.6f + Thickness + FaceGap + 0.06f) bottom = y; // wall right there, in the plane
                break;
            }
            if (bottom >= 0f) break;
        }
        float doorTop = header.bottom; // (set from the door when the header was made)
        if (bottom < 0f)
        {
            // No wall above it in that plane at all (the hole goes up to the ceiling): still covered, from the door
            // up, when there's wall either side of it.
            if (left == null || right == null || doorTop <= 0f) { header.bottom = maxHeight; return false; }
            header.bottom = doorTop;
            return true;
        }
        header.bottom = bottom; // (from where the wall starts: down to the door's top hung into a recess, too low)
        return true;
    }

    // The top of a door (world height): its colliders and its model (a frame often has no collider), as it's set
    // in the scene.
    private static float DoorTop(Collider c)
    {
        var door = c != null ? c.GetComponentInParent<DoorMotion>() : null;
        if (door == null) return c != null ? c.bounds.max.y : 0f;
        float top = float.MinValue;
        foreach (var col in door.GetComponentsInChildren<Collider>(true)) if (!col.isTrigger) top = Mathf.Max(top, col.bounds.max.y);
        foreach (var r in door.GetComponentsInChildren<Renderer>(true))
            if (r is MeshRenderer || r is SkinnedMeshRenderer) top = Mathf.Max(top, r.bounds.max.y);
        return top > float.MinValue ? top : c.bounds.max.y;
    }

    private static StoreWallPanel MakePanel(StorePlot plot, Transform holder, Spec spec, float floorY, float maxHeight, int layer,
                                            Material material, float textureMeters)
    {
        float length = spec.Length;
        if (length < 0.05f) return null;
        Vector3 inward = spec.inward;
        Vector3 frontMid = (spec.f0 + spec.f1) * 0.5f;
        float bottom = Mathf.Max(0f, spec.bottom);
        // Up to the ceiling just in front of the wall.
        float top = maxHeight;
        Vector3 upFrom = new(frontMid.x, floorY + bottom + 0.3f, frontMid.z);
        upFrom += inward * 0.15f;
        foreach (var hit in Physics.RaycastAll(upFrom, Vector3.up, maxHeight + 1f, ~0, QueryTriggerInteraction.Ignore).OrderBy(x => x.distance))
        {
            if (IsThingInStore(hit.collider, plot) || hit.collider.GetComponentInParent<StoreWallPanel>() != null) continue;
            top = Mathf.Min(maxHeight, hit.point.y - floorY);
            break;
        }
        float height = top - bottom;
        if (height < (spec.bottom > 0f ? 0.1f : 0.5f)) return null;

        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Undo.RegisterCreatedObjectUndo(go, "Make Wall Panels");
        go.name = $"Wall Panel ({length:0.0} m)";
        if (layer >= 0) go.layer = layer;
        go.transform.SetParent(holder, false);
        Vector3 center = new Vector3(frontMid.x, floorY + bottom + height * 0.5f, frontMid.z) - inward * (Thickness * 0.5f);
        go.transform.SetPositionAndRotation(center, Quaternion.LookRotation(inward, Vector3.up)); // +Z into the store
        go.transform.localScale = Vector3.one;
        var s = holder.lossyScale;
        go.transform.localScale = new Vector3(length / s.x, height / s.y, Thickness / s.z);
        GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.BatchingStatic | // (not Contribute GI: the panel's mesh has no lightmap UVs; lit by probes)
                                                   StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic |
                                                   StaticEditorFlags.ReflectionProbeStatic);

        // The front wall's material, or else looks like the wall it covers.
        Renderer wallRenderer = null;
        if (spec.wall != null)
        {
            wallRenderer = spec.wall.GetComponent<Renderer>();
            if (wallRenderer == null) wallRenderer = spec.wall.GetComponentInParent<Renderer>();
        }
        var r = go.GetComponent<MeshRenderer>();
        if (material != null) r.sharedMaterial = material;
        else if (wallRenderer != null && wallRenderer.sharedMaterial != null) r.sharedMaterial = wallRenderer.sharedMaterial;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.TwoSided; // (blocks light from either side)

        var panel = go.AddComponent<StoreWallPanel>();
        panel.generated = true;
        panel.length = length;
        panel.showWith = spec.falseWall;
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
        // Faces hit from behind count too (a wall whose faces point the wrong way, a mirrored scale in Blender): its
        // hit is turned to face into the store.
        bool backfaces = Physics.queriesHitBackfaces;
        Physics.queriesHitBackfaces = true;
        RaycastHit[] found;
        try { found = Physics.RaycastAll(from, dir, distance, ~0, QueryTriggerInteraction.Ignore); }
        finally { Physics.queriesHitBackfaces = backfaces; }
        foreach (var hit in found.OrderBy(x => x.distance))
        {
            var col = hit.collider;
            if (areas.Contains(col)) continue;
            if (col.GetComponentInParent<StoreWallPanel>() != null) continue;
            var cut = col.GetComponentInParent<CuttableWall>();
            if (cut != null && (storefront.Contains(cut) || cut.IsStorefront)) { why = "the storefront"; return false; }
            if (col.GetComponentInParent<DoorMotion>() != null) { why = DoorWhy; wall = hit; return false; }
            if (col.GetComponentInParent<BuiltWallPiece>() != null) { why = "a built wall"; return false; }
            if (IsThingInStore(col, plot)) continue; // shelves and things in front of the wall: look past them
            var faced = hit;
            if (Vector3.Dot(hit.normal, dir) > 0.7f) faced.normal = -hit.normal; // hit from behind: its face points out
            if (Vector3.Dot(faced.normal, dir) > -0.7f) { why = "a surface not facing into the store"; continue; }
            wall = faced;
            return true;
        }
        return false;
    }

    // One ray that found no wall: everything along it (any layer, triggers too) and why each didn't count.
    private static void LogAlongRay(StorePlot plot, Vector3 from, Vector3 dir, float distance, HashSet<Collider> areas)
    {
        bool backfaces = Physics.queriesHitBackfaces;
        Physics.queriesHitBackfaces = true;
        RaycastHit[] hits;
        try { hits = Physics.RaycastAll(from, dir, distance + 3f, ~0, QueryTriggerInteraction.Collide); }
        finally { Physics.queriesHitBackfaces = backfaces; }
        System.Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
        var sb = new System.Text.StringBuilder($"[WallPanels] {plot.name}: a ray that found no wall, from {from} going {dir} " +
                                               $"(it looks {distance:0.0} m; shown to {distance + 3f:0.0} m) passes ");
        if (hits.Length == 0) sb.Append("nothing at all");
        // Each Mesh Collider tested on its own (not through the physics scene): one that's hit this way but not above
        // isn't in the physics scene; one with no mesh, or an empty one, can't be hit at all.
        var ray = new Ray(from, dir);
        foreach (var mc in Object.FindObjectsByType<MeshCollider>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (mc == null) continue;
            Bounds near = mc.bounds; // (none for a collider with no mesh or turned off: its renderer's)
            if (near.size == Vector3.zero && mc.TryGetComponent(out Renderer rend)) near = rend.bounds;
            if (!near.IntersectRay(ray, out float enter) || enter > distance + 3f) continue;
            if (System.Array.Exists(hits, h => h.collider == mc)) continue;
            var mesh = mc.sharedMesh;
            var filter = mc.GetComponent<MeshFilter>();
            string state = !mc.gameObject.activeInHierarchy ? "its object is turned off"
                         : !mc.enabled ? "it's disabled"
                         : mesh == null ? $"its Mesh is None{(filter != null && filter.sharedMesh != null ? $" (the Mesh Filter has '{filter.sharedMesh.name}')" : "")}"
                         : mesh.vertexCount == 0 ? $"its mesh '{mesh.name}' is empty"
                         : $"mesh '{mesh.name}' ({mesh.vertexCount} verts, readable {mesh.isReadable})";
            RaycastHit dh = default;
            bool direct = mc.enabled && mc.gameObject.activeInHierarchy && mesh != null && mc.Raycast(ray, out dh, distance + 3f);
            sb.Append($"\n  NOT HIT: Mesh Collider '{mc.name}' (layer '{LayerMask.LayerToName(mc.gameObject.layer)}'): {state}" +
                      (direct ? $"; tested on its own it IS hit at {dh.distance:0.00} m, so the physics scene doesn't have it" : "; tested on its own: no hit either"));
        }
        foreach (var h in hits)
        {
            var c = h.collider;
            string why = h.distance > distance ? "past where it looks (the wall's too far out from the floor box)"
                       : c.isTrigger ? "a trigger" : areas.Contains(c) ? "a store's area box"
                       : c.GetComponentInParent<StoreWallPanel>() != null ? "a wall panel"
                       : IsThingInStore(c, plot) ? "something in the store (looked past)"
                       : Mathf.Abs(Vector3.Dot(h.normal, dir)) < 0.7f ? "a surface not facing into the store"
                       : "should count";
            bool behind = Vector3.Dot(h.normal, dir) > 0f;
            sb.Append($"\n  {h.distance:0.00} m: '{c.name}' ({c.GetType().Name}, layer '{LayerMask.LayerToName(c.gameObject.layer)}')" +
                      $"{(behind ? " FROM BEHIND (its faces point away from the store)" : "")}: {why}");
        }
        Debug.LogWarning(sb.ToString(), plot);
    }

    // Mesh Colliders keep the shape they were built with: after the model's re-imported (the map .blend updated), one
    // can be left with stale or no shape in the physics scene until its mesh is set again. Sets every scene Mesh
    // Collider's mesh again (the same mesh: nothing in the scene changes), and fills in a missing one from its Mesh
    // Filter. Used by the wall panel maker and Mall Setup before they cast rays.
    public static void RefreshMeshColliders()
    {
        int refreshed = 0, filled = 0;
        foreach (var mc in Object.FindObjectsByType<MeshCollider>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (mc == null || EditorUtility.IsPersistent(mc) || mc.GetComponentInParent<NetworkObject>() != null) continue;
            var mesh = mc.sharedMesh;
            if (mesh == null)
            {
                var filter = mc.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                Undo.RecordObject(mc, "Fill in Mesh Collider mesh");
                mc.sharedMesh = filter.sharedMesh;
                EditorUtility.SetDirty(mc);
                Debug.Log($"[WallPanels] Mesh Collider on '{mc.name}' had no mesh: set to its Mesh Filter's '{filter.sharedMesh.name}'.", mc);
                filled++;
                continue;
            }
            mc.sharedMesh = null;
            mc.sharedMesh = mesh;
            refreshed++;
        }
        if (filled > 0) Debug.Log($"[WallPanels] Filled in {filled} Mesh Collider(s) with no mesh (save the scene).");
        if (refreshed > 0) Debug.Log($"[WallPanels] Rebuilt {refreshed} Mesh Collider(s) in the physics scene.");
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
