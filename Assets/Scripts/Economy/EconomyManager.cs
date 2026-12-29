using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Money and orders. Put this on the MallManager object (it shares that NetworkObject).
///
/// Money belongs to a team (by default each player is their own team, so it's each player's
/// money; with co-op on, teammates share a wallet). The host owns every number; clients see
/// them through synced lists and ask the host to spend.
///
/// Ordering: one purchase can hold several items. The host checks the store is yours, charges
/// the team and starts one delivery. Each item arrives as its own box (ItemDef > Shipment
/// Prefab), all at once, packed into the store's shipment zones wherever they fit. The countdown
/// only runs while there's room for the whole delivery; while there isn't, it pauses.
///
/// For the ordering GUI:
///   EconomyManager.Instance.LocalMoney                         money of your team
///   EconomyManager.Instance.MoneyChanged                       event when any team's money changes
///   EconomyManager.Instance.Order(plotId, itemIds, quantities, seconds)   place a purchase
///   EconomyManager.Instance.Order(plotId, itemId, quantity, seconds)      one kind of item
///   EconomyManager.Instance.OrderResultReceived                event with the host's answer
///   EconomyManager.Instance.GetOrdersForTeam(team)             pending deliveries
///   EconomyManager.Instance.GetOrderLines(orderId)             what's in one
///   EconomyManager.Instance.SecondsUntil(order) / IsBlocked(order)
/// </summary>
public partial class EconomyManager : NetworkBehaviour, ISaveable
{
    public static EconomyManager Instance { get; private set; }

    public enum OrderResult : byte
    {
        Ordered,
        NotYourStore,
        NoShipmentAreas, // the store has no shipment zones set up
        TooBig,          // couldn't fit in the store's zones even if they were empty, so it would never arrive
        UnknownItem,
        BadQuantity,
        NotEnoughMoney,
        LevelTooLow,     // an item needs a higher team level (ItemDef Min Level)
        NeedsLicense,    // an item is in a licensed category the team doesn't hold (LicenseManager)
        NeedsFranchise,  // a franchise's item, and the team doesn't hold the franchise (FranchiseManager)
        CantAddOn,       // Add To Delivery: level too low, nothing on its way to add to, or it wouldn't fit in that truck
        NotYourDesign,   // a Clothing Maker design that's another team's exclusive, or a limited drop that's been made
    }

    [Header("Deliveries")]
    [Tooltip("Seconds a delivery is held for the team that ordered it before anyone may take it (GDD: 10 minutes).")]
    [SerializeField] private float reservationSeconds = 600f;

    /// <summary>How long a delivery is held for the team that ordered it (seconds).</summary>
    public float ReservationSeconds => reservationSeconds;
    [Tooltip("A delivery's boxes come down one at a time, this many seconds apart (0: all at once).")]
    [SerializeField, Min(0f)] private float boxSpawnInterval = 0.3f;
    [Tooltip("One delivery at a time per store: another order waits in line, and its clock only starts once the one " +
             "ahead of it has been delivered. Off: every order counts down at once.")]
    [SerializeField] private bool oneDeliveryAtATime = true;
    [Tooltip("Most items (boxes) one purchase may contain.")]
    [SerializeField] private int maxItemsPerOrder = 100;
    [Tooltip("What a delivery box may not overlap when it's set down (items, boxes, walls, players...). " +
             "The Ground layer never counts, so boxes can sit on the floor.")]
    [SerializeField] private LayerMask shipmentBlockingMask = ~0;
    [Tooltip("How finely (meters) the zone floor is searched for a free spot. Smaller packs tighter but costs more.")]
    [SerializeField] private float packStep = 0.2f;
    [Tooltip("A delivery that's due but has no room at the dock looks again this often (seconds).")]
    [SerializeField] private float fitCheckInterval = 1f;

    [Header("Trucks (stores whose dock has Truck Bays)")]
    [Tooltip("The delivery trucks, smallest first (small, medium, large). A shipment comes in the smallest whose " +
             "cargo floor it fills no more than Truck Max Fill of. Empty: deliveries are set down on the shipment " +
             "spots as before.")]
    [SerializeField] private DeliveryTruck[] truckPrefabs = new DeliveryTruck[0];
    [Tooltip("How much of a truck's cargo floor a shipment may take (0.75 = 75%) before it needs the next size.")]
    [SerializeField, Range(0.2f, 1f)] private float truckMaxFill = 0.75f;
    [Tooltip("No delivery comes sooner than this (seconds), whatever the truck size, items or Logistics perks. " +
             "Dev orders aren't held to it.")]
    [SerializeField, Min(0f)] private float minDeliverySeconds = 60f;
    [Tooltip("Seconds added to (or taken off) the delivery time for each truck size: small, medium, large.")]
    [SerializeField] private float[] truckSizeSeconds = { -30f, 0f, 45f };
    [Tooltip("Delivery time = the slowest item's time + this much of all the items' times added up (0.05 = 5%) " +
             "+ the truck size's seconds (then Logistics perks).")]
    [SerializeField, Range(0f, 1f)] private float truckTotalTimeShare = 0.05f;
    [Tooltip("Seconds the truck waits at the dock for its team to open its door. Then the door opens by itself and " +
             "what's on it is anyone's: the truck stays until it's been emptied.")]
    [SerializeField, Min(10f)] private float truckDoorWaitSeconds = 180f;
    [Tooltip("Seconds its team has to unload once they've opened it. Then what's still on it is anyone's: the truck " +
             "stays until it's been emptied.")]
    [SerializeField, Min(10f)] private float truckUnloadSeconds = 120f;
    [Tooltip("The most trucks one store can have parked at one dock at a time. More wait for a bay (or go to " +
             "another dock).")]
    [SerializeField, Min(1)] private int maxTrucksPerDock = 2;
    [Tooltip("A truck parks at the free bay closest to its store. A bay on another floor counts as this many meters " +
             "further for each meter up or down (so a bay on the store's own floor wins unless it's much further).")]
    [SerializeField, Min(0f)] private float truckOtherFloorWeight = 10f;
    [Tooltip("Bigger trucks get longer: Truck Door Wait Seconds and Truck Unload Seconds are multiplied by this, one " +
             "per truck size (in Truck Prefabs' order, smallest first; past the end: the last one). 1 = as set.")]
    [SerializeField] private float[] truckTimeBySize = { 1f, 1.5f, 2f };
    [Tooltip("Team level that unlocks Add To Delivery (checking out onto a delivery already on its way).")]
    [SerializeField, Min(0)] private int addOnMinLevel = 25;
    [Tooltip("Add To Delivery: items checked out onto a delivery already on its way add " +
             "this many seconds to its time, plus Add On Time Share of the new items' own slowest delivery time " +
             "(then Logistics perks).")]
    [SerializeField, Min(0f)] private float addOnSeconds = 30f;
    [SerializeField, Range(0f, 1f)] private float addOnTimeShare = 0.25f;
    [Tooltip("Special market orders come by hand (a delivery guy per item, see CustomerManager): seconds between " +
             "one guy and the next for the same order.")]
    [SerializeField, Min(0f)] private float courierGapSeconds = 3f;
    [Tooltip("Emptied: it leaves this many seconds later.")]
    [SerializeField, Min(0f)] private float truckLeaveWhenEmptySeconds = 4f;
    [Tooltip("Someone's in the truck as its door comes down: it goes back up, their team pays this fine, and they " +
             "get Truck Get Out Seconds more to get out.")]
    [SerializeField, Min(0)] private int truckInsideFine = 50;
    [SerializeField, Min(1f)] private float truckGetOutSeconds = 10f;

    [Header("Development")]
    [Tooltip("O = order Dev Order Item Id for the store you're standing in. M = give your team Dev Money Amount. " +
             "Turn off once the ordering GUI exists.")]
    [SerializeField] private bool devHotkeys = true;
    [SerializeField] private int devOrderItemId = 1;
    [SerializeField] private int devOrderQuantity = 1;
    [SerializeField] private float devDeliverySeconds = 10f;
    [SerializeField] private int devMoneyAmount = 1000;
    [Tooltip("Small on-screen readout of your money and pending deliveries.")]
    [SerializeField] private bool showDebugHud = true;

    /* ========================= SYNCED STATE ========================= */

