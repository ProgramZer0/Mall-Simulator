using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Cuts a mesh along a plane, keeping the side the plane's normal points to (a wall kit's end cut at an angle,
/// so two kits meet in a clean corner). Every vertex attribute it has (normals, tangents, UVs, colors) is
/// carried over to the new edge. The mesh must be readable (Read/Write on in its import settings).
/// </summary>
public static class MeshPlaneClip
{
    private const float Eps = 1e-5f;

    /// <summary>
    /// The part of the mesh in front of the plane (mesh space), or null when the plane misses it (nothing to
    /// cut). A mesh wholly behind the plane comes back empty.
    /// </summary>
    public static Mesh Clip(Mesh src, Plane plane)
    {
        if (src == null || !src.isReadable) return null;
        var pos = src.vertices;
        int count = pos.Length;
        var d = new float[count];
        bool anyIn = false, anyOut = false;
        for (int i = 0; i < count; i++)
        {
            d[i] = plane.GetDistanceToPoint(pos[i]);
            if (d[i] >= -Eps) anyIn = true; else anyOut = true;
        }
        if (!anyOut) return null;

        var nrm = src.normals; bool hasN = nrm.Length == count;
        var tan = src.tangents; bool hasT = tan.Length == count;
        var uv = src.uv; bool hasUv = uv.Length == count;
        var uv2 = src.uv2; bool hasUv2 = uv2.Length == count;
        var col = src.colors; bool hasC = col.Length == count;

        var P = new List<Vector3>(pos);
        var N = hasN ? new List<Vector3>(nrm) : null;
        var T = hasT ? new List<Vector4>(tan) : null;
        var U = hasUv ? new List<Vector2>(uv) : null;
        var U2 = hasUv2 ? new List<Vector2>(uv2) : null;
        var C = hasC ? new List<Color>(col) : null;
        var edges = new Dictionary<long, int>();

        int Cut(int a, int b)
        {
            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            if (edges.TryGetValue(key, out int made)) return made;
            float t = d[a] / (d[a] - d[b]);
            P.Add(Vector3.Lerp(pos[a], pos[b], t));
            if (hasN) N.Add(Vector3.Lerp(nrm[a], nrm[b], t).normalized);
            if (hasT) T.Add(Vector4.Lerp(tan[a], tan[b], t));
            if (hasUv) U.Add(Vector2.Lerp(uv[a], uv[b], t));
            if (hasUv2) U2.Add(Vector2.Lerp(uv2[a], uv2[b], t));
            if (hasC) C.Add(Color.Lerp(col[a], col[b], t));
            edges[key] = P.Count - 1;
            return P.Count - 1;
        }

        var subs = new List<int>[src.subMeshCount];
        for (int s = 0; s < src.subMeshCount; s++)
        {
            var tris = src.GetTriangles(s);
            var outTris = subs[s] = new List<int>(tris.Length);
            if (!anyIn) continue;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                bool ia = d[a] >= -Eps, ib = d[b] >= -Eps, ic = d[c] >= -Eps;
                int inside = (ia ? 1 : 0) + (ib ? 1 : 0) + (ic ? 1 : 0);
                if (inside == 3) { outTris.Add(a); outTris.Add(b); outTris.Add(c); continue; }
                if (inside == 0) continue;
                // Turned (keeping the winding) so the odd one out is first.
                if (inside == 1) { if (ib) (a, b, c) = (b, c, a); else if (ic) (a, b, c) = (c, a, b); }
                else { if (!ia) (a, b, c) = (b, c, a); else if (!ib) (a, b, c) = (c, a, b); }
                if (inside == 1)
                {
                    // a inside: the corner by a stays.
                    int ab = Cut(a, b), ca = Cut(c, a);
                    outTris.Add(a); outTris.Add(ab); outTris.Add(ca);
                }
                else
                {
                    // c outside (a, b inside): the rest is four-sided, two triangles.
                    int bc = Cut(b, c), ca = Cut(c, a);
                    outTris.Add(a); outTris.Add(b); outTris.Add(bc);
                    outTris.Add(a); outTris.Add(bc); outTris.Add(ca);
                }
            }
        }

        var mesh = new Mesh { name = src.name + " (cut)" };
        if (P.Count > 65535) mesh.indexFormat = IndexFormat.UInt32;
        mesh.SetVertices(P);
        if (hasN) mesh.SetNormals(N);
        if (hasT) mesh.SetTangents(T);
        if (hasUv) mesh.SetUVs(0, U);
        if (hasUv2) mesh.SetUVs(1, U2);
        if (hasC) mesh.SetColors(C);
        mesh.subMeshCount = subs.Length;
        for (int s = 0; s < subs.Length; s++) mesh.SetTriangles(subs[s], s);
        mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>
    /// Cut everything drawn under Root along a world-space plane (keeping the side its normal points to).
    /// Meshes that aren't readable are left whole (warned once).
    /// </summary>
    public static string ClipAll(GameObject root, Plane world)
    {
        int cutCount = 0, gone = 0, unreadable = 0, missed = 0;
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
        {
            var mesh = mf.sharedMesh;
            if (mesh == null) continue;
            if (!mf.TryGetComponent<Renderer>(out var r)) continue;
            // Only meshes the plane goes through (or wholly behind it).
            Bounds b = r.bounds;
            bool front = false, back = false;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                if (world.GetDistanceToPoint(corner) >= 0f) front = true; else back = true;
            }
            if (!back) { missed++; continue; }
            if (!front) { r.enabled = false; gone++; continue; }
            if (!mesh.isReadable)
            {
                unreadable++;
                if (warned.Add(mesh)) Debug.LogWarning($"[Wall kits] '{mesh.name}' can't be cut at a corner: turn on Read/Write in its model's import settings.", mf);
                continue;
            }
            // The plane in the mesh's own space (normals go by the inverse transpose, for scaled meshes).
            Matrix4x4 toLocal = mf.transform.worldToLocalMatrix;
            Vector3 point = toLocal.MultiplyPoint3x4(world.normal * -world.distance);
            Vector3 normal = mf.transform.localToWorldMatrix.transpose.MultiplyVector(world.normal).normalized;
            var cut = Clip(mesh, new Plane(normal, point));
            if (cut == null) continue;
            mf.sharedMesh = cut;
            cutCount++;
            if (!made.TryGetValue(root, out var list)) made[root] = list = new List<Mesh>();
            list.Add(cut);
        }
        return $"{cutCount} cut, {gone} wholly past the corner (hidden), {missed} not reaching it" +
               (unreadable > 0 ? $", {unreadable} NOT CUT (Read/Write off)" : "");
    }

    private static readonly HashSet<Mesh> warned = new();
    private static readonly Dictionary<GameObject, List<Mesh>> made = new();

    /// <summary>Destroy the meshes cut for a root (it's going away).</summary>
    public static void Forget(GameObject root)
    {
        if (root == null || !made.TryGetValue(root, out var list)) return;
        foreach (var m in list) if (m != null) Object.Destroy(m);
        made.Remove(root);
    }
}
