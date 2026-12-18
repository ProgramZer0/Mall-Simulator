using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Tools → Mall Sim → Characters → Bake Skin Cover: works out, for every body model (a model with a whole Body
/// mesh: the player and customer models), which skin triangles each piece of clothing covers, and saves it to
/// Resources/SkinCoverBake. SkinCover then reads that instead of working it out on each machine the first time a
/// piece is worn (no hitch, the same on every machine). Not baked: still worked out at runtime, as before.
/// Bake again after changing a body or clothing model, or a Clothing Set (new pieces, Covers Inside): the import
/// hook below and Check Everything say when it's out of date.
/// </summary>
public static class SkinCoverBaker
{
    public const string AssetPath = "Assets/Resources/SkinCoverBake.asset";
    private const string SetsSource = "(Clothing Sets)";

    [MenuItem("Tools/Mall Sim/Characters/Bake Skin Cover", priority = 0)]
    private static void BakeMenu() => Bake();

    [MenuItem("Tools/Mall Sim/Characters/Check Skin Cover Bake", priority = 1)]
    private static void CheckMenu()
    {
        var problems = Problems();
        if (problems.Count == 0) Debug.Log("[SkinCover] The bake is up to date.");
        else Debug.LogWarning("[SkinCover] " + string.Join("\n", problems));
    }

    /* ---------- what to bake ---------- */

    public static List<ClothingSet> AllSets() =>
        AssetDatabase.FindAssets("t:ClothingSet", new[] { "Assets" })
            .Select(g => AssetDatabase.LoadAssetAtPath<ClothingSet>(AssetDatabase.GUIDToAssetPath(g)))
            .Where(s => s != null).OrderBy(s => AssetDatabase.GetAssetPath(s)).ToList();

    /// <summary>Models (not .blend files) with a whole Body mesh and at least one piece of clothing from a set on them.</summary>
    public static List<string> BodyModels(List<ClothingSet> sets)
    {
        var result = new List<string>();
        foreach (var guid in AssetDatabase.FindAssets("t:Model", new[] { "Assets" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            // .blend files are working copies (the exported FBX is what the game uses).
            if (path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase)) continue;
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (go == null) continue;
            var rs = go.GetComponentsInChildren<Renderer>(true);
            if (!PlayerBody.HasWholeBody(rs)) continue;
            if (rs.Any(r => PieceIn(sets, r.gameObject.name, out _))) result.Add(path);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static bool PieceIn(List<ClothingSet> sets, string meshName, out bool coversInside)
    {
        bool found = false;
        coversInside = false;
        foreach (var s in sets)
        {
            int i = s.IndexOfMesh(meshName);
            if (i < 0) continue;
            found = true;
            if (s.garments[i].coversInside) coversInside = true;
        }
        return found;
    }

    // What in the sets changes a bake: which meshes are clothing, and which cover inside.
    private static string SetsHash(List<ClothingSet> sets)
    {
        var sb = new StringBuilder();
        foreach (var name in sets.SelectMany(s => s.garments.Where(p => p != null).Select(p =>
                     $"{p.mesh}|{p.coversInside}|{string.Join(",", p.trimMeshes ?? Array.Empty<string>())}|{string.Join(",", p.extraMeshes ?? Array.Empty<string>())}"))
                 .Distinct().OrderBy(x => x, StringComparer.Ordinal))
            sb.Append(name).Append(';');
        return Hash128.Compute(sb.ToString()).ToString();
    }

    private static string ModelHash(string path) => AssetDatabase.GetAssetDependencyHash(path).ToString();

    /* ---------- bake ---------- */

    public static void Bake()
    {
        var sets = AllSets();
        var models = BodyModels(sets);
        if (models.Count == 0)
        {
            Debug.LogWarning("[SkinCover] No body models found (a model with a Body mesh and clothing from a Clothing Set): nothing to bake.");
            return;
        }
        var bake = AssetDatabase.LoadAssetAtPath<SkinCoverBake>(AssetPath);
        bool isNew = bake == null;
        if (isNew)
        {
            if (!AssetDatabase.IsValidFolder("Assets/Resources")) AssetDatabase.CreateFolder("Assets", "Resources");
            bake = ScriptableObject.CreateInstance<SkinCoverBake>();
        }
        bake.entries.Clear();
        bake.hems.Clear();
        bake.sources.Clear();

        var copies = new Dictionary<Mesh, Mesh>();
        var report = new StringBuilder();
        int pairs = 0;
        try
        {
            for (int m = 0; m < models.Count; m++)
            {
                string path = models[m];
                EditorUtility.DisplayProgressBar("Bake Skin Cover", Path.GetFileName(path), m / (float)models.Count);
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var go = Object.Instantiate(asset);
                go.hideFlags = HideFlags.HideAndDontSave;
                try
                {
                    var rs = go.GetComponentsInChildren<Renderer>(true);
                    var cloths = new List<(Renderer r, bool inside)>();
                    var skins = new List<Renderer>();
                    foreach (var r in rs)
                    {
                        if (MeshOf(r) == null) continue;
                        if (PieceIn(sets, r.gameObject.name, out bool inside)) cloths.Add((r, inside));
                        else if (PlayerBody.IsSkinName(r.gameObject.name)) skins.Add(r);
                    }
                    int before = pairs;
                    foreach (var skin in skins)
                    {
                        var skinMesh = MeshOf(skin);
                        var readSkin = Readable(skinMesh, copies);
                        var root = DesignWrap.BodyRootOf(skin);
                        var skinToRoot = root.worldToLocalMatrix * skin.transform.localToWorldMatrix;
                        int triangles = TriangleCount(skinMesh);
                        foreach (var (cloth, inside) in cloths)
                        {
                            var clothMesh = MeshOf(cloth);
                            var readCloth = Readable(clothMesh, copies);
                            // In the Body's frame (as SkinCover does at runtime: clothing is modeled where the Body is).
                            var clothToRoot = SkinCover.ClothInBodyFrame ? skinToRoot : root.worldToLocalMatrix * cloth.transform.localToWorldMatrix;
                            for (int pass = 0; pass < (inside ? 2 : 1); pass++)
                            {
                                var covered = SkinCover.Compute(readSkin, skinToRoot, readCloth, clothToRoot, pass == 1);
                                if (covered.Length != triangles) continue;
                                bake.entries.Add(new SkinCoverBake.Entry
                                {
                                    skin = skinMesh, cloth = clothMesh, inside = pass == 1,
                                    triangles = triangles, points = 4, bits = SkinCoverBake.PackPoints(covered)
                                });
                                pairs++;
                            }
                        }
                    }
                    var bodySkin = skins.FirstOrDefault(r => r.gameObject.name.IndexOf("Body", StringComparison.OrdinalIgnoreCase) >= 0) ??
                                   skins.FirstOrDefault();
                    foreach (var (cloth, _) in cloths)
                    {
                        var clothMesh = MeshOf(cloth);
                        if (bake.hems.Any(h => h.cloth == clothMesh)) continue;
                        var root = DesignWrap.BodyRootOf(cloth);
                        var frame = SkinCover.ClothInBodyFrame && bodySkin != null ? bodySkin.transform : cloth.transform;
                        var mtx = root.worldToLocalMatrix * frame.localToWorldMatrix;
                        float y = float.PositiveInfinity;
                        foreach (var v in Readable(clothMesh, copies).vertices) y = Mathf.Min(y, mtx.MultiplyPoint3x4(v).y);
                        if (!float.IsPositiveInfinity(y)) bake.hems.Add(new SkinCoverBake.Hem { cloth = clothMesh, lowest = y });
                    }
                    bake.sources.Add(new SkinCoverBake.Source { path = path, hash = ModelHash(path) });
                    report.AppendLine($"  {path}: {skins.Count} skin mesh(es) × {cloths.Count} clothing mesh(es), {pairs - before} baked.");
                }
                finally { Object.DestroyImmediate(go); }
            }
            bake.sources.Add(new SkinCoverBake.Source { path = SetsSource, hash = SetsHash(sets) });
            bake.bakedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            bake.version = SkinCoverBake.CurrentVersion;
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            foreach (var c in copies.Values) if (c != null && !AssetDatabase.Contains(c)) Object.DestroyImmediate(c);
        }

        if (isNew) AssetDatabase.CreateAsset(bake, AssetPath);
        EditorUtility.SetDirty(bake);
        AssetDatabase.SaveAssets();
        SkinCover.ForgetBake();
        Debug.Log($"[SkinCover] Baked {pairs} skin/clothing pairs from {models.Count} body model(s) into {AssetPath}:\n{report}", bake);
    }

    /* ---------- out of date? ---------- */

    /// <summary>Why the bake is out of date (empty: it isn't). For Check Everything.</summary>
    public static List<string> Problems()
    {
        var problems = new List<string>();
        var sets = AllSets();
        var models = BodyModels(sets);
        var bake = AssetDatabase.LoadAssetAtPath<SkinCoverBake>(AssetPath);
        if (bake == null)
        {
            if (models.Count > 0) problems.Add("No Skin Cover bake yet: Tools → Mall Sim → Characters → Bake Skin Cover (skin is worked out at runtime until then).");
            return problems;
        }
        if (bake.version < SkinCoverBake.CurrentVersion)
            problems.Add("The Skin Cover bake was made the older way (each piece from its own object, which can sit apart from the Body " +
                         "with Optimize Game Objects: long dresses missed the legs): bake again.");
        else if (bake.entries.Exists(e => e != null && e.points != 4))
            problems.Add("The Skin Cover bake is in the older format (whole triangles only, so a waist half under a shirt and half " +
                         "under shorts stays): bake again.");
        foreach (var src in bake.sources)
        {
            if (src.path == SetsSource)
            {
                if (src.hash != SetsHash(sets)) problems.Add("Clothing Sets changed since the Skin Cover bake (pieces or Covers Inside): bake again.");
                continue;
            }
            if (!File.Exists(src.path)) problems.Add($"'{src.path}' was baked but is gone: bake again.");
            else if (src.hash != ModelHash(src.path)) problems.Add($"'{Path.GetFileName(src.path)}' changed since the Skin Cover bake: bake again.");
        }
        foreach (var path in models)
            if (!bake.sources.Any(s => s.path == path)) problems.Add($"'{Path.GetFileName(path)}' isn't in the Skin Cover bake: bake again.");
        return problems;
    }

    /* ---------- helpers ---------- */

    private static Mesh MeshOf(Renderer r) =>
        r is SkinnedMeshRenderer smr ? smr.sharedMesh : r != null && r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;

    private static int TriangleCount(Mesh m)
    {
        int n = 0;
        for (int s = 0; s < m.subMeshCount; s++) n += (int)m.GetIndexCount(s) / 3;
        return n;
    }

    // A mesh whose vertices and triangles can be read (a copy when Read/Write is off), same triangle order.
    private static Mesh Readable(Mesh m, Dictionary<Mesh, Mesh> copies)
    {
        if (m.isReadable) return m;
        if (copies.TryGetValue(m, out var c)) return c;
        using (var data = Mesh.AcquireReadOnlyMeshData(m))
        {
            var d = data[0];
            var verts = new NativeArray<Vector3>(d.vertexCount, Allocator.Temp);
            d.GetVertices(verts);
            c = new Mesh { name = m.name + " (bake copy)", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            c.SetVertices(verts);
            verts.Dispose();
            c.subMeshCount = d.subMeshCount;
            for (int s = 0; s < d.subMeshCount; s++)
            {
                var idx = new NativeArray<int>(d.GetSubMesh(s).indexCount, Allocator.Temp);
                d.GetIndices(idx, s);
                c.SetIndices(idx, MeshTopology.Triangles, s, false);
                idx.Dispose();
            }
        }
        return copies[m] = c;
    }
}

/// <summary>Says when a baked body model is imported again (its Skin Cover bake is out of date).</summary>
public class SkinCoverBakeWatcher : AssetPostprocessor
{
    private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
    {
        if (imported.Length == 0) return;
        bool model = false;
        foreach (var p in imported)
        {
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (ext == ".fbx" || ext == ".obj") { model = true; break; }
        }
        if (!model) return;
        var bake = AssetDatabase.LoadAssetAtPath<SkinCoverBake>(SkinCoverBaker.AssetPath);
        if (bake == null) return;
        foreach (var p in imported)
            if (bake.sources.Exists(s => s.path == p))
                Debug.LogWarning($"[SkinCover] '{Path.GetFileName(p)}' changed: run Tools → Mall Sim → Characters → Bake Skin Cover " +
                                 "again (until then its skin is worked out at runtime where the triangle count changed).");
    }
}
