using System.Collections.Generic;
using System.Text;
using UnityEngine;

/// <summary>
/// Hides the skin under what a body is wearing, worked out from the meshes themselves (no Covers to set, and a
/// shirt of any shape hides just what it covers).
///
/// How: with the body as it's modeled (the meshes' own shape, before any animation), a short ray goes out from
/// each skin triangle (its middle and near each corner). If every one of them meets the clothing within Reach,
/// that triangle is under the clothing. Worked out once per skin mesh and piece of clothing, then kept.
/// Wearing something gives the skin a copy of its mesh without the covered triangles: nothing's hidden in a
/// shader or every frame, the triangles just aren't drawn. Copies are kept by outfit, so bodies dressed the same
/// share one.
///
/// The skin and clothing meshes need Read/Write turned on (model import settings → Model → Read/Write).
/// </summary>
public static class SkinCover
{
    /// <summary>Clothing up to this far outside the skin covers it (meters). Bigger hides more near the edges.</summary>
    public static float Reach = 0.04f;
    /// <summary>Or up to this far inside it (clothing that dips into the skin in places).</summary>
    public static float Inside = 0.01f;

    private const float Cell = 0.05f; // the clothing's triangles sorted into 5 cm cubes, so a ray tries only nearby ones

    /// <summary>A dress or skirt (Covers Inside): skin this far in from it, straight out from the body, is inside it.</summary>
    public static float InsideReach = 0.45f;
    /// <summary>
    /// The edge of what's hidden is kept: this many rings of skin triangles in from it stay drawn (0: none), so no
    /// gap shows at a hem or a cuff (looking up a sleeve, say). Where two pieces meet (a shirt over pants) nothing
    /// is kept: it's only the edge of everything worn.
    /// </summary>
    public static int EdgeRings = 1;
    /// <summary>Log what's hidden (PlayerBody's Log Skin).</summary>
    public static bool Log;

    private static readonly Dictionary<(int, int, bool), byte[]> coverage = new(); // (skin mesh, clothing mesh, inside) → each triangle's covered points

    /// <summary>A triangle's middle and its three corners (bits 0-3): all under something worn = hidden.</summary>
    public const byte AllPoints = 15;
    private static readonly Dictionary<string, Mesh> shown = new();          // outfit → the skin's mesh without them
    private static readonly Dictionary<Renderer, Mesh> own = new();          // a skin renderer's own mesh
    private static readonly HashSet<Mesh> warned = new();

    /// <summary>
    /// Show a skin renderer with the triangles under these clothing renderers taken out (none: its whole mesh).
    /// Root: the model they're all on. False if it can't (meshes without Read/Write): the skin is left whole.
    /// </summary>
    public static bool Apply(Renderer skin, Transform root, IReadOnlyList<Renderer> clothing) =>
        Apply(skin, root, clothing, float.NegativeInfinity);

    /// <summary>
    /// The same, and every skin triangle lower than Hide Below (a height in the model's space: a long dress's hem,
    /// so the feet under it are hidden too).
    /// </summary>
    public static bool Apply(Renderer skin, Transform root, IReadOnlyList<Renderer> clothing, float hideBelow) =>
        Apply(skin, root, clothing, hideBelow, null);

