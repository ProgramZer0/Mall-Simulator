using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The mall's network brain. One per scene, on an object with a NetworkObject.
/// The host makes every decision (who owns which store, what they can do where);
/// clients can ask the same questions to show feedback, but the host has the final say.
///
/// Rules (from the to-do):
///  - Pick up / place: only things in (spots in) your own store or a dock, wherever you stand.
///    Stock crates lying in a hallway can be picked up by anyone. Carrying something elsewhere is fine.
///  - Interactables (doors, registers, ...): allowed anywhere except another player's store.
///    Ones marked Only In Own Zones (carts) only work in your own store or at a dock.
///
/// Teams: stores belong to a team, not a single player. By default every player is a team of
/// one (team id = their client id). A team gets one free starter store and can buy more, up to
/// Max Stores Per Team. Co-op later just means putting more players on the same team.
/// </summary>
public class MallManager : NetworkBehaviour
{
    public static MallManager Instance { get; private set; }

    // Everyone's in, has a store and is in it: play starts (the loading screen goes, players can move).
    private readonly NetworkVariable<bool> playReady =
        new(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    /// <summary>
    /// The mall's ready to play: true outside the mall (no MallManager, e.g. the lobby). False while it's
    /// loading (the save, giving out stores, everyone arriving): players wait behind the loading screen.
    /// </summary>
    public static bool PlayReady => Instance == null || !Instance.IsSpawned || Instance.playReady.Value;

    [Tooltip("Loading: start play anyway after this long (seconds), if someone still isn't in.")]
    [SerializeField, Min(1f)] private float readyTimeout = 30f;

    [Header("Ownership")]
    [Tooltip("Give every player a free starter store when they join.")]
    [SerializeField] private bool assignStarterPlots = true;
    [Tooltip("Free a team's stores when its last player leaves. (Client ids change on reconnect, " +
             "so keeping them would orphan the store until saves/persistent ids exist.)")]
    [SerializeField] private bool releaseOnDisconnect = true;
    [Tooltip("Stores one team may own, including its free starter store.")]
    [SerializeField] private int maxStoresPerTeam = 6;
    [Tooltip("Players allowed on one team. 1 = everyone plays solo (co-op off).")]
    [SerializeField] private int maxPlayersPerTeam = 1;

    [Header("Doorways")]
    [Tooltip("Each store keeps at least one doorway clear: nothing may be put down in the last clear one. " +
             "This is how far into the store from the doorway is kept clear (meters).")]
    [SerializeField, Min(0f)] private float doorwayClearDepth = 1.2f;
    [Tooltip("...and how high above the floor something has to start to not count (meters): things hung " +
             "higher up on the wall beside a door don't block it.")]
    [SerializeField, Min(0.1f)] private float doorwayClearHeight = 1.0f;

    /// <summary>How far into a store its kept-clear doorway reaches (0: no doorway rule).</summary>
    public static float DoorwayClearDepth => Instance != null ? Instance.doorwayClearDepth : 0f;
    public static float DoorwayClearHeight => Instance != null ? Instance.doorwayClearHeight : 1f;

    [Header("Clearing For Edit")]
    [Tooltip("Starting edit mode with other players in the store gives them this long to leave; then anyone " +
             "still inside is moved out and edit mode starts. No placing in the store meanwhile.")]
    [SerializeField, Min(1f)] private float clearSeconds = 10f;

    [Header("Development")]
    [Tooltip("B = buy the next segment of the store you're standing in (no money check). " +
             "C = open/close your store (stand inside it or near one of its doors). " +
             "Turn off once the store menu exists.")]
    [SerializeField] private bool devHotkeys = true;

    private readonly Dictionary<int, StorePlot> plots = new();

    /// <summary>Which team each connected player is on. Synced so clients can check permissions too.</summary>
    public struct TeamMember : INetworkSerializable, IEquatable<TeamMember>
    {
        public ulong clientId;
        public ulong teamId;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref clientId);
            serializer.SerializeValue(ref teamId);
        }

