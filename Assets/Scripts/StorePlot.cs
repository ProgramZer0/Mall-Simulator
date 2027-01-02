using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// One rentable store space in the mall.
///
/// Scene setup:
///  - Put this (plus a NetworkObject) on an empty object per store.
///  - Base Areas: BoxColliders covering the starting floor space. Make them tall enough to
///    include a standing player. They're only used as shapes: this script disables them
///    at runtime so they never block movement or raycasts.
///  - Segments: extra floor space unlocked by buying it. Each has its own BoxCollider area
///    and the false walls that disappear once it's bought.
///
/// Ownership and purchased segments are synced; the walls themselves are plain scene objects
/// that every client shows/hides from the synced state.
/// </summary>
public partial class StorePlot : NetworkBehaviour, ISaveable
{
    public const ulong NoOwner = ulong.MaxValue;

    [Serializable]
    public class Segment
    {
        public string name = "Expansion";
        [Tooltip("Floor space this segment adds once bought: one or more boxes (for L shapes, side rooms...).")]
        public BoxCollider[] areas;
        [Tooltip("Old single area; it's moved into Areas automatically.")]
        [HideInInspector] public BoxCollider area;
        [Tooltip("Walls removed when this segment is bought.")]
        public GameObject[] falseWalls;
        public int price = 1000;
        [Tooltip("Mall Setup → Prices leaves this segment's price as it is (one you've set by hand).")]
        public bool keepPrice;

        /// <summary>Every box of this segment (including an old single Area not moved over yet).</summary>
        public IEnumerable<BoxCollider> Areas
        {
            get
            {
                if (area != null) yield return area;
                if (areas == null) yield break;
                foreach (var box in areas)
                    if (box != null && box != area) yield return box;
            }
        }

        public bool Contains(Vector3 worldPoint)
        {
            // (Not through Areas: this is called a lot, and an iterator makes garbage every call.)
            if (area != null && BoxContains(area, worldPoint)) return true;
            if (areas != null)
                foreach (var box in areas)
                    if (box != null && box != area && BoxContains(box, worldPoint)) return true;
            return false;
        }
    }

    [Header("Identity")]
    [Tooltip("Unique per plot. Used to refer to this store in menus, saves and RPCs.")]
    [SerializeField] private int plotId;
    [SerializeField] private string displayName = "Store";
    [SerializeField] private int price = 0;
    [Tooltip("Mall Setup → Prices leaves this store's Price and Starting Money as they are (set by hand).")]
    [SerializeField] private bool keepPrice;
    [Tooltip("Handed out automatically to players who join without a store.")]
    [SerializeField] private bool isStarterPlot = true;
    [Tooltip("Money a team starts the game with when this is the starter store it's given. " +
             "Lets you balance starter stores against each other (e.g. a worse spot = more cash).")]
    [SerializeField] private int startingMoney = 5000;

    [Header("Space")]
    [SerializeField] private BoxCollider[] baseAreas;
    [Tooltip("Max 32. Order matters: the index is what gets synced.")]
    [SerializeField] private Segment[] segments;

    [Header("Front Wall")]
    [Tooltip("The wall sections (scene objects with a WallModule) the owner can swap in edit mode. " +
             "Drag them in from the Hierarchy; the order here is the order they're numbered in.")]
    [SerializeField] private WallModule[] frontWalls;
    [Tooltip("If Front Walls is empty, find wall modules near the store automatically instead.")]
    [SerializeField] private bool autoFindFrontWalls;
    [Tooltip("Automatic search only: wall modules within this many meters of the store's space " +
             "belong to it. Each module goes to the closest store.")]
    [SerializeField] private float frontWallReach = 1f;
    [Tooltip("The store's front wall(s) with a CuttableWall: players put windows and doors (WallOpening " +
             "items) anywhere in them in edit mode. While any are set, the store needs at least one door in " +
             "them to save edit mode.")]
    [SerializeField] private CuttableWall[] storefrontWalls;

    [Header("Dock storage")]
    [Tooltip("BoxColliders marking this store's storage at a loading dock: the only place at the docks its team can " +
             "set things down (besides a cart), and theirs alone (other teams can't put things in or take them out). " +
             "Deliveries come by truck to the free bay closest to the store; with no Truck Bays in the mall they're " +
             "packed in here instead. Keep each box's bottom on the floor. Switched off at runtime, like the area boxes.")]
    [SerializeField] private BoxCollider[] shipmentZones;

    [Header("Paint")]
    [Tooltip("The store's floor renderers, painted with the paint brush (2). The floor's collider must be " +
             "on the same object or a child of it, so clicks find it. Leave empty if the floor can't be painted.")]
    [SerializeField] private Renderer[] floorRenderers;
    [Tooltip("The store's own walls as paintable panels (each its own color). Made by Tools > Mall Sim > Stores > " +
             "Make Wall Panels: no need to fill this by hand.")]
    [SerializeField] private StoreWallPanel[] wallPanels = new StoreWallPanel[0];

    [Header("Doors")]
    [Tooltip("Door objects for this store (e.g. the door inside each doorway). With a DoorMotion they " +
             "swing/slide/lift open while the store is open and close while it's closed, for sale or being " +
             "renovated; without one they're shown while closed and hidden while open. Doors of doorway modules " +
             "in Front Walls (WallModule > Door) are included automatically. A door can also be in " +
             "For Sale Walls; this rule wins.")]
    [SerializeField] private GameObject[] doors;

    [Header("Spawn")]
    [Tooltip("Where a player appears when this is their starter store. Leave empty to use a spot " +
             "just outside the storefront, worked out from the renovation (or for-sale) walls.")]
    [SerializeField] private Transform spawnPoint;
    [Tooltip("How far outside the storefront the automatic spawn spot is, in meters.")]
    [SerializeField] private float spawnDistance = 1.5f;

    [Header("Renovation")]
    [Tooltip("Shown over the storefront while the store is in edit mode (hidden otherwise).")]
    [SerializeField] private GameObject[] renovationWalls;

    [Header("Edit View")]
    [Tooltip("In edit mode the camera cuts away everything above this store (the floor above, " +
             "upstairs players, NPCs, items). By default the cut is the top of the base area boxes.")]
    [SerializeField] private bool overrideCutHeight;
    [Tooltip("World height (Y) of the cut, used when Override Cut Height is ticked.")]
    [SerializeField] private float cutHeight = 3f;

    [Header("For Sale")]
    [Tooltip("Shown while nobody owns this store. Players look at it and press F to buy. " +
             "Untick Is Starter Plot to make a store buy-only.")]
    [SerializeField] private GameObject[] forSaleWalls;
    [Tooltip("How close (meters) a player must be to a for-sale wall to buy the store.")]
    [SerializeField] private float buyRange = 4f;

    [Header("Owner Only")]
    [Tooltip("Shown only on the owner's screen, e.g. a floor glow or a 'Your Store' sign, " +
             "so players can spot their own store. Hidden for everyone else.")]
    [SerializeField] private GameObject[] ownerOnlyVisuals;

    [Header("Debug (read only)")]
    [SerializeField] private string status = "Not spawned";

