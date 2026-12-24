using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Upgrades' part of a save: each store's cart tier. Loading swaps the store's carts for that tier's
/// carts (before the items load, which then put each cart back where it was left, with its load).</summary>
public partial class StoreUpgrades
{
    public string SaveKey => "upgrades";
    public int SaveOrder => 40; // after the stores, before the items and carts are placed

    [Serializable]
    private class SavedUpgrades
    {
        public List<SavedPlotUpgrades> plots = new();
    }

    [Serializable] private struct SavedPlotUpgrades { public int plot, cartTier; }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new SavedUpgrades();
        foreach (var u in upgrades) if (u.cartTier > 0) s.plots.Add(new SavedPlotUpgrades { plot = u.plotId, cartTier = u.cartTier });
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedUpgrades>(json);
        if (s == null || MallManager.Instance == null) return;
        foreach (var p in s.plots)
        {
            if (!MallManager.Instance.TryGetPlot(p.plot, out var plot)) continue;
            int tier = Mathf.Clamp(p.cartTier, 0, cartTiers.Count);
            if (tier <= GetCartTier(p.plot)) continue;
            var cart = cartTiers[tier - 1];
            if (cart != null && cart.prefab != null) ServerReplaceCarts(plot, cart.prefab);
            SetCartTier(p.plot, tier);
        }
    }
}
