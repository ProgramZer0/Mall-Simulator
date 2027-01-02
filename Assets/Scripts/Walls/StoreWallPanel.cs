using UnityEngine;

/// <summary>
/// One wall of a store's own room (the walls the mall model gives it, not ones built in edit mode): a thin
/// box just in front of the model's wall, drawn as just its front face (the one into the store: from behind,
/// outside the store or looking in from edit mode, it's see-through; its collider is still the whole box), painted with the brush on its own (each panel its own color, synced
/// by the store). Hang things on it like any wall (it's on the walls layer).
///
/// Made by Tools > Mall Sim > Stores > Make Wall Panels (rays out from the store's floor space find the walls;
/// each straight run becomes a panel, wearing the store's front wall material, its texture repeating rather than
/// stretching). Listed in the store's Wall
/// Panels. A panel on a segment's false wall is made under that wall, so it goes when the segment's bought.
/// </summary>
[RequireComponent(typeof(BoxCollider))]
public class StoreWallPanel : MonoBehaviour
{
    [Tooltip("Made by Make Wall Panels (made again, and removed, by it). Untick to keep a panel you've changed by hand.")]
    public bool generated = true;
    [Tooltip("Its length along the wall (meters), for the paint fee.")]
    public float length = 1f;
    [Tooltip("Shown only while this is (a segment's false wall: the panel goes when the segment is bought).")]
    public GameObject showWith;
    [Tooltip("Meters per repeat of its texture (the same as the front wall's, so they match). Its box is drawn with " +
             "UVs in meters, so a long panel repeats the texture instead of stretching it.")]
    public float textureMeters = 1f;
    [Tooltip("Painted along with this panel (a strip over a door, made by Make Wall Panels): it isn't in the store's " +
             "Wall Panels itself; the brush and edit mode treat it as that panel. Wall kits don't cover it.")]
    public StoreWallPanel paintWith;
    [Tooltip("A strip over a door (or other opening), made by Make Wall Panels: a wall kit is cut around the opening " +
             "below it.")]
    public bool overOpening;
    [Tooltip("(The panel others are painted with.) The whole wall's length, it and its followers (for the fees). 0: " +
             "just its own.")]
    public float wallLength;

    private readonly System.Collections.Generic.List<StoreWallPanel> followers = new();

    private void Awake()
    {
        if (paintWith != null && paintWith != this) paintWith.followers.Add(this);
        // Just a face: the box's front (into the store), so from behind it's see-through.
        if (TryGetComponent<MeshFilter>(out var mf)) mf.sharedMesh = TiledFace(transform.lossyScale, textureMeters);
    }

    /// <summary>The panel that's painted (itself, or the one it's painted with).</summary>
    public StoreWallPanel Leader => paintWith != null && paintWith != this ? paintWith : this;

    /// <summary>
    /// Give it a box mesh whose UVs repeat every Texture Meters (by its current size), instead of the stretched
    /// 0-1 of a scaled cube. Saved with the scene.
    /// </summary>
    [ContextMenu("Rebuild Tiled UVs")]
    public void RebuildTiledMesh()
    {
        if (!TryGetComponent<MeshFilter>(out var mf)) return;
        mf.sharedMesh = TiledBox(transform.lossyScale, textureMeters);
    }

    /// <summary>
    /// Just the front (+Z) face of a unit box, UVs in meters / metersPerTile for a box of this size: seen only
    /// from in front (from behind it isn't drawn, with the usual back-face culling).
    /// </summary>
    public static Mesh TiledFace(Vector3 size, float metersPerTile) => TiledBox(size, metersPerTile, true);

    /// <summary>A unit box (like Unity's cube) with its UVs in meters / metersPerTile for a box of this size.</summary>
    public static Mesh TiledBox(Vector3 size, float metersPerTile) => TiledBox(size, metersPerTile, false);