    // The team that owns this store (a team id is its founding player's client id).
    private readonly NetworkVariable<ulong> ownerTeamId =
        new(NoOwner, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    // Bit i set = segments[i] has been bought.
    private readonly NetworkVariable<int> purchasedSegments =
        new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    // Who is editing this store right now (NoOwner = open for business).
    private readonly NetworkVariable<ulong> editorClientId =
        new(NoOwner, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    // Paint colors (PaintPalette ids, 0 = own colors) for the storefront and the floor. The storefront
    // is painted per wall (each section, or a plain front wall) and paint part (see FrontPaintKey).
    private NetworkList<int> frontPaints;
    private readonly NetworkVariable<byte> floorPaint =
        new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    // Each wall panel's color, by its place in Wall Panels.
    private NetworkList<byte> wallPanelPaints;
    // Each wall panel's wall kit (WallModule id, 0 = the plain panel), by its place in Wall Panels.
    private NetworkList<byte> wallPanelKits;

    // The owners closed the store (doors shut, no customers). Separate from renovating.
    private readonly NetworkVariable<bool> closedByOwner =
        new(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    // The name its owners gave it (empty = Display Name from the Inspector). See StoreUpgrades.
    private readonly NetworkVariable<FixedString64Bytes> customName =
        new(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>Raised on every client when the owner, purchased segments, edit state or name change.</summary>
    public event Action<StorePlot> Changed;

    public ulong EditorClientId => editorClientId.Value;
    /// <summary>In edit mode: closed, renovation wall up, items out of the world until it ends.</summary>
    public bool IsRenovating => editorClientId.Value != NoOwner;
    /// <summary>The owners have closed the store.</summary>
    public bool IsClosedByOwner => closedByOwner.Value;
    /// <summary>Owned, not closed and not under renovation. Customers/sales should check this.</summary>
    public bool IsOpen => HasOwner && !IsRenovating && !closedByOwner.Value;

    public int PlotId => plotId;
    /// <summary>The store's name: what its owners called it, or its default name.</summary>
    public string DisplayName => customName.Value.Length > 0 ? customName.Value.ToString() : displayName;
    /// <summary>The name set in the Inspector (before any rename).</summary>
    public string DefaultName => displayName;

    /// <summary>Host: rename the store (empty = back to its default name). See StoreUpgrades for the rules.</summary>
    public void ServerSetName(string newName)
    {
        if (!IsServer) return;
        customName.Value = new FixedString64Bytes(newName ?? "");
    }
    public int Price => price;
    public bool IsStarterPlot => isStarterPlot;
    public int StartingMoney => startingMoney;
    /* ========================= SHIPMENT ZONES ========================= */

    /// <summary>The zones deliveries are packed into.</summary>
    public BoxCollider[] ShipmentZones => shipmentZones;

    public bool HasShipmentZones
    {
        get
        {
            if (shipmentZones != null)
                foreach (var z in shipmentZones) if (z != null) return true;
            return false;
        }
    }

    /// <summary>Is this position inside one of the store's shipment zones?</summary>
    public bool IsOnShipmentArea(Vector3 position)
    {
        if (shipmentZones == null) return false;
        foreach (var z in shipmentZones)
            if (BoxContains(z, position)) return true;
        return false;
    }

    public ulong OwnerTeamId => ownerTeamId.Value;
    public bool HasOwner => ownerTeamId.Value != NoOwner;
    public int SegmentCount => segments?.Length ?? 0;

    /// <summary>What this store is selling: products, prices, quantities (worked out locally, nothing extra synced).</summary>
    public StoreListing Listing { get; private set; }

    /// <summary>How appealing the store is: quality, what's seen from outside, each personality's view.</summary>
    public StoreAppeal Appeal { get; private set; }

    private void Awake()
    {
        Listing = GetComponent<StoreListing>();
        if (Listing == null) Listing = gameObject.AddComponent<StoreListing>();
        Appeal = GetComponent<StoreAppeal>();
        if (Appeal == null) Appeal = gameObject.AddComponent<StoreAppeal>();

        // Which module each storefront section shows (0 = the one placed in the scene).
        // Store-wide prices set with "Set for all": new stock and newly placed items pick them up.
        storePrices = new NetworkList<StorePrice>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        frontOverrides = new NetworkList<byte>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        frontPaints = new NetworkList<int>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        wallPanelPaints = new NetworkList<byte>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        wallPanelKits = new NetworkList<byte>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        if (wallPanels != null)
            for (int i = 0; i < wallPanels.Length; i++) if (wallPanels[i] != null) wallPanels[i].Bind(this, i);

        // Walls the owners built in edit mode.
        builtWalls = new NetworkList<BuiltWall>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // The colliders are just authoring shapes; Contains() reads them directly.
        foreach (var box in baseAreas)
            if (box != null) box.enabled = false;
        if (segments != null)
            foreach (var seg in segments)
                if (seg != null)
                    foreach (var box in seg.Areas) box.enabled = false;
        if (shipmentZones != null)
            foreach (var z in shipmentZones)
                if (z != null) z.enabled = false;

        if (SegmentCount > 32)
            Debug.LogError($"[StorePlot] '{displayName}' has {SegmentCount} segments; max is 32.", this);

        // Mark the for-sale walls so the player's F raycast can find this store from them.
        if (forSaleWalls != null)
            foreach (var w in forSaleWalls)
                if (w != null && !w.TryGetComponent<ForSaleSign>(out _))
                    w.AddComponent<ForSaleSign>().Init(this);

        // Segment walls: looking at one offers to unlock that segment (when the mall allows it).
        if (segments != null)
            for (int i = 0; i < segments.Length; i++)
                if (segments[i]?.falseWalls != null)
                    foreach (var w in segments[i].falseWalls)
                        if (w != null && !w.TryGetComponent<SegmentSign>(out _))
                            w.AddComponent<SegmentSign>().Init(this, i);

        if (storefrontWalls != null)
            foreach (var w in storefrontWalls)
                if (w != null)
                {
                    w.Plot = this;
                    w.IsStorefront = true;
                }

        // Start in the "nobody owns it" look until the synced state says otherwise.
        ApplyRenovationWalls();
        ApplyOwnerVisuals();
    }

    private void Start()
    {
        // A wall section can only belong to one store, once.
        if (frontWalls == null) return;
        var allPlots = FindObjectsByType<StorePlot>(FindObjectsSortMode.None);
        for (int i = 0; i < frontWalls.Length; i++)
        {
            var w = frontWalls[i];
            if (w == null) continue;
            for (int j = 0; j < i; j++)
                if (frontWalls[j] == w)
                    Debug.LogWarning($"[StorePlot] '{displayName}' lists front wall '{w.name}' twice.", this);
            foreach (var other in allPlots)
            {
                if (other == this || other.frontWalls == null || other.plotId < plotId) continue; // warn once per pair
                foreach (var ow in other.frontWalls)
                    if (ow == w)
                        Debug.LogWarning($"[StorePlot] Front wall '{w.name}' is listed by both '{displayName}' " +
                                         $"and '{other.displayName}'. Give it to one store only.", w);
            }
        }
    }

    public override void OnNetworkSpawn()
    {
        ownerTeamId.OnValueChanged += OnOwnerChanged;
        purchasedSegments.OnValueChanged += OnSegmentsChanged;
        editorClientId.OnValueChanged += OnEditorChanged;
        closedByOwner.OnValueChanged += OnClosedChanged;
        customName.OnValueChanged += OnNameChanged;
        frontOverrides.OnListChanged += OnFrontOverridesChanged;
        builtWalls.OnListChanged += OnBuiltWallsChanged;
        frontPaints.OnListChanged += OnFrontPaintChanged;
        floorPaint.OnValueChanged += OnFloorPaintChanged;
        wallPanelPaints.OnListChanged += OnWallPanelPaintChanged;
        wallPanelKits.OnListChanged += OnWallPanelKitsChanged;
        if (IsServer) while (wallPanelPaints.Count < (wallPanels?.Length ?? 0)) wallPanelPaints.Add(0);
        if (IsServer) while (wallPanelKits.Count < (wallPanels?.Length ?? 0)) wallPanelKits.Add(0);
        ApplyWallPanelKits();
        ApplyWallPanelPaint();
        RebuildBuiltWalls();
        ApplyFrontWall();
        ApplyFloorPaint();
        ApplyWalls();
        ApplyRenovationWalls();
        ApplyOwnerVisuals();
        UpdateStatus();
        Changed += OnAnyChange;
        InvalidateBounds(); // the synced segments are known now

        if (MallManager.Instance != null) MallManager.Instance.Register(this);
    }

    public override void OnNetworkDespawn()
    {
        ownerTeamId.OnValueChanged -= OnOwnerChanged;
        purchasedSegments.OnValueChanged -= OnSegmentsChanged;
        editorClientId.OnValueChanged -= OnEditorChanged;
        closedByOwner.OnValueChanged -= OnClosedChanged;
        customName.OnValueChanged -= OnNameChanged;
        frontOverrides.OnListChanged -= OnFrontOverridesChanged;
        builtWalls.OnListChanged -= OnBuiltWallsChanged;
        frontPaints.OnListChanged -= OnFrontPaintChanged;
        floorPaint.OnValueChanged -= OnFloorPaintChanged;
        wallPanelPaints.OnListChanged -= OnWallPanelPaintChanged;
        wallPanelKits.OnListChanged -= OnWallPanelKitsChanged;
        if (builtWallRoot != null) Destroy(builtWallRoot.gameObject);
        builtWallRoot = null;
        Changed -= OnAnyChange;

        if (MallManager.Instance != null) MallManager.Instance.Unregister(this);
    }

    private void OnNameChanged(FixedString64Bytes before, FixedString64Bytes now) => Changed?.Invoke(this);

    private void OnOwnerChanged(ulong prev, ulong next)
    {
        ApplyOwnerVisuals();
        Changed?.Invoke(this);
    }

    private void OnAnyChange(StorePlot _) => UpdateStatus();

    /// <summary>Re-check "is this mine?" visuals and the status label (e.g. after a team change).</summary>
    public void RefreshLocalView()
    {
        ApplyOwnerVisuals();
        UpdateStatus();
    }

    private void OnClosedChanged(bool prev, bool next)
    {
        ApplyDoors();
        Changed?.Invoke(this);
    }

    private void OnEditorChanged(ulong prev, ulong next)
    {
        ApplyRenovationWalls();
        ApplyDoors();
        Changed?.Invoke(this);
    }

    private void OnSegmentsChanged(int prev, int next)
    {
        InvalidateBounds();
        StoreListing.RetrackAll(); // things in the new space now count as this store's
        ApplyWalls();
        Changed?.Invoke(this);
    }

    /* ========================= QUERIES ========================= */

    /// <summary>Segments are bought in order (top of the list first): is every one before it owned?</summary>
    public bool CanBuySegmentNext(int index)
    {
        for (int i = 0; i < index && i < SegmentCount; i++)
            if (!IsSegmentPurchased(i)) return false;
        return true;
    }

    /// <summary>The first segment not bought yet before this one (-1 if none).</summary>
    public int FirstUnboughtBefore(int index)
    {
        for (int i = 0; i < index && i < SegmentCount; i++)
            if (!IsSegmentPurchased(i)) return i;
        return -1;
    }

    public bool IsSegmentPurchased(int index) =>
        index >= 0 && index < SegmentCount && (purchasedSegments.Value & (1 << index)) != 0;

    /// <summary>
    /// Whether this player may build/stock here: anyone on the owning team. Every permission
    /// check goes through this, so co-op works everywhere once players share a team.
    /// </summary>
    public bool IsAuthorized(ulong clientId) => HasOwner && MallManager.GetTeamOf(clientId) == ownerTeamId.Value;

    /// <summary>True if the point is inside the base space or any purchased segment.</summary>
    public bool Contains(Vector3 worldPoint)
    {
        // Quick no for points nowhere near (most of them: stores ask about the whole mall).
        if (!boundsValid) BuildBounds();
        if (!ownedBounds.Contains(worldPoint)) return false;

        foreach (var box in baseAreas)
            if (BoxContains(box, worldPoint)) return true;

        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i) && (segments[i].Contains(worldPoint) || InFalseWall(i, worldPoint))) return true;

        return false;
    }

    // Where a bought segment's false wall stood is the store's floor too (whether or not the area boxes reach
    // its middle from both sides, which left a strip you couldn't place on).
    private bool InFalseWall(int segment, Vector3 worldPoint)
    {
        foreach (var box in FalseWallBoxes(segment))
            if (BoxContains(box, worldPoint)) return true;
        return false;
    }

    private Dictionary<int, BoxCollider[]> falseWallBoxes;

    // A segment's false walls' solid boxes (looked up once: Contains is called a lot).
    private BoxCollider[] FalseWallBoxes(int segment)
    {
        falseWallBoxes ??= new Dictionary<int, BoxCollider[]>();
        if (falseWallBoxes.TryGetValue(segment, out var found)) return found;
        var list = new List<BoxCollider>();
        var walls = segments[segment].falseWalls;
        if (walls != null)
            foreach (var w in walls)
                if (w != null)
                    foreach (var box in w.GetComponentsInChildren<BoxCollider>(true))
                        if (!box.isTrigger) list.Add(box);
        return falseWallBoxes[segment] = list.ToArray();
    }

    /// <summary>True if the point is in this plot's footprint, bought or not.</summary>
    public bool ContainsIncludingUnpurchased(Vector3 worldPoint)
    {
        if (Contains(worldPoint)) return true;
        for (int i = 0; i < SegmentCount; i++)
            if (segments[i].Contains(worldPoint)) return true;
        return false;
    }

    /// <summary>Point-in-box test that works on disabled colliders (used by plots and docks).</summary>
    public static bool BoxContains(BoxCollider box, Vector3 worldPoint)
    {
        if (box == null) return false;
        Vector3 local = box.transform.InverseTransformPoint(worldPoint) - box.center;
        Vector3 half = box.size * 0.5f;
        return Mathf.Abs(local.x) <= half.x && Mathf.Abs(local.y) <= half.y && Mathf.Abs(local.z) <= half.z;
    }

    /* ========================= SERVER ========================= */

    /// <summary>Server only. Use MallManager's purchase methods rather than calling this directly.</summary>
    public void ServerSetOwner(ulong teamId)
    {
        if (!IsServer) return;
        // A new owner starts this store's profit, perk points and perks over.
        if (ownerTeamId.Value != teamId && ProgressionManager.Instance != null) ProgressionManager.Instance.ServerForgetStore(plotId);
        if (ownerTeamId.Value != teamId) customName.Value = default; // a new owner names it themselves
        ownerTeamId.Value = teamId;
    }

    /// <summary>Server only. Ends any edit session, clears the owner and rebuilds the false walls.</summary>
    public void ServerRelease()
    {
        if (!IsServer) return;
        ServerSetEditor(NoOwner);
        if (ProgressionManager.Instance != null) ProgressionManager.Instance.ServerForgetStore(plotId);
        customName.Value = default;
        ownerTeamId.Value = NoOwner;
        purchasedSegments.Value = 0;
        closedByOwner.Value = false;
        frontOverrides.Clear(); // storefront goes back to how the scene placed it
        builtWalls.Clear();     // and built walls come down
        storePrices.Clear();    // and the price list goes
    }

    /// <summary>
    /// Server only. Open or close the store (doors shown while closed). Use
    /// MallManager.ServerTrySetStoreClosed / RequestSetStoreClosedServerRpc rather than calling
    /// this directly, so ownership is checked.
    /// </summary>
    public void ServerSetClosed(bool closed)
    {
        if (!IsServer) return;
        closedByOwner.Value = closed;
    }

    /* ========================= STORE PRICES ========================= */

    /// <summary>A price set for every one of a product in the store.</summary>
    public struct StorePrice : INetworkSerializeByMemcpy, IEquatable<StorePrice>
    {
        public int itemId;
        public int cents;
        public int loose; // 1 = loose items (e.g. whole crates), 0 = on shelves and racks

        public bool Equals(StorePrice o) => itemId == o.itemId && cents == o.cents && loose == o.loose;
        public override bool Equals(object obj) => obj is StorePrice o && Equals(o);
        public override int GetHashCode() => (itemId * 397 ^ cents) * 2 + loose;
    }

    private NetworkList<StorePrice> storePrices;

    /// <summary>The store-wide price for a product on shelves (loose false) or as loose items (true).</summary>
    public bool TryGetStorePrice(int itemId, bool loose, out int cents)
    {
        cents = 0;
        if (storePrices == null) return false;
        int l = loose ? 1 : 0;
        foreach (var p in storePrices.Each())
            if (p.itemId == itemId && p.loose == l) { cents = p.cents; return cents > 0; }
        return false;
    }

    /// <summary>Server: set (or with 0, remove) the store-wide price for a product.</summary>
    public void ServerSetStorePrice(int itemId, bool loose, int cents)
    {
        if (!IsServer || itemId == 0) return;
        int l = loose ? 1 : 0;
        for (int i = 0; i < storePrices.Count; i++)
        {
            if (storePrices[i].itemId != itemId || storePrices[i].loose != l) continue;
            if (cents > 0) storePrices[i] = new StorePrice { itemId = itemId, cents = cents, loose = l };
            else storePrices.RemoveAt(i);
            return;
        }
        if (cents > 0) storePrices.Add(new StorePrice { itemId = itemId, cents = cents, loose = l });
    }

    /// <summary>The store-wide price for a product at this spot, if it's in a store that has one.</summary>
    public static bool TryGetStorePriceAt(Vector3 point, int itemId, bool loose, out int cents)
    {
        cents = 0;
        var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotAt(point) : null;
        return plot != null && plot.TryGetStorePrice(itemId, loose, out cents);
    }

    /* ========================= BUILT WALLS ========================= */

    private NetworkList<BuiltWall> builtWalls;
    private Transform builtWallRoot;
    private int nextWallId = 1; // server

    public int BuiltWallCount => builtWalls != null ? builtWalls.Count : 0;
    public BuiltWall GetBuiltWall(int index) => builtWalls[index];

    /// <summary>World height of this store's floor (bottom of its space).</summary>
    public float FloorHeight => GetWorldBounds().min.y;

    /// <summary>Height of a full wall: from the floor to the top of the store's space.</summary>
    public float FullWallHeight => Mathf.Max(0.5f, GetEditCutHeight() - FloorHeight);

    /// <summary>
    /// Height from the floor to the store's actual ceiling (meters): rays straight up from a few points
    /// across each of its areas, skipping things in the store (items, stock, players, built walls). The
    /// highest first hit wins, so a ceiling light over one point doesn't pull it down. Nothing above:
    /// the store's top (Full Wall Height). Worked out again when a segment is bought.
    /// </summary>
    public float CeilingHeight
    {
        get
        {
            int key = 1;
            for (int i = 0; i < SegmentCount; i++) if (IsSegmentPurchased(i)) key = key * 31 + i + 1;
            if (ceilingKey == key && ceilingCached > 0f) return ceilingCached;
            ceilingKey = key;
            ceilingCached = FindCeilingHeight();
            return ceilingCached;
        }
    }

    private int ceilingKey = int.MinValue;
    private float ceilingCached = -1f;
    private static readonly RaycastHit[] CeilingHits = new RaycastHit[16];
    private static readonly List<Bounds> CeilingAreas = new();

    private float FindCeilingHeight()
    {
        float floor = FloorHeight, top = GetEditCutHeight();
        int skip = 0;
        foreach (var n in new[] { "Ignore Raycast", "Pickup", "Interactable", "Player", "storeplots", ShelfStockLayer.Name })
        {
            int l = LayerMask.NameToLayer(n);
            if (l >= 0) skip |= 1 << l;
        }
        int mask = Physics.DefaultRaycastLayers & ~skip;
        float best = -1f;
        CeilingAreas.Clear();
        GetAreaBounds(CeilingAreas);
        foreach (var b in CeilingAreas)
            for (int ix = 0; ix < 3; ix++)
                for (int iz = 0; iz < 3; iz++)
                {
                    var from = new Vector3(Mathf.Lerp(b.min.x, b.max.x, 0.2f + 0.3f * ix), floor + 0.3f,
                                           Mathf.Lerp(b.min.z, b.max.z, 0.2f + 0.3f * iz));
                    int n = Physics.RaycastNonAlloc(from, Vector3.up, CeilingHits, top - from.y + 2f, mask,
                                                    QueryTriggerInteraction.Ignore);
                    float first = float.MaxValue;
                    for (int i = 0; i < n; i++)
                    {
                        var c = CeilingHits[i].collider;
                        if (c.GetComponentInParent<BuiltWallPiece>() != null) continue; // our own walls
                        if (c.GetComponentInParent<ItemPickupNet>() != null || c.GetComponentInParent<StockContainer>() != null)
                            continue; // things placed in the store
                        first = Mathf.Min(first, CeilingHits[i].point.y);
                    }
                    if (first < float.MaxValue) best = Mathf.Max(best, first);
                }
        if (best < 0f) return FullWallHeight;
        return Mathf.Clamp(best - floor, 0.5f, FullWallHeight);
    }

    /// <summary>Height of a full built wall here (BuiltWallSettings' Full Height, no taller than the store).</summary>
    public float BuiltWallFullHeight =>
        BuiltWallSettings.Instance != null ? BuiltWallSettings.Instance.FullHeightFor(this) : FullWallHeight;

    /// <summary>
    /// Can a wall go from a to b (both on the floor)? Checks the length, both ends and the middle
    /// are inside the store, and the wall limit. Doesn't check money.
    /// </summary>
    public bool CanBuildWall(Vector3 a, Vector3 b, out string reason)
    {
        reason = null;
        var settings = BuiltWallSettings.Instance;
        if (settings == null || settings.WallPrefab == null) { reason = "No wall prefab set"; return false; }
        Vector3 flat = b - a;
        flat.y = 0f;
        if (flat.magnitude < settings.MinLength - 1e-3f) { reason = "Too short"; return false; }

        Vector3 up = Vector3.up * 0.1f; // just above the floor, so floor-level points count as inside
        if (!Contains(a + up) || !Contains(b + up) || !Contains((a + b) * 0.5f + up)) { reason = "Outside the store"; return false; }
        return true;
    }

    /// <summary>What building a wall from a to b will really do (see PlanWall).</summary>
    public struct WallPlan
    {
        public Vector3 a, b;        // the wall that will stand: the new one joined with walls it runs into
        public float addedLength;   // the new part (what's paid for)
        public List<int> joins;     // existing walls it takes in (replaced by the joined wall)
    }

    /// <summary>
    /// Built walls never overlap. A new wall drawn along the same line as existing walls (over them,
    /// through them, or carrying one on) joins them into one wall; only the new length is paid for.
    /// Fails if it would lie over a wall of another height, or squeeze alongside one (parallel, closer
    /// than a wall's thickness), or adds nothing. Walls crossing at an angle are fine.
    /// </summary>
    public bool PlanWall(Vector3 a, Vector3 b, float height, out WallPlan plan, out string reason)
    {
        plan = new WallPlan { a = a, b = b, joins = new List<int>() };
        reason = null;
        var settings = BuiltWallSettings.Instance;
        if (settings == null) { reason = "No wall settings"; return false; }

        Vector3 dir = Flat(b - a);
        if (dir == Vector3.zero) { reason = "Too short"; return false; }
        float length = Flat(b - a, false).magnitude;
        static float Cross2(Vector3 x, Vector3 y) => x.x * y.z - x.z * y.x;
        const float tol = 0.01f;

        float lo = 0f, hi = length, covered = 0f;
        foreach (var w in builtWalls.Each())
        {
            Vector3 d = Flat(w.b - w.a);
            if (d == Vector3.zero || Mathf.Abs(Cross2(d, dir)) > 0.01f) continue; // crossing: fine

            float t1 = Vector3.Dot(Flat(w.a - a, false), dir), t2 = Vector3.Dot(Flat(w.b - a, false), dir);
            float wlo = Mathf.Min(t1, t2), whi = Mathf.Max(t1, t2);
            bool overlaps = whi > tol && wlo < length - tol; // shares some length
            bool touches = whi > -tol && wlo < length + tol; // or meets end to end
            float offset = Mathf.Abs(Cross2(dir, Flat(w.a - a, false)));

            if (offset > 0.01f)
            {
                if (overlaps && offset < settings.Thickness - 0.005f) { reason = "Too close to another wall"; return false; }
                continue;
            }
            if (!touches) continue;
            if (Mathf.Abs(w.height - height) > 0.01f)
            {
                if (overlaps) { reason = "A wall of another height is already there"; return false; }
                continue; // different heights meeting end to end stay separate walls
            }

            plan.joins.Add(w.id);
            lo = Mathf.Min(lo, wlo);
            hi = Mathf.Max(hi, whi);
            covered += Mathf.Max(0f, Mathf.Min(length, whi) - Mathf.Max(0f, wlo));
        }

        plan.addedLength = Mathf.Max(0f, length - covered);
        if (plan.addedLength < 0.01f) { reason = "There's already a wall here"; return false; }
        if (BuiltWallCount - plan.joins.Count + 1 > settings.MaxWallsPerStore) { reason = "Too many walls"; return false; }

        plan.a = a + dir * lo;
        plan.b = a + dir * hi;
        plan.a.y = a.y;
        plan.b.y = a.y;
        return true;
    }

    /// <summary>Server: build a planned wall, taking in the walls it joins. Returns the new wall's id.</summary>
    public int ServerBuildPlannedWall(WallPlan plan, float height)
    {
        if (!IsServer) return 0;
        // Joined walls keep the first one's paint and wall kits (the others' kits go back in boxes).
        byte paint = 0, kitRight = 0, kitLeft = 0;
        ushort kitShare = 0;
        bool first = true;
        Vector3 dir = Flat(plan.b - plan.a);
        foreach (int id in plan.joins)
        {
            if (!ServerRemoveWall(id, out var old)) continue;
            if (!first)
            {
                // (A piece of the same kitted wall coming back together: its share of the box stays on.)
                if (old.kitShare == 0 || old.kitShare != kitShare) ServerReturnWallKits(old);
                continue;
            }
            first = false;
            paint = old.paint;
            bool same = Vector3.Dot(Flat(old.b - old.a), dir) >= 0f; // drawn the other way: its sides swap
            kitRight = same ? old.kitRight : old.kitLeft;
            kitLeft = same ? old.kitLeft : old.kitRight;
            kitShare = old.kitShare;
        }
        return ServerAddWall(plan.a, plan.b, height, paint, kitRight, kitLeft, kitShare);
    }

    /// <summary>
    /// Built walls: the store's edge usually isn't on the wall grid, so an end that lands within half a
    /// grid step of it (just inside or just outside) is slid along the wall onto the edge. The wall
    /// keeps its line, so the grid stays as predictable as before; only those ends change.
    /// </summary>
    public void FitWallToEdges(ref Vector3 a, ref Vector3 b)
    {
        var settings = BuiltWallSettings.Instance;
        if (settings == null) return;
        Vector3 dir = Flat(b - a);
        if (dir == Vector3.zero) return;
        float length = Flat(b - a, false).magnitude;
        float reach = settings.GridSize * 0.5f + 0.01f;
        const float inset = 0.002f; // a hair inside, so the end still counts as in the store

        // Where the line through the wall is inside the store, as distances from a.
        var spans = new List<Vector2>();
        Vector3 origin = a + Vector3.up * 0.1f;
        foreach (var box in baseAreas) AddLineSpan(box, origin, dir, spans);
        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i))
                foreach (var box in segments[i].Areas) AddLineSpan(box, origin, dir, spans);
        if (spans.Count == 0) return;
        spans.Sort((p, q) => p.x.CompareTo(q.x));
        var merged = new List<Vector2> { spans[0] };
        for (int i = 1; i < spans.Count; i++)
        {
            var last = merged[merged.Count - 1];
            if (spans[i].x <= last.y + 0.01f) merged[merged.Count - 1] = new Vector2(last.x, Mathf.Max(last.y, spans[i].y));
            else merged.Add(spans[i]);
        }

        // The stretch of store the wall's middle is in.
        float mid = length * 0.5f;
        foreach (var span in merged)
        {
            if (mid < span.x || mid > span.y) continue;
            Vector3 start = a;
            if (Mathf.Abs(span.x) < reach) a = start + dir * (span.x + inset);
            if (Mathf.Abs(span.y - length) < reach) b = start + dir * (span.y - inset);
            return;
        }
    }

