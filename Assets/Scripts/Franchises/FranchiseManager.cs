using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Franchise auctions (one in the scene, with a NetworkObject). Each franchise goes up for open bids;
/// a bid takes the money from the team right away and gives it back when someone outbids it; a bid
/// in the last Extend Window seconds pushes the end back to that. The top bid when time runs out wins:
/// that team alone can order the franchise's items for its Hold Seconds. Bidding for the next hold runs
/// during the last Auction Seconds of the current one, so there's no gap. An auction with no bids just
/// starts over. Items already in a store can still be sold after the franchise is lost. A holder can
/// give a franchise up early: bidding for it opens right away, and that team can't bid in it.
///
/// Network: one small synced list of franchise states. The host holds the money and checks every bid.
/// Notifications (from the synced state, nothing extra sent): auctions starting, being outbid, winning
/// and losing a franchise.
/// </summary>
public partial class FranchiseManager : NetworkBehaviour, ISaveable
{
    public static FranchiseManager Instance { get; private set; }

    public const ulong Nobody = ulong.MaxValue;

    public struct State : INetworkSerializeByMemcpy, IEquatable<State>
    {
        public int franchiseId;
        public ulong holder;        // Nobody = not held
        public double heldUntil;    // server time
        public bool bidding;        // an auction is running
        public double auctionEnds;
        public ulong topTeam;       // Nobody = no bids yet
        public int topBid;
        public ulong banned;        // gave it up: can't bid in its next auction (Nobody = no one)
        public bool Equals(State o) => franchiseId == o.franchiseId && holder == o.holder && heldUntil == o.heldUntil &&
                                      bidding == o.bidding && auctionEnds == o.auctionEnds && topTeam == o.topTeam &&
                                      topBid == o.topBid && banned == o.banned;
        public override bool Equals(object obj) => obj is State o && Equals(o);
        public override int GetHashCode() => franchiseId * 397 ^ topBid;
    }

    [SerializeField] private List<FranchiseDef> franchises = new();
    [Tooltip("Seconds after the game starts before the first auctions (each franchise a bit after the last).")]
    [SerializeField, Min(0f)] private float firstAuctionAfter = 120f;
    [SerializeField, Min(0f)] private float betweenFirstAuctions = 60f;
    [Tooltip("A bid this close to the end pushes the end back to this many seconds away.")]
    [SerializeField, Min(0f)] private float extendWindow = 30f;

    public event Action Changed;
    /// <summary>Owner: the answer to a bid ("" = done).</summary>
    public event Action<string> ResultReceived;

    public IReadOnlyList<FranchiseDef> Franchises => franchises;

