using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// The player's look: which body (Male / Female, each its own model with its own Animator and walks), skin tone,
/// and what they're wearing. Put it on the player prefab, with both body models under it (one active).
///
/// Clothes are meshes already on each body (skinned to its armature, like the customers'): each Piece names one,
/// and the body shows the piece worn in each slot and hides the rest. Both bodies use the same mesh names.
/// A player starts owning the Starts Owned pieces (wearing the first of each slot); the rest they get by wearing
/// what they buy (hold it, Q: Wear), and switch between what they own at WardrobeButtons (a lobby mirror). Skin tone and body are set in the phone's Settings (Look).
///
/// Skin is split into parts (BodySkin on each body): whatever a worn piece Covers is hidden under it.
///
/// Synced: one small struct, written by the owner; every machine shows it.
/// </summary>
public class PlayerBody : NetworkBehaviour
{
    public enum Slot { Top, Bottom, Shoes, Hat }

    [Serializable]
    public class Body
    {
        public string name = "Male";
        [Tooltip("The body model (its Animator, meshes and armature), a child of the player.")]
        public GameObject model;
    }

    [Serializable]
    public class Piece
    {
        [Tooltip("The mesh's name on the bodies (e.g. T-Shirt). Not case sensitive.")]
        public string mesh;
        public Slot slot = Slot.Top;
        [Tooltip("Store items in any of these categories are this piece when worn (e.g. T-Shirts).")]
        public string[] categories = new string[0];
        [Tooltip("Every player has it from the start.")]
        public bool startsOwned;
        [Tooltip("The body's skin it covers, hidden while it's worn (so skin doesn't poke through). Tank top: Lower " +
                 "Torso; T-shirt: both torsos; long sleeve: both torsos and arms (not hands); shorts: Hips + Upper Legs; " +
                 "pants: Hips + both legs; shoes: Feet.")]
        public BodyPart covers;
        [Tooltip("How often customers wear it, against the other pieces for the same slot on their look (0: never).")]
        [Min(0f)] public float customerWeight = 1f;

        [Header("Trim and extra parts")]
        [Tooltip("Its trim meshes (collar, cuffs, stripes...): colored from its main color (see Trim). Empty: a mesh " +
                 "named like the main one plus \"Trim\" (ShirtTrim, Pants Trim...; not case sensitive).")]
        public string[] trimMeshes = new string[0];
        [Tooltip("Other meshes that go with it but keep their own material (metal buttons, a zipper, shoe soles). " +
                 "Empty: one named like the main one plus Metal, Sole or Buttons.")]
        public string[] extraMeshes = new string[0];
        [Tooltip("The trim's color: a shade of the main color (Trim Shade), near black, near white, or its own " +
                 "material's color.")]
        public TrimStyle trim = TrimStyle.Shade;
        [Tooltip("(Shade.) How much darker (-) or lighter (+) than the main color.")]
        [Range(-1f, 1f)] public float trimShade = -0.25f;
    }

    public enum TrimStyle { Shade, NearBlack, NearWhite, OwnColor }

    /// <summary>What a mesh is to its piece of clothing.</summary>
    public enum MeshRole { Main, Trim, Extra }