    public struct TeamMoney : INetworkSerializable, IEquatable<TeamMoney>
    {
        public ulong teamId;
        public int money;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref teamId);
            s.SerializeValue(ref money);
        }

        public bool Equals(TeamMoney o) => teamId == o.teamId && money == o.money;
    }

    /// <summary>One pending delivery (one purchase).</summary>
    public struct OrderInfo : INetworkSerializable, IEquatable<OrderInfo>
    {
        public int orderId;
        public ulong teamId;
        public int plotId;
        public int boxCount;     // total items = boxes
        public float remaining;  // seconds left as of stampTime
        public double stampTime; // server time when remaining was recorded
        public bool blocked;     // due, but no room in the shipment zones yet: waiting
        public bool inLine;      // behind another delivery to the same store: its clock hasn't started
        public int cost;         // what it cost (for a refund)
        public sbyte truckSize;  // which truck brings it (-1: none, set down on the shipment spots)
        public byte stage;       // trucks: 0 on its way, 1 waiting for a bay, 2 at the dock (door shut), 3 unloading, 4 door closing, 7 open to anyone
        public double deadline;  // trucks: server time it opens to anyone (stages 2 and 3)

        public const byte OnItsWay = 0, WaitingForBay = 1, AtDock = 2, Unloading = 3, Closing = 4;
        /// <summary>Trucks: its team's time ran out, so its door's open and anyone may take what's on it. It leaves once it's empty.</summary>
        public const byte Free = 7;
        /// <summary>Truck Size for a delivery brought by hand (the delivery guy): one item.</summary>
        public const sbyte ByHand = -2;
        /// <summary>By hand: he's walking in (Courier Coming), or waiting outside the store until Deadline (Courier Waiting).</summary>
        public const byte CourierComing = 5, CourierWaiting = 6;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref orderId);
            s.SerializeValue(ref teamId);
            s.SerializeValue(ref plotId);
            s.SerializeValue(ref boxCount);
            s.SerializeValue(ref remaining);
            s.SerializeValue(ref stampTime);
            s.SerializeValue(ref blocked);
            s.SerializeValue(ref inLine);
            s.SerializeValue(ref cost);
            s.SerializeValue(ref truckSize);
            s.SerializeValue(ref stage);
            s.SerializeValue(ref deadline);
        }

        public bool Equals(OrderInfo o) =>
            orderId == o.orderId && teamId == o.teamId && plotId == o.plotId && boxCount == o.boxCount &&
            remaining.Equals(o.remaining) && stampTime.Equals(o.stampTime) && blocked == o.blocked && inLine == o.inLine &&
            cost == o.cost && truckSize == o.truckSize && stage == o.stage && deadline.Equals(o.deadline);

        /// <summary>Seconds left at a given server time (doesn't go down while blocked or in line).</summary>
        public float RemainingAt(double now) =>
            blocked || inLine ? remaining : Mathf.Max(0f, remaining - (float)(now - stampTime));
    }

    /// <summary>One kind of item in a delivery.</summary>
    public struct OrderLine : INetworkSerializable, IEquatable<OrderLine>
    {
        public int orderId;
        public int itemId;
        public int quantity;
        public byte paint;   // PaintPalette color id the items come in (0 = their own colors)

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref orderId);
            s.SerializeValue(ref itemId);
            s.SerializeValue(ref quantity);
            s.SerializeValue(ref paint);
        }

        public bool Equals(OrderLine o) => orderId == o.orderId && itemId == o.itemId && quantity == o.quantity && paint == o.paint;
    }

    private NetworkList<TeamMoney> money;
    private NetworkList<OrderInfo> orders;
    private NetworkList<OrderLine> orderLines;
    private readonly HashSet<int> dockFullNoticed = new(); // host: orders already reported waiting for room
    private readonly Dictionary<int, float> soonLeft = new(); // host: each order's time left at the last check
    private const float SoonSeconds = 60f;

    /// <summary>Any team's money changed (on every machine).</summary>
    public event Action MoneyChanged;
    /// <summary>A pending delivery was added, delivered, or paused/resumed (on every machine).</summary>
    public event Action OrdersChanged;
    /// <summary>The host answered one of this player's orders (on that player's machine only).</summary>
    public event Action<OrderResult> OrderResultReceived;

    // Server only
    private readonly HashSet<ulong> startingMoneyGiven = new();
    private readonly List<(ulong team, int amount)> pendingGrants = new();
    private readonly List<ShipmentPacker.Box> planBoxes = new();
    private readonly List<(NetworkObject prefab, int itemId, byte paint)> planItems = new();
    private readonly List<Pose> plan = new();
    private readonly Dictionary<int, (double nextCheck, bool fits)> fitCache = new();
    private int nextOrderId = 1;

    private OrderResult? lastResult;
    private float lastResultTime;

    /* ========================= LIFECYCLE ========================= */

    private void Awake()
    {
        // NetworkLists must exist before the object spawns.
        money = new NetworkList<TeamMoney>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        orders = new NetworkList<OrderInfo>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        orderLines = new NetworkList<OrderLine>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        CreateLoanLists();

        if (Instance != null && Instance != this)
        {
            Debug.LogError("[EconomyManager] More than one in the scene. Keep exactly one.", this);
            return;
        }
        Instance = this;
    }

    public override void OnNetworkSpawn()
    {
        money.OnListChanged += OnMoneyListChanged;
        orders.OnListChanged += OnOrderListChanged;
        HookLoans(true);

        // Starting money handed out before we were ready (the host's own team, usually).
        if (IsServer)
        {
            foreach (var (team, amount) in pendingGrants) ServerGrantStartingMoney(team, amount);
            pendingGrants.Clear();
        }
    }

    public override void OnNetworkDespawn()
    {
        money.OnListChanged -= OnMoneyListChanged;
        orders.OnListChanged -= OnOrderListChanged;
        HookLoans(false);
    }

    public override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        base.OnDestroy();
    }

    private void OnMoneyListChanged(NetworkListEvent<TeamMoney> e) => MoneyChanged?.Invoke();
    private void OnOrderListChanged(NetworkListEvent<OrderInfo> e) => OrdersChanged?.Invoke();

    /* ========================= QUERIES ========================= */

    /// <summary>A team's money (0 if it has none yet).</summary>
    public int GetTeamMoney(ulong teamId)
    {
        foreach (var m in money.Each())
            if (m.teamId == teamId) return m.money;
        return 0;
    }

    /// <summary>A player's money (their team's wallet).</summary>
    public int GetMoneyOf(ulong clientId) => GetTeamMoney(MallManager.GetTeamOf(clientId));

    /// <summary>This player's money.</summary>
    public int LocalMoney => IsSpawned ? GetMoneyOf(NetworkManager.LocalClientId) : 0;

    /// <summary>Is this delivery's truck open to anyone (its team's time ran out)?</summary>
    public bool IsFreeTruck(int orderId)
    {
        foreach (var o in orders.Each()) if (o.orderId == orderId) return o.stage == OrderInfo.Free;
        return false;
    }

    /// <summary>Pending deliveries for a team, soonest first.</summary>
    public List<OrderInfo> GetOrdersForTeam(ulong teamId)
    {
        double now = IsSpawned ? NetworkManager.ServerTime.Time : 0d;
        var list = new List<OrderInfo>();
        foreach (var o in orders.Each())
            if (o.teamId == teamId) list.Add(o);
        list.Sort((a, b) => a.RemainingAt(now).CompareTo(b.RemainingAt(now)));
        return list;
    }

    /// <summary>The items in one delivery.</summary>
    public List<OrderLine> GetOrderLines(int orderId)
    {
        var list = new List<OrderLine>();
        foreach (var l in orderLines.Each())
            if (l.orderId == orderId) list.Add(l);
        return list;
    }

    /// <summary>Seconds until a delivery arrives (0 once it's due, including while it waits for room).</summary>
    public float SecondsUntil(OrderInfo order) =>
        IsSpawned ? order.RemainingAt(NetworkManager.ServerTime.Time) : order.remaining;

    /// <summary>True while a delivery is due but waiting for room in the store's shipment zones.</summary>
    public bool IsBlocked(OrderInfo order) => order.blocked;

    /// <summary>True while a delivery waits behind another one to the same store (its clock hasn't started).</summary>
    public bool IsInLine(OrderInfo order) => order.inLine;

    /* ========================= MONEY (SERVER) ========================= */

    public bool ServerCanAfford(ulong teamId, int amount) => amount <= 0 || GetTeamMoney(teamId) >= amount;

    public void ServerAddMoney(ulong teamId, int amount)
    {
        if (!IsServer || amount == 0) return;
        for (int i = 0; i < money.Count; i++)
        {
            if (money[i].teamId != teamId) continue;
            long total = (long)money[i].money + amount;
            money[i] = new TeamMoney { teamId = teamId, money = (int)Math.Clamp(total, int.MinValue, int.MaxValue) };
            return;
        }
        money.Add(new TeamMoney { teamId = teamId, money = amount });
    }

    // Sales are in cents but money is in whole dollars: the cents left over wait here until they add up.
    private readonly Dictionary<ulong, int> centsLeftOver = new();

    /// <summary>Server: add money in cents (a sale). Whole dollars go in now; the cents carry over.</summary>
    public void ServerAddCents(ulong teamId, int cents)
    {
        if (!IsServer || cents <= 0) return;
        centsLeftOver.TryGetValue(teamId, out int left);
        left += cents;
        int dollars = left / 100;
        centsLeftOver[teamId] = left % 100;
        if (dollars > 0) ServerAddMoney(teamId, dollars);
    }

    /// <summary>
    /// Server: take money in cents whether or not the team has it all (e.g. too much change handed back);
    /// what they don't have is just gone, they never go below zero.
    /// </summary>
    public void ServerTakeCents(ulong teamId, int cents)
    {
        if (!IsServer || cents <= 0) return;
        centsLeftOver.TryGetValue(teamId, out int left);
        long have = (long)GetTeamMoney(teamId) * 100 + left;
        long after = Math.Max(0L, have - cents);
        centsLeftOver[teamId] = (int)(after % 100);
        ServerAddMoney(teamId, (int)(after / 100) - GetTeamMoney(teamId));
    }

    /// <summary>Server: take money if the team has enough. Free (0 or less) always succeeds.</summary>
    public bool ServerTrySpend(ulong teamId, int amount)
    {
        if (!IsServer) return false;
        if (amount <= 0) return true;
        if (!ServerCanAfford(teamId, amount)) return false;
        ServerAddMoney(teamId, -amount);
        return true;
    }

    /// <summary>
    /// Server: take money in cents if the team has enough (its dollars plus any cents it has waiting).
    /// For buying things priced in cents, like another player's goods.
    /// </summary>
    public bool ServerTrySpendCents(ulong teamId, int cents)
    {
        if (!IsServer) return false;
        if (cents <= 0) return true;
        centsLeftOver.TryGetValue(teamId, out int left);
        long have = (long)GetTeamMoney(teamId) * 100 + left;
        if (have < cents) return false;
        long after = have - cents;
        int dollars = (int)(after / 100);
        centsLeftOver[teamId] = (int)(after % 100);
        ServerAddMoney(teamId, dollars - GetTeamMoney(teamId));
        return true;
    }

    /// <summary>Server: a team's first store pays out its Starting Money, once per team.</summary>
    public void ServerGrantStartingMoney(ulong teamId, int amount)
    {
        if (!IsSpawned)
        {
            pendingGrants.Add((teamId, amount));
            return;
        }
        if (!IsServer || !startingMoneyGiven.Add(teamId)) return;
        ServerAddMoney(teamId, amount);
    }

    /// <summary>Server: a team is gone (last player left). Drop its money and pending deliveries.</summary>
    public void ServerForgetTeam(ulong teamId)
    {
        if (!IsServer) return;
        for (int i = money.Count - 1; i >= 0; i--)
            if (money[i].teamId == teamId) money.RemoveAt(i);
        for (int i = orders.Count - 1; i >= 0; i--)
            if (orders[i].teamId == teamId) ServerRemoveOrderAt(i);
        startingMoneyGiven.Remove(teamId);
    }

    /* ========================= ORDERING ========================= */

    /// <summary>
    /// Buy several items for one of your stores in one delivery. itemIds[i] comes quantities[i]
    /// times. deliverySeconds &lt; 0 uses the slowest item's Delivery Seconds. The host's answer
    /// arrives through OrderResultReceived.
    /// </summary>
    public void Order(int plotId, int[] itemIds, int[] quantities, float deliverySeconds = -1f) =>
        RequestOrderRpc(plotId, itemIds, quantities, new byte[0], deliverySeconds, false);

    /// <summary>
    /// Same, with a paint color for each line (PaintPalette id; 0 = the item's own colors). Painting at
    /// purchase is free; items that can't be painted ignore it.
    /// </summary>
    public void Order(int plotId, int[] itemIds, int[] quantities, byte[] paints, float deliverySeconds = -1f, bool addOn = false) =>
        RequestOrderRpc(plotId, itemIds, quantities, paints ?? new byte[0], deliverySeconds, addOn);

    /// <summary>Has this team reached the level for Add To Delivery (Add On Min Level)?</summary>
    public bool CanAddOn(ulong team) => ProgressionManager.LevelOf(team) >= addOnMinLevel;

    /// <summary>Team level that unlocks Add To Delivery.</summary>
    public int AddOnMinLevel => addOnMinLevel;

    /// <summary>
    /// Is there a delivery on its way to this store that more could be added to (still counting down or in
    /// line, not at the dock yet)? -1: none. Server or client.
    /// </summary>
    public int AddOnTarget(int plotId)
    {
        int best = -1, bestId = -1;
        for (int i = 0; i < orders.Count; i++)
        {
            var o = orders[i];
            if (o.plotId != plotId || o.blocked || o.truckSize == OrderInfo.ByHand) continue;
            if (o.truckSize >= 0 && o.stage != OrderInfo.OnItsWay) continue; // a truck that's here already
            if (o.truckSize < 0 && !o.inLine && o.RemainingAt(IsSpawned ? NetworkManager.ServerTime.Time : 0d) <= 0f) continue; // arriving now
            if (o.orderId > bestId) { best = i; bestId = o.orderId; } // the latest
        }
        return best;
    }

    /// <summary>Buy one kind of item (any quantity) in one delivery.</summary>
    public void Order(int plotId, int itemId, int quantity, float deliverySeconds = -1f) =>
        RequestOrderRpc(plotId, new[] { itemId }, new[] { quantity }, new byte[0], deliverySeconds, false);

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void RequestOrderRpc(int plotId, int[] itemIds, int[] quantities, byte[] paints, float deliverySeconds,
                                 bool addOn, RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        var result = ServerTryOrder(sender, plotId, itemIds, quantities, deliverySeconds, paints, addOn: addOn);
        OrderResultRpc(result, RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void OrderResultRpc(OrderResult result, RpcParams rpcParams = default)
    {
        lastResult = result;
        lastResultTime = Time.time;
        OrderResultReceived?.Invoke(result);
    }

    /// <summary>Server: check, charge and start a delivery.</summary>
    public OrderResult ServerTryOrder(ulong clientId, int plotId, int[] itemIds, int[] quantities, float deliverySeconds,
                                      byte[] paints = null, int[] unitPrices = null, bool anyoneMayBuy = false,
                                      bool addOn = false, bool byCourier = false)
    {
        // Anyone May Buy: no level, license or franchise needed (the special market: first come, first served).
        // Unit Prices (optional, dollars per item, delivery included): a set price instead of the
        // catalog's, e.g. a special market deal.
        int UnitCost(int i, ItemDef d) => unitPrices != null && i < unitPrices.Length && unitPrices[i] >= 0
            ? unitPrices[i]
            : MarketModifiers.OrderCost(d) + MarketModifiers.DeliveryFee(d);
        var mall = MallManager.Instance;
        if (!IsServer || mall == null || !mall.TryGetPlot(plotId, out var plot) || !plot.IsAuthorized(clientId))
            return OrderResult.NotYourStore;
        if (!plot.HasShipmentZones)
            return OrderResult.NoShipmentAreas;
        if (itemIds == null || quantities == null || itemIds.Length == 0 || itemIds.Length != quantities.Length)
            return OrderResult.BadQuantity;

        ulong team = MallManager.GetTeamOf(clientId);
        long cost = 0;
        int boxes = 0;
        float slowest = 0f, allTimes = 0f;
        for (int i = 0; i < itemIds.Length; i++)
        {
            if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemIds[i], out var def) ||
                def.worldNetworkPrefab == null)
                return OrderResult.UnknownItem;
            if (quantities[i] < 1) return OrderResult.BadQuantity;
            if (!anyoneMayBuy)
            {
                if (!ProgressionManager.CanOrder(team, def)) return OrderResult.LevelTooLow;
                if (!LicenseManager.CanOrder(team, def, out _)) return OrderResult.NeedsLicense;
                if (!FranchiseManager.CanOrder(team, def, out _)) return OrderResult.NeedsFranchise;
                if (!ClothingDesigns.CanOrder(team, def, out _)) return OrderResult.NotYourDesign;
            }

            boxes += quantities[i];
            if (boxes > maxItemsPerOrder) return OrderResult.BadQuantity;
            // Running mall events can change the cost, add a delivery fee and change delivery time.
            cost += (long)UnitCost(i, def) * quantities[i];
            slowest = Mathf.Max(slowest, MarketModifiers.DeliverySeconds(def));
            allTimes += MarketModifiers.DeliverySeconds(def) * quantities[i];
        }

        BuildBoxes(itemIds, quantities, null);
        // By truck (the store's dock has bays): the smallest truck it fits; else on the shipment spots.
        bool byTruck = UsesTrucks(plot);
        if (byTruck)
        {
            foreach (var b in planBoxes) if (!FitsBiggestTruck(b)) return OrderResult.TooBig; // one box too big for any truck
        }
        else if (!ShipmentPacker.CouldEverFit(plot.ShipmentZones, planBoxes))
            return OrderResult.TooBig;

        // Add To Delivery: onto the latest delivery on its way (the perk, and room in its truck checked first).
        int addTo = -1;
        sbyte addOnTruck = -1;
        if (addOn)
        {
            if (!CanAddOn(team)) return OrderResult.CantAddOn;
            addTo = AddOnTarget(plotId);
            if (addTo < 0 || orders[addTo].teamId != team) return OrderResult.CantAddOn;
            var target = orders[addTo];
            // Everything together: still one truck (the smallest it now fits), or still fits the shipment spots.
            var lines = GetOrderLines(target.orderId);
            var allIds = new int[lines.Count + itemIds.Length];
            var allQty = new int[allIds.Length];
            for (int k = 0; k < lines.Count; k++) { allIds[k] = lines[k].itemId; allQty[k] = lines[k].quantity; }
            for (int k = 0; k < itemIds.Length; k++) { allIds[lines.Count + k] = itemIds[k]; allQty[lines.Count + k] = quantities[k]; }
            BuildBoxes(allIds, allQty, null);
            if (target.truckSize >= 0)
            {
                int size = PickTruckSize(planBoxes);
                if (size < 0) return OrderResult.CantAddOn; // wouldn't fit even the biggest truck: order it on its own
                addOnTruck = (sbyte)Mathf.Max(target.truckSize, size);
            }
            else if (!ShipmentPacker.CouldEverFit(plot.ShipmentZones, planBoxes)) return OrderResult.CantAddOn;
        }

        if (cost > int.MaxValue || !ServerTrySpend(team, (int)cost))
            return OrderResult.NotEnoughMoney;

        // Licenses used by this order (giving up an unused one earns a help point).
        if (LicenseManager.Instance != null)
            for (int i = 0; i < itemIds.Length; i++)
                if (ItemCatalog.Instance.TryGet(itemIds[i], out var licensed)) LicenseManager.Instance.ServerNoteOrdered(team, licensed);

        // What was paid, for the store's profit when it sells (see ProgressionManager).
        var progression = ProgressionManager.Instance;
        if (progression != null)
            for (int i = 0; i < itemIds.Length; i++)
                if (ItemCatalog.Instance.TryGet(itemIds[i], out var paidFor))
                    progression.ServerRecordOrder(team, itemIds[i], quantities[i], (long)UnitCost(i, paidFor) * quantities[i]);

        // Logistics perks: sooner deliveries (at most 75% off).
        float sooner = 1f - Mathf.Clamp(ProgressionManager.StoreStat(plot, PerkStat.FasterDelivery), 0f, 0.75f);

        // The colors the items come in: only on items that can be painted, only a real color, and (from the
        // shop) only one the item comes in that the team has unlocked; otherwise their own colors.
        var lineColors = new byte[itemIds.Length];
        for (int i = 0; i < itemIds.Length; i++)
        {
            byte paint = paints != null && i < paints.Length ? paints[i] : (byte)0;
            if (!PaintPalette.IsValid(paint) || !(ItemCatalog.Instance.TryGet(itemIds[i], out var d) && PaintParts.IsPaintable(d)))
                paint = 0;
            else if (!anyoneMayBuy && !ColorRules.Allows(d, paint, team, out _))
                paint = 0;
            lineColors[i] = paint;
        }

        // By hand (special market): one delivery guy per item, once its delivery time is up.
        if (byCourier && CustomerManager.Instance != null)
        {
            // Each its own delivery (Truck Size By Hand), so the Shipments app shows every guy.
            float wait = Mathf.Max(minDeliverySeconds, slowest) * sooner;
            int n = 0;
            for (int i = 0; i < itemIds.Length; i++)
                if (ItemCatalog.Instance.TryGet(itemIds[i], out var handDef))
                    for (int q = 0; q < quantities[i]; q++)
                    {
                        int id = nextOrderId++;
                        orders.Add(new OrderInfo
                        {
                            orderId = id, teamId = team, plotId = plotId, boxCount = 1,
                            remaining = wait + n++ * courierGapSeconds, stampTime = NetworkManager.ServerTime.Time,
                            cost = UnitCost(i, handDef), truckSize = OrderInfo.ByHand, stage = OrderInfo.OnItsWay,
                        });
                        orderLines.Add(new OrderLine { orderId = id, itemId = itemIds[i], quantity = 1, paint = lineColors[i] });
                    }
            if (NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyTeamText(team, "Market order on its way",
                    $"{boxes} delivery guy{(boxes == 1 ? "" : "s")} will bring it to {plot.DisplayName} by hand.");
            return OrderResult.Ordered;
        }

        if (addTo >= 0)
        {
            // Onto the delivery on its way: its lines, count, cost and truck grow; it takes a little longer.
            var o = orders[addTo];
            double nowT = NetworkManager.ServerTime.Time;
            float extra = (addOnSeconds + addOnTimeShare * slowest) * sooner;
            if (o.inLine) o.remaining += extra;
            else { o.remaining = o.RemainingAt(nowT) + extra; o.stampTime = nowT; }
            o.boxCount += boxes;
            o.cost = (int)Mathf.Min(int.MaxValue, o.cost + cost);
            if (o.truckSize >= 0) o.truckSize = addOnTruck;
            orders[addTo] = o;
            for (int i = 0; i < itemIds.Length; i++)
            {
                bool merged = false;
                for (int k = 0; k < orderLines.Count; k++)
                {
                    var l = orderLines[k];
                    if (l.orderId != o.orderId || l.itemId != itemIds[i] || l.paint != lineColors[i]) continue;
                    l.quantity += quantities[i];
                    orderLines[k] = l;
                    merged = true;
                    break;
                }
                if (!merged) orderLines.Add(new OrderLine { orderId = o.orderId, itemId = itemIds[i], quantity = quantities[i], paint = lineColors[i] });
            }
            return OrderResult.Ordered;
        }

        // By truck: as many truckloads as it takes (by volume), each its own delivery in the smallest truck
        // it fits; else one delivery to the shipment spots.
        var loads = byTruck ? SplitIntoTruckloads(itemIds, quantities) : new List<int[]> { (int[])quantities.Clone() };
        foreach (var load in loads)
        {
            int count = 0;
            long loadCost = 0;
            float loadSlowest = 0f, loadAll = 0f;
            for (int i = 0; i < itemIds.Length; i++)
            {
                if (load[i] <= 0 || !ItemCatalog.Instance.TryGet(itemIds[i], out var def)) continue;
                count += load[i];
                loadCost += (long)UnitCost(i, def) * load[i];
                loadSlowest = Mathf.Max(loadSlowest, MarketModifiers.DeliverySeconds(def));
                loadAll += MarketModifiers.DeliverySeconds(def) * load[i];
            }
            if (count == 0) continue;
            sbyte truckSize = -1;
            if (byTruck)
            {
                BuildBoxes(itemIds, load, null);
                truckSize = (sbyte)Mathf.Max(0, PickTruckSize(planBoxes));
            }
            float baseTime = deliverySeconds < 0f ? (byTruck ? loadSlowest : slowest) : deliverySeconds;

            int id = nextOrderId++;
            orders.Add(new OrderInfo
            {
                orderId = id,
                teamId = team,
                plotId = plotId,
                boxCount = count,
                remaining = deliverySeconds >= 0f ? Mathf.Max(0f, deliverySeconds * sooner) // (dev: as asked)
                          : Mathf.Max(minDeliverySeconds, TruckTime(baseTime, loadAll, truckSize) * sooner),
                stampTime = NetworkManager.ServerTime.Time,
                blocked = false,
                // Trucks don't wait in line to set off: they all come, and only one per store parks and
                // unloads at a time (the rest wait for a bay). Shipment-spot deliveries keep the line.
                inLine = truckSize < 0 && oneDeliveryAtATime && HasOrderFor(plotId),
                cost = (int)Mathf.Min(int.MaxValue, loadCost),
                truckSize = truckSize,
                stage = OrderInfo.OnItsWay,
            });
            for (int i = 0; i < itemIds.Length; i++)
                if (load[i] > 0)
                    orderLines.Add(new OrderLine { orderId = id, itemId = itemIds[i], quantity = load[i], paint = lineColors[i] });
        }

        return OrderResult.Ordered;
    }

    /* ========================= DELIVERY (SERVER) ========================= */

    private System.Action drawHud;

    private void Update()
    {
        ImGuiHost.Set(this, showDebugHud && Debug.isDebugBuild && IsSpawned ? drawHud ??= DrawHud : null);
        if (IsServer && IsSpawned) { ServerSpawnQueued(); ServerUpdateOrders(); ServerDespawnGoneTrucks(); UpdateLoans(); }
        if (devHotkeys && IsSpawned && !UIState.IsMenuOpen) DevKeys();
    }

    /// <summary>
    /// Count each delivery down, and when it's due, set its boxes down if there's room. If there isn't,
    /// it waits at the dock (re-checking every Fit Check Interval) until there is. Nothing checks for
    /// room before then.
    /// </summary>
    private bool HasOrderFor(int plotId, bool waitingOnly = false)
    {
        // (Trucks: one at the dock doesn't hold up the next one's clock; only one on its way does.)
        foreach (var o in orders.Each())
            if (o.plotId == plotId && o.truckSize != OrderInfo.ByHand && (!waitingOnly || o.truckSize < 0 || o.stage < OrderInfo.AtDock)) return true;
        return false;
    }

    // One delivery at a time per store: when none is on its way, the next in line (the oldest) starts.
    // (Off: everything in line starts now.)
    private void ServerStartNextInLine(double now)
    {
        for (int i = 0; i < orders.Count; i++)
        {
            var o = orders[i];
            if (!o.inLine) continue;
            bool ahead = false;
            if (oneDeliveryAtATime)
                for (int j = 0; j < orders.Count && !ahead; j++)
                {
                    var other = orders[j];
                    if (j != i && other.plotId == o.plotId && other.truckSize != OrderInfo.ByHand && (!other.inLine || other.orderId < o.orderId) &&
                        !(o.truckSize >= 0 && other.truckSize >= 0 && other.stage >= OrderInfo.AtDock)) ahead = true; // a truck at the dock doesn't hold it up
                }
            if (ahead) continue;
            o.inLine = false;
            o.stampTime = now;
            orders[i] = o;
        }
    }

    private void ServerUpdateOrders()
    {
        var mall = MallManager.Instance;
        double now = NetworkManager.ServerTime.Time;
        if (adoptAfterLoad.Count > 0) ServerAdoptTruckBoxes(); // a loaded save's parked trucks: their boxes are back
        ServerStartNextInLine(now);

        for (int i = orders.Count - 1; i >= 0; i--)
        {
            var o = orders[i];
            if (mall == null || !mall.TryGetPlot(o.plotId, out var plot))
            {
                Debug.LogWarning($"[EconomyManager] Dropping delivery {o.orderId}: its store no longer exists.");
                ServerRemoveOrderAt(i);
                continue;
            }

            if (o.inLine) continue;
            float left = o.RemainingAt(now);

            // A minute to go (only for deliveries that had longer than that).
            if (soonLeft.TryGetValue(o.orderId, out float before) && before > SoonSeconds && left <= SoonSeconds &&
                NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyTeam(o.teamId, NotificationManager.Kind.DeliverySoon, o.plotId, o.boxCount);
            soonLeft[o.orderId] = left;

            if (o.truckSize >= 0)
            {
                if (left <= 0f || o.stage > OrderInfo.OnItsWay) ServerTruckStep(i, o, plot, now);
                continue;
            }
            if (o.truckSize == OrderInfo.ByHand)
            {
                if (left <= 0f && o.stage == OrderInfo.OnItsWay) ServerCourierSetOff(i, o, plot);
                continue; // (the delivery guy says when he's done)
            }
            if (left > 0f) continue;

            // Due. Another delivery's boxes still coming down in this store: after them (their spots are taken).
            if (QueuedFor(o.plotId)) continue;
            // Waiting for room: only look again every Fit Check Interval.
            if (o.blocked && fitCache.TryGetValue(o.orderId, out var c) && now < c.nextCheck) continue;

            if (!ServerDeliver(o, plot))
            {
                if (!o.blocked)
                {
                    o.remaining = 0f;
                    o.stampTime = now;
                    o.blocked = true;
                    orders[i] = o;
                }
                fitCache[o.orderId] = (now + fitCheckInterval, false);
                // Once per order: it'd otherwise nag every check while the dock stays full.
                if (dockFullNoticed.Add(o.orderId) && NotificationManager.Instance != null)
                    NotificationManager.Instance.ServerNotifyTeam(o.teamId, NotificationManager.Kind.DockFull, o.plotId);
                continue;
            }
            if (NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyTeam(o.teamId, NotificationManager.Kind.Delivered, o.plotId, o.boxCount);
            ServerRemoveOrderAt(i);
        }
    }

    /// <summary>Plans spots for all of a delivery's boxes (fills planItems + plan).</summary>
    private bool PlanOrder(OrderInfo o, StorePlot plot)
    {
        var lines = GetOrderLines(o.orderId);
        var ids = new int[lines.Count];
        var qty = new int[lines.Count];
        var paints = new byte[lines.Count];
        for (int i = 0; i < lines.Count; i++) { ids[i] = lines[i].itemId; qty[i] = lines[i].quantity; paints[i] = lines[i].paint; }
        BuildBoxes(ids, qty, paints);
        return ShipmentPacker.TryPlan(plot.ShipmentZones, planBoxes, BlockingMask(), packStep, plan);
    }

    /// <summary>Fills planBoxes/planItems with one entry per box for these items.</summary>
    private void BuildBoxes(int[] itemIds, int[] quantities, byte[] paints)
    {
        planBoxes.Clear();
        planItems.Clear();
        for (int i = 0; i < itemIds.Length; i++)
        {
            if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemIds[i], out var def)) continue;
            var prefab = def.GetShipmentPrefab();
            if (prefab == null) continue;
            var box = ShipmentPacker.GetBox(prefab.gameObject);
            for (int q = 0; q < quantities[i]; q++)
            {
                planBoxes.Add(box);
                planItems.Add((prefab, itemIds[i], paints != null && i < paints.Length ? paints[i] : (byte)0));
            }
        }
    }

    private int BlockingMask()
    {
        int mask = shipmentBlockingMask.value;
        int ground = LayerMask.NameToLayer("Ground");
        if (ground >= 0) mask &= ~(1 << ground);
        return mask;
    }

    // Boxes planned but not down yet (Box Spawn Interval apart), in order.
    private struct QueuedBox
    {
        public NetworkObject prefab;
        public int itemId, plotId;
        public byte paint;
        public Pose pose;
        public ulong teamId;
        public float at; // Time.time it comes down
        public int truckOrder; // on a truck: its order (0: not)
    }
    private readonly List<QueuedBox> queued = new();

    private bool QueuedFor(int plotId)
    {
        foreach (var q in queued) if (q.plotId == plotId) return true;
        return false;
    }

    // Host: the boxes whose turn it is.
    private void ServerSpawnQueued()
    {
        int done = 0;
        while (done < queued.Count && Time.time >= queued[done].at)
        {
            var q = queued[done++];
            if (q.prefab == null) continue;
            var no = SpawnBox(q.prefab, q.itemId, q.paint, q.pose, q.teamId);
            if (q.truckOrder != 0 && no != null) TruckBoxes(q.truckOrder).Add(no);
        }
        if (done > 0) queued.RemoveRange(0, done);
    }

    /// <summary>
    /// Plans fresh spots for every box of a delivery, then sets them down one at a time (Box Spawn Interval
    /// apart; the first straight away). False if it doesn't fit right now.
    /// </summary>
    private bool ServerDeliver(OrderInfo order, StorePlot plot)
    {
        if (!PlanOrder(order, plot) || plan.Count != planItems.Count) return false;
        float t = Time.time;
        foreach (var q in queued) if (q.at + boxSpawnInterval > t) t = q.at + boxSpawnInterval; // after any still coming
        for (int i = 0; i < plan.Count; i++)
        {
            var box = new QueuedBox
            {
                prefab = planItems[i].prefab, itemId = planItems[i].itemId, paint = planItems[i].paint,
                pose = plan[i], teamId = order.teamId, plotId = order.plotId, at = t + i * boxSpawnInterval,
            };
            if (boxSpawnInterval <= 0f) SpawnBox(box.prefab, box.itemId, box.paint, box.pose, box.teamId);
            else queued.Add(box);
        }
        ServerSpawnQueued(); // the first one now
        return true;
    }

    private NetworkObject SpawnBox(NetworkObject prefab, int itemId, byte paint, Pose pose, ulong teamId)
    {
        var spawned = Instantiate(prefab, pose.position, pose.rotation);
        Sfx.ForAll(Cue.DeliveryArrived, pose.position); // each box as it comes down (Min Gap keeps a big order tidy)
        ItemDebug.Log($"Delivering {ItemDebug.Describe(itemId)} as '{prefab.name}' at {pose.position}.");
        if (spawned.TryGetComponent<ShipmentPackage>(out var box))
        {
            box.ServerSetContents(itemId);
            box.ServerSetPaint(PaintSet.All(paint)); // bought in one color: every zone
        }
        else if (spawned.TryGetComponent<ItemPickupNet>(out var bare) && bare.itemId == BaseIdOf(itemId))
        {
            bare.ServerSetItemId(itemId); // which size
            bare.ServerSetPaint(PaintSet.All(paint)); // delivered as itself
        }
        else
            Debug.LogWarning($"[EconomyManager] Shipment prefab '{prefab.name}' has no ShipmentPackage, so " +
                             "picking it up won't give the item inside.", prefab);
        spawned.Spawn(true);
        Physics.SyncTransforms(); // so the next plan sees this box

        if (box != null) box.ServerReserve(teamId, reservationSeconds);
        return spawned;
    }

    // The id the item's world prefab has (a size's item, a design's crate).
    private static int BaseIdOf(int itemId) =>
        ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? def.PrefabItemId : itemId;

    // By hand: time's up, the delivery guy sets off (or, if he can't come, the package is set down at the store).
    private void ServerCourierSetOff(int index, OrderInfo o, StorePlot plot)
    {
        var lines = GetOrderLines(o.orderId);
        if (lines.Count == 0) { ServerRemoveOrderAt(index); return; }
        var line = lines[0];
        if (CustomerManager.Instance != null && CustomerManager.Instance.ServerSendCourier(plot, o.teamId, line.itemId, line.paint, o.orderId))
        {
            o.stage = OrderInfo.CourierComing;
            orders[index] = o;
            return;
        }
        ServerDropPackage(line.itemId, line.paint, plot.transform.position, 0f);
        ServerRemoveOrderAt(index);
    }

    /// <summary>Host: the delivery guy for this order is waiting outside the store, for this many seconds.</summary>
    public void ServerCourierWaiting(int orderId, float seconds)
    {
        for (int i = 0; i < orders.Count; i++)
        {
            var o = orders[i];
            if (o.orderId != orderId) continue;
            o.stage = OrderInfo.CourierWaiting;
            o.deadline = NetworkManager.ServerTime.Time + seconds;
            orders[i] = o;
            return;
        }
    }

    /// <summary>Host: the delivery guy's package was taken, or left on the floor: the delivery's done.</summary>
    public void ServerCourierDone(int orderId)
    {
        for (int i = 0; i < orders.Count; i++)
            if (orders[i].orderId == orderId) { ServerRemoveOrderAt(i); return; }
    }

    /// <summary>
    /// Host: a package (the item's shipment box) set down on the floor here, held for nobody: anyone may
    /// take it (the delivery guy's, left when nobody came).
    /// </summary>
    public void ServerDropPackage(int itemId, byte paint, Vector3 at, float yaw)
    {
        if (!IsServer || ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemId, out var def)) return;
        var prefab = def.GetShipmentPrefab();
        if (prefab == null) return;
        // On the floor: whatever's under the spot.
        Vector3 floor = at;
        if (Physics.Raycast(at + Vector3.up * 1.5f, Vector3.down, out var hit, 4f, ~0, QueryTriggerInteraction.Ignore)) floor = hit.point;
        Quaternion rot = Quaternion.Euler(0f, yaw, 0f) * prefab.transform.rotation;
        Vector3 pos = floor + Vector3.up * (PlacementCheck.PivotHeightAboveBase(prefab.gameObject));
        var spawned = SpawnBox(prefab, itemId, paint, new Pose(pos, rot), ulong.MaxValue);
        if (spawned != null && spawned.TryGetComponent<ShipmentPackage>(out var pkg)) pkg.ServerReserve(ulong.MaxValue, 0f); // anyone's
    }

    private void ServerRemoveOrderAt(int index)
    {
        int id = orders[index].orderId;
        truckBoxes.Remove(id);
        loadedTrucks.Remove(id);
        sentOff.Remove(id);
        freed.Remove(id);
        fitCache.Remove(id);
        dockFullNoticed.Remove(id);
        soonLeft.Remove(id);
        for (int i = orderLines.Count - 1; i >= 0; i--)
            if (orderLines[i].orderId == id) orderLines.RemoveAt(i);
        orders.RemoveAt(index);
    }

    /* ========================= TRUCKS (SERVER) ========================= */

    private readonly Dictionary<int, List<NetworkObject>> truckBoxes = new(); // order → the boxes put on its truck
    private readonly HashSet<int> loadedTrucks = new();                       // orders whose truck has been loaded
    private readonly List<DeliveryTruck> leavingTrucks = new();

    private List<NetworkObject> TruckBoxes(int order)
    {
        if (!truckBoxes.TryGetValue(order, out var list)) truckBoxes[order] = list = new List<NetworkObject>();
        return list;
    }

    /// <summary>Does this store get its deliveries by truck? (Trucks set up, and a Truck Bay somewhere in the mall.)</summary>
    public bool UsesTrucks(StorePlot plot)
    {
        if (plot == null || truckPrefabs == null || truckPrefabs.Length == 0) return false;
        var docks = DocksOf(plot);
        foreach (var bay in TruckBay.All) if (bay != null && docks.Contains(bay.Dock)) return true;
        return false;
    }

    /// <summary>
    /// The docks a store is connected to: the ones its Dock Storage boxes are in (most stores one, some two).
    /// Its trucks only go to these.
    /// </summary>
    public static HashSet<LoadingDockZone> DocksOf(StorePlot plot)
    {
        var docks = new HashSet<LoadingDockZone>();
        if (plot == null || plot.ShipmentZones == null) return docks;
        foreach (var z in plot.ShipmentZones)
        {
            if (z == null) continue;
            var dock = LoadingDockZone.GetDockAt(z.transform.TransformPoint(z.center));
            if (dock != null) docks.Add(dock);
        }
        return docks;
    }

    /// <summary>
    /// At one of the store's own docks (DocksOf): the free bay closest to the store (another floor counts as further, Truck Other Floor Weight), at a dock where
    /// the store has fewer than Max Trucks Per Dock. Null if none: AnyFree says whether there was a free bay at all
    /// (just at docks where the store's at its limit).
    /// </summary>
    private TruckBay PickBay(StorePlot plot, out bool anyFree)
    {
        anyFree = false;
        // The store's trucks at each dock now (leaving ones don't count).
        var atDock = new Dictionary<LoadingDockZone, int>();
        foreach (var t in DeliveryTruck.All)
        {
            if (t == null || t.CurrentPhase == DeliveryTruck.Phase.Leaving || !IsForPlot(t.OrderId, plot.PlotId)) continue;
            int b = t.BayIndex;
            var dock = b >= 0 && b < TruckBay.All.Count && TruckBay.All[b] != null ? TruckBay.All[b].Dock : null;
            if (dock != null) atDock[dock] = atDock.TryGetValue(dock, out int n) ? n + 1 : 1;
        }
        Bounds sb = plot.GetWorldBounds();
        Vector3 from = new(sb.center.x, sb.min.y, sb.center.z);
        var connected = DocksOf(plot); // only the store's own docks
        TruckBay best = null;
        float bestCost = float.MaxValue;
        foreach (var bay in TruckBay.All)
        {
            if (bay == null || !connected.Contains(bay.Dock)) continue;
            bool taken = false;
            foreach (var t in DeliveryTruck.All) if (t != null && t.BayIndex == bay.Index) { taken = true; break; }
            if (taken) continue;
            anyFree = true;
            var dock = bay.Dock;
            if (dock != null && atDock.TryGetValue(dock, out int here) && here >= maxTrucksPerDock) continue;
            Vector3 d = bay.transform.position - from;
            float cost = new Vector2(d.x, d.z).magnitude + Mathf.Abs(d.y) * truckOtherFloorWeight;
            if (cost < bestCost) { bestCost = cost; best = bay; }
        }
        return best;
    }

    private bool IsForPlot(int orderId, int plotId)
    {
        foreach (var o in orders.Each()) if (o.orderId == orderId) return o.plotId == plotId;
        return false;
    }

    /// <summary>The dock a delivery's truck is parked at (for the Shipments app), or null.</summary>
    public static LoadingDockZone DockOf(int orderId)
    {
        foreach (var t in DeliveryTruck.All)
        {
            if (t == null || t.OrderId != orderId || t.CurrentPhase == DeliveryTruck.Phase.Leaving) continue;
            int b = t.BayIndex;
            return b >= 0 && b < TruckBay.All.Count && TruckBay.All[b] != null ? TruckBay.All[b].Dock : null;
        }
        return null;
    }

    // A truck's cargo space (meters), and how much of it a load may fill (Truck Max Fill).
    // Across, up, along the truck (whichever way its model and Cargo Area are turned).
    private static Vector3 CargoSize(DeliveryTruck t) =>
        t != null && t.CargoFrame(out _, out _, out var size) ? size : Vector3.zero;

    private float Capacity(DeliveryTruck t) { var c = CargoSize(t); return c.x * c.y * c.z * truckMaxFill; }

    private static float Volume(ShipmentPacker.Box b) => b.half.x * b.half.y * b.half.z * 8f;

    private DeliveryTruck Biggest()
    {
        DeliveryTruck best = null;
        foreach (var t in truckPrefabs) if (t != null && t.cargoArea != null && (best == null || Capacity(t) > Capacity(best))) best = t;
        return best;
    }

    // Does this box go in the biggest truck at all (either way round)?
    private bool FitsBiggestTruck(ShipmentPacker.Box b)
    {
        var c = CargoSize(Biggest());
        Vector3 s = b.half * 2f;
        return s.y <= c.y + 0.01f && ((s.x <= c.x + 0.01f && s.z <= c.z + 0.01f) || (s.z <= c.x + 0.01f && s.x <= c.z + 0.01f));
    }

    // The smallest truck whose cargo space this load fills no more than Truck Max Fill of (by volume), with
    // room for its biggest box (-1: none).
    private int PickTruckSize(List<ShipmentPacker.Box> boxes)
    {
        float need = 0f;
        foreach (var b in boxes) need += Volume(b);
        for (int i = 0; i < truckPrefabs.Length; i++)
        {
            var t = truckPrefabs[i];
            if (t == null || t.cargoArea == null || need > Capacity(t)) continue;
            var c = CargoSize(t);
            bool all = true;
            foreach (var b in boxes)
            {
                Vector3 s = b.half * 2f;
                if (!(s.y <= c.y + 0.01f && ((s.x <= c.x + 0.01f && s.z <= c.z + 0.01f) || (s.z <= c.x + 0.01f && s.x <= c.z + 0.01f)))) { all = false; break; }
            }
            if (all && PackTruck(t, boxes, packScratch)) return i; // and it really packs (not just by volume)
        }
        return -1;
    }

    private readonly List<Pose> packScratch = new();

    // An order split into truckloads (how many of each line in each), each no more than the biggest truck
    // holds (by volume): biggest things first, a new truck when the current one's full.
    private List<int[]> SplitIntoTruckloads(int[] itemIds, int[] quantities)
    {
        float cap = Mathf.Max(0.001f, Capacity(Biggest()));
        var units = new List<(int line, float volume)>();
        for (int i = 0; i < itemIds.Length; i++)
        {
            if (!ItemCatalog.Instance.TryGet(itemIds[i], out var def)) continue;
            var prefab = def.GetShipmentPrefab();
            if (prefab == null) continue;
            float v = Volume(ShipmentPacker.GetBox(prefab.gameObject));
            for (int q = 0; q < quantities[i]; q++) units.Add((i, v));
        }
        units.Sort((a, b) => b.volume.CompareTo(a.volume));
        var loads = new List<(int[] qty, float used)>();
        foreach (var (line, v) in units)
        {
            int k = loads.FindIndex(l => l.used + v <= cap); // the first truck it still fits in
            if (k < 0) { loads.Add((new int[itemIds.Length], 0f)); k = loads.Count - 1; }
            var l2 = loads[k];
            l2.qty[line]++;
            l2.used += v;
            loads[k] = l2;
        }
        // By volume isn't enough (boxes don't pack perfectly): any load that doesn't really pack into the
        // biggest truck hands its smallest things on to the next truckload until it does.
        var biggest = Biggest();
        var lineBox = new ShipmentPacker.Box[itemIds.Length];
        var lineVol = new float[itemIds.Length];
        for (int i = 0; i < itemIds.Length; i++)
            if (ItemCatalog.Instance.TryGet(itemIds[i], out var def) && def.GetShipmentPrefab() is var pf && pf != null)
            { lineBox[i] = ShipmentPacker.GetBox(pf.gameObject); lineVol[i] = Volume(lineBox[i]); }
        var boxes = new List<ShipmentPacker.Box>();
        for (int k = 0; k < loads.Count && biggest != null; k++)
        {
            for (int guard = 0; guard < 200; guard++)
            {
                var qty = loads[k].qty;
                boxes.Clear();
                int total = 0;
                for (int i = 0; i < qty.Length; i++) for (int q = 0; q < qty[i]; q++) { boxes.Add(lineBox[i]); total++; }
                if (total == 0 || PackTruck(biggest, boxes, packScratch)) break;
                if (total == 1) break; // too big for any truck on its own: as it is
                if (k + 1 >= loads.Count) loads.Add((new int[itemIds.Length], 0f));
                int move = Mathf.Max(1, total / 10);
                while (move > 0)
                {
                    int smallest = -1;
                    for (int i = 0; i < qty.Length; i++)
                        if (qty[i] > 0 && (smallest < 0 || lineVol[i] < lineVol[smallest])) smallest = i;
                    if (smallest < 0) break;
                    int n = Mathf.Min(move, qty[smallest]);
                    qty[smallest] -= n;
                    loads[k + 1].qty[smallest] += n;
                    move -= n;
                }
            }
        }
        loads.RemoveAll(l => System.Array.TrueForAll(l.qty, q => q == 0));
        return loads.ConvertAll(l => l.qty);
    }

    // Slowest item's time + a share of all the items' times + the truck size's seconds.
    private float TruckTime(float slowest, float allTimes, int size)
    {
        if (size < 0) return slowest;
        float extra = truckSizeSeconds != null && size < truckSizeSeconds.Length ? truckSizeSeconds[size] : 0f;
        return Mathf.Max(5f, slowest + truckTotalTimeShare * allTimes + extra);
    }

    // One truck delivery, once its time's up: to a free bay, loaded once there, waiting to be opened,
    // unloaded, gone.
    private void ServerTruckStep(int index, OrderInfo o, StorePlot plot, double now)
    {
        var truck = TruckFor(o.orderId);
        switch (o.stage)
        {
            case OrderInfo.OnItsWay:
            case OrderInfo.WaitingForBay:
            {
                // At one of the store's own docks: the free bay closest to it, where it has fewer than Max Trucks Per Dock.
                var free = PickBay(plot, out bool anyFree);
                if (free == null)
                {
                    if (o.stage != OrderInfo.WaitingForBay && NotificationManager.Instance != null)
                        NotificationManager.Instance.ServerNotifyTeamText(o.teamId, "Truck waiting", anyFree
                            ? $"{plot.DisplayName} already has {maxTrucksPerDock} trucks at its dock: this one parks when one leaves."
                            : $"Every truck bay at {plot.DisplayName}'s dock is in use: your truck parks as soon as one's free.");
                    SetStage(index, o, OrderInfo.WaitingForBay);
                    return;
                }
                var prefab = truckPrefabs[Mathf.Clamp(o.truckSize, 0, truckPrefabs.Length - 1)];
                if (prefab == null) { ServerRemoveOrderAt(index); return; }
                // Facing the bay's way, with the prefab root's own turn on top (a Blender model's -90° X).
                Quaternion prefabTurn = prefab.transform.rotation;
                var made = Instantiate(prefab, free.transform.position, free.transform.rotation * prefabTurn);
                made.NetworkObject.Spawn(true);
                made.ServerSetup(o.orderId, o.teamId, free.Index, free.transform.rotation, prefabTurn);
                o.stage = OrderInfo.AtDock;
                o.deadline = now + truckDoorWaitSeconds * TimeScale(o.truckSize) + 10f; // (+ driving in)
                orders[index] = o;
                return;
            }
            case OrderInfo.AtDock:
            {
                if (truck == null) { ServerRemoveOrderAt(index); return; }
                if (!loadedTrucks.Contains(o.orderId))
                {
                    if (!truck.Arrived) return;
                    ServerLoadTruck(o, truck);
                    truck.ServerParked();
                    o.deadline = now + truckDoorWaitSeconds * TimeScale(o.truckSize);
                    orders[index] = o;
                    if (NotificationManager.Instance != null)
                        NotificationManager.Instance.ServerNotifyTeam(o.teamId, NotificationManager.Kind.Delivered, o.plotId, o.boxCount);
                    return;
                }
                if (truck.DoorOpen)
                {
                    // Opening it adds Truck Unload Seconds to the time it had left.
                    o.stage = OrderInfo.Unloading;
                    o.deadline = System.Math.Max(o.deadline, now) + truckUnloadSeconds * TimeScale(o.truckSize);
                    orders[index] = o;
                    return;
                }
                if (now < o.deadline) return;
                // Nobody came: the door opens and it's anyone's.
                ServerFreeTruck(index, o, truck, plot, opened: false);
                return;
            }
            case OrderInfo.Unloading:
            {
                if (truck == null) { ServerRemoveOrderAt(index); return; }
                int left = BoxesOnTruck(o.orderId, truck);
                if (left == 0 && o.deadline > now + truckLeaveWhenEmptySeconds)
                {
                    o.deadline = now + truckLeaveWhenEmptySeconds; // emptied: off soon
                    orders[index] = o;
                }
                if (now < o.deadline) return;
                // Time's up with things still on it: anyone's now (it stays until it's empty). Unless its team sent it off.
                if (left > 0 && !sentOff.Contains(o.orderId)) { ServerFreeTruck(index, o, truck, plot, opened: true); return; }
                // Empty (or sent off): the door comes all the way down first, then it drives off.
                truck.ServerSetDoor(false);
                truck.ServerSetClosing(true);
                o.stage = OrderInfo.Closing;
                o.deadline = now + DoorSecondsAt(truck) + 0.3f;
                orders[index] = o;
                return;
            }
            case OrderInfo.Free:
            {
                if (truck == null) { ServerRemoveOrderAt(index); return; }
                if (!truck.DoorOpen) truck.ServerSetDoor(true);
                // Emptied: off it goes a moment later (Unloading shuts it once its time's up).
                if (BoxesOnTruck(o.orderId, truck) == 0)
                {
                    o.stage = OrderInfo.Unloading;
                    o.deadline = now + truckLeaveWhenEmptySeconds;
                    orders[index] = o;
                }
                return;
            }
            case OrderInfo.Closing:
            {
                if (truck == null) { ServerRemoveOrderAt(index); return; }
                // Someone's still inside: back up it goes, a fine, and a little longer to get out.
                if (PlayerInTruck(truck, out ulong inside))
                {
                    truck.ServerSetDoor(true);
                    truck.ServerSetClosing(false);
                    ulong team = MallManager.GetTeamOf(inside);
                    if (truckInsideFine > 0) ServerAddMoney(team, -truckInsideFine);
                    o.stage = OrderInfo.Unloading;
                    o.deadline = now + truckGetOutSeconds;
                    orders[index] = o;
                    if (NotificationManager.Instance != null)
                    {
                        string msg = $"Someone was inside the truck at {plot.DisplayName}'s dock as its door came down: " +
                                     $"${truckInsideFine:N0} fine. {truckGetOutSeconds:0} seconds to get out.";
                        NotificationManager.Instance.ServerNotifyTeamText(team, "Get out of the truck!", msg, alarm: true);
                        if (o.teamId != team) NotificationManager.Instance.ServerNotifyTeamText(o.teamId, "Truck held up", msg);
                    }
                    return;
                }
                if (now < o.deadline) return;
                int left = BoxesOnTruck(o.orderId, truck);
                if (left > 0 && NotificationManager.Instance != null)
                    NotificationManager.Instance.ServerNotifyTeamText(o.teamId, "Truck left",
                        $"The truck at {plot.DisplayName}'s dock left with {left} thing{(left == 1 ? "" : "s")} still on it (no refund).");
                SendOff(index, o, truck);
                return;
            }
        }
    }

    /// <summary>
    /// Send a truck at the dock off now (Shipments app): what's still on it goes with it, no refund. Only
    /// the team it's for; only once it's parked (shut or unloading).
    /// </summary>
    public void RequestSendOff(int orderId) => SendOffEarlyRpc(orderId);

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void SendOffEarlyRpc(int orderId, RpcParams rpcParams = default)
    {
        ulong team = MallManager.GetTeamOf(rpcParams.Receive.SenderClientId);
        for (int i = 0; i < orders.Count; i++)
        {
            var o = orders[i];
            if (o.orderId != orderId) continue;
            if (o.teamId != team || (o.stage != OrderInfo.AtDock && o.stage != OrderInfo.Unloading && o.stage != OrderInfo.Free)) return;
            var truck = TruckFor(o.orderId);
            if (truck == null || !loadedTrucks.Contains(o.orderId)) return;
            sentOff.Add(o.orderId);
            truck.ServerSetDoor(false);
            truck.ServerSetClosing(true);
            o.stage = OrderInfo.Closing;
            o.deadline = NetworkManager.ServerTime.Time + DoorSecondsAt(truck) + 0.3f;
            orders[i] = o;
            return;
        }
    }

    private readonly HashSet<int> sentOff = new(); // orders its team sent off early (they leave, never open to anyone)
    private readonly HashSet<int> freed = new();   // orders whose truck has been opened to anyone (everyone's been told)

    // Its team's time ran out with things still on it: the door opens (if it hadn't been), the holds on what's
    // on it come off (anyone may take them), and it stays until it's been emptied.
    private void ServerFreeTruck(int index, OrderInfo o, DeliveryTruck truck, StorePlot plot, bool opened)
    {
        truck.ServerSetDoor(true);
        truck.ServerSetClosing(false);
        if (truckBoxes.TryGetValue(o.orderId, out var list))
            foreach (var no in list)
                if (no != null && no.IsSpawned && truck.CargoContains(no.transform.position) && no.TryGetComponent<ShipmentPackage>(out var pkg))
                    pkg.ServerReserve(ulong.MaxValue, 0f);
        o.stage = OrderInfo.Free;
        orders[index] = o;
        var notes = NotificationManager.Instance;
        if (notes == null || !freed.Add(o.orderId)) return; // (told once, even if it's opened up again after someone got out)
        var dock = DockOf(o.orderId);
        string where = dock != null ? dock.DisplayName : "the dock";
        notes.ServerNotifyTeamText(o.teamId, "Truck open to anyone",
            (opened ? $"Time's up unloading {plot.DisplayName}'s truck at {where}" : $"Nobody opened {plot.DisplayName}'s truck at {where}") +
            ": anyone can take what's left on it.");
        // Everyone else: free stock.
        var nm = NetworkManager.Singleton;
        if (nm == null) return;
        foreach (ulong id in nm.ConnectedClientsIds)
            if (MallManager.GetTeamOf(id) != o.teamId)
                notes.ServerNotifyClientText(id, "Free truck!", $"A truck at {where} is open: anyone can take what's on it.");
    }

    // Truck Time By Size for this truck size.
    private float TimeScale(int truckSize)
    {
        if (truckTimeBySize == null || truckTimeBySize.Length == 0 || truckSize < 0) return 1f;
        return Mathf.Max(0.1f, truckTimeBySize[Mathf.Min(truckSize, truckTimeBySize.Length - 1)]);
    }

    // How long its bay's door takes to come down (a second if it has none).
    private static float DoorSecondsAt(DeliveryTruck truck)
    {
        int i = truck.BayIndex;
        return i >= 0 && i < TruckBay.All.Count && TruckBay.All[i] != null ? TruckBay.All[i].DoorSeconds : 1f;
    }

    // A player standing in the truck's cargo space?
    private static bool PlayerInTruck(DeliveryTruck truck, out ulong clientId)
    {
        clientId = 0;
        var nm = NetworkManager.Singleton;
        if (nm == null) return false;
        foreach (var client in nm.ConnectedClientsList)
        {
            var player = client.PlayerObject;
            if (player == null) continue;
            Vector3 p = player.transform.position + Vector3.up * 0.5f;
            // In the cargo space, or under the dock door where it comes down (a bit wider than the door).
            int b = truck.BayIndex;
            bool doorway = b >= 0 && b < TruckBay.All.Count && TruckBay.All[b] != null && TruckBay.All[b].DoorwayContains(p);
            if (doorway || truck.CargoContains(p)) { clientId = client.ClientId; return true; }
        }
        return false;
    }

    private void SetStage(int index, OrderInfo o, byte stage)
    {
        if (o.stage == stage) return;
        o.stage = stage;
        orders[index] = o;
    }

    private static DeliveryTruck TruckFor(int orderId)
    {
        foreach (var t in DeliveryTruck.All) if (t != null && t.OrderId == orderId && t.CurrentPhase != DeliveryTruck.Phase.Leaving) return t;
        return null;
    }

    // The shipment set down in the truck's cargo area (one box at a time, like the dock).
    private void ServerLoadTruck(OrderInfo o, DeliveryTruck truck)
    {
        loadedTrucks.Add(o.orderId);
        var lines = GetOrderLines(o.orderId);
        var ids = new int[lines.Count];
        var qty = new int[lines.Count];
        var paints = new byte[lines.Count];
        for (int i = 0; i < lines.Count; i++) { ids[i] = lines[i].itemId; qty[i] = lines[i].quantity; paints[i] = lines[i].paint; }
        BuildBoxes(ids, qty, paints);
        if (!PackTruck(truck, planBoxes, plan) || plan.Count != planItems.Count)
        {
            // Packed in with nothing in the way (it fit by floor area when ordered).
            Debug.LogWarning($"[EconomyManager] Order {o.orderId} didn't pack neatly into its truck: stacking it in the middle.");
            plan.Clear();
            truck.CargoFrame(out var mid, out var facing, out _);
            for (int i = 0; i < planItems.Count; i++)
                plan.Add(new Pose(mid + Vector3.up * (0.4f * i), facing));
        }
        float t = Time.time;
        for (int i = 0; i < plan.Count; i++)
            queued.Add(new QueuedBox
            {
                prefab = planItems[i].prefab, itemId = planItems[i].itemId, paint = planItems[i].paint, pose = plan[i],
                teamId = o.teamId, plotId = -1 - o.plotId, at = t + i * Mathf.Min(boxSpawnInterval, 0.05f), truckOrder = o.orderId,
            });
    }

    // Boxes stacked into a truck's cargo space: biggest first, in rows across, rows back to front, then a
    // layer on top (each box turned whichever way fits). Poses for planBoxes' order; false if it runs out of room.
    private static bool PackTruck(DeliveryTruck truck, List<ShipmentPacker.Box> boxes, List<Pose> poses)
    {
        poses.Clear();
        if (!truck.CargoFrame(out var center, out var rot, out var c)) return false;
        var order = new List<int>();
        for (int i = 0; i < boxes.Count; i++) { order.Add(i); poses.Add(default); }
        order.Sort((a, b) => Volume(boxes[b]).CompareTo(Volume(boxes[a])));
        const float gap = 0.02f;
        float x = 0f, z = 0f, y = 0f, rowDepth = 0f, layerHeight = 0f;
        foreach (int i in order)
        {
            Vector3 s = boxes[i].half * 2f;
            bool turn = s.x > c.x - x + 0.001f && s.z <= c.x - x + 0.001f; // turned, if that fits this row
            float w = turn ? s.z : s.x, d = turn ? s.x : s.z;
            if (x + w > c.x + 0.001f) { x = 0f; z += rowDepth + gap; rowDepth = 0f; }            // next row
            if (z + d > c.z + 0.001f) { z = 0f; x = 0f; y += layerHeight + gap; layerHeight = 0f; rowDepth = 0f; } // next layer
            if (y + s.y > c.y + 0.001f || x + w > c.x + 0.001f || z + d > c.z + 0.001f) return false;
            // From the cargo space's corner (its local -x, floor, -z) to this box's middle.
            Vector3 local = new Vector3(-c.x * 0.5f + x + w * 0.5f, -c.y * 0.5f + y + s.y * 0.5f, -c.z * 0.5f + z + d * 0.5f);
            Vector3 middle = center + rot * local;
            Quaternion r = turn ? rot * Quaternion.Euler(0f, 90f, 0f) : rot;
            poses[i] = new Pose(middle - r * boxes[i].pivotOffset, r); // (the prefab's pivot, not its middle)
            x += w + gap;
            rowDepth = Mathf.Max(rowDepth, d);
            layerHeight = Mathf.Max(layerHeight, s.y);
        }
        return true;
    }

    // How many of its boxes are still in the truck (not picked up, not carried off).
    private int BoxesOnTruck(int orderId, DeliveryTruck truck)
    {
        if (!truckBoxes.TryGetValue(orderId, out var list)) return 0;
        int n = 0;
        foreach (var no in list) if (no != null && no.IsSpawned && truck.CargoContains(no.transform.position)) n++;
        foreach (var q in queued) if (q.truckOrder == orderId) n++; // still being loaded
        return n;
    }

    // Door shut, whatever's still on it goes with it, the order's done.
    private void SendOff(int index, OrderInfo o, DeliveryTruck truck)
    {
        if (truckBoxes.TryGetValue(o.orderId, out var list))
            foreach (var no in list)
                if (no != null && no.IsSpawned && truck.CargoContains(no.transform.position)) no.Despawn(true);
        queued.RemoveAll(q => q.truckOrder == o.orderId);
        truck.ServerLeave();
        leavingTrucks.Add(truck);
        ServerRemoveOrderAt(index);
    }

    // Trucks that have driven off: gone.
    private void ServerDespawnGoneTrucks()
    {
        for (int i = leavingTrucks.Count - 1; i >= 0; i--)
        {
            var t = leavingTrucks[i];
            if (t == null) { leavingTrucks.RemoveAt(i); continue; }
            if (!t.Gone) continue;
            if (t.IsSpawned) t.NetworkObject.Despawn(true);
            leavingTrucks.RemoveAt(i);
        }
    }

    /* ========================= DEV ========================= */

    private void DevKeys()
    {
        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;

        if (Input.GetKeyDown(KeyCode.M))
            DevGiveMoneyRpc(devMoneyAmount);

        if (Input.GetKeyDown(KeyCode.O))
        {
            var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotAt(player.transform.position) : null;
            if (plot == null)
            {
                Debug.Log("[EconomyManager] Dev: stand in your store to order for it.");
                return;
            }
            Order(plot.PlotId, devOrderItemId, Mathf.Max(1, devOrderQuantity), devDeliverySeconds);
        }
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void DevGiveMoneyRpc(int amount, RpcParams rpcParams = default)
    {
        if (!devHotkeys) return; // the host's setting decides
        ServerAddMoney(MallManager.GetTeamOf(rpcParams.Receive.SenderClientId), amount);
    }

    // The HUD text is rebuilt a few times a second instead of on every OnGUI call (which runs
    // several times per frame), so it doesn't make garbage every frame.
    private const float HudRefreshSeconds = 0.25f;
    private readonly List<string> hudLines = new();
    private readonly List<string> hudParts = new();
    private readonly System.Text.StringBuilder hudSb = new();
    private float hudNextRefresh;

    private void RefreshHud()
    {
        hudLines.Clear();

        ulong team = MallManager.GetTeamOf(NetworkManager.LocalClientId);
        var mine = GetOrdersForTeam(team);
        hudLines.Add(mine.Count == 0 ? "No deliveries pending" : "Deliveries:");

        int shown = Mathf.Min(mine.Count, 6);
        for (int i = 0; i < shown; i++)
        {
            var o = mine[i];
            hudParts.Clear();
            foreach (var l in GetOrderLines(o.orderId))
            {
                string name = ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(l.itemId, out var def)
                    ? def.displayName : $"Item {l.itemId}";
                hudParts.Add($"{name} x{l.quantity}");
            }
            hudSb.Clear().Append("  ");
            for (int p = 0; p < hudParts.Count; p++) hudSb.Append(p == 0 ? "" : ", ").Append(hudParts[p]);
            hudSb.Append(": ").Append(o.blocked ? "here, waiting for room at the dock" : o.inLine ? $"in line ({SecondsUntil(o):0}s once it starts)" : $"{SecondsUntil(o):0}s");
            hudLines.Add(hudSb.ToString());
        }

        if (lastResult.HasValue && Time.time - lastResultTime < 5f)
            hudLines.Add($"Last order: {lastResult.Value}");
    }

    private void DrawHud()
    {

        if (Event.current.type == EventType.Layout && Time.unscaledTime >= hudNextRefresh)
        {
            hudNextRefresh = Time.unscaledTime + HudRefreshSeconds;
            RefreshHud();
        }
        if (hudLines.Count == 0) return;

        var r = new Rect(Screen.width - 330f, 96f, 320f, 10f + hudLines.Count * 18f);
        GUI.Box(r, GUIContent.none);
        for (int i = 0; i < hudLines.Count; i++)
            GUI.Label(new Rect(r.x + 8, r.y + 4 + i * 18, 310, 20), hudLines[i]);
    }
}