    private NetworkList<State> states;
    private readonly Dictionary<int, FranchiseDef> byId = new();

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Debug.LogWarning("[FranchiseManager] More than one in the scene; using the first.", this);
            return;
        }
        Instance = this;
        states = new NetworkList<State>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // Each franchise once, by its own Id: one with Id 0 or another's Id is left out (it'd otherwise
        // run its own auction under the same Id).
        var usable = new List<FranchiseDef>();
        foreach (var f in franchises)
        {
            if (f == null) continue;
            if (f.id == 0 || byId.ContainsKey(f.id))
                Debug.LogError($"[FranchiseManager] Franchise '{f.name}' is left out: it needs its own Id (not 0, not " +
                               $"{f.id}, which '{(byId.TryGetValue(f.id, out var other) ? other.name : "")}' has).", f);
            else { byId[f.id] = f; usable.Add(f); }
        }
        franchises = usable;
    }

    public override void OnNetworkSpawn()
    {
        states.OnListChanged += OnStatesChanged;
        if (IsServer)
        {
            double now = NetworkManager.ServerTime.Time;
            int n = 0;
            foreach (var f in franchises)
            {
                if (f == null || !byId.ContainsKey(f.id)) continue;
                // Not bidding yet: the first auction starts at "held until" minus its length.
                double start = now + firstAuctionAfter + betweenFirstAuctions * n++;
                states.Add(new State
                {
                    franchiseId = f.id, holder = Nobody, heldUntil = start + f.auctionSeconds,
                    topTeam = Nobody, banned = Nobody,
                });
            }
        }
        Snapshot();
    }

    public override void OnNetworkDespawn() => states.OnListChanged -= OnStatesChanged;

    public override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        base.OnDestroy();
    }

    /* ========================= QUESTIONS ========================= */

    public bool TryGetState(int franchiseId, out State s)
    {
        if (states != null)
            foreach (var st in states.Each()) if (st.franchiseId == franchiseId) { s = st; return true; }
        s = default;
        return false;
    }

    public bool TryGetDef(int id, out FranchiseDef def) => byId.TryGetValue(id, out def);

    public double Now => IsSpawned ? NetworkManager.ServerTime.Time : 0;

    /// <summary>
    /// A franchise this item belongs to, if the team holds none of them (null: it can be ordered). Holding any
    /// one franchise that covers the item (one of its categories matches) is enough.
    /// </summary>
    public FranchiseDef MissingFor(ulong team, ItemDef item)
    {
        if (item == null) return null;
        FranchiseDef first = null;
        foreach (var f in franchises)
        {
            if (f == null || !f.Covers(item)) continue;
            if (TryGetState(f.id, out var s) && s.holder == team) return null; // theirs: unlocked
            first ??= f;
        }
        return first;
    }

    /// <summary>Does the team hold a franchise covering this item?</summary>
    public static bool HoldsFranchiseFor(ulong team, ItemDef item)
    {
        var fm = Instance;
        if (fm == null || !fm.IsSpawned || item == null) return false;
        foreach (var f in fm.franchises)
            if (f != null && f.Covers(item) && fm.TryGetState(f.id, out var s) && s.holder == team) return true;
        return false;
    }

    /// <summary>Is this color one of the colors of a franchise the team holds (any item may come in it then)?</summary>
    public static bool TeamHasFranchiseColor(ulong team, byte colorId)
    {
        var fm = Instance;
        if (fm == null || !fm.IsSpawned || colorId == 0) return false;
        foreach (var f in fm.franchises)
        {
            if (f == null || f.colors == null || !fm.TryGetState(f.id, out var s) || s.holder != team) continue;
            foreach (var n in f.colors)
                if (!string.IsNullOrWhiteSpace(n) && PaintPalette.TryGetId(n, out byte id) && id == colorId) return true;
        }
        return false;
    }

    /// <summary>Can this team order this item, franchise-wise?</summary>
    public static bool CanOrder(ulong team, ItemDef item, out FranchiseDef missing)
    {
        missing = Instance != null && Instance.IsSpawned ? Instance.MissingFor(team, item) : null;
        return missing == null;
    }

    /// <summary>
    /// Does a franchise this team holds unlock this item past its categories' levels and licenses (the
    /// franchise's Unlocks Its Items)?
    /// </summary>
    public static bool Unlocks(ulong team, ItemDef item)
    {
        var fm = Instance;
        if (fm == null || !fm.IsSpawned || item == null) return false;
        foreach (var f in fm.franchises)
            if (f != null && f.unlocksItsItems && f.Covers(item) && fm.TryGetState(f.id, out var s) && s.holder == team) return true;
        return false;
    }

    /// <summary>
    /// What this team still needs for the franchise's Needs Categories ("Bags (level 5)", "the Bags
    /// license"), or null when it has them all.
    /// </summary>
    public static string MissingNeeds(ulong team, FranchiseDef f)
    {
        if (f == null || f.needsCategories == null) return null;
        var missing = new List<string>();
        int level = ProgressionManager.LevelOf(team);
        var lm = LicenseManager.Instance;
        foreach (var raw in f.needsCategories)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string cat = raw.Trim();
            int unlock = ProgressionManager.CategoryLevel(cat);
            if (unlock > level) missing.Add($"{cat} (level {unlock})");
            if (lm == null || !lm.IsSpawned) continue;
            foreach (var l in lm.Licenses)
            {
                if (l == null || lm.Holds(team, l.id)) continue;
                foreach (var c in l.AllCategories)
                    if (string.Equals(c.Trim(), cat, StringComparison.OrdinalIgnoreCase)) { missing.Add($"the {l.displayName} license"); break; }
            }
        }
        return missing.Count == 0 ? null : string.Join(", ", missing);
    }

    /// <summary>Is this item a franchise's (whoever holds it)?</summary>
    /// <summary>The first franchise covering this item (null if none).</summary>
    public static FranchiseDef FranchiseOf(ItemDef item)
    {
        if (Instance == null || item == null) return null;
        foreach (var f in Instance.franchises) if (f != null && f.Covers(item)) return f;
        return null;
    }

    public static bool IsFranchiseItem(ItemDef item)
    {
        if (Instance == null || item == null) return false;
        foreach (var f in Instance.franchises) if (f != null && f.Covers(item)) return true;
        return false;
    }

    /// <summary>The lowest bid that would be accepted now.</summary>
    public int MinimumBid(FranchiseDef f, State s) => s.topTeam == Nobody ? f.startingBid : s.topBid + f.minRaise;

    public bool CanBid(ulong team, FranchiseDef f, int amount, out string reason)
    {
        reason = null;
        if (f == null || !TryGetState(f.id, out var s)) reason = "Unknown franchise";
        else if (!s.bidding) reason = "Bidding isn't open";
        else if (s.topTeam == team) reason = "You have the top bid";
        else if (s.banned == team) reason = "You gave this one up";
        else if (f.minLevel > ProgressionManager.LevelOf(team)) reason = $"Needs level {f.minLevel}";
        else if (MissingNeeds(team, f) is string needs) reason = $"Needs {needs}";
        else if (amount < MinimumBid(f, s)) reason = $"Bid at least ${MinimumBid(f, s):N0}";
        else if (EconomyManager.Instance != null && EconomyManager.Instance.GetTeamMoney(team) < amount) reason = "Not enough money";
        return reason == null;
    }

    /// <summary>"Your team", or the name of one of the team's stores.</summary>
    public static string TeamLabel(ulong team)
    {
        if (team == Nobody) return "nobody";
        var nm = NetworkManager.Singleton;
        if (nm != null && MallManager.GetTeamOf(nm.LocalClientId) == team) return "your team";
        if (MallManager.Instance != null)
            foreach (var p in MallManager.Instance.Plots)
                if (p != null && p.HasOwner && p.OwnerTeamId == team) return p.DisplayName;
        return "another team";
    }

    /* ========================= HOST: AUCTIONS ========================= */

    private float nextCheck;

    private void Update()
    {
        if (!IsServer || !IsSpawned || Time.unscaledTime < nextCheck) return;
        nextCheck = Time.unscaledTime + 0.5f;
        double now = NetworkManager.ServerTime.Time;

        for (int i = 0; i < states.Count; i++)
        {
            var s = states[i];
            if (!byId.TryGetValue(s.franchiseId, out var f)) continue;

            // Bidding opens for the next hold during the last Auction Seconds of this one.
            if (!s.bidding && now >= s.heldUntil - f.auctionSeconds)
            {
                s.bidding = true;
                s.auctionEnds = Math.Max(s.heldUntil, now + 10.0);
                s.topTeam = Nobody;
                s.topBid = 0;
                states[i] = s;
                continue;
            }

            if (s.bidding && now >= s.auctionEnds)
            {
                s.bidding = false;
                if (s.topTeam != Nobody)
                {
                    // The money was taken when the bid was made.
                    s.holder = s.topTeam;
                    s.heldUntil = now + f.holdSeconds;
                }
                else
                {
                    // No bids: nobody holds it and bidding starts over.
                    s.holder = Nobody;
                    s.heldUntil = now + f.auctionSeconds;
                }
                s.topTeam = Nobody;
                s.topBid = 0;
                s.banned = Nobody; // sat out one auction
                states[i] = s;
            }
        }
    }

    public void RequestBid(int franchiseId, int amount) => BidRpc(franchiseId, amount);

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void BidRpc(int franchiseId, int amount, RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        string result = "Unknown franchise";
        for (int i = 0; i < states.Count; i++)
        {
            var s = states[i];
            if (s.franchiseId != franchiseId || !byId.TryGetValue(franchiseId, out var f)) continue;
            if (!CanBid(team, f, amount, out result)) break;
            var eco = EconomyManager.Instance;
            if (eco != null && !eco.ServerTrySpend(team, amount)) { result = "Not enough money"; break; }

            // The bid it beat gets its money back.
            if (s.topTeam != Nobody && eco != null) eco.ServerAddMoney(s.topTeam, s.topBid);
            s.topTeam = team;
            s.topBid = amount;
            double now = NetworkManager.ServerTime.Time;
            if (s.auctionEnds - now < extendWindow) s.auctionEnds = now + extendWindow;
            states[i] = s;
            result = "";
            break;
        }
        ResultRpc(result ?? "", RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    /// <summary>Give up a franchise your team holds: bidding opens now, and your team sits that auction out.</summary>
    public void RequestGiveUp(int franchiseId) => GiveUpRpc(franchiseId);

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void GiveUpRpc(int franchiseId, RpcParams rpcParams = default)
    {
        ulong sender = rpcParams.Receive.SenderClientId;
        ulong team = MallManager.GetTeamOf(sender);
        string result = "Not yours";
        double now = NetworkManager.ServerTime.Time;
        for (int i = 0; i < states.Count; i++)
        {
            var s = states[i];
            if (s.franchiseId != franchiseId || s.holder != team || !byId.TryGetValue(franchiseId, out var f)) continue;
            s.holder = Nobody;
            s.banned = team;
            // Its own top bid for the next hold (if bidding is already open) is refunded.
            if (s.topTeam == team)
            {
                if (EconomyManager.Instance != null) EconomyManager.Instance.ServerAddMoney(team, s.topBid);
                s.topTeam = Nobody;
                s.topBid = 0;
            }
            if (!s.bidding) s.heldUntil = now + f.auctionSeconds; // bidding opens on the next check
            states[i] = s;
            result = "";
            break;
        }
        ResultRpc(result, RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void ResultRpc(string result, RpcParams rpcParams) => ResultReceived?.Invoke(result);

    /// <summary>Host: a team is gone (reset): its top bids are refunded, its franchises freed.</summary>
    public void ServerForgetTeam(ulong team)
    {
        if (!IsServer) return;
        double now = NetworkManager.ServerTime.Time;
        for (int i = 0; i < states.Count; i++)
        {
            var s = states[i];
            bool changed = false;
            if (s.topTeam == team)
            {
                if (EconomyManager.Instance != null) EconomyManager.Instance.ServerAddMoney(team, s.topBid);
                s.topTeam = Nobody;
                s.topBid = 0;
                changed = true;
            }
            if (s.holder == team && byId.TryGetValue(s.franchiseId, out var f))
            {
                s.holder = Nobody;
                if (!s.bidding) s.heldUntil = Math.Min(s.heldUntil, now + f.auctionSeconds); // up for bids now
                changed = true;
            }
            if (changed) states[i] = s;
        }
    }

    /* ========================= NOTIFICATIONS (LOCAL) ========================= */

    private readonly Dictionary<int, State> before = new();

    private void OnStatesChanged(NetworkListEvent<State> e)
    {
        if (NetworkManager != null && e.Type == NetworkListEvent<State>.EventType.Value && byId.TryGetValue(e.Value.franchiseId, out var f) &&
            before.TryGetValue(e.Value.franchiseId, out var was))
        {
            ulong me = MallManager.GetTeamOf(NetworkManager.LocalClientId);
            var now = e.Value;
            if (!was.bidding && now.bidding)
                Notifications.Post($"Franchise auction open: {f.displayName} ({Mathf.CeilToInt(f.auctionSeconds / 60f)} min)");
            if (was.topTeam == me && now.topTeam != me && now.bidding)
                Notifications.Post($"Outbid on {f.displayName}: ${now.topBid:N0}", "", true);
            if (now.holder == me && was.holder != me)
                Notifications.Post($"Franchise won: {f.displayName}");
            else if (was.holder == me && now.holder != me)
                Notifications.Post(now.banned == me ? $"Franchise given up: {f.displayName}" : $"Franchise lost: {f.displayName}");
        }
        Snapshot();
        Changed?.Invoke();
    }

    private void Snapshot()
    {
        before.Clear();
        foreach (var s in states.Each()) before[s.franchiseId] = s;
    }
}
