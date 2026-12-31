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
    public enum Slot { Top, Bottom, Shoes, Hat, Hair } // (new ones at the end: saved as numbers)

    [Serializable]
    public class Body
    {
        public string name = "Male";
        [Tooltip("The body model (its Animator, meshes and armature), a child of the player.")]
        public GameObject model;
        [Tooltip("This body's hand root bone: the Hand Anchor (and what's held) goes on it and moves with the hand. " +
                 "Empty: the Hand Anchor stays under the player (Own Hand, or where it is in the prefab).")]
        public Transform handBone;
        [Tooltip("Where what's held sits for this body: the Hand Anchor's place, from the Hand Bone if there is one " +
                 "(else from its own parent). Off: right on the Hand Bone, or where it is in the prefab.")]
        public bool ownHand;
        [Tooltip("The Hand Anchor's place for this body (local, like its Transform shows while it's on the Hand Bone or " +
                 "its parent). To find it: play as this body, move the Hand Anchor until held things sit right, then " +
                 "PlayerBody's menu (⋮) → Log Hand Anchor, and copy the numbers here.")]
        public Vector3 handPosition;
        public Vector3 handRotation;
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
        [Tooltip("A hat: the hair comes off while it's worn (whatever the hairstyle).")]
        public bool hidesHair;
        [Tooltip("A hairstyle that doesn't fit under hats (a tall quiff): with a hat on, it comes off and the plain hat " +
                 "is worn, as if bald.")]
        public bool hatsTakeItOff;
        [Tooltip("Worn, its main mesh takes the material of the store item it came from (the jeans' denim, a silk " +
                 "shirt's sheen). Off: it keeps the body model's own material.")]
        public bool useItemMaterial = true;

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

        [Header("Several materials on one mesh")]
        [Tooltip("When its main mesh has more than one material: the slot (Element number on its renderer) that's the " +
                 "cloth itself. Only that one takes the color, a design, and the store item's material.")]
        [Min(0)] public int mainSlot = 0;
        [Tooltip("Slots that are trim: colored from the main color (see Trim). Empty: any slot whose material's name " +
                 "has \"Trim\" in it. Every other slot keeps its own material, as set on the model.")]
        public int[] trimSlots = new int[0];

        [Tooltip("Only store items whose name has one of these words (not case sensitive): to tell apart items with " +
                 "the same categories, like the backless dresses. Pieces are tried in order, so put these first.")]
        public string[] nameHas = new string[0];

        [Header("Full outfit (dresses)")]
        [Tooltip("Slots it takes over: a dress Bottom, a long dress Bottom and Shoes. What's in them is hidden " +
                 "while it's worn, and putting something on in one of them takes this off.")]
        public Slot[] takesSlots = new Slot[0];
        [Tooltip("The skin below its hem is hidden too (a long dress: the feet under it).")]
        public bool hidesSkinBelow;
        [Tooltip("A dress or skirt: all the skin inside it is hidden (the legs in a skirt it hangs well away from), " +
                 "not just where it's tight.")]
        public bool coversInside;

        public bool Takes(Slot s) => takesSlots != null && Array.IndexOf(takesSlots, s) >= 0;
    }

    /* ---------- which bodies a piece is on ---------- */

    private static readonly Dictionary<GameObject, HashSet<int>> piecesOnModel = new();

    /// <summary>
    /// Is this piece on that body model (a mesh for it)? Dresses are only modeled on the female body, say: a body
    /// without the mesh can't wear it.
    /// </summary>
    public static bool Fits(GameObject model, IReadOnlyList<Piece> list, int piece)
    {
        if (model == null || list == null || piece < 0 || piece >= list.Count) return false;
        if (!piecesOnModel.TryGetValue(model, out var on))
        {
            on = new HashSet<int>();
            foreach (var r in model.GetComponentsInChildren<Renderer>(true))
            {
                int p = PieceOfRenderer(list, r, model.transform, out _);
                if (p >= 0) on.Add(p);
            }
            piecesOnModel[model] = on;
        }
        return on.Contains(piece);
    }

    /// <summary>The names of the bodies a piece is on ("Female"), for "only fits" notes.</summary>
    public string BodiesFor(int piece)
    {
        var names = new List<string>();
        foreach (var b in bodies) if (b.model != null && Fits(b.model, pieces, piece)) names.Add(b.name);
        return names.Count > 0 ? string.Join(" or ", names) : "no";
    }

    /// <summary>
    /// What a body shows for a look: a piece it doesn't have falls back to the usual one for that slot (the first
    /// Starts Owned piece it has), and the slots a full outfit takes over are empty.
    /// </summary>
    public static Look Showing(Look l, GameObject model, IReadOnlyList<Piece> list)
    {
        var e = l;
        foreach (Slot slot in Enum.GetValues(typeof(Slot)))
        {
            int p = l.PieceIn(slot);
            // Not a piece for this slot (an older save with no hair saved reads as piece 0): nothing there.
            if (p != None && (p >= list.Count || list[p].slot != slot)) { e.Set(slot, None, 0); continue; }
            if (p == None || Fits(model, list, p)) continue;
            int usual = Usual(model, list, slot);
            e.Set(slot, usual < 0 ? None : (byte)usual, 0);
        }
        foreach (Slot slot in Enum.GetValues(typeof(Slot)))
        {
            int p = e.PieceIn(slot);
            if (p == None || p >= list.Count || list[p].takesSlots == null) continue;
            foreach (var taken in list[p].takesSlots) if (taken != slot) e.Set(taken, None, 0);
        }
        // A hat over hair: the hairstyle stays, the hat as its version for over hair (if it has one and this body
        // has it). A hairstyle that doesn't fit under hats, or a hat that hides hair: the hairstyle comes off and
        // the plain hat goes on, as if bald.
        int hatOn = e.PieceIn(Slot.Hat), hairOn = e.PieceIn(Slot.Hair);
        if (hatOn != None && hatOn < list.Count && hairOn != None && hairOn < list.Count)
        {
            if (list[hatOn].hidesHair || list[hairOn].hatsTakeItOff) e.Set(Slot.Hair, None, 0);
            else
            {
                int overHair = HairVersionOf(list, hatOn);
                if (overHair >= 0 && Fits(model, list, overHair)) e.Set(Slot.Hat, (byte)overHair, e.ColorIn(Slot.Hat), e.ItemIn(Slot.Hat));
            }
        }
        return e;
    }

    // The usual piece for a slot on a body: the first Starts Owned one it has that isn't a full outfit.
    private static int Usual(GameObject model, IReadOnlyList<Piece> list, Slot slot)
    {
        for (int i = 0; i < list.Count && i < None; i++)
            if (list[i].slot == slot && list[i].startsOwned && (list[i].takesSlots == null || list[i].takesSlots.Length == 0) && Fits(model, list, i))
                return i;
        return -1;
    }

    /// <summary>
    /// What one material slot of a worn mesh is. A mesh with one material is all its own role; a main mesh with
    /// several: the cloth is the material named like the mesh (Shoes on Shoes), or Main Slot; trim is Trim Slots,
    /// or materials named like the mesh with Trim (ShoesTrim1); anything else is left as it is (another piece's
    /// materials left on the mesh in Blender, buttons...).
    /// </summary>
    public static MeshRole SlotRole(Piece p, MeshRole meshRole, Material[] materials, int slot, string meshName = null)
    {
        if (meshRole != MeshRole.Main || materials == null || materials.Length <= 1) return meshRole;
        string mesh = Squash(meshName);
        int named = -1; // the slot whose material is named like the mesh
        if (mesh.Length > 0)
            for (int i = 0; i < materials.Length; i++)
                if (materials[i] != null && Squash(materials[i].name) == mesh) { named = i; break; }
        int main = named >= 0 ? named : Mathf.Min(p.mainSlot, materials.Length - 1);
        if (slot == main) return MeshRole.Main;
        if (p.trimSlots != null && p.trimSlots.Length > 0) return Array.IndexOf(p.trimSlots, slot) >= 0 ? MeshRole.Trim : MeshRole.Extra;
        var m = materials[slot];
        if (m == null) return MeshRole.Extra;
        string n = Squash(m.name);
        if (!n.Contains("trim")) return MeshRole.Extra;
        // (Named for another piece, like Pants Trim left on the Shoes mesh: not this one's trim.)
        return named < 0 || n.StartsWith(mesh) ? MeshRole.Trim : MeshRole.Extra;
    }

    /// <summary>The slot a mesh's cloth is in (see SlotRole).</summary>
    public static int MainSlotOf(Piece p, Material[] materials, string meshName)
    {
        if (materials == null || materials.Length <= 1) return 0;
        for (int i = 0; i < materials.Length; i++)
            if (SlotRole(p, MeshRole.Main, materials, i, meshName) == MeshRole.Main) return i;
        return 0;
    }

    /// <summary>A renderer's materials as set on the model (before a store item's material went on its cloth).</summary>
    public static Material[] OwnMaterials(Renderer r) =>
        r == null ? null : ownMaterials.TryGetValue(r, out var own) ? own : r.sharedMaterials;

    public enum TrimStyle { Shade, NearBlack, NearWhite, OwnColor }

    /// <summary>What a mesh is to its piece of clothing.</summary>
    public enum MeshRole { Main, Trim, Extra }

    /// <summary>Which piece a mesh belongs to (its main mesh, trim or an extra part), or -1.</summary>
    /// <summary>
    /// A hat's version for wearing over hair (its own piece, named like it + Hair: BaseBallCap → BaseBallCapHair,
    /// Beenie → BeenieHair), or -1. Someone with hair wears that version on top of their hairstyle; someone bald
    /// (or with a hairstyle that doesn't fit under hats) wears the plain one.
    /// </summary>
    public static int HairVersionOf(IReadOnlyList<Piece> list, int hat)
    {
        if (list == null || hat < 0 || hat >= list.Count || list[hat].slot != Slot.Hat) return -1;
        string want = Squash(list[hat].mesh) + "hair";
        for (int i = 0; i < list.Count; i++)
            if (i != hat && list[i].slot == Slot.Hat && Squash(list[i].mesh) == want) return i;
        return -1;
    }

    /// <summary>Is this one of the hat versions with hair (worn only in place of its plain hat)?</summary>
    public static bool IsHairVersion(IReadOnlyList<Piece> list, int piece)
    {
        if (list == null || piece < 0 || piece >= list.Count || list[piece].slot != Slot.Hat) return false;
        for (int i = 0; i < list.Count; i++) if (i != piece && HairVersionOf(list, i) == piece) return true;
        return false;
    }

    /// <summary>A hairstyle or hat mesh on this body (hidden in your own first-person view).</summary>
    public bool IsHeadPiece(Renderer r, Transform root)
    {
        int p = PieceOfRenderer(pieces, r, root, out _);
        return p >= 0 && (pieces[p].slot == Slot.Hair || pieces[p].slot == Slot.Hat);
    }

    public static int PieceOfMesh(IReadOnlyList<Piece> list, string meshName, out MeshRole role)
    {
        int i = PieceOfName(list, meshName, out role);
        if (i < 0)
        {
            // "Pants_LOD0", "Pants.001": the name without the LOD or copy number.
            string bare = System.Text.RegularExpressions.Regex.Replace(meshName ?? "", @"([ ._-]?lod\d+|\.\d+)$", "",
                                                                         System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (bare != meshName) i = PieceOfName(list, bare, out role);
        }
        return i;
    }

    /// <summary>
    /// Which piece a renderer belongs to: by its own name, else by a parent's up to Root (a piece whose mesh
    /// is a group of several renderers).
    /// </summary>
    public static int PieceOfRenderer(IReadOnlyList<Piece> list, Renderer r, Transform root, out MeshRole role)
    {
        role = MeshRole.Main;
        for (var t = r != null ? r.transform : null; t != null && t != root; t = t.parent)
        {
            int i = PieceOfMesh(list, t.name, out role);
            if (i >= 0) return i;
        }
        return -1;
    }

    private static int PieceOfName(IReadOnlyList<Piece> list, string meshName, out MeshRole role)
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
    public static void Dress(Renderer r, Piece p, MeshRole role, ushort dye, int item = 0)
    {
        if (r == null) return;
        var own = OwnMaterials(r);
        bool slots = role == MeshRole.Main && own != null && own.Length > 1; // one mesh, several materials
        if (role == MeshRole.Main) UseMaterial(r, p.useItemMaterial ? ItemMaterial(item) : null, slots ? MainSlotOf(p, own, r.gameObject.name) : -1);
        ClothingDesigns.ClearLook(r); // (nothing left over from what was on before: a design's texture)
        if (slots)
        {
            // Each slot as what it is: the cloth colored, trim from it, the rest (buttons, a logo) as on the model.
            for (int i = 0; i < own.Length; i++)
            {
                var slotRole = SlotRole(p, role, own, i, r.gameObject.name);
                if (slotRole == MeshRole.Extra) continue;
                if (dye >= ClothingDesigns.DyeBase)
                {
                    if (ClothingDesigns.TryGetDye(dye, out var d)) ClothingDesigns.DressPiece(r, p, slotRole, d, i);
                    continue;
                }
                byte ink = (byte)dye;
                if (slotRole == MeshRole.Main) PaintPalette.Apply(r, i, ink);
                else if (p.trim != TrimStyle.OwnColor && PaintPalette.TryGetColor(ink, out Color main)) PaintPalette.ApplyColor(r, i, TrimColor(p, main), false);
            }
            return;
        }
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

    // Renderers' own materials, kept while they wear a store item's (by renderer).
    private static readonly Dictionary<Renderer, Material[]> ownMaterials = new();
    private static readonly Dictionary<int, Material> itemMaterials = new();

    // A renderer in a material (every slot, or just Slot), or back in its own (null). Other slots keep their own.
    private static void UseMaterial(Renderer r, Material m, int slot = -1)
    {
        if (r == null) return;
        if (!ownMaterials.TryGetValue(r, out var own))
        {
            if (m == null) return;
            ownMaterials[r] = own = r.sharedMaterials;
        }
        if (m == null) { r.sharedMaterials = own; return; }
        var mats = (Material[])own.Clone();
        for (int i = 0; i < mats.Length; i++) if (slot < 0 || i == slot) mats[i] = m;
        r.sharedMaterials = mats;
    }

    /// <summary>
    /// The material of a store item's product model (a design: its crate's), the one on its biggest part, or
    /// null (0, not found).
    /// </summary>
    public static Material ItemMaterial(int itemId)
    {
        if (itemId == 0 || ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemId, out var def)) return null;
        int id = def.IsDesign ? def.designOf : def.BaseId;
        if (itemMaterials.TryGetValue(id, out var m)) return m;
        var model = StockContainer.GetStockedPrefab(id, false);
        if (model == null) model = StockContainer.GetStockedPrefab(id, true);
        if (model == null && ItemCatalog.Instance.TryGet(id, out var bare) && !StockContainer.IsStockCrate(id)) model = bare.worldNetworkPrefab != null ? bare.worldNetworkPrefab.gameObject : null;
        float best = -1f;
        if (model != null)
            foreach (var r in model.GetComponentsInChildren<Renderer>(true))
            {
                if (r is ParticleSystemRenderer || r.sharedMaterial == null) continue;
                var size = r.bounds.size;
                if (r is MeshRenderer && r.TryGetComponent<MeshFilter>(out var mf) && mf.sharedMesh != null) size = Vector3.Scale(mf.sharedMesh.bounds.size, r.transform.lossyScale);
                else if (r is SkinnedMeshRenderer sk && sk.sharedMesh != null) size = Vector3.Scale(sk.sharedMesh.bounds.size, r.transform.lossyScale);
                float v = size.x * size.y + size.y * size.z + size.x * size.z;
                if (v > best) { best = v; m = ClothMaterialOf(r); }
            }
        itemMaterials[id] = m;
        if (m == null) Debug.Log($"[PlayerBody] '{def.displayName}' (id {id}): no product model with a material to wear; the body's own is used.");
        return m;
    }

    /// <summary>
    /// A store model's cloth material (not its trim, which may be the first slot): the material named like the
    /// mesh or its object, else the biggest part that isn't trim.
    /// </summary>
    public static Material ClothMaterialOf(Renderer r)
    {
        var mats = r != null ? r.sharedMaterials : null;
        if (mats == null || mats.Length == 0) return null;
        if (mats.Length == 1) return mats[0];
        Mesh mesh = r is SkinnedMeshRenderer smr ? smr.sharedMesh : r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;
        foreach (string want in new[] { Squash(r.gameObject.name), mesh != null ? Squash(mesh.name) : "" })
            if (want.Length > 0)
                foreach (var m in mats) if (m != null && Squash(m.name) == want) return m;
        Material best = null;
        long most = -1;
        for (int i = 0; i < mats.Length; i++)
        {
            if (mats[i] == null || Squash(mats[i].name).Contains("trim")) continue;
            long n = mesh != null && i < mesh.subMeshCount ? (long)mesh.GetIndexCount(i) : 0;
            if (n > most) { most = n; best = mats[i]; }
        }
        return best != null ? best : mats[0];
    }

    [Serializable]
    public struct Look : INetworkSerializable, IEquatable<Look>
    {
        public byte body, skin;          // body: index in Bodies; skin: 0..255 along Skin Tones
        public byte top, bottom, shoes, hat;                      // piece index, 255 = nothing
        public byte hair;                                         // (no paint or store item: the mesh's own look)
        // Paint ids (0 = the mesh's own), or from ClothingDesigns.DyeBase up a Clothing Maker design.
        public ushort topColor, bottomColor, shoesColor, hatColor;
        // The store item each came from (its material; 0 = the body model's own).
        public int topItem, bottomItem, shoesItem, hatItem;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref body); s.SerializeValue(ref skin);
            s.SerializeValue(ref top); s.SerializeValue(ref bottom); s.SerializeValue(ref shoes); s.SerializeValue(ref hat);
            s.SerializeValue(ref topColor); s.SerializeValue(ref bottomColor); s.SerializeValue(ref shoesColor); s.SerializeValue(ref hatColor);
            s.SerializeValue(ref topItem); s.SerializeValue(ref bottomItem); s.SerializeValue(ref shoesItem); s.SerializeValue(ref hatItem);
            s.SerializeValue(ref hair);
        }

        public bool Equals(Look o) => body == o.body && skin == o.skin && top == o.top && bottom == o.bottom && shoes == o.shoes &&
                                      hat == o.hat && topColor == o.topColor && bottomColor == o.bottomColor &&
                                      shoesColor == o.shoesColor && hatColor == o.hatColor && topItem == o.topItem &&
                                      bottomItem == o.bottomItem && shoesItem == o.shoesItem && hatItem == o.hatItem && hair == o.hair;

        public byte PieceIn(Slot s) => s switch { Slot.Top => top, Slot.Bottom => bottom, Slot.Shoes => shoes, Slot.Hair => hair, _ => hat };
        public ushort ColorIn(Slot s) => s switch { Slot.Top => topColor, Slot.Bottom => bottomColor, Slot.Shoes => shoesColor, Slot.Hair => 0, _ => hatColor };

        public int ItemIn(Slot s) => s switch { Slot.Top => topItem, Slot.Bottom => bottomItem, Slot.Shoes => shoesItem, Slot.Hair => 0, _ => hatItem };

        public void Set(Slot s, byte piece, ushort color, int item = 0)
        {
            switch (s)
            {
                case Slot.Top: top = piece; topColor = color; topItem = item; break;
                case Slot.Bottom: bottom = piece; bottomColor = color; bottomItem = item; break;
                case Slot.Shoes: shoes = piece; shoesColor = color; shoesItem = item; break;
                case Slot.Hair: hair = piece; break;
                default: hat = piece; hatColor = color; hatItem = item; break;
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
    private static void ResetOnPlay() { Local = null; LocalChanged = null; anyBody = null; piecesOnModel.Clear(); }

    public IReadOnlyList<Piece> Pieces => pieces;
    public IReadOnlyList<Body> Bodies => bodies;
    public Look Current => look.Value;
    public GameObject ActiveModel => bodies != null && look.Value.body < bodies.Length ? bodies[look.Value.body].model : null;

    // Owned pieces (this player, this session): piece index → the colors (and designs) they have it in, and
    // the store item each came from (its material).
    private readonly Dictionary<int, List<(ushort color, int item)>> owned = new();
    private int shownBody = -1;
    private Look shown;
    private bool shownOnce;
    private MaterialPropertyBlock block;
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color");

    private static Look DefaultLook() => new() { skin = 128, top = None, bottom = None, shoes = None, hat = None, hair = None };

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
                Own(i, 0, 0);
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

    public bool Owns(int piece, ushort color, int item) => owned.TryGetValue(piece, out var c) && c.Contains((color, item));

    public void Own(int piece, ushort color, int item)
    {
        if (piece < 0 || piece >= pieces.Count) return;
        if (!owned.TryGetValue(piece, out var c)) owned[piece] = c = new List<(ushort, int)>();
        if (!c.Contains((color, item))) c.Add((color, item));
        if (IsOwner) LocalChanged?.Invoke();
    }

    /// <summary>Wear a piece they own in one of its colors, as the item it came from (owner only).</summary>
    public bool Wear(int piece, ushort color, int item)
    {
        if (!IsOwner || piece < 0 || piece >= pieces.Count || !Owns(piece, color, item)) return false;
        if (!Fits(ActiveModel, pieces, piece)) return false; // (not modeled on this body)
        var l = look.Value;
        var slot = pieces[piece].slot;
        l.Set(slot, (byte)piece, color, item);
        // Something on in a slot a dress takes over: the dress comes off (back to the usual piece there).
        foreach (Slot other in Enum.GetValues(typeof(Slot)))
        {
            int w = l.PieceIn(other);
            if (other == slot || w == None || w >= pieces.Count || !pieces[w].Takes(slot)) continue;
            int usual = WornBefore(other);
            if (usual < 0) l.Set(other, None, 0); else l.Set(other, (byte)usual, 0);
        }
        look.Value = l;
        LocalChanged?.Invoke();
        return true;
    }

    // What to put back on when a dress comes off: the usual piece for the slot (owned, not a full outfit).
    private int WornBefore(Slot slot)
    {
        int u = Usual(ActiveModel, pieces, slot);
        if (u >= 0) return u;
        for (int i = 0; i < pieces.Count && i < None; i++)
            if (pieces[i].slot == slot && owned.ContainsKey(i) && (pieces[i].takesSlots == null || pieces[i].takesSlots.Length == 0) && Fits(ActiveModel, pieces, i))
                return i;
        return -1;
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

    /// <summary>The item a worn piece remembers (for its material): sizes are all the same item.</summary>
    public static int WornItemId(int itemId) =>
        itemId != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) && !def.IsDesign ? def.BaseId : itemId;

    /// <summary>The piece a store item (by id) is when worn, or -1.</summary>
    public int PieceForItem(int itemId) =>
        itemId != 0 && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? PieceFor(def) : -1;

    /// <summary>The wear prompt for what's held ("Q: Wear it"), or null when it isn't clothing (or is what they have on).</summary>
    public string WearPrompt(int heldId, uint heldPaint, KeyCode key)
    {
        int p = PieceForItem(heldId);
        if (p < 0) return null;
        ushort color = ClothingDesigns.DyeOf(heldId, heldPaint);
        int item = WornItemId(heldId);
        var l = look.Value;
        var slot = pieces[p].slot;
        if (l.PieceIn(slot) == p && l.ColorIn(slot) == color && l.ItemIn(slot) == item) return null;
        if (!Fits(ActiveModel, pieces, p)) return $"Only fits the {BodiesFor(p)} body";
        return Owns(p, color, item) ? $"{key}: Wear (you have one)" : $"{key}: Wear it";
    }

    /// <summary>
    /// Owner: put on the clothing in their hands. One they don't have yet is used up (one out of a box) and is
    /// theirs from then on; one they already have is just put on (the item stays in their hands).
    /// </summary>
    public void WearHeld(int heldId, uint heldPaint)
    {
        if (!IsOwner) return;
        int p = PieceForItem(heldId);
        if (p < 0 || !Fits(ActiveModel, pieces, p)) return;
        ushort color = ClothingDesigns.DyeOf(heldId, heldPaint);
        int item = WornItemId(heldId);
        if (Owns(p, color, item)) Wear(p, color, item);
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
        if (p < 0 || !Fits(ActiveModel, pieces, p)) return;
        if (inv.ServerTakeOneHeld(out uint paint) == 0) return;
        ushort dye = ClothingDesigns.DyeOf(held, paint);
        ServerNoteOwned(p, dye, WornItemId(held));
        GotPieceRpc(p, dye, WornItemId(held));
    }

    /* ---------- saving (host) ---------- */

    // Host: what this player has been given this session (their machine keeps the real wardrobe; this copy is for saves).
    private readonly List<(int piece, ushort color, int item)> serverOwned = new();

    /// <summary>Host: the pieces this player got (beyond the ones everyone starts with), for saving.</summary>
    public IReadOnlyList<(int piece, ushort color, int item)> ServerOwned => serverOwned;

    private void ServerNoteOwned(int piece, ushort color, int item)
    {
        if (!serverOwned.Contains((piece, color, item))) serverOwned.Add((piece, color, item));
    }

    /// <summary>
    /// Host, loading a save: give this player back the clothes they had and put on what they were wearing (their
    /// machine does it: the look is theirs to set). A worn piece that doesn't fit their body now is left as it is.
    /// </summary>
    public void ServerRestoreOutfit(Look worn, IList<(int piece, ushort color, int item)> had)
    {
        if (!IsServer) return;
        var p = new int[had.Count];
        var c = new ushort[had.Count];
        var it = new int[had.Count];
        for (int i = 0; i < had.Count; i++)
        {
            (p[i], c[i], it[i]) = had[i];
            ServerNoteOwned(p[i], c[i], it[i]);
        }
        RestoreOutfitRpc(worn, p, c, it);
    }

    [Rpc(SendTo.Owner)]
    private void RestoreOutfitRpc(Look worn, int[] piece, ushort[] color, int[] item)
    {
        for (int i = 0; i < piece.Length && i < color.Length && i < item.Length; i++) Own(piece[i], color[i], item[i]);
        var l = look.Value;
        foreach (Slot s in Enum.GetValues(typeof(Slot)))
        {
            int w = worn.PieceIn(s);
            if (w == None) { l.Set(s, None, 0); continue; }
            // (Not a piece for this slot, like an older save with no hair in it: what they have now stays.)
            if (w >= pieces.Count || pieces[w].slot != s || !Fits(ActiveModel, pieces, w)) continue;
            l.Set(s, (byte)w, worn.ColorIn(s), worn.ItemIn(s));
        }
        look.Value = l;
        LocalChanged?.Invoke();
    }

    [Rpc(SendTo.Owner)]
    private void GotPieceRpc(int piece, ushort color, int item)
    {
        Own(piece, color, item);
        Wear(piece, color, item);
    }

    /* ---------- the wardrobe (switching between what they own) ---------- */

    /// <summary>Everything they own for a slot, as (piece, color, item); (None, 0, 0) first when the slot can be empty.</summary>
    public List<(int piece, ushort color, int item)> Owned(Slot slot, bool canBeNone)
    {
        var list = new List<(int, ushort, int)>();
        if (canBeNone) list.Add((None, 0, 0));
        for (int i = 0; i < pieces.Count; i++)
        {
            if (pieces[i].slot != slot || !owned.TryGetValue(i, out var colors) || !Fits(ActiveModel, pieces, i)) continue;
            foreach (var c in colors) list.Add((i, c.color, c.item));
        }
        return list;
    }

    /// <summary>Where what they have on in a slot is in Owned (-1: not in it).</summary>
    public int WornIndex(Slot slot, bool canBeNone, out int count)
    {
        var list = Owned(slot, canBeNone);
        count = list.Count;
        var l = look.Value;
        bool none = l.PieceIn(slot) == None;
        return list.IndexOf((l.PieceIn(slot), none ? (ushort)0 : l.ColorIn(slot), none ? 0 : l.ItemIn(slot)));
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
        else Wear(list[next].piece, list[next].color, list[next].item);
    }

    /// <summary>The piece a store item is when worn (by its categories), or -1.</summary>
    public int PieceFor(ItemDef def) => PieceIn(pieces, def);

    /// <summary>Which of these pieces a store item is (by its categories), or -1.</summary>
    public static int PieceIn(IReadOnlyList<Piece> list, ItemDef def)
    {
        if (def == null || list == null) return -1;
        for (int i = 0; i < list.Count; i++)
        {
            if (!NameFits(list[i], def)) continue;
            foreach (var cat in list[i].categories)
                if (!string.IsNullOrEmpty(cat) && def.HasCategory(cat)) return i;
        }
        return -1;
    }

    // Name Has: one of its words in the item's name (none set: any item).
    private static bool NameFits(Piece p, ItemDef def)
    {
        if (p.nameHas == null || p.nameHas.Length == 0) return true;
        string name = def.displayName ?? "";
        foreach (var w in p.nameHas)
            if (!string.IsNullOrWhiteSpace(w) && name.IndexOf(w.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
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

    /* ---------- the hand (where held things sit), per body ---------- */

    private Transform handAnchor;
    private bool handSaved;
    private Transform handParent;
    private Vector3 handPos;
    private Quaternion handRot;

    private Transform HandAnchor()
    {
        if (handAnchor != null) return handAnchor;
        var inv = GetComponentInChildren<PlayerInventoryNet>(true);
        if (inv == null) inv = GetComponentInParent<PlayerInventoryNet>();
        return handAnchor = inv != null ? inv.HandAnchor : null;
    }

    // The Hand Anchor where this body's hands are (its Hand Position), or where it was in the prefab.
    private void MoveHand(int b)
    {
        var hand = HandAnchor();
        if (hand == null || b < 0 || b >= bodies.Length) return;
        if (!handSaved) { handParent = hand.parent; handPos = hand.localPosition; handRot = hand.localRotation; handSaved = true; }
        var body = bodies[b];
        // On the hand bone (moves with the hand), or back under the player where it was.
        var parent = body.handBone != null ? body.handBone : handParent;
        if (hand.parent != parent) hand.SetParent(parent, false);
        if (body.ownHand) hand.SetLocalPositionAndRotation(body.handPosition, Quaternion.Euler(body.handRotation));
        else if (body.handBone != null) hand.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        else hand.SetLocalPositionAndRotation(handPos, handRot);
    }

    [ContextMenu("Log Hand Anchor (for this body's Hand Position)")]
    private void LogHandAnchor()
    {
        var hand = HandAnchor();
        if (hand == null) { Debug.LogWarning("[PlayerBody] No Hand Anchor found (PlayerInventoryNet's).", this); return; }
        Vector3 p = hand.localPosition, r = hand.localEulerAngles;
        string body = bodies.Length > 0 ? bodies[Mathf.Clamp(look.Value.body, 0, bodies.Length - 1)].name : "?";
        Debug.Log($"[PlayerBody] {body}: Hand Position ({p.x:0.###}, {p.y:0.###}, {p.z:0.###}), Hand Rotation ({r.x:0.#}, {r.y:0.#}, {r.z:0.#}). " +
                  "Tick Own Hand on that body and copy these in (after you stop playing).", this);
    }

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
            MoveHand(b);
            shownOnce = false;
        }
        if (shownOnce && l.Equals(shown)) return;
        shown = l;
        shownOnce = true;
        var root = ActiveModel;
        if (root == null) return;
        // (What this body shows: anything it doesn't have falls back to the usual piece; what a dress takes over is empty.)
        l = Showing(l, root, pieces);

        // Every piece's mesh off, then the worn ones on (in their colors).
        var renderers = root.GetComponentsInChildren<Renderer>(true);
        wornScratch.Clear();
        insideScratch.Clear();
        foreach (var r in renderers)
        {
            int piece = PieceOfRenderer(pieces, r, root.transform, out var role);
            if (piece < 0) continue;
            var slot = pieces[piece].slot;
            bool on = l.PieceIn(slot) == piece;
            r.gameObject.SetActive(on);
            if (on)
            {
                Dress(r, pieces[piece], role, l.ColorIn(slot), l.ItemIn(slot));
                wornScratch.Add(r);
                if (pieces[piece].coversInside) insideScratch.Add(r);
            }
        }
        float hideBelow = HemOf(wornScratch, pieces, root.transform);
        SkinCover.Log = logSkin;
        SkinCover.EdgeRings = skinEdgeRings;
        LogUnmatched(root, renderers);
        // Skin: the parts under what they're wearing hidden (BodySkin), the rest tinted.
        Color skin = skinTones.Evaluate(l.skin / 255f);
        BodyPart covered = BodyPart.None;
        foreach (Slot slot in Enum.GetValues(typeof(Slot)))
        {
            int worn = l.PieceIn(slot);
            if (worn != None && worn < pieces.Count) covered |= pieces[worn].covers;
        }
        if (!root.TryGetComponent<BodySkin>(out var bodySkin)) bodySkin = root.AddComponent<BodySkin>();
        if (bodySkin.IsSplit && !HasWholeBody(renderers))
        {
            // An older body, its skin split into parts: each piece's Covers.
            bodySkin.Show(covered);
            foreach (var r in bodySkin.Renderers) TintSkin(r, skin);
            return;
        }
        // One skin mesh (Body, Head): what's under the clothing worked out from the meshes (SkinCover).
        bool named = skinParts != null && skinParts.Length > 0;
        foreach (var r in renderers)
        {
            string n = r.gameObject.name;
            if (PieceOfMesh(pieces, n, out _) >= 0) continue;
            // (Skin Parts, plus anything named like Body or Head: an old list doesn't leave a new body's skin out.)
            bool isSkin = IsSkinName(n) || named && Array.Exists(skinParts, p => string.Equals(p, n, StringComparison.OrdinalIgnoreCase));
            if (!isSkin) continue;
            SkinCover.Apply(r, root.transform, wornScratch, hideBelow, insideScratch);
            TintSkin(r, skin);
        }
    }

    /// <summary>
    /// The highest hem of what's worn that hides the skin below it (a long dress, Hides Skin Below), as a height in
    /// the model's space; -infinity when none does.
    /// </summary>
    public static float HemOf(List<Renderer> worn, IReadOnlyList<Piece> list, Transform root)
    {
        float hem = float.NegativeInfinity;
        foreach (var r in worn)
        {
            int p = PieceOfRenderer(list, r, root, out var role);
            if (p < 0 || role != MeshRole.Main || !list[p].hidesSkinBelow) continue;
            hem = Mathf.Max(hem, HemOf(list[p], SkinCover.LowestPoint(r, root)));
        }
        return hem;
    }

    /// <summary>
    /// How high skin is hidden under a piece that hides the skin below it: its lowest point; at least the feet
    /// (SkinCover.FeetHeight) when it takes the Shoes slot too (a floor-length dress: the feet are under it).
    /// </summary>
    public static float HemOf(Piece piece, float lowest) =>
        piece != null && piece.Takes(Slot.Shoes) ? Mathf.Max(lowest, SkinCover.FeetHeight) : lowest;

    private static readonly List<Renderer> wornScratch = new();
    private static readonly HashSet<Renderer> insideScratch = new();

    [Tooltip("Log what skin is hidden under what's worn ([SkinCover] lines), each time the look changes.")]
    [SerializeField] private bool logSkin;
    [Tooltip("Rings of skin triangles kept at the edge of what's worn (hems, cuffs, the neck), so no gap shows " +
             "there. 0: none. More keeps more (and may poke through again).")]
    [SerializeField, Range(0, 3)] private int skinEdgeRings = 1;

    /// <summary>
    /// Does this model have one whole skin mesh (named like Body)? Then it's never treated as split skin, even if
    /// BodySkin finds "parts" by name (the female model's TankvNeck and VNeck look like a Neck to it).
    /// </summary>
    public static bool HasWholeBody(Renderer[] renderers)
    {
        foreach (var r in renderers)
        {
            if (r == null) continue;
            string n = Squash(r.gameObject.name);
            if (n.StartsWith("body") || n.EndsWith("body")) return true;
        }
        return false;
    }

    /// <summary>A skin mesh by its name: Body, Head, Skin (Head1, Body_Female, Male_Head... too).</summary>
    public static bool IsSkinName(string meshName)
    {
        string n = Squash(meshName);
        return n.StartsWith("body") || n.StartsWith("head") || n.StartsWith("skin") || n.EndsWith("body") || n.EndsWith("head");
    }

    private static readonly HashSet<GameObject> logged = new();

    // Once per body model: the meshes that aren't clothing (so they're never switched off). Clothing listed
    // here is named differently from its piece's mesh (the Clothing Set).
    private void LogUnmatched(GameObject root, Renderer[] renderers)
    {
        if (!IsOwner || !logged.Add(root)) return;
        var names = new List<string>();
        foreach (var r in renderers)
            if (PieceOfRenderer(pieces, r, root.transform, out _) < 0) names.Add(r.gameObject.name);
        var worn = new List<string>();
        for (int i = 0; i < pieces.Count; i++)
        {
            bool found = false;
            foreach (var r in renderers)
                if (PieceOfRenderer(pieces, r, root.transform, out var role) == i && role == MeshRole.Main) { found = true; break; }
            if (!found && !string.IsNullOrEmpty(pieces[i].mesh)) worn.Add(pieces[i].mesh);
        }
        Debug.Log($"[PlayerBody] '{root.name}': meshes that aren't clothing (always shown, or skin): {string.Join(", ", names)}" +
                  (worn.Count > 0 ? $"\n  Clothing pieces with no mesh by that name on this body: {string.Join(", ", worn)}" : ""));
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
