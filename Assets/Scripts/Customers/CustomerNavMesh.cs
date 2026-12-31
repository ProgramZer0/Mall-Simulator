using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.AI;
using Debug = UnityEngine.Debug;

/// <summary>
/// Host: the walkable area customers path on, built at runtime from the mall's colliders and kept up
/// to date. Anything placed, moved, built or removed marks it changed; a moment after the last change
/// it's updated in the background (only the parts that changed are rebuilt).
///
/// Left out: shelf products, players, carts, doors (customers walk through doorways), edit-mode
/// copies and trigger colliders. Placed items are added as boxes of their colliders' shapes on any
/// layer (see AddItems). Put this on the same object as the CustomerManager; it's added
/// automatically if missing.
/// </summary>
public class CustomerNavMesh : MonoBehaviour
{
    public static CustomerNavMesh Instance { get; private set; }

    [Tooltip("Optional: a BoxCollider covering everywhere customers can walk. Empty = every store's space " +
             "and the customer entrances, grown by Margin.")]
    [SerializeField] private BoxCollider area;
    [SerializeField] private float margin = 30f;

    [Tooltip("Layers whose colliders are walked on or around. Leave out layers that only hold small " +
             "loose things or players; it makes updates quicker.")]
    [SerializeField] private LayerMask layers = ~0;

    [Header("Customer size")]
    [SerializeField] private float agentRadius = 0.3f;
    [SerializeField] private float agentHeight = 1.8f;
    [SerializeField] private float maxStep = 0.35f;
    [SerializeField] private float maxSlope = 40f;

    [Header("Avoid zones")]
    [Tooltip("The navigation area Avoid zones (CustomerNoWalkZone set to Avoid) mark the floor with. 3 or " +
             "higher, and not used for anything else (name it 'Customer Avoid' under Navigation > Areas if you like).")]
    [Range(3, 31)] [SerializeField] private int avoidArea = 3;
    [Tooltip("How many times longer a path through an Avoid zone counts as. Higher: they go further round to keep out.")]
    [Min(1f)] [SerializeField] private float avoidCost = 20f;

    [Header("Staff doors")]
    [Tooltip("The navigation area the doorways of doors customers can't use (staff, back rooms, docks) are " +
             "marked with, and No Walk zones (CustomerNoWalkZone) too. 3 or higher, not the avoid area, and not used for anything else (name it 'Staff Only' " +
             "under Navigation > Areas if you like). Customers never path through it; players' guides (Find My " +
             "Dock) do.")]
    [Range(3, 31)] [SerializeField] private int staffArea = 4;
    [Tooltip("The same for locked doors (and the doors of stores nobody owns). Find My Dock only goes through " +
             "these when your team can unlock them. 3 or higher, not either of the others.")]
    [Range(3, 31)] [SerializeField] private int lockedArea = 5;
    [Tooltip("The navigation area escalator links are in (so customers pushing a stroller can find a way without " +
             "them). 3 or higher, not any of the others.")]
    [Range(3, 31)] [SerializeField] private int escalatorArea = 6;

    /// <summary>The navigation area staff-only doorways are marked with.</summary>
    public static int StaffArea { get; private set; } = 4;

    /// <summary>The navigation area locked doorways are marked with.</summary>
    public static int LockedArea { get; private set; } = 5;

    /// <summary>The navigation area escalator links are in.</summary>
    public static int EscalatorArea { get; private set; } = 6;

    /// <summary>Where a customer may walk without riding an escalator (pushing a stroller).</summary>
    public static int NoEscalatorMask => CustomerMask & ~(1 << EscalatorArea);

    /// <summary>Everywhere a customer may walk (not through staff-only or locked doorways).</summary>
    public static int CustomerMask => NavMesh.AllAreas & ~(1 << StaffArea) & ~(1 << LockedArea);

    /// <summary>
    /// Something on this machine needs the walkable area (Find My Dock's line). The host always builds it
    /// (for customers); anyone else only while this is on.
    /// </summary>
    public static bool NeededHere { get; set; }

    /// <summary>The navigation area Avoid zones mark.</summary>
    public static int AvoidArea { get; private set; } = 3;

    /// <summary>Every area but the avoid area: for "can I walk straight there" checks that shouldn't cut through it.</summary>
    public static int PreferMask => CustomerMask & ~(1 << AvoidArea);

