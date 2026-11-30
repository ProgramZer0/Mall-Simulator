using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// The mall feeling alive between stores:
/// - MallSpots: vendor carts and displays people stop and look over now and then; benches bystanders sit on.
/// - Groups stopping in the hallway to chat for a bit (all of them standing together, Talking).
/// - Now and then a family pushes a stroller (Stroller Prefab, held in front of the one in charge).
/// </summary>
public partial class CustomerManager
{
    [Header("Mall life")]
    [Tooltip("The chance a group (2 or more) stops in the hallway to chat, each time its leader picks where to go next.")]
    [SerializeField, Range(0f, 1f)] private float groupChatChance = 0.05f;
    [SerializeField] private Vector2 groupChatSeconds = new(10f, 25f);
    [Tooltip("A family with a child pushing a stroller: this rarely (0.04 = 1 in 25). Needs Stroller Prefab.")]
    [SerializeField, Range(0f, 1f)] private float strollerChance = 0.04f;
    [Tooltip("The stroller model (no colliders or scripts needed): pushed in front of the family's leader. Put a " +
             "child called \"PushAnchor\" on the customer look to place it exactly.")]
    [SerializeField] private GameObject strollerPrefab;
    [Tooltip("Turns the stroller (degrees) if it comes out the wrong way round: it's kept level and facing the way " +
             "the parent faces, then turned by this. E.g. (0, 180, 0), or (0, 90, 0).")]
    [SerializeField] private Vector3 strollerTurn = Vector3.zero;

    [Tooltip("After a store, customers walk Happy (satisfaction at least this) or Unhappy (below Unhappy Below) for " +
             "Mood Seconds: the Happy / Unhappy Bools. Satisfaction: about +0.25 a thing bought, +0.2 for paying, " +
             "minus for sold out, too dear, waiting.")]
    [SerializeField] private float happyAbove = 0.4f;
    [SerializeField] private float unhappyBelow = 0f;
    [SerializeField, Min(0f)] private float moodSeconds = 90f;

    private readonly HashSet<ushort> strollers = new(); // every machine: who has one (for views made later)

    // Walking past a spot (within its Range, at most 8 m): its Chance is rolled once (per spot, until they pick
    // somewhere new to go). Customers now walk the mall end to end, so they're rarely standing still near one.
    private bool PassingSpot(Customer c, bool bystander)
    {
        if (MallSpot.All.Count == 0 || c.arrived || Time.time < c.nextSpotCheck) return false;
        c.nextSpotCheck = Time.time + 0.5f;
        if (c.child || c.thief || c.courier || c.follow != null) return false;
        foreach (var s in MallSpot.All)
        {
            if (s == null || !s.For(bystander)) continue;
            if (s.SpotKind == MallSpot.Kind.Seat && c.group != null) continue;
            Vector3 d = s.transform.position - c.pos;
            if (Mathf.Abs(d.y) > 2f) continue;
            d.y = 0f;
            float r = Mathf.Min(s.Range, 8f);
            if (d.sqrMagnitude > r * r) continue;
            c.spotsPassed ??= new List<MallSpot>(4);
            if (c.spotsPassed.Contains(s)) continue;
            c.spotsPassed.Add(s);
            if (Random.value >= s.Chance) continue;
            if (GoToSpot(c, s)) return true;
        }
        return false;
    }

    private bool GoToSpot(Customer c, MallSpot s)
    {
        if (!s.TryTake(c.id, out int index)) return false;
        if (!PathTo(c, StandSpot(s.Point(index).position))) { s.Release(c.id); return false; }
        c.spot = s;
        c.spotIndex = index;
        c.mode = Mode.AtSpot;
        c.until = 0f;
        c.hallEnd = false;
        c.spotsPassed?.Clear();
        Log(c, s.SpotKind == MallSpot.Kind.Seat ? $"going to sit at '{s.name}'" : $"stopping to look at '{s.name}'");
        return true;
    }

    // Between stores: maybe stop at a spot nearby (vendor cart, bench), or (a group's leader) stop to chat.
    private bool TryMallLife(Customer c, bool bystander)
    {
        if (c.child || c.thief || c.courier || c.follow != null) return false;
        if (c.group != null && c.group.members.Count >= 2 && Random.value < groupChatChance) { StartChat(c); return true; }
        if (MallSpot.All.Count == 0) return false;
        MallSpot best = null;
        float bestD = float.MaxValue;
        foreach (var s in MallSpot.All)
        {
            if (s == null || !s.For(bystander)) continue;
            Vector3 d = s.transform.position - c.pos;
            if (Mathf.Abs(d.y) > 2f) continue;
            d.y = 0f;
            float dist = d.magnitude;
            if (dist > s.Range || dist >= bestD) continue;
            if (s.SpotKind == MallSpot.Kind.Seat && c.group != null) continue; // groups don't split up to sit
            best = s;
            bestD = dist;
        }
        if (best == null || Random.value >= best.Chance || !best.TryTake(c.id, out int index)) return false;
        var point = best.Point(index);
        if (!PathTo(c, StandSpot(point.position))) { best.Release(c.id); return false; }
        c.spot = best;
        c.spotIndex = index;
        c.mode = Mode.AtSpot;
        c.until = 0f;
        Log(c, best.SpotKind == MallSpot.Kind.Seat ? $"going to sit at '{best.name}'" : $"stopping to look at '{best.name}'");
        return true;
    }

    // Where to walk to for a spot's point: the nearest floor customers may walk on. A point inside (or right at)
    // the cart's own No Walk zone can't be reached: they'd push at the zone's edge, stuck, trying to get in.
    private static Vector3 StandSpot(Vector3 point) =>
        NavMesh.SamplePosition(point, out var hit, 2.5f, CustomerNavMesh.CustomerMask) ? hit.position : point;

