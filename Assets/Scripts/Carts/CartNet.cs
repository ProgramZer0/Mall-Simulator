using System.Collections.Generic;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

/// <summary>
/// A push cart that belongs to a store. Look at it with empty hands and press F to push it; F again
/// lets go. Anything placed inside its Load Area rides along with it.
///
/// Prefab / scene setup: NetworkObject + NetworkTransform (Authority Mode: Owner) + Rigidbody + its
/// colliders + this. The colliders on a moving physics body must be convex: tick Convex on a
/// MeshCollider, or (smoother along walls) use a few BoxColliders. Add a child BoxCollider for the
/// Load Area: a box over the cart's bed, as tall as you'll stack. Put the cart's colliders on a layer
/// in the player's Placement Mask so items can be set on it. A Physic Material on the colliders sets
/// how much it bounces off walls (Bounciness) and how it scrapes along them (Friction).
///
/// Pushing is physics: while you push, the cart is a real physics body on your machine, driven
/// toward a spot in front of your hands like a stiff spring. Walls, shelves and other players stop
/// it, it slides along them and can bounce, and you're never moved by it. Pull too far away from it
/// (it's wedged) and you let go. Everyone else sees it through its NetworkTransform; when nobody is
/// pushing it, it's kinematic and can't be shoved around.
///
/// Only the home store's team can push it, load it or unload it. Items on it are parented to it on
/// the host, so they move with it for everyone.
/// </summary>
public class CartNet : NetworkBehaviour
{
    public const ulong NoPusher = ulong.MaxValue;

    [Tooltip("The store this cart belongs to. Only its team can push and load it.")]
    [SerializeField] private StorePlot homeStore;
    [Tooltip("Where Recall sends it (e.g. a spot at the docks). Empty = where it started.")]
    [SerializeField] private Transform homeSpot;
    [Tooltip("A BoxCollider over the cart's bed. Items placed inside it ride along. Made a trigger and switched off at runtime.")]
    [SerializeField] private BoxCollider loadArea;

    [Header("Pushing")]
    [Tooltip("Optional with Left Grip + Right Grip (their middle is the handle then). Where the player holds the cart: an " +
             "empty child at the handle, its blue arrow pointing INTO the cart " +
             "(the way you push). Grabbing puts you there, facing that way, and you must be within Grab Range of it. " +
             "Empty = grab from wherever you stand (the cart keeps the angle it was grabbed at).")]
    [SerializeField] private Transform handle;
    [Tooltip("With a Handle: how far apart the hands hold it (meters), either side of the Handle's middle along its red " +
             "arrow. Or set Left Grip / Right Grip.")]
    [SerializeField, Min(0f)] private float gripSpread = 0.45f;
    [Tooltip("Where each hand goes: empty children on the handle bar, where the hands should hold it. With both set, " +
             "they're the handle: no Handle needed (its middle is between them; you push square to the bar, into the cart). " +
             "Empty: Grip Spread either side of the Handle.")]
    [SerializeField] private Transform leftGrip, rightGrip;
    [Tooltip("Turn the hands to the grips too (0: only put them there). Each hand takes its grip empty's rotation " +
             "(Left / Right Grip; the Handle's without them): rotate those empties to set the wrists, even while playing.")]
    [SerializeField, Range(0f, 1f)] private float turnHands;
    [Tooltip("Stand where your arms reach the handle: worked out from the pusher's own arm length and shoulder height " +
             "(each body) and the handle's height, when you grab. Off: Handle Reach.")]
    [SerializeField] private bool reachFromArms = true;
    [Tooltip("With Reach From Arms: how straight the arms are when holding (1: locked straight, 0.85: a relaxed bend).")]
    [SerializeField, Range(0.5f, 1f)] private float armStraightness = 0.85f;
    [Tooltip("How far in front of the player's middle the handle is, in meters (without Reach From Arms, or when the " +
             "pusher's arms can't be measured).")]
    [SerializeField] private float handleReach = 0.45f;
    [Tooltip("Log the reach worked out for each grab.")]
    [SerializeField] private bool logReach;
    [Tooltip("Without a Handle: how far in front of the pusher the cart's middle sits, in meters.")]
    [SerializeField] private float pushDistance = 1.1f;
    [Tooltip("How hard the cart chases the spot in front of your hands (higher = tighter, lower = floatier).")]
    [SerializeField] private float followStrength = 12f;
    [Tooltip("How hard the cart turns to face the way you face.")]
    [SerializeField] private float turnStrength = 10f;
    [Tooltip("Fastest the cart moves, in meters per second.")]
    [SerializeField] private float maxSpeed = 6f;
    [Tooltip("Fastest the cart turns, in degrees per second.")]
    [SerializeField] private float maxTurnSpeed = 240f;
    [Tooltip("Extra pull down while pushed, in m/s² on top of gravity, so the wheels stay on the floor.")]
    [SerializeField] private float extraGravity = 15f;
    [Tooltip("How far you can get ahead of where the cart's handle really is before the cart holds you " +
             "back, in meters. A little gives the loose, grabbed feel when turning; you can't walk through the " +
             "cart when it's stopped by a wall.")]
    [SerializeField] private float playerSlack = 0.3f;
    [Tooltip("If the handle ends up this far from where your hands are (the cart is stuck), you let go, in meters.")]
    [SerializeField] private float breakDistance = 1.5f;
    [Tooltip("Furthest a player can be from the Handle (or the cart's middle, without one) to start pushing, in meters.")]
    [SerializeField] private float grabRange = 1.5f;