    /// <summary>Which piece a mesh belongs to (its main mesh, trim or an extra part), or -1.</summary>
    public static int PieceOfMesh(IReadOnlyList<Piece> list, string meshName, out MeshRole role)
    {
        role = MeshRole.Main;
        if (list == null || string.IsNullOrEmpty(meshName)) return -1;
        string n = Squash(meshName);
        for (int i = 0; i < list.Count; i++)
            if (list[i] != null && Squash(list[i].mesh) == n) return i;
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            if (p == null || string.IsNullOrEmpty(p.mesh)) continue;
            string main = Squash(p.mesh);
            if (p.trimMeshes != null && p.trimMeshes.Length > 0)
            { if (Array.Exists(p.trimMeshes, t => Squash(t) == n)) { role = MeshRole.Trim; return i; } }
            else if (n == main + "trim") { role = MeshRole.Trim; return i; }
            if (p.extraMeshes != null && p.extraMeshes.Length > 0)
            { if (Array.Exists(p.extraMeshes, t => Squash(t) == n)) { role = MeshRole.Extra; return i; } }
            else if (n == main + "metal" || n == main + "sole" || n == main + "buttons") { role = MeshRole.Extra; return i; }
        }
        return -1;
    }

    private static string Squash(string s) =>
        string.IsNullOrEmpty(s) ? "" : s.ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "").Replace(".", "");

    /// <summary>A piece's trim color from its main color.</summary>
    public static Color TrimColor(Piece p, Color main)
    {
        switch (p.trim)
        {
            case TrimStyle.NearBlack: return Color.Lerp(main, Color.black, 0.85f);
            case TrimStyle.NearWhite: return Color.Lerp(main, Color.white, 0.85f);
            default:
                Color.RGBToHSV(main, out float h, out float s, out float v);
                if (p.trimShade < 0f) v *= 1f + p.trimShade;                  // darker
                else { v = Mathf.Lerp(v, 1f, p.trimShade); s *= 1f - p.trimShade * 0.5f; } // lighter
                return Color.HSVToRGB(h, s, Mathf.Clamp01(v));
        }
    }

    /// <summary>
    /// Color one of a piece's meshes: the main one the paint, trim from it, extras left alone. A Clothing Maker
    /// design (a color from ClothingDesigns.DyeBase up) gets its color, texture and trim.
    /// </summary>
    public static void Dress(Renderer r, Piece p, MeshRole role, ushort dye)
    {
        ClothingDesigns.ClearLook(r); // (nothing left over from what was on before: a design's texture)
        if (dye >= ClothingDesigns.DyeBase)
        {
            if (ClothingDesigns.TryGetDye(dye, out var design)) ClothingDesigns.DressPiece(r, p, role, design);
            return;
        }
        byte paint = (byte)dye;
        if (role == MeshRole.Main) { PaintPalette.Apply(r, -1, paint); return; }
        if (role == MeshRole.Trim && p.trim != TrimStyle.OwnColor && PaintPalette.TryGetColor(paint, out Color c))
        { PaintPalette.ApplyColor(r, -1, TrimColor(p, c), false); return; }
        PaintPalette.Apply(r, -1, 0); // its own material
    }

    [Serializable]
    public struct Look : INetworkSerializable, IEquatable<Look>
    {
        public byte body, skin;          // body: index in Bodies; skin: 0..255 along Skin Tones
        public byte top, bottom, shoes, hat;                      // piece index, 255 = nothing
        // Paint ids (0 = the mesh's own), or from ClothingDesigns.DyeBase up a Clothing Maker design.
        public ushort topColor, bottomColor, shoesColor, hatColor;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref body); s.SerializeValue(ref skin);
            s.SerializeValue(ref top); s.SerializeValue(ref bottom); s.SerializeValue(ref shoes); s.SerializeValue(ref hat);
            s.SerializeValue(ref topColor); s.SerializeValue(ref bottomColor); s.SerializeValue(ref shoesColor); s.SerializeValue(ref hatColor);
        }

        public bool Equals(Look o) => body == o.body && skin == o.skin && top == o.top && bottom == o.bottom && shoes == o.shoes &&
                                      hat == o.hat && topColor == o.topColor && bottomColor == o.bottomColor &&
                                      shoesColor == o.shoesColor && hatColor == o.hatColor;

        public byte PieceIn(Slot s) => s switch { Slot.Top => top, Slot.Bottom => bottom, Slot.Shoes => shoes, _ => hat };
        public ushort ColorIn(Slot s) => s switch { Slot.Top => topColor, Slot.Bottom => bottomColor, Slot.Shoes => shoesColor, _ => hatColor };

        public void Set(Slot s, byte piece, ushort color)
        {
            switch (s)
            {
                case Slot.Top: top = piece; topColor = color; break;
                case Slot.Bottom: bottom = piece; bottomColor = color; break;
                case Slot.Shoes: shoes = piece; shoesColor = color; break;
                default: hat = piece; hatColor = color; break;
            }
        }
    }

    public const byte None = 255;

    [SerializeField] private Body[] bodies = { new() { name = "Male" }, new() { name = "Female" } };
    [Tooltip("The clothing list shared with the customers (and mannequins). Empty: the Pieces below.")]
    [SerializeField] private ClothingSet clothing;
    [SerializeField, FormerlySerializedAs("pieces")] private List<Piece> ownPieces = new();
    private List<Piece> pieces => clothing != null && clothing.garments.Count > 0 ? clothing.garments : ownPieces;
    [Tooltip("Which meshes are skin (by name). Empty: ones called Body, Head or Skin.")]
    [SerializeField] private string[] skinParts = new string[0];
    [SerializeField] private Gradient skinTones = DefaultSkinTones();

    private readonly NetworkVariable<Look> look = new(DefaultLook(), NetworkVariableReadPermission.Everyone,
                                                      NetworkVariableWritePermission.Owner);

    /// <summary>The local player's PlayerBody (null before they've spawned).</summary>
    public static PlayerBody Local { get; private set; }
    public static event Action LocalChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetOnPlay() { Local = null; LocalChanged = null; anyBody = null; }

    public IReadOnlyList<Piece> Pieces => pieces;
    public IReadOnlyList<Body> Bodies => bodies;
    public Look Current => look.Value;
    public GameObject ActiveModel => bodies != null && look.Value.body < bodies.Length ? bodies[look.Value.body].model : null;

    // Owned pieces (this player, this session): piece index → the colors (and designs) they have it in.
    private readonly Dictionary<int, List<ushort>> owned = new();
    private int shownBody = -1;
    private Look shown;
    private bool shownOnce;
    private MaterialPropertyBlock block;
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color");

    private static Look DefaultLook() => new() { skin = 128, top = None, bottom = None, shoes = None, hat = None };

    private static Gradient DefaultSkinTones()
    {
        var g = new Gradient();
        g.SetKeys(new[]
        {
            new GradientColorKey(new Color(0.98f, 0.85f, 0.74f), 0f), new GradientColorKey(new Color(0.92f, 0.74f, 0.60f), 0.2f),
            new GradientColorKey(new Color(0.80f, 0.59f, 0.43f), 0.4f), new GradientColorKey(new Color(0.63f, 0.43f, 0.29f), 0.6f),
            new GradientColorKey(new Color(0.45f, 0.29f, 0.19f), 0.8f), new GradientColorKey(new Color(0.30f, 0.19f, 0.12f), 1f),
        }, new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });
        return g;
    }

    public override void OnNetworkSpawn()
    {
        look.OnValueChanged += (_, _) => Show();
        ClothingDesigns.Added += Reshow;
        if (IsOwner)
        {
            Local = this;
            // What everyone starts with: the Starts Owned pieces, wearing the first of each slot.
            var l = look.Value;
            for (int i = 0; i < pieces.Count && i < None; i++)
            {
                if (!pieces[i].startsOwned) continue;
                Own(i, 0);
                if (l.PieceIn(pieces[i].slot) == None) l.Set(pieces[i].slot, (byte)i, 0);
            }
            l.body = (byte)Mathf.Clamp(GameSettings.BodyIndex, 0, Mathf.Max(0, bodies.Length - 1));
            l.skin = (byte)Mathf.RoundToInt(Mathf.Clamp01(GameSettings.SkinTone) * 255f);
            look.Value = l;
            GameSettings.Changed += OnSettings;
        }
        Show();
    }

    // A design they're wearing may have only just arrived on this machine.
    private void Reshow() { shownOnce = false; Show(); }

    public override void OnNetworkDespawn()
    {
        ClothingDesigns.Added -= Reshow;
        if (IsOwner) GameSettings.Changed -= OnSettings;
        if (Local == this) Local = null;
    }

    // Body and skin tone are settings (the phone's Settings > Look).
    private void OnSettings()
    {
        var l = look.Value;
        byte body = (byte)Mathf.Clamp(GameSettings.BodyIndex, 0, Mathf.Max(0, bodies.Length - 1));
        byte skin = (byte)Mathf.RoundToInt(Mathf.Clamp01(GameSettings.SkinTone) * 255f);
        if (body == l.body && skin == l.skin) return;
        l.body = body;
        l.skin = skin;
        look.Value = l;
    }

    /* ---------- owning and wearing (owner) ---------- */

    public bool Owns(int piece, ushort color) => owned.TryGetValue(piece, out var c) && c.Contains(color);
    public IReadOnlyList<ushort> ColorsOwned(int piece) => owned.TryGetValue(piece, out var c) ? c : (IReadOnlyList<ushort>)Array.Empty<ushort>();

    public void Own(int piece, ushort color)
    {
        if (piece < 0 || piece >= pieces.Count) return;
        if (!owned.TryGetValue(piece, out var c)) owned[piece] = c = new List<ushort>();
        if (!c.Contains(color)) c.Add(color);
        if (IsOwner) LocalChanged?.Invoke();
    }

    /// <summary>Wear a piece they own in one of its colors (owner only).</summary>
    public bool Wear(int piece, ushort color)
    {
        if (!IsOwner || piece < 0 || piece >= pieces.Count || !Owns(piece, color)) return false;
        var l = look.Value;
        l.Set(pieces[piece].slot, (byte)piece, color);
        look.Value = l;
        LocalChanged?.Invoke();
        return true;
    }

    /// <summary>Nothing in a slot (owner only): no hat, say.</summary>
    public void TakeOff(Slot slot)
    {
        if (!IsOwner) return;
        var l = look.Value;
        l.Set(slot, None, 0);
        look.Value = l;
        LocalChanged?.Invoke();
    }

    /* ---------- wearing what's in your hands ---------- */

    /// <summary>The piece a store item (by id) is when worn, or -1.</summary>
    public int PieceForItem(int itemId) =>
        itemId != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? PieceFor(def) : -1;

    /// <summary>The wear prompt for what's held ("Q: Wear it"), or null when it isn't clothing (or is what they have on).</summary>
    public string WearPrompt(int heldId, uint heldPaint, KeyCode key)
    {
        int p = PieceForItem(heldId);
        if (p < 0) return null;
        ushort color = ClothingDesigns.DyeOf(heldId, heldPaint);
        var l = look.Value;
        if (l.PieceIn(pieces[p].slot) == p && l.ColorIn(pieces[p].slot) == color) return null;
        return Owns(p, color) ? $"{key}: Wear (you have one)" : $"{key}: Wear it";
    }

    /// <summary>
    /// Owner: put on the clothing in their hands. One they don't have yet is used up (one out of a box) and is
    /// theirs from then on; one they already have is just put on (the item stays in their hands).
    /// </summary>
    public void WearHeld(int heldId, uint heldPaint)
    {
        if (!IsOwner) return;
        int p = PieceForItem(heldId);
        if (p < 0) return;
        ushort color = ClothingDesigns.DyeOf(heldId, heldPaint);
        if (Owns(p, color)) Wear(p, color);
        else WearHeldRpc();
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
    private void WearHeldRpc()
    {
        var inv = GetComponentInChildren<PlayerInventoryNet>();
        if (inv == null) inv = GetComponentInParent<PlayerInventoryNet>();
        if (inv == null) return;
        int held = inv.HeldItemId.Value;
        int p = PieceForItem(held);
        if (p < 0) return;
        if (inv.ServerTakeOneHeld(out uint paint) == 0) return;
        GotPieceRpc(p, ClothingDesigns.DyeOf(held, paint));
    }

    [Rpc(SendTo.Owner)]
    private void GotPieceRpc(int piece, ushort color)
    {
        Own(piece, color);
        Wear(piece, color);
    }

    /* ---------- the wardrobe (switching between what they own) ---------- */

    /// <summary>Everything they own for a slot, as (piece, color); (None, 0) first when the slot can be empty.</summary>
    public List<(int piece, ushort color)> Owned(Slot slot, bool canBeNone)
    {
        var list = new List<(int, ushort)>();
        if (canBeNone) list.Add((None, 0));
        for (int i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].slot != slot || !owned.TryGetValue(i, out var colors)) continue;
            foreach (var c in colors) list.Add((i, c));
        }
        return list;
    }

    /// <summary>Where what they have on in a slot is in Owned (-1: not in it).</summary>
    public int WornIndex(Slot slot, bool canBeNone, out int count)
    {
        var list = Owned(slot, canBeNone);
        count = list.Count;
        var l = look.Value;
        return list.IndexOf((l.PieceIn(slot), l.PieceIn(slot) == None ? (ushort)0 : l.ColorIn(slot)));
    }

    /// <summary>Owner: the next (or previous) thing they own for a slot.</summary>
    public void Step(Slot slot, int delta, bool canBeNone)
    {
        if (!IsOwner) return;
        var list = Owned(slot, canBeNone);
        if (list.Count == 0) return;
        int at = WornIndex(slot, canBeNone, out _);
        int next = ((at < 0 ? 0 : at + delta) % list.Count + list.Count) % list.Count;
        if (list[next].piece == None) TakeOff(slot);
        else Wear(list[next].piece, list[next].color);
    }

    /// <summary>The piece a store item is when worn (by its categories), or -1.</summary>
    public int PieceFor(ItemDef def) => PieceIn(pieces, def);

    /// <summary>Which of these pieces a store item is (by its categories), or -1.</summary>
    public static int PieceIn(IReadOnlyList<Piece> list, ItemDef def)
    {
        if (def == null || list == null) return -1;
        for (int i = 0; i < list.Count; i++)
            foreach (var cat in list[i].categories)
                if (!string.IsNullOrEmpty(cat) && def.HasCategory(cat)) return i;
        return -1;
    }

    private static PlayerBody anyBody;

    /// <summary>
    /// The clothing pieces (every player has the same list, from the player prefab): for mannequins, which show
    /// the same meshes by the same names.
    /// </summary>
    public static IReadOnlyList<Piece> Clothes
    {
        get
        {
            if (Local != null) return Local.pieces;
            if (anyBody == null) anyBody = FindAnyObjectByType<PlayerBody>();
            var nm = NetworkManager.Singleton;
            if (anyBody == null && nm != null && nm.NetworkConfig != null && nm.NetworkConfig.PlayerPrefab != null)
                anyBody = nm.NetworkConfig.PlayerPrefab.GetComponentInChildren<PlayerBody>(true);
            return anyBody != null ? anyBody.pieces : (IReadOnlyList<Piece>)Array.Empty<Piece>();
        }
    }

    /// <summary>The clothing piece a store item (by id) is, or -1 (works without a local player).</summary>
    public static int ClothingPieceFor(int itemId) =>
        itemId != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? PieceIn(Clothes, def) : -1;

    /* ---------- showing it (every machine) ---------- */

    private void Show()
    {
        var l = look.Value;
        int b = Mathf.Clamp(l.body, 0, Mathf.Max(0, bodies.Length - 1));
        if (b != shownBody)
        {
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i].model != null) bodies[i].model.SetActive(i == b);
            shownBody = b;
            var model = ActiveModel;
            if (model != null)
            {
                foreach (var cues in GetComponentsInChildren<AnimCues>(true)) cues.UseAnimator(model.GetComponentInChildren<Animator>(true));
                foreach (var a in model.GetComponentsInChildren<Animator>(true)) a.applyRootMotion = false;
            }
            if (TryGetComponent<PlayerController3D>(out var pc)) pc.BodyChanged();
            shownOnce = false;
        }
        if (shownOnce && l.Equals(shown)) return;
        shown = l;
        shownOnce = true;
        var root = ActiveModel;
        if (root == null) return;

        // Every piece's mesh off, then the worn ones on (in their colors).
        var renderers = root.GetComponentsInChildren<Renderer>(true);
        foreach (var r in renderers)
        {
            int piece = PieceOfMesh(pieces, r.gameObject.name, out var role);
            if (piece < 0) continue;
            bool on = l.PieceIn(pieces[piece].slot) == piece;
            r.gameObject.SetActive(on);
            if (on) Dress(r, pieces[piece], role, l.ColorIn(pieces[piece].slot));
        }
        // Skin: the parts under what they're wearing hidden (BodySkin), the rest tinted.
        Color skin = skinTones.Evaluate(l.skin / 255f);
        BodyPart covered = BodyPart.None;
        foreach (Slot slot in Enum.GetValues(typeof(Slot)))
        {
            int worn = l.PieceIn(slot);
            if (worn != None && worn < pieces.Count) covered |= pieces[worn].covers;
        }
        if (!root.TryGetComponent<BodySkin>(out var bodySkin)) bodySkin = root.AddComponent<BodySkin>();
        if (bodySkin.HasParts)
        {
            bodySkin.Show(covered);
            foreach (var r in bodySkin.Renderers) TintSkin(r, skin);
            return;
        }
        bool named = skinParts != null && skinParts.Length > 0;
        foreach (var r in renderers)
        {
            string n = r.gameObject.name;
            if (PieceOfMesh(pieces, n, out _) >= 0) continue;
            bool isSkin = named ? Array.Exists(skinParts, p => string.Equals(p, n, StringComparison.OrdinalIgnoreCase))
                                : n == "Body" || n == "Head" || n == "Skin" || n.EndsWith("_Body") || n.EndsWith("_Head");
            if (!isSkin) continue;
            TintSkin(r, skin);
        }
    }

    private void TintSkin(Renderer r, Color skin)
    {
        block ??= new MaterialPropertyBlock();
        r.GetPropertyBlock(block);
        block.SetColor(BaseColorId, skin);
        block.SetColor(ColorId, skin);
        r.SetPropertyBlock(block);
    }

    private int IndexOfMesh(string meshName)
    {
        for (int i = 0; i < pieces.Count; i++)
            if (string.Equals(pieces[i].mesh, meshName, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