    /// <summary>
    /// The same; clothing in Inside (a dress, a skirt) hides all the skin inside it, not just where it's tight (legs
    /// in a long skirt, which it hangs well away from).
    /// </summary>
    public static bool Apply(Renderer skin, Transform root, IReadOnlyList<Renderer> clothing, float hideBelow, ICollection<Renderer> inside)
    {
        if (skin == null || root == null) return false;
        if (own.Count > 256) Prune(); // (customers come and go: forget the ones gone)
        if (!own.TryGetValue(skin, out var whole) || whole == null)
        {
            whole = MeshOf(skin);
            if (whole == null) return false;
            own[skin] = whole;
        }
        if (!Readable(whole)) { SetMesh(skin, whole); return false; }

        Matrix4x4 skinToRoot = FrameOf(skin, root);
        var covered = new bool[TriangleCount(whole)];
        var ids = new List<int>();
        bool any = false;
        var points = new byte[covered.Length]; // each triangle's points under something worn (any piece)
        StringBuilder log = Log ? new StringBuilder() : null;
        if (clothing != null)
            foreach (var r in clothing)
            {
                var cloth = MeshOf(r);
                if (cloth == null) continue;
                bool isInside = inside != null && inside.Contains(r);
                var key = (whole.GetInstanceID(), cloth.GetInstanceID(), isInside);
                if (!coverage.TryGetValue(key, out var under))
                {
                    // Baked in the editor (Bake Skin Cover); else worked out here, once.
                    if (Baked(key, covered.Length, out under)) log?.Append(" (baked)");
                    else
                    {
                        if (!Readable(cloth)) { log?.Append($" {r.name}: not baked and not readable;"); continue; }
                        under = Work(whole, skinToRoot, cloth, ClothFrame(r, root, skinToRoot), isInside);
                    }
                    coverage[key] = under;
                }
                int n = 0;
                for (int t = 0; t < covered.Length; t++)
                {
                    points[t] |= under[t];
                    if (under[t] == AllPoints) n++;
                }
                log?.Append($" {r.name}{(isInside ? " (inside)" : "")}: {n};");
                ids.Add(cloth.GetInstanceID() * (isInside ? -1 : 1));
            }
        // Hidden where every point of a triangle is under something: a waist half under the shirt and half under
        // the shorts is hidden, though neither covers it all.
        for (int t = 0; t < covered.Length; t++)
            if (points[t] == AllPoints) { covered[t] = true; any = true; }
        if (any && EdgeRings > 0) KeepEdge(whole, covered, EdgeRings);
        if (!float.IsNegativeInfinity(hideBelow))
        {
            var v = whole.vertices;
            var tris = whole.triangles;
            for (int t = 0; t < covered.Length && t * 3 + 2 < tris.Length; t++)
            {
                float y = (skinToRoot.MultiplyPoint3x4(v[tris[t * 3]]).y + skinToRoot.MultiplyPoint3x4(v[tris[t * 3 + 1]]).y +
                           skinToRoot.MultiplyPoint3x4(v[tris[t * 3 + 2]]).y) / 3f;
                if (y < hideBelow) { covered[t] = true; any = true; }
            }
        }
        if (log != null)
        {
            int hidden = 0;
            foreach (bool c in covered) if (c) hidden++;
            Debug.Log($"[SkinCover] {skin.name} ({whole.name}, {covered.Length} triangles): {hidden} hidden." +
                      (log.Length > 0 ? " By piece:" + log : " Nothing worn over it.") +
                      (float.IsNegativeInfinity(hideBelow) ? "" : $" Below {hideBelow:0.00} m hidden too."), skin);
        }
        if (!any) { SetMesh(skin, whole); return true; }

        ids.Sort();
        var sb = new StringBuilder().Append(whole.GetInstanceID());
        foreach (int id in ids) sb.Append('+').Append(id);
        if (!float.IsNegativeInfinity(hideBelow)) sb.Append("_below").Append(Mathf.RoundToInt(hideBelow * 100f));
        sb.Append("_r").Append(EdgeRings);
        string outfit = sb.ToString();
        if (!shown.TryGetValue(outfit, out var mesh) || mesh == null)
            shown[outfit] = mesh = Without(whole, covered);
        SetMesh(skin, mesh);
        return true;
    }

    private static readonly Dictionary<(int, int), float> lowest = new(); // (mesh, renderer) → its lowest point

    /* ---------- baked in the editor (SkinCoverBake) ---------- */

    /// <summary>Use Resources/SkinCoverBake when there is one (off: always work it out at runtime).</summary>
    public static bool UseBake = true;
    private static bool bakeLoaded;
    private static readonly Dictionary<(int, int, bool), SkinCoverBake.Entry> bakedCover = new();
    private static readonly Dictionary<int, float> bakedHems = new(); // clothing mesh → its lowest point

