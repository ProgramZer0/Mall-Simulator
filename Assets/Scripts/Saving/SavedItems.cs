using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Items in saves, across game updates. Every item id read back from a save goes through here (Map), and every
/// saved thing keeps what it was worth, so a thing whose item has been taken out of the game since is paid back
/// to its team (Refund, then PayRefunds once the save's loaded) instead of just vanishing.
/// </summary>
public static class SavedItems
{
    /// <summary>The id a saved item has in this version of the game: followed through the ItemCatalog's Renamed Items.</summary>
    public static int Map(int savedId) => ItemCatalog.Instance != null ? ItemCatalog.Instance.Renamed(savedId) : savedId;

    /// <summary>The saved item as it is now: false if it's gone from the game.</summary>
    public static bool TryGet(int savedId, out int id, out ItemDef def)
    {
        id = Map(savedId);
        def = null;
        return id != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(id, out def);
    }

    /// <summary>The saved item's id now, or 0 if it's gone from the game.</summary>
    public static int MapOrZero(int savedId) => savedId != 0 && TryGet(savedId, out int id, out _) ? id : 0;

    /// <summary>Is the saved item still in the game?</summary>
    public static bool Exists(int savedId) => TryGet(savedId, out _, out _);

    /* ---------- worth (dollars, what it cost to order) ---------- */

    /// <summary>Dollars to order one (a stock crate: a full crate).</summary>
    public static float PriceOf(int itemId) =>
        itemId != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? Mathf.Max(0, def.price) : 0f;

    /// <summary>One product from a stock crate: the crate's price over how many it holds.</summary>
    public static float PerProduct(int crateId)
    {
        int per = StockContainer.GetUnitsPerCrate(crateId);
        float price = PriceOf(crateId);
        return per > 0 ? price / per : price;
    }

    /// <summary>A thing as it is: an item, or a part-used crate (its share of the crate's price).</summary>
    public static float Worth(int itemId, int units)
    {
        int per = StockContainer.GetUnitsPerCrate(itemId);
        float price = PriceOf(itemId);
        return per > 0 && units > 0 ? price * units / per : price;
    }

    /// <summary>The team that owns the store at this spot (StorePlot.NoOwner: none).</summary>
    public static ulong TeamAt(Vector3 position)
    {
        var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotAt(position + Vector3.up * 0.1f) : null;
        return plot != null && plot.HasOwner ? plot.OwnerTeamId : StorePlot.NoOwner;
    }

    /* ---------- refunds ---------- */

    private static readonly Dictionary<ulong, (float dollars, int things)> refunds = new();
    private static int unclaimed;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        refunds.Clear();
        unclaimed = 0;
    }

    /// <summary>A saved thing whose item is gone from the game: its worth goes back to this team (once the save's in).</summary>
    public static void Refund(ulong team, float dollars, int things = 1)
    {
        if (things <= 0) return;
        if (team == StorePlot.NoOwner || dollars <= 0f) { unclaimed += things; return; }
        refunds.TryGetValue(team, out var had);
        refunds[team] = (had.dollars + dollars, had.things + things);
    }

    /// <summary>Pay the refunds noted so far, and tell each team (its players here now).</summary>
    public static void PayRefunds()
    {
        foreach (var kv in refunds)
        {
            int dollars = Mathf.Max(1, Mathf.RoundToInt(kv.Value.dollars));
            if (EconomyManager.Instance != null) EconomyManager.Instance.ServerAddMoney(kv.Key, dollars);
            string what = kv.Value.things == 1 ? "1 thing" : $"{kv.Value.things} things";
            Debug.Log($"[Saves] Team {kv.Key}: {what} no longer in the game, refunded ${dollars:N0}.");
            if (NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyTeamText(kv.Key, "Refunded", $"{what} no longer in the game: refunded ${dollars:N0}.");
        }
        if (unclaimed > 0) Debug.Log($"[Saves] {unclaimed} thing(s) no longer in the game weren't in anyone's store (nothing to refund).");
        refunds.Clear();
        unclaimed = 0;
    }
}
