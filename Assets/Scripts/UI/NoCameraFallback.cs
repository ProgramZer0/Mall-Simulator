using UnityEngine;

/// <summary>
/// When no camera is drawing to the screen (between scenes, while your player is being swapped for a new
/// one...), a black screen instead of Unity's "No cameras rendering". Made by itself when the game starts:
/// nothing to set up. It's off whenever any other camera draws to the screen.
/// </summary>
public class NoCameraFallback : MonoBehaviour
{
    private Camera cam;
    private static Camera[] All = new Camera[64];
    private int emptyFrames;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Create()
    {
        var go = new GameObject("No Camera Fallback (black screen)");
        go.hideFlags = HideFlags.DontSave;
        DontDestroyOnLoad(go);
        go.AddComponent<NoCameraFallback>();
    }

    private void Awake()
    {
        cam = gameObject.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.black;
        cam.cullingMask = 0; // draws nothing, just black
        cam.depth = -100f;
        cam.useOcclusionCulling = false;
        cam.allowHDR = false;
        cam.allowMSAA = false;
        cam.enabled = false;
    }

    // After everything else has had its say this frame about which cameras are on.
    private void LateUpdate()
    {
        bool other = false;
        var main = Camera.main;
        if (main != null && main != cam && main.isActiveAndEnabled) other = true;
        else
        {
            if (Camera.allCamerasCount > All.Length) All = new Camera[Camera.allCamerasCount * 2];
            int n = Camera.GetAllCameras(All); // only the enabled ones
            for (int i = 0; i < n && i < All.Length; i++)
            {
                var c = All[i];
                if (c != null && c != cam && c.targetTexture == null && c.isActiveAndEnabled) { other = true; break; }
            }
            System.Array.Clear(All, 0, All.Length);
        }
        // On only after a few frames with nothing (a camera switched off for a frame, e.g. while the player's
        // swapped, isn't worth a whole extra camera render), off straight away when there's one.
        emptyFrames = other ? 0 : emptyFrames + 1;
        bool want = emptyFrames >= 3;
        if (cam.enabled != want) cam.enabled = want;
    }
}