    private static void LoadBake()
    {
        if (bakeLoaded) return;
        bakeLoaded = true;
        if (!UseBake) return;
        var bake = Resources.Load<SkinCoverBake>("SkinCoverBake");
        if (bake == null) return;
        if (bake.version < SkinCoverBake.CurrentVersion)
        {
            // Made the older way (each piece from its own object): worked out here instead until it's baked again.
            Debug.LogWarning("[SkinCover] The Skin Cover bake is out of date (made an older way): not used. Tools → Mall Sim → " +
                             "Characters → Bake Skin Cover.", bake);
            return;
        }
        foreach (var e in bake.entries)
            if (e != null && e.skin != null && e.cloth != null)
                bakedCover[(e.skin.GetInstanceID(), e.cloth.GetInstanceID(), e.inside)] = e;
        foreach (var h in bake.hems)
            if (h != null && h.cloth != null) bakedHems[h.cloth.GetInstanceID()] = h.lowest;
    }

    /// <summary>Forget the loaded bake (the editor, after baking again).</summary>
    public static void ForgetBake()
    {
        bakeLoaded = false;
        bakedCover.Clear();
        bakedHems.Clear();
        coverage.Clear();
        shown.Clear();
        lowest.Clear();
    }

    private static bool Baked((int, int, bool) key, int triangles, out byte[] under)
    {
        under = null;
        LoadBake();
        if (!bakedCover.TryGetValue(key, out var e) || e.triangles != triangles) return false;
        under = SkinCoverBake.UnpackPoints(e, triangles);
        return true;
    }

    /// <summary>
    /// Editor (Bake Skin Cover): the triangles of the skin a piece covers, worked out as at runtime. Both meshes
    /// readable (the baker makes readable copies), in their body model's space through the matrices.
    /// </summary>
    public static byte[] Compute(Mesh skin, Matrix4x4 skinToRoot, Mesh cloth, Matrix4x4 clothToRoot, bool inside) =>
        Work(skin, skinToRoot, cloth, clothToRoot, inside);

    /// <summary>The lowest point of a piece of clothing as modeled (its hem), as a height in the model's space.</summary>
    public static float LowestPoint(Renderer r, Transform root)
    {
        var mesh = MeshOf(r);
        if (mesh == null || root == null) return float.NegativeInfinity;
        var key = (mesh.GetInstanceID(), r.GetInstanceID());
        if (lowest.TryGetValue(key, out float y)) return y;
        LoadBake();
        if (bakedHems.TryGetValue(mesh.GetInstanceID(), out y)) return lowest[key] = y;
        if (!mesh.isReadable) return float.NegativeInfinity;
        var skin = SkinOn(root);
        var m = ClothFrame(r, root, skin != null ? FrameOf(skin, root) : FrameOf(r, root));
        y = float.PositiveInfinity;
        foreach (var v in mesh.vertices) y = Mathf.Min(y, m.MultiplyPoint3x4(v).y);
        if (float.IsPositiveInfinity(y)) y = float.NegativeInfinity;
        return lowest[key] = y;
    }

    /// <summary>
    /// Clothing on a body model is modeled in the same place as its Body (one FBX, every mesh with the same transform),
    /// so it's worked out in the Body's frame, not from where each piece's object is right now. (With Optimize Game
    /// Objects, Unity moves each skinned mesh's object with its root bone while animating, so their transforms drift
    /// apart from the Body's: a long dress worked out from its own transform missed the legs.) Off: each piece's own
    /// transform, as before.
    /// </summary>
    public static bool ClothInBodyFrame = true;

    /// <summary>
    /// Under a piece that hides the skin below it and takes the Shoes slot (a floor-length dress), skin up to this
    /// height (meters, from the model's feet) is hidden too: the feet stay under the dress when walking.
    /// </summary>
    public static float FeetHeight = 0.15f;

    private static Matrix4x4 ClothFrame(Renderer cloth, Transform root, Matrix4x4 skinToRoot) =>
        ClothInBodyFrame || cloth == null ? skinToRoot : FrameOf(cloth, root);

