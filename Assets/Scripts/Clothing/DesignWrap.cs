using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Clothing Maker designs are painted on the body, not on one piece's UVs: the picture is wrapped around the body
/// like a label round a can (across: the way round, from the middle of the back, reading left to right from the front;
/// up: height from the feet). A spot
/// on the body is the same spot of the picture on every piece of clothing (a shirt's design lands right on a
/// hoodie) and on either body, and the clothing's own UVs (UV0, for its fabric texture) don't have to match
/// anything.
///
/// Where a piece of clothing is on the body is its mesh as modeled (its rest pose), in its body model's space; read
/// from the mesh itself (Read/Write on, as the player models have). Hanging and folded store models are made from
/// the worn mesh (the same vertices, reshaped), so they borrow its places vertex by vertex.
///
/// To show a design on a mesh, each texel of the mesh's own texture (its UV0) is mapped once to the spot of the
/// picture it shows (a Map, kept per mesh); after that a picture is laid on with a lookup per texel. Nothing runs
/// per frame, and a low-poly mesh is no worse: the place is worked out per texel.
/// </summary>
public static class DesignWrap
{
    /// <summary>Meters of body the picture covers, from the feet up.</summary>
    public const float Height = 2f;
    /// <summary>The size of the texture a design is laid onto for one mesh (square).</summary>
    public const int BakeSize = 512;

    /// <summary>Where on the picture (0..1 each way) a place on the body is.</summary>
    public static Vector2 UV(Vector3 bodyPoint) =>
        new(0.5f - Mathf.Atan2(bodyPoint.x, bodyPoint.z) / (2f * Mathf.PI), bodyPoint.y / Height); // (left to right, seen from the front)

    /// <summary>The body model a worn mesh is on (its Animator's object, else the mesh's parent).</summary>
    public static Transform BodyRootOf(Renderer r)
    {
        if (r == null) return null;
        var a = r.GetComponentInParent<Animator>(true);
        return a != null ? a.transform : r.transform.parent != null ? r.transform.parent : r.transform;
    }

    private static readonly Dictionary<(int, int), Vector3[]> rest = new(); // (mesh, renderer) → its vertices on the body

    /// <summary>A worn mesh's vertices on the body (its body model's space), or null (not readable).</summary>
    public static Vector3[] RestPositions(Renderer r)
    {
        var mesh = MeshOf(r);
        var root = BodyRootOf(r);
        if (mesh == null || root == null || !mesh.isReadable) return null;
        var key = (mesh.GetInstanceID(), r.GetInstanceID());
        if (rest.TryGetValue(key, out var v)) return v;
        var m = root.worldToLocalMatrix * r.transform.localToWorldMatrix;
        v = mesh.vertices;
        for (int i = 0; i < v.Length; i++) v[i] = m.MultiplyPoint3x4(v[i]);
        return rest[key] = v;
    }

    /// <summary>
    /// A store model's places on the body, borrowed from the worn mesh of the same piece of clothing (on any of
    /// the player's bodies): only when it has the same vertices (made from it). Null otherwise.
    /// </summary>
    public static Vector3[] BorrowedPositions(Mesh shelfMesh, int pieceIndex)
    {
        if (shelfMesh == null || pieceIndex < 0) return null;
        var clothes = PlayerBody.Clothes;
        var body = PlayerBody.Local != null ? PlayerBody.Local : Object.FindAnyObjectByType<PlayerBody>();
        if (body == null || clothes == null) return null;
        foreach (var b in body.Bodies)
        {
            if (b.model == null) continue;
            foreach (var r in b.model.GetComponentsInChildren<Renderer>(true))
            {
                if (PlayerBody.PieceOfRenderer(clothes, r, b.model.transform, out var role) != pieceIndex || role != PlayerBody.MeshRole.Main) continue;
                var worn = MeshOf(r);
                if (worn != null && worn.vertexCount == shelfMesh.vertexCount) return RestPositions(r);
            }
        }
        return null;
    }

    /* ---------- maps: each texel of a mesh's texture → the spot of the picture it shows ---------- */

    /// <summary>For each texel (BakeSize square, in UV0): the picture pixel it shows (index into Size × Size), or -1.</summary>
    public sealed class Map
    {
        public int[] pixel;
    }