        public bool Equals(TeamMember other) => clientId == other.clientId && teamId == other.teamId;
    }

    private NetworkList<TeamMember> teamMembers;

    /// <summary>Raised on every machine when anyone changes team.</summary>
    public event Action TeamsChanged;

    public int MaxStoresPerTeam => maxStoresPerTeam;

    /// <summary>Can segments be unlocked by looking at their wall (F)? Set on the MallManager.</summary>

    public IReadOnlyCollection<StorePlot> Plots => plots.Values;

    /* ========================= LIFECYCLE ========================= */

    private void Awake()
    {
        EnsureTeamList();

        if (Instance != null && Instance != this)
        {
            Debug.LogError("[MallManager] More than one in the scene. Keep exactly one.", this);
            return;
        }
        Instance = this;
        // Saving and loading the mall (host): one on this object unless it's set up somewhere already.
        if (FindFirstObjectByType<SaveSystem>() == null) gameObject.AddComponent<SaveSystem>();
    }

    // NetworkLists must be created before the object spawns, and only once.
    private void EnsureTeamList()
    {
        teamMembers ??= new NetworkList<TeamMember>(
            null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    }

    public override void OnNetworkSpawn()
    {
        // Plots may have spawned before us; pick them all up (Register ignores repeats).
        foreach (var plot in FindObjectsByType<StorePlot>(FindObjectsSortMode.None))
            Register(plot);

        teamMembers.OnListChanged += OnTeamListChanged;

        if (!IsServer) return;

        NetworkManager.OnClientConnectedCallback += OnClientConnected;
        NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;

        // Anyone already connected (the host itself, and everyone who came from the lobby) gets a store
        // too, once the stores are spawned: starting the mall from the lobby loads this scene for players
        // who are already connected, and its stores can spawn after us (an unspawned store can't be given).
        StartCoroutine(GiveStoresToConnectedWhenReady());
    }

    private System.Collections.IEnumerator GiveStoresToConnectedWhenReady()
    {
        waitingForStores = true;
        float giveUpAt = Time.realtimeSinceStartup + 10f;
        while (Time.realtimeSinceStartup < giveUpAt && !StoresSpawned()) yield return null;
        if (!StoresSpawned())
            Debug.LogWarning("[MallManager] Some stores still weren't spawned after 10 s; giving out stores anyway.", this);
        foreach (var plot in FindObjectsByType<StorePlot>(FindObjectsSortMode.None)) Register(plot);
        // A save picked in the lobby: loaded now, before anyone's given a store (returning players get theirs back).
        if (SaveSystem.Instance != null) yield return SaveSystem.Instance.LoadPending();
        waitingForStores = false;
        foreach (ulong id in new List<ulong>(NetworkManager.ConnectedClientsIds))
            OnClientConnected(id);

        // Everyone from the lobby here with their player, each on a team with a store: then each is sent to
        // their store's front (here, by the host, so nobody's left where they appeared), and play starts.
        float giveUp = Time.realtimeSinceStartup + readyTimeout;
        while (Time.realtimeSinceStartup < giveUp && !EveryoneIn()) yield return null;
        if (!EveryoneIn()) Debug.LogWarning($"[MallManager] Not everyone was in after {readyTimeout:0} s: starting anyway.", this);
        var placed = new List<PlayerController3D>();
        foreach (var client in NetworkManager.ConnectedClientsList)
            if (ServerPlace(client.ClientId) is PlayerController3D pc) placed.Add(pc);
        yield return new WaitForSecondsRealtime(0.5f); // (the moves land before anyone can walk)
        playReady.Value = true;
        foreach (var pc in placed) if (pc != null && pc.IsSpawned) pc.ServerSetArrived();
        Debug.Log($"[MallManager] Mall ready: {NetworkManager.ConnectedClientsIds.Count} player(s) in.", this);
    }

    // Host: put a player at their spot. Their last spot (saved, or from before they left) if there's room to
    // stand there; the mall's main spawn if it's covered now; their store's front if they have no last spot.
    private PlayerController3D ServerPlace(ulong clientId)
    {
        if (!NetworkManager.ConnectedClients.TryGetValue(clientId, out var client) || client.PlayerObject == null ||
            !client.PlayerObject.TryGetComponent<PlayerController3D>(out var pc)) return null;
        string playerName = MallConnection.Instance != null ? MallConnection.Instance.NameOf(clientId) : null;
        var store = OwnStoreOf(clientId);
        Vector3 pos;
        Quaternion rot;
        string where;
        if (PlayersSave.Instance != null && PlayersSave.Instance.TakeSpot(playerName, out Vector3 last, out float yaw))
        {
            if (pc.CanStandAt(last)) { pos = last; rot = Quaternion.Euler(0f, yaw, 0f); where = "their last spot"; }
            else
            {
                PlayerSpawnPoint.Pick(out pos, out rot, pc.FeetPosition, pc.transform.rotation);
                where = "the main spawn (their last spot is covered now)";
            }
        }
        else if (store != null) { store.GetSpawnPose(out pos, out rot); where = $"{store.name}'s front"; }
        else return pc; // (no store, no last spot: where they appeared)
        pc.TeleportOwnerRpc(pos, rot);
        Debug.Log($"[MallManager] {playerName ?? $"Player {clientId}"} placed at {where}.", this);
        return pc;
    }

    // Host: someone joining a mall that's already going: in (hidden, loading) until they have their store and
    // player, then placed, then shown.
    private System.Collections.IEnumerator ArriveLate(ulong clientId)
    {
        float giveUp = Time.realtimeSinceStartup + readyTimeout;
        while (Time.realtimeSinceStartup < giveUp)
        {
            if (!NetworkManager.ConnectedClients.TryGetValue(clientId, out var client)) yield break; // (left again)
            if (client.PlayerObject != null && client.PlayerObject.IsSpawned && OwnStoreOf(clientId) != null) break;
            yield return null;
        }
        var pc = ServerPlace(clientId);
        if (pc == null) yield break;
        yield return new WaitForSecondsRealtime(0.5f);
        if (pc != null && pc.IsSpawned) pc.ServerSetArrived();
    }

    private bool EveryoneIn()
    {
        var conn = MallConnection.Instance;
        if (conn != null && conn.IsStartingGame) return false;
        foreach (var client in NetworkManager.ConnectedClientsList)
            if (client.PlayerObject == null || !client.PlayerObject.IsSpawned || OwnStoreOf(client.ClientId) == null) return false;
        return true;
    }

    // A player's team's store, the starter one first.
    private StorePlot OwnStoreOf(ulong clientId)
    {
        StorePlot any = null;
        foreach (var plot in plots.Values)
        {
            if (plot == null || !plot.IsAuthorized(clientId)) continue;
            if (plot.IsStarterPlot) return plot;
            any ??= plot;
        }
        return any;
    }

    private bool waitingForStores; // anyone joining meanwhile is given a store when the wait's over

    private static bool StoresSpawned()
    {
        foreach (var plot in FindObjectsByType<StorePlot>(FindObjectsSortMode.None))
            if (plot.isActiveAndEnabled && !plot.IsSpawned) return false;
        var economy = EconomyManager.Instance;
        return economy == null || economy.IsSpawned;
    }

    public override void OnNetworkDespawn()
    {
        teamMembers.OnListChanged -= OnTeamListChanged;

        if (IsServer && NetworkManager != null)
        {
            NetworkManager.OnClientConnectedCallback -= OnClientConnected;
            NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }
    }

    public override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        base.OnDestroy();
    }

    public void Register(StorePlot plot)
    {
        if (plot == null) return;
        if (plots.TryGetValue(plot.PlotId, out var existing))
        {
            if (existing != plot)
                Debug.LogError($"[MallManager] Plot id {plot.PlotId} is used by both " +
                               $"'{existing.name}' and '{plot.name}'. Ids must be unique.", plot);
            return;
        }
        plots.Add(plot.PlotId, plot);
        StoreListing.RetrackAll(); // anything already spawned there is now in a store
    }

    public void Unregister(StorePlot plot)
    {
        if (plot != null && plots.TryGetValue(plot.PlotId, out var existing) && existing == plot)
        {
            plots.Remove(plot.PlotId);
            StoreListing.RetrackAll();
        }
    }

    /* ========================= QUERIES ========================= */

    public bool TryGetPlot(int plotId, out StorePlot plot) => plots.TryGetValue(plotId, out plot);

    /// <summary>The store whose (purchased) space contains this point, or null for hallways etc.</summary>
    public StorePlot GetPlotAt(Vector3 worldPoint)
    {
        foreach (var plot in plots.Values)
            if (plot.Contains(worldPoint)) return plot;
        return null;
    }

    /// <summary>
    /// The store containing this point, or else one within Reach meters of its space (for things that
    /// stick out a little, like windows and doors in the front wall). Null if none.
    /// </summary>
    public StorePlot GetPlotNear(Vector3 worldPoint, float reach)
    {
        var inside = GetPlotAt(worldPoint);
        if (inside != null || reach <= 0f) return inside;
        foreach (var plot in plots.Values)
            if (plot.IsInsideOrNear(worldPoint, reach)) return plot;
        return null;
    }

    /// <summary>Why a team can't own another store (null if it can): Max Stores Per Team, or its level.</summary>
    public string WhyCantOwnMore(ulong teamId)
    {
        int owned = CountPlotsOwnedByTeam(teamId);
        if (owned >= maxStoresPerTeam) return $"Your team owns the most stores allowed ({maxStoresPerTeam})";
        if (owned >= ProgressionManager.StoresAllowed(teamId))
        {
            int need = ProgressionManager.LevelForStores(owned + 1);
            return need > 0 ? $"Reach level {need} to own another store" : "Your team can't own more stores";
        }
        return null;
    }

    public int CountPlotsOwnedByTeam(ulong teamId)
    {
        int n = 0;
        foreach (var plot in plots.Values)
            if (plot.HasOwner && plot.OwnerTeamId == teamId) n++;
        return n;
    }

    /* ========================= TEAMS ========================= */

    /// <summary>
    /// The team a player is on. Players nobody has put on a team are a team of one,
    /// so with no MallManager (or before syncing) this is just their client id.
    /// </summary>
    public static ulong GetTeamOf(ulong clientId)
    {
        var list = Instance != null ? Instance.teamMembers : null;
        if (list != null)
            foreach (var m in list.Each())
                if (m.clientId == clientId) return m.teamId;
        return clientId;
    }

    /// <summary>Is this player on a team yet? (A player who's just joined isn't, for a moment.)</summary>
    public static bool IsOnATeam(ulong clientId)
    {
        var list = Instance != null ? Instance.teamMembers : null;
        if (list == null) return false;
        foreach (var m in list.Each()) if (m.clientId == clientId) return true;
        return false;
    }

    /// <summary>Connected players on a team.</summary>
    public List<ulong> GetTeamMembers(ulong teamId)
    {
        var result = new List<ulong>();
        foreach (var m in teamMembers.Each())
            if (m.teamId == teamId) result.Add(m.clientId);
        return result;
    }

    private void OnTeamListChanged(NetworkListEvent<TeamMember> e)
    {
        foreach (var plot in plots.Values) plot.RefreshLocalView();
        TeamsChanged?.Invoke();
    }

    private void ServerSetTeam(ulong clientId, ulong teamId)
    {
        for (int i = 0; i < teamMembers.Count; i++)
        {
            if (teamMembers[i].clientId != clientId) continue;
            teamMembers[i] = new TeamMember { clientId = clientId, teamId = teamId };
            return;
        }
        teamMembers.Add(new TeamMember { clientId = clientId, teamId = teamId });
    }

    private void ServerRemoveFromTeams(ulong clientId)
    {
        for (int i = teamMembers.Count - 1; i >= 0; i--)
            if (teamMembers[i].clientId == clientId) teamMembers.RemoveAt(i);
    }

    /// <summary>
    /// Server: move a player onto another team (co-op). Fails if that team is full. Their old
    /// team keeps its stores while it still has players; an empty team's stores are freed.
    /// Nothing calls this yet; it's the hook for the co-op menu.
    /// </summary>
    public bool ServerTryJoinTeam(ulong clientId, ulong teamId)
    {
        if (!IsServer) return false;

        ulong oldTeam = GetTeamOf(clientId);
        if (oldTeam == teamId) return true;
        if (GetTeamMembers(teamId).Count >= maxPlayersPerTeam) return false;

        ServerStopEdit(clientId);
        ServerSetTeam(clientId, teamId);
        if (GetTeamMembers(oldTeam).Count == 0) ServerReleaseTeam(oldTeam);
        return true;
    }

    private void ServerReleaseTeam(ulong teamId)
    {
        foreach (var plot in plots.Values)
            if (plot.HasOwner && plot.OwnerTeamId == teamId)
                plot.ServerRelease();

        if (EconomyManager.Instance != null) EconomyManager.Instance.ServerForgetTeam(teamId);
        if (LicenseManager.Instance != null) LicenseManager.Instance.ServerForgetTeam(teamId);
        if (FranchiseManager.Instance != null) FranchiseManager.Instance.ServerForgetTeam(teamId);
    }

    /// <summary>Server: charge a team, if there's an economy. With no EconomyManager everything is free.</summary>
    private static bool ServerTryCharge(ulong teamId, int amount, string what, UnityEngine.Object context)
    {
        var eco = EconomyManager.Instance;
        if (eco == null || !eco.IsSpawned || eco.ServerTrySpend(teamId, amount)) return true;
        Debug.Log($"[MallManager] Team {teamId} can't afford {what} ({amount}).", context);
        return false;
    }

    /* ========================= PERMISSIONS ========================= */

    /// <summary>
    /// A "work zone" for this player: a store they're authorized for, or any loading dock.
    /// </summary>
    public bool IsWorkZoneFor(ulong clientId, Vector3 worldPoint)
    {
        // In a parked delivery truck with its door open: unloading it, like the dock it's backed into
        // (the truck usually stands outside the dock's own boxes). Shut, or driving: no.
        foreach (var truck in DeliveryTruck.All)
            if (truck != null && truck.IsSpawned && truck.CargoContains(worldPoint))
                return truck.DoorOpen && truck.CurrentPhase == DeliveryTruck.Phase.Parked;
        var plot = GetPlotAt(worldPoint);
        if (plot != null) return plot.IsAuthorized(clientId);
        return LoadingDockZone.GetDockAt(worldPoint) != null;
    }

    /// <summary>
    /// True if this spot is on a shipment area of a store this player isn't allowed in, so they
    /// can't block someone else's deliveries by parking things there.
    /// </summary>
    public static bool IsOthersShipmentArea(ulong clientId, Vector3 position)
    {
        if (Instance == null) return false;
        foreach (var plot in Instance.plots.Values)
            if (!plot.IsAuthorized(clientId) && plot.IsOnShipmentArea(position)) return true;
        return false;
    }

    /// <summary>
    /// Pick up / place / stock: it's where the item (or the spot) is that counts, not where the player
    /// stands: in one of their work zones (own store or a dock). Hallway Pickup: it's a stock crate being
    /// picked up, which may also be lying in a hallway (what a caught shoplifter dropped). Holding is never checked, so
    /// carrying something out into the hallway is fine; you just can't set it down there.
    /// With no MallManager in the scene everything is allowed, so test scenes still work.
    /// </summary>
    public static bool CanPickupOrPlace(ulong clientId, Vector3 playerPosition, Vector3 targetPosition,
                                        bool hallwayPickup = false)
    {
        if (Instance == null) return true;

        // Carts: your own team's cart can be loaded and unloaded anywhere (it's how things travel);
        // another team's cart never.
        var cart = CartNet.FindCartAt(targetPosition);
        if (cart != null) return cart.CanUse(clientId);

        // Another store's dock storage: theirs alone (nothing taken out, nothing put in).
        if (LoadingDockZone.GetDockAt(targetPosition) != null && IsOthersShipmentArea(clientId, targetPosition)) return false;

        if (Instance.IsWorkZoneFor(clientId, targetPosition)) return true;
        return hallwayPickup && Instance.GetPlotAt(targetPosition) == null; // lying in a hallway
    }

    /// <summary>On a shipment area of one of this player's own stores?</summary>
    private static readonly Vector3[] cornerScratch = new Vector3[4];

    /// <summary>
    /// Set down at the docks in your dock storage, but hanging out of it: the whole thing (its base) has to be in
    /// it, not just where it's aimed. False anywhere else (in a store, on a cart: other rules).
    /// </summary>
    public static bool SticksOutOfDockStorage(ulong clientId, ItemDef def, GameObject boxPrefab, Vector3 position, Quaternion rotation)
    {
        if (LoadingDockZone.GetDockAt(position) == null || CartNet.FindCartAt(position) != null) return false;
        if (!IsOwnShipmentArea(clientId, position)) return false; // (not in it at all: the no-place rule says no)
        if (!PlacementCheck.BaseCorners(def, boxPrefab, position, rotation, cornerScratch)) return false;
        foreach (var c in cornerScratch)
            if (!IsOwnShipmentArea(clientId, c)) return true;
        return false;
    }

    public static bool IsOwnShipmentArea(ulong clientId, Vector3 position)
    {
        if (Instance == null) return false;
        foreach (var plot in Instance.plots.Values)
            if (plot.IsAuthorized(clientId) && plot.IsOnShipmentArea(position)) return true;
        return false;
    }

    /// <summary>
    /// Dropping off another team's delivery: holding something from a box that team ordered and setting
    /// it down in one of that team's stores, or on one of their stores' shipment areas (their dock storage).
    /// Allowed even though it's not your store (it earns a help point and tells them). Only their own
    /// delivery: anything else still can't go in another team's store.
    /// </summary>
    public static bool IsDeliveringTo(ulong clientId, ulong heldFromTeam, Vector3 playerPosition, Vector3 targetPosition)
    {
        if (Instance == null || heldFromTeam == ulong.MaxValue || heldFromTeam == GetTeamOf(clientId)) return false;
        var plot = Instance.GetPlotAt(targetPosition);
        if (plot != null) return plot.HasOwner && plot.OwnerTeamId == heldFromTeam;
        foreach (var p in Instance.plots.Values)
            if (p != null && p.HasOwner && p.OwnerTeamId == heldFromTeam && p.IsOnShipmentArea(targetPosition)) return true;
        return false;
    }

    /// <summary>
    /// Set down on a checkout counter (its belt or top): never. The counter's belt only holds customers'
    /// things, and something put there got stuck (no collider, no prompt).
    /// </summary>
    public static bool IsOnCheckoutCounter(Vector3 targetPosition)
    {
        var hits = Physics.RaycastAll(targetPosition + Vector3.up * 0.3f, Vector3.down, 0.6f, ~0, QueryTriggerInteraction.Ignore);
        foreach (var h in hits) if (h.collider.GetComponentInParent<CheckoutCounter>() != null) return true;
        return false;
    }

    /// <summary>In a delivery truck's cargo space: things only come out of a truck, never go back in.</summary>
    public static bool IsInTruck(Vector3 targetPosition)
    {
        foreach (var truck in DeliveryTruck.All)
            if (truck != null && truck.IsSpawned && truck.CargoContains(targetPosition)) return true;
        return false;
    }

    /// <summary>
    /// Nobody may set things down here: the loading docks (deliveries are only picked up there), except onto a
    /// cart standing at the dock, or in the player's own store's dock storage (StorePlot → Dock Storage).
    /// </summary>
    public static bool IsNoPlaceZone(ulong clientId, Vector3 targetPosition, ulong heldFromTeam = ulong.MaxValue) =>
        LoadingDockZone.GetDockAt(targetPosition) != null && CartNet.FindCartAt(targetPosition) == null &&
        !IsOwnShipmentArea(clientId, targetPosition) &&
        !IsDeliveringTo(clientId, heldFromTeam, targetPosition, targetPosition); // (their delivery into their dock storage)

    /// <summary>
    /// Where deliveries go: a loading dock or any store's shipment area. Something picked up out of a
    /// delivery box goes back down there in its box (see PlayerInventoryNet.HeldBoxed).
    /// </summary>
    public static bool IsDeliveryArea(Vector3 position)
    {
        if (LoadingDockZone.GetDockAt(position) != null) return true;
        if (Instance == null) return false;
        foreach (var plot in Instance.plots.Values)
            if (plot.IsOnShipmentArea(position)) return true;
        return false;
    }

    /// <summary>Server: send a store's carts back to their home spots (for the recall button).</summary>
    public void ServerRecallCarts(ulong clientId, int plotId)
    {
        if (!IsServer || !plots.TryGetValue(plotId, out var plot) || !plot.IsAuthorized(clientId)) return;
        foreach (var cart in CartNet.GetCartsOf(plot)) cart.ServerRecall();
    }

    /// <summary>For the recall-cart button: MallManager.Instance.RequestRecallCartsServerRpc(plot.PlotId).</summary>
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestRecallCartsServerRpc(int plotId, RpcParams rpcParams = default)
    {
        ServerRecallCarts(rpcParams.Receive.SenderClientId, plotId);
    }

    /// <summary>
    /// Interactables: never inside another player's store. Ones marked Only In Own Zones
    /// (carts) additionally only work inside your own store or at a dock.
    /// </summary>
    public static bool CanInteract(ulong clientId, Vector3 targetPosition, bool onlyInOwnZones = false)
    {
        if (Instance == null) return true;

        if (onlyInOwnZones)
            return Instance.IsWorkZoneFor(clientId, targetPosition);

        var plot = Instance.GetPlotAt(targetPosition);
        return plot == null || !plot.HasOwner || plot.IsAuthorized(clientId);
    }

    /* ========================= OWNERSHIP (SERVER) ========================= */

    private void OnClientConnected(ulong clientId)
    {
        if (waitingForStores) return;
        if (playReady.Value) StartCoroutine(ArriveLate(clientId)); // (joining a mall that's going)
        // Back in a loaded mall: their saved team (and its stores). Else everyone starts as a team of one.
        if (!ContainsMember(clientId) && SaveSystem.Instance != null && SaveSystem.Instance.TryClaimTeam(clientId, out ulong savedTeam))
            ServerSetTeam(clientId, savedTeam);
        if (!ContainsMember(clientId)) ServerSetTeam(clientId, clientId);
        // Their help points from a loaded save, by name.
        if (HelpPoints.Instance != null) HelpPoints.Instance.ServerPlayerJoined(clientId);

        ulong team = GetTeamOf(clientId);
        if (!assignStarterPlots || CountPlotsOwnedByTeam(team) > 0) return;

        foreach (var plot in plots.Values)
        {
            if (plot.IsStarterPlot && !plot.HasOwner && plot.IsSpawned)
            {
                plot.ServerSetOwner(team);
                // A team's first store pays its Starting Money (once per team).
                if (EconomyManager.Instance != null)
                    EconomyManager.Instance.ServerGrantStartingMoney(team, plot.StartingMoney);
                return;
            }
        }

        // No free starter store: they share one (the team with the fewest players; past Max Players Per
        // Team if need be, better than no store at all).
        ulong best = ulong.MaxValue;
        int fewest = int.MaxValue;
        var seen = new HashSet<ulong>();
        foreach (var plot in plots.Values)
        {
            if (!plot.HasOwner || plot.OwnerTeamId == team || !seen.Add(plot.OwnerTeamId)) continue;
            int count = GetTeamMembers(plot.OwnerTeamId).Count;
            if (count == 0 && SaveSystem.Instance != null && SaveSystem.Instance.KeepAbsentTeams) continue; // (a team that's away keeps its store)
            if (count >= fewest) continue;
            fewest = count;
            best = plot.OwnerTeamId;
        }
        if (best != ulong.MaxValue)
        {
            ServerSetTeam(clientId, best);
            string store = "a store";
            foreach (var plot in plots.Values) if (plot.HasOwner && plot.OwnerTeamId == best) { store = $"'{plot.DisplayName}'"; break; }
            Debug.Log($"[MallManager] No free starter store for client {clientId}: sharing {store} (team {best}).", this);
            if (NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyClientText(clientId, "Sharing a store",
                    $"Every starter store is taken, so you're running {store} together with its team.");
            return;
        }
        Debug.LogWarning($"[MallManager] No free starter store for client {clientId}, and no team with room to share. " +
                         "Add more StorePlots marked Is Starter Plot.", this);
    }

    private bool ContainsMember(ulong clientId)
    {
        foreach (var m in teamMembers.Each())
            if (m.clientId == clientId) return true;
        return false;
    }

    private void OnClientDisconnected(ulong clientId)
    {
        // Never leave a store stuck in edit mode (closed, items floating) after its editor leaves.
        ServerStopEdit(clientId);

        ulong team = GetTeamOf(clientId);
        ServerRemoveFromTeams(clientId);

        // A team keeps its stores while any teammate is still connected (and, with saving on, while they're
        // away: theirs again when one comes back).
        bool keep = SaveSystem.Instance != null && SaveSystem.Instance.KeepAbsentTeams;
        if (GetTeamMembers(team).Count > 0) return; // teammates still here: they keep running it
        if (releaseOnDisconnect && !keep) { ServerReleaseTeam(team); return; }
        ServerCloseUpTeam(team);
    }

    // The last of a team left and their stores stay theirs: shut every door of theirs (front, dock, staff)
    // and close the stores to customers, so nobody walks in or takes things while they're away.
    private void ServerCloseUpTeam(ulong team)
    {
        foreach (var plot in plots.Values)
        {
            if (plot == null || !plot.HasOwner || plot.OwnerTeamId != team) continue;
            plot.ServerSetClosed(true);
            foreach (var door in DoorNet.All)
                if (door != null && door.IsSpawned && door.OwnerStore == plot && door.IsOpen) door.ServerSetOpen(false);
        }
    }

    /// <summary>
    /// Server: put the store the player is standing in into edit mode, with them as the editor.
    /// Fails if it isn't their store or someone else is already editing it.
    /// </summary>
    public bool ServerTryStartEdit(ulong clientId, Vector3 playerPosition) =>
        ServerTryStartEdit(clientId, playerPosition, out _);

    /// <summary>Server: start editing the store this player stands in. reason says why not, if it fails.</summary>
    public bool ServerTryStartEdit(ulong clientId, Vector3 playerPosition, out string reason)
    {
        reason = null;
        if (!IsServer) return false;

        var plot = GetPlotAt(playerPosition);
        if (plot == null || !plot.IsAuthorized(clientId)) { reason = "Stand in a store you own to edit it."; return false; }
        if (plot.IsRenovating)
        {
            if (plot.EditorClientId == clientId) return true;
            reason = "Someone else is already editing this store.";
            return false;
        }

        // Editing takes everything in the store out and walls it off, so nobody else may be inside:
        // they get Clear Seconds to leave (then they're moved out), and edit mode starts after that.
        if (AnyoneElseInside(plot, clientId))
        {
            if (!clearing.ContainsKey(plot.PlotId))
            {
                clearing[plot.PlotId] = (NetworkManager.ServerTime.Time + clearSeconds, clientId);
                foreach (var client in NetworkManager.ConnectedClientsList)
                    if (client.ClientId != clientId && client.PlayerObject != null &&
                        plot.Contains(client.PlayerObject.transform.position) && NotificationManager.Instance != null)
                        NotificationManager.Instance.ServerNotifyClientText(client.ClientId,
                            $"{plot.DisplayName} is closing for renovation", $"Leave within {clearSeconds:0} seconds.", true);
            }
            reason = $"Everyone else must leave the store first: they have {clearSeconds:0} seconds. Edit mode starts after that.";
            return false;
        }

        // A counter someone's checking out at stays where it is while editing (StoreEditController locks it),
        // so that doesn't stop edit mode.

        ServerStopEdit(clientId); // one store at a time
        plot.ServerSetEditor(clientId);
        return true;
    }

    // Host: stores being cleared for edit mode: when the time's up, and who asked.
    private readonly Dictionary<int, (double endsAt, ulong requester)> clearing = new();

    private bool AnyoneElseInside(StorePlot plot, ulong except)
    {
        foreach (var client in NetworkManager.ConnectedClientsList)
            if (client.ClientId != except && client.PlayerObject != null && plot.Contains(client.PlayerObject.transform.position))
                return true;
        return false;
    }

    /// <summary>Host: is this spot in a store being cleared for edit mode (no placing there meanwhile)?</summary>
    public bool IsClearingAt(Vector3 position)
    {
        var plot = GetPlotAt(position);
        return plot != null && clearing.ContainsKey(plot.PlotId);
    }

    // Host: a clearing store whose time is up (or that's empty already): move anyone left out, then start
    // the requester's edit mode. Called from Update.
    private void ServerTickClearing()
    {
        if (clearing.Count == 0) return;
        double now = NetworkManager.ServerTime.Time;
        List<int> done = null;
        foreach (var kv in clearing)
        {
            if (!plots.TryGetValue(kv.Key, out var plot)) { (done ??= new()).Add(kv.Key); continue; }
            ulong requester = kv.Value.requester;
            var who = NetworkManager.ConnectedClients.TryGetValue(requester, out var c) ? c.PlayerObject : null;
            // The one who asked left (or the store) : never mind.
            if (who == null || !plot.Contains(who.transform.position)) { (done ??= new()).Add(kv.Key); continue; }
            bool empty = !AnyoneElseInside(plot, requester);
            if (!empty && now < kv.Value.endsAt) continue;

            plot.GetSpawnPose(out Vector3 outside, out Quaternion facing);
            foreach (var client in NetworkManager.ConnectedClientsList)
                if (client.ClientId != requester && client.PlayerObject != null &&
                    plot.Contains(client.PlayerObject.transform.position) &&
                    client.PlayerObject.TryGetComponent<PlayerController3D>(out var mover))
                    mover.TeleportOwnerRpc(outside, facing);
            (done ??= new()).Add(kv.Key);
            if (who.TryGetComponent<StoreEditController>(out var editor)) editor.ServerBeginEdit();
        }
        if (done != null) foreach (int id in done) clearing.Remove(id);
    }

    /// <summary>Server: end every edit session this player has open.</summary>
    public void ServerStopEdit(ulong clientId)
    {
        if (!IsServer) return;
        foreach (var plot in plots.Values)
            if (plot.EditorClientId == clientId)
                plot.ServerSetEditor(StorePlot.NoOwner);
    }

    /// <summary>The store this player is currently editing, or null.</summary>
    public StorePlot GetPlotEditedBy(ulong clientId)
    {
        foreach (var plot in plots.Values)
            if (plot.IsRenovating && plot.EditorClientId == clientId) return plot;
        return null;
    }

    /// <summary>
    /// Server: give an unowned store to a player. Money isn't checked yet;
    /// that hook goes here once there's an economy.
    /// </summary>
    public bool ServerTryClaimPlot(ulong clientId, int plotId)
    {
        if (!IsServer || !plots.TryGetValue(plotId, out var plot)) return false;
        if (plot.HasOwner) return false;
        ulong team = GetTeamOf(clientId);
        string why = WhyCantOwnMore(team);
        if (why != null)
        {
            Debug.Log($"[MallManager] Team {team} can't buy '{plot.DisplayName}': {why}.", plot);
            return false;
        }

        if (!ServerTryCharge(team, plot.Price, $"'{plot.DisplayName}'", plot)) return false;
        plot.ServerSetOwner(team);
        Debug.Log($"[MallManager] Client {clientId} bought '{plot.DisplayName}' for team {team}.", plot);
        return true;
    }

    /// <summary>
    /// Server: buy a store from its for-sale wall. Same as claiming, plus a check that the
    /// player is actually standing at that store's for-sale wall.
    /// </summary>
    public bool ServerTryBuyFromSign(ulong clientId, int plotId)
    {
        if (!IsServer || !plots.TryGetValue(plotId, out var plot)) return false;

        var player = NetworkManager.ConnectedClients.TryGetValue(clientId, out var client) ? client.PlayerObject : null;
        if (player == null || !plot.IsNearForSaleWall(player.transform.position)) return false;

        return ServerTryClaimPlot(clientId, plotId);
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestBuyFromSignServerRpc(int plotId, RpcParams rpcParams = default)
    {
        ServerTryBuyFromSign(rpcParams.Receive.SenderClientId, plotId);
    }

    /// <summary>Server: unlock an expansion segment (removes its false walls on every client).</summary>
    public bool ServerTryBuySegment(ulong clientId, int plotId, int segmentIndex, bool charge = true)
    {
        if (!IsServer || !plots.TryGetValue(plotId, out var plot)) return false;
        if (!plot.IsAuthorized(clientId)) return false;
        if (segmentIndex < 0 || segmentIndex >= plot.SegmentCount) return false;
        if (plot.IsSegmentPurchased(segmentIndex)) return false;
        if (!plot.CanBuySegmentNext(segmentIndex)) return false; // in order: the ones before it first
        // Its walls go away: nothing may be hung on them (and the store's items are put away while editing).
        if (plot.IsRenovating || plot.CountItemsOnSegmentWalls(segmentIndex) > 0) return false;

        if (charge && !ServerTryCharge(GetTeamOf(clientId), plot.GetSegmentPrice(segmentIndex),
                $"segment {segmentIndex} of '{plot.DisplayName}'", plot)) return false;
        plot.ServerUnlockSegment(segmentIndex);
        return true;
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestClaimPlotServerRpc(int plotId, RpcParams rpcParams = default)
    {
        ServerTryClaimPlot(rpcParams.Receive.SenderClientId, plotId);
    }

    /// <summary>
    /// Buy a segment of one of your stores from anywhere. This is the call for the shop's license /
    /// buy menu: MallManager.Instance.RequestBuySegmentServerRpc(plot.PlotId, index). Use
    /// GetSegmentOffers to list what can be bought.
    /// </summary>
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestBuySegmentServerRpc(int plotId, int segmentIndex, RpcParams rpcParams = default)
    {
        ServerTryBuySegment(rpcParams.Receive.SenderClientId, plotId, segmentIndex);
    }

    /// <summary>One segment a player's team could buy (for the license / buy menu).</summary>
    public struct SegmentOffer
    {
        public StorePlot plot;
        public int index;
        public string name;
        public int price;
    }

    /// <summary>Every segment not yet bought in the stores this player's team owns (works on any machine).</summary>
    public void GetSegmentOffers(ulong clientId, List<SegmentOffer> into)
    {
        into.Clear();
        foreach (var plot in plots.Values)
        {
            if (plot == null || !plot.IsAuthorized(clientId)) continue;
            for (int i = 0; i < plot.SegmentCount; i++)
                if (!plot.IsSegmentPurchased(i))
                    into.Add(new SegmentOffer { plot = plot, index = i, name = plot.GetSegmentName(i), price = plot.GetSegmentPrice(i) });
        }
    }

    /// <summary>Dev hotkey B: segment for free (only while the host has Dev Hotkeys on).</summary>
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void DevBuySegmentServerRpc(int plotId, int segmentIndex, RpcParams rpcParams = default)
    {
        if (devHotkeys) ServerTryBuySegment(rpcParams.Receive.SenderClientId, plotId, segmentIndex, charge: false);
    }

    /* ========================= OPEN / CLOSED ========================= */

    /// <summary>Server: open or close a store. Only its team may.</summary>
    public bool ServerTrySetStoreClosed(ulong clientId, int plotId, bool closed)
    {
        if (!IsServer || !plots.TryGetValue(plotId, out var plot)) return false;
        if (!plot.IsAuthorized(clientId)) return false;
        plot.ServerSetClosed(closed);
        return true;
    }

    /// <summary>
    /// Open or close one of your stores, from any client. This is the call for the store menu:
    /// MallManager.Instance.RequestSetStoreClosedServerRpc(plot.PlotId, true).
    /// </summary>
    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    public void RequestSetStoreClosedServerRpc(int plotId, bool closed, RpcParams rpcParams = default)
    {
        ServerTrySetStoreClosed(rpcParams.Receive.SenderClientId, plotId, closed);
    }

    /* ========================= DEV ========================= */

    private void Update()
    {
        if (IsServer && IsSpawned) ServerTickClearing();
        if (!devHotkeys || !IsSpawned || UIState.IsMenuOpen) return;
        bool editing = GetPlotEditedBy(NetworkManager.LocalClientId) != null; // edit mode uses B and C itself
        if (!editing && Input.GetKeyDown(KeyCode.C)) DevToggleClosed();
        if (editing || !Input.GetKeyDown(KeyCode.B)) return;

        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;

        // Uses the full footprint so you can buy a segment while standing at its edge.
        foreach (var plot in plots.Values)
        {
            if (!plot.ContainsIncludingUnpurchased(player.transform.position)) continue;

            for (int i = 0; i < plot.SegmentCount; i++)
            {
                if (plot.IsSegmentPurchased(i)) continue;
                DevBuySegmentServerRpc(plot.PlotId, i);
                Debug.Log($"[MallManager] Dev: buying segment {i} of '{plot.DisplayName}'.", plot);
                return;
            }
            Debug.Log($"[MallManager] Dev: '{plot.DisplayName}' has no segments left to buy.", plot);
            return;
        }
    }

    /// <summary>C: open/close the store you're in, or whose door you're standing at.</summary>
    private void DevToggleClosed()
    {
        var player = NetworkManager.LocalClient?.PlayerObject;
        if (player == null) return;

        Vector3 pos = player.transform.position;
        ulong me = NetworkManager.LocalClientId;
        foreach (var plot in plots.Values)
        {
            if (!plot.IsAuthorized(me)) continue;
            if (!plot.Contains(pos) && !plot.IsNearDoor(pos, 4f)) continue;

            bool close = !plot.IsClosedByOwner;
            RequestSetStoreClosedServerRpc(plot.PlotId, close);
            Debug.Log($"[MallManager] Dev: {(close ? "closing" : "opening")} '{plot.DisplayName}'.", plot);
            return;
        }
        Debug.Log("[MallManager] Dev: stand in your store (or at one of its doors) to open/close it.");
    }
}