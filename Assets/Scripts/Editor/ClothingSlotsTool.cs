using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Tools → Mall Sim → Items → Fix Clothing Material Slots.
///
/// A remodeled clothing mesh with several parts (the cloth, Trim1, Trim2...) on a store prefab that still has one
/// material only draws its first part. This gives every renderer in the item prefabs (or the selected ones /
/// folders) one material per part:
///  - the cloth part (its material named like the mesh, else the first) keeps the prefab's own material, so each
///    tier keeps its look (cotton, wool, fleece...);
///  - every other part gets the model's own material for it (as imported from Blender).
/// A PaintParts entry on that renderer set to every material (-1) is set to just the cloth, so painting an item
/// doesn't paint over its trim.
/// </summary>
public static class ClothingSlotsTool
{
    private const string ItemsFolder = "Assets/Prefabs/Items";

    [MenuItem("Tools/Mall Sim/Items/Fix Clothing Material Slots", priority = 40)]
    private static void Run()
    {
        var paths = SelectedPrefabs();
        if (paths.Count == 0)
            paths = AssetDatabase.FindAssets("t:Prefab", new[] { ItemsFolder }).Select(AssetDatabase.GUIDToAssetPath).ToList();

        int fixedPrefabs = 0, fixedRenderers = 0;
        var report = new List<string>();
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                if (EditorUtility.DisplayCancelableProgressBar("Fix Clothing Material Slots", paths[i], (float)i / paths.Count)) break;
                if (!NeedsFix(paths[i])) continue;
                var root = PrefabUtility.LoadPrefabContents(paths[i]);
                int n = 0;
                try
                {
                    foreach (var r in root.GetComponentsInChildren<MeshRenderer>(true))
                        if (Fix(r, root, out string line)) { n++; report.Add($"{paths[i]}: {line}"); }
                    if (n > 0) PrefabUtility.SaveAsPrefabAsset(root, paths[i]);
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
                if (n > 0) { fixedPrefabs++; fixedRenderers += n; }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        foreach (var line in report) Debug.Log("[Clothing slots] " + line);
        Debug.Log($"[Clothing slots] Fixed {fixedRenderers} renderer(s) in {fixedPrefabs} prefab(s), of {paths.Count} looked at.");
    }

    // Quick look without opening the prefab: any renderer with fewer materials than its mesh has parts?
    private static bool NeedsFix(string path)
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (prefab == null) return false;
        foreach (var r in prefab.GetComponentsInChildren<MeshRenderer>(true))
            if (r.TryGetComponent<MeshFilter>(out var mf) && mf.sharedMesh != null && mf.sharedMesh.subMeshCount > r.sharedMaterials.Length)
                return true;
        return false;
    }

    private static bool Fix(MeshRenderer r, GameObject root, out string line)
    {
        line = null;
        if (!r.TryGetComponent<MeshFilter>(out var mf) || mf.sharedMesh == null) return false;
        var mesh = mf.sharedMesh;
        var have = r.sharedMaterials;
        if (mesh.subMeshCount <= have.Length) return false;

        var model = ModelMaterials(mesh);
        if (model == null || model.Length < mesh.subMeshCount)
        {
            Debug.LogWarning($"[Clothing slots] '{r.name}': couldn't find the model's materials for mesh '{mesh.name}' " +
                             $"({AssetDatabase.GetAssetPath(mesh)}), so it's left as it is.", r);
            return false;
        }
        int cloth = ClothSlot(model, mesh, ModelObjectName(mesh) ?? r.name);
        var mats = new Material[mesh.subMeshCount];
        for (int i = 0; i < mats.Length; i++) mats[i] = model[i];
        if (have.Length > 0 && have[0] != null) mats[cloth] = have[0]; // the prefab's own look stays on the cloth
        r.sharedMaterials = mats;

        // Painting it: just the cloth.
        foreach (var paint in root.GetComponentsInChildren<PaintParts>(true))
        {
            var so = new SerializedObject(paint);
            var parts = so.FindProperty("parts");
            if (parts == null) continue;
            for (int i = 0; i < parts.arraySize; i++)
            {
                var e = parts.GetArrayElementAtIndex(i);
                if (e.FindPropertyRelative("renderer").objectReferenceValue == r && e.FindPropertyRelative("materialIndex").intValue == -1)
                    e.FindPropertyRelative("materialIndex").intValue = cloth;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        line = $"'{r.name}' ({mesh.name}): {have.Length} → {mats.Length} material(s), cloth in slot {cloth} " +
               $"[{string.Join(", ", mats.Select(m => m != null ? m.name : "none"))}]";
        return true;
    }

    // The name of the object in the model that uses the mesh (Blender's object name: Hoddie, while its mesh may be Cube).
    private static string ModelObjectName(Mesh mesh)
    {
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh));
        if (model == null) return null;
        foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true)) if (mf.sharedMesh == mesh) return mf.gameObject.name;
        foreach (var smr in model.GetComponentsInChildren<SkinnedMeshRenderer>(true)) if (smr.sharedMesh == mesh) return smr.gameObject.name;
        return null;
    }

    // The materials the mesh's own model gives it (the renderer in the imported model that uses this mesh).
    private static Material[] ModelMaterials(Mesh mesh)
    {
        string path = AssetDatabase.GetAssetPath(mesh);
        if (string.IsNullOrEmpty(path)) return null;
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (model == null) return null;
        foreach (var r in model.GetComponentsInChildren<Renderer>(true))
        {
            Mesh m = r is SkinnedMeshRenderer smr ? smr.sharedMesh : r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;
            if (m == mesh) return r.sharedMaterials;
        }
        return null;
    }

    // The cloth: the material named like the mesh or its object (Hoddie on Hoddie), else the biggest part that
    // isn't trim (a leftover "Material" slot from Blender, or a mesh named Cube, picked the wrong one before).
    private static int ClothSlot(Material[] mats, Mesh mesh, string objectName)
    {
        foreach (string want in new[] { Squash(objectName), Squash(mesh.name) })
            if (want.Length > 0)
                for (int i = 0; i < mats.Length; i++) if (mats[i] != null && Squash(mats[i].name) == want) return i;
        int best = -1;
        long most = -1;
        for (int i = 0; i < mats.Length && i < mesh.subMeshCount; i++)
        {
            if (mats[i] != null && Squash(mats[i].name).Contains("trim")) continue;
            long n = (long)mesh.GetIndexCount(i);
            if (n > most) { most = n; best = i; }
        }
        return best >= 0 ? best : 0;
    }

    private static string Squash(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static List<string> SelectedPrefabs()
    {
        var result = new List<string>();
        foreach (var o in Selection.objects)
        {
            string p = AssetDatabase.GetAssetPath(o);
            if (string.IsNullOrEmpty(p)) continue;
            if (AssetDatabase.IsValidFolder(p))
                result.AddRange(AssetDatabase.FindAssets("t:Prefab", new[] { p }).Select(AssetDatabase.GUIDToAssetPath));
            else if (p.EndsWith(".prefab")) result.Add(p);
        }
        return result.Distinct().ToList();
    }
}
