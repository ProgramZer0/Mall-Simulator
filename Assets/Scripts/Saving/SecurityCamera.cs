using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// A security camera in the mall: each save takes a picture from it for the lobby's security monitors
/// (SecurityMonitor). Put it on a Camera (turned off: it only renders when a save is made) aimed like a
/// ceiling camera. Up to 6 are used, lowest Order first; Camera Name shows on the monitor.
/// The picture gets a CCTV look (grainy, a little washed out, scanlines, dark corners); the monitor adds the
/// name and the time on top.
/// </summary>
[RequireComponent(typeof(Camera))]
public class SecurityCamera : MonoBehaviour
{
    [Tooltip("Shown on the lobby monitor (\"Food Court\").")]
    [SerializeField] private string cameraName = "Camera";
    [Tooltip("Which monitor it goes to: lowest first (only the first 6 are used).")]
    [SerializeField] private int order;
    [Tooltip("How washed out the picture is (0: full color, 1: black and white).")]
    [SerializeField, Range(0f, 1f)] private float washedOut = 0.55f;
    [Tooltip("Grain (0: none).")]
    [SerializeField, Range(0f, 0.3f)] private float grain = 0.06f;

    public string CameraName => string.IsNullOrWhiteSpace(cameraName) ? name : cameraName;

    private static readonly List<SecurityCamera> all = new();

    private void Awake() => GetComponent<Camera>().enabled = false;
    private void OnEnable() => all.Add(this);
    private void OnDisable() => all.Remove(this);

    /// <summary>
    /// Saving: a picture from each camera (up to Count) into the slot's folder, older extra pictures removed.
    /// Returns each picture's camera name, in monitor order.
    /// </summary>
    public static List<string> CaptureAll(string slot, Vector2Int size, int count)
    {
        var names = new List<string>();
        var cams = new List<SecurityCamera>(all);
        cams.RemoveAll(c => c == null);
        cams.Sort((a, b) => a.order != b.order ? a.order.CompareTo(b.order) : string.CompareOrdinal(a.CameraName, b.CameraName));
        int i = 0;
        for (; i < cams.Count && i < count; i++)
        {
            try
            {
                File.WriteAllBytes(SaveFiles.CameraFile(slot, i), cams[i].Capture(size).EncodeToJPG(80));
                names.Add(cams[i].CameraName);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[SecurityCamera] '{cams[i].name}' couldn't take its picture: {e.Message}", cams[i]);
                names.Add(cams[i].CameraName);
            }
        }
        for (; i < count; i++) // fewer cameras than before: no stale pictures
            if (File.Exists(SaveFiles.CameraFile(slot, i))) File.Delete(SaveFiles.CameraFile(slot, i));
        return names;
    }

    private static Texture2D shot;

    private Texture2D Capture(Vector2Int size)
    {
        var cam = GetComponent<Camera>();
        var rt = RenderTexture.GetTemporary(size.x, size.y, 24, RenderTextureFormat.ARGB32);
        var oldTarget = cam.targetTexture;
        var oldActive = RenderTexture.active;
        try
        {
            cam.targetTexture = rt;
            cam.Render();
            RenderTexture.active = rt;
            if (shot == null || shot.width != size.x || shot.height != size.y)
            {
                if (shot != null) Destroy(shot);
                shot = new Texture2D(size.x, size.y, TextureFormat.RGB24, false);
            }
            shot.ReadPixels(new Rect(0, 0, size.x, size.y), 0, 0);
            Cctv(shot);
            shot.Apply();
            return shot;
        }
        finally
        {
            cam.targetTexture = oldTarget;
            RenderTexture.active = oldActive;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    // Washed out with a slight green-grey tint, scanlines, grain and dark corners.
    private void Cctv(Texture2D tex)
    {
        var px = tex.GetPixels32();
        int w = tex.width, h = tex.height;
        var rng = new System.Random(GetInstanceID());
        float cx = w * 0.5f, cy = h * 0.5f, maxD = cx * cx + cy * cy;
        for (int y = 0; y < h; y++)
        {
            float line = (y & 1) == 0 ? 1f : 0.86f;
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                Color32 c = px[i];
                float r = c.r / 255f, g = c.g / 255f, b = c.b / 255f;
                float lum = 0.299f * r + 0.587f * g + 0.114f * b;
                r = Mathf.Lerp(r, lum * 0.92f, washedOut);
                g = Mathf.Lerp(g, lum * 1.02f, washedOut);
                b = Mathf.Lerp(b, lum * 0.95f, washedOut);
                float dx = x - cx, dy = y - cy;
                float shade = line * (1f - 0.45f * ((dx * dx + dy * dy) / maxD));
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
        Gizmos.DrawWireSphere(transform.position, 0.15f);
        Gizmos.DrawLine(transform.position, transform.position + transform.forward * 1.5f);
    }
}
