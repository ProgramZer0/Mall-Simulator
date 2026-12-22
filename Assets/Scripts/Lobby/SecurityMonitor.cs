using TMPro;
using UnityEngine;

/// <summary>
/// One of the office's security monitors (the lobby): shows a save's security camera picture (SecurityCamera,
/// taken when it was saved). All monitors show the same save: the one you're looking at (a Load Save door),
/// else the one picked to open, else the last one played. No picture: No Signal.
///
/// Setup: on each screen, Index 0-5, with the screen's Renderer (a Quad with an unlit material is best) and
/// optionally a TMP Label over it for the camera's name and the save's time. Pictures are on the host's
/// machine: players who joined someone else's lobby see No Signal for now.
/// </summary>
public class SecurityMonitor : MonoBehaviour
{
    [Tooltip("Which camera this screen shows (0 = the first).")]
    [SerializeField, Range(0, SaveFiles.CameraCount - 1)] private int index;
    [SerializeField] private Renderer screen;
    [Tooltip("The texture property on the screen's material (_BaseMap for URP Lit/Unlit, _MainTex for Built-in).")]
    [SerializeField] private string textureProperty = "_BaseMap";
    [Tooltip("Shown with no picture (no save, or fewer cameras).")]
    [SerializeField] private Texture noSignal;
    [Tooltip("Optional: the camera's name and the time it was saved.")]
    [SerializeField] private TMP_Text label;

    private static string showing;      // the save every monitor shows now
    private static string lookingAt;    // a Load Save door looked at this frame
    private static int lookedFrame = -10;
    private string shown = "\\0";
    private MaterialPropertyBlock block;

    /// <summary>Looking at a save's door this frame: the monitors switch to it (call every frame you look).</summary>
    public static void Preview(string slot)
    {
        lookingAt = slot;
        lookedFrame = Time.frameCount;
    }

    private void Update()
    {
        // Looked at in the last moment, else the one picked in the office, else the last played.
        string want = Time.frameCount - lookedFrame <= 2 ? lookingAt : null;
        if (want == null && OfficeMall.Instance != null && OfficeMall.Instance.SaveToLoad is string chosen &&
            chosen != OfficeMall.NewMall) want = chosen;
        want ??= showing ?? SaveFiles.LastPlayed;
        showing = want;
        if (want == shown) return;
        shown = want;
        Show(want);
    }

    private void Show(string slot)
    {
        Texture pic = !string.IsNullOrEmpty(slot) ? SaveFiles.LoadCamera(slot, index) : null;
        if (screen != null)
        {
            block ??= new MaterialPropertyBlock();
            screen.GetPropertyBlock(block);
            if (pic != null || noSignal != null) block.SetTexture(textureProperty, pic != null ? pic : noSignal);
            screen.SetPropertyBlock(block);
        }
        if (label == null) return;
        var meta = pic != null ? SaveFiles.ReadMeta(slot) : null;
        if (meta == null) { label.text = "NO SIGNAL"; return; }
        string cam = index < meta.cameras.Count ? meta.cameras[index] : $"CAM {index + 1}";
        label.text = $"CAM {index + 1}  {cam.ToUpperInvariant()}\n{meta.SavedAt:MM/dd/yyyy  hh:mm tt}";
    }
}
