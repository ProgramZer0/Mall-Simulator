using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// A security camera in the mall: each save takes a picture from it for the lobby's security monitors
/// (SecurityMonitor). Put it on a Camera (turned off: it only renders when a save is made) aimed like a
/// ceiling camera. Up to 6 are used, lowest Order first; Camera Name shows on the monitor.
///
/// Pan Angle above 0: it takes a panorama instead, turning across Pan Angle (centered on where it's aimed) a
/// slice at a time and putting the slices side by side, and the monitor sweeps slowly left and right across it
/// like a real CCTV camera. 0: one still picture.
/// The picture gets a CCTV look (grainy, a little washed out, scanlines, dark edges); the monitor adds the
/// name and the time on top.
/// </summary>
[RequireComponent(typeof(Camera))]
public class SecurityCamera : MonoBehaviour
{
    [Tooltip("Shown on the lobby monitor (\"Food Court\").")]
    [SerializeField] private string cameraName = "Camera";
    [Tooltip("Which monitor it goes to: lowest first (only the first 6 are used).")]
    [SerializeField] private int order;
    [Tooltip("How far the monitor sweeps left to right, in degrees (centered on where the camera's aimed). 0: a still picture.")]
    [SerializeField, Range(0f, 180f)] private float panAngle = 60f;
    [Tooltip("Panorama: how many narrow shots it's made of (more: straighter lines, a little slower to save).")]
    [SerializeField, Range(2, 24)] private int slices = 8;
    [Tooltip("How washed out the picture is (0: full color, 1: black and white).")]
    [SerializeField, Range(0f, 1f)] private float washedOut = 0.55f;
    [Tooltip("Grain (0: none).")]
    [SerializeField, Range(0f, 0.3f)] private float grain = 0.06f;

    public string CameraName => string.IsNullOrWhiteSpace(cameraName) ? name : cameraName;

    private const int MaxStripWidth = 4096;

    private static readonly List<SecurityCamera> all = new();

    private void Awake() => GetComponent<Camera>().enabled = false;
    private void OnEnable() => all.Add(this);
    private void OnDisable() => all.Remove(this);

    /// <summary>
    /// Saving: a picture (or panorama) from each camera (up to Count) into the slot's folder, older extra pictures
    /// removed. Returns each camera's name, in monitor order; Views: how much of each picture the monitor shows
    /// at once (1: all of it, a still; less: a panorama it sweeps across).
    /// </summary>
    public static List<string> CaptureAll(string slot, Vector2Int size, int count, out List<float> views)
    {
        var names = new List<string>();
        views = new List<float>();
        var cams = new List<SecurityCamera>(all);
        cams.RemoveAll(c => c == null);
        cams.Sort((a, b) => a.order != b.order ? a.order.CompareTo(b.order) : string.CompareOrdinal(a.CameraName, b.CameraName));
        int i = 0;
        for (; i < cams.Count && i < count; i++)
        {
            float view = 1f;
            try
            {
                var pic = cams[i].panAngle > 0.5f ? cams[i].CaptureStrip(size, out view) : cams[i].Capture(size);
                File.WriteAllBytes(SaveFiles.CameraFile(slot, i), pic.EncodeToJPG(80));
                if (pic != shot) Destroy(pic);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[SecurityCamera] '{cams[i].name}' couldn't take its picture: {e.Message}", cams[i]);
            }
            names.Add(cams[i].CameraName);
            views.Add(view);
        }
        for (; i < count; i++) // fewer cameras than before: no stale pictures
            if (File.Exists(SaveFiles.CameraFile(slot, i))) File.Delete(SaveFiles.CameraFile(slot, i));
        return names;
    }

    /// <summary>CaptureAll one camera per frame (a coroutine step), filling names and views.</summary>
    public static System.Collections.IEnumerator CaptureSpread(string slot, Vector2Int size, int count, List<string> names, List<float> views)
    {
        var cams = new List<SecurityCamera>(all);
        cams.RemoveAll(c => c == null);
        cams.Sort((a, b) => a.order != b.order ? a.order.CompareTo(b.order) : string.CompareOrdinal(a.CameraName, b.CameraName));
        int i = 0;
        for (; i < cams.Count && i < count; i++)
        {
            yield return null; // (one a frame)
            float view = 1f;
            var camera = cams[i];
            if (camera == null) { names.Add(""); views.Add(1f); continue; }
            try
            {
                var pic = camera.panAngle > 0.5f ? camera.CaptureStrip(size, out view) : camera.Capture(size);
                File.WriteAllBytes(SaveFiles.CameraFile(slot, i), pic.EncodeToJPG(80));
                if (pic != shot) Destroy(pic);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[SecurityCamera] '{camera.name}' couldn't take its picture: {e.Message}", camera);
            }
            names.Add(camera.CameraName);
            views.Add(view);
        }
        for (; i < count; i++)
            if (File.Exists(SaveFiles.CameraFile(slot, i))) File.Delete(SaveFiles.CameraFile(slot, i));
    }

    /// <summary>The old way (one still picture): CaptureAll with every view 1.</summary>
    public static List<string> CaptureAll(string slot, Vector2Int size, int count) => CaptureAll(slot, size, count, out _);

    private static Texture2D shot;

