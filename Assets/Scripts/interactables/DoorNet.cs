using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// A networked door: opened with F, or automatically when someone comes near. Every player sees the
/// same state; only "closed / open this way / open that way" and "locked" are synced, and each
/// machine animates the door itself with its DoorMotion.
///
/// Setup: NetworkObject + DoorMotion (the leaves and how they move) + this, on the door's root. The
/// door's colliders should be on a layer the player's interact raycast hits (any but Ignore Raycast).
///
/// Owner Store (optional): while that store is owned, its team can lock and unlock the door (L) and
/// always open it; other players can only open it while it's unlocked. A door that's locked while its
/// store has no owner (Start Locked) stays shut for everyone until the store is bought and that team
/// unlocks it. Public doors can never be locked.
///
/// Storefront doors don't need this: give them just a DoorMotion and the store opens them while
/// it's open and closes them while it's closed, for sale or being renovated.
/// NPCs don't open doors, so doors on their routes should be Automatic (or storefront doors).
///
/// Staff Only: customers never use it or path through it (players still can). Its Staff Only Zone (a Box
/// Collider, made from the door if not set) becomes a CustomerNoWalkZone, so customers keep off the
/// doorway on both sides too.
/// </summary>
[RequireComponent(typeof(DoorMotion))]
public class DoorNet : NetworkBehaviour
{
    public enum Trigger { Manual, Automatic }

    [Tooltip("Manual: F opens and closes it. Automatic: opens when someone is near, closes after they leave.")]
    [SerializeField] private Trigger trigger = Trigger.Manual;
    [Tooltip("Public doors can never be locked: anyone can always open them (hallways, restrooms, mall entrances).")]
    [SerializeField] private bool isPublic;
    [Tooltip("Optional. While this store is owned, its team can lock and unlock the door and always open it.")]
    [SerializeField] private StorePlot ownerStore;
    [SerializeField] private bool startOpen;
    [Tooltip("Starts locked. Nobody can open or unlock it until its Owner Store is owned; then only that team can. " +
             "When the store goes back on sale, the door locks again.")]
    [SerializeField] private bool startLocked;
    [Tooltip("Optional: the Owner Store's segment this door is behind (e.g. a dock door behind an expansion wall), " +
             "as its index in the store's Segments list. Until that segment is bought the door is shut for everyone; " +
             "once it's bought the door starts out locked, for the team to unlock. -1 = none.")]
    [SerializeField] private int ownerSegment = -1;
    [Tooltip("Doors that open, close, lock and unlock together with this one (e.g. the other half of a double " +
             "door). Link them both ways or just one way; opening any linked door opens the whole group.")]
    [SerializeField] private DoorNet[] linkedDoors;
    [Tooltip("Customers never use this door or walk through its doorway (players still can).")]
    [SerializeField] private bool staffOnly;
    [Tooltip("Staff Only: the space customers keep out of (a Box Collider on its own object, e.g. a child). " +
             "Empty: made from the shut door, Staff Only Depth deep.")]
    [SerializeField] private BoxCollider staffOnlyZone;
    [Tooltip("Staff Only, with no zone set: how deep the made one is (meters, through the doorway).")]
    [SerializeField, Min(0.2f)] private float staffOnlyDepth = 1.5f;
    [Tooltip("Furthest a player can be to open or lock it with F / L, in meters.")]
    [SerializeField] private float useRange = 3.5f;

    [Header("Automatic")]
    [Tooltip("Automatic doors open when something on these layers is within Sensor Range. Empty = the Player layer.")]
    [SerializeField] private LayerMask sensorMask;
    [SerializeField] private float sensorRange = 2.5f;
    [Tooltip("Seconds it stays open after the last person leaves.")]
    [SerializeField] private float closeDelay = 1.5f;

