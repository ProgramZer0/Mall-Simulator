using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// On-screen markers for trucks at the docks (made by itself, nothing to set up):
/// - your team's parked trucks: "Your truck · Loading Dock 8 · 24 m";
/// - any truck open to everyone (its team's time ran out): "Free truck · ...", in orange.
/// A marker sits over the truck, or at the edge of the screen pointing the way when it's off screen or behind.
/// Hidden while a full-screen menu is open, and for a truck you're standing right by.
/// </summary>
public class TruckMarkers : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Make()
    {
        if (FindAnyObjectByType<TruckMarkers>() != null) return;
        var go = new GameObject("Truck Markers");
        DontDestroyOnLoad(go);
        go.AddComponent<TruckMarkers>();
    }

    private const float Above = 3.2f;     // meters over the truck's middle
    private const float HideWithin = 6f;  // meters: you're at it
    private const float EdgeMargin = 60f; // pixels from the screen's edge when it's off screen

    private static readonly Color Own = new(0.85f, 0.95f, 1f), Free = new(1f, 0.62f, 0.25f);

    private Canvas canvas;
    private readonly List<TMP_Text> pool = new();

    private void Awake()
    {
        canvas = gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 40; // under menus
    }

    private TMP_Text Marker(int i)
    {
        while (pool.Count <= i)
        {
            var go = new GameObject("Marker", typeof(RectTransform));
            go.transform.SetParent(canvas.transform, false);
            var t = go.AddComponent<TextMeshProUGUI>();
            t.fontSize = 20f;
            t.alignment = TextAlignmentOptions.Center;
            t.raycastTarget = false;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.outlineWidth = 0.25f;
            t.outlineColor = new Color32(0, 0, 0, 200);
            ((RectTransform)go.transform).sizeDelta = new Vector2(420f, 60f);
            pool.Add(t);
        }
        return pool[i];
    }

    private void LateUpdate()
    {
        int used = 0;
        var nm = NetworkManager.Singleton;
        var cam = Camera.main;
        var eco = EconomyManager.Instance;
        if (nm != null && nm.IsClient && cam != null && !UIState.IsMenuOpen)
        {
            ulong team = MallManager.GetTeamOf(nm.LocalClientId);
            Vector3 me = cam.transform.position;
            foreach (var truck in DeliveryTruck.All)
            {
                if (truck == null || !truck.IsSpawned || truck.CurrentPhase != DeliveryTruck.Phase.Parked) continue;
                bool free = eco != null && eco.IsFreeTruck(truck.OrderId);
                bool mine = truck.TeamId == team;
                if (!mine && !free) continue;
                Vector3 at = truck.transform.position + Vector3.up * Above;
                float dist = Vector3.Distance(me, at);
                if (dist < HideWithin) continue;

                var dock = EconomyManager.DockOf(truck.OrderId);
                string where = dock != null && !string.IsNullOrEmpty(dock.DisplayName) ? dock.DisplayName : "the docks";
                string what = free ? (mine ? "Your truck (open to anyone)" : "Free truck") : "Your truck";

                Vector3 s = cam.WorldToScreenPoint(at);
                bool behind = s.z < 0f;
                bool off = behind || s.x < 0f || s.x > Screen.width || s.y < 0f || s.y > Screen.height;
                string arrow = "";
                if (off)
                {
                    // Pinned to the edge, toward it.
                    Vector2 c = new(Screen.width * 0.5f, Screen.height * 0.5f);
                    Vector2 d = new Vector2(s.x, s.y) - c;
                    if (behind) d = -d; // (behind you: the way to turn)
                    if (d.sqrMagnitude < 1f) d = Vector2.down;
                    float k = Mathf.Min((c.x - EdgeMargin) / Mathf.Max(0.001f, Mathf.Abs(d.x)), (c.y - EdgeMargin) / Mathf.Max(0.001f, Mathf.Abs(d.y)));
                    Vector2 p = c + d * k;
                    s = new Vector3(p.x, p.y, 0f);
                    arrow = Mathf.Abs(d.x) > Mathf.Abs(d.y) ? (d.x > 0 ? " ▶" : "◀ ") : (d.y > 0 ? "▲ " : "▼ ");
                }
                var t = Marker(used++);
                t.gameObject.SetActive(true);
                t.color = free ? Free : Own;
                string text = $"{what}\n<size=16>{where} · {dist:0} m</size>";
                t.text = arrow.StartsWith(" ") ? text + arrow : arrow + text;
                t.rectTransform.position = new Vector3(s.x, s.y, 0f);
            }
        }
        for (int i = used; i < pool.Count; i++) pool[i].gameObject.SetActive(false);
    }
}