    // Each renderer's place on its model as it was made (before animating), by renderer.
    private static readonly Dictionary<int, Matrix4x4> rest = new();

    /// <summary>
    /// Remember where each renderer sits on its model as modeled (call right after the model is made). With Optimize
    /// Game Objects, Unity puts each skinned mesh's object at its root bone (the hips), losing the model's own turn
    /// (Blender's -90° and ×100), and moves it as it animates: skin worked out from that read the body lying down, so
    /// a dress's inside and hem missed. The humanoid Avatar keeps every object's place as imported, so it's taken from
    /// there; without one, from where the object is now.
    /// </summary>
    public static void RememberRest(GameObject model)
    {
        if (model == null) return;
        if (rest.Count > 4096) PruneRest();
        foreach (var r in model.GetComponentsInChildren<Renderer>(true))
        {
            var root = DesignWrap.BodyRootOf(r);
            if (root != null) rest[r.GetInstanceID()] = AsImported(r.transform, root);
        }
    }

    /// <summary>Where a renderer sits on its model (its model's space), as modeled: for the editor bake too.</summary>
    public static Matrix4x4 RestFrame(Renderer r, Transform root) =>
        r != null && rest.TryGetValue(r.GetInstanceID(), out var m) ? m : AsImported(r.transform, root);

    // Avatar → (object name → its place as imported).
    private static readonly Dictionary<int, Dictionary<string, SkeletonBone>> imported = new();

    // An object's place in its model's space as imported (from the root's humanoid Avatar), else as it is now.
    private static Matrix4x4 AsImported(Transform t, Transform root)
    {
        var now = root.worldToLocalMatrix * t.localToWorldMatrix;
        var animator = root.GetComponent<Animator>();
        var avatar = animator != null ? animator.avatar : null;
        if (avatar == null || !avatar.isValid || !avatar.isHuman) return now;
        if (!imported.TryGetValue(avatar.GetInstanceID(), out var bones))
        {
            bones = new Dictionary<string, SkeletonBone>();
            foreach (var b in avatar.humanDescription.skeleton)
                if (!string.IsNullOrEmpty(b.name)) bones[b.name] = b;
            imported[avatar.GetInstanceID()] = bones;
        }
        // Compose from it up to the root (the root's own entry is the model itself: left out).
        var m = Matrix4x4.identity;
        for (var x = t; x != null && x != root; x = x.parent)
        {
            if (!bones.TryGetValue(x.name, out var b)) return now; // not in the Avatar (added later): as it is
            m = Matrix4x4.TRS(b.position, b.rotation, b.scale) * m;
        }
        return m;
    }

    // Where a renderer sits on its model: as remembered (as modeled), else as modeled from the Avatar, else as it is.
    private static Matrix4x4 FrameOf(Renderer r, Transform root) => RestFrame(r, root);

