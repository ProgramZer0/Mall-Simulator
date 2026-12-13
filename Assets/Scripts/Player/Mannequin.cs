using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

/// <summary>
/// A mannequin that wears clothing from the store: hold a shirt (one off a shelf, or a box of them) and F puts
/// one on it; F with empty hands takes the outer thing back off (hat, then top, bottoms, shoes) into your hands.
///
/// Setup: on the mannequin's prefab (next to its NetworkObject). Its model has the same clothing meshes as the
/// player bodies, with the same names (PlayerBody → Pieces), all off; the worn ones are turned on and tinted
/// in the color they were bought in. Only the store's team can dress it (unless Only Store Team is off).
/// With nothing to do (empty hands, nothing on it) F still picks it up as usual.
///
/// Poses: P (PlayerInteractInput's Pose Key) while looking at it goes to the next of its Poses (a frame of an
/// animation clip each), synced. A player model works as the mannequin: its Animator (with the avatar, no
/// controller needed) is used to pose it with humanoid clips; without one, generic clips are sampled.
/// Skin: with a BodySkin on the model (like the player's), the body parts under what it's wearing are hidden.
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

    [Serializable]
    public struct Pose
    {
        [Tooltip("Any animation clip (the player's idle, a walk...).")]
        public AnimationClip clip;
        [Tooltip("Which moment of it, in seconds (0: the first frame).")]
        [Min(0f)] public float time;
    }

    [Tooltip("The poses P cycles through (the first is how it starts). Empty: it stays as modeled.")]
    [SerializeField] private Pose[] poses = new Pose[0];

    private readonly NetworkVariable<byte> pose = new(0, NetworkVariableReadPermission.Everyone,
                                                      NetworkVariableWritePermission.Server);

    /// <summary>What it's wearing and its pose, kept when it's moved in edit mode (a new one is spawned there).</summary>
    public struct Saved
    {
        public Dress dress;
        public byte pose;
        public bool set;
    }

    /// <summary>Host: what it's wearing and its pose now.</summary>
    public Saved ServerSave() => new() { dress = dress.Value, pose = pose.Value, set = true };

    /// <summary>Host: dress and pose it as saved (before or after it's spawned).</summary>
    public void ServerRestore(Saved s)
    {
        if (!s.set) return;
        dress.Value = s.dress;
        pose.Value = s.pose;
    }

    /// <summary>Can this player change its pose (it has more than one, and it's their store's)?</summary>
    public bool CanPose(ulong clientId) => IsSpawned && poses != null && poses.Length > 1 && CanUse(clientId);

    /// <summary>Go to the next pose (sent to the host).</summary>
    public void NextPose() => NextPoseRpc();

    [Rpc(SendTo.Server)]
    private void NextPoseRpc(RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        if (!CanPose(sender) || NetworkManager == null || !NetworkManager.ConnectedClients.TryGetValue(sender, out var client)) return;
        var player = client.PlayerObject;
        if (player == null || Vector3.Distance(player.transform.position, transform.position) > reach + 1f) return;
        pose.Value = (byte)((pose.Value + 1) % poses.Length);
    }

    // Its pose: the clip's frame, through its Animator (humanoid clips) or sampled straight onto the model.
    private void ApplyPose()
    {
        if (poses == null || poses.Length == 0) return;
        var pz = poses[Mathf.Clamp(IsSpawned ? pose.Value : 0, 0, poses.Length - 1)];
        if (pz.clip == null) return;
        var root = model != null ? model : transform;
        var animator = root.GetComponentInChildren<Animator>(true);
        if (animator != null && animator.avatar != null)
        {
            animator.runtimeAnimatorController = null; // (nothing playing over the pose)
            animator.enabled = true;                    // (a disabled Animator isn't written to)
            var graph = PlayableGraph.Create("Mannequin Pose");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output = AnimationPlayableOutput.Create(graph, "Pose", animator);
            var clip = AnimationClipPlayable.Create(graph, pz.clip);
            clip.SetApplyFootIK(false);
            clip.SetTime(pz.time);
            output.SetSourcePlayable(clip);
            graph.Evaluate(0f);
            graph.Destroy(); // the bones keep the pose
            animator.enabled = false;
        }
        else pz.clip.SampleAnimation(root.gameObject, pz.time);
    }

    private static readonly PlayerBody.Slot[] TakeOffOrder =
        { PlayerBody.Slot.Hat, PlayerBody.Slot.Top, PlayerBody.Slot.Bottom, PlayerBody.Slot.Shoes };

    private readonly NetworkVariable<Dress> dress = new(default, NetworkVariableReadPermission.Everyone,
                                                        NetworkVariableWritePermission.Server);

    public Dress Wearing => dress.Value;

    public override void OnNetworkSpawn()
    {
        pose.OnValueChanged += (_, _) => ApplyPose();
        ApplyPose();
        dress.OnValueChanged += (_, _) => Show();
        ClothingDesigns.Added += Show; // a design it's wearing may have only just arrived
        Show();
    }

    public override void OnNetworkDespawn() => ClothingDesigns.Added -= Show;

    private void Start()
    {
        // (A preview / edit-mode copy that's never spawned: everything off, the first pose.)
        if (!IsSpawned) ApplyPose();
        Show();
    }

    // Spawned before any player (no clothing list yet): try again until there is one.
    private void Update()
    {
        if (!shownOnce) Show();
    }

    private bool shownOnce, warnedNoSkin;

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
            string no = WhyNot(d, piece);
            return no ?? (d.ItemIn(slot) != 0 ? $"The mannequin already has {SlotName(slot)} on (take it off with empty hands)"
                                              : "F: Put it on the mannequin");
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
            if (piece < 0 || WhyNot(d, piece) != null) return;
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

    // Why a piece can't go on (null: it can): not modeled on its body, or a dress in the way (or in the way of one).
    private string WhyNot(Dress d, int piece)
    {
        var clothes = PlayerBody.Clothes;
        var root = model != null ? model : transform;
        if (!PlayerBody.Fits(root.gameObject, clothes, piece)) return "That doesn't fit this mannequin's body";
        var slot = clothes[piece].slot;
        foreach (PlayerBody.Slot other in Enum.GetValues(typeof(PlayerBody.Slot)))
        {
            if (other == slot) continue;
            int item = d.ItemIn(other);
            int worn = item != 0 ? PlayerBody.ClothingPieceFor(item) : -1;
            if (worn >= 0 && clothes[worn].Takes(slot)) return $"Take the {ItemName(item)} off the mannequin first";
            if (item != 0 && clothes[piece].Takes(other)) return $"Take the {ItemName(item)} off the mannequin first";
        }
        return null;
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
        var all = root.GetComponentsInChildren<Renderer>(true);
        var worn = new List<Renderer>();
        var inside = new HashSet<Renderer>();
        foreach (var r in all)
        {
            int piece = PlayerBody.PieceOfRenderer(clothes, r, root, out var role);
            if (piece < 0) continue;
            var slot = clothes[piece].slot;
            int item = d.ItemIn(slot);
            bool on = item != 0 && PlayerBody.ClothingPieceFor(item) == piece;
            r.gameObject.SetActive(on);
            if (on)
            {
                PlayerBody.Dress(r, clothes[piece], role, ClothingDesigns.DyeOf(item, d.PaintIn(slot)), PlayerBody.WornItemId(item));
                worn.Add(r);
                if (clothes[piece].coversInside) inside.Add(r);
            }
        }
        float hideBelow = PlayerBody.HemOf(worn, clothes, root);
        // Its skin under what it's wearing hidden (BodySkin: added if it has none, finding the parts by mesh name,
        // like the player's body does).
        var bodySkin = root.GetComponentInChildren<BodySkin>(true);
        if (bodySkin == null) bodySkin = root.gameObject.AddComponent<BodySkin>();
        if (!bodySkin.IsSplit || PlayerBody.HasWholeBody(all))
        {
            // One skin mesh (Body, Head, like the player's): what's under the clothing worked out from the meshes.
            bool anySkin = false;
            foreach (var r in all)
                if (PlayerBody.PieceOfRenderer(clothes, r, root, out _) < 0 && PlayerBody.IsSkinName(r.gameObject.name))
                { SkinCover.Apply(r, root, worn, hideBelow, inside); anySkin = true; }
            if (!anySkin && !warnedNoSkin)
            {
                warnedNoSkin = true;
                Debug.LogWarning($"[Mannequin] '{name}': no skin found on its model (a mesh called Body or Head, or BodySkin " +
                                 "parts), so skin can't hide under clothes.", this);
            }
            return;
        }
        if (bodySkin.HasParts)
        {
            BodyPart covered = BodyPart.None;
            foreach (PlayerBody.Slot slot in Enum.GetValues(typeof(PlayerBody.Slot)))
            {
                int item = d.ItemIn(slot);
                int piece = item != 0 ? PlayerBody.ClothingPieceFor(item) : -1;
                if (piece >= 0 && piece < clothes.Count) covered |= clothes[piece].covers;
            }
            bodySkin.Show(covered);
        }
    }
}
