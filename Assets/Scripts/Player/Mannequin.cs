using System;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// A mannequin that wears clothing from the store: hold a shirt (one off a shelf, or a box of them) and F puts
/// one on it; F with empty hands takes the outer thing back off (hat, then top, bottoms, shoes) into your hands.
///
/// Setup: on the mannequin's prefab (next to its NetworkObject). Its model has the same clothing meshes as the
/// player bodies, with the same names (PlayerBody → Pieces), all off; the worn ones are turned on and tinted
/// in the color they were bought in. Only the store's team can dress it (unless Only Store Team is off).
/// With nothing to do (empty hands, nothing on it) F still picks it up as usual.
/// </summary>
public class Mannequin : NetworkBehaviour, IPlayerUsable
{
    [Serializable]
    public struct Dress : INetworkSerializable, IEquatable<Dress>
    {
        public int top, bottom, shoes, hat;                   // item ids (0 = nothing)
        public uint topPaint, bottomPaint, shoesPaint, hatPaint;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref top); s.SerializeValue(ref bottom); s.SerializeValue(ref shoes); s.SerializeValue(ref hat);
            s.SerializeValue(ref topPaint); s.SerializeValue(ref bottomPaint); s.SerializeValue(ref shoesPaint); s.SerializeValue(ref hatPaint);
        }

        public bool Equals(Dress o) => top == o.top && bottom == o.bottom && shoes == o.shoes && hat == o.hat &&
                                       topPaint == o.topPaint && bottomPaint == o.bottomPaint &&
                                       shoesPaint == o.shoesPaint && hatPaint == o.hatPaint;

        public int ItemIn(PlayerBody.Slot s) => s switch
        { PlayerBody.Slot.Top => top, PlayerBody.Slot.Bottom => bottom, PlayerBody.Slot.Shoes => shoes, _ => hat };

        public uint PaintIn(PlayerBody.Slot s) => s switch
        { PlayerBody.Slot.Top => topPaint, PlayerBody.Slot.Bottom => bottomPaint, PlayerBody.Slot.Shoes => shoesPaint, _ => hatPaint };

        public void Set(PlayerBody.Slot s, int item, uint paint)
        {
            switch (s)
            {
                case PlayerBody.Slot.Top: top = item; topPaint = paint; break;
                case PlayerBody.Slot.Bottom: bottom = item; bottomPaint = paint; break;
                case PlayerBody.Slot.Shoes: shoes = item; shoesPaint = paint; break;
                default: hat = item; hatPaint = paint; break;
            }
        }
    }

    [Tooltip("The model with the clothing meshes. Empty: this object.")]
    [SerializeField] private Transform model;
    [Tooltip("Only the team that owns the store it's in can dress it.")]
    [SerializeField] private bool onlyStoreTeam = true;
    [Tooltip("How close the player must be (meters).")]
    [SerializeField] private float reach = 3f;

    private static readonly PlayerBody.Slot[] TakeOffOrder =
        { PlayerBody.Slot.Hat, PlayerBody.Slot.Top, PlayerBody.Slot.Bottom, PlayerBody.Slot.Shoes };

    private readonly NetworkVariable<Dress> dress = new(default, NetworkVariableReadPermission.Everyone,
                                                        NetworkVariableWritePermission.Server);

    public Dress Wearing => dress.Value;

    public override void OnNetworkSpawn()
    {
        dress.OnValueChanged += (_, _) => Show();
        Show();
    }

    private void Start() => Show(); // (a preview / edit-mode copy that's never spawned: everything off)

    // Spawned before any player (no clothing list yet): try again until there is one.
    private void Update()
    {
        if (!shownOnce) Show();
    }

    private bool shownOnce;

    /* ---------- F ---------- */

    public string Prompt(ulong clientId)
    {
        if (!IsSpawned || !CanUse(clientId)) return null;
        var inv = LocalInventory();
        if (inv == null) return null;
        var d = dress.Value;
        int held = inv.HeldItemId.Value;
        if (held != 0)
        {
            int piece = PlayerBody.ClothingPieceFor(held);
            if (piece < 0) return null;
            var slot = PlayerBody.Clothes[piece].slot;
            return d.ItemIn(slot) != 0 ? $"The mannequin already has {SlotName(slot)} on (take it off with empty hands)"
                                       : "F: Put it on the mannequin";
        }
        foreach (var slot in TakeOffOrder)
            if (d.ItemIn(slot) != 0) return $"F: Take the {ItemName(d.ItemIn(slot))} off the mannequin";
        return null; // nothing on it: F picks it up as usual
    }

    public void Use(ulong clientId) => UseRpc();

    [Rpc(SendTo.Server)]
    private void UseRpc(RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        if (!CanUse(sender) || NetworkManager == null || !NetworkManager.ConnectedClients.TryGetValue(sender, out var client)) return;
        var player = client.PlayerObject;
        if (player == null || Vector3.Distance(player.transform.position, transform.position) > reach + 1f) return;
        var inv = player.GetComponentInChildren<PlayerInventoryNet>();
        if (inv == null) return;

        var d = dress.Value;
        int held = inv.HeldItemId.Value;
        if (held != 0)
        {
            // Put one on.
            int piece = PlayerBody.ClothingPieceFor(held);
            if (piece < 0) return;
            var slot = PlayerBody.Clothes[piece].slot;
            if (d.ItemIn(slot) != 0) return;
            int id = inv.ServerTakeOneHeld(out uint paint);
            if (id == 0) return;
            d.Set(slot, id, paint);
            dress.Value = d;
            return;
        }

        // Empty hands: take the outer thing off, into them.
        foreach (var slot in TakeOffOrder)
        {
            int id = d.ItemIn(slot);
            if (id == 0) continue;
            bool whole = StockContainer.GetUnitsPerCrate(id) == 0;
            if (!inv.ServerTryTake(id, 1, whole, d.PaintIn(slot))) return;
            d.Set(slot, 0, 0);
            dress.Value = d;
            return;
        }
    }

    private bool CanUse(ulong clientId)
    {
        if (!onlyStoreTeam) return true;
        var mall = MallManager.Instance;
        var plot = mall != null ? mall.GetPlotAt(transform.position) : null;
        return plot != null && plot.IsAuthorized(clientId);
    }

    private static PlayerInventoryNet LocalInventory()
    {
        var nm = NetworkManager.Singleton;
        var player = nm != null && nm.LocalClient != null ? nm.LocalClient.PlayerObject : null;
        return player != null ? player.GetComponentInChildren<PlayerInventoryNet>() : null;
    }

    private static string ItemName(int itemId) =>
        ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? def.displayName : "clothes";

    private static string SlotName(PlayerBody.Slot s) => s switch
    {
        PlayerBody.Slot.Top => "a top",
        PlayerBody.Slot.Bottom => "bottoms",
        PlayerBody.Slot.Shoes => "shoes",
        _ => "a hat",
    };

    /* ---------- showing it ---------- */

    private void Show()
    {
        var clothes = PlayerBody.Clothes;
        if (clothes.Count == 0) return;
        shownOnce = true;
        var d = IsSpawned ? dress.Value : default;
        var root = model != null ? model : transform;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            int piece = IndexOfMesh(clothes, r.gameObject.name);
            if (piece < 0) continue;
            var slot = clothes[piece].slot;
            int item = d.ItemIn(slot);
            bool on = item != 0 && PlayerBody.ClothingPieceFor(item) == piece;
            r.gameObject.SetActive(on);
            if (on) PaintPalette.Apply(r, -1, PaintSet.Get(d.PaintIn(slot), 0));
        }
    }

    private static int IndexOfMesh(System.Collections.Generic.IReadOnlyList<PlayerBody.Piece> list, string meshName)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].mesh, meshName, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