    // Where a flat line (origin + dir × s) is inside a box, as an s range.
    private static void AddLineSpan(BoxCollider box, Vector3 origin, Vector3 dir, List<Vector2> into)
    {
        if (box == null) return;
        Vector3 lp = box.transform.InverseTransformPoint(origin) - box.center;
        Vector3 ld = box.transform.InverseTransformVector(dir);
        Vector3 half = box.size * 0.5f;
        float lo = float.NegativeInfinity, hi = float.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            if (Mathf.Abs(ld[i]) < 1e-6f)
            {
                if (Mathf.Abs(lp[i]) > half[i]) return;
                continue;
            }
            float t1 = (-half[i] - lp[i]) / ld[i], t2 = (half[i] - lp[i]) / ld[i];
            lo = Mathf.Max(lo, Mathf.Min(t1, t2));
            hi = Mathf.Min(hi, Mathf.Max(t1, t2));
        }
        if (lo <= hi) into.Add(new Vector2(lo, hi));
    }

    /// <summary>Is a point in the store, or within Reach meters of it?</summary>
    public bool IsInsideOrNear(Vector3 worldPoint, float reach) => Contains(worldPoint) || DistanceToSpace(worldPoint) <= reach;

    /// <summary>Server: add a wall (checks done by the caller). Returns its id.</summary>
    public int ServerAddWall(Vector3 a, Vector3 b, float height, byte paint = 0, byte kitRight = 0, byte kitLeft = 0,
                             ushort kitShare = 0)
    {
        if (!IsServer) return 0;
        int id = nextWallId++;
        builtWalls.Add(new BuiltWall { id = id, a = a, b = b, height = height, paint = paint, kitRight = kitRight, kitLeft = kitLeft,
                                       kitShare = kitRight != 0 || kitLeft != 0 ? kitShare : (ushort)0 });
        return id;
    }

    /* ---- wall kits on built walls (a kit replaces the whole wall: both faces) ---- */

    /// <summary>The kit on a built wall, 0 = plain. (Both faces get it; kept per face in the data.)</summary>
    public int GetBuiltWallKit(int id) => TryGetBuiltWallById(id, out var w) ? (w.kitRight != 0 ? w.kitRight : w.kitLeft) : 0;

    public string GetBuiltWallKitName(int id)
    {
        int kit = GetBuiltWallKit(id);
        return kit != 0 && FrontWallCatalog.TryGet(kit, out var m) ? m.DisplayName : "plain wall";
    }

    /// <summary>Host: put a kit up on a built wall, both faces (0: take it down). False if nothing changed.</summary>
    public bool ServerTrySetBuiltWallKit(int id, int moduleId)
    {
        if (!IsServer || moduleId < 0 || moduleId > 255) return false;
        if (moduleId != 0 && (!FrontWallCatalog.TryGet(moduleId, out var m) || !m.OnStoreWalls)) return false;
        for (int i = 0; i < builtWalls.Count; i++)
        {
            if (builtWalls[i].id != id) continue;
            var w = builtWalls[i];
            if (w.kitRight == moduleId && w.kitLeft == moduleId) return false;
            w.kitRight = w.kitLeft = (byte)moduleId;
            w.kitShare = 0; // (its own kit now: a new box, or none)
            builtWalls[i] = w;
            return true;
        }
        return false;
    }

    /// <summary>Host: the kit(s) on a built wall go back in boxes beside it (one box for a kit on both faces).</summary>
    public void ServerReturnWallKits(BuiltWall w)
    {
        if (!IsServer) return;
        // Split from a kitted wall: the one box goes back with the last piece that has it.
        if (w.kitShare != 0)
            foreach (var other in builtWalls.Each())
                if (other.id != w.id && other.kitShare == w.kitShare && (other.kitRight != 0 || other.kitLeft != 0)) return;
        for (int side = 0; side < 2; side++)
        {
            int kit = w.KitOn(side);
            if (side == 1 && kit == w.kitRight) continue; // (the same kit: one box)
            if (kit != 0 && FrontWallKit.TryFindKitItem(kit, out var item))
                ServerQueueBoxOnSave(item.id, 0, BuiltWallFaceMiddle(w, side, 0.6f));
        }
    }

    // A point beside the middle of a built wall's face (out from it by Out meters), on the floor.
    private static Vector3 BuiltWallFaceMiddle(BuiltWall w, int side, float outward)
    {
        Vector3 d = Flat(w.b - w.a);
        Vector3 right = new(d.z, 0f, -d.x);
        var settings = BuiltWallSettings.Instance;
        float half = settings != null ? settings.Thickness * 0.5f : 0.075f;
        return (w.a + w.b) * 0.5f + right * ((side == 0 ? 1f : -1f) * (half + outward));
    }

    /// <summary>Server: paint a built wall. False if there's no such wall.</summary>
    public bool ServerPaintWall(int id, byte paint)
    {
        if (!IsServer || !PaintPalette.IsValid(paint)) return false;
        for (int i = 0; i < builtWalls.Count; i++)
        {
            if (builtWalls[i].id != id) continue;
            var w = builtWalls[i];
            w.paint = paint;
            builtWalls[i] = w;
            return true;
        }
        return false;
    }

    /// <summary>Server: remove a wall by id. Returns false if there's no such wall.</summary>
    public bool ServerRemoveWall(int id, out BuiltWall removed)
    {
        removed = default;
        if (!IsServer) return false;
        for (int i = 0; i < builtWalls.Count; i++)
        {
            if (builtWalls[i].id != id) continue;
            removed = builtWalls[i];
            builtWalls.RemoveAt(i);
            return true;
        }
        return false;
    }

    public bool TryGetBuiltWallById(int id, out BuiltWall wall)
    {
        foreach (var w in builtWalls.Each())
            if (w.id == id) { wall = w; return true; }
        wall = default;
        return false;
    }

    /// <summary>A stretch of one built wall, in meters from its start (a).</summary>
    public struct WallSpan
    {
        public BuiltWall wall;
        public float from, to;

        public Vector3 Dir => Flat(wall.b - wall.a);
        public Vector3 From => wall.a + Dir * from;
        public Vector3 To => wall.a + Dir * to;
        public float Length => to - from;
        /// <summary>The whole wall.</summary>
        public static WallSpan Whole(BuiltWall w) => new() { wall = w, from = 0f, to = w.Length };
    }

    /// <summary>
    /// The parts of built walls that lie along the line from a to b (same direction, on the same line),
    /// i.e. what erasing along that line takes away. A leftover shorter than the shortest wall allowed
    /// goes too.
    /// </summary>
    public void GetEraseSpans(Vector3 a, Vector3 b, List<WallSpan> into)
    {
        into.Clear();
        var settings = BuiltWallSettings.Instance;
        if (settings == null) return;
        Vector3 e = Flat(b - a);
        if (e == Vector3.zero) return;
        static float Cross2(Vector3 x, Vector3 y) => x.x * y.z - x.z * y.x;

        foreach (var w in builtWalls.Each())
        {
            Vector3 d = Flat(w.b - w.a);
            if (d == Vector3.zero || Mathf.Abs(Cross2(d, e)) > 0.01f) continue;          // not parallel
            if (Mathf.Abs(Cross2(d, Flat(a - w.a, false))) > settings.Thickness * 0.5f + 0.01f) continue; // not on its line

            float length = w.Length;
            float t1 = Vector3.Dot(Flat(a - w.a, false), d), t2 = Vector3.Dot(Flat(b - w.a, false), d);
            float from = Mathf.Max(0f, Mathf.Min(t1, t2)), to = Mathf.Min(length, Mathf.Max(t1, t2));
            if (to - from < 0.01f) continue;
            if (from < settings.MinLength) from = 0f;
            if (length - to < settings.MinLength) to = length;
            into.Add(new WallSpan { wall = w, from = from, to = to });
        }
    }

    /// <summary>
    /// Server: take away the parts of built walls along a to b (see GetEraseSpans); what's left of each
    /// wall stays as shorter walls. Returns the meters taken away and the refund owed.
    /// </summary>
    public float ServerEraseWalls(Vector3 a, Vector3 b, out int refund)
    {
        refund = 0;
        var settings = BuiltWallSettings.Instance;
        if (!IsServer || settings == null) return 0f;

        var spans = new List<WallSpan>();
        GetEraseSpans(a, b, spans);
        float meters = 0f;
        foreach (var span in spans)
        {
            if (!ServerRemoveWall(span.wall.id, out var w)) continue;
            bool half = w.height < BuiltWallFullHeight - 0.01f;
            Vector3 d = Flat(w.b - w.a);
            // What's left keeps its kits; a wall taken away whole gives its kits back.
            // (Both pieces keep the kit, sharing its one box: Kit Share.)
            ushort share = w.kitShare != 0 ? w.kitShare : (ushort)Mathf.Max(1, w.id & 0xFFFF);
            if (span.from > 0f) ServerAddWall(w.a, w.a + d * span.from, w.height, w.paint, w.kitRight, w.kitLeft, share);
            if (span.to < w.Length) ServerAddWall(w.a + d * span.to, w.b, w.height, w.paint, w.kitRight, w.kitLeft, share);
            if (span.from <= 0f && span.to >= w.Length) ServerReturnWallKits(w);
            meters += span.Length;
            refund += settings.GetRefund(span.Length, half);
        }
        return meters;
    }

    private void OnBuiltWallsChanged(NetworkListEvent<BuiltWall> change) => RebuildBuiltWalls();

    // Every machine builds the wall objects itself from the list. They go under an unscaled holder
    // (not under the store, which may be scaled) so they keep their exact size.
    private void RebuildBuiltWalls()
    {
        if (builtWallRoot != null)
            for (int i = builtWallRoot.childCount - 1; i >= 0; i--)
            {
                // Switched off first: Destroy waits for the end of the frame, and until then the old wall
                // would still count as holding the windows and doors that were in it.
                var old = builtWallRoot.GetChild(i).gameObject;
                old.SetActive(false);
                Destroy(old);
            }

        var settings = BuiltWallSettings.Instance;
        if (builtWalls.Count == 0 || settings == null || settings.WallPrefab == null) return;
        if (builtWallRoot == null) builtWallRoot = new GameObject($"[Built Walls] {displayName}").transform;

        float half = settings.Thickness * 0.5f;
        foreach (var w in builtWalls.Each())
        {
            // Where exactly one other wall of the same height meets an end, both are cut at an angle so
            // the corner is clean on both sides. Elsewhere the end reaches half a thickness past its
            // point, which closes T-joins and straight corners.
            bool mitreA = TryGetMitre(w, true, out float slopeA);
            bool mitreB = TryGetMitre(w, false, out float slopeB);
            settings.GetWallPose(w.a, w.b, w.height, mitreA ? 0f : half, mitreB ? 0f : half,
                                 out Vector3 pos, out Quaternion rot, out Vector3 scale);
            var go = Instantiate(settings.WallPrefab, pos, rot, builtWallRoot);
            go.transform.localScale = scale;
            go.name = $"Built Wall {w.id}";
            var piece = go.AddComponent<BuiltWallPiece>();
            piece.Plot = this;
            piece.WallId = w.id;
            // Windows and doors can go in built walls too.
            if (!go.TryGetComponent<CuttableWall>(out var cuttable)) cuttable = go.AddComponent<CuttableWall>();
            cuttable.Plot = this;
            cuttable.SetEndSlopes(mitreA ? slopeA : 0f, mitreB ? slopeB : 0f);
            cuttable.SetPaint(w.paint);
            // Wall kits on its faces: built now, and again whenever windows or doors cut it.
            if (w.kitRight != 0 || w.kitLeft != 0)
            {
                var kits = go.AddComponent<BuiltWallKits>();
                kits.Set(this, w, cuttable);
                // (The wall's own box stays drawn: it fills the middle between the two faces' kits, where a
                // kit thinner than half the wall would leave a dark gap, and caps the wall's ends.)
            }
        }
        PlaceWallPosts(settings);
    }

    // Posts where built walls with kits end: at each bend or joint, and at open ends, one post (the kit's Store
    // Wall Post). Where several walls meet, the oldest kitted wall's kit picks the post.
    private void PlaceWallPosts(BuiltWallSettings settings)
    {
        var ends = new List<(Vector3 p, BuiltWall w, bool atA)>();
        foreach (var w in builtWalls.Each())
        {
            ends.Add((w.a, w, true));
            ends.Add((w.b, w, false));
        }
        var done = new bool[ends.Count];
        for (int i = 0; i < ends.Count; i++)
        {
            if (done[i]) continue;
            // Every wall end at this spot.
            BuiltWall? pick = null;
            WallModule post = null;
            bool pickAtA = false;
            for (int j = i; j < ends.Count; j++)
            {
                if (done[j] || Flat(ends[j].p - ends[i].p, false).sqrMagnitude > 0.0004f) continue;
                done[j] = true;
                var w = ends[j].w;
                if (pick.HasValue && pick.Value.id < w.id) continue;
                WallModule m = null;
                for (int side = 0; side < 2 && m == null; side++)
                    if (w.KitOn(side) != 0 && FrontWallCatalog.TryGet(w.KitOn(side), out var k) && k.StoreWallPost != null) m = k;
                if (m == null) continue;
                pick = w;
                post = m;
                pickAtA = ends[j].atA;
            }
            if (!pick.HasValue) continue;
            var pw = pick.Value;
            Vector3 dir = Flat(pickAtA ? pw.b - pw.a : pw.a - pw.b); // into the wall from this end
            if (dir == Vector3.zero) continue;
            var go = Instantiate(post.StoreWallPost, ends[i].p, Quaternion.LookRotation(dir, Vector3.up), builtWallRoot);
            go.name = $"Wall Post ({post.DisplayName})";
            foreach (var c in go.GetComponentsInChildren<Collider>(true)) Destroy(c);
            // Stretched to the wall's height, standing on the floor at the end.
            var renderers = go.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0) continue;
            Bounds b = renderers[0].bounds;
            foreach (var r in renderers) b.Encapsulate(r.bounds);
            if (b.size.y > 1e-3f)
            {
                var s = go.transform.localScale;
                s.y *= pw.height / b.size.y;
                go.transform.localScale = s;
                b = renderers[0].bounds;
                foreach (var r in renderers) b.Encapsulate(r.bounds);
            }
            Vector3 at = ends[i].p;
            go.transform.position += new Vector3(at.x - b.center.x, at.y - b.min.y, at.z - b.center.z);
            foreach (var r in renderers) PaintPalette.Apply(r, -1, pw.paint);
            foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = builtWallRoot.gameObject.layer;
        }
    }

    /// <summary>
    /// A wall kit along one face of a built wall: like a store wall's (BuildKitRow), the face's whole length,
    /// cut around its windows and doors. No colliders: the wall itself is still what you bump into, hang
    /// things on and put windows in.
    /// </summary>
    public GameObject BuildBuiltWallKit(BuiltWall w, int side, CuttableWall cuttable)
    {
        int id = w.KitOn(side);
        var settings = BuiltWallSettings.Instance;
        if (id == 0 || settings == null || !FrontWallCatalog.TryGet(id, out var prefab)) return null;
        Vector3 d = Flat(w.b - w.a);
        if (d == Vector3.zero) return null;
        Vector3 outward = new Vector3(d.z, 0f, -d.x) * (side == 0 ? 1f : -1f);
        Quaternion facing = Quaternion.LookRotation(outward, Vector3.up);
        Vector3 along = facing * Vector3.right;
        float floorY = (w.a.y + w.b.y) * 0.5f;
        Vector3 back = (w.a + w.b) * 0.5f + outward * (settings.Thickness * 0.5f);
        back.y = floorY + w.height * 0.5f;
        float length = w.Length;

        // Its openings, in the kit's wall space (x along from the middle, y world height).
        var holes = new List<Rect>();
        if (cuttable != null)
            foreach (var h in cuttable.Openings)
            {
                Vector3 p0 = cuttable.FromWall(h.xMin, h.yMin), p1 = cuttable.FromWall(h.xMax, h.yMax);
                float u0 = Vector3.Dot(p0 - back, along), u1 = Vector3.Dot(p1 - back, along);
                holes.Add(Rect.MinMaxRect(Mathf.Min(u0, u1), Mathf.Min(p0.y, p1.y), Mathf.Max(u0, u1), Mathf.Max(p0.y, p1.y)));
            }
        // Its ends: at a corner with one other wall, on past the corner and cut at the angle that halves it (the
        // two kits meet like a picture frame); straight on into another wall, flush; anywhere else (an open end, a
        // T), half the wall's thickness on, over the end of the wall's box.
        float half = settings.Thickness * 0.5f;
        var corners = new List<Plane>();
        var how = new string[2];
        float ExtensionAt(bool atStart)
        {
            if (TryGetCornerPlane(w, atStart, out Plane plane)) { corners.Add(plane); how[atStart ? 0 : 1] = "corner (cut at an angle)"; return half * 3.2f; }
            bool flush = TryGetMitre(w, atStart, out _);
            how[atStart ? 0 : 1] = flush ? "straight on (flush)" : $"open end or T ({JoinsAt(w, atStart)} walls meet there)";
            return flush ? 0f : half;
        }
        float uA = Vector3.Dot(Flat(w.a - back, false), along), uB = Vector3.Dot(Flat(w.b - back, false), along);
        float extA = ExtensionAt(true), extB = ExtensionAt(false);
        float uMin = uA < uB ? uA - extA : uB - extB, uMax = uA < uB ? uB + extB : uA + extA;
        // (2 mm taller than the wall, a millimeter above and below: its box's top never shows through the kit.)
        var root = BuildKitRow(prefab, back, facing, uMin, uMax, w.height + 0.002f, holes,
                               cuttable != null ? cuttable.gameObject.layer : 0, $"{prefab.name} ({displayName} built wall {w.id} {(side == 0 ? "right" : "left")})",
                               settings.Thickness * 0.5f);
        if (root == null) return null;
        // Its colliders go (the wall's box is what you hit), but not its No Place Areas (wall items keep off those).
        foreach (var c in root.GetComponentsInChildren<Collider>(true))
            if (!c.TryGetComponent<NoPlaceArea>(out _)) Destroy(c);
        var cuts = new List<string>();
        foreach (var cornerPlane in corners) cuts.Add(MeshPlaneClip.ClipAll(root, cornerPlane));
        if (loggedKitEnds.Add((w.id, side)))
            Debug.Log($"[Wall kits] {displayName} built wall {w.id} ({(side == 0 ? "right" : "left")} side, '{prefab.name}'): " +
                      $"end A {how[0]}, end B {how[1]}" + (cuts.Count > 0 ? $"; corner cuts: {string.Join(" / ", cuts)}" : ""), root);
        // The wall's color on the kit's first paint part; its other parts (trim) keep their own colors.
        foreach (Transform tile in root.transform)
        {
            var zones = FrontZonesOf(tile.gameObject);
            if (zones.Count == 0) foreach (var r in tile.GetComponentsInChildren<Renderer>(true)) PaintPalette.Apply(r, -1, w.paint);
            else for (int i = 0; i < zones.Count; i++) zones[i].Apply(i == 0 ? w.paint : (byte)0);
        }
        return root;
    }

    /// <summary>
    /// Built walls: should this end be cut at an angle to meet the wall joined to it? Only when exactly
    /// one other wall of the same height ends at the same point. Slope: how far along the wall the end
    /// moves per meter across it (across = the wall's right side, Cross(up, a to b)).
    /// </summary>
    private bool TryGetMitre(BuiltWall w, bool atStart, out float slope)
    {
        slope = 0f;
        Vector3 p = atStart ? w.a : w.b;
        Vector3 dir = Flat(w.b - w.a);
        if (dir == Vector3.zero) return false;

        Vector3 into = Vector3.zero;
        int found = 0;
        foreach (var o in builtWalls.Each())
        {
            if (o.id == w.id) continue;
            bool atA = Flat(o.a - p, false).sqrMagnitude < 0.0004f;
            bool atB = !atA && Flat(o.b - p, false).sqrMagnitude < 0.0004f;
            if (!atA && !atB) continue;
            found++;
            if (Mathf.Abs(o.height - w.height) > 0.01f) return false;
            into = Flat(atA ? o.b - o.a : o.a - o.b);
        }
        if (found != 1 || into == Vector3.zero) return false;

        Vector3 dA = atStart ? dir : -dir;          // from the corner into this wall
        Vector3 across = new(dir.z, 0f, -dir.x);    // Cross(up, dir)
        Vector3 sum = dA + into;
        if (sum.sqrMagnitude < 1e-6f) return true;  // straight on: flat ends meet flush

        Vector3 bis = sum.normalized;
        static float Cross2(Vector3 x, Vector3 y) => x.x * y.z - x.z * y.x;
        float denom = Cross2(bis, dA);
        if (Mathf.Abs(denom) < 1e-4f) return false; // folds back on itself
        // A point "w" across this wall meets the other wall on the line that halves the corner.
        float along = -Cross2(bis, across) / denom;
        slope = Mathf.Clamp(atStart ? along : -along, -3f, 3f);
        return true;
    }

    /// <summary>
    /// A built wall's end at a corner with exactly one other wall (same height, not straight on): the plane its
    /// wall kit is cut along there, upright through the corner along the line that halves it, facing into this
    /// wall (what's in front of it stays).
    /// </summary>
    private bool TryGetCornerPlane(BuiltWall w, bool atStart, out Plane plane)
    {
        plane = default;
        Vector3 p = atStart ? w.a : w.b;
        Vector3 dir = Flat(w.b - w.a);
        if (dir == Vector3.zero) return false;
        Vector3 into = Vector3.zero;
        int found = 0;
        foreach (var o in builtWalls.Each())
        {
            if (o.id == w.id) continue;
            bool atA = Flat(o.a - p, false).sqrMagnitude < 0.0004f;
            bool atB = !atA && Flat(o.b - p, false).sqrMagnitude < 0.0004f;
            if (!atA && !atB) continue;
            found++;
            if (Mathf.Abs(o.height - w.height) > 0.01f) return false;
            into = Flat(atA ? o.b - o.a : o.a - o.b);
        }
        if (found != 1 || into == Vector3.zero) return false;
        Vector3 dA = atStart ? dir : -dir; // from the corner into this wall
        Vector3 sum = dA + into;
        if (sum.sqrMagnitude < 1e-4f) return false;                   // straight on
        if (Mathf.Abs(Vector3.Dot(dA, into)) > 0.999f) return false;  // folds back on itself
        Vector3 bis = sum.normalized;
        Vector3 normal = Vector3.Cross(Vector3.up, bis);
        if (Vector3.Dot(normal, dA) < 0f) normal = -normal;
        plane = new Plane(normal, p);
        return true;
    }

    private static readonly HashSet<(int, int)> loggedKitEnds = new();

    // How many other built walls end where this one's end is.
    private int JoinsAt(BuiltWall w, bool atStart)
    {
        Vector3 p = atStart ? w.a : w.b;
        int n = 0;
        foreach (var o in builtWalls.Each())
            if (o.id != w.id && (Flat(o.a - p, false).sqrMagnitude < 0.0004f || Flat(o.b - p, false).sqrMagnitude < 0.0004f)) n++;
        return n;
    }

    private static Vector3 Flat(Vector3 v, bool normalize = true)
    {
        v.y = 0f;
        return normalize ? (v.sqrMagnitude > 1e-8f ? v.normalized : Vector3.zero) : v;
    }

    /* ========================= DOORS ========================= */

    /// <summary>
    /// Every door of this store: the Doors list plus the door of each storefront section's
    /// current module (original or one a player put in).
    /// </summary>
    private IEnumerable<GameObject> AllDoors()
    {
        if (doors != null)
            foreach (var d in doors)
                if (d != null) yield return d;

        // Doors players put in this store's walls that the store opens and shuts itself.
        foreach (var o in WallOpening.All)
            if (o != null && o.IsStoreDoor && !o.IsEditCopy && CuttableWall.HostOf(o)?.Plot == this)
                yield return o.gameObject;

        if (frontSlots == null) yield break;
        foreach (var slot in frontSlots)
        {
            GameObject shown = slot.replacement != null ? slot.replacement
                             : slot.original != null ? slot.original.gameObject : null;
            if (shown == null || !shown.TryGetComponent<WallModule>(out var wm) || wm.Door == null) continue;
            yield return wm.Door;
        }
    }

    /// <summary>
    /// Doors are shut while the store is for sale, closed or being renovated, and open while it's
    /// open. Doors with a DoorMotion animate open and shut; plain ones are shown (shut) or hidden (open).
    /// </summary>
    private void ApplyDoors()
    {
        bool shut = !HasOwner || closedByOwner.Value || IsRenovating;
        bool instant = !doorsApplied; // the first time (e.g. joining late), no animation
        doorsApplied = true;
        foreach (var d in AllDoors())
        {
            if (d.TryGetComponent<DoorMotion>(out var motion))
            {
                d.SetActive(true);
                motion.SetOpen(!shut, 1f, instant);
            }
            else d.SetActive(shut);
        }
    }

    private bool doorsApplied;

    /// <summary>
    /// The bounds of every way into this store that customers can walk through: its doors, and any
    /// doorway players put in its walls (with or without a door the store opens and shuts).
    /// </summary>
    public void GetDoorBounds(List<Bounds> into)
    {
        into.Clear();
        var seen = new HashSet<GameObject>();
        foreach (var d in AllDoors())
            if (d != null && seen.Add(d)) into.Add(WallModule.GeometryBounds(d)); // (a plain door is hidden while open: still its doorway)
        foreach (var o in WallOpening.All)
            if (o != null && o.IsDoor && !o.IsEditCopy && CuttableWall.HostOf(o)?.Plot == this && seen.Add(o.gameObject))
                into.Add(WallModule.GeometryBounds(o.gameObject));
    }

    /// <summary>A door was added to or taken out of this store: open or shut it to match the store.</summary>
    public void RefreshDoors()
    {
        if (IsSpawned) ApplyDoors();
    }

    /* ========================= WINDOWS AND DOORS ========================= */

    /// <summary>The store has front walls players put doors in (and so must keep one).</summary>
    public bool HasStorefrontWalls
    {
        get
        {
            if (storefrontWalls != null)
                foreach (var w in storefrontWalls) if (w != null) return true;
            // Front modules with flat panels count too.
            EnsureFrontSlots();
            foreach (var slot in frontSlots)
                if (slot.original != null && slot.original.GetComponentInChildren<CuttableWall>(true) != null) return true;
            return false;
        }
    }

    /// <summary>Is this item (at this pose) a door in one of this store's front walls?</summary>
    public bool IsStorefrontDoor(ItemDef def, Vector3 position, Quaternion rotation)
    {
        if (!WallOpening.TryGet(def, out var o) || !o.IsDoor) return false;
        var host = CuttableWall.HostOf(def, position, rotation);
        return host != null && host.Plot == this && host.IsStorefront;
    }

    /// <summary>Is this item (at this pose) a window or door in one of this store's walls?</summary>
    public bool IsOpeningInMyWall(ItemDef def, Vector3 position, Quaternion rotation)
    {
        var host = CuttableWall.HostOf(def, position, rotation);
        return host != null && host.Plot == this;
    }

    /// <summary>
    /// Could this window or door stay here? It must be in one of this store's walls with room around it
    /// (the editor's copies don't count, since they're the same items).
    /// </summary>
    public bool CanPlaceOpening(ItemDef def, Vector3 position, Quaternion rotation, out string reason)
    {
        reason = "Not in one of your store's walls";
        var host = CuttableWall.HostOf(def, position, rotation);
        if (host == null || host.Plot != this) return false;
        var shape = WallOpening.Measure(def, position, rotation);
        Vector3 c = host.ToWall(shape.center);
        var hole = new Rect(c.x - shape.size.x * 0.5f, c.y - shape.size.y * 0.5f, shape.size.x, shape.size.y);
        return host.CanFit(hole, null, true, out reason);
    }

    /// <summary>Is this position within range of one of the store's doors?</summary>
    public bool IsNearDoor(Vector3 position, float range)
    {
        float r2 = range * range;
        foreach (var d in AllDoors())
            if (WallModule.GeometryBounds(d).SqrDistance(position) <= r2) return true;
        return false;
    }

    /* ========================= FRONT WALL ========================= */

    private class FrontSlot
    {
        public WallModule original;    // the module placed in the scene
        public Vector3 anchor;         // middle of its mesh; replacements line up on this
        public GameObject replacement; // spawned locally when another module is chosen
        public int replacementId;
    }

    private List<FrontSlot> frontSlots;
    private NetworkList<byte> frontOverrides;

    /// <summary>Number of storefront sections this store has.</summary>
    public int FrontSlotCount { get { EnsureFrontSlots(); return frontSlots.Count; } }

    /// <summary>
    /// This store's storefront sections: the Front Walls list if it has any entries; otherwise,
    /// with Auto Find Front Walls on, every WallModule within Front Wall Reach that isn't closer
    /// to another store. Either way every machine numbers the sections the same way.
    /// </summary>
    private void EnsureFrontSlots()
    {
        if (frontSlots != null) return;
        frontSlots = new List<FrontSlot>();
        foreach (var (module, center) in FindFrontModules())
        {
            frontSlots.Add(new FrontSlot { original = module, anchor = center });
            MarkStorefrontPanels(module.gameObject);
        }
    }

    // A front module's flat panels (CuttableWalls) are this store's front wall: windows and doors go
    // in them, and the store needs a door in one of them.
    private void MarkStorefrontPanels(GameObject module)
    {
        foreach (var w in module.GetComponentsInChildren<CuttableWall>(true))
        {
            w.Plot = this;
            w.IsStorefront = true;
        }
    }

    private List<(WallModule module, Vector3 center)> FindFrontModules()
    {
        var result = new List<(WallModule module, Vector3 center)>();

        // Hand-picked list: use exactly these, in this order.
        if (frontWalls != null && frontWalls.Length > 0)
        {
            foreach (var m in frontWalls)
                if (m != null) result.Add((m, WallModule.GeometryBounds(m.gameObject).center));
        }
        else if (autoFindFrontWalls) result = AutoFindFrontModules();

        // Plain storefront walls (Storefront Walls, not inside a module) are sections too, so front wall
        // kits can replace them with no extra setup.
        if (storefrontWalls != null)
            foreach (var w in storefrontWalls)
            {
                if (w == null) continue;
                var module = w.GetComponentInParent<WallModule>(true);
                if (module == null) module = WallModule.MakeStartingWall(w.gameObject);
                if (result.Exists(r => r.module == module)) continue;
                result.Add((module, WallModule.GeometryBounds(module.gameObject).center));
            }
        return result;
    }

    private List<(WallModule module, Vector3 center)> AutoFindFrontModules()
    {
        var allPlots = FindObjectsByType<StorePlot>(FindObjectsSortMode.None);
        var claimed = new List<(WallModule module, Vector3 center)>();

        foreach (var m in FindObjectsByType<WallModule>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (m == null || m.IsReplacement) continue;
            if (IsListedByAnotherStore(m, allPlots)) continue;

            Vector3 center = WallModule.GeometryBounds(m.gameObject).center;
            float mine = DistanceToSpace(center);
            if (mine > frontWallReach) continue;

            bool closest = true;
            foreach (var other in allPlots)
            {
                if (other == this) continue;
                float theirs = other.DistanceToSpace(center);
                if (theirs < mine || (Mathf.Approximately(theirs, mine) && other.plotId < plotId))
                {
                    closest = false;
                    break;
                }
            }
            if (closest) claimed.Add((m, center));
        }

        claimed.Sort((a, b) =>
        {
            int c = Mathf.RoundToInt(a.center.x * 100f).CompareTo(Mathf.RoundToInt(b.center.x * 100f));
            if (c == 0) c = Mathf.RoundToInt(a.center.z * 100f).CompareTo(Mathf.RoundToInt(b.center.z * 100f));
            if (c == 0) c = Mathf.RoundToInt(a.center.y * 100f).CompareTo(Mathf.RoundToInt(b.center.y * 100f));
            return c;
        });

        return claimed;
    }

    private bool IsListedByAnotherStore(WallModule m, StorePlot[] allPlots)
    {
        foreach (var other in allPlots)
        {
            if (other == this || other.frontWalls == null) continue;
            foreach (var w in other.frontWalls)
                if (w == m) return true;
        }
        return false;
    }

    /// <summary>How far (meters) a point is from this store's space; 0 if inside.</summary>
    private float DistanceToSpace(Vector3 worldPoint)
    {
        float best = float.MaxValue;
        foreach (var box in baseAreas) best = Mathf.Min(best, DistanceToBox(box, worldPoint));
        if (segments != null)
            foreach (var seg in segments)
                if (seg != null)
                    foreach (var box in seg.Areas) best = Mathf.Min(best, DistanceToBox(box, worldPoint));
        return best;
    }

    private static float DistanceToBox(BoxCollider box, Vector3 worldPoint)
    {
        if (box == null) return float.MaxValue;
        Vector3 local = box.transform.InverseTransformPoint(worldPoint) - box.center;
        Vector3 half = box.size * 0.5f;
        Vector3 scale = box.transform.lossyScale;
        var outside = new Vector3(
            Mathf.Max(0f, Mathf.Abs(local.x) - half.x) * Mathf.Abs(scale.x),
            Mathf.Max(0f, Mathf.Abs(local.y) - half.y) * Mathf.Abs(scale.y),
            Mathf.Max(0f, Mathf.Abs(local.z) - half.z) * Mathf.Abs(scale.z));
        return outside.magnitude;
    }

    private void OnFrontOverridesChanged(NetworkListEvent<byte> e) => ApplyFrontWall();

    /// <summary>Make every storefront section show the module the synced state says.</summary>
    private void ApplyFrontWall()
    {
        EnsureFrontSlots();
        for (int i = 0; i < frontSlots.Count; i++)
            SetSlotVisual(i, i < frontOverrides.Count ? frontOverrides[i] : 0);
        ApplyDoors(); // a swapped-in doorway brings its own door
        ApplyFrontPaint();
    }

    /* ========================= PAINT ========================= */

    // One entry per painted (wall, part): wall << 16 | part << 8 | color. A wall: a storefront section (its
    // slot, whatever kit is in it) or a plain storefront wall (by its place in Storefront Walls). Every section
    // used to share its type's colors, so the whole front changed at once.
    private static int FrontPaintKey(int wall, int zone) => ((wall & 0xFFFF) << 16) | ((zone & 0xFF) << 8);
    private static int SlotWall(int slot) => 1 + slot;
    /// <summary>A store wall (wall panel) with a kit: its kit's parts past the first are painted on their own.</summary>
    public static int PanelWall(int index) => 0x4000 + (index & 0x3FFF);
    private int PlainWall(CuttableWall w)
    {
        int i = storefrontWalls != null ? System.Array.IndexOf(storefrontWalls, w) : -1;
        return 0x8000 + (i < 0 ? 0x7FFF : i);
    }

    /// <summary>
    /// The storefront's color for one paint part of one front wall type (0 = its own colors). Part 0 of a
    /// type with no PaintParts is the whole wall.
    /// </summary>
    public byte GetFrontPaint(int moduleId, int zone)
    {
        int key = FrontPaintKey(moduleId, zone);
        foreach (int e in frontPaints) if ((e & ~0xFF) == key) return (byte)(e & 0xFF);
        return 0;
    }
    /// <summary>The floor's paint color.</summary>
    public byte FloorPaint => floorPaint.Value;
    /// <summary>Does this store have a floor that can be painted?</summary>
    public bool HasPaintableFloor
    {
        get
        {
            if (floorRenderers != null) foreach (var r in floorRenderers) if (r != null) return true;
            return false;
        }
    }

    /// <summary>Is this object part of the store's paintable floor?</summary>
    public bool IsFloor(Transform t)
    {
        if (t == null || floorRenderers == null) return false;
        foreach (var r in floorRenderers)
            if (r != null && t.IsChildOf(r.transform)) return true;
        return false;
    }

    public void ServerPaintFront(int moduleId, int zone, byte id)
    {
        if (!IsServer || !PaintPalette.IsValid(id) || moduleId < 0 || moduleId > 0xFFFF || zone < 0 || zone > 0xFF) return;
        int key = FrontPaintKey(moduleId, zone);
        for (int i = 0; i < frontPaints.Count; i++)
            if ((frontPaints[i] & ~0xFF) == key)
            {
                if (id == 0) frontPaints.RemoveAt(i);
                else frontPaints[i] = key | id;
                return;
            }
        if (id != 0) frontPaints.Add(key | id);
    }

    /// <summary>
    /// The storefront paint part at a point on a storefront object: which front wall type and which of
    /// its PaintParts (the smallest one with a model there, so a pillar rather than the wall behind it).
    /// Name: the part's name for prompts ("" for a type with one part).
    /// </summary>
    public bool TryGetFrontZoneAt(Transform t, Vector3 point, out int moduleId, out int zone, out string name)
    {
        moduleId = 0;
        zone = 0;
        name = "";
        if (t == null) return false;

        GameObject shown;
        // (moduleId out: the wall's paint key, painted on its own.)
        if (TryGetFrontSlot(t, out int slot))
        {
            shown = GetFrontSlotShown(slot);
            moduleId = SlotWall(slot);
        }
        else
        {
            var wall = t.GetComponentInParent<CuttableWall>();
            if (wall == null || wall.Plot != this || !wall.IsStorefront) return false;
            shown = wall.gameObject;
            moduleId = PlainWall(wall);
        }
        if (shown == null) return false;

        // Every copy of the type in the section (tiles), each with the same parts in the same order.
        float best = float.MaxValue;
        foreach (var module in ModulesIn(shown))
        {
            var zones = FrontZonesOf(module);
            for (int i = 0; i < zones.Count; i++)
            {
                float size = zones[i].SizeAt(point);
                if (size < best) { best = size; zone = i; name = zones.Count > 1 ? zones[i].DisplayName : ""; }
            }
        }
        if (best == float.MaxValue)
        {
            // On the wall but not on a model (an invisible panel): its first part.
            var first = FrontZonesOf(ModulesIn(shown)[0]);
            name = first.Count > 1 ? first[0].DisplayName : "";
        }
        return true;
    }

    // The front wall type a section shows now.
    private int GetFrontSlotModuleId(int index)
    {
        var slot = frontSlots[index];
        return slot.replacement != null ? slot.replacementId : slot.original != null ? slot.original.ModuleId : 0;
    }

    // The copies of a front wall type in what a section shows: its tiles, or the one copy.
    private static List<GameObject> ModulesIn(GameObject shown)
    {
        var list = new List<GameObject>();
        foreach (var m in shown.GetComponentsInChildren<WallModule>(true)) list.Add(m.gameObject);
        if (list.Count == 0) list.Add(shown);
        return list;
    }

    // A front wall copy's paint parts, in hierarchy order (any number; storefronts aren't packed like items).
    private static List<PaintParts> FrontZonesOf(GameObject module)
    {
        var list = new List<PaintParts>();
        module.GetComponentsInChildren(true, list);
        return list;
    }

    public void ServerPaintFloor(byte id)
    {
        if (IsServer && PaintPalette.IsValid(id)) floorPaint.Value = id;
    }

    /// <summary>A wall panel's paint color (0 = its own).</summary>
    public byte GetWallPanelPaint(int index) =>
        index >= 0 && index < wallPanelPaints.Count ? wallPanelPaints[index] : (byte)0;

    public bool TryGetWallPanel(int index, out StoreWallPanel panel)
    {
        panel = wallPanels != null && index >= 0 && index < wallPanels.Length ? wallPanels[index] : null;
        return panel != null && panel.isActiveAndEnabled;
    }

    public void ServerPaintWallPanel(int index, byte id)
    {
        if (!IsServer || !PaintPalette.IsValid(id) || wallPanels == null || index < 0 || index >= wallPanels.Length) return;
        while (wallPanelPaints.Count <= index) wallPanelPaints.Add(0);
        wallPanelPaints[index] = id;
    }

    /// <summary>Preview: a wall panel in a color (part 0: the panel and its kit's first part; more: that kit part).</summary>
    public void PreviewWallPanelPaint(int index, byte id, int part = 0)
    {
        if (!TryGetWallPanel(index, out var p)) return;
        if (part == 0) p.Apply(id);
        else if (p.KitRow != null) PaintKitRow(p.KitRow, index, GetWallPanelPaint(index), part, id);
    }

    /// <summary>
    /// A wall kit's tiles over a store wall in its colors: each tile's paint parts in order, the first in the
    /// wall's color, the rest in their own (PanelWall keys; Preview Part shows Preview Color instead). A tile
    /// with no parts (and the linings round openings) is all the wall's color.
    /// </summary>
    public void PaintKitRow(GameObject row, int panelIndex, byte wallColor, int previewPart = -1, byte previewColor = 0)
    {
        if (row == null) return;
        foreach (Transform tile in row.transform)
        {
            var zones = FrontZonesOf(tile.gameObject);
            if (zones.Count == 0)
            {
                foreach (var r in tile.GetComponentsInChildren<Renderer>(true)) PaintPalette.Apply(r, -1, wallColor);
                continue;
            }
            for (int i = 0; i < zones.Count; i++)
                zones[i].Apply(i == 0 ? wallColor : i == previewPart ? previewColor : GetFrontPaint(PanelWall(panelIndex), i));
        }
        foreach (var r in row.GetComponents<Renderer>()) PaintPalette.Apply(r, -1, wallColor);
    }

    /// <summary>
    /// Which paint part of a store wall's kit is at a point (the smallest with a model there), and its name ("" for
    /// a kit with one part). 0 with no kit or no parts.
    /// </summary>
    public int KitPartAt(StoreWallPanel panel, Transform t, Vector3 point, out string name)
    {
        name = "";
        if (panel == null || panel.KitRow == null || t == null || !t.IsChildOf(panel.KitRow.transform)) return 0;
        Transform tile = t;
        while (tile.parent != null && tile.parent != panel.KitRow.transform) tile = tile.parent;
        var zones = FrontZonesOf(tile.gameObject);
        int best = 0;
        float bestSize = float.MaxValue;
        for (int i = 0; i < zones.Count; i++)
        {
            float size = zones[i].SizeAt(point);
            if (size < bestSize) { bestSize = size; best = i; }
        }
        if (zones.Count > 1) name = zones[best].DisplayName;
        return best;
    }

    private void OnWallPanelPaintChanged(NetworkListEvent<byte> e) => ApplyWallPanelPaint();

    /* ---- wall kits on the store's own walls (its wall panels) ---- */

    /// <summary>A wall panel's kit (its WallModule id), 0 = the plain panel.</summary>
    public int GetWallPanelKit(int index) =>
        index >= 0 && index < wallPanelKits.Count ? wallPanelKits[index] : 0;

    /// <summary>Its kit's name, or "plain wall".</summary>
    public string GetWallPanelKitName(int index)
    {
        int id = GetWallPanelKit(index);
        return id != 0 && FrontWallCatalog.TryGet(id, out var m) ? m.DisplayName : "plain wall";
    }

    /// <summary>Host: put a kit up on one wall panel (0: back to the plain panel).</summary>
    public bool ServerTrySetWallPanelKit(int index, int moduleId)
    {
        if (!IsServer || !TryGetWallPanel(index, out _) || moduleId < 0 || moduleId > 255) return false;
        if (moduleId != 0 && (!FrontWallCatalog.TryGet(moduleId, out var m) || !m.OnStoreWalls)) return false;
        while (wallPanelKits.Count <= index) wallPanelKits.Add(0);
        if (wallPanelKits[index] == moduleId) return false;
        wallPanelKits[index] = (byte)moduleId;
        return true;
    }

    private void OnWallPanelKitsChanged(NetworkListEvent<byte> e) => ApplyWallPanelKits();

    private readonly Dictionary<int, int> shownPanelKits = new(); // panel → the kit its row was built from

    private void ApplyWallPanelKits()
    {
        if (wallPanels == null) return;
        for (int i = 0; i < wallPanels.Length; i++)
        {
            var panel = wallPanels[i];
            if (panel == null) continue;
            int id = GetWallPanelKit(i);
            shownPanelKits.TryGetValue(i, out int shown);
            if (id == shown && (id == 0) == (panel.KitRow == null)) continue;
            shownPanelKits[i] = id;
            if (id == 0 || !FrontWallCatalog.TryGet(id, out var prefab)) { panel.SetKitRow(null); continue; }
            panel.SetKitRow(BuildPanelRow(prefab, panel));
        }
    }

    // A kit tiled along a store wall: the panel and the rest of its wall (the panels past a door and the strip
    // over it), as many tiles as fit (each squeezed a little to fill the length), scaled to the wall's height,
    // centered on the wall's face, facing into the store. Over a door the tiles carry on at the same size, cut
    // away below the strip (so the opening stays open). The tiles are the wall now (walls layer, so things hang
    // on them); a row without colliders gets one box.
    private GameObject BuildPanelRow(WallModule prefab, StoreWallPanel panel)
    {
        Transform pt = panel.transform;
        Quaternion facing = Quaternion.LookRotation(Vector3.ProjectOnPlane(pt.forward, Vector3.up).normalized, Vector3.up);
        Vector3 along = facing * Vector3.right;
        Vector3 size = pt.lossyScale; // the panel is a scaled cube: x long, y high, z thin
        float height = Mathf.Abs(size.y);
        Vector3 back = pt.position - facing * Vector3.forward * (Mathf.Abs(size.z) * 0.5f); // the wall's face, middle
        float floorY = back.y - height * 0.5f;
        // The whole wall, along it from this panel's middle: its own stretch and its followers'; the openings
        // under the strips (wall space: x along, y world height).
        float uMin = -Mathf.Abs(size.x) * 0.5f, uMax = Mathf.Abs(size.x) * 0.5f;
        var holes = new List<Rect>();
        foreach (var f in panel.Followers)
        {
            if (f == null || !panel.InLine(f)) continue; // (the end of a wall, round a corner: not under the kit)
            float half = Mathf.Abs(f.transform.lossyScale.x) * 0.5f;
            float u = Vector3.Dot(f.transform.position - back, along);
            uMin = Mathf.Min(uMin, u - half);
            uMax = Mathf.Max(uMax, u + half);
            if (!f.overOpening) continue;
            float stripBottom = f.transform.position.y - Mathf.Abs(f.transform.lossyScale.y) * 0.5f;
            holes.Add(Rect.MinMaxRect(u - half, floorY - 5f, u + half, stripBottom));
        }
        var root = BuildKitRow(prefab, back, facing, uMin, uMax, height, holes, panel.gameObject.layer,
                               $"{prefab.name} ({displayName} wall {panel.Index})");
        if (root == null) return null;
        root.transform.SetParent(pt.parent, true);
        if (root.GetComponentsInChildren<Collider>(true).Length == 0)
        {
            // A box per stretch of the wall (this panel, the rest of its wall, the strips over its doors): not one
            // over everything, which would close the doors.
            Bounds all = WallModule.GeometryBoundsIn(root, back, facing);
            var parts = new List<StoreWallPanel> { panel };
            foreach (var f in panel.Followers) if (f != null && panel.InLine(f)) parts.Add(f);
            foreach (var part in parts)
            {
                var box = root.AddComponent<BoxCollider>();
                Vector3 c = root.transform.InverseTransformPoint(part.transform.position);
                Vector3 sz = part.transform.lossyScale;
                box.center = new Vector3(c.x, c.y, all.center.z);
                box.size = new Vector3(Mathf.Abs(sz.x), Mathf.Abs(sz.y), Mathf.Max(0.02f, all.size.z));
            }
            root.layer = panel.gameObject.layer;
        }
        return root;
    }

    // A kit tiled along a wall's face from U Min to U Max (meters along it from Back, the face's middle at half
    // Height; Facing looks out of the face): as many tiles as fit (each squeezed a little to fill the length),
    // scaled to the height, sunk into the wall by the kit's Store Wall Depth, cut around Holes (x along, y world
    // height) with linings. Unparented, on Layer.
    private GameObject BuildKitRow(WallModule prefab, Vector3 back, Quaternion facing, float uMin, float uMax, float height,
                                   List<Rect> holes, int layer, string name, float maxDepth = 0f)
    {
        Vector3 along = facing * Vector3.right;
        float floorY = back.y - height * 0.5f;
        float length = uMax - uMin, middle = (uMin + uMax) * 0.5f;
        Vector2 ToWall(Vector3 world) => new(Vector3.Dot(world - back, along), world.y);

        Quaternion fix = prefab.transform.localRotation;
        Quaternion rot = facing * fix;
        var first = MakeModuleCopy(prefab, back, rot);
        Vector3 tile = WallModule.GeometryBoundsIn(first, back, facing).size;
        if (tile.z > tile.x)
        {
            rot = facing * Quaternion.Euler(0f, 90f, 0f) * fix;
            first.transform.rotation = rot;
            tile = WallModule.GeometryBoundsIn(first, back, facing).size;
        }
        if (prefab.FlipTile)
        {
            rot = Quaternion.AngleAxis(180f, Vector3.up) * rot;
            first.transform.rotation = rot;
        }
        if (tile.x < 1e-3f || tile.y < 1e-3f) { Destroy(first); return null; }

        float heightScale = height / tile.y;
        bool even = prefab.StoreWallScaleEvenly;
        float tileLength = even ? tile.x * heightScale : tile.x; // scaled evenly: its width grows with its height
        int count = Mathf.Max(1, Mathf.RoundToInt(length / tileLength));
        float squeeze = length / (count * tileLength), step = length / count;
        Vector3 localAlong = first.transform.InverseTransformDirection(along);
        Vector3 localUp = first.transform.InverseTransformDirection(Vector3.up);
        int axis = Biggest(localAlong), upAxis = Biggest(localUp);
        int thickAxis = 3 - axis - upAxis; // (the one left: out of the wall)
        if (thickAxis < 0 || thickAxis > 2 || thickAxis == axis || thickAxis == upAxis)
            thickAxis = Biggest(first.transform.InverseTransformDirection(facing * Vector3.forward));

        var root = new GameObject(name);
        root.transform.SetPositionAndRotation(back, facing);
        root.layer = layer;
        for (int i = 0; i < count; i++)
        {
            var copy = i == 0 ? first : MakeModuleCopy(prefab, back, rot);
            copy.name = $"{prefab.name} tile {i + 1}";
            if (copy.TryGetComponent<WallModule>(out var wm)) wm.IsReplacement = true;
            foreach (var cut in copy.GetComponentsInChildren<CuttableWall>(true)) Destroy(cut); // no windows here (yet)
            Vector3 scale = copy.transform.localScale;
            if (even) scale *= heightScale;
            scale[axis] *= squeeze;
            if (!even && upAxis != axis) scale[upAxis] *= heightScale;
            copy.transform.localScale = scale;
            if (maxDepth > 0f)
            {
                // Exactly a built wall's half of its thickness (squashed or stretched), plus 2 mm so the two faces'
                // kits meet past the middle: no gap down the wall between them, nothing of the wall's box showing.
                float depth = WallModule.GeometryBoundsIn(copy, back, facing).size.z, wantDepth = maxDepth + 0.002f;
                if (depth > 1e-4f && Mathf.Abs(depth - wantDepth) > 1e-4f && thickAxis != axis && thickAxis != upAxis)
                {
                    scale[thickAxis] *= wantDepth / depth;
                    copy.transform.localScale = scale;
                }
            }
            // In place: centered on its stretch of the wall, standing on the floor, sunk into the wall by its Store
            // Wall Depth (0.5: centered on the wall's face, so it doesn't stick out into the store as much).
            Bounds b = WallModule.GeometryBoundsIn(copy, back, facing);
            // (Fitted in the wall: its front a millimeter out from the wall's face, the rest inside.)
            float z = maxDepth > 0f ? 0.001f - b.size.z * 0.5f : b.size.z * (0.5f - prefab.StoreWallDepth);
            Vector3 want = new(middle - length * 0.5f + (i + 0.5f) * step, 0f, z);
            Vector3 have = b.center;
            Vector3 bottomNow = new(have.x, have.y - b.size.y * 0.5f, have.z);
            Vector3 bottomWant = new(want.x, -height * 0.5f, want.z);
            copy.transform.position += facing * (bottomWant - bottomNow);
            copy.transform.SetParent(root.transform, true);
            // (No Place Areas stay on Ignore Raycast: they keep wall items off without being a wall to hang on.)
            foreach (var t in copy.GetComponentsInChildren<Transform>(true))
                if (!t.TryGetComponent<NoPlaceArea>(out _)) t.gameObject.layer = layer;
        }
        if (holes.Count > 0)
        {
            // (Colliders report where they were until physics catches up with the tiles being moved: without
            // this, the ones across the door were checked at the wrong place, kept, and blocked it.)
            Physics.SyncTransforms();
            foreach (Transform child in root.transform) CutOpenings(child.gameObject, holes, ToWall);
            FrameOpenings(root, holes, back, facing, floorY);
        }
        return root;
    }

    // A kit tile over a door: its meshes cut away where the openings are (below the strip), and its colliders
    // there gone (the strip's collider is the wall above the door). A mesh that can't be read (its model's
    // Read/Write is off) can't be cut: that part goes, so the opening stays open.
    private static bool warnedUnreadable;
    private static void CutOpenings(GameObject tile, List<Rect> holes, System.Func<Vector3, Vector2> toWall)
    {
        foreach (var mf in tile.GetComponentsInChildren<MeshFilter>(true))
        {
            var r = mf.GetComponent<Renderer>();
            if (mf.sharedMesh == null || r == null || !Overlaps(r.bounds, holes, toWall)) continue;
            if (!mf.sharedMesh.isReadable)
            {
                if (!warnedUnreadable) Debug.LogWarning($"[WallKits] Can't cut {mf.sharedMesh.name} around a door: turn on Read/Write in its model's import settings.", mf);
                warnedUnreadable = true;
                r.enabled = false;
                continue;
            }
            var t = mf.transform;
            var cut = new Mesh { name = mf.sharedMesh.name + " (cut)" };
            MeshHoleCutter.Cut(mf.sharedMesh, cut, v => toWall(t.TransformPoint(v)), holes);
            mf.sharedMesh = cut;
        }
        foreach (var c in tile.GetComponentsInChildren<Collider>(true))
            if (Overlaps(c.bounds, holes, toWall)) Destroy(c);
    }

    // The cut leaves the tiles open (you could see inside them): a lining around each opening, the tiles'
    // depth, in the kit's own material (painted with it), up both sides and across the top.
    private static void FrameOpenings(GameObject root, List<Rect> holes, Vector3 back, Quaternion facing, float floorY)
    {
        Bounds all = WallModule.GeometryBoundsIn(root, back, facing);
        if (all.size.z < 1e-3f) return;
        Material mat = null;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true)) if (r.sharedMaterial != null) { mat = r.sharedMaterial; break; }
        Vector3 along = facing * Vector3.right;
        const float t = 0.01f;
        int n = 0;
        void Lining(float u0, float u1, float y0, float y1)
        {
            if (u1 - u0 < 1e-3f || y1 - y0 < 1e-3f) return;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = $"Opening lining {++n}";
            UnityEngine.Object.Destroy(go.GetComponent<Collider>());
            go.layer = root.layer;
            Vector3 center = back + along * ((u0 + u1) * 0.5f) + facing * Vector3.forward * all.center.z;
            center.y = (y0 + y1) * 0.5f;
            go.transform.SetPositionAndRotation(center, facing);
            go.transform.localScale = new Vector3(u1 - u0, y1 - y0, all.size.z);
            go.transform.SetParent(root.transform, true);
            if (mat != null) go.GetComponent<Renderer>().sharedMaterial = mat;
        }
        foreach (var h in holes)
        {
            float top = h.yMax, bottom = Mathf.Max(h.yMin, floorY);
            Lining(h.xMin - t, h.xMin, bottom, top);     // left side
            Lining(h.xMax, h.xMax + t, bottom, top);     // right side
            Lining(h.xMin - t, h.xMax + t, top, top + t); // across the top
        }
    }

    private static bool Overlaps(Bounds b, List<Rect> holes, System.Func<Vector3, Vector2> toWall)
    {
        float x0 = float.MaxValue, x1 = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, b.center.y, (i & 2) == 0 ? b.min.z : b.max.z);
            float u = toWall(corner).x;
            x0 = Mathf.Min(x0, u);
            x1 = Mathf.Max(x1, u);
        }
        var area = Rect.MinMaxRect(x0, b.min.y, x1, b.max.y);
        foreach (var h in holes) if (area.Overlaps(h)) return true;
        return false;
    }

    private static int Biggest(Vector3 v) =>
        Mathf.Abs(v.x) >= Mathf.Abs(v.y) && Mathf.Abs(v.x) >= Mathf.Abs(v.z) ? 0 : Mathf.Abs(v.y) >= Mathf.Abs(v.z) ? 1 : 2;

    private void ApplyWallPanelPaint()
    {
        if (wallPanels == null) return;
        for (int i = 0; i < wallPanels.Length; i++)
            if (wallPanels[i] != null) wallPanels[i].Apply(GetWallPanelPaint(i));
    }

    private void OnFrontPaintChanged(NetworkListEvent<int> e)
    {
        ApplyFrontPaint();
        ApplyWallPanelPaint(); // (kit parts on store walls are kept with the storefront's)
    }
    private void OnFloorPaintChanged(byte before, byte now) => ApplyFloorPaint();

    /// <summary>
    /// This machine only: show the storefront / floor in a color for a moment (the paint brush's
    /// preview). Show Paint() puts the synced colors back.
    /// </summary>
    public void PreviewFrontPaint(int moduleId, int zone, byte id) => ApplyFrontPaint(moduleId, zone, id);
    public void PreviewFloorPaint(byte id) => ApplyFloorPaint(id);

    /// <summary>Show the storefront and floor in their synced colors again (ends a preview).</summary>
    public void ShowPaint()
    {
        ApplyFrontPaint();
        ApplyFloorPaint();
        ApplyWallPanelPaint();
    }

    private void ApplyFrontPaint() => ApplyFrontPaint(-1, 0, 0);

    // Preview: (previewModule, previewZone) shows previewColor instead of its synced color.
    private void ApplyFrontPaint(int previewModule, int previewZone, byte previewColor)
    {
        byte ColorOf(int moduleId, int zone) =>
            moduleId == previewModule && zone == previewZone ? previewColor : GetFrontPaint(moduleId, zone);

        void PaintCopy(GameObject go, int moduleId)
        {
            var zones = FrontZonesOf(go);
            // A plain wall is one part; with PaintParts, the parts paint the models instead.
            byte whole = zones.Count == 0 ? ColorOf(moduleId, 0) : (byte)0;
            foreach (var w in go.GetComponentsInChildren<CuttableWall>(true)) w.SetPaint(whole);
            for (int i = 0; i < zones.Count; i++) zones[i].Apply(ColorOf(moduleId, i));
        }

        foreach (var w in CuttableWall.All)
            if (w != null && w.Plot == this && w.IsStorefront && w.GetComponentInParent<WallModule>() == null)
                PaintCopy(w.gameObject, PlainWall(w));
        EnsureFrontSlots();
        for (int i = 0; i < frontSlots.Count; i++)
        {
            var slot = frontSlots[i];
            // The scene's wall too while a kit hides it, so it's right when it comes back.
            if (slot.original != null) PaintCopy(slot.original.gameObject, SlotWall(i));
            if (slot.replacement != null)
                foreach (var copy in ModulesIn(slot.replacement)) PaintCopy(copy, SlotWall(i));
        }
    }

    private void ApplyFloorPaint() => ApplyFloorPaint(floorPaint.Value);

    private void ApplyFloorPaint(byte id)
    {
        if (floorRenderers == null) return;
        foreach (var r in floorRenderers) PaintPalette.Apply(r, -1, id);
    }

    private void SetSlotVisual(int index, int moduleId)
    {
        var slot = frontSlots[index];
        if (slot.original == null) return;

        // Back to the module the scene placed here.
        if (moduleId == 0 || moduleId == slot.original.ModuleId || !FrontWallCatalog.TryGet(moduleId, out var prefab))
        {
            if (slot.replacement != null) Destroy(slot.replacement);
            slot.replacement = null;
            slot.replacementId = 0;
            slot.original.gameObject.SetActive(true);
            return;
        }

        if (slot.replacement != null && slot.replacementId == moduleId) return;
        if (slot.replacement != null) Destroy(slot.replacement);

        // Lined up on the section by its own shape (any rotation): tiles side by side, or one copy
        // stretched to fit, or one copy as it is.
        {
            var tiled = BuildTiledSection(prefab, slot.original.gameObject, index);
            if (tiled != null)
            {
                MarkStorefrontPanels(tiled);
                slot.original.gameObject.SetActive(false);
                slot.replacement = tiled;
                slot.replacementId = moduleId;
                return;
            }
        }

        // Fallback (the section or module has no measurable size): same rotation, scale and parent as
        // the original, then slide it so the meshes line up.
        Transform t = slot.original.transform;
        var go = MakeModuleCopy(prefab, t.position, t.rotation);
        go.transform.SetParent(t.parent, true);
        go.transform.localScale = t.localScale;
        go.name = $"{prefab.name} ({displayName} front {index})";
        if (go.TryGetComponent<WallModule>(out var wm)) wm.IsReplacement = true;
        if (prefab.FitToSection) FitToSection(go, slot.original.gameObject, t);
        Bounds gb = WallModule.GeometryBounds(go);
        Vector3 shift = slot.anchor - gb.center;
        shift.y = FloorUnder(slot.original.gameObject, slot.anchor) - gb.min.y; // on the floor, like the tiles
        go.transform.position += shift;
        MarkStorefrontPanels(go);

        slot.original.gameObject.SetActive(false);
        slot.replacement = go;
        slot.replacementId = moduleId;
    }

    /// <summary>
    /// The floor's height under a storefront section: the first thing under its middle that isn't part of it
    /// (or the store's own areas, triggers, items...), else the bottom of its models. Logged once per section.
    /// </summary>
    private float FloorUnder(GameObject section, Vector3 middle)
    {
        Bounds b = WallModule.GeometryBounds(section);
        float floor = b.min.y;
        string found = "nothing under it: its models' bottom";
        Vector3 from = new(middle.x, b.max.y + 0.05f, middle.z);
        var hits = Physics.RaycastAll(from, Vector3.down, b.size.y + 6f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        System.Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
        foreach (var h in hits)
        {
            var c = h.collider;
            if (c.transform.IsChildOf(section.transform) || c.GetComponentInParent<WallModule>() != null ||
                c.GetComponentInParent<CuttableWall>() != null || c.GetComponentInParent<NetworkObject>() != null ||
                c.GetComponentInParent<StoreWallPanel>() != null || h.point.y > middle.y) continue;
            floor = h.point.y;
            found = $"'{c.name}'";
            break;
        }
        if (loggedFloors.Add(section.GetInstanceID()))
            Debug.Log($"[StorePlot] {displayName}: storefront section '{section.name}' models from y {b.min.y:0.00} to {b.max.y:0.00} " +
                      $"({b.size.y:0.00} m); floor under it y {floor:0.00} ({found}). Kits stand on the floor.", section);
        return floor;
    }

    private static readonly HashSet<int> loggedFloors = new(), loggedKits = new();

    // Build a section from copies of a tile module, side by side along it: as many as fit (each squeezed
    // or widened a few percent to fill the length exactly), front facing out of the store, centered on
    // the section's depth and height. Their CuttableWall panels become one long panel (the first copy's,
    // lengthened), so holes can go across tiles. Null if the section or tile has no size.
    private GameObject BuildTiledSection(WallModule prefab, GameObject section, int index)
    {
        Transform t = section.transform;
        Bounds local = WallModule.GeometryBoundsIn(section, t);
        Vector3 sz = local.size;
        if (sz.x < 1e-3f && sz.z < 1e-3f) return null;

        // The section's length runs along its longer flat side; out of the store is away from its middle.
        Vector3 along = t.rotation * (sz.x >= sz.z ? Vector3.right : Vector3.forward);
        along.y = 0f;
        along.Normalize();
        Vector3 center = t.TransformPoint(local.center);
        Vector3 outward = Vector3.Cross(along, Vector3.up);
        Vector3 fromStore = center - GetWorldBounds().center;
        if (Vector3.Dot(outward, fromStore) < 0f) outward = -outward;
        Quaternion facing = Quaternion.LookRotation(outward, Vector3.up);
        along = facing * Vector3.right;
        float length = WallModule.GeometryBoundsIn(section, center, facing).size.x; // measured, scale and all

        // The tile keeps its own rotation (e.g. Blender's -90 on X); it's only turned around world up
        // so its wider side runs along the wall and its thin side faces out (Flip Tile: the other way).
        Quaternion fix = prefab.transform.localRotation;
        Quaternion rot = facing * fix;
        var root = new GameObject($"{prefab.name} ({displayName} front {index})");
        root.transform.SetPositionAndRotation(center, facing);

        var first = MakeModuleCopy(prefab, center, rot);
        Vector3 tileSize = WallModule.GeometryBoundsIn(first, center, facing).size;
        if (tileSize.z > tileSize.x)
        {
            rot = facing * Quaternion.Euler(0f, 90f, 0f) * fix;
            first.transform.rotation = rot;
            tileSize = WallModule.GeometryBoundsIn(first, center, facing).size;
        }
        if (prefab.FlipTile)
        {
            rot = Quaternion.AngleAxis(180f, Vector3.up) * rot;
            first.transform.rotation = rot;
        }
        float tileWidth = tileSize.x;
        if (tileWidth < 1e-3f)
        {
            Destroy(first);
            Destroy(root);
            return null;
        }
        // Tile: as many as fit, each squeezed a little to fill the length. Otherwise one copy, stretched
        // to the section's length and height (Fit To Section) or kept as it is.
        int count = prefab.Tile ? Mathf.Max(1, Mathf.RoundToInt(length / tileWidth)) : 1;
        float squeeze = prefab.Tile || prefab.FitToSection ? length / (count * tileWidth) : 1f;
        float step = prefab.Tile ? length / count : tileWidth;
        float heightScale = 1f;
        if (!prefab.Tile && prefab.FitToSection)
        {
            float want = WallModule.GeometryBoundsIn(section, center, facing).size.y;
            if (tileSize.y > 1e-3f && want > 1e-3f) heightScale = want / tileSize.y;
        }

        // Which of the tile's own axes runs along the wall (to squeeze it).
        Vector3 localAlong = first.transform.InverseTransformDirection(along);
        int axis = Mathf.Abs(localAlong.x) >= Mathf.Abs(localAlong.y) && Mathf.Abs(localAlong.x) >= Mathf.Abs(localAlong.z) ? 0
                 : Mathf.Abs(localAlong.y) >= Mathf.Abs(localAlong.z) ? 1 : 2;
        Vector3 localUp = first.transform.InverseTransformDirection(Vector3.up);
        int upAxis = Mathf.Abs(localUp.x) >= Mathf.Abs(localUp.y) && Mathf.Abs(localUp.x) >= Mathf.Abs(localUp.z) ? 0
                   : Mathf.Abs(localUp.y) >= Mathf.Abs(localUp.z) ? 1 : 2;

        // A tile whose root is the panel (CuttableWall on the model itself): its panel can't be
        // lengthened (that would stretch the model), so a new invisible panel is made across the row.
        bool panelIsRoot = first.TryGetComponent<CuttableWall>(out _);

        // Stood on the floor under the section, not centered on it: a kit modeled at the wall's real height lines
        // up top and bottom, and one a little shorter or taller still meets the floor.
        float bottom = FloorUnder(section, center);
        var tiles = new List<GameObject>();
        for (int i = 0; i < count; i++)
        {
            var copy = i == 0 ? first : MakeModuleCopy(prefab, center, rot);
            copy.name = $"{prefab.name} tile {i + 1}";
            if (copy.TryGetComponent<WallModule>(out var wm)) wm.IsReplacement = true;
            Vector3 scale = copy.transform.localScale;
            scale[axis] *= squeeze;
            if (upAxis != axis) scale[upAxis] *= heightScale;
            copy.transform.localScale = scale;
            Vector3 target = prefab.Tile ? center + along * (-length * 0.5f + (i + 0.5f) * step) : center;
            Bounds cb = WallModule.GeometryBounds(copy);
            Vector3 move = target - cb.center;
            move.y = bottom - cb.min.y;
            copy.transform.position += move;
            if (i == 0 && loggedKits.Add(prefab.GetInstanceID()))
                Debug.Log($"[StorePlot] Wall kit '{prefab.name}': each tile {cb.size.y:0.00} m tall (not scaled up or down; " +
                          $"squeezed {squeeze:0.000}x along the wall), standing at y {bottom:0.00}, so its top is at {bottom + cb.size.y:0.00}.", copy);
            copy.transform.SetParent(root.transform, true);
            tiles.Add(copy);
        }

        // One long panel instead of one per tile: the first tile's panels, lengthened to the whole
        // section; the others' are removed.
        if (count > 1 && !panelIsRoot)
        {
            var firstPanels = tiles[0].GetComponentsInChildren<CuttableWall>(true);
            foreach (var panel in firstPanels)
            {
                Transform pt = panel.transform;
                Vector3 pl = Quaternion.Inverse(pt.rotation) * along;
                int pa = Mathf.Abs(pl.x) >= Mathf.Abs(pl.y) && Mathf.Abs(pl.x) >= Mathf.Abs(pl.z) ? 0
                       : Mathf.Abs(pl.y) >= Mathf.Abs(pl.z) ? 1 : 2;
                Vector3 ps = pt.localScale;
                ps[pa] *= count;
                pt.localScale = ps;
                pt.position += along * ((count - 1) * 0.5f * step);
            }
            for (int i = 1; i < tiles.Count; i++)
                foreach (var panel in tiles[i].GetComponentsInChildren<CuttableWall>(true))
                {
                    panel.gameObject.SetActive(false);
                    Destroy(panel.gameObject);
                }

            // A panel that cuts models now cuts every tile's (the whole row shares its holes).
            foreach (var panel in firstPanels)
            {
                if (!panel.CutsModels) continue;
                var filters = new List<MeshFilter>();
                foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    var owner = mf.GetComponentInParent<CuttableWall>(true);
                    if (owner != null) continue; // a panel (its box), not a model
                    filters.Add(mf);
                }
                panel.SetCutModels(filters);
            }
        }
        if (count > 1 && panelIsRoot) JoinRootPanels(tiles, root.transform, facing);
        return root;
    }

    // Tiles whose CuttableWall is on their root: one invisible panel across them all (the box their
    // panels make together) cuts every tile's model, so windows and doors can go across tile edges.
    // The tiles keep their models; their own panels are removed.
    private static void JoinRootPanels(List<GameObject> tiles, Transform root, Quaternion facing)
    {
        // Their boxes together, in the row's frame (x along, y up, z out).
        Matrix4x4 toRow = Matrix4x4.TRS(root.position, facing, Vector3.one).inverse;
        bool any = false, cutModels = false;
        Bounds box = default;
        Material[] materials = null;
        int layer = tiles[0].layer;
        foreach (var tile in tiles)
        {
            if (!tile.TryGetComponent<CuttableWall>(out var wall)) continue;
            cutModels |= wall.CutsModels;
            if (materials == null && tile.TryGetComponent<Renderer>(out var r)) materials = r.sharedMaterials;
            if (tile.TryGetComponent<BoxCollider>(out var bc))
            {
                Matrix4x4 m = toRow * tile.transform.localToWorldMatrix;
                Vector3 c = bc.center, e = bc.size * 0.5f;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 p = m.MultiplyPoint3x4(c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z));
                    if (!any) { box = new Bounds(p, Vector3.zero); any = true; }
                    else box.Encapsulate(p);
                }
                bc.enabled = false; // the joined panel is what you bump into now
            }
            DestroyImmediate(wall); // its model stays as it is (the joined panel cuts it)
        }
        if (!any) return;

        var panel = new GameObject("Joined Panel");
        panel.layer = layer;
        panel.transform.SetParent(root, false);
        panel.transform.SetPositionAndRotation(root.position, facing);
        var collider = panel.AddComponent<BoxCollider>();
        collider.center = box.center;
        collider.size = box.size;
        // Materials for the plain box drawn if the models can't be cut.
        panel.AddComponent<MeshRenderer>().sharedMaterials = materials ?? new Material[0];
        var joined = panel.AddComponent<CuttableWall>();

        var filters = new List<MeshFilter>();
        foreach (var tile in tiles) filters.AddRange(tile.GetComponentsInChildren<MeshFilter>(true));
        if (cutModels) joined.SetCutModels(filters);
        else
        {
            // Without Cut Models the wall draws itself as a box, as each tile would have.
            foreach (var mf in filters) if (mf != null && mf.TryGetComponent<Renderer>(out var tr)) tr.enabled = false;
            Debug.LogWarning($"[StorePlot] Front wall tiles under '{root.name}' have their CuttableWall on the model without Cut " +
                             "Models: the row is drawn as one plain box. Tick Cut Models to keep the models.", root);
        }
    }

    private static bool warnedNetworkModule;

    // A local copy of a front wall module (every machine builds its own; nothing is spawned). A
    // NetworkObject on the prefab would fight being parented under the section, so it's taken off.
    private static GameObject MakeModuleCopy(WallModule prefab, Vector3 position, Quaternion rotation)
    {
        var copy = Instantiate(prefab.gameObject, position, rotation);
        foreach (var no in copy.GetComponentsInChildren<NetworkObject>(true))
        {
            if (!warnedNetworkModule)
            {
                warnedNetworkModule = true;
                Debug.LogWarning($"[StorePlot] Front wall module '{prefab.name}' has a NetworkObject. Modules are built " +
                                 "locally on every machine and shouldn't have one (the kit item does): remove it from the prefab.", prefab);
            }
            DestroyImmediate(no);
        }
        return copy;
    }

    // Stretch a swapped-in module to the length and height of the section it replaces; the thinnest
    // side (its thickness) stays as built.
    private static void FitToSection(GameObject module, GameObject section, Transform frame)
    {
        Bounds want = WallModule.GeometryBoundsIn(section, frame);
        Bounds have = WallModule.GeometryBoundsIn(module, frame);
        Vector3 w = want.size, h = have.size;
        int thin = w.x <= w.y && w.x <= w.z ? 0 : w.y <= w.z ? 1 : 2;
        Vector3 f = Vector3.one;
        for (int a = 0; a < 3; a++)
            if (a != thin && h[a] > 1e-3f && w[a] > 1e-3f) f[a] = w[a] / h[a];
        module.transform.localScale = Vector3.Scale(module.transform.localScale, f);
    }

    /// <summary>The module type a section currently shows.</summary>
    public int GetFrontModuleId(int index)
    {
        EnsureFrontSlots();
        if (index < 0 || index >= frontSlots.Count || frontSlots[index].original == null) return 0;
        int over = index < frontOverrides.Count ? frontOverrides[index] : 0;
        return over != 0 ? over : frontSlots[index].original.ModuleId;
    }

    /// <summary>Name of the module a section shows, for menus.</summary>
    public string GetFrontModuleName(int index)
    {
        int id = GetFrontModuleId(index);
        if (FrontWallCatalog.TryGet(id, out var m)) return m.DisplayName;
        return index >= 0 && index < FrontSlotCount && frontSlots[index].original != null
            ? frontSlots[index].original.DisplayName : "?";
    }

    /// <summary>The object a section shows right now (its scene module, or the one swapped in).</summary>
    public GameObject GetFrontSlotShown(int index)
    {
        EnsureFrontSlots();
        if (index < 0 || index >= frontSlots.Count) return null;
        var slot = frontSlots[index];
        return slot.replacement != null ? slot.replacement : slot.original != null ? slot.original.gameObject : null;
    }

    /// <summary>World box around a section's current module (for highlighting).</summary>
    public Bounds GetFrontSlotBounds(int index)
    {
        EnsureFrontSlots();
        var slot = frontSlots[index];
        GameObject shown = slot.replacement != null ? slot.replacement : slot.original.gameObject;
        return WallModule.GeometryBounds(shown);
    }

    /// <summary>Which storefront section (if any) this object is part of.</summary>
    public bool TryGetFrontSlot(Transform t, out int index)
    {
        EnsureFrontSlots();
        index = -1;
        if (t == null) return false;

        // Anything under the slot's wall: its module, or a replacement's tiles and joined panel.
        for (int i = 0; i < frontSlots.Count; i++)
        {
            var slot = frontSlots[i];
            if ((slot.original != null && t.IsChildOf(slot.original.transform)) ||
                (slot.replacement != null && t.IsChildOf(slot.replacement.transform)))
            {
                index = i;
                return true;
            }
        }
        return false;
    }

    /// <summary>True for the renovation and for-sale walls (they stand in front of the storefront).</summary>
    public bool IsStorefrontCover(Transform t)
    {
        if (t == null) return false;
        foreach (var arr in new[] { renovationWalls, forSaleWalls })
        {
            if (arr == null) continue;
            foreach (var w in arr)
                if (w != null && t.IsChildOf(w.transform)) return true;
        }
        return false;
    }

    /// <summary>
    /// Would putting this module in this section leave the store without a doorway?
    /// Only counts if the store had a doorway to begin with.
    /// </summary>
    public bool WouldRemoveLastEntrance(int index, int moduleId)
    {
        if (FrontWallCatalog.Instance != null && !FrontWallCatalog.Instance.RequireEntrance) return false;
        return CountEntrances(-1, 0) > 0 && CountEntrances(index, moduleId) == 0;
    }

    private int CountEntrances(int changedIndex, int newId)
    {
        EnsureFrontSlots();
        int n = 0;
        for (int i = 0; i < frontSlots.Count; i++)
        {
            var original = frontSlots[i].original;
            if (original == null) continue;
            int id = i == changedIndex ? (newId == 0 ? original.ModuleId : newId) : GetFrontModuleId(i);
            bool entrance = id == original.ModuleId ? original.IsEntrance
                          : FrontWallCatalog.TryGet(id, out var m) && m.IsEntrance;
            if (entrance) n++;
        }
        return n;
    }

    /// <summary>
    /// Server: swap one storefront section. Fails for unknown modules, bad indexes, or a change
    /// that would remove the store's last doorway. Every player sees the change.
    /// </summary>
    public bool ServerTrySetFrontModule(int index, int moduleId)
    {
        if (!IsServer) return false;
        EnsureFrontSlots();
        if (index < 0 || index >= frontSlots.Count || frontSlots[index].original == null) return false;
        if (moduleId < 0 || moduleId > 255) return false;
        if (moduleId != 0 && moduleId != frontSlots[index].original.ModuleId && !FrontWallCatalog.TryGet(moduleId, out _))
            return false;
        if (WouldRemoveLastEntrance(index, moduleId)) return false;

        if (moduleId == frontSlots[index].original.ModuleId) moduleId = 0;
        while (frontOverrides.Count < frontSlots.Count) frontOverrides.Add(0);
        frontOverrides[index] = (byte)moduleId;
        return true;
    }

    /* ========================= EDIT SESSIONS (SERVER) ========================= */

    /// <summary>One item in an edit session (it stays in the world; the editor works on a copy).</summary>
    public struct EditEntry
    {
        public ItemPickupNet live; // the real item (stays spawned during the session)
        public int itemId;
        public Vector3 position;
        public Quaternion rotation;
        public StockContainer.ZoneStock[] stock; // what was in its StockContainer, if it has one
        public int units;   // products left, if it's a stock crate
        public int price;   // its price tag (cents), if it's a loose Sellable
        public uint paint;  // its paint colors (PaintSet)
        public Mannequin.Saved mannequin; // a mannequin's clothes and pose
        public bool removed; // taken out during the session (not put back)
    }

    private readonly List<EditEntry> editSession = new();
    private readonly HashSet<GameObject> editSessionObjects = new();

    /// <summary>Server: is this one of the real items in the current edit session (shown to the editor as a copy)?</summary>
    public bool ServerIsInEditSession(GameObject go) => go != null && editSessionObjects.Contains(go);

    /// <summary>Server: the items in the current edit session, in the order sent to the editor.</summary>
    public IReadOnlyList<EditEntry> ServerEditSession => editSession;

    /// <summary>Server: bumps every session so late messages from an old one are ignored.</summary>
    public int ServerEditSessionId { get; private set; }

    /// <summary>
    /// Server only. Starts (clientId) or ends (NoOwner) edit mode.
    ///
    /// Starting records every item in the store. The items stay where they are (the store is closed to
    /// other players while it's edited); the editor hides them on their own screen and works on local
    /// copies, so nothing is sent over the network while they drag things around. Ending this way
    /// (disconnect, store released) leaves everything where it was. A normal finish goes through
    /// ServerEndEdit with the editor's final positions instead, which only touches what changed.
    /// Use MallManager.ServerTryStartEdit / ServerStopEdit rather than calling this directly.
    /// </summary>
    public void ServerSetEditor(ulong clientId)
    {
        if (!IsServer || editorClientId.Value == clientId) return;

        if (IsRenovating) ServerEndEdit(null, null, null); // put the old session's items back
        if (clientId == NoOwner) return;

        editSession.Clear();
        editSessionObjects.Clear();
        ServerEditSessionId++;

        var catalog = ItemCatalog.Instance;
        foreach (var item in ItemPickupNet.All.ToArray())
        {
            if (item == null || !item.IsSpawned) continue;
            // Windows and doors in this store's walls count even if they stick out of its space.
            bool inMyWall = item.TryGetComponent<WallOpening>(out var opening) && CuttableWall.HostOf(opening)?.Plot == this;
            if (!inMyWall && !Contains(item.transform.position)) continue;
            if (item.TryGetComponent<ShipmentPackage>(out _)) continue; // boxes stay where they are
            if (item.IsOnCart) continue;                                 // so do things riding on a cart

            // Only take items we can respawn later; anything else is left untouched.
            if (catalog == null || !catalog.TryGet(item.ItemId, out var def) || def.worldNetworkPrefab == null)
            {
                Debug.LogWarning($"[StorePlot] '{item.name}' (item id {item.ItemId}) has no catalog entry " +
                                 "with a world prefab, so it can't be edited and stays where it is.", item);
                continue;
            }

            editSession.Add(new EditEntry
            {
                live = item,
                itemId = item.ItemId,
                position = item.transform.position,
                rotation = item.transform.rotation,
                stock = item.TryGetComponent<StockContainer>(out var container) ? container.ServerCopyStock() : null,
                units = item.IsStockCrate ? item.Units : 0,
                price = item.TryGetComponent<Sellable>(out var sellable) ? sellable.Price : 0,
                paint = item.Paint,
                mannequin = item.GetComponentInChildren<Mannequin>() is Mannequin m0 ? m0.ServerSave() : default,
            });
            editSessionObjects.Add(item.gameObject);
        }

        editorClientId.Value = clientId;
    }

    /// <summary>A window or door taken out of its box in edit mode (spawned, and the box used up, on save).</summary>
    public struct NewEditItem
    {
        public int itemId;
        public Vector3 position;
        public Quaternion rotation;
        public uint paint;   // PaintSet
        public ulong boxId;  // the ShipmentPackage it came out of
    }

    // Windows and doors taken out of walls this session: they go back in boxes when it ends.
    private readonly List<(int itemId, uint paint, Vector3 near, bool exact)> boxesOnSave = new();

    /// <summary>
    /// Server only. Ends the edit session. Only what changed is touched: an item the editor moved is
    /// replaced by a new one at its new place (when that passes the checks: inside this store, isValid;
    /// otherwise it stays where it was), and everything else is left alone, so saving a big store
    /// where little moved costs little (nothing is sent for the untouched items).
    ///
    /// The checks are against everything except this session's items: the editor already kept those
    /// clear of each other. Windows and doors are checked against this store's walls instead of its
    /// space, and any whose wall is gone go back in a box. Windows and doors bought during the session
    /// come in Added and are paid for here, by Team. Items taken out during the session
    /// (ServerRemoveEditItem) are already gone.
    /// </summary>
    public void ServerEndEdit(Vector3[] positions, Quaternion[] rotations,
                              Func<ItemDef, Vector3, Quaternion, bool> isValid, bool log = false,
                              IList<NewEditItem> added = null, ulong team = NoOwner)
    {
        if (!IsServer || !IsRenovating) return;

        int moved = 0, unchanged = 0, rejected = 0, noPose = 0, sold = 0, bought = 0, notBought = 0;
        var catalog = ItemCatalog.Instance;

        // Physics only needs to catch up when something was spawned or moved since the last check.
        bool needSync = true;
        void Sync()
        {
            if (!needSync) return;
            Physics.SyncTransforms();
            needSync = false;
        }

        bool Allowed(ItemDef def, Vector3 p, Quaternion r)
        {
            if (WallOpening.IsOpening(def))
            {
                Sync();
                if (!CanPlaceOpening(def, p, r, out string why))
                {
                    if (log) Debug.LogWarning($"[StorePlot] '{def.displayName}' can't go at {p}: {why}.", this);
                    return false;
                }
            }
            else if (!ContainsItem(def, p, r))
            {
                if (log) Debug.LogWarning($"[StorePlot] '{def.displayName}' was moved outside '{displayName}' " +
                                          $"(to {p}); it goes back to where it was.", this);
                return false;
            }
            Sync();
            return isValid == null || isValid(def, p, r);
        }

        // 1. Sort the session: what the editor moved, and the windows and doors staying put (their wall
        //    may have changed).
        var moves = new List<(int index, ItemDef def, Vector3 pos, Quaternion rot)>();
        var openingsStaying = new List<(int index, ItemDef def)>();
        for (int i = 0; i < editSession.Count; i++)
        {
            var entry = editSession[i];
            if (catalog == null || !catalog.TryGet(entry.itemId, out var def) || def.worldNetworkPrefab == null)
                continue;
            if (entry.removed) { sold++; continue; } // already gone (and refunded)

            bool hasPose = positions != null && rotations != null && i < positions.Length && i < rotations.Length &&
                           IsFinite(positions[i]) && IsFinite(rotations[i]);
            Vector3 p = hasPose ? positions[i] : entry.position;
            Quaternion r = hasPose ? rotations[i].normalized : entry.rotation;
            bool samePlace = (p - entry.position).sqrMagnitude < 1e-6f && Quaternion.Angle(r, entry.rotation) < 0.1f;

            if (!hasPose) noPose++;
            if (hasPose && !samePlace) { moves.Add((i, def, p, r)); continue; }
            if (hasPose) unchanged++;
            if (WallOpening.IsOpening(def)) openingsStaying.Add((i, def));
            else if (IsGone(entry)) SpawnFromEntry(def, entry, entry.position, entry.rotation); // lost somehow: put back
        }

        // 2. Check against everything but this session's items (switched off for the checks).
        var offColliders = new List<Collider>();
        var offOpenings = new List<WallOpening>();
        foreach (var entry in editSession)
        {
            if (entry.removed || IsGone(entry)) continue;
            foreach (var c in entry.live.GetComponentsInChildren<Collider>())
                if (c.enabled) { c.enabled = false; offColliders.Add(c); }
            foreach (var o in entry.live.GetComponentsInChildren<WallOpening>())
                if (o.enabled) { o.enabled = false; offOpenings.Add(o); }
        }

        var accepted = new List<(int index, ItemDef def, Vector3 pos, Quaternion rot)>();
        foreach (var m in moves)
        {
            if (Allowed(m.def, m.pos, m.rot)) { accepted.Add(m); moved++; continue; }
            rejected++; // stays where it was
            var entry = editSession[m.index];
            if (WallOpening.IsOpening(m.def)) openingsStaying.Add((m.index, m.def));
            else if (IsGone(entry)) SpawnFromEntry(m.def, entry, entry.position, entry.rotation);
        }

        // A window or door whose wall is gone (and nowhere valid to go) is sold back, not left floating.
        var boxed = new List<int>();
        foreach (var (index, def) in openingsStaying)
        {
            var entry = editSession[index];
            Sync();
            if (CanPlaceOpening(def, entry.position, entry.rotation, out string why))
            {
                if (IsGone(entry)) SpawnFromEntry(def, entry, entry.position, entry.rotation);
                continue;
            }
            if (log) Debug.LogWarning($"[StorePlot] '{def.displayName}' has no wall to sit in ({why}); back in its box.", this);
            boxesOnSave.Add((entry.itemId, entry.paint, entry.position, false));
            boxed.Add(index);
            sold++;
        }

        foreach (var c in offColliders) if (c != null) c.enabled = true;
        foreach (var o in offOpenings) if (o != null) o.enabled = true;

        // 3. Apply: moved items are replaced at their new place, boxed openings go.
        foreach (int index in boxed) DespawnLive(editSession[index].live);
        foreach (var m in accepted)
        {
            var entry = editSession[m.index];
            SpawnFromEntry(m.def, entry, m.pos, m.rot);
            DespawnLive(entry.live);
        }
        needSync = true;

        // Windows and doors taken out of their boxes in edit mode: each box is used up.
        if (added != null)
        {
            var usedBoxes = new HashSet<ulong>();
            foreach (var n in added)
            {
                if (catalog == null || !catalog.TryGet(n.itemId, out var def) || def.worldNetworkPrefab == null ||
                    !WallOpening.IsOpening(def) || !IsFinite(n.position) || !IsFinite(n.rotation))
                { notBought++; continue; }
                if (!usedBoxes.Add(n.boxId) || !TryGetPieceBox(n.boxId, n.itemId, out var box))
                {
                    if (log) Debug.LogWarning($"[StorePlot] The box for '{def.displayName}' isn't in the store any more.", this);
                    notBought++;
                    continue;
                }

                Quaternion r = n.rotation.normalized;
                // The piece's own box (on the floor by the wall) mustn't count as in its way.
                var boxColliders = new List<Collider>();
                foreach (var c in box.GetComponentsInChildren<Collider>())
                    if (c.enabled) { c.enabled = false; boxColliders.Add(c); }
                bool ok = Allowed(def, n.position, r);
                foreach (var c in boxColliders) if (c != null) c.enabled = true;
                if (!ok) { notBought++; continue; }
                uint paint = box.ContainedPaint;
                box.NetworkObject.Despawn(true);
                SpawnEditItem(def, n.position, r, 0, 0, null, paint);
                needSync = true;
                bought++;
            }
        }

        // Windows and doors taken out of walls go back in their boxes, near where they were.
        foreach (var (itemId, paint, near, exact) in boxesOnSave) ServerSpawnBoxNear(itemId, paint, near, exact);
        boxesOnSave.Clear();

        if (log)
            Debug.Log($"[StorePlot] Edit of '{displayName}' saved: {moved} moved, {unchanged} unchanged, " +
                      $"{rejected} put back (see warnings above), {noPose} with no position from the editor, " +
                      $"{sold} removed, {bought} windows/doors put in, {notBought} not put in.", this);

        editSession.Clear();
        editSessionObjects.Clear();
        editorClientId.Value = NoOwner;
        if (CustomerNavMesh.Instance != null) CustomerNavMesh.Instance.MarkDirty(); // the layout may have changed
    }

    // The real item went away during the session (shouldn't happen; then it's spawned again from what
    // was recorded at the start).
    private static bool IsGone(EditEntry entry) => entry.live == null || !entry.live.IsSpawned;

    // A new item like the session's one (taking its current stock, price and paint while it's still
    // there, else what was recorded), at a pose.
    private void SpawnFromEntry(ItemDef def, EditEntry entry, Vector3 pos, Quaternion rot)
    {
        var live = entry.live;
        if (IsGone(entry))
        {
            SpawnEditItem(def, pos, rot, entry.units, entry.price, entry.stock, entry.paint, entry.mannequin);
            return;
        }
        SpawnEditItem(def, pos, rot,
                      live.IsStockCrate ? live.Units : 0,
                      live.TryGetComponent<Sellable>(out var sellable) ? sellable.Price : 0,
                      live.TryGetComponent<StockContainer>(out var container) ? container.ServerCopyStock() : null,
                      live.Paint,
                      live.GetComponentInChildren<Mannequin>() is Mannequin mannequin ? mannequin.ServerSave() : entry.mannequin);
    }

    // Despawn a session item, out of physics and its wall straight away (it's only destroyed at the end
    // of the frame, and later checks this frame mustn't see it).
    private static void DespawnLive(ItemPickupNet live)
    {
        if (live == null || !live.IsSpawned) return;
        foreach (var c in live.GetComponentsInChildren<Collider>()) c.enabled = false;
        foreach (var o in live.GetComponentsInChildren<WallOpening>()) o.enabled = false;
        // Placed in the scene: Netcode wants those despawned, not destroyed (late joiners get told it's gone).
        if (live.NetworkObject.IsSceneObject == true)
        {
            live.NetworkObject.Despawn(false);
            live.gameObject.SetActive(false);
        }
        else live.NetworkObject.Despawn(true);
    }

    /// <summary>Can this item be taken out (sold back) in edit mode? Windows, doors and wall items.</summary>
    public static bool CanRemoveInEdit(ItemDef def) =>
        def != null && (WallOpening.IsOpening(def) || PlacementCheck.GetMounting(def) != ItemPickupNet.Mounting.Floor);

    /// <summary>
    /// Server: take an item out of the edit session for good (it won't come back on save) and give
    /// Team part of its price back. Only windows, doors and wall items.
    /// </summary>
    public bool ServerRemoveEditItem(int index, ulong team, out int refund) => ServerRemoveEditItem(index, team, out refund, null);

    /// <summary>
    /// Same; a window or door goes back in its box at Box At (a floor spot the editor dropped it on)
    /// when given, otherwise near where it was.
    /// </summary>
    public bool ServerRemoveEditItem(int index, ulong team, out int refund, Vector3? boxAt)
    {
        refund = 0;
        if (!IsServer || !IsRenovating || index < 0 || index >= editSession.Count) return false;
        var entry = editSession[index];
        var catalog = ItemCatalog.Instance;
        if (entry.removed || catalog == null || !catalog.TryGet(entry.itemId, out var def) || !CanRemoveInEdit(def)) return false;

        entry.removed = true;
        editSession[index] = entry;
        DespawnLive(entry.live); // gone for everyone straight away

        // A window or door goes back in its box on the floor near where it was, straight away, so it can
        // be put in again in this session (the store may need it: its only front door).
        if (WallOpening.IsOpening(def))
        {
            if (boxAt.HasValue && IsInsideOrNear(boxAt.Value, 0.5f))
                ServerSpawnBoxNear(entry.itemId, entry.paint, boxAt.Value, exact: true);
            else
                ServerSpawnBoxNear(entry.itemId, entry.paint, entry.position);
            return true;
        }

        refund = RemovalRefund(def);
        var econ = EconomyManager.Instance;
        if (econ != null && econ.IsSpawned && team != NoOwner) econ.ServerAddMoney(team, refund);
        return true;
    }

    /// <summary>
    /// A delivery box in (or just outside) this store holding this window or door, not held for
    /// another team. Edit mode takes pieces out of these.
    /// </summary>
    public bool TryGetPieceBox(ulong boxId, int itemId, out ShipmentPackage box) =>
        TryGetBoxInStore(boxId, out box) && box.ContainedItemId == itemId;

    /// <summary>A delivery box in (or just outside) this store, not held for another team.</summary>
    public bool TryGetBoxInStore(ulong boxId, out ShipmentPackage box)
    {
        box = null;
        var nm = NetworkManager;
        if (nm == null || nm.SpawnManager == null || !nm.SpawnManager.SpawnedObjects.TryGetValue(boxId, out var no)) return false;
        if (!no.TryGetComponent(out box) || !IsInsideOrNear(no.transform.position, 1f)) return false;
        return !box.IsReservedAgainst(ownerTeamId.Value);
    }

    /// <summary>
    /// Server: put something back in a box on this store's floor near a point, straight away (e.g. a
    /// front wall type that was swapped out), so it can be used again in the same edit session.
    /// </summary>
    public void ServerQueueBoxOnSave(int itemId, uint paint, Vector3 near)
    {
        if (IsServer) ServerSpawnBoxNear(itemId, paint, near);
    }

    /// <summary>
    /// Server: put a window or door back in its shipment box, on this store's floor near a point (a spot
    /// that's clear, a little into the store). Without a clear spot it's set down there and settles.
    /// </summary>
    public NetworkObject ServerSpawnBoxNear(int itemId, uint paint, Vector3 near, bool exact = false)
    {
        if (!IsServer || ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemId, out var def)) return null;
        var prefab = PlacementCheck.CartBoxOf(def);
        if (prefab == null) prefab = def.GetShipmentPrefab();
        if (prefab == null) return null;

        float floor = FloorHeight;
        Bounds space = GetWorldBounds();
        Vector3 inward = space.center - near;
        inward.y = 0f;
        inward = inward.sqrMagnitude > 1e-4f ? inward.normalized : Vector3.forward;
        // Exact: right there (a spot on the floor), otherwise a little into the store from a wall.
        Vector3 start = new Vector3(near.x, floor, near.z) + (exact ? Vector3.zero : inward * 0.6f);
        Quaternion rot = Quaternion.LookRotation(inward, Vector3.up);
        float lift = PlacementCheck.PivotHeightAboveBase(prefab.gameObject);

        int ground = LayerMask.NameToLayer("Ground");
        int blocking = Physics.DefaultRaycastLayers & ~(ground >= 0 ? 1 << ground : 0);
        Vector3 spot = start + Vector3.up * (lift + 0.3f); // fallback: drop it there
        Physics.SyncTransforms();
        bool found = false;
        for (int ring = 0; ring <= 6 && !found; ring++)
            for (int k = 0; k < Mathf.Max(1, ring * 8) && !found; k++)
            {
                float a = k * Mathf.PI * 2f / Mathf.Max(1, ring * 8);
                Vector3 p = start + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * (ring * 0.45f);
                if (!Contains(p + Vector3.up * 0.1f)) continue;
                Vector3 at = p + Vector3.up * lift;
                if (PlacementCheck.FitsPrefab(prefab.gameObject, at, rot, blocking, Physics.DefaultRaycastLayers))
                {
                    spot = at;
                    found = true;
                }
            }

        var spawned = Instantiate(prefab, spot, rot);
        if (spawned.TryGetComponent<ShipmentPackage>(out var box))
        {
            box.ServerSetContents(itemId);
            box.ServerSetPaint(paint);
        }
        spawned.Spawn(true);
        return spawned;
    }

    /// <summary>What removing a wall item in edit mode gives back.</summary>
    public static int RemovalRefund(ItemDef def)
    {
        float share = BuiltWallSettings.Instance != null ? BuiltWallSettings.Instance.OpeningRefundFraction : 0.5f;
        // The lower of its normal and current price, so buying in a sale and selling later isn't a profit.
        return Mathf.FloorToInt(Mathf.Min(def.price, MarketModifiers.OrderCost(def)) * share);
    }

    private static readonly HashSet<int> WarnedNested = new();

    /// <summary>
    /// NGO can't spawn a prefab with a NetworkObject inside another one (only scene objects can), so a
    /// child's DoorNet would silently not work. Says how to fix the prefab, once per item.
    /// </summary>
    public static void WarnIfNestedNetworkObjects(ItemDef def, GameObject instance)
    {
        if (def == null || WarnedNested.Contains(def.id)) return;
        var all = instance.GetComponentsInChildren<NetworkObject>(true);
        if (all.Length <= 1) return;
        WarnedNested.Add(def.id);
        var names = new List<string>();
        foreach (var no in all) if (no.gameObject != instance) names.Add(no.name);
        Debug.LogError($"[StorePlot] '{def.displayName}' has a NetworkObject inside it ({string.Join(", ", names)}). " +
                       "Spawned items can only have one, on the root. Fix the prefab: remove the NetworkObject (and " +
                       "DoorNet) from the child, and put DoorMotion + DoorNet on the item's root instead, with the " +
                       "child's hinge as the DoorMotion leaf.", def.worldNetworkPrefab);
    }

    private void SpawnEditItem(ItemDef def, Vector3 pos, Quaternion rot, int units, int price, StockContainer.ZoneStock[] stock,
                               uint paint = 0, Mannequin.Saved mannequin = default)
    {
        var spawned = Instantiate(def.worldNetworkPrefab, pos, rot);
        WarnIfNestedNetworkObjects(def, spawned.gameObject);
        // Edit mode already let the player choose whether it falls, so it comes back exactly as left.
        if (spawned.TryGetComponent<ItemPickupNet>(out var item))
        {
            if (def.IsSize || def.IsDesign) item.ServerSetItemId(def.id);
            // Hung on a wall in edit mode? Then it stays up even if what's below it is picked up.
            // Windows and doors are always held by their wall.
            bool onWall = WallOpening.IsOpening(def) ||
                          (item.MountingType != ItemPickupNet.Mounting.Floor &&
                           PlacementCheck.HasWallBehind(def, pos, rot, PlacementCheck.DefaultWallMask));
            item.ServerPrepareFrozen(onWall);
            if (units > 0) item.ServerSetUnits(units);
            if (price > 0 && spawned.TryGetComponent<Sellable>(out var sellable)) sellable.ServerSetPrice(price, restore: true);
            if (paint != 0) item.ServerSetPaint(paint);
        }
        if (stock != null && spawned.TryGetComponent<StockContainer>(out var container))
            container.ServerPrepareStock(stock);
        // A lockable door belongs to this store.
        if (spawned.TryGetComponent<DoorNet>(out var door)) door.AssignStoreIfUnset(this);
        // A mannequin keeps its clothes and pose.
        if (mannequin.set && spawned.GetComponentInChildren<Mannequin>() is Mannequin dummy) dummy.ServerRestore(mannequin);
        spawned.Spawn(true);
    }

    /// <summary>True if the middle of the item at this pose is inside the store.</summary>
    public bool ContainsItem(ItemDef def, Vector3 position, Quaternion rotation)
    {
        Vector3 center = PlacementCheck.GetTestBox(def, position, rotation, out Vector3 c, out _) ? c : position;
        return Contains(center);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

    private static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.x) && float.IsFinite(q.y) && float.IsFinite(q.z) && float.IsFinite(q.w) &&
        (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w) > 1e-6f;

    /// <summary>
    /// Height (world Y) above which the edit camera draws nothing: the top of the store's
    /// space, or the override.
    /// </summary>
    public float GetEditCutHeight() => overrideCutHeight ? cutHeight : GetWorldBounds().max.y;

    /// <summary>
    /// Adds a world-space box for each piece of this store's space (base areas plus purchased
    /// segments) to the list. Used by edit mode to hide everything that isn't in the store.
    /// </summary>
    public void GetAreaBounds(List<Bounds> into)
    {
        foreach (var box in baseAreas)
            if (box != null) into.Add(BoxWorldBounds(box));
        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i))
                foreach (var box in segments[i].Areas) into.Add(BoxWorldBounds(box));
    }

    /// <summary>Every space box of the store, bought or not (base areas and all segments).</summary>
    public IEnumerable<BoxCollider> AllAreaBoxes
    {
        get
        {
            if (baseAreas != null) foreach (var box in baseAreas) if (box != null) yield return box;
            if (segments != null) foreach (var seg in segments) if (seg != null) foreach (var box in seg.Areas) yield return box;
        }
    }

    /// <summary>Adds the store's space boxes (base areas plus purchased segments) to the list.</summary>
    public void GetAreaBoxes(List<BoxCollider> into)
    {
        foreach (var box in baseAreas)
            if (box != null) into.Add(box);
        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i))
                foreach (var box in segments[i].Areas) into.Add(box);
    }

    // A box around the store's owned space (base + bought segments), for Contains' quick no.
    private Bounds ownedBounds;
    private bool boundsValid;

    private void InvalidateBounds() => boundsValid = false;

    private void BuildBounds()
    {
        boundsValid = true;
        bool any = false;
        void Add(BoxCollider box)
        {
            if (box == null) return;
            var b = BoxWorldBounds(box);
            if (any) ownedBounds.Encapsulate(b);
            else { ownedBounds = b; any = true; }
        }
        if (baseAreas != null) foreach (var box in baseAreas) Add(box);
        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i))
            {
                foreach (var box in segments[i].Areas) Add(box);
                foreach (var box in FalseWallBoxes(i)) Add(box);
            }
        if (!any) ownedBounds = new Bounds(transform.position, Vector3.zero);
        ownedBounds.Expand(0.02f);
    }

    private static Bounds BoxWorldBounds(BoxCollider box)
    {
        Vector3 c = box.center, e = box.size * 0.5f;
        var b = new Bounds(box.transform.TransformPoint(c), Vector3.zero);
        for (int i = 0; i < 8; i++)
            b.Encapsulate(box.transform.TransformPoint(c + new Vector3(
                (i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z)));
        return b;
    }

    /// <summary>
    /// Where a player should appear for this store: the Spawn Point if set, otherwise just
    /// outside the storefront facing in. The height is the store's floor; the player adjusts
    /// for its own size.
    /// </summary>
    public void GetSpawnPose(out Vector3 position, out Quaternion rotation)
    {
        if (spawnPoint != null)
        {
            position = spawnPoint.position;
            rotation = Quaternion.Euler(0f, spawnPoint.eulerAngles.y, 0f);
            return;
        }

        Bounds store = GetWorldBounds();
        float floor = store.min.y;

        // The storefront is where the renovation walls (or for-sale walls) stand.
        if (TryGetWallsCenter(renovationWalls, out Vector3 front) || TryGetWallsCenter(forSaleWalls, out front))
        {
            Vector3 outward = front - store.center;
            outward.y = 0f;
            if (outward.sqrMagnitude < 1e-4f) outward = Vector3.forward;
            outward.Normalize();

            position = new Vector3(front.x, floor, front.z) + outward * spawnDistance;
            rotation = Quaternion.LookRotation(-outward, Vector3.up);
            return;
        }

        // No storefront walls to go by: stand in the middle of the store.
        position = new Vector3(store.center.x, floor, store.center.z);
        rotation = Quaternion.identity;
    }

    /// <summary>Center of a set of wall objects (from their renderers/colliders, even while hidden).</summary>
    private static bool TryGetWallsCenter(GameObject[] walls, out Vector3 center)
    {
        center = default;
        if (walls == null) return false;

        bool any = false;
        Bounds b = default;
        foreach (var w in walls)
        {
            if (w == null) continue;
            foreach (var r in w.GetComponentsInChildren<Renderer>(true))
            {
                if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
            }
            if (!any) { b = new Bounds(w.transform.position, Vector3.zero); any = true; }
        }
        if (any) center = b.center;
        return any;
    }

    /// <summary>World-space box around the base space plus every purchased segment.</summary>
    public Bounds GetWorldBounds()
    {
        bool any = false;
        Bounds result = default;

        void Add(BoxCollider box)
        {
            if (box == null) return;
            Vector3 c = box.center, e = box.size * 0.5f;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = box.transform.TransformPoint(c + new Vector3(
                    (i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z));
                if (!any) { result = new Bounds(corner, Vector3.zero); any = true; }
                else result.Encapsulate(corner);
            }
        }

        foreach (var box in baseAreas) Add(box);
        for (int i = 0; i < SegmentCount; i++)
            if (IsSegmentPurchased(i))
                foreach (var box in segments[i].Areas) Add(box);

        return any ? result : new Bounds(transform.position, Vector3.one);
    }

    public void ServerUnlockSegment(int index)
    {
        if (!IsServer || index < 0 || index >= SegmentCount) return;
        purchasedSegments.Value |= 1 << index;
    }

    /// <summary>
    /// How many things are hung on a segment's walls or set into them (windows, doors). Unlocking takes
    /// those walls away, so they'd be left floating: they have to come off first. Works on every
    /// machine (from the spawned items).
    /// </summary>
    public int CountItemsOnSegmentWalls(int index)
    {
        if (index < 0 || index >= SegmentCount || segments[index].falseWalls == null) return 0;
        var walls = segments[index].falseWalls;
        bool InSegmentWall(Transform t)
        {
            foreach (var w in walls)
                if (w != null && w.activeInHierarchy && t.IsChildOf(w.transform)) return true;
            return false;
        }
        bool IsSegmentWall(Collider c) => InSegmentWall(c.transform);

        float floor = FloorHeight;
        int count = 0;
        var catalog = ItemCatalog.Instance;
        foreach (var item in ItemPickupNet.All)
        {
            if (item == null || !item.IsSpawned) continue;
            if (item.TryGetComponent<WallOpening>(out var o))
            {
                var host = CuttableWall.HostOf(o);
                if (host != null && InSegmentWall(host.transform)) count++;
                continue;
            }
            if (catalog == null || !catalog.TryGet(item.ItemId, out var def)) continue;
            if (PlacementCheck.IsHungAgainst(def, item.transform.position, item.transform.rotation, floor, IsSegmentWall)) count++;
        }
        return count;
    }

    public int GetSegmentPrice(int index) =>
        index >= 0 && index < SegmentCount ? segments[index].price : 0;

    public string GetSegmentName(int index) =>
        index >= 0 && index < SegmentCount ? segments[index].name : "";

    /// <summary>Server: is this position within buy range of one of a segment's walls?</summary>
    public bool IsNearSegmentWall(int index, Vector3 position)
    {
        if (index < 0 || index >= SegmentCount || segments[index].falseWalls == null) return false;
        foreach (var w in segments[index].falseWalls)
        {
            if (w == null || !w.activeInHierarchy) continue;
            foreach (var col in w.GetComponentsInChildren<Collider>())
                if (col.enabled && Vector3.Distance(col.ClosestPoint(position), position) <= buyRange) return true;
        }
        return false;
    }

    /* ========================= WALLS ========================= */

    private void ApplyWalls()
    {
        for (int i = 0; i < SegmentCount; i++)
        {
            bool open = IsSegmentPurchased(i);
            var walls = segments[i].falseWalls;
            if (walls == null) continue;
            foreach (var w in walls)
                if (w != null) w.SetActive(!open);
        }
        // Wall panels on false walls go with them.
        if (wallPanels != null)
            foreach (var p in wallPanels)
                if (p != null && p.showWith != null) p.gameObject.SetActive(p.showWith.activeSelf);
    }

    /// <summary>For-sale walls while unowned; owner-only visuals for the owner's screen only.</summary>
    private void ApplyOwnerVisuals()
    {
        if (forSaleWalls != null)
            foreach (var w in forSaleWalls)
                if (w != null) w.SetActive(!HasOwner);

        bool mine = false;
        var nm = NetworkManager.Singleton;
        if (nm != null && nm.IsListening) mine = IsAuthorized(nm.LocalClientId);

        if (ownerOnlyVisuals != null)
            foreach (var v in ownerOnlyVisuals)
                if (v != null) v.SetActive(mine);

        ApplyDoors();
    }

    /* ========================= BUYING ========================= */

    public bool IsForSale => !HasOwner;

    /// <summary>Server: is this position within buy range of one of the for-sale walls?</summary>
    public bool IsNearForSaleWall(Vector3 position)
    {
        if (forSaleWalls == null) return false;
        foreach (var w in forSaleWalls)
        {
            if (w == null || !w.activeInHierarchy) continue;
            foreach (var col in w.GetComponentsInChildren<Collider>())
            {
                if (!col.enabled) continue;
                if (Vector3.Distance(col.ClosestPoint(position), position) <= buyRange) return true;
            }
        }
        return false;
    }

    /* ========================= STATUS ========================= */

    /// <summary>Human-readable owner, e.g. "Team 0 [Client 0 (Host, You)]", or "nobody".</summary>
    public string OwnerLabel
    {
        get
        {
            if (!HasOwner) return "nobody";
            ulong team = ownerTeamId.Value;

            var mall = MallManager.Instance;
            var members = mall != null ? mall.GetTeamMembers(team) : new List<ulong>();
            if (members.Count == 0) return $"Team {team} [nobody online]";

            var nm = NetworkManager.Singleton;
            var names = new List<string>();
            foreach (ulong id in members)
            {
                var tags = new List<string>();
                if (id == NetworkManager.ServerClientId) tags.Add("Host");
                if (nm != null && nm.IsListening && id == nm.LocalClientId) tags.Add("You");
                names.Add(tags.Count > 0 ? $"Client {id} ({string.Join(", ", tags)})" : $"Client {id}");
            }
            return $"Team {team} [{string.Join(", ", names)}]";
        }
    }

    private string BuildStatus()
    {
        if (!Application.isPlaying || !IsSpawned)
            return isStarterPlot ? $"Starter store, start money {startingMoney}" : $"Buy-only, price {price}";

        string state = !HasOwner ? $"FOR SALE ({price})" : IsRenovating ? "Renovating"
                     : closedByOwner.Value ? "Closed" : "Open";
        return $"Owner: {OwnerLabel} | {state}";
    }

    private void UpdateStatus() => status = BuildStatus();

    private void ApplyRenovationWalls()
    {
        if (renovationWalls == null) return;
        foreach (var w in renovationWalls)
            if (w != null) w.SetActive(IsRenovating);
    }

    /* ========================= EDITOR ========================= */

    private void OnDrawGizmos()
    {
        bool playing = Application.isPlaying && IsSpawned;

        Gizmos.color = playing && HasOwner ? new Color(0.2f, 0.9f, 0.3f, 0.6f) : new Color(0.2f, 0.8f, 1f, 0.6f);
        foreach (var box in baseAreas) DrawBox(box);

        if (segments != null)
        {
            for (int i = 0; i < segments.Length; i++)
            {
                Gizmos.color = playing && IsSegmentPurchased(i)
                    ? new Color(0.2f, 0.9f, 0.3f, 0.6f)
                    : new Color(1f, 0.8f, 0.1f, 0.6f);
                if (segments[i] != null)
                    foreach (var box in segments[i].Areas) DrawBox(box);
            }
        }

#if UNITY_EDITOR
        // Name, owner and state floating above the store in the Scene view.
        Vector3 top = transform.position;
        bool found = false;
        foreach (var box in baseAreas)
        {
            if (box == null) continue;
            Vector3 p = box.transform.TransformPoint(box.center + Vector3.up * box.size.y * 0.5f);
            if (!found || p.y > top.y) { top = new Vector3(p.x, p.y, p.z); found = true; }
        }
        var style = new GUIStyle(UnityEditor.EditorStyles.boldLabel) { alignment = TextAnchor.MiddleCenter };
        style.normal.textColor = !playing ? Color.white : HasOwner ? new Color(0.4f, 1f, 0.5f) : new Color(1f, 0.85f, 0.3f);
        UnityEditor.Handles.Label(top + Vector3.up * 0.5f, $"{displayName} (#{plotId})\n{BuildStatus()}", style);
#endif
    }

#if UNITY_EDITOR
    // Segments used to have one Area; move it into the Areas list so nothing set up is lost.
    private void OnValidate()
    {
        if (segments == null) return;
        bool changed = false;
        foreach (var seg in segments)
        {
            if (seg?.area == null) continue;
            if (seg.areas == null || Array.IndexOf(seg.areas, seg.area) < 0)
            {
                var list = new List<BoxCollider>(seg.areas ?? Array.Empty<BoxCollider>()) { seg.area };
                seg.areas = list.ToArray();
            }
            seg.area = null;
            changed = true;
        }
        if (changed) UnityEditor.EditorUtility.SetDirty(this);
    }
#endif

    private void OnDrawGizmosSelected()
    {
        // Shipment zones: pink boxes with a line back to the store.
        if (shipmentZones != null)
        {
            Vector3 storeCenter = GetWorldBounds().center;
            foreach (var z in shipmentZones)
            {
                if (z == null) continue;
                Gizmos.color = new Color(1f, 0.6f, 0.9f, 0.9f);
                DrawBox(z);
                Gizmos.color = new Color(1f, 0.6f, 0.9f, 0.35f);
                Gizmos.DrawLine(storeCenter, z.transform.TransformPoint(z.center));
            }
        }

        // Outline the wall sections this store treats as its storefront (numbered like in edit mode).
        var found = FindFrontModules();
        for (int i = 0; i < found.Count; i++)
        {
            Bounds mb = WallModule.GeometryBounds(found[i].module.gameObject);
            Gizmos.color = new Color(1f, 0.75f, 0.2f, 0.9f);
            Gizmos.DrawWireCube(mb.center, mb.size);
#if UNITY_EDITOR
            UnityEditor.Handles.Label(mb.center, $"{i + 1}");
#endif
        }

        // Show the edit-view cut as a flat outline at its height.
        Bounds b = GetWorldBounds();
        float y = GetEditCutHeight();
        Gizmos.color = new Color(0.3f, 0.9f, 1f, 0.8f);
        Gizmos.DrawWireCube(new Vector3(b.center.x, y, b.center.z), new Vector3(b.size.x + 1f, 0.01f, b.size.z + 1f));
    }

    private static void DrawBox(BoxCollider box)
    {
        if (box == null) return;
        Gizmos.matrix = box.transform.localToWorldMatrix;
        Gizmos.DrawWireCube(box.center, box.size);
        Gizmos.matrix = Matrix4x4.identity;
    }
}