    // One still picture, the camera as it's set.
    private Texture2D Capture(Vector2Int size)
    {
        var cam = GetComponent<Camera>();
        if (shot == null || shot.width != size.x || shot.height != size.y)
        {
            if (shot != null) Destroy(shot);
            shot = new Texture2D(size.x, size.y, TextureFormat.RGB24, false);
        }
        RenderInto(cam, shot, 0, size.x, size.y);
        Cctv(shot, edgesOnSides: true);
        shot.Apply();
        return shot;
    }

    // A panorama: narrow shots turned across Pan Angle plus one screen's width, side by side. Each pixel is the
    // same size it would be in the middle of a still picture, so things keep their shape. View: the part of it
    // one screen shows (its width over the strip's).
    private Texture2D CaptureStrip(Vector2Int size, out float view)
    {
        var cam = GetComponent<Camera>();
        float vFov = cam.fieldOfView * Mathf.Deg2Rad;
        float pxPerRad = size.y * 0.5f / Mathf.Tan(vFov * 0.5f);   // the middle of a still picture's scale
        float screenAngle = size.x / pxPerRad;                      // one screen's width, as an angle
        float total = panAngle * Mathf.Deg2Rad + screenAngle;
        float slice = total / slices;
        int sliceW = Mathf.Max(4, Mathf.RoundToInt(2f * pxPerRad * Mathf.Tan(slice * 0.5f)));
        int stripW = Mathf.Min(MaxStripWidth, sliceW * slices);
        view = Mathf.Clamp01((float)size.x / stripW);

        var strip = new Texture2D(stripW, size.y, TextureFormat.RGB24, false);
        var t = transform;
        Quaternion aimed = t.rotation;
        try
        {
            cam.aspect = (float)sliceW / size.y; // (the vertical view stays as set; each slice is narrow)
            for (int k = 0; k < slices; k++)
            {
                int x = k * sliceW;
                if (x + sliceW > stripW) break;
                float yaw = (-total * 0.5f + (k + 0.5f) * slice) * Mathf.Rad2Deg;
                t.rotation = Quaternion.AngleAxis(yaw, Vector3.up) * aimed; // turned about the world's up: level
                RenderInto(cam, strip, x, sliceW, size.y);
            }
        }
        finally
        {
            t.rotation = aimed;
            cam.ResetAspect();
        }
        Cctv(strip, edgesOnSides: false); // (the monitor shows only part of it: no dark sides baked in)
        strip.Apply();
        return strip;
    }

    // Renders the camera into a w x h part of the texture, starting at column x.
    private static void RenderInto(Camera cam, Texture2D into, int x, int w, int h)
    {
        var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
        var oldTarget = cam.targetTexture;
        var oldActive = RenderTexture.active;
        try
        {
            cam.targetTexture = rt;
            cam.Render();
            RenderTexture.active = rt;
            into.ReadPixels(new Rect(0, 0, w, h), x, 0);
        }
        finally
        {
            cam.targetTexture = oldTarget;
            RenderTexture.active = oldActive;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    // Washed out with a slight green-grey tint, scanlines, grain and dark edges (top and bottom; the sides too
    // for a still picture).
    private void Cctv(Texture2D tex, bool edgesOnSides)
    {
        var px = tex.GetPixels32();
        int w = tex.width, h = tex.height;
        var rng = new System.Random(GetInstanceID());
        float cx = w * 0.5f, cy = h * 0.5f, maxD = edgesOnSides ? cx * cx + cy * cy : cy * cy;
        for (int y = 0; y < h; y++)
        {
            float line = (y & 1) == 0 ? 1f : 0.86f;
            float dy = y - cy;
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                Color32 c = px[i];
                float r = c.r / 255f, g = c.g / 255f, b = c.b / 255f;
                float lum = 0.299f * r + 0.587f * g + 0.114f * b;
                r = Mathf.Lerp(r, lum * 0.92f, washedOut);
                g = Mathf.Lerp(g, lum * 1.02f, washedOut);
                b = Mathf.Lerp(b, lum * 0.95f, washedOut);
                float dx = edgesOnSides ? x - cx : 0f;
                float shade = line * (1f - 0.45f * ((dx * dx + dy * dy) / maxD) * (edgesOnSides ? 1f : 0.6f));
                float n = (float)(rng.NextDouble() * 2.0 - 1.0) * grain;
                px[i] = new Color32((byte)(Mathf.Clamp01(r * shade + n) * 255f), (byte)(Mathf.Clamp01(g * shade + n) * 255f),
                                    (byte)(Mathf.Clamp01(b * shade + n) * 255f), 255);
            }
        }
        tex.SetPixels32(px);
    }

    private void OnDrawGizmos()
    {
        Gizmos.color = new Color(0.9f, 0.2f, 0.2f, 0.9f);
        Vector3 p = transform.position;
        Gizmos.DrawWireSphere(p, 0.15f);
        Gizmos.DrawLine(p, p + transform.forward * 1.5f);
        if (panAngle <= 0.5f) return;
        // The sweep: where the middle of the monitor points at each end.
        Gizmos.color = new Color(0.9f, 0.2f, 0.2f, 0.4f);
        Gizmos.DrawLine(p, p + Quaternion.AngleAxis(-panAngle * 0.5f, Vector3.up) * transform.forward * 1.2f);
        Gizmos.DrawLine(p, p + Quaternion.AngleAxis(panAngle * 0.5f, Vector3.up) * transform.forward * 1.2f);
    }
}
