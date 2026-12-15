using Unity.Netcode;
using UnityEngine;

/// <summary>
/// A Design Station: a store item (a desk, a mirror...) where players paint their own clothing designs. F opens
/// the full-screen designer (DesignStationScreen): the clothing in 3D to paint on, beside the Clothing Maker's
/// steps (type, quality, background, colors, name, price, crates) to order it.
///
/// Setup: put it on the station item's prefab, next to its NetworkObject and ItemPickupNet. Move it around in
/// edit mode (F here opens the designer, not picking it up). Needs a ClothingDesigns in the scene; works from
/// its Unlock Level (20), in your own store.
/// </summary>
public class DesignStation : MonoBehaviour, IPlayerUsable
{
    [Tooltip("Only the team that owns the store it's in can use it.")]
    [SerializeField] private bool onlyStoreTeam = true;

    public string Prompt(ulong clientId)
    {
        var cd = ClothingDesigns.Instance;
        if (cd == null || !ClothingDesigns.MakerOn || !CanUse(clientId)) return null;
        ulong team = MallManager.GetTeamOf(clientId);
        if (ProgressionManager.LevelOf(team) < cd.UnlockLevel) return $"Design Station (unlocks at level {cd.UnlockLevel})";
        return "F: Design clothing";
    }

    public void Use(ulong clientId)
    {
        var cd = ClothingDesigns.Instance;
        if (cd == null || !ClothingDesigns.MakerOn || !CanUse(clientId) || ProgressionManager.LevelOf(MallManager.GetTeamOf(clientId)) < cd.UnlockLevel) return;
        DesignStationScreen.Open();
    }

    private bool CanUse(ulong clientId)
    {
        if (!onlyStoreTeam) return true;
        var mall = MallManager.Instance;
        var plot = mall != null ? mall.GetPlotAt(transform.position) : null;
        return plot != null && plot.IsAuthorized(clientId);
    }
}
