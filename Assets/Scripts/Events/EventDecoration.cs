using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Something in the mall that's only there during certain events or seasons: a Christmas tree, banners, a
/// pumpkin stand. Put it on the decoration's root object in the scene where it should stand, and list the
/// events (or seasons) it's for. The MallEventManager (host) brings decorations in one at a time while one of
/// their events runs, each when nobody is standing where it goes, and takes them away again the same way after.
///
/// Leave it switched on in the scene to place and edit it; it hides itself when the game starts.
/// Solid ones (with colliders customers walk round) update the customers' walkable area as they come and go.
/// </summary>
public class EventDecoration : MonoBehaviour
{
    public enum Appear { Pop, Grow, Instant }

    [Tooltip("Shown while any of these is running (events or seasons from the MallEventManager's lists).")]
    public List<MallEventDef> events = new();
    [Tooltip("Lower comes first; the same number: any order.")]
    public int order;
    [Tooltip("How it comes in and goes: Pop (grows with a little overshoot), Grow (grows smoothly) or Instant.")]
    public Appear appear = Appear.Pop;
    [Tooltip("How long coming in (or going) takes, in seconds.")]
    [Min(0f)] public float appearSeconds = 0.6f;

    private Vector3 fullScale;
    private Bounds space;
    private bool blocks, prepared;
    private float t;      // 0 gone .. 1 fully in
    private int heading;  // +1 coming in, -1 going, 0 still

    /// <summary>Where it stands (its renderers and colliders, in the world), to keep clear of people.</summary>
    public Bounds Space => space;
    /// <summary>Has colliders customers have to walk round.</summary>
    public bool BlocksWalking => blocks;
    /// <summary>In (or coming in).</summary>
    public bool Shown => heading > 0 || (heading == 0 && t >= 1f);

    /// <summary>Once, at load (the manager): measure it, then hide it.</summary>
    public void Prepare()
    {
        if (prepared) return;
        prepared = true;
        bool was = gameObject.activeSelf;
        if (!was) gameObject.SetActive(true); // (bounds only exist while it's on)
        fullScale = transform.localScale;
        bool any = false;
        foreach (var r in GetComponentsInChildren<Renderer>())
        {
            if (!any) { space = r.bounds; any = true; } else space.Encapsulate(r.bounds);
        }
        foreach (var c in GetComponentsInChildren<Collider>())
        {
            if (!any) { space = c.bounds; any = true; } else space.Encapsulate(c.bounds);
            if (!c.isTrigger) blocks = true;
        }
        if (!any) space = new Bounds(transform.position, Vector3.one);
        t = 0f;
        heading = 0;
        gameObject.SetActive(false);
    }

    /// <summary>Bring it in (animated) or put it straight there.</summary>
    public void Show(bool animate)
    {
        Prepare();
        gameObject.SetActive(true);
        if (!animate || appear == Appear.Instant || appearSeconds <= 0f) { t = 1f; heading = 0; Apply(); Settled(); return; }
        heading = 1;
        Apply();
    }

    /// <summary>Take it away (animated) or at once.</summary>
    public void Hide(bool animate)
    {
        Prepare();
        if (!gameObject.activeSelf) { t = 0f; heading = 0; return; }
        if (!animate || appear == Appear.Instant || appearSeconds <= 0f) { t = 0f; heading = 0; Apply(); Settled(); return; }
        heading = -1;
    }

    private void Update()
    {
        if (heading == 0) return;
        t = Mathf.Clamp01(t + heading * Time.deltaTime / Mathf.Max(0.01f, appearSeconds));
        Apply();
        if ((heading > 0 && t >= 1f) || (heading < 0 && t <= 0f))
        {
            heading = 0;
            Settled();
        }
    }

    private void Apply()
    {
        float k;
        if (appear == Appear.Pop && heading >= 0)
        {
            // Ease out with a little overshoot ("back").
            const float s = 1.70158f;
            float u = t - 1f;
            k = 1f + (s + 1f) * u * u * u + s * u * u;
        }
        else k = t * t * (3f - 2f * t);
        transform.localScale = fullScale * Mathf.Max(0f, k);
    }

    // Fully in or fully gone: off when gone, and the walkable area redone if it's in the way.
    private void Settled()
    {
        if (t <= 0f)
        {
            transform.localScale = fullScale;
            gameObject.SetActive(false);
        }
        else transform.localScale = fullScale;
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (blocks && nm != null && nm.IsServer) CustomerNavMesh.Instance?.MarkDirty();
    }

    // Its place in the scene ("2/0/5"): the same on every machine, so the host can say which one by number.
    public string SceneKey()
    {
        var parts = new List<string>();
        for (var tr = transform; tr != null; tr = tr.parent) parts.Add(tr.GetSiblingIndex().ToString("D4") + tr.name);
        parts.Reverse();
        return gameObject.scene.name + "/" + string.Join("/", parts);
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        var b = Application.isPlaying && prepared ? space : MeasureNow();
        Gizmos.color = new Color(1f, 0.6f, 0.1f, 0.8f);
        Gizmos.DrawWireCube(b.center, b.size);
    }

    private Bounds MeasureNow()
    {
        bool any = false;
        var b = new Bounds(transform.position, Vector3.one);
        foreach (var r in GetComponentsInChildren<Renderer>()) { if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds); }
        return b;
    }
#endif
}