    private static void PruneRest()
    {
        var alive = new HashSet<int>();
        foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None)) alive.Add(r.GetInstanceID());
        var gone = new List<int>();
        foreach (var id in rest.Keys) if (!alive.Contains(id)) gone.Add(id);
        foreach (var id in gone) rest.Remove(id);
    }

    // Play mode without a domain reload keeps statics: start clean each time.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        ForgetBake();
        rest.Clear();
        imported.Clear();
        skinOn.Clear();
        own.Clear();
    }

    // The Body (skin) renderer on a model, for its frame.
    private static readonly Dictionary<int, Renderer> skinOn = new();
    private static Renderer SkinOn(Transform root)
    {
        if (root == null) return null;
        int id = root.GetInstanceID();
        if (skinOn.TryGetValue(id, out var found) && found != null) return found;
        if (skinOn.Count > 256) skinOn.Clear();
        Renderer any = null;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!PlayerBody.IsSkinName(r.gameObject.name)) continue;
            if (r.gameObject.name.IndexOf("Body", System.StringComparison.OrdinalIgnoreCase) >= 0) { any = r; break; }
            any ??= r;
        }
        skinOn[id] = any;
        return any;
    }

    private static readonly Dictionary<int, int[][]> neighbours = new(); // skin mesh → each triangle's neighbours (by corner)

    // The hidden triangles touching a shown one (at a corner) are shown again, Rings times over.
    private static void KeepEdge(Mesh whole, bool[] covered, int rings)
    {
        var near = Neighbours(whole);
        var show = new List<int>();
        for (int ring = 0; ring < rings; ring++)
        {
            show.Clear();
            for (int t = 0; t < covered.Length; t++)
            {
                if (!covered[t]) continue;
                foreach (int o in near[t]) if (!covered[o]) { show.Add(t); break; }
            }
            if (show.Count == 0) return;
            foreach (int t in show) covered[t] = false;
        }
    }

    // Triangles sharing a corner, by where the corners are (a mesh splits a corner at UV and normal seams).
    private static int[][] Neighbours(Mesh m)
    {
        if (neighbours.TryGetValue(m.GetInstanceID(), out var known)) return known;
        var v = m.vertices;
        var tris = m.triangles;
        var weld = new int[v.Length];
        var at = new Dictionary<Vector3Int, int>();
        for (int i = 0; i < v.Length; i++)
        {
            var k = new Vector3Int(Mathf.RoundToInt(v[i].x * 10000f), Mathf.RoundToInt(v[i].y * 10000f), Mathf.RoundToInt(v[i].z * 10000f));
            if (!at.TryGetValue(k, out int w)) at[k] = w = i;
            weld[i] = w;
        }
        int count = tris.Length / 3;
        var byCorner = new Dictionary<int, List<int>>();
        for (int t = 0; t < count; t++)
            for (int c = 0; c < 3; c++)
            {
                int w = weld[tris[t * 3 + c]];
                if (!byCorner.TryGetValue(w, out var list)) byCorner[w] = list = new List<int>();
                list.Add(t);
            }
        var result = new int[count][];
        var set = new HashSet<int>();
        for (int t = 0; t < count; t++)
        {
            set.Clear();
            for (int c = 0; c < 3; c++)
                foreach (int o in byCorner[weld[tris[t * 3 + c]]]) if (o != t) set.Add(o);
            result[t] = new int[set.Count];
            set.CopyTo(result[t]);
        }
        return neighbours[m.GetInstanceID()] = result;
    }

    private static readonly List<Renderer> gone = new();

    private static void Prune()
    {
        gone.Clear();
        foreach (var r in own.Keys) if (r == null) gone.Add(r);
        foreach (var r in gone) own.Remove(r);
    }

    /// <summary>Put a skin renderer back to its whole mesh.</summary>
    public static void Restore(Renderer skin)
    {
        if (skin != null && own.TryGetValue(skin, out var whole) && whole != null) SetMesh(skin, whole);
    }

    /* ---------- working it out ---------- */

    private static byte[] Work(Mesh skin, Matrix4x4 skinToRoot, Mesh cloth, Matrix4x4 clothToRoot, bool inside = false)
    {
        // The clothing's triangles (in the model's space), sorted into cells.
        var cv = cloth.vertices;
        for (int i = 0; i < cv.Length; i++) cv[i] = clothToRoot.MultiplyPoint3x4(cv[i]);
        var ct = cloth.triangles;
        var grid = new Dictionary<Vector3Int, List<int>>();
        for (int t = 0; t < ct.Length; t += 3)
        {
            Vector3 a = cv[ct[t]], b = cv[ct[t + 1]], c = cv[ct[t + 2]];
            Vector3Int lo = CellOf(Vector3.Min(Vector3.Min(a, b), c)), hi = CellOf(Vector3.Max(Vector3.Max(a, b), c));
            for (int x = lo.x; x <= hi.x; x++)
                for (int y = lo.y; y <= hi.y; y++)
                    for (int z = lo.z; z <= hi.z; z++)
                    {
                        var k = new Vector3Int(x, y, z);
                        if (!grid.TryGetValue(k, out var list)) grid[k] = list = new List<int>();
                        list.Add(t);
                    }
        }

        var sv = skin.vertices;
        for (int i = 0; i < sv.Length; i++) sv[i] = skinToRoot.MultiplyPoint3x4(sv[i]);
        var st = skin.triangles;
        var result = new byte[st.Length / 3];
        var tried = new HashSet<int>();
        for (int t = 0; t < st.Length; t += 3)
        {
            Vector3 a = sv[st[t]], b = sv[st[t + 1]], c = sv[st[t + 2]];
            Vector3 n = Vector3.Cross(b - a, c - a);
            if (n.sqrMagnitude < 1e-12f) continue;
            n.Normalize();
            Vector3 mid = (a + b + c) / 3f;
            // Its middle and near each corner: which of them are under the clothing (all of them, with what else is
            // worn: hidden).
            byte under = 0;
            if (Under(mid, n, inside, cv, ct, grid, tried)) under |= 1;
            if (Under(Vector3.Lerp(mid, a, 0.8f), n, inside, cv, ct, grid, tried)) under |= 2;
            if (Under(Vector3.Lerp(mid, b, 0.8f), n, inside, cv, ct, grid, tried)) under |= 4;
            if (Under(Vector3.Lerp(mid, c, 0.8f), n, inside, cv, ct, grid, tried)) under |= 8;
            result[t / 3] = under;
        }
        FillEnclosed(skin, sv, st, result, cv, ct, grid, tried);
        return result;
    }

    /// <summary>Small patches of skin missed above but closed in by this piece on every side: hidden too.</summary>
    public static int MaxHole = 64;
    /// <summary>A spot is closed in when rays this long (meters) in at least Enclosed Directions of 26 meet the piece.</summary>
    public static float EnclosedReach = 0.35f;
    public static int EnclosedDirections = 22;

    private static Vector3[] directions;

    // Skin the short rays miss but that's still inside the clothing all round (the crotch between the legs of
    // pants, facing the other leg): a small patch the piece rings on every side, with each spot of it closed in.
    // A hand out of a sleeve or a foot out of a trouser leg is open on one side, so it stays.
    private static void FillEnclosed(Mesh skin, Vector3[] sv, int[] st, byte[] under, Vector3[] cv, int[] ct,
                                     Dictionary<Vector3Int, List<int>> grid, HashSet<int> tried)
    {
        if (MaxHole <= 0) return;
        bool anyCovered = false;
        foreach (byte u in under) if (u == AllPoints) { anyCovered = true; break; }
        if (!anyCovered) return;
        if (directions == null)
        {
            var list = new List<Vector3>();
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0) list.Add(new Vector3(x, y, z).normalized);
            directions = list.ToArray();
        }
        var near = Neighbours(skin);
        var seen = new bool[under.Length];
        var island = new List<int>();
        for (int start = 0; start < under.Length; start++)
        {
            if (under[start] == AllPoints || seen[start]) continue;
            island.Clear();
            island.Add(start);
            seen[start] = true;
            bool small = true;
            for (int i = 0; i < island.Count; i++)
                foreach (int o in near[island[i]])
                    if (under[o] != AllPoints && !seen[o])
                    {
                        seen[o] = true;
                        island.Add(o);
                    }
            if (island.Count > MaxHole) small = false;
            if (!small) continue;
            bool closed = true;
            foreach (int t in island)
            {
                Vector3 mid = (sv[st[t * 3]] + sv[st[t * 3 + 1]] + sv[st[t * 3 + 2]]) / 3f;
                int hits = 0, misses = 0;
                foreach (var d in directions)
                {
                    if (Hits(mid, d, EnclosedReach, cv, ct, grid, tried)) hits++;
                    else if (++misses > directions.Length - EnclosedDirections) break;
                }
                if (hits < EnclosedDirections) { closed = false; break; }
            }
            if (closed) foreach (int t in island) under[t] = AllPoints;
        }
    }

    // Is this spot of skin under the clothing: a short ray out from it meets it, or (a dress) a ray straight out
    // from the body's middle line through it meets it within Inside Reach (so it's inside the skirt).
    private static bool Under(Vector3 p, Vector3 n, bool inside, Vector3[] cv, int[] ct, Dictionary<Vector3Int, List<int>> grid, HashSet<int> tried)
    {
        if (Hits(p, n, Reach, cv, ct, grid, tried)) return true;
        if (!inside) return false;
        Vector3 outward = new(p.x, 0f, p.z);
        if (outward.sqrMagnitude < 1e-4f) return false;
        return Hits(p, outward.normalized, InsideReach, cv, ct, grid, tried);
    }

    // Does a ray out from the skin (from just inside it), Reach long, meet the clothing?
    private static bool Hits(Vector3 p, Vector3 n, float reach, Vector3[] cv, int[] ct, Dictionary<Vector3Int, List<int>> grid, HashSet<int> tried)
    {
        Vector3 from = p - n * Inside;
        float length = Inside + reach;
        Vector3 to = from + n * length;
        Vector3Int lo = CellOf(Vector3.Min(from, to)), hi = CellOf(Vector3.Max(from, to));
        tried.Clear();
        for (int x = lo.x; x <= hi.x; x++)
            for (int y = lo.y; y <= hi.y; y++)
                for (int z = lo.z; z <= hi.z; z++)
                {
                    if (!grid.TryGetValue(new Vector3Int(x, y, z), out var list)) continue;
                    foreach (int t in list)
                        if (tried.Add(t) && RayTriangle(from, n, length, cv[ct[t]], cv[ct[t + 1]], cv[ct[t + 2]])) return true;
                }
        return false;
    }

    // Möller–Trumbore, both sides of the triangle.
    private static bool RayTriangle(Vector3 o, Vector3 d, float maxT, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - a, e2 = c - a;
        Vector3 p = Vector3.Cross(d, e2);
        float det = Vector3.Dot(e1, p);
        if (det > -1e-9f && det < 1e-9f) return false;
        float inv = 1f / det;
        Vector3 s = o - a;
        float u = Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f) return false;
        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(d, q) * inv;
        if (v < 0f || u + v > 1f) return false;
        float t = Vector3.Dot(e2, q) * inv;
        return t >= 0f && t <= maxT;
    }

    private static Vector3Int CellOf(Vector3 p) =>
        new(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));

    /* ---------- the skin's mesh without them ---------- */

    private static Mesh Without(Mesh whole, bool[] covered)
    {
        var mesh = Object.Instantiate(whole);
        mesh.name = whole.name + " (dressed)";
        int offset = 0; // triangles are counted across every submesh, in order (like Mesh.triangles)
        var keep = new List<int>();
        for (int s = 0; s < whole.subMeshCount; s++)
        {
            var tris = whole.GetTriangles(s);
            keep.Clear();
            for (int i = 0; i < tris.Length; i += 3)
                if (!covered[offset + i / 3]) { keep.Add(tris[i]); keep.Add(tris[i + 1]); keep.Add(tris[i + 2]); }
            offset += tris.Length / 3;
            mesh.SetTriangles(keep, s, false); // (bounds kept: a renderer's bounds stay the body's)
        }
        mesh.UploadMeshData(false);
        return mesh;
    }

    private static int TriangleCount(Mesh m)
    {
        int n = 0;
        for (int s = 0; s < m.subMeshCount; s++) n += (int)m.GetIndexCount(s) / 3;
        return n;
    }

    private static Mesh MeshOf(Renderer r) =>
        r is SkinnedMeshRenderer smr ? smr.sharedMesh : r != null && r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;

    private static void SetMesh(Renderer r, Mesh m)
    {
        if (r is SkinnedMeshRenderer smr) { if (smr.sharedMesh != m) smr.sharedMesh = m; }
        else if (r.TryGetComponent<MeshFilter>(out var mf) && mf.sharedMesh != m) mf.sharedMesh = m;
    }

    private static bool Readable(Mesh m)
    {
        if (m.isReadable) return true;
        if (warned.Add(m))
            Debug.LogWarning($"[SkinCover] '{m.name}' isn't readable, so skin can't hide under clothing by itself. " +
                             "Turn on Read/Write in its model's import settings (Model tab).");
        return false;
    }
}
