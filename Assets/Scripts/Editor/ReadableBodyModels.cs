using UnityEditor;

/// <summary>
/// Keeps Read/Write on for the player body models (anything under Assets/Animations/Player, plus Player.Rigged*).
/// Hiding the skin under clothing (SkinCover) and the Design Station read their meshes; with Read/Write off the
/// body pokes through clothes. A re-import or a changed import setting had turned it back off.
/// </summary>
public class ReadableBodyModels : AssetPostprocessor
{
    private void OnPreprocessModel()
    {
        string p = assetPath.Replace('\\', '/');
        if (!p.StartsWith("Assets/Animations/Player/") && !p.Contains("/Player.Rigged")) return;
        var importer = (ModelImporter)assetImporter;
        if (!importer.isReadable) importer.isReadable = true;
    }
}