    [Tooltip("Seconds after the last change before updating (a burst of changes is done together).")]
    [SerializeField] private float rebuildDelay = 1.5f;
    [SerializeField] private bool logBuilds = true;

    /// <summary>The layers walked on (for Find My Dock's debug messages).</summary>
    public LayerMask Layers => layers;

    /// <summary>The space the walkable area was last built over.</summary>
    public Bounds BuiltBounds { get; private set; }

    /// <summary>Built at least once (customers can start walking).</summary>
    public bool Ready { get; private set; }

    /// <summary>Where it's at, in words (for messages).</summary>
    public string Describe()
    {
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (nm == null || (!nm.IsServer && !NeededHere)) return "the walkable area is only built on the host";
        if (building != null) return $"the walkable area is still being built ({buildTimer.Elapsed.TotalSeconds:0.0} s so far)";
        if (!Ready) return "the walkable area hasn't been built yet";
        return $"walkable area ready ({sources.Count} colliders)";
    }

    private NavMeshData data;
    private NavMeshDataInstance dataInstance;
    private NavMeshBuildSettings settings;
    private AsyncOperation building;
    private readonly Stopwatch buildTimer = new();
    private double prepMs;
    private readonly List<NavMeshBuildSource> sources = new();
    private readonly List<NavMeshBuildMarkup> markups = new();
    private int zonesIn, zonesOut;
    private bool pending = true;
    private float lastChange = -999f;
    private float nextPoll;
    private int seenItems = -1, seenWalls = -1, seenOpenings = -1, seenDoors = -1, seenZones = -1;