    private static readonly Dictionary<(int, int, int, int), Map> maps = new(); // (mesh, places, submesh, picture size)

    /// <summary>A mesh's map (one submesh, or -1 all of them), for a picture Size pixels square.</summary>
    public static Map MapOf(Mesh mesh, Vector3[] bodyPositions, int submesh, int size)
    {
        if (mesh == null || bodyPositions == null || !mesh.isReadable || bodyPositions.Length != mesh.vertexCount) return null;
        var key = (mesh.GetInstanceID(), bodyPositions.GetHashCode(), submesh, size);
        if (maps.TryGetValue(key, out var map)) return map;
        map = Build(mesh, bodyPositions, submesh, size);
        maps[key] = map;
        return map;
    }

    private static Map Build(Mesh mesh, Vector3[] pos, int submesh, int size)
    {
        const int B = BakeSize;
        var uvs = new List<Vector2>();
        mesh.GetUVs(0, uvs);
        var map = new Map { pixel = new int[B * B] };
        for (int i = 0; i < map.pixel.Length; i++) map.pixel[i] = -1;
        if (uvs.Count != mesh.vertexCount) return map;
        var tris = new List<int>();
        if (submesh >= 0 && submesh < mesh.subMeshCount) mesh.GetTriangles(tris, submesh);
        else for (int s = 0; s < mesh.subMeshCount; s++) { var t = new List<int>(); mesh.GetTriangles(t, s); tris.AddRange(t); }

        // Inside each triangle first; then a little past its edges into texels nothing covers (so the picture
        // doesn't stop short at a seam of the UVs when the texture is filtered).
        for (int pass = 0; pass < 2; pass++)
        {
            float slack = pass == 0 ? 0f : 0.25f;
            for (int t = 0; t + 2 < tris.Count; t += 3)
            {
                int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
                Vector2 a = uvs[i0] * B, b = uvs[i1] * B, c = uvs[i2] * B;
                float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
                if (Mathf.Abs(area) < 1e-6f) continue;
                int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x))) - 1);
                int x1 = Mathf.Min(B - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x))) + 1);
                int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y))) - 1);
                int y1 = Mathf.Min(B - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y))) + 1);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        int at = y * B + x;
                        if (pass == 1 && map.pixel[at] >= 0) continue;
                        Vector2 p = new(x + 0.5f, y + 0.5f);
                        float w0 = ((b.x - p.x) * (c.y - p.y) - (c.x - p.x) * (b.y - p.y)) / area;
                        float w1 = ((c.x - p.x) * (a.y - p.y) - (a.x - p.x) * (c.y - p.y)) / area;
                        float w2 = 1f - w0 - w1;
                        if (w0 < -slack || w1 < -slack || w2 < -slack) continue;
                        if (pass == 1)
                        {
                            w0 = Mathf.Max(0f, w0); w1 = Mathf.Max(0f, w1); w2 = Mathf.Max(0f, w2);
                            float s = w0 + w1 + w2; w0 /= s; w1 /= s; w2 /= s;
                        }
                        Vector2 uv = UV(pos[i0] * w0 + pos[i1] * w1 + pos[i2] * w2);
                        int px = ((Mathf.FloorToInt(uv.x * size) % size) + size) % size;
                        int py = Mathf.Clamp(Mathf.FloorToInt(uv.y * size), 0, size - 1);
                        map.pixel[at] = py * size + px;
                    }
            }
        }
        return map;
    }

    /// <summary>
    /// A picture (palette ids, 0 unpainted) laid on a mesh through its map: painted texels their palette color,
    /// the rest the background (BakeSize square, in UV0: the fabric texture in its color).
    /// </summary>
    public static void Lay(Map map, byte[] picture, Color32[] background, Color32[] palette, Color32[] into)
    {
        for (int i = 0; i < into.Length; i++)
        {
            int at = map != null ? map.pixel[i] : -1;
            byte id = at >= 0 && at < picture.Length ? picture[at] : (byte)0;
            into[i] = id != 0 ? palette[id] : background[i];
        }
    }

    public static Mesh MeshOf(Renderer r) =>
        r is SkinnedMeshRenderer smr ? smr.sharedMesh : r != null && r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;
}