    private static Mesh TiledBox(Vector3 size, float metersPerTile, bool frontOnly)
    {
        float tm = Mathf.Max(0.01f, metersPerTile);
        size = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z));
        var verts = new System.Collections.Generic.List<Vector3>(24);
        var normals = new System.Collections.Generic.List<Vector3>(24);
        var uvs = new System.Collections.Generic.List<Vector2>(24);
        var uv2 = new System.Collections.Generic.List<Vector2>(24); // lightmap UVs: the front face fills them (its shape kept)
        var tris = new System.Collections.Generic.List<int>(36);
        // Each face: its normal, and the two axes its texture runs along (u across, v up).
        void Face(Vector3 n, Vector3 u, Vector3 v)
        {
            int start = verts.Count;
            Vector3[] corners = { -u - v, -u + v, u + v, u - v };
            foreach (var c in corners)
            {
                Vector3 p = n * 0.5f + c * 0.5f;
                verts.Add(p);
                normals.Add(n);
                Vector3 m = Vector3.Scale(p, size); // meters
                uvs.Add(new Vector2(Vector3.Dot(m, u), Vector3.Dot(m, v)) / tm);
                uv2.Add(n == Vector3.forward ? LightmapUV(c, size) : Vector2.zero); // (other faces: a point, no texels)
            }
            bool facesOut = Vector3.Dot(Vector3.Cross(corners[1] - corners[0], corners[2] - corners[0]), n) > 0f;
            if (facesOut) tris.AddRange(new[] { start, start + 1, start + 2, start, start + 2, start + 3 });
            else tris.AddRange(new[] { start, start + 2, start + 1, start, start + 3, start + 2 });
        }
        Face(Vector3.forward, Vector3.left, Vector3.up);
        if (!frontOnly)
        {
            Face(Vector3.back, Vector3.right, Vector3.up);
            Face(Vector3.right, Vector3.forward, Vector3.up);
            Face(Vector3.left, Vector3.back, Vector3.up);
            Face(Vector3.up, Vector3.right, Vector3.forward);
            Face(Vector3.down, Vector3.right, Vector3.back);
        }
        var mesh = new Mesh { name = frontOnly ? "Wall Panel Face (tiled)" : "Wall Panel (tiled)" };
        mesh.SetVertices(verts);
        mesh.SetNormals(normals);
        mesh.SetUVs(0, uvs);
        mesh.SetUVs(1, uv2);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateTangents();
        mesh.RecalculateBounds();
        return mesh;
    }

    // The front face's corner c (each axis -1 or 1) in the lightmap: the face's shape (length by height) in the
    // 0-1 square with a margin, the same in the box (baked in the editor) and the face (drawn in game), so the bake fits.
    private static Vector2 LightmapUV(Vector3 c, Vector3 size)
    {
        float w = Mathf.Max(0.01f, size.x), h = Mathf.Max(0.01f, size.y), big = Mathf.Max(w, h);
        const float margin = 0.02f, span = 1f - 2f * margin;
        float u = (-c.x * 0.5f + 0.5f) * (w / big), v = (c.y * 0.5f + 0.5f) * (h / big); // (front face: u runs along -x)
        return new Vector2(margin + u * span, margin + v * span);
    }

    public StorePlot Plot { get; private set; }
    public int Index { get; private set; } = -1;
    public float Length => wallLength > 0f ? wallLength : length;

    /// <summary>
    /// Is this follower along the same wall face (same way round, same plane)? A wall kit covers those; a
    /// follower round a corner (the end of a wall) keeps showing as a plain panel in the wall's color.
    /// </summary>
    public bool InLine(StoreWallPanel f) =>
        f != null && Vector3.Angle(f.transform.forward, transform.forward) < 3f &&
        Mathf.Abs(Vector3.Dot(f.transform.position - transform.position, transform.forward)) < 0.05f;

    /// <summary>The panels painted (and kitted) with this one: the rest of its wall.</summary>
    public System.Collections.Generic.IReadOnlyList<StoreWallPanel> Followers => followers;

    private Renderer rend;
    private Collider col;
    private byte paint;

    /// <summary>The wall kit's tiles shown over it (built by its store), or null: the plain panel.</summary>
    public GameObject KitRow { get; private set; }

    public void Bind(StorePlot plot, int index)
    {
        Plot = plot;
        Index = index;
    }

    /// <summary>Its color (0 = its own), on the panel and on a kit's tiles over it.</summary>
    public void Apply(byte paint)
    {
        this.paint = paint;
        if (rend == null) rend = GetComponent<Renderer>();
        if (rend != null) PaintPalette.Apply(rend, -1, paint);
        foreach (var f in followers) if (f != null) f.Apply(paint);
        if (KitRow == null) return;
        // The kit: its first paint part in this color, the others in their own (kept by the store).
        if (Plot != null) Plot.PaintKitRow(KitRow, Index, paint);
        else foreach (var r in KitRow.GetComponentsInChildren<Renderer>(true)) PaintPalette.Apply(r, -1, paint);
    }

    /// <summary>Show a kit's row instead of the plain panel (null: the panel again). The old row is removed.</summary>
    public void SetKitRow(GameObject row)
    {
        if (KitRow != null && KitRow != row) Destroy(KitRow);
        KitRow = row;
        if (rend == null) rend = GetComponent<Renderer>();
        if (col == null) col = GetComponent<Collider>();
        if (rend != null) rend.enabled = row == null;
        if (col != null) col.enabled = row == null;
        // The rest of the wall is under the kit too: hidden, but a strip over a door keeps its collider (the kit's
        // tiles above the door lose theirs where they're cut).
        foreach (var f in followers)
        {
            if (f == null || !InLine(f)) continue;
            if (f.TryGetComponent<Renderer>(out var fr)) fr.enabled = row == null;
            if (f.TryGetComponent<Collider>(out var fc)) fc.enabled = row == null || f.overOpening;
        }
        if (row != null)
        {
            row.AddComponent<WallKitRow>().Panel = this;
            row.SetActive(gameObject.activeInHierarchy);
            Apply(paint);
        }
    }

    // A false wall's panel goes with it: so does its kit.
    // (And the strips painted with it, which aren't in the store's list.)
    private void OnDisable()
    {
        if (KitRow != null) KitRow.SetActive(false);
        foreach (var f in followers) if (f != null && showWith != null) f.gameObject.SetActive(false);
    }

    private void OnEnable()
    {
        if (KitRow != null) KitRow.SetActive(true);
        foreach (var f in followers) if (f != null && showWith != null) f.gameObject.SetActive(true);
    }
}