    [Header("Left in the way")]
    [Tooltip("Another team's player can report this cart when it's left outside its store (and away from its Home Spot). " +
             "Not back in its store or at its Home Spot this many seconds later, it's towed home and its store's team is fined.")]
    [SerializeField, Min(5f)] private float towAfterSeconds = 180f;
    [Tooltip("The fine for a towed cart (dollars; never takes a team below zero).")]
    [SerializeField, Min(0)] private int towFine = 100;
    [Tooltip("This close to its Home Spot (meters) it's where it belongs: can't be reported.")]
    [SerializeField, Min(0f)] private float homeRadius = 3f;

    // For carts made at runtime (StoreUpgrades' bigger carts): the store, synced so everyone knows.
    private readonly NetworkVariable<int> homePlotId =
        new(-1, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private bool hasHomePose;
    private Vector3 homePos;
    private Quaternion homeRot;

    /// <summary>Every spawned cart on this machine.</summary>
    public static readonly List<CartNet> All = new();

    private readonly NetworkVariable<ulong> pusher =
        new(NoPusher, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    private NetworkTransform netTransform;
    private Rigidbody rb;
    private Bounds bodyBounds;       // the cart's own colliders, local space (before anything is loaded)
    private readonly List<Collider> bodyColliders = new(); // the cart's own colliders (not what's loaded)
    private bool simulating;         // this machine is running the cart's physics (it's the pusher)
    private float wheelBottom;       // the model's lowest point (the wheels) relative to the pivot, in meters
    private static readonly RaycastHit[] FloorHits = new RaycastHit[16];
    private bool releaseRequested;
    private Vector3 startPos;
    private Quaternion startRot;

    // Pushing (owner side)
    private readonly HashSet<Collider> ignoredWithPusher = new();
    private int ignoredChildCount = -1;
    private int loadIgnoreCount = -1;

    /* ---- reported for being left in the way ---- */

    // Host time (NetworkManager.ServerTime) it's towed at; 0: not reported.
    private readonly NetworkVariable<double> towAt =
        new(0d, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private ulong reportedBy;
    private float nextReportCheck;

    /// <summary>Reported as in the way, and towed unless it's put back in its store or at its home spot.</summary>
    public bool IsReported => towAt.Value > 0d;

    /// <summary>Seconds until it's towed (0: not reported).</summary>
    public float TowSecondsLeft => IsReported && NetworkManager != null
        ? Mathf.Max(0f, (float)(towAt.Value - NetworkManager.ServerTime.Time)) : 0f;

    // Where it belongs: in its store, or by its home spot.
    private bool WhereItBelongs()
    {
        var home = HomeStore;
        if (home != null && home.Contains(BodyCenter + Vector3.up * 0.05f)) return true;
        Vector3 d = BodyCenter - HomePose.position;
        d.y = 0f;
        return d.magnitude <= homeRadius;
    }

    /// <summary>Can this player report it as left in the way? Why not: for the prompt (null: say nothing).</summary>
    public bool CanReport(ulong clientId, out string why)
    {
        why = null;
        if (CanUse(clientId) || HomeStore == null) return false; // their own (or nobody's): nothing to say
        if (IsPushed) return false;
        if (IsReported) { why = $"Reported: towed in {Clock(TowSecondsLeft)} unless it's put back"; return false; }
        if (WhereItBelongs()) { why = $"{HomeStore.DisplayName}'s cart"; return false; }
        return true;
    }

    private static string Clock(float seconds)
    {
        int s = Mathf.CeilToInt(seconds);
        return $"{s / 60}:{s % 60:00}";
    }

    /// <summary>The F prompt for someone else's cart.</summary>
    public string ReportPrompt(ulong clientId) =>
        CanReport(clientId, out string why) ? "F: Report this cart (left in the way)" : why;

    [Rpc(SendTo.Server)]
    public void RequestReportRpc(RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (!CanReport(sender, out _)) return;
        var player = NetworkManager.ConnectedClients.TryGetValue(sender, out var client) ? client.PlayerObject : null;
        if (player == null || Vector3.Distance(player.transform.position, BodyCenter) > 6f) return;
        reportedBy = sender;
        towAt.Value = NetworkManager.ServerTime.Time + towAfterSeconds;
        var notes = NotificationManager.Instance;
        if (notes == null) return;
        var home = HomeStore;
        notes.ServerNotifyClientText(sender, "Cart reported",
            $"If {home.DisplayName}'s cart is still there in {Clock(towAfterSeconds)}, it's towed and they're fined.");
        if (home.HasOwner)
            notes.ServerNotifyTeamText(home.OwnerTeamId, "Your cart is in the way!",
                $"Someone reported {home.DisplayName}'s cart. Put it back in your store or at its spot within {Clock(towAfterSeconds)} or it's towed home and you're fined ${towFine}.",
                alarm: true);
    }

    // Host: back where it belongs (its store or its home spot): the report's dropped. Moving it somewhere else
    // in the hallway doesn't count. Time's up: towed, and a fine.
    private void ServerCheckReport()
    {
        if (Time.time < nextReportCheck) return;
        nextReportCheck = Time.time + 0.5f;
        var home = HomeStore;
        if (WhereItBelongs() || home == null)
        {
            towAt.Value = 0d;
            return;
        }
        if (NetworkManager.ServerTime.Time < towAt.Value) return;

        towAt.Value = 0d;
        ServerRecall();
        var notes = NotificationManager.Instance;
        var eco = EconomyManager.Instance;
        if (home.HasOwner)
        {
            if (towFine > 0 && eco != null && eco.IsSpawned) eco.ServerTakeCents(home.OwnerTeamId, towFine * 100);
            if (notes != null)
                notes.ServerNotifyTeamText(home.OwnerTeamId, "Cart towed",
                    $"{home.DisplayName}'s cart was left in the way: it's been towed home{(towFine > 0 ? $" and you were fined ${towFine}" : "")}.",
                    alarm: true);
        }
        if (NetworkManager.ConnectedClients.ContainsKey(reportedBy))
        {
            if (HelpPoints.Instance != null) HelpPoints.Instance.ServerAward(reportedBy, HelpPoints.HelpAction.ReportedCart);
            if (notes != null) notes.ServerNotifyClientText(reportedBy, "Cart towed", $"The cart you reported has been towed.");
        }
    }

    public StorePlot HomeStore
    {
        get
        {
            if (homeStore == null && homePlotId.Value >= 0 && MallManager.Instance != null)
                MallManager.Instance.TryGetPlot(homePlotId.Value, out homeStore);
            return homeStore;
        }
    }

    /// <summary>Where Recall sends it.</summary>
    public Pose HomePose => homeSpot != null ? new Pose(homeSpot.position, homeSpot.rotation)
        : hasHomePose ? new Pose(homePos, homeRot) : new Pose(startPos, startRot);

    private int pendingHomePlotId = int.MinValue; // ServerSetHome before the cart was spawned

    /// <summary>Host, before spawning a cart made at runtime: its store and where Recall sends it.</summary>
    public void ServerSetHome(StorePlot plot, Pose home)
    {
        homeStore = plot;
        pendingHomePlotId = plot != null ? plot.PlotId : -1;
        if (IsSpawned) homePlotId.Value = pendingHomePlotId; // (before spawning: set in OnNetworkSpawn)
        hasHomePose = true;
        homePos = home.position;
        homeRot = home.rotation;
    }

    /// <summary>Host: move everything riding on this cart onto another (it keeps its place in the world).</summary>
    public void ServerMoveLoadTo(CartNet other)
    {
        if (!IsServer || other == null) return;
        var riders = new List<NetworkObject>();
        foreach (Transform child in transform)
            if (child.TryGetComponent<NetworkObject>(out var no) && no.IsSpawned) riders.Add(no);
        foreach (var no in riders) no.TrySetParent(other.NetworkObject, true);
    }

    /// <summary>Which way the cart faces (degrees around up), for lining things up with it.</summary>
    public float Yaw => FlatYaw(transform.forward);

    /// <summary>Where a player has to be near to grab the cart: the Handle, or the body's middle.</summary>
    public Vector3 GrabPoint => HasHandle ? HandleWorld : BodyCenter;

    // The handle: Left + Right Grip (their middle, pushed square to the bar into the cart), else the Handle.
    private bool GripsSet => leftGrip != null && rightGrip != null;
    private bool HasHandle => handle != null || GripsSet;
    private Vector3 HandleWorld => GripsSet ? (leftGrip.position + rightGrip.position) * 0.5f : handle.position;
    private Vector3 HandleForward
    {
        get
        {
            if (!GripsSet) return handle.forward;
            Vector3 across = rightGrip.position - leftGrip.position;
            across.y = 0f;
            if (across.sqrMagnitude < 1e-6f) return handle != null ? handle.forward : transform.forward;
            Vector3 fwd = Vector3.Cross(across.normalized, Vector3.up); // (right × up = forward)
            Vector3 toCart = BodyCenter - HandleWorld;
            toCart.y = 0f;
            return Vector3.Dot(fwd, toCart) < 0f ? -fwd : fwd; // into the cart, whichever grip is which
        }
    }

    /// <summary>Is this position close enough to grab the cart?</summary>
    public bool InGrabRange(Vector3 playerPosition)
    {
        Vector3 d = playerPosition - GrabPoint;
        d.y = 0f; // ignore height (the player's pivot may be at their middle)
        return d.magnitude <= grabRange;
    }

    /// <summary>The middle of the cart's body in the world (its pivot may be somewhere else).</summary>
    public Vector3 BodyCenter => transform.position + transform.rotation * Vector3.Scale(bodyBounds.center, transform.localScale);
    public ulong Pusher => pusher.Value;
    public bool IsPushed => pusher.Value != NoPusher;

    private void Awake()
    {
        netTransform = GetComponent<NetworkTransform>();
        rb = GetComponent<Rigidbody>();
        if (rb == null) Debug.LogWarning($"[CartNet] '{name}' needs a Rigidbody to be pushed.", this);
        else rb.isKinematic = true; // until someone pushes it

        if (loadArea != null) loadArea.isTrigger = true; // so it isn't counted as part of the body
        bodyBounds = PlacementCheck.ComputeLocalBounds(gameObject);
        if (bodyBounds.size == Vector3.zero) bodyBounds = new Bounds(Vector3.up * 0.5f, new Vector3(0.8f, 1f, 1.2f));

        // Where the wheels are: the bottom of what you see, not of the colliders (which may only cover
        // the cart's deck). Pushing keeps this on the floor.
        bool anyRenderer = false;
        float minY = 0f;
        foreach (var r in GetComponentsInChildren<Renderer>(true))
        {
            if (r is ParticleSystemRenderer) continue;
            if (!anyRenderer || r.bounds.min.y < minY) minY = r.bounds.min.y;
            anyRenderer = true;
        }
        wheelBottom = anyRenderer ? minY - transform.position.y : bodyBounds.min.y * transform.localScale.y;

        foreach (var c in GetComponentsInChildren<Collider>(true))
        {
            if (c.isTrigger) continue;
            bodyColliders.Add(c);
            if (c is MeshCollider mc && !mc.convex)
                Debug.LogWarning($"[CartNet] '{c.name}' is a non-convex MeshCollider; a pushed cart needs convex " +
                                 "colliders. Tick Convex, or use BoxColliders.", c);
        }

        if (loadArea != null) loadArea.enabled = false; // only its shape is used

        if (HasHandle)
        {
            // The handle's spot and the cart's turn relative to the handle's facing, in the cart's own terms.
            handleOffset = Quaternion.Inverse(transform.rotation) * (HandleWorld - transform.position);
            handleRelative = Quaternion.Inverse(Quaternion.Euler(0f, FlatYaw(HandleForward), 0f)) * transform.rotation;
        }

        float offset = Vector3.Scale(bodyBounds.center, transform.localScale).magnitude;
        if (offset > 2f)
            Debug.LogWarning($"[CartNet] '{name}': the cart's model is {offset:0.0} m from the cart object's position. " +
                             "Set the mesh child's (and Load Area's) local position near 0,0,0 and move the cart object instead.", this);
    }

    public override void OnNetworkSpawn()
    {
        All.Add(this);
        startPos = transform.position;
        startRot = transform.rotation;
        if (IsServer)
        {
            NetworkObject.DontDestroyWithOwner = true; // the pusher leaving mustn't delete the cart
            if (pendingHomePlotId != int.MinValue) homePlotId.Value = pendingHomePlotId;
            NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;
        }
        pusher.OnValueChanged += OnPusherChanged;
    }

    public override void OnNetworkDespawn()
    {
        All.Remove(this);
        if (IsServer && NetworkManager != null) NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        pusher.OnValueChanged -= OnPusherChanged;
        RestorePusherCollisions();
    }

    /* ========================= QUERIES ========================= */

    /// <summary>Can this player push and load this cart? (Its home store's team.)</summary>
    public bool CanUse(ulong clientId) => HomeStore == null || HomeStore.IsAuthorized(clientId);

    /// <summary>Is this point inside the cart's load area?</summary>
    public bool InLoadArea(Vector3 worldPoint) => loadArea != null && StorePlot.BoxContains(loadArea, worldPoint);

    /// <summary>The cart whose load area holds this point, or null.</summary>
    public static CartNet FindCartAt(Vector3 worldPoint)
    {
        foreach (var cart in All)
            if (cart != null && cart.InLoadArea(worldPoint)) return cart;
        return null;
    }

    /// <summary>The cart this player is pushing, or null.</summary>
    /// <summary>Where a pusher's hands go on the handle (false: no Handle to hold).</summary>
    public bool TryGrips(out HandsOnHandle.Grip grip)
    {
        grip = default;
        if (!HasHandle) return false;
        if (handle != null) grip = HandsOnHandle.Grip.Around(handle, gripSpread);
        else grip = new HandsOnHandle.Grip { forward = HandleForward, up = Vector3.up };
        if (leftGrip != null) grip.left = leftGrip.position;
        if (rightGrip != null) grip.right = rightGrip.position;
        if (GripsSet) grip.forward = HandleForward;
        grip.turn = turnHands;
        Quaternion bar = handle != null ? handle.rotation : Quaternion.LookRotation(HandleForward, Vector3.up);
        grip.leftTurn = leftGrip != null ? leftGrip.rotation : bar;
        grip.rightTurn = rightGrip != null ? rightGrip.rotation : bar;
        return true;
    }

    public static CartNet GetPushedBy(ulong clientId)
    {
        foreach (var cart in All)
            if (cart != null && cart.pusher.Value == clientId) return cart;
        return null;
    }

    /// <summary>The carts that belong to a store.</summary>
    public static IEnumerable<CartNet> GetCartsOf(StorePlot plot)
    {
        foreach (var cart in All)
            if (cart != null && cart.HomeStore == plot) yield return cart;
    }

    /* ========================= PUSH / LET GO ========================= */

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestPushRpc(RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (IsPushed || !CanUse(sender) || GetPushedBy(sender) != null)
        {
            Debug.LogWarning($"[CartNet] {sender} can't push '{name}': " +
                             (IsPushed ? "someone is already pushing it" : !CanUse(sender) ? "it isn't their store's cart" : "they're pushing another cart"), this);
            return;
        }
        if (!NetworkManager.ConnectedClients.TryGetValue(sender, out var client) || client.PlayerObject == null) return;
        // Measured to the handle (or the body's middle), not the pivot, with a little slack for lag.
        Vector3 d = client.PlayerObject.transform.position - GrabPoint;
        d.y = 0f;
        if (d.magnitude > grabRange + 0.75f)
        {
            Debug.LogWarning($"[CartNet] {sender} is too far from '{name}' to push it.", this);
            return;
        }

        pusher.Value = sender;
        NetworkObject.ChangeOwnership(sender);
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestReleaseRpc(RpcParams rpcParams = default)
    {
        if (pusher.Value != rpcParams.Receive.SenderClientId) return;
        ServerRelease();
    }

    /// <summary>Server: nobody's pushing it any more; the host owns it again.</summary>
    public void ServerRelease()
    {
        if (!IsServer) return;
        pusher.Value = NoPusher;
        if (OwnerClientId != NetworkManager.ServerClientId) NetworkObject.RemoveOwnership();
    }

    /// <summary>Server: send the cart (and whatever's on it) back to its home spot.</summary>
    public void ServerRecall()
    {
        if (!IsServer) return;
        var home = HomePose;
        ServerPlace(home.position, home.rotation);
    }

    /// <summary>Server: put the cart (and whatever's on it) here, let go of (a loaded save).</summary>
    public void ServerPlace(Vector3 pos, Quaternion rot)
    {
        if (!IsServer) return;
        ServerRelease();
        if (netTransform != null) netTransform.Teleport(pos, rot, transform.localScale);
        else transform.SetPositionAndRotation(pos, rot);
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (pusher.Value == clientId) ServerRelease();
    }

    private void OnPusherChanged(ulong previous, ulong current)
    {
        releaseRequested = false;
        if (previous == NetworkManager.LocalClientId) RestorePusherCollisions();
        if (current == NetworkManager.LocalClientId)
        {
            var player = NetworkManager.LocalClient?.PlayerObject;
            if (player != null)
            {
                if (HasHandle)
                {
                    // Step up to the handle, facing the way it pushes, at arm's length (this player's arms).
                    reachNow = reachFromArms ? ArmReach(player.gameObject, HandleWorld) : handleReach;
                    Vector3 fwd = Quaternion.Euler(0f, FlatYaw(HandleForward), 0f) * Vector3.forward;
                    var controller = player.GetComponent<PlayerController3D>();
                    if (controller != null)
                        controller.Teleport(HandleWorld - fwd * reachNow, Quaternion.LookRotation(fwd, Vector3.up));
                    pushRelative = handleRelative;
                }
                else
                {
                    // Turn the cart only by how much the player turns from here, so its tilt and the
                    // angle it was grabbed at are kept.
                    pushRelative = Quaternion.Inverse(Quaternion.Euler(0f, player.transform.eulerAngles.y, 0f)) * transform.rotation;
                }
            }
        }
    }

    private Vector3 handleOffset;                         // handle from the pivot, cart-local (scaled)
    private Quaternion handleRelative = Quaternion.identity; // cart rotation relative to the handle's facing
    private Quaternion pushRelative = Quaternion.identity;   // cart rotation relative to the pusher's facing

    private static float FlatYaw(Vector3 dir)
    {
        dir.y = 0f;
        return dir.sqrMagnitude < 1e-6f ? 0f : Quaternion.LookRotation(dir.normalized, Vector3.up).eulerAngles.y;
    }

    // The point the pusher holds (handle, or the body's middle) and how far in front of them it is.
    private Vector3 AnchorLocal => HasHandle ? handleOffset : Vector3.Scale(bodyBounds.center, transform.localScale);
    private float Reach => HasHandle ? (reachNow > 0f ? reachNow : handleReach) : pushDistance;
    private float reachNow; // this pusher's reach (from their arms), set when they grab

    // How far in front of a player's middle the handle sits when their arms reach it: shoulder forward plus the arm
    // (Arm Straightness of its length) across the drop from shoulder height to the handle's. From their humanoid
    // bones (the body they're in now); Handle Reach if they can't be measured.
    private float ArmReach(GameObject player, Vector3 handleAt)
    {
        Animator anim = null;
        foreach (var a in player.GetComponentsInChildren<Animator>())
            if (a.isActiveAndEnabled && a.isHuman) { anim = a; break; }
        if (anim == null) return handleReach;
        var upL = anim.GetBoneTransform(HumanBodyBones.LeftUpperArm);
        var loL = anim.GetBoneTransform(HumanBodyBones.LeftLowerArm);
        var hL = anim.GetBoneTransform(HumanBodyBones.LeftHand);
        var upR = anim.GetBoneTransform(HumanBodyBones.RightUpperArm);
        if (upL == null || loL == null || hL == null) return handleReach;
        float arm = Vector3.Distance(upL.position, loL.position) + Vector3.Distance(loL.position, hL.position);
        var root = player.transform;
        Vector3 shoulder = root.InverseTransformPoint(upR != null ? (upL.position + upR.position) * 0.5f : upL.position);
        float drop = (root.position.y + shoulder.y * root.lossyScale.y) - handleAt.y;
        float holding = arm * armStraightness;
        float across = Mathf.Sqrt(Mathf.Max(0f, holding * holding - drop * drop));
        float reach = Mathf.Clamp(shoulder.z * root.lossyScale.z + across, 0.15f, 1.2f);
        if (logReach)
            Debug.Log($"[CartNet] '{name}': {player.name} reaches {reach:0.00} m (arm {arm:0.00} m, shoulder {drop:0.00} m above the handle).", this);
        return reach;
    }

    /* ========================= LOADING (SERVER) ========================= */

    /// <summary>Server: put a spawned item on the cart so it rides along.</summary>
    public void ServerLoad(NetworkObject item)
    {
        if (!IsServer || item == null || !item.IsSpawned) return;
        if (item.transform.parent != transform) item.TrySetParent(NetworkObject, true);
    }

    /* ========================= PUSHING (PUSHER'S MACHINE) ========================= */

    private void Update()
    {
        if (IsServer && towAt.Value > 0d) ServerCheckReport();
        if (!IsSpawned) return;

        // Physics runs only on the pusher's machine, and only while they own it.
        bool want = rb != null && IsOwner && pusher.Value == NetworkManager.LocalClientId;
        if (want != simulating) SetSimulating(want);
        // Not pushing it (any more) but still set to pass through it and its load: walk into it again.
        if (ignoredWithPusher.Count > 0 && pusher.Value != NetworkManager.LocalClientId) RestorePusherCollisions();
        if (!simulating) return;

        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;

        // Edit mode or an open menu: let go.
        var edit = player.GetComponent<StoreEditController>();
        if ((edit != null && edit.IsEditing) || UIState.IsMenuOpen) Release();
    }

    private void SetSimulating(bool on)
    {
        simulating = on;
        if (on)
        {
            rb.isKinematic = false;
            rb.useGravity = true;
            rb.constraints = RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ; // never tips
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative; // no tunneling through thin floors
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            loadIgnoreCount = -1;
        }
        else
        {
            if (!rb.isKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            rb.isKinematic = true;
            rb.interpolation = RigidbodyInterpolation.None;
        }
    }

    // After the player has moved this frame: if they've walked more than Player Slack forward past
    // where they should stand to hold the cart (it's stopped against something), hold them back.
    private void LateUpdate()
    {
        if (!simulating) return;
        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;
        var cc = player.GetComponent<CharacterController>();
        if (cc == null || !cc.enabled) return;

        Vector3 fwd = player.transform.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 1e-6f) return;
        fwd.Normalize();

        // Where the player would stand to hold the handle where it actually is.
        Vector3 anchorNow = transform.position + transform.rotation * AnchorLocal;
        Vector3 spot = anchorNow - fwd * Reach;
        Vector3 offset = player.transform.position - spot;
        offset.y = 0f;

        // Only walking forward into the cart is held back. Sideways (turning) and falling behind are
        // left to the spring, so turning keeps its loose, grabbed feel.
        float over = Vector3.Dot(offset, fwd) - playerSlack;
        if (over > 0.001f) cc.Move(-fwd * over);
    }

    private void Release()
    {
        if (releaseRequested) return;
        releaseRequested = true;
        RequestReleaseRpc();
    }

    private void FixedUpdate()
    {
        if (!simulating) return;
        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;

        IgnorePusherCollisions(player);
        IgnoreLoadCollisions();

        Vector3 fwd = player.transform.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 1e-6f) return;
        fwd.Normalize();

        // How far the handle (or middle) is from the spot in front of the player's hands.
        Vector3 anchorNow = rb.position + rb.rotation * AnchorLocal;
        Vector3 anchorWant = player.transform.position + fwd * Reach;
        Vector3 error = anchorWant - anchorNow;
        error.y = 0f;

        // Wedged and the player kept walking: they lose their grip.
        if (error.magnitude > breakDistance)
        {
            Release();
            return;
        }

        // Drive it like a stiff spring: velocity toward the spot, turning toward the player's facing.
        // Physics does the rest (walls stop it, it slides along them, it bounces per its Physic Material).
        Vector3 v = Vector3.ClampMagnitude(error * followStrength, maxSpeed);
        rb.linearVelocity = new Vector3(v.x, rb.linearVelocity.y, v.z);

        float cartYaw = FlatYaw(rb.rotation * Quaternion.Inverse(pushRelative) * Vector3.forward);
        float yawError = Mathf.DeltaAngle(cartYaw, FlatYaw(fwd));
        float turn = Mathf.Clamp(yawError * turnStrength, -maxTurnSpeed, maxTurnSpeed);

        // Turn toward the player's facing and stay flat (only the yaw; its own lean as built, pushRelative, kept).
        // MoveRotation, not setting rotation: setting it every step teleported the cart, which broke its
        // interpolation and fought the floor contacts (it vibrated).
        rb.angularVelocity = Vector3.zero;
        rb.MoveRotation(Quaternion.Euler(0f, cartYaw + turn * Time.fixedDeltaTime, 0f) * pushRelative);
        KeepWheelsOnFloor(player.transform);
    }

    // The colliders may only cover the deck, which would let the wheels sink until the deck hits the
    // floor (or fall through a thin floor). So the floor under the cart is found with a ray and the
    // wheels are held on it: no gravity while they're on the floor, normal gravity plus Extra Gravity
    // when there's a drop.
    private void KeepWheelsOnFloor(Transform pushingPlayer)
    {
        Vector3 center = rb.position + rb.rotation * Vector3.Scale(bodyBounds.center, transform.localScale);
        float bottom = rb.position.y + wheelBottom;

        int n = Physics.RaycastNonAlloc(new Vector3(center.x, Mathf.Max(bottom + 0.6f, center.y), center.z), Vector3.down, FloorHits, 5f,
                                        Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        float floor = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var t = FloorHits[i].transform;
            if (t.IsChildOf(transform) || t.IsChildOf(pushingPlayer) || FloorHits[i].normal.y < 0.7f) continue;
            if (FloorHits[i].point.y > floor) floor = FloorHits[i].point.y;
        }

        bool grounded = !float.IsNegativeInfinity(floor) && bottom <= floor + 0.03f;
        rb.useGravity = !grounded;
        if (grounded)
        {
            // Eased onto the floor through its speed (not teleported there each step, which made it vibrate):
            // half the gap per step, up or down, and no bouncing off the floor.
            float gap = (floor - wheelBottom) - rb.position.y;
            float vy = Mathf.Abs(gap) < 0.002f ? 0f : Mathf.Clamp(gap * 0.5f / Time.fixedDeltaTime, -3f, 3f);
            Vector3 v = rb.linearVelocity;
            rb.linearVelocity = new Vector3(v.x, vy, v.z);
        }
        else rb.AddForce(Vector3.down * extraGravity, ForceMode.Acceleration);
    }

    // Loaded items are separate (kinematic) bodies riding on the cart. Touching the cart, they'd push
    // it around, so they don't collide with it.
    private void IgnoreLoadCollisions()
    {
        int count = transform.hierarchyCount;
        if (count == loadIgnoreCount) return;
        loadIgnoreCount = count;

        foreach (var c in GetComponentsInChildren<Collider>())
        {
            if (c == null || c.isTrigger || bodyColliders.Contains(c)) continue;
            foreach (var body in bodyColliders)
                if (body != null) Physics.IgnoreCollision(c, body, true);
        }
    }

    // The pusher's capsule would bump into the cart (and what's on it) every frame otherwise.
    private void IgnorePusherCollisions(NetworkObject player)
    {
        int childCount = transform.hierarchyCount; // changes when something is loaded or unloaded
        if (childCount == ignoredChildCount) return;
        ignoredChildCount = childCount;

        var cc = player.GetComponent<CharacterController>();
        if (cc == null) return;
        foreach (var c in GetComponentsInChildren<Collider>())
        {
            if (c == null || c == cc || ignoredWithPusher.Contains(c)) continue;
            Physics.IgnoreCollision(cc, c, true);
            ignoredWithPusher.Add(c);
        }
    }

    private void RestorePusherCollisions()
    {
        var player = NetworkManager != null ? NetworkManager.LocalClient?.PlayerObject : null;
        var cc = player != null ? player.GetComponent<CharacterController>() : null;
        if (cc != null)
        {
            foreach (var c in ignoredWithPusher)
                if (c != null) Physics.IgnoreCollision(cc, c, false);
            // And everything on it now, in case something went on or came off while it was pushed.
            foreach (var c in GetComponentsInChildren<Collider>())
                if (c != null && c != cc) Physics.IgnoreCollision(cc, c, false);
        }
        ignoredWithPusher.Clear();
        ignoredChildCount = -1;
    }

    private void OnValidate()
    {
        if (loadArea != null) loadArea.isTrigger = true;
    }

    private void OnDrawGizmosSelected()
    {
        if (HasHandle)
        {
            Vector3 at = HandleWorld, fwd = HandleForward;
            Gizmos.color = new Color(1f, 0.8f, 0.2f, 0.9f);
            Gizmos.DrawWireSphere(at, 0.08f);
            Gizmos.DrawLine(at, at + fwd * 0.5f); // push direction
            if (GripsSet)
            {
                Gizmos.DrawWireSphere(leftGrip.position, 0.04f);
                Gizmos.DrawWireSphere(rightGrip.position, 0.04f);
                Gizmos.DrawLine(leftGrip.position, rightGrip.position);
            }
            // Roughly where a player stands (Handle Reach; with Reach From Arms each player's own arms decide).
            Vector3 flat = new Vector3(fwd.x, 0f, fwd.z).normalized;
            Gizmos.DrawWireCube(new Vector3(at.x, transform.position.y, at.z) - flat * handleReach + Vector3.up * 0.9f, new Vector3(0.4f, 1.8f, 0.25f));
            Gizmos.color = new Color(1f, 0.8f, 0.2f, 0.25f);
            Gizmos.DrawWireSphere(at, grabRange);
        }
        if (loadArea == null) return;
        Gizmos.color = new Color(0.4f, 1f, 0.4f, 0.8f);
        Gizmos.matrix = loadArea.transform.localToWorldMatrix;
        Gizmos.DrawWireCube(loadArea.center, loadArea.size);
        Gizmos.matrix = Matrix4x4.identity;
    }
}