    private void ThinkAtSpot(Customer c)
    {
        var s = c.spot;
        if (s == null) { LeaveSpot(c); return; }
        if (!c.arrived) return;
        var point = s.Point(c.spotIndex);
        if (c.until <= 0f)
        {
            // There: in place, facing the way the point faces.
            c.until = Time.time + s.RandomSeconds;
            if (s.SpotKind == MallSpot.Kind.Seat) c.pos = new Vector3(point.position.x, c.pos.y, point.position.z); // on the seat
            c.yaw = point.eulerAngles.y;
            c.dirty = true;
            if (s.SpotKind == MallSpot.Kind.Seat) Act(c, AnimCue.Sitting); // (Browse: CheckMallLife)
            return;
        }
        if (Time.time >= c.until) LeaveSpot(c);
    }

    private void LeaveSpot(Customer c)
    {
        var left = c.spot;
        if (left != null)
        {
            if (left.SpotKind == MallSpot.Kind.Seat) Act(c, AnimCue.Sitting, false);
            left.Release(c.id);
        }
        c.spot = null;
        c.mode = Mode.Wander;
        PickGoal(c);
        if (left != null) (c.spotsPassed ??= new List<MallSpot>(4)).Add(left); // not straight back to it
    }

    // A group stops where it is and chats: the others gather round (they settle by the leader).
    private void StartChat(Customer c)
    {
        c.mode = Mode.Chatting;
        c.chatting = true;
        c.until = Time.time + Random.Range(Mathf.Min(groupChatSeconds.x, groupChatSeconds.y), Mathf.Max(groupChatSeconds.x, groupChatSeconds.y));
        c.corners.Clear();
        c.corner = 0;
        c.arrived = true;
        foreach (var m in c.group.members) Act(m, AnimCue.Talking);
        Log(c, "the group stops to chat");
    }

    private void ThinkChatting(Customer c)
    {
        var g = c.group;
        if (g == null || Time.time >= c.until)
        {
            if (g != null) foreach (var m in g.members) Act(m, AnimCue.Talking, false);
            c.chatting = false;
            c.mode = Mode.Wander;
            PickGoal(c);
            return;
        }
        // Facing the middle of the group.
        Vector3 mid = Vector3.zero;
        foreach (var m in g.members) mid += m.pos;
        mid /= g.members.Count;
        if ((mid - c.pos).sqrMagnitude > 0.05f) Face(c, mid);
    }

    // A new family: now and then, a stroller.
    private void MaybeStroller(Customer leader, int kids)
    {
        if (strollerPrefab == null || kids <= 0 || Random.value >= strollerChance) return;
        ShowStroller(leader.id, true);
        StrollerRpc(leader.id, true);
        Act(leader, AnimCue.PushingStroller);
        Log(leader, "pushing a stroller");
    }

    [Rpc(SendTo.NotServer)]
    private void StrollerRpc(ushort id, bool on) => ShowStroller(id, on);

    private void ShowStroller(ushort id, bool on)
    {
        if (on) strollers.Add(id); else strollers.Remove(id);
        if (!views.TryGetValue(id, out var v) || v == null) return;
        v.SetPush(on && strollerPrefab != null ? Instantiate(strollerPrefab) : null, strollerTurn);
    }

    // A view just made (or remade): its stroller, if it has one.
    private void StrollerForNewView(ushort id)
    {
        if (strollers.Contains(id)) ShowStroller(id, true);
    }

    private void ForgetMallLife(Customer c)
    {
        if (c.spot != null) c.spot.Release(c.id);
        c.spot = null;
        if (strollers.Remove(c.id)) StrollerRpc(c.id, false); // the id may be used again
    }

    // Called every think: pulled away from a bench or a chat by something else (the mall closing, a
    // store shutting): up off the seat, done talking.
    private void SetMood(Customer c, float satisfaction)
    {
        if (c.courier) return;
        sbyte mood = satisfaction >= happyAbove ? (sbyte)1 : satisfaction < unhappyBelow ? (sbyte)-1 : (sbyte)0;
        if (mood != c.mood)
        {
            if (c.mood == 1) Act(c, AnimCue.Happy, false);
            if (c.mood == -1) Act(c, AnimCue.Unhappy, false);
            if (mood == 1) Act(c, AnimCue.Happy);
            if (mood == -1) Act(c, AnimCue.Unhappy);
            c.mood = mood;
        }
        c.moodUntil = Time.time + moodSeconds;
    }

    private void CheckMallLife(Customer c)
    {
        if (c.mood != 0 && Time.time >= c.moodUntil) SetMood(c, (happyAbove + unhappyBelow) * 0.5f); // back to neither
        // Browse is a Bool: on the whole time they're looking at a shelf or a vendor cart, off however they stop.
        bool browse = c.mode == Mode.Looking ||
                      (c.mode == Mode.AtSpot && c.spot != null && c.spot.SpotKind == MallSpot.Kind.Browse && c.until > 0f);
        if (browse != c.browsing)
        {
            c.browsing = browse;
            Act(c, AnimCue.Browse, browse);
        }
        if (c.spot != null && c.mode != Mode.AtSpot)
        {
            if (c.spot.SpotKind == MallSpot.Kind.Seat) Act(c, AnimCue.Sitting, false);
            c.spot.Release(c.id);
            c.spot = null;
        }
        if (c.chatting && c.mode != Mode.Chatting)
        {
            c.chatting = false;
            if (c.group != null) foreach (var m in c.group.members) Act(m, AnimCue.Talking, false);
            else Act(c, AnimCue.Talking, false);
        }
    }
}
