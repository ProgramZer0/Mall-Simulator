using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Event decorations (EventDecoration in the scene): the host brings each one in while one of its events or
/// seasons runs, one at a time about Decoration Gap apart, each only when no player or customer is standing
/// where it goes; when the event ends they go the same way, twice as fast. Which ones are in is synced (by
/// their place in the scene), so everyone, players joining later too, sees the same.
/// </summary>
public partial class MallEventManager
{
    [Header("Decorations (EventDecoration in the scene)")]
    [Tooltip("Seconds between one decoration coming in and the next (a bit random). Taking them away: half this.")]
    [SerializeField, Min(1f)] private float decorationGap = 60f;
    [Tooltip("Shorter gaps when an event is short: all its decorations are in by this part of the event (0.5 = halfway). " +
             "0: always Decoration Gap.")]
    [SerializeField, Range(0f, 1f)] private float decorateWithin = 0.5f;
    [Tooltip("The first decoration of an event comes in this long after it starts (seconds).")]
    [SerializeField, Min(0f)] private float firstDecorationAfter = 5f;
    [Tooltip("Nobody may stand within this far (meters) of where a decoration goes when it comes in or goes.")]
    [SerializeField, Min(0f)] private float decorationClearance = 0.4f;
    [Tooltip("A game starting (or loaded) mid-event: its decorations are just there, not brought in one by one.")]
    [SerializeField] private bool decorationsInAtStart = true;
    [Tooltip("Log each decoration coming and going (host).")]
    [SerializeField] private bool logDecorations;

    private NetworkList<ushort> decorShown;
    private readonly List<EventDecoration> decorations = new();
    private readonly HashSet<int> decorOn = new(); // this machine: shown (as last applied)
    private double nextDecorIn, nextDecorOut;
    private bool decorStarted;

