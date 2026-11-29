#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Sets the root settings on every clip in the selected model files (or every model file in the selected
/// folders) in one go, instead of clip by clip:
/// - Root Transform Rotation: Bake Into Pose, Based Upon Original.
/// - Root Transform Position (Y): Bake Into Pose, Based Upon Original, Offset 0 (the height as animated; Feet
///   makes the body bounce as the feet swap).
/// - Root Transform Position (XZ): left as it is, unless you use the "+ XZ" item (for In Place clips only;
///   a clip that travels would then drift off the capsule).
/// Right-click in the Project window: Mall Sim > Animation.
/// </summary>
public static class BakeRootTool
{
    [MenuItem("Assets/Mall Sim/Animation/Bake Root Into Pose (Rotation + Y)")]
    private static void BakeRotationAndY() => Run(false);

    [MenuItem("Assets/Mall Sim/Animation/Bake Root Into Pose (Rotation + Y + XZ, In Place clips)")]
    private static void BakeAll() => Run(true);

    [MenuItem("Assets/Mall Sim/Animation/Bake Root Into Pose (Rotation + Y)", true)]
    [MenuItem("Assets/Mall Sim/Animation/Bake Root Into Pose (Rotation + Y + XZ, In Place clips)", true)]
    private static bool CanRun() => Selection.assetGUIDs.Length > 0;

    private static void Run(bool xz)
    {
        var paths = new HashSet<string>();
        foreach (var guid in Selection.assetGUIDs)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (AssetDatabase.IsValidFolder(path))
            {
                foreach (var g in AssetDatabase.FindAssets("t:Model", new[] { path }))
                    paths.Add(AssetDatabase.GUIDToAssetPath(g));
            }
            else paths.Add(path);
        }

        int files = 0, clips = 0;
        try
        {
            AssetDatabase.StartAssetEditing();
            foreach (var path in paths)
            {
                if (AssetImporter.GetAtPath(path) is not ModelImporter importer || !importer.importAnimation) continue;
                var list = importer.clipAnimations;
                if (list == null || list.Length == 0) list = importer.defaultClipAnimations; // never edited: the defaults
                if (list == null || list.Length == 0) continue;
                foreach (var c in list)
                {
                    c.lockRootRotation = true;      // Bake Into Pose
                    c.keepOriginalOrientation = true; // Based Upon Original
                    c.lockRootHeightY = true;
                    c.keepOriginalPositionY = true;  // Based Upon Original (Feet pins the lowest foot each frame:
                    c.heightFromFeet = false;        // the body bounces as the feet swap)
                    c.heightOffset = 0f;
                    if (xz)
                    {
                        c.lockRootPositionXZ = true;
                        c.keepOriginalPositionXZ = true; // Based Upon Original
                    }
                    clips++;
                }
                importer.clipAnimations = list;
                importer.SaveAndReimport();
                files++;
                Debug.Log($"[BakeRootTool] {Path.GetFileName(path)}: {list.Length} clip(s) set");
            }
        }
        finally
        {
            AssetDatabase.StopAssetEditing();
        }
        Debug.Log($"[BakeRootTool] Done: {clips} clip(s) in {files} file(s)" + (files == 0 ? " (select model files or folders with animations)" : ""));
    }
}
#endif