    private void Awake() => Instance = this;

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (dataInstance.valid) dataInstance.Remove();
    }

    /// <summary>Something customers walk on or around changed: update soon.</summary>
    public void MarkDirty()
    {
        pending = true;
        lastChange = Time.time;
    }

    private void Update()
    {
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (nm == null || (!nm.IsServer && !NeededHere)) return; // the host paths customers; others only for Find My Dock

        if (Time.time >= nextPoll)
        {
            nextPoll = Time.time + 0.5f;
            if (ItemPickupNet.LayoutVersion != seenItems || CuttableWall.Version != seenWalls ||
                WallOpening.Version != seenOpenings || DoorNet.CustomerVersion != seenDoors ||
                CustomerNoWalkZone.Version != seenZones)
            {
                if (seenItems >= 0) MarkDirty();
                seenItems = ItemPickupNet.LayoutVersion;
                seenWalls = CuttableWall.Version;
                seenOpenings = WallOpening.Version;
                seenDoors = DoorNet.CustomerVersion;
                seenZones = CustomerNoWalkZone.Version;
            }
        }

        if (building != null)
        {
            if (!building.isDone) return;
            building = null;
            Ready = true;
            Escalator.AfterBuild(); // their links onto the new floor, and checked
            if (logBuilds)
                Debug.Log($"[CustomerNavMesh] Updated in {buildTimer.ElapsedMilliseconds} ms ({prepMs:0.0} ms of it on the main thread, {sources.Count} colliders, " +
                          $"{zonesIn} No Walk zone(s){(zonesOut > 0 ? $", {zonesOut} outside and left out" : "")}, over {BuiltBounds.min} to {BuiltBounds.max}).", this);
        }
        if (pending && Time.time - lastChange >= (Ready ? rebuildDelay : 0f)) Build();
    }

    private void Build()
    {
        pending = false;
        buildTimer.Restart();

        AvoidArea = avoidArea;
        // (Three different areas, even if they were set the same.)
        StaffArea = Unused(staffArea, avoidArea, -1);
        LockedArea = Unused(lockedArea, avoidArea, StaffArea);
        EscalatorArea = escalatorArea;
        for (int i = 0; i < 29 && (EscalatorArea == avoidArea || EscalatorArea == StaffArea || EscalatorArea == LockedArea); i++)
            EscalatorArea = 3 + (escalatorArea - 3 + i + 1) % 29;
        NavMesh.SetAreaCost(avoidArea, avoidCost);
        settings = NavMesh.GetSettingsByID(0);
        settings.agentRadius = agentRadius;
        settings.agentHeight = agentHeight;
        settings.agentClimb = maxStep;
        settings.agentSlope = maxSlope;

        Bounds bounds = BuildBounds();
        BuiltBounds = bounds;
        NavMeshBuilder.CollectSources(bounds, layers, NavMeshCollectGeometry.PhysicsColliders, 0, markups, sources);
        AddedAsItem.Clear();
        sources.RemoveAll(Skip);
        BoxUnreadableMeshes();
        AddItems(bounds);
        AddDoorBlockers(bounds);
        zonesIn = zonesOut = 0;
        foreach (var zone in CustomerNoWalkZone.All)
        {
            if (zone == null) continue;
            if (bounds.Intersects(zone.WorldBounds)) { sources.Add(zone.ToSource(avoidArea, StaffArea, agentRadius)); zonesIn++; }
            else
            {
                zonesOut++;
                if (logBuilds) Debug.LogWarning($"[CustomerNavMesh] No Walk zone '{zone.name}' at {zone.WorldBounds.center} is outside the walkable area's build ({bounds.min} to {bounds.max}): it's left out.", zone);
            }
        }
        // Escalators: their steps kept out of customers' area (they cross by the one-way link).
        foreach (var esc in Escalator.All)
            if (esc != null && esc.TryGetSource(StaffArea, out var escSource)) sources.Add(escSource);

        if (data == null)
        {
            data = new NavMeshData(settings.agentTypeID);
            dataInstance = NavMesh.AddNavMeshData(data);
        }
        building = NavMeshBuilder.UpdateNavMeshDataAsync(data, settings, sources, bounds);
        prepMs = buildTimer.Elapsed.TotalMilliseconds; // the part on the main thread (the rest runs in the background)
    }

    private static int Unused(int want, int a, int b)
    {
        for (int i = 0; i < 29; i++)
        {
            int v = 3 + (want - 3 + i) % 29;
            if (v != a && v != b) return v;
        }
        return want;
    }

    // A mesh collider whose model doesn't have Read/Write on can't be read in a build (the editor lets it,
    // with a warning): use its bounding box instead, which works everywhere.
    private void BoxUnreadableMeshes()
    {
        for (int i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if (s.shape != NavMeshBuildSourceShape.Mesh || !(s.sourceObject is Mesh mesh) || mesh.isReadable) continue;
            var b = mesh.bounds;
            sources[i] = new NavMeshBuildSource
            {
                shape = NavMeshBuildSourceShape.Box,
                transform = s.transform * Matrix4x4.Translate(b.center),
                size = b.size,
                area = s.area,
                component = s.component,
            };
        }
    }

    private static bool Skip(NavMeshBuildSource s)
    {
        var c = s.component;
        if (c == null) return false;
        if (c is Collider col && col.isTrigger) return true;
        if (c.TryGetComponent<StockModel>(out _)) return true; // shelf products
        return c.GetComponentInParent<PlayerController3D>() != null ||
               c.GetComponentInParent<CartNet>() != null ||
               c.GetComponentInParent<DoorMotion>() != null ||
               c.GetComponentInParent<EditLocalItem>() != null ||
               c.GetComponentInParent<CustomerView>() != null ||
               IsAddedAsItem(c.GetComponentInParent<ItemPickupNet>()); // added by AddItems instead
    }

    // Windows and doors keep their real colliders (a doorway's gap matters); other placed things are boxes.
    private static bool IsAddedAsItem(ItemPickupNet item)
    {
        if (item == null) return false;
        if (!AddedAsItem.TryGetValue(item, out bool yes))
            AddedAsItem[item] = yes = item.GetComponentInChildren<WallOpening>(true) == null &&
                                      item.GetComponentInChildren<DoorNet>(true) == null;
        return yes;
    }

    // Per build: whether each item is added as boxes (many of its colliders ask).
    private static readonly Dictionary<ItemPickupNet, bool> AddedAsItem = new();
    private readonly List<Collider> itemColliders = new();

    // Placed things (furniture, shelves, boxes on the floor) as solid shapes, whatever layer they're on and
    // even while their colliders are switched off (hidden on the host during store edit mode), so customers
    // always walk around them. Flat things (rugs, mats) stay walkable.
    private void AddItems(Bounds area)
    {
        foreach (var item in ItemPickupNet.All)
        {
            if (!IsAddedAsItem(item) || item.IsOnCart ||
                item.GetComponentInParent<EditLocalItem>() != null) continue;
            item.GetComponentsInChildren(true, itemColliders);
            foreach (var col in itemColliders)
            {
                if (col.isTrigger || col.GetComponentInParent<StockModel>() != null) continue;
                if (!TryLocalBox(col, out Vector3 center, out Vector3 size)) continue;
                Matrix4x4 m = col.transform.localToWorldMatrix * Matrix4x4.Translate(center);
                Vector3 world = Vector3.Scale(size, col.transform.lossyScale);
                Vector3 pos = m.GetColumn(3);
                if (Mathf.Abs(world.y) < maxStep * 0.5f) continue; // flat: walk on it
                if (!area.Contains(pos)) continue;
                sources.Add(new NavMeshBuildSource
                {
                    shape = NavMeshBuildSourceShape.Box,
                    size = size,
                    transform = m,
                    area = 0,
                    component = col,
                });
            }
        }
    }

    // A collider's shape as a box in its own space (works while it's switched off).
    private static bool TryLocalBox(Collider col, out Vector3 center, out Vector3 size)
    {
        switch (col)
        {
            case BoxCollider b: center = b.center; size = b.size; return true;
            case SphereCollider sp: center = sp.center; size = Vector3.one * sp.radius * 2f; return true;
            case CapsuleCollider cap:
            {
                center = cap.center;
                float d = cap.radius * 2f;
                size = new Vector3(d, d, d);
                size[cap.direction] = Mathf.Max(d, cap.height);
                return true;
            }
            case MeshCollider mc when mc.sharedMesh != null:
                center = mc.sharedMesh.bounds.center;
                size = mc.sharedMesh.bounds.size;
                return true;
        }
        center = size = Vector3.zero;
        return false;
    }

    private const int NotWalkableArea = 1; // Unity's built-in "Not Walkable"

    // Door leaves are left out above (doorways are walkable). Doorways of doors customers mustn't use
    // (locked, or manual and not public: staff, back rooms, docks) are marked Staff Only: customers'
    // paths leave that area out, so to them it's a wall, but players' guides can go through.
    private void AddDoorBlockers(Bounds area)
    {
        foreach (var door in DoorNet.All)
        {
            if (door == null || door.CustomersCanUse || !door.TryGetComponent<DoorMotion>(out var motion) ||
                !motion.TryGetClosedBounds(out var b) || !area.Intersects(b)) continue;
            Vector3 size = b.size;
            size.x = Mathf.Max(size.x, 0.7f); // a thin leaf would slip between the build's samples
            size.z = Mathf.Max(size.z, 0.7f);
            size.y += 0.6f; // reaches the floor under the leaf
            sources.Add(new NavMeshBuildSource
            {
                shape = NavMeshBuildSourceShape.ModifierBox,
                size = size,
                transform = Matrix4x4.TRS(b.center - Vector3.up * 0.3f, Quaternion.identity, Vector3.one),
                // A door nobody can open (its store has it shut: a section not bought yet, renovating): not a
                // doorway at all, a wall, so no one's guided through it. Locked: Locked; else Staff Only.
                area = door.IsShutByStore ? NotWalkableArea : door.IsLocked ? LockedArea : StaffArea,
            });
        }
    }

    private Bounds BuildBounds()
    {
        if (area != null) return area.bounds;
        bool any = false;
        Bounds b = default;
        void Add(Bounds x)
        {
            if (!any) { b = x; any = true; }
            else b.Encapsulate(x);
        }
        if (MallManager.Instance != null)
            foreach (var plot in MallManager.Instance.Plots) if (plot != null) Add(plot.GetWorldBounds());
        foreach (var sp in CustomerSpawnPoint.All) if (sp != null) Add(new Bounds(sp.transform.position, Vector3.one));
        // Docks and truck bays too (they can sit outside the stores' plots): players are shown the way there.
        foreach (var dock in LoadingDockZone.All) if (dock != null && dock.TryGetBounds(out var db)) Add(db);
        foreach (var bay in TruckBay.All) if (bay != null) Add(new Bounds(bay.transform.position, Vector3.one * 2f));
        if (!any) b = new Bounds(transform.position, Vector3.one * 100f);
        b.Expand(new Vector3(margin * 2f, 10f, margin * 2f));
        return b;
    }
}
