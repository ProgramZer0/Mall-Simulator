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
    [Tooltip("Groups only stop to chat at least this far from any store's entrance (meters), so they don't stand " +
             "in front of a store.")]
    [SerializeField, Min(0f)] private float chatAwayFromStores = 10f;
    [SerializeField] private Vector2 groupChatSeconds = new(10f, 25f);
    [Tooltip("A family with a child pushing a stroller: this rarely (0.04 = 1 in 25). Needs Stroller Prefab.")]
    [SerializeField, Range(0f, 1f)] private float strollerChance = 0.04f;
    [Tooltip("The stroller model (no colliders or scripts needed): pushed in front of the family's leader. Put a " +
             "child called \"PushAnchor\" on the customer look to place it exactly.")]
    [SerializeField] private GameObject strollerPrefab;
    [Tooltip("Turns the stroller (degrees) if it comes out the wrong way round: it's kept level and facing the way " +
             "the parent faces, then turned by this. E.g. (0, 180, 0), or (0, 90, 0).")]
    [SerializeField] private Vector3 strollerTurn = Vector3.zero;
    [Tooltip("How far apart a customer's hands hold the stroller's handle (meters), either side of a child called " +
             "\"Handle\" on the Stroller Prefab (or put \"LeftGrip\" / \"RightGrip\" children on it).")]
    [SerializeField, Min(0f)] private float strollerGripSpread = 0.35f;
    [Tooltip("Turn customers' hands to the stroller's LeftGrip / RightGrip (or Handle) rotations too (0: only placed): " +
             "rotate those empties on the Stroller Prefab to set the wrists.")]
    [SerializeField, Range(0f, 1f)] private float strollerTurnHands;


    [Tooltip("A group at a bench without a seat for each of them: those who can't sit go off for this long " +
             "(seconds, random between), then come back to the bench.")]
    [SerializeField] private Vector2 benchSplitSeconds = new(40f, 90f);
    [Tooltip("The ones sitting wait this long at most (after their own time's up) for the others to come back.")]
    [SerializeField, Min(0f)] private float benchWaitSeconds = 90f;
    [Header("Sitting")]
    [Tooltip("They walk up to this far in front of the seat (meters, along the seat point's facing), turn round, " +
             "then sit back onto it.")]
    [SerializeField, Min(0f)] private float seatApproach = 0.55f;
    [Tooltip("How fast they turn round in front of the seat (degrees a second).")]
    [SerializeField, Min(30f)] private float sitTurnSpeed = 300f;
    [Tooltip("How long sitting down takes (seconds): Sitting goes on as they start, and they're eased back onto " +
             "the seat over this. Match it to your sit-down clip.")]
    [SerializeField, Min(0f)] private float sitDownSeconds = 0.7f;
    [Tooltip("How long getting up takes (seconds): Sitting goes off, and they're eased forward off the seat.")]
    [SerializeField, Min(0f)] private float standUpSeconds = 0.7f;
    [Tooltip("From starting to get up, how long until they walk off (seconds). They're eased off the seat over Stand " +
             "Up Seconds and then stand still for the rest, so the get-up clip can finish. Less than Stand Up Seconds: " +
             "off as soon as they're up.")]
    [SerializeField, Min(0f)] private float standUpWaitSeconds = 1.2f;
    [Tooltip("A group getting up off a bench (all at once) gathers this far away first (meters, random between), " +
             "then goes on together.")]
    [SerializeField] private Vector2 regroupDistance = new(3f, 8f);
    [Tooltip("The leader waits at the regroup point this long at most for the others (seconds).")]
    [SerializeField, Min(0f)] private float regroupWaitSeconds = 20f;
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
            // By its points, not the object it's on (a seating area's root can be anywhere).
            float dist = s.Nearest(c.pos, out float dy);
            if (Mathf.Abs(dy) > 2f || dist > Mathf.Min(s.Range, 8f)) continue;
            c.spotsPassed ??= new List<MallSpot>(4);
            if (c.spotsPassed.Contains(s)) continue;
            c.spotsPassed.Add(s);
            if (s.SpotKind == MallSpot.Kind.Seat && (strollers.Contains(c.id) || WithKids(c))) continue; // a stroller or children with them: no sitting
            if (Random.value >= s.Chance) continue;
            if (s.SpotKind == MallSpot.Kind.Seat && c.group != null && c.group.members.Count > 1)
            {
                if (SitGroup(c, s)) return true;
                continue;
            }
            if (GoToSpot(c, s)) return true;
        }
        return false;
    }

    // A group's party leader at a bench: the adults with them sit (children and anyone with a stroller stand by); with too few
    // seats, any adult left over takes the rest off for a while and brings them back here.
    private bool SitGroup(Customer leader, MallSpot s)
    {
        var g = leader.group;
        if (g.benchSplit) return false; // already split over a bench
        int free = s.FreeCount;
        if (free <= 0) return false;
        // Adults sit; children never do (they stand by whoever they're with).
        var party = new List<Customer>();
        foreach (var m in g.members)
            if (m != leader && !m.child && !strollers.Contains(m.id) && Root(m) == leader && m.mode == Mode.Follow) party.Add(m);
        var sitters = new List<Customer> { leader };
        var standing = new List<Customer>();
        foreach (var m in party) (sitters.Count < free ? sitters : standing).Add(m);

        // An adult left standing goes off for a while (with any children following them).
        Customer other = standing.Count > 0 ? standing[0] : null;

        if (!GoToSpot(leader, s)) return false;
        for (int i = 1; i < sitters.Count; i++)
        {
            var m = sitters[i];
            if (!s.TryTake(m.id, out int index)) continue;
            if (!PathTo(m, SpotTarget(s, index))) { s.Release(m.id); continue; }
            m.spot = s;
            m.spotIndex = index;
            m.mode = Mode.AtSpot;
            m.until = 0f;
            m.sitWith = leader;
        }
        if (other != null)
        {
            g.benchSplit = true;
            g.benchSitter = leader;
            g.benchSpot = s;
            g.benchMeetBy = Time.time + Random.Range(Mathf.Min(benchSplitSeconds.x, benchSplitSeconds.y), Mathf.Max(benchSplitSeconds.x, benchSplitSeconds.y));
            g.benchStand = StandSpot(s.Point(0).position);
            other.follow = null;
            other.partyStore = null;
            foreach (var m in standing) if (m != other) m.follow = other; // the other adults left go with them
            other.mode = Mode.Wander;
            PickGoal(other);
            Log(leader, $"group sits at '{s.name}' ({sitters.Count} of {party.Count + 1}): #{other.id} takes the rest off, back in {g.benchMeetBy - Time.time:0} s");
        }
        else Log(leader, $"group sits at '{s.name}' ({sitters.Count} of {party.Count + 1})");
        return true;
    }

    // The ones who went off from a bench: when it's time, back to it (they wait there; the sitter takes them back).
    private bool BenchPlans(Customer c)
    {
        var g = c.group;
        if (g == null || !g.benchSplit || c.follow != null || c == g.benchSitter) return false;
        if (g.benchSitter == null || g.benchSitter.group != g) { g.benchSplit = false; return false; } // they've gone
        if (Time.time < g.benchMeetBy) return false;
        c.mode = Mode.Wait;
        c.meeting = true;
        c.waitFor = null;
        c.goalStore = null;
        c.until = Time.time + benchWaitSeconds + 60f;
        if (!PathTo(c, Near(g.benchStand, 1.5f, null))) c.arrived = true;
        Log(c, "heading back to the bench");
        return true;
    }

    // The one who sat: are the others back (or have they waited long enough)? Then the group's one again.
    private bool BenchReunite(Customer c, bool timeUp)
    {
        var g = c.group;
        if (g == null || !g.benchSplit || g.benchSitter != c) return true;
        bool allBack = true;
        foreach (var m in g.members)
            if (m != c && m.follow == null && (!m.meeting || !m.arrived)) { allBack = false; break; }
        if (!allBack && !timeUp) return false;
        foreach (var m in g.members)
        {
            if (m == c || m.follow != null) continue;
            m.follow = c;
            m.meeting = false;
            if (m.mode == Mode.Wait) { m.mode = Mode.Follow; m.arrived = true; m.nextThink = Time.time; }
        }
        g.benchSplit = false;
        Log(c, allBack ? "the group's back together at the bench" : "the group's back together (stopped waiting at the bench)");
        return true;
    }

    private bool GoToSpot(Customer c, MallSpot s)
    {
        if (!s.TryTake(c.id, out int index)) return false;
        if (!PathTo(c, SpotTarget(s, index))) { s.Release(c.id); return false; }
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
        if (c.group != null && c.group.members.Count >= 2 && Random.value < groupChatChance && !NearStoreFront(c.pos, chatAwayFromStores))
        { StartChat(c); return true; }
        if (MallSpot.All.Count == 0) return false;
        MallSpot best = null;
        float bestD = float.MaxValue;
        foreach (var s in MallSpot.All)
        {
            if (s == null || !s.For(bystander)) continue;
            float dist = s.Nearest(c.pos, out float dy);
            if (Mathf.Abs(dy) > 2f) continue;
            if (dist > s.Range || dist >= bestD) continue;
            if (s.SpotKind == MallSpot.Kind.Seat && (c.group != null || strollers.Contains(c.id) || WithKids(c))) continue; // groups sit while passing
            best = s;
            bestD = dist;
        }
        if (best == null || Random.value >= best.Chance || !best.TryTake(c.id, out int index)) return false;
        var point = best.Point(index);
        if (!PathTo(c, SpotTarget(best, index))) { best.Release(c.id); return false; }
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

    // Where to walk to for a spot's point: a seat's front (Seat Approach out along its facing), else the point.
    private Vector3 SpotTarget(MallSpot s, int index)
    {
        var p = s.Point(index);
        if (s.SpotKind != MallSpot.Kind.Seat) return StandSpot(p.position);
        Vector3 fwd = p.forward;
        fwd.y = 0f;
        fwd = fwd.sqrMagnitude > 1e-4f ? fwd.normalized : Vector3.forward;
        return StandSpot(p.position + fwd * seatApproach);
    }

    private void ThinkAtSpot(Customer c)
    {
        var s = c.spot;
        if (s == null) { LeaveSpot(c); return; }
        if (c.seatPhase == 4) return; // getting up (SeatMotion), whatever the others are doing
        // Sat with their group: up when whoever they sat with gets up.
        if (c.sitWith != null && (c.sitWith.mode != Mode.AtSpot || c.sitWith.spot != s || !byId.ContainsKey(c.sitWith.id)))
        {
            StandUp(c);
            return;
        }
        if (c.seatPhase is 1 or 2 or 4) return; // turning, sitting down, getting up: SeatMotion
        if (!c.arrived) return;
        var point = s.Point(c.spotIndex);
        if (c.until <= 0f)
        {
            if (s.SpotKind == MallSpot.Kind.Seat && c.seatPhase == 0)
            {
                // In front of the seat: turn round first (SeatMotion), then sit.
                c.seatPhase = 1;
                c.seatFrom = c.pos;
                c.seatTo = new Vector3(point.position.x, c.pos.y, point.position.z);
                return;
            }
            // There: in place, facing the way the point faces.
            c.until = Time.time + s.RandomSeconds;
            c.yaw = point.eulerAngles.y;
            c.dirty = true;
            return;
        }
        if (c.sitWith != null) return; // up with the others
        // Some of their group went off: they stay sat until they're back (or have waited long enough).
        if (c.group != null && c.group.benchSplit && c.group.benchSitter == c &&
            !BenchReunite(c, Time.time >= c.until + benchWaitSeconds)) return;
        if (Time.time >= c.until) LeaveSpot(c);
    }

    // Every frame while turning round in front of a seat, sitting down, or getting up.
    private void SeatMotion(Customer c, float dt)
    {
        var s = c.spot;
        if (s == null) { c.seatPhase = 0; return; }
        var point = s.Point(c.spotIndex);
        float want = point.eulerAngles.y;
        switch (c.seatPhase)
        {
            case 1: // turning round, back to the seat
                c.yaw = Mathf.MoveTowardsAngle(c.yaw, want, sitTurnSpeed * dt);
                c.dirty = true;
                if (Mathf.Abs(Mathf.DeltaAngle(c.yaw, want)) > 2f) return;
                c.yaw = want;
                Act(c, AnimCue.Sitting); // the sit-down clip starts now
                c.seatPhase = 2;
                c.seatStart = Time.time;
                return;
            case 2: // sitting down: eased back onto the seat
            {
                float t = sitDownSeconds > 0f ? Mathf.Clamp01((Time.time - c.seatStart) / sitDownSeconds) : 1f;
                c.pos = Vector3.Lerp(c.seatFrom, c.seatTo, t * t * (3f - 2f * t));
                c.dirty = true;
                if (t < 1f) return;
                c.seatPhase = 3;
                c.until = Time.time + s.RandomSeconds;
                return;
            }
            case 4: // getting up: eased forward off it
            {
                float t = standUpSeconds > 0f ? Mathf.Clamp01((Time.time - c.seatStart) / standUpSeconds) : 1f;
                c.pos = Vector3.Lerp(c.seatTo, c.seatFrom, t * t * (3f - 2f * t));
                c.dirty = true;
                if (t < 1f || Time.time - c.seatStart < standUpWaitSeconds) return; // up: stand a moment first
                c.seatPhase = 0;
                if (c.seatThenFollow) StandUpNow(c);
                else LeaveSpotNow(c);
                return;
            }
        }
    }

    // Up off a seat: if they're sat (or sitting down), the getting-up first; then on (Then Follow: back with
    // their group).
    private bool BeginStandUp(Customer c, bool thenFollow)
    {
        if (c.spot == null || c.spot.SpotKind != MallSpot.Kind.Seat || c.seatPhase < 2 || c.seatPhase == 4) return false;
        Act(c, AnimCue.Sitting, false);
        c.seatPhase = 4;
        c.seatStart = Time.time;
        c.seatThenFollow = thenFollow;
        return true;
    }

    // Up off the bench and back with their group.
    private void StandUp(Customer c)
    {
        if (BeginStandUp(c, true)) return;
        StandUpNow(c);
    }

    private void StandUpNow(Customer c)
    {
        c.seatPhase = 0;
        if (c.spot != null)
        {
            if (c.spot.SpotKind == MallSpot.Kind.Seat) Act(c, AnimCue.Sitting, false);
            c.spot.Release(c.id);
        }
        c.spot = null;
        c.sitWith = null;
        c.mode = Mode.Follow;
        c.arrived = true;
        c.nextThink = Time.time;
    }

    private void LeaveSpot(Customer c)
    {
        GroupGetsUp(c);
        if (BeginStandUp(c, false)) return;
        LeaveSpotNow(c);
    }

    // A group's leader leaving a bench they sat at together: everyone sat with them gets up at the same time,
    // and they gather at a point a few meters off (Regroup Distance) before going on together.
    private void GroupGetsUp(Customer leader)
    {
        var g = leader.group;
        var s = leader.spot;
        if (g == null || s == null || leader.sitWith != null || s.SpotKind != MallSpot.Kind.Seat) return;
        bool any = false;
        foreach (var m in g.members)
        {
            if (m == leader || m.sitWith != leader || m.spot != s || m.mode != Mode.AtSpot) continue;
            any = true;
            if (!BeginStandUp(m, true)) StandUpNow(m); // (not sat down yet: straight back with them)
        }
        if (!any) return;

        // Out in front of the bench, a few meters, on the floor (and not further than the far end of Regroup Distance).
        var point = s.Point(leader.spotIndex);
        Vector3 fwd = point.forward;
        fwd.y = 0f;
        fwd = fwd.sqrMagnitude > 1e-4f ? fwd.normalized : Vector3.forward;
        fwd = Quaternion.Euler(0f, Random.Range(-50f, 50f), 0f) * fwd;
        float lo = Mathf.Min(regroupDistance.x, regroupDistance.y), hi = Mathf.Max(regroupDistance.x, regroupDistance.y);
        Vector3 at = Near(point.position + fwd * Random.Range(lo, hi), 1.5f, null);
        if (FlatDistance(at, point.position) > hi + 1.5f || !NavMesh.SamplePosition(at, out _, 0.5f, CustomerNavMesh.CustomerMask))
            at = StandSpot(point.position + fwd * lo);
        g.regroupAt = at;
        g.regroupBy = Time.time + standUpWaitSeconds + regroupWaitSeconds;
        leader.regroup = true;
        Log(leader, $"group gets up from '{s.name}': meeting {FlatDistance(at, point.position):0.0} m away first");
    }

    // The leader at the regroup point: once everyone with them is up and close (or they've waited long
    // enough), on they go together.
    private void ThinkRegroup(Customer c)
    {
        var g = c.group;
        bool timeUp = Time.time >= g.regroupBy;
        if (!c.arrived && !timeUp) return; // still walking there
        bool allHere = true;
        foreach (var m in g.members)
        {
            if (m == c || Root(m) != c || m.store != null) continue;
            if (m.seatPhase != 0 || m.mode == Mode.AtSpot || FlatDistance(m.pos, c.pos) > followSettleDistance + 1.5f)
            { allHere = false; break; }
        }
        if (!allHere && !timeUp)
        {
            // Facing back the way the others are coming.
            Vector3 mid = Vector3.zero;
            int n = 0;
            foreach (var m in g.members) if (m != c && Root(m) == c) { mid += m.pos; n++; }
            if (n > 0 && FlatDistance(mid / n, c.pos) > 0.5f) Face(c, mid / n);
            return;
        }
        c.regroup = false;
        Log(c, allHere ? "group's back together: on we go" : "group's back together (stopped waiting)");
        c.mode = Mode.Wander;
        PickGoal(c);
    }

    private void LeaveSpotNow(Customer c)
    {
        c.seatPhase = 0;
        var left = c.spot;
        if (left != null)
        {
            if (left.SpotKind == MallSpot.Kind.Seat) Act(c, AnimCue.Sitting, false);
            left.Release(c.id);
        }
        c.spot = null;
        if (left != null) (c.spotsPassed ??= new List<MallSpot>(4)).Add(left); // not straight back to it
        if (c.regroup && c.group != null)
        {
            // Up with their group: to the regroup point first, to wait for the others (ThinkRegroup).
            c.mode = Mode.Wait;
            c.waitFor = null;
            c.meeting = false;
            if (!PathTo(c, c.group.regroupAt)) c.arrived = true;
            return;
        }
        c.regroup = false;
        c.mode = Mode.Wander;
        PickGoal(c);
    }

    // Children with them (a family): they never sit.
    private static bool WithKids(Customer c)
    {
        if (c.group == null) return false;
        foreach (var m in c.group.members) if (m != null && m.child) return true;
        return false;
    }

    // A stroller in their group: they keep off escalators (paths without the escalator links).
    private bool NoEscalators(Customer c)
    {
        if (strollers.Count == 0) return false;
        if (strollers.Contains(c.id)) return true;
        if (c.group == null) return false;
        foreach (var m in c.group.members) if (m != null && strollers.Contains(m.id)) return true;
        return false;
    }

    // Within this far of a store's entrance (outside it, on the same floor).
    private bool NearStoreFront(Vector3 pos, float distance)
    {
        if (distance <= 0f) return false;
        float d2 = distance * distance;
        foreach (var list in entrances.Values)
            foreach (var e in list)
            {
                if (Mathf.Abs(e.outside.y - pos.y) > 2f) continue;
                Vector3 d = e.outside - pos;
                d.y = 0f;
                if (d.sqrMagnitude < d2) return true;
            }
        return false;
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
        CustomerView.StrollerGripSpread = strollerGripSpread;
        CustomerView.StrollerTurnHands = strollerTurnHands;
        v.SetPush(on && strollerPrefab != null ? Instantiate(strollerPrefab) : null, strollerTurn);
    }

    // A view just made (or remade): its stroller, if it has one.
    private void StrollerForNewView(ushort id)
    {
        if (strollers.Contains(id)) ShowStroller(id, true);
    }

    private void ForgetMallLife(Customer c)
    {
        c.seatPhase = 0;
        if (c.spot != null) c.spot.Release(c.id);
        c.spot = null;
        c.sitWith = null;
        c.regroup = false;
        if (c.group != null && c.group.benchSitter == c) c.group.benchSplit = false; // the others carry on alone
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
            c.seatPhase = 0;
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
