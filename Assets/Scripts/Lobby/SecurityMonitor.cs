using System.Collections.Generic;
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

    public enum Turn { None, Right90, UpsideDown180, Left90 }
    [Tooltip("Turns the picture (and No Signal) on the screen, for a screen mesh whose UVs are on their side " +
             "(a model from Blender, say). Right 90: turned clockwise.")]
    [SerializeField] private Turn turnPicture = Turn.None;
    [Tooltip("Mirrors the picture left to right (after turning it), for UVs that are flipped.")]
    [SerializeField] private bool mirror;

    [Header("Panning (cameras with a Pan Angle)")]
    [Tooltip("Seconds for one sweep from one side to the other.")]
    [SerializeField, Min(0.5f)] private float panSeconds = 8f;
    [Tooltip("Seconds it stops at each end before sweeping back.")]
    [SerializeField, Min(0f)] private float pauseAtEnds = 1.5f;

    [Header("No Signal")]
    [Tooltip("How many times a second No Signal jumps to a new spot, so the static looks alive (0: a still picture).")]
    [SerializeField, Min(0f)] private float staticFps = 20f;

    [Header("Switching saves")]
    [Tooltip("Seconds of No Signal when the save shown changes, before the new one's camera comes on.")]
    [SerializeField, Min(0f)] private float switchFlashSeconds = 0.5f;
    [Tooltip("Each screen comes back this much after the one before (by Index), like a bank of monitors switching over.")]
    [SerializeField, Min(0f)] private float switchStagger = 0.06f;

    private float view = 1f;   // how much of the picture shows at once (1: all of it, a still)
    private string stProperty;
    private bool shownOnce;    // (the first picture comes straight on)
    private string pendingSlot;
    private float pendingAt = -1f;
    private float panStart;    // the sweep starts from its beginning when a picture comes on
    private bool showingStatic;
    private float nextStatic;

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
        // Looked at in the last moment, else the one picked in the office (a new mall: no signal, it has no
        // cameras yet), else the last played.
        string want = Time.frameCount - lookedFrame <= 2 ? lookingAt : null;
        bool newMall = OfficeMall.Instance != null && OfficeMall.Instance.Choice == OfficeMall.NewMall;
        if (want == null && newMall) want = "";
        if (want == null && OfficeMall.Instance != null && OfficeMall.Instance.SaveToLoad is string chosen) want = chosen;
        want ??= showing ?? SaveFiles.LastPlayed;
        if (want.Length > 0) showing = want;
        if (want != shown)
        {
            shown = want;
            if (!shownOnce || switchFlashSeconds <= 0f) { shownOnce = true; Show(want); }
            else
            {
                // A different save: No Signal for a moment, then its camera, from the start of its sweep.
                Show("");
                pendingSlot = want;
                pendingAt = Time.unscaledTime + switchFlashSeconds + index * switchStagger;
            }
        }
        if (pendingAt >= 0f && Time.unscaledTime >= pendingAt)
        {
            pendingAt = -1f;
            Show(pendingSlot);
        }
        if (view < 0.999f && pendingAt < 0f) Pan();
        else if (showingStatic && staticFps > 0f && Time.unscaledTime >= nextStatic) JumpStatic();
    }

    // A panorama: sweep the part shown slowly from one side to the other and back, stopping at each end.
    // (It starts from one end each time a picture comes on; the screens come on a moment apart.)
    private void Pan()
    {
        if (screen == null) return;
        float cycle = 2f * (panSeconds + pauseAtEnds);
        float t = Mathf.Repeat(Time.unscaledTime - panStart, cycle);
        float at;
        if (t < pauseAtEnds) at = 0f;
        else if (t < pauseAtEnds + panSeconds) at = Ease((t - pauseAtEnds) / panSeconds);
        else if (t < 2f * pauseAtEnds + panSeconds) at = 1f;
        else at = 1f - Ease((t - 2f * pauseAtEnds - panSeconds) / panSeconds);
        SetWindow(at);
    }

    private static float Ease(float x) => x * x * (3f - 2f * x);

    // No Signal: the static jumps to a random spot (and way round) each frame of it, so it looks alive.
    private void JumpStatic()
    {
        nextStatic = Time.unscaledTime + 1f / staticFps;
        if (screen == null) return;
        stProperty ??= textureProperty + "_ST";
        block ??= new MaterialPropertyBlock();
        screen.GetPropertyBlock(block);
        float sx = Random.value < 0.5f ? 1f : -1f, sy = Random.value < 0.5f ? 1f : -1f;
        block.SetVector(stProperty, new Vector4(sx, sy, Random.value, Random.value));
        screen.SetPropertyBlock(block);
    }

    // Which part of the picture shows (at: 0 one end, 1 the other). A turned picture pans along its other axis.
    private void SetWindow(float at)
    {
        stProperty ??= textureProperty + "_ST";
        block ??= new MaterialPropertyBlock();
        screen.GetPropertyBlock(block);
        bool side = turnPicture == Turn.Right90 || turnPicture == Turn.Left90;
        float off = at * (1f - view);
        block.SetVector(stProperty, side ? new Vector4(1f, view, 0f, off) : new Vector4(view, 1f, off, 0f));
        screen.SetPropertyBlock(block);
    }

    // Turned copies, made once per picture and way (the pictures are small, and only change when a save is made).
    private static readonly Dictionary<(Texture, Turn, bool, bool), Texture2D> turned = new();

    // Repeat: a copy that tiles (No Signal's static moves around it), even when it isn't turned.
    private static Texture Turned(Texture src, Turn turn, bool mirror, bool repeat = false)
    {
        if (src == null || (turn == Turn.None && !mirror && !repeat)) return src;
        if (turned.TryGetValue((src, turn, mirror, repeat), out var made) && made != null) return made;

        // Leftovers from pictures that are gone (a newer save replaced them).
        var gone = new List<(Texture, Turn, bool, bool)>();
        foreach (var kv in turned) if (kv.Key.Item1 == null) { gone.Add(kv.Key); if (kv.Value != null) Destroy(kv.Value); }
        foreach (var k in gone) turned.Remove(k);

        // Read it through a RenderTexture (works for textures that aren't Read/Write enabled, like No Signal).
        int w = src.width, h = src.height;
        var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
        var was = RenderTexture.active;
        Graphics.Blit(src, rt);
        RenderTexture.active = rt;
        var read = new Texture2D(w, h, TextureFormat.RGBA32, false);
        read.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        read.Apply();
        RenderTexture.active = was;
        RenderTexture.ReleaseTemporary(rt);

        var from = read.GetPixels32();
        bool side = turn == Turn.Right90 || turn == Turn.Left90;
        int ow = side ? h : w, oh = side ? w : h;
        var to = new Color32[ow * oh];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
            {
                int mx = mirror ? ow - 1 - x : x;
                int sx, sy;
                switch (turn)
                {
                    case Turn.Right90: sx = w - 1 - y; sy = mx; break;      // clockwise
                    case Turn.Left90: sx = y; sy = h - 1 - mx; break;       // counter-clockwise
                    case Turn.UpsideDown180: sx = w - 1 - mx; sy = h - 1 - y; break;
                    default: sx = mx; sy = y; break;
                }
                to[y * ow + x] = from[sy * w + sx];
            }
        Destroy(read);
        made = new Texture2D(ow, oh, TextureFormat.RGBA32, false)
        {
            name = $"{src.name} ({turn}{(mirror ? ", mirrored" : "")})",
            wrapMode = repeat ? TextureWrapMode.Repeat : TextureWrapMode.Clamp,
        };
        made.SetPixels32(to);
        made.Apply(false, true); // (no longer readable: saves memory)
        turned[(src, turn, mirror, repeat)] = made;
        return made;
    }

    private void Show(string slot)
    {
        Texture pic = !string.IsNullOrEmpty(slot) ? SaveFiles.LoadCamera(slot, index) : null;
        var meta = pic != null ? SaveFiles.ReadMeta(slot) : null;
        // A panorama shows part at a time (older saves and still cameras: all of it).
        panStart = Time.unscaledTime;
        view = meta != null && index < meta.cameraViews.Count && meta.cameraViews[index] > 0.01f ? Mathf.Min(1f, meta.cameraViews[index]) : 1f;
        if (screen != null)
        {
            block ??= new MaterialPropertyBlock();
            screen.GetPropertyBlock(block);
            Texture show = pic != null ? pic : noSignal;
            showingStatic = pic == null && noSignal != null;
            if (show != null) block.SetTexture(textureProperty, Turned(show, turnPicture, mirror, repeat: showingStatic && staticFps > 0f));
            screen.SetPropertyBlock(block);
            SetWindow(0f); // (all of it for a still; the sweep's start for a panorama)
            if (view < 0.999f) Pan();
            else if (showingStatic && staticFps > 0f) JumpStatic();
        }
        if (label == null) return;
        if (meta == null) { label.text = "NO SIGNAL"; return; }
        string cam = index < meta.cameras.Count ? meta.cameras[index] : $"CAM {index + 1}";
        label.text = $"CAM {index + 1}  {cam.ToUpperInvariant()}\n{meta.SavedAt:MM/dd/yyyy  hh:mm tt}";
    }
}