    private void InitDecorations()
    {
        decorShown = new NetworkList<ushort>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        decorations.Clear();
        decorations.AddRange(FindObjectsByType<EventDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        // The same order on every machine (by place in the scene): a decoration's number is its place in it.
        var keys = new Dictionary<EventDecoration, string>();
        foreach (var d in decorations) keys[d] = d.SceneKey();
        decorations.Sort((a, b) => string.CompareOrdinal(keys[a], keys[b]));
        if (decorations.Count > ushort.MaxValue) decorations.RemoveRange(ushort.MaxValue, decorations.Count - ushort.MaxValue);
        foreach (var d in decorations) d.Prepare();
    }

    private void DecorationsSpawned()
    {
        decorShown.OnListChanged += OnDecorChanged;
        // Joining (or starting): what's in already is just there.
        foreach (var i in decorShown) SetDecor(i, true, animate: false);
        decorStarted = false;
    }

    private void DecorationsDespawned()
    {
        decorShown.OnListChanged -= OnDecorChanged;
        foreach (int i in new List<int>(decorOn)) SetDecor(i, false, animate: false);
    }

    private void OnDecorChanged(NetworkListEvent<ushort> change)
    {
        // Whatever the change, make what's shown match the list.
        var want = new HashSet<int>();
        foreach (var i in decorShown) want.Add(i);
        foreach (int i in new List<int>(decorOn)) if (!want.Contains(i)) SetDecor(i, false, animate: true);
        foreach (int i in want) if (!decorOn.Contains(i)) SetDecor(i, true, animate: change.Type != NetworkListEvent<ushort>.EventType.Full);
    }

    private void SetDecor(int i, bool on, bool animate)
    {
        if (i < 0 || i >= decorations.Count || decorations[i] == null) return;
        if (on) { decorOn.Add(i); decorations[i].Show(animate); }
        else { decorOn.Remove(i); decorations[i].Hide(animate); }
    }

    /* ---------- host ---------- */

    private void ServerTickDecorations(double now)
    {
        if (decorations.Count == 0) return;
        var shown = new HashSet<int>();
        foreach (var i in decorShown) shown.Add(i);

        // A new game mid-event (or a season): its decorations are just there.
        if (!decorStarted)
        {
            decorStarted = true;
            nextDecorIn = now + firstDecorationAfter;
            nextDecorOut = now;
            if (decorationsInAtStart)
                for (int i = 0; i < decorations.Count; i++)
                    if (!shown.Contains(i) && Wanted(decorations[i])) decorShown.Add((ushort)i);
            return;
        }

        // Coming in.
        var waiting = new List<int>();
        for (int i = 0; i < decorations.Count; i++)
            if (!shown.Contains(i) && decorations[i] != null && Wanted(decorations[i])) waiting.Add(i);
        if (waiting.Count == 0) nextDecorIn = System.Math.Max(nextDecorIn, now + firstDecorationAfter); // the next event's first waits a bit
        else if (now >= nextDecorIn)
        {
            int pick = PickClear(waiting);
            if (pick < 0) nextDecorIn = now + 2.0; // someone's in the way of all of them: look again soon
            else
            {
                decorShown.Add((ushort)pick);
                float gap = GapFor(decorations[pick], waiting.Count - 1);
                nextDecorIn = now + gap * Random.Range(0.75f, 1.25f);
                if (logDecorations) Debug.Log($"[Decorations] '{decorations[pick].name}' in; next in {nextDecorIn - now:0}s ({waiting.Count - 1} to go).", decorations[pick]);
            }
        }

        // Going.
        var leaving = new List<int>();
        foreach (int i in shown)
            if (i < decorations.Count && (decorations[i] == null || !Wanted(decorations[i]))) leaving.Add(i);
        if (leaving.Count > 0 && now >= nextDecorOut)
        {
            int pick = PickClear(leaving);
            if (pick < 0) nextDecorOut = now + 2.0;
            else
            {
                decorShown.Remove((ushort)pick);
                nextDecorOut = now + decorationGap * 0.5f * Random.Range(0.75f, 1.25f);
                if (logDecorations) Debug.Log($"[Decorations] '{decorations[pick]?.name}' out ({leaving.Count - 1} to go).", decorations[pick]);
            }
        }
        else if (leaving.Count == 0) nextDecorOut = now; // the first to go goes as soon as its event ends
    }

    private bool Wanted(EventDecoration d)
    {
        if (d.events == null) return false;
        foreach (var e in d.events) if (e != null && IsActive(e)) return true;
        return false;
    }

    // The gap before the next: Decoration Gap, shorter when the event wouldn't otherwise be decorated in time.
    private float GapFor(EventDecoration d, int stillToCome)
    {
        float gap = decorationGap;
        if (decorateWithin > 0f && stillToCome > 0)
        {
            float left = 0f;
            foreach (var e in d.events) if (e != null && IsActive(e)) left = Mathf.Max(left, SecondsLeft(e));
            if (left > 0f) gap = Mathf.Min(gap, Mathf.Max(3f, left * decorateWithin / stillToCome));
        }
        return gap;
    }

    // One of them with nobody standing where it goes (lowest Order first; random among the same Order), or -1.
    private int PickClear(List<int> from)
    {
        // Shuffle, then by order: random within each Order.
        for (int i = from.Count - 1; i > 0; i--) { int j = Random.Range(0, i + 1); (from[i], from[j]) = (from[j], from[i]); }
        from.Sort((a, b) => (decorations[a] != null ? decorations[a].order : 0).CompareTo(decorations[b] != null ? decorations[b].order : 0));
        foreach (int i in from)
        {
            var d = decorations[i];
            if (d == null) return i; // (gone from the scene: just drop it)
            if (IsClear(d.Space)) return i;
        }
        return -1;
    }

    private bool IsClear(Bounds b)
    {
        b.Expand(new Vector3(decorationClearance * 2f, 0f, decorationClearance * 2f));
        // Feet anywhere from a bit below it to its top.
        b.SetMinMax(new Vector3(b.min.x, b.min.y - 1f, b.min.z), b.max);
        var cm = CustomerManager.Instance;
        if (cm != null && cm.AnyoneIn(b)) return false;
        foreach (var client in NetworkManager.ConnectedClientsList)
        {
            var po = client.PlayerObject;
            if (po != null && b.Contains(po.transform.position)) return false;
        }
        return true;
    }
}