    // 0 = closed, 1 / -1 = open, swinging toward that side.
    private readonly NetworkVariable<sbyte> state =
        new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<bool> locked =
        new(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>Every spawned networked door on this machine.</summary>
    public static readonly List<DoorNet> All = new();

    private DoorMotion motion;
    private float nextSense;
    private float clearSince = -1f;
    private static readonly Collider[] SensorHits = new Collider[16];

    public bool IsOpen => state.Value != 0;
    public bool IsLocked => (locked.Value && !isPublic) || IsShutByStore;

    /// <summary>Host: the team's lock itself (not counting the store being shut), for saving.</summary>
    public bool ServerLockedFlag => locked.Value;

    /// <summary>
    /// The store has it shut, whatever its lock says: the store is being edited (renovation), or the
    /// door is behind a segment that hasn't been bought. Nobody can open, lock or unlock it then.
    /// </summary>
    public bool IsShutByStore =>
        ownerStore != null && (ownerStore.IsRenovating ||
                               (ownerSegment >= 0 && !ownerStore.IsSegmentPurchased(ownerSegment)));
    public bool IsPublic => isPublic;
    public bool IsManual => trigger == Trigger.Manual;

    /// <summary>
    /// Customers walk through it:
    /// - automatic doors: unlocked (they open for them), or standing open;
    /// - public manual doors: always (they open them themselves and shut them behind them);
    /// - a manual door in a store's front wall: only while it's open, locked or not (lock it open and
    ///   nobody else can shut your customers out). Closed, it's a wall to them.
    /// Other doors (staff, back rooms, docks) are walls to them. Nobody gets through a door the store has
    /// shut (renovating, or behind a segment not bought).
    /// </summary>
    public bool CustomersCanUse
    {
        get
        {
            if (IsShutByStore || staffOnly) return false;
            if (trigger == Trigger.Automatic) return IsOpen || !IsLocked;
            if (isPublic) return true;
            return IsStorefrontDoor && IsOpen;
        }
    }

    /// <summary>A door players put in a store's front wall (the way customers come in).</summary>
    public bool IsStorefrontDoor =>
        TryGetComponent<WallOpening>(out var o) && CuttableWall.HostOf(o) is { IsStorefront: true };

    /// <summary>Goes up when any door's lock or shut-by-store state changes (customer paths update).</summary>
    public static int CustomerVersion { get; private set; }

    private bool openedForCustomer; // a public manual door a customer opened (they close it behind them)
    private bool StoreIsOwned => ownerStore != null && ownerStore.HasOwner;
    /// <summary>The store this door belongs to (null: a mall door).</summary>
    public StorePlot OwnerStore => ownerStore;

    private void Awake() => motion = GetComponent<DoorMotion>();

    /// <summary>Customers never use it (Staff Only).</summary>
    public bool IsStaffOnly => staffOnly;

    private void Start() => SetUpStaffOnlyZone();

    // Staff Only: the zone becomes a customer No Walk zone (made from the shut door if not set).
    private void SetUpStaffOnlyZone()
    {
        if (!staffOnly) return;
        if (staffOnlyZone == null)
        {
            if (motion == null || !motion.TryGetClosedBounds(out var b))
            {
                Debug.LogWarning($"[DoorNet] {name}: Staff Only, but no Staff Only Zone and no door leaves to make one from.", this);
                return;
            }
            Vector3 size = b.size;
            if (size.x < size.z) size.x = Mathf.Max(size.x, staffOnlyDepth); else size.z = Mathf.Max(size.z, staffOnlyDepth);
            size.y = Mathf.Max(size.y, 2f);
            var go = new GameObject("Staff Only Zone");
            go.transform.SetParent(transform, false);
            go.transform.SetPositionAndRotation(b.center, Quaternion.identity); // the bounds are world-aligned
            Vector3 ls = transform.lossyScale;
            go.transform.localScale = new Vector3(1f / Mathf.Max(0.0001f, Mathf.Abs(ls.x)), 1f / Mathf.Max(0.0001f, Mathf.Abs(ls.y)),
                                                  1f / Mathf.Max(0.0001f, Mathf.Abs(ls.z)));
            go.SetActive(false); // the zone's set up before it registers
            staffOnlyZone = go.AddComponent<BoxCollider>();
            staffOnlyZone.size = size;
            staffOnlyZone.center = Vector3.zero;
            staffOnlyZone.isTrigger = true;
            go.AddComponent<CustomerNoWalkZone>();
            go.SetActive(true);
            return;
        }
        if (staffOnlyZone.gameObject == gameObject)
        {
            Debug.LogWarning($"[DoorNet] {name}: put the Staff Only Zone's Box Collider on its own object (it's made a trigger).", this);
            return;
        }
        if (!staffOnlyZone.TryGetComponent<CustomerNoWalkZone>(out _)) staffOnlyZone.gameObject.AddComponent<CustomerNoWalkZone>();
    }

    public override void OnNetworkSpawn()
    {
        if (IsServer)
        {
            if (startOpen && !(startLocked && !isPublic)) state.Value = 1;
            locked.Value = startLocked && !isPublic;
            if (ownerStore != null)
            {
                wasOwned = ownerStore.HasOwner;
                wasSegmentBought = SegmentBought;
                if (IsShutByStore) state.Value = 0;
                ownerStore.Changed += OnStoreChanged;
            }
        }
        // A door set up with its store (in the scene): the other leaves of it, and doors linked to it, get it too.
        if (ownerStore != null) AssignStoreIfUnset(ownerStore);
        state.OnValueChanged += OnStateChanged;
        locked.OnValueChanged += OnLockedChanged;
        motion.SetOpen(state.Value != 0, state.Value, instant: true);
        All.Add(this);
        CustomerVersion++;
    }

    public override void OnNetworkDespawn()
    {
        state.OnValueChanged -= OnStateChanged;
        locked.OnValueChanged -= OnLockedChanged;
        if (IsServer && ownerStore != null) ownerStore.Changed -= OnStoreChanged;
        All.Remove(this);
        CustomerVersion++;
    }

    private bool wasOwned;

    // Server: when the store goes back on sale, its doors go back to how they started (locked ones lock and shut).
    private void OnLockedChanged(bool previous, bool current)
    {
        CustomerVersion++;
        if (previous != current) Sfx.Play(current ? Cue.DoorLock : Cue.DoorUnlock, transform.position);
    }

    private void OnStoreChanged(StorePlot plot)
    {
        CustomerVersion++;
        // Edit mode started, or the door is behind a wall again: shut it.
        if (IsShutByStore && state.Value != 0) state.Value = 0;

        // Its segment was just bought: it starts out locked, for the team to unlock.
        bool bought = SegmentBought;
        if (bought != wasSegmentBought)
        {
            wasSegmentBought = bought;
            if (bought && !isPublic) locked.Value = true;
        }

        bool owned = plot.HasOwner;
        if (owned == wasOwned) return;
        wasOwned = owned;
        if (!owned && startLocked && !isPublic)
        {
            locked.Value = true;
            state.Value = 0;
        }
    }

    private bool wasSegmentBought;
    private bool SegmentBought => ownerStore != null && ownerSegment >= 0 && ownerStore.IsSegmentPurchased(ownerSegment);

    /// <summary>
    /// Doors players put in a store's walls (WallOpening) belong to that store: its team can lock them.
    /// Does nothing if the door already has an Owner Store.
    /// </summary>
    public void AssignStoreIfUnset(StorePlot plot)
    {
        if (plot == null) return;
        // The whole door: every leaf on it (a double door) and the doors linked to it, so each one knows it's
        // the store's (locked, its team can still open every leaf).
        var root = GetComponentInParent<NetworkObject>();
        var leaves = new HashSet<DoorNet>(root != null ? root.GetComponentsInChildren<DoorNet>(true) : new[] { this });
        leaves.Add(this);
        if (linkedDoors != null) foreach (var other in linkedDoors) if (other != null) leaves.Add(other);
        foreach (var d in leaves) d.AssignOwnStoreIfUnset(plot);
    }

    private void AssignOwnStoreIfUnset(StorePlot plot)
    {
        if (ownerStore != null || plot == null) return;
        ownerStore = plot;
        if (IsSpawned && IsServer)
        {
            wasOwned = ownerStore.HasOwner;
            wasSegmentBought = SegmentBought;
            ownerStore.Changed += OnStoreChanged;
        }
    }

    private void OnStateChanged(sbyte previous, sbyte current)
    {
        motion.SetOpen(current != 0, current);
        if ((previous != 0) != (current != 0)) Sfx.Play(current != 0 ? Cue.DoorOpen : Cue.DoorClose, transform.position);
        // Open or shut decides whether customers can use a storefront door (and a locked automatic one).
        if ((previous != 0) != (current != 0) && (trigger == Trigger.Manual ? !isPublic : IsLocked)) CustomerVersion++;
    }

    /* ========================= RULES ========================= */

    /// <summary>
    /// Can this player open it? Unlocked: anyone. Locked: only the owning store's team (so a door locked
    /// while its store is for sale stays shut for everyone until someone buys the store).
    /// </summary>
    /// <summary>For logs: why this player can or can't open it.</summary>
    public string WhyOpen(ulong clientId) =>
        $"locked {IsLocked} (own lock {locked.Value}, public {isPublic}), shut by store {IsShutByStore}" +
        $"{(ownerStore != null && ownerSegment >= 0 ? $" (segment {ownerSegment} bought: {ownerStore.IsSegmentPurchased(ownerSegment)})" : "")}, " +
        $"store {(ownerStore != null ? ownerStore.name : "NONE")}, owned {StoreIsOwned}, " +
        $"store team {(ownerStore != null && ownerStore.HasOwner ? ownerStore.OwnerTeamId.ToString() : "-")}, " +
        $"your team {MallManager.GetTeamOf(clientId)}, authorized {(ownerStore != null && ownerStore.IsAuthorized(clientId))}, " +
        $"at {transform.position}, NetworkObject {(NetworkObject != null ? NetworkObject.NetworkObjectId.ToString() : "-")}";

    public bool CanOpen(ulong clientId) =>
        !IsShutByStore && (!IsLocked || (StoreIsOwned && ownerStore.IsAuthorized(clientId)));

    /// <summary>Can this player lock and unlock it? The owning store's team, and never on a public door.</summary>
    public bool CanLock(ulong clientId) =>
        !isPublic && !IsShutByStore && StoreIsOwned && ownerStore.IsAuthorized(clientId);

    private bool InUseRange(ulong clientId, out Vector3 playerPos)
    {
        playerPos = default;
        if (!NetworkManager.ConnectedClients.TryGetValue(clientId, out var client) || client.PlayerObject == null) return false;
        playerPos = client.PlayerObject.transform.position;
        return Vector3.Distance(playerPos, transform.position) <= useRange + 0.75f; // a little slack for lag
    }

    /* ========================= F / L ========================= */

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestToggleRpc(RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (trigger != Trigger.Manual || !InUseRange(sender, out Vector3 pos)) return;

        // Locked: only the store's team can open or close it (an unlocked door: anyone can).
        if (!CanOpen(sender)) return;
        ServerSetGroupOpen(!IsOpen, pos);
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestLockRpc(RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        if (!CanLock(sender) || !InUseRange(sender, out _)) return;
        ServerSetGroupLocked(!locked.Value);
    }

    /// <summary>Server: open or close it and its linked doors (e.g. from a button or a script).</summary>
    public void ServerSetOpen(bool open) => ServerSetGroupOpen(open, null);

    /// <summary>Server: lock or unlock it and its linked doors.</summary>
    public void ServerSetLocked(bool value) => ServerSetGroupLocked(value);

    /* ========================= LINKED DOORS (SERVER) ========================= */

    private static readonly List<DoorNet> Group = new();

    /// <summary>This door plus every door linked to it (either way, and their links in turn).</summary>
    private List<DoorNet> CollectGroup()
    {
        Group.Clear();
        Group.Add(this);
        for (int i = 0; i < Group.Count; i++)
        {
            var d = Group[i];
            if (d.linkedDoors != null)
                foreach (var other in d.linkedDoors)
                    if (other != null && !Group.Contains(other)) Group.Add(other);
            // Links made only on the other door count too.
            foreach (var other in All)
                if (other != null && !Group.Contains(other) && other.linkedDoors != null &&
                    System.Array.IndexOf(other.linkedDoors, d) >= 0) Group.Add(other);
        }
        return Group;
    }

    // Each door swings away from whoever opened it (or its default way with no opener).
    private void ServerSetGroupOpen(bool open, Vector3? from)
    {
        if (!IsServer) return;
        foreach (var d in CollectGroup())
        {
            if (!d.IsSpawned) continue;
            d.state.Value = !open ? (sbyte)0
                : from.HasValue ? (sbyte)(d.motion.SideAwayFrom(from.Value) > 0f ? 1 : -1) : (sbyte)1;
            d.clearSince = -1f;
        }
    }

    private void ServerSetGroupLocked(bool value)
    {
        if (!IsServer) return;
        foreach (var d in CollectGroup())
            if (d.IsSpawned && !d.isPublic) d.locked.Value = value; // public doors never lock
    }

    /* ========================= AUTOMATIC (SERVER) ========================= */

    private void Update()
    {
        if (!IsSpawned || !IsServer || Time.time < nextSense) return;
        if (trigger != Trigger.Automatic)
        {
            if (isPublic && !staffOnly) UpdatePublicManual(); // (storefront doors: customers only use them while they're open)
            return;
        }
        nextSense = Time.time + 0.2f;

        int mask = sensorMask.value != 0 ? sensorMask.value : LayerMask.GetMask("Player");
        int n = Physics.OverlapSphereNonAlloc(transform.position, sensorRange, SensorHits, mask, QueryTriggerInteraction.Collide);

        // Someone who's allowed through (players are checked against the lock; anything else, like
        // NPCs, only gets through while it's unlocked).
        Vector3? who = null;
        for (int i = 0; i < n && who == null; i++)
        {
            var hit = SensorHits[i];
            var player = hit.GetComponentInParent<NetworkObject>();
            bool isPlayer = player != null && player.IsPlayerObject;
            if (isPlayer ? CanOpen(player.OwnerClientId) : !IsLocked) who = hit.transform.position;
        }

        // Customers aren't physics objects: ask the customer manager (they only get through unlocked doors).
        if (who == null && !IsLocked && !staffOnly && CustomerManager.AnyNear(transform.position, sensorRange)) who = transform.position;

        if (who.HasValue)
        {
            clearSince = -1f;
            if (!IsOpen) ServerSetGroupOpen(true, who.Value);
        }
        else if (IsOpen)
        {
            if (clearSince < 0f) clearSince = Time.time;
            else if (Time.time - clearSince >= closeDelay && !GroupSensesSomeone()) ServerSetGroupOpen(false, null);
        }
    }

    // A public or storefront manual door: customers open it as they reach it and shut it after them (if it was shut).
    // Players use it with F as always; a door a player opened stays open.
    private void UpdatePublicManual()
    {
        nextSense = Time.time + 0.2f;
        bool near = !IsLocked && CustomerManager.AnyNear(transform.position, sensorRange);
        if (near)
        {
            clearSince = -1f;
            if (!IsOpen)
            {
                openedForCustomer = true;
                ServerSetGroupOpen(true, transform.position);
            }
        }
        else if (openedForCustomer && IsOpen)
        {
            if (clearSince < 0f) clearSince = Time.time;
            else if (Time.time - clearSince >= closeDelay)
            {
                openedForCustomer = false;
                ServerSetGroupOpen(false, null);
            }
        }
        else if (!IsOpen) openedForCustomer = false;
    }

    // An automatic door in the group that still has someone in front of it keeps them all open.
    private bool GroupSensesSomeone()
    {
        foreach (var d in CollectGroup())
            if (d != this && d.trigger == Trigger.Automatic && d.clearSince < 0f && d.IsOpen) return true;
        return false;
    }

    private void OnDrawGizmosSelected()
    {
        if (linkedDoors != null)
        {
            Gizmos.color = new Color(1f, 0.9f, 0.3f, 0.8f);
            foreach (var d in linkedDoors)
                if (d != null) Gizmos.DrawLine(transform.position, d.transform.position);
        }
        if (trigger != Trigger.Automatic) return;
        Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.3f);
        Gizmos.DrawWireSphere(transform.position, sensorRange);
    }
}
