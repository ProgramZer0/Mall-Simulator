using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Clothes the players design (the phone's Clothing Maker app). A design is a clothing crate from the catalog
/// (its type and quality, e.g. "Silk T-Shirts") with a texture, a color and a trim color, and a name. It
/// becomes an item of its own, made during play: ordered, stocked, sold, worn and put on mannequins like
/// any other, using the crate it's made from for its models.
///
/// - Making cost: worked out from the crate's cost, the texture and the colors (the player doesn't set it).
/// - The designer picks the shelf price (the store's price for it), how many crates, and whether it's a
///   Limited Drop (only that one batch is ever made) or Exclusive (only their team can order more).
/// - Demand: like the clothing it's made from, plus an Originality boost for new designs that fades, a bigger
///   boost while a Limited Drop is still in stock, and a Popularity boost that grows as it sells.
///
/// The host keeps the list and syncs it; every machine adds the designs to its ItemCatalog (ids from
/// First Id up, below the ids used for sizes).
///
/// Setup: add it to the MallManager object (it has a NetworkObject). Add textures to Textures (each with the
/// tier it unlocks with). The clothing types are every clothing crate in the shop that is a PlayerBody
/// piece when worn, so there's nothing to list.
/// </summary>
public partial class ClothingDesigns : NetworkBehaviour, ISaveable
{
    public static ClothingDesigns Instance { get; private set; }

    [Header("On / off")]
    [Tooltip("The Clothing Maker as a whole: the phone app, Design Stations and making or ordering designs. Off " +
             "for the beta (Caleb: after the beta).")]
    [SerializeField] private bool clothingMakerOn = false;

    /// <summary>Is the Clothing Maker on? (Off: no phone app, Design Stations do nothing, no designs made or ordered.)</summary>
    public static bool MakerOn => Instance != null && Instance.clothingMakerOn;

    /// <summary>Design ids are First Id + their number (below Sizes.FirstSizedId).</summary>
    public const int FirstId = 900_000;
    /// <summary>A clothing "color" (PlayerBody look) from Dye Base up is a design (Dye Base + its number).</summary>
    public const ushort DyeBase = 256;
    public const int MaxNameLength = 28;

    [Serializable]
    public class DesignTexture
    {
        public string name = "Stripes";
        public Texture2D texture;
        [Tooltip("The tier it unlocks with (a Category Unlocks category: Basic, Standard, Advanced, Luxury). Empty: " +
                 "from the start.")]
        public string tier = "Basic";
        [Tooltip("How many times it repeats across the model's UVs.")]
        public Vector2 tiling = Vector2.one;
        [Tooltip("Adds this percent to the making cost.")]
        [Min(0f)] public float costPercent = 10f;
        [Tooltip("Customers think it's worth this percent more than the plain one.")]
        public float valuePercent = 10f;
    }

    [Serializable]
    public struct Design : INetworkSerializable, IEquatable<Design>
    {
        public ushort number;        // its id is First Id + number
        public int template;         // the clothing crate it's made from
        public byte texture;         // 0 = plain, else Textures index + 1
        public byte color, trim;     // palette ids (0: the model's own; trim 0: from the main color)
        public FixedString32Bytes name;
        public ulong team;           // the designer's team
        public int cost;             // dollars to make one crate
        public bool limited, exclusive;
        public bool ordered;         // its first batch has been made (a limited drop: its only one)
        public int units, sold;      // products made and sold
        public double createdAt;     // server time

        public int Id => FirstId + number;
        public bool SoldOut => limited && ordered && sold >= units;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref number); s.SerializeValue(ref template); s.SerializeValue(ref texture);
            s.SerializeValue(ref color); s.SerializeValue(ref trim); s.SerializeValue(ref name); s.SerializeValue(ref team);
            s.SerializeValue(ref cost); s.SerializeValue(ref limited); s.SerializeValue(ref exclusive); s.SerializeValue(ref ordered);
            s.SerializeValue(ref units); s.SerializeValue(ref sold); s.SerializeValue(ref createdAt);
        }

        public bool Equals(Design o) => number == o.number && template == o.template && texture == o.texture && color == o.color &&
                                        trim == o.trim && name.Equals(o.name) && team == o.team && cost == o.cost &&
                                        limited == o.limited && exclusive == o.exclusive && ordered == o.ordered &&
                                        units == o.units && sold == o.sold && createdAt.Equals(o.createdAt);
    }

    [Header("Textures")]
    [SerializeField] private List<DesignTexture> textures = new();

    [Header("Painting (Design Station)")]
    [Tooltip("Stamps for the painter: white shapes on a transparent background (their alpha is the shape). Turn " +
             "on Read/Write in each one's import settings.")]
    [SerializeField] private List<Texture2D> stamps = new();

    [Header("Making cost (percent added to the crate's own cost)")]
    [Tooltip("Every design: the cost of making something new.")]
    [SerializeField, Min(0f)] private float designFeePercent = 10f;
    [Tooltip("Painted a color (not the model's own).")]
    [SerializeField, Min(0f)] private float paintPercent = 5f;
    [Tooltip("Trim painted its own color.")]
    [SerializeField, Min(0f)] private float trimPercent = 5f;
    [Tooltip("Each exclusive color used (main or trim).")]
    [SerializeField, Min(0f)] private float exclusiveColorPercent = 15f;

    [Header("Demand (1 = like the clothing it's made from)")]
    [Tooltip("A brand-new design: this much more wanted (0.3 = +30%), fading away.")]
    [SerializeField, Min(0f)] private float originalityBoost = 0.3f;
    [Tooltip("Minutes for the originality boost to fade to half.")]
    [SerializeField, Min(0.1f)] private float originalityHalfLifeMinutes = 20f;
    [Tooltip("A limited drop, while it's still in stock anywhere: this much more wanted (instead of the originality boost).")]
    [SerializeField, Min(0f)] private float limitedBoost = 0.75f;
    [Tooltip("Each product sold makes it this much more wanted (popular)...")]
    [SerializeField, Min(0f)] private float popularityPerSale = 0.01f;
    [Tooltip("...up to this much.")]
    [SerializeField, Min(0f)] private float maxPopularity = 0.4f;

    [Header("Limits")]
    [SerializeField, Min(1)] private int maxDesignsPerTeam = 40;
    [SerializeField, Min(1)] private int maxCratesPerBatch = 10;
    [Tooltip("Team level the Clothing Maker unlocks at.")]
    [SerializeField, Min(0)] private int unlockLevel = 20;

    public IReadOnlyList<DesignTexture> Textures => textures;
    public IReadOnlyList<Texture2D> Stamps => stamps;

    /// <summary>A painted design's picture: Paint Size x Paint Size palette ids (0 = unpainted: its background).</summary>
    public const int PaintSize = 512; // the picture wrapped round the body (DesignWrap), palette ids
    public int MaxCratesPerBatch => maxCratesPerBatch;
    public int UnlockLevel => unlockLevel;

    private NetworkList<Design> designs;
    private readonly Dictionary<int, int> indexOfId = new();   // design id → place in the list
    private readonly HashSet<int> registered = new();
    private ushort nextNumber = 1; // host

    /// <summary>The host's answer to this player's last make / order (for the app).</summary>
    public static event Action<EconomyManager.OrderResult, string> Answered;
    /// <summary>The list changed (a design was made, ordered or sold).</summary>
    public static event Action Changed;
    /// <summary>A design was added to the catalog on this machine (things showing one can now show it).</summary>
    public static event Action Added;

    private void Awake()
    {
        if (Instance == null || Instance == this) Instance = this;
        designs = new NetworkList<Design>(null, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    }

    public override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        base.OnDestroy();
    }

    public override void OnNetworkSpawn()
    {
        designs.OnListChanged += OnListChanged;
        Reindex();
        if (IsServer) NetworkManager.OnClientConnectedCallback += SendPaintingsTo;
    }

    public override void OnNetworkDespawn()
    {
        if (NetworkManager != null) NetworkManager.OnClientConnectedCallback -= SendPaintingsTo;
        designs.OnListChanged -= OnListChanged;
        painted.Clear(); packed.Clear(); incoming.Clear(); uploads.Clear();
        foreach (var t in composed.Values) if (t != null) Destroy(t);
        composed.Clear();
        composedKeys.Clear();
        var catalog = ItemCatalog.Instance;
        if (catalog != null) foreach (int id in registered) catalog.Unregister(id);
        registered.Clear();
        indexOfId.Clear();
    }

    private void OnListChanged(NetworkListEvent<Design> e)
    {
        Reindex();
        Changed?.Invoke();
    }

    // Each design in the catalog on this machine; the lookup rebuilt.
    private void Reindex()
    {
        indexOfId.Clear();
        var keep = new HashSet<int>();
        bool added = false;
        for (int i = 0; i < designs.Count; i++)
        {
            var d = designs[i];
            indexOfId[d.Id] = i;
            keep.Add(d.Id);
            if (!registered.Contains(d.Id) && Register(d)) { registered.Add(d.Id); added = true; }
            else if (registered.Contains(d.Id)) Refresh(d);
        }
        var catalog = ItemCatalog.Instance;
        registered.RemoveWhere(id =>
        {
            if (keep.Contains(id) || pending.HasValue && pending.Value.Id == id) return false;
            if (catalog != null) catalog.Unregister(id);
            return true;
        });
        if (added) Added?.Invoke();
    }

    /* ========================= LOOKING THINGS UP ========================= */

    public static bool IsDesignId(int itemId) => itemId > FirstId && itemId < Sizes.FirstSizedId;

    /// <summary>Every design (every machine).</summary>
    public int Count => designs != null ? designs.Count : 0;
    public Design this[int index] => designs[index];

    /// <summary>A design by its item id (the one being made counts too, on the host).</summary>
    public static bool TryGet(int itemId, out Design d)
    {
        d = default;
        var me = Instance;
        if (me == null || !IsDesignId(itemId)) return false;
        if (me.indexOfId.TryGetValue(itemId, out int i) && i < me.designs.Count) { d = me.designs[i]; return true; }
        if (me.pending.HasValue && me.pending.Value.Id == itemId) { d = me.pending.Value; return true; }
        return false;
    }

    /// <summary>The clothing crate a design is made from (0 if it isn't a design).</summary>
    public static int TemplateOf(int itemId) => TryGet(itemId, out var d) ? d.template : 0;

    public DesignTexture TextureOf(Design d) =>
        d.texture > 0 && d.texture <= textures.Count ? textures[d.texture - 1] : null;

    /// <summary>The clothing "color" (PlayerBody look) of a store item: its design, else its paint.</summary>
    public static ushort DyeOf(int itemId, uint paint) =>
        TryGet(itemId, out var d) ? (ushort)(DyeBase + d.number) : PaintSet.Get(paint, 0);

    /// <summary>The design a clothing "color" stands for.</summary>
    public static bool TryGetDye(ushort dye, out Design d)
    {
        d = default;
        return dye >= DyeBase && TryGet(FirstId + dye - DyeBase, out d);
    }

    /* ========================= TYPES, TEXTURES, COST ========================= */

    private static readonly List<ItemDef> templateList = new();
    private static int templateFrame = -1;

    /// <summary>
    /// The clothing that can be designed: every clothing crate in the shop that is a piece of clothing when
    /// worn (PlayerBody's pieces), in shop order.
    /// </summary>
    public static IReadOnlyList<ItemDef> Templates
    {
        get
        {
            if (templateFrame == Time.frameCount && templateList.Count > 0) return templateList;
            templateFrame = Time.frameCount;
            templateList.Clear();
            var catalog = ItemCatalog.Instance;
            if (catalog == null) return templateList;
            var clothes = PlayerBody.Clothes;
            foreach (var def in catalog.Items)
                if (IsTemplate(def, clothes)) templateList.Add(def);
            return templateList;
        }
    }

    private static bool IsTemplate(ItemDef def, IReadOnlyList<PlayerBody.Piece> clothes) =>
        def != null && def.showInShop && !def.IsDesign && def.worldNetworkPrefab != null &&
        StockContainer.IsStockCrate(def.id) && PlayerBody.PieceIn(clothes, def) >= 0;

    public static bool IsTemplate(ItemDef def) => IsTemplate(def, PlayerBody.Clothes);

    /// <summary>The category that makes it a piece of clothing (e.g. "T-Shirts"): its type's name.</summary>
    public static string TypeName(ItemDef def)
    {
        var clothes = PlayerBody.Clothes;
        int piece = PlayerBody.PieceIn(clothes, def);
        if (piece < 0) return def != null ? def.displayName : "";
        foreach (var cat in clothes[piece].categories)
            if (!string.IsNullOrEmpty(cat) && def.HasCategory(cat)) return cat;
        return clothes[piece].mesh;
    }

    /// <summary>Team level a texture unlocks at (its tier's).</summary>
    public static int TextureLevel(DesignTexture t) =>
        t == null || string.IsNullOrWhiteSpace(t.tier) ? 0 : ProgressionManager.CategoryLevel(t.tier);

    /// <summary>What making one crate of a design costs (dollars).</summary>
    public int CostOf(ItemDef template, byte texture, byte color, byte trim)
    {
        if (template == null) return 0;
        float pct = designFeePercent;
        if (texture > 0 && texture <= textures.Count && textures[texture - 1] != null) pct += textures[texture - 1].costPercent;
        if (color != 0) pct += paintPercent + (PaintPalette.IsExclusive(color) ? exclusiveColorPercent : 0f);
        if (trim != 0) pct += trimPercent + (PaintPalette.IsExclusive(trim) ? exclusiveColorPercent : 0f);
        return Mathf.Max(1, Mathf.RoundToInt(template.price * (1f + pct / 100f)));
    }

    /// <summary>What one product of a design is worth to customers (dollars).</summary>
    public float MarketPriceOf(ItemDef template, byte texture)
    {
        if (template == null) return 0f;
        float v = template.marketPrice;
        if (texture > 0 && texture <= textures.Count && textures[texture - 1] != null) v *= 1f + textures[texture - 1].valuePercent / 100f;
        return Mathf.Max(0f, v);
    }

    /// <summary>Can this team order (more of) a design? Why not, if not.</summary>
    public static bool CanOrder(ulong team, ItemDef def, out string why)
    {
        why = null;
        if (def == null || !def.IsDesign) return true;
        if (!TryGet(def.id, out var d)) { why = "That design is gone"; return false; }
        if (d.limited && d.ordered) { why = $"{def.displayName} was a limited drop: no more are being made"; return false; }
        if ((d.exclusive || d.limited) && d.team != team) { why = $"{def.displayName} is another team's exclusive"; return false; }
        return true;
    }

    /* ========================= THE CATALOG ========================= */

    // The design as an item: a copy of its crate with its own id, name, cost and worth.
    private bool Register(Design d)
    {
        var catalog = ItemCatalog.Instance;
        if (catalog == null || !catalog.TryGet(d.template, out var template)) return false;
        catalog.Register(Build(d, template));
        return true;
    }

    // Already in the catalog: its numbers kept up to date (nothing about it changes yet but sales).
    private void Refresh(Design d)
    {
        var catalog = ItemCatalog.Instance;
        if (catalog != null && catalog.TryGet(d.Id, out var def)) def.displayName = d.name.ToString();
    }

    private ItemDef Build(Design d, ItemDef template)
    {
        var def = template.Copy();
        def.id = d.Id;
        def.designOf = template.id;
        def.displayName = d.name.ToString();
        def.sizes = ItemDef.SizeSet.None; // one size
        def.showInShop = false;           // ordered from the Clothing Maker
        def.inSpecialMarket = false;
        def.specialMarketWeight = 0f;
        def.canRepaint = false;
        def.price = d.cost;
        def.marketPrice = MarketPriceOf(template, d.texture);
        def.minLevel = 0;                 // (its categories still need their tier, like the crate)
        if (!def.HasCategory("Designs")) { def.categories.Add("Designs"); def.CategoriesChanged(); }
        return def;
    }

    /* ========================= MAKING AND ORDERING ========================= */

    private Design? pending; // host: the design being made (in the catalog while its first order is tried)

    /// <summary>
    /// Make a design and order its first batch for one of your stores (Crates crates, shelf price Price
    /// Cents a product). The answer comes back through Answered.
    /// </summary>
    public void Make(int template, byte texture, byte color, byte trim, string name, int priceCents, int crates,
                     bool limited, bool exclusive, int plotId, byte[] pixels = null)
    {
        bool hasPicture = pixels != null && pixels.Length == PaintSize * PaintSize && Array.Exists(pixels, b => b != 0);
        if (hasPicture)
        {
            // The picture first, in pieces (the host keeps it for this player's next Make).
            byte[] data = Pack(pixels);
            for (int at = 0; at < data.Length; at += ChunkBytes)
            {
                int n = Mathf.Min(ChunkBytes, data.Length - at);
                var chunk = new byte[n];
                Buffer.BlockCopy(data, at, chunk, 0, n);
                UploadRpc(at, data.Length, chunk);
            }
        }
        MakeRpc(template, texture, color, trim, new FixedString32Bytes(CleanName(name)), priceCents, crates, limited, exclusive, plotId, hasPicture);
    }

    /* ========================= PAINTED PICTURES ========================= */

    private const int ChunkBytes = 1000;
    private readonly Dictionary<ushort, byte[]> painted = new();   // design number → its picture (palette ids)
    private readonly Dictionary<ushort, byte[]> packed = new();    // host: the same, compressed (to send)
    private readonly Dictionary<(ushort, int, int, int), Texture2D> composed = new(); // (design, mesh, places, submesh)
    private readonly Dictionary<ushort, List<(ushort, int, int, int)>> composedKeys = new();
    private readonly Dictionary<ushort, (byte[] data, int got)> incoming = new();
    private readonly Dictionary<ulong, (byte[] data, int got)> uploads = new(); // host: a player's picture on its way

    /// <summary>Raised when a painted design's picture has arrived on this machine.</summary>
    public static event Action PictureArrived;

    /// <summary>Is a design painted (and its picture here)?</summary>
    public bool TryGetPicture(ushort number, out byte[] pixels) => painted.TryGetValue(number, out pixels);

    public static byte[] Pack(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    // The picture again, or null if it isn't exactly one (a bad or oversized upload).
    public static byte[] Unpack(byte[] data)
    {
        try
        {
            var raw = new byte[PaintSize * PaintSize];
            using var z = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
            int got = 0, n;
            while (got < raw.Length && (n = z.Read(raw, got, raw.Length - got)) > 0) got += n;
            if (got != raw.Length || z.ReadByte() != -1) return null;
            return raw;
        }
        catch (Exception) { return null; }
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void UploadRpc(int offset, int total, byte[] chunk, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        if (!MakerOn) return;
        if (total <= 0 || total > PaintSize * PaintSize + 4096 || chunk == null || offset < 0 || offset + chunk.Length > total) return;
        if (offset == 0 || !uploads.TryGetValue(sender, out var up) || up.data.Length != total) up = (new byte[total], 0);
        Buffer.BlockCopy(chunk, 0, up.data, offset, chunk.Length);
        up.got += chunk.Length;
        uploads[sender] = up;
    }

    // Host: the picture a player just sent, checked (its colors are ones they may use on this clothing).
    private byte[] TakeUpload(ulong sender, ItemDef template, ulong team, out string why)
    {
        why = null;
        if (!uploads.TryGetValue(sender, out var up) || up.got < up.data.Length) { why = "The design's picture didn't arrive. Try again."; return null; }
        uploads.Remove(sender);
        var raw = Unpack(up.data);
        if (raw == null) { why = "The design's picture didn't arrive whole. Try again."; return null; }
        var seen = new bool[256];
        foreach (byte b in raw)
        {
            if (b == 0 || seen[b]) continue;
            seen[b] = true;
            if (!ColorRules.Allows(template, b, team, out why)) return null;
        }
        return raw;
    }

    // Host: a design's picture to every machine (or one that just joined).
    private void SendPicture(ushort number, BaseRpcTarget target)
    {
        if (!packed.TryGetValue(number, out var data)) return;
        for (int at = 0; at < data.Length; at += ChunkBytes)
        {
            int n = Mathf.Min(ChunkBytes, data.Length - at);
            var chunk = new byte[n];
            Buffer.BlockCopy(data, at, chunk, 0, n);
            PictureRpc(number, at, data.Length, chunk, target);
        }
    }

    private void SendPaintingsTo(ulong clientId)
    {
        if (!IsServer || clientId == NetworkManager.ServerClientId) return;
        foreach (var number in packed.Keys) SendPicture(number, RpcTarget.Single(clientId, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void PictureRpc(ushort number, int offset, int total, byte[] chunk, RpcParams p = default)
    {
        if (IsServer || chunk == null || total <= 0 || total > PaintSize * PaintSize + 4096 || offset < 0 || offset + chunk.Length > total) return;
        if (offset == 0 || !incoming.TryGetValue(number, out var inc) || inc.data.Length != total) inc = (new byte[total], 0);
        Buffer.BlockCopy(chunk, 0, inc.data, offset, chunk.Length);
        inc.got += chunk.Length;
        if (inc.got < total) { incoming[number] = inc; return; }
        incoming.Remove(number);
        var raw = Unpack(inc.data);
        if (raw == null) return;
        SetPicture(number, raw);
    }

    private void SetPicture(ushort number, byte[] raw)
    {
        painted[number] = raw;
        DesignShapes.Clear(); // (store stock made before its picture came: made again with it)
        if (composedKeys.TryGetValue(number, out var keys))
        {
            foreach (var k in keys) if (composed.TryGetValue(k, out var old) && old != null) Destroy(old);
            foreach (var k in keys) composed.Remove(k);
            composedKeys.Remove(number);
        }
        PictureArrived?.Invoke();
        Added?.Invoke(); // (things wearing it show it now)
    }

    /// <summary>Has this design been painted (a picture, not just a color and texture)?</summary>
    public bool HasPicture(Design d) => painted.ContainsKey(d.number);

    /// <summary>
    /// A painted design laid on one mesh (one submesh, or -1 all), for its own texture (UV0): the picture where it
    /// falls on the body (DesignWrap), the design's fabric texture and color elsewhere. Body Positions: where the
    /// mesh's vertices are on the body. Null: not painted, or the mesh can't be read.
    /// </summary>
    public Texture2D PictureFor(Design d, Mesh mesh, Vector3[] bodyPositions, int submesh)
    {
        if (!painted.TryGetValue(d.number, out var raw) || mesh == null || bodyPositions == null) return null;
        var key = (d.number, mesh.GetInstanceID(), bodyPositions.GetHashCode(), submesh);
        if (composed.TryGetValue(key, out var tex) && tex != null) return tex;
        var map = DesignWrap.MapOf(mesh, bodyPositions, submesh, PaintSize);
        if (map == null) return null;
        tex = NewPictureTexture($"Design {d.number} on {mesh.name}");
        var colors = new Color32[DesignWrap.BakeSize * DesignWrap.BakeSize];
        DesignWrap.Lay(map, raw, Background(d.texture, d.color), PaletteTable(), colors);
        tex.SetPixels32(colors);
        tex.Apply(true);
        composed[key] = tex;
        if (!composedKeys.TryGetValue(d.number, out var keys)) composedKeys[d.number] = keys = new List<(ushort, int, int, int)>();
        keys.Add(key);
        return tex;
    }

    /// <summary>A design on a worn renderer's material slot (or -1 every one), or null.</summary>
    public Texture2D PictureFor(Design d, Renderer r, int slot)
    {
        var mesh = DesignWrap.MeshOf(r);
        return PictureFor(d, mesh, DesignWrap.RestPositions(r), slot >= 0 && mesh != null && slot < mesh.subMeshCount ? slot : -1);
    }

    public static Texture2D NewPictureTexture(string name) =>
        new(DesignWrap.BakeSize, DesignWrap.BakeSize, TextureFormat.RGBA32, true) { name = name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };

    /// <summary>Palette id → color (0 and unknown: white).</summary>
    public static Color32[] PaletteTable()
    {
        var table = new Color32[256];
        for (int i = 0; i < 256; i++) table[i] = i > 0 && PaintPalette.TryGetColor((byte)i, out Color c) ? (Color32)c : new Color32(255, 255, 255, 255);
        return table;
    }

    private static bool warnedUnreadable;

    /// <summary>
    /// A design's unpainted look as a picture: its texture (repeated by its tiling) in its color, or the plain
    /// color (white for the model's own).
    /// </summary>
    public Color32[] Background(byte texture, byte color)
    {
        const int B = DesignWrap.BakeSize;
        var result = new Color32[B * B];
        Color tint = PaintPalette.TryGetColor(color, out Color c) ? c : Color.white;
        var t = texture > 0 && texture <= textures.Count ? textures[texture - 1] : null;
        if (t != null && t.texture != null && !t.texture.isReadable)
        {
            if (!warnedUnreadable) Debug.LogWarning($"[ClothingDesigns] Texture '{t.texture.name}' can't be painted on: turn on Read/Write in its import settings.", t.texture);
            warnedUnreadable = true;
            t = null;
        }
        for (int y = 0; y < B; y++)
            for (int x = 0; x < B; x++)
            {
                Color px = tint;
                if (t != null && t.texture != null)
                    px *= t.texture.GetPixelBilinear((x + 0.5f) / B * t.tiling.x, (y + 0.5f) / B * t.tiling.y);
                px.a = 1f;
                result[y * B + x] = px;
            }
        return result;
    }

    /// <summary>A picture's colors: each pixel its palette color, or the background where it's unpainted.</summary>
    public static void Compose(byte[] pixels, Color32[] background, Color32[] palette, Color32[] into)
    {
        for (int i = 0; i < pixels.Length; i++) into[i] = pixels[i] == 0 ? background[i] : palette[pixels[i]];
    }

    /// <summary>A design name as it can be sent: plain letters, numbers and punctuation, at most Max Name Length.</summary>
    public static string CleanName(string name)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in name ?? "")
            if (c >= 32 && c < 127 && sb.Length < MaxNameLength) sb.Append(c);
        return sb.ToString().Trim();
    }

    private static FixedString128Bytes Why(string why)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in why ?? "")
            if (c >= 32 && c < 127 && sb.Length < 120) sb.Append(c);
        return new FixedString128Bytes(sb.ToString());
    }

    /// <summary>Order more of a design for one of your stores.</summary>
    public void OrderMore(int designId, int crates, int plotId) => OrderMoreRpc(designId, crates, plotId);

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void MakeRpc(int template, byte texture, byte color, byte trim, FixedString32Bytes name, int priceCents, int crates,
                         bool limited, bool exclusive, int plotId, bool hasPicture, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        if (!MakerOn) return;
        var result = ServerMake(sender, template, texture, color, trim, name, priceCents, crates, limited, exclusive, plotId,
                                hasPicture, out string why);
        AnswerRpc(result, Why(why), RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
    private void OrderMoreRpc(int designId, int crates, int plotId, RpcParams p = default)
    {
        ulong sender = p.Receive.SenderClientId;
        if (!MakerOn) return;
        var result = ServerOrderMore(sender, designId, crates, plotId, out string why);
        AnswerRpc(result, Why(why), RpcTarget.Single(sender, RpcTargetUse.Temp));
    }

    [Rpc(SendTo.SpecifiedInParams)]
    private void AnswerRpc(EconomyManager.OrderResult result, FixedString128Bytes why, RpcParams p = default) =>
        Answered?.Invoke(result, why.ToString());

    private EconomyManager.OrderResult ServerMake(ulong sender, int templateId, byte texture, byte color, byte trim,
                                                  FixedString32Bytes name, int priceCents, int crates, bool limited,
                                                  bool exclusive, int plotId, bool hasPicture, out string why)
    {
        why = null;
        var catalog = ItemCatalog.Instance;
        var eco = EconomyManager.Instance;
        ulong team = MallManager.GetTeamOf(sender);
        if (catalog == null || eco == null) return EconomyManager.OrderResult.UnknownItem;
        if (ProgressionManager.LevelOf(team) < unlockLevel) { why = $"The Clothing Maker unlocks at level {unlockLevel}."; return EconomyManager.OrderResult.LevelTooLow; }
        if (!catalog.TryGet(templateId, out var template) || !IsTemplate(template)) { why = "That can't be designed."; return EconomyManager.OrderResult.UnknownItem; }
        if (!ProgressionManager.CanOrder(team, template)) { why = $"{template.displayName} isn't unlocked yet."; return EconomyManager.OrderResult.LevelTooLow; }
        if (texture > textures.Count || texture > 0 && (textures[texture - 1] == null || ProgressionManager.LevelOf(team) < TextureLevel(textures[texture - 1])))
        { why = "That texture isn't unlocked yet."; return EconomyManager.OrderResult.LevelTooLow; }
        if (!ColorRules.Allows(template, color, team, out why) || !ColorRules.Allows(template, trim, team, out why))
            return EconomyManager.OrderResult.LevelTooLow;
        if (crates < 1 || crates > maxCratesPerBatch) return EconomyManager.OrderResult.BadQuantity;
        int mine = 0;
        for (int i = 0; i < designs.Count; i++) if (designs[i].team == team) mine++;
        if (mine >= maxDesignsPerTeam) { why = $"Your team has {maxDesignsPerTeam} designs already."; return EconomyManager.OrderResult.BadQuantity; }
        while (nextNumber < ushort.MaxValue && indexOfId.ContainsKey(FirstId + nextNumber)) nextNumber++;
        if (nextNumber >= ushort.MaxValue || FirstId + nextNumber >= Sizes.FirstSizedId) { why = "No room for more designs."; return EconomyManager.OrderResult.BadQuantity; }
        byte[] picture = null;
        if (hasPicture && (picture = TakeUpload(sender, template, team, out why)) == null) return EconomyManager.OrderResult.BadQuantity;

        string n = name.ToString().Trim();
        if (n.Length == 0) n = $"{TypeName(template)} #{nextNumber}";
        var d = new Design
        {
            number = nextNumber, template = templateId, texture = texture, color = color, trim = trim,
            name = new FixedString32Bytes(n), team = team, cost = CostOf(template, texture, color, trim),
            limited = limited, exclusive = exclusive || limited, createdAt = NetworkManager.ServerTime.Time,
        };

        // In the catalog while its first batch is ordered (the order checks it like any item).
        pending = d;
        catalog.Register(Build(d, template));
        var result = eco.ServerTryOrder(sender, plotId, new[] { d.Id }, new[] { crates }, -1f);
        pending = null;
        if (result != EconomyManager.OrderResult.Ordered)
        {
            catalog.Unregister(d.Id);
            return result;
        }

        nextNumber++;
        if (picture != null)
        {
            // Its picture: kept here, and sent to everyone (players joining later get it as they join).
            packed[d.number] = Pack(picture);
            SetPicture(d.number, picture);
            SendPicture(d.number, RpcTarget.NotServer);
        }
        d.ordered = true;
        d.units = crates * Mathf.Max(1, StockContainer.GetUnitsPerCrate(d.Id));
        designs.Add(d); // (registers it for good: Reindex)
        SetShelfPrice(plotId, d.Id, priceCents);
        if (NotificationManager.Instance != null)
            NotificationManager.Instance.ServerNotifyTeamText(team, limited ? "Limited drop ordered" : "New design ordered",
                $"{n}: {crates} crate{(crates == 1 ? "" : "s")} on the way.");
        return result;
    }

    private EconomyManager.OrderResult ServerOrderMore(ulong sender, int designId, int crates, int plotId, out string why)
    {
        why = null;
        var eco = EconomyManager.Instance;
        if (eco == null || !indexOfId.TryGetValue(designId, out int i)) { why = "That design is gone."; return EconomyManager.OrderResult.UnknownItem; }
        if (crates < 1 || crates > maxCratesPerBatch) return EconomyManager.OrderResult.BadQuantity;
        ulong team = MallManager.GetTeamOf(sender);
        if (ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(designId, out var def) && !CanOrder(team, def, out why))
            return EconomyManager.OrderResult.NotYourDesign;
        var result = eco.ServerTryOrder(sender, plotId, new[] { designId }, new[] { crates }, -1f);
        if (result != EconomyManager.OrderResult.Ordered) return result;
        var d = designs[i];
        d.ordered = true;
        d.units += crates * Mathf.Max(1, StockContainer.GetUnitsPerCrate(designId));
        designs[i] = d;
        return result;
    }

    // The store's price for it (Set For All), so the stock goes up priced.
    private static void SetShelfPrice(int plotId, int itemId, int cents)
    {
        if (cents <= 0 || MallManager.Instance == null || !MallManager.Instance.TryGetPlot(plotId, out var plot)) return;
        plot.ServerSetStorePrice(itemId, false, cents);
    }

    /* ========================= SALES AND DEMAND ========================= */

    /// <summary>Host: products of an item were sold (counts toward a design's popularity).</summary>
    public void ServerSold(int itemId, int products)
    {
        if (!IsServer || products <= 0 || !indexOfId.TryGetValue(itemId, out int i)) return;
        var d = designs[i];
        d.sold += products;
        designs[i] = d;
    }

    /// <summary>How much more customers want an item for being a design (1 = not at all, or not a design).</summary>
    public static float DemandBoost(int itemId)
    {
        var me = Instance;
        if (me == null || !TryGet(itemId, out var d)) return 1f;
        float fresh;
        if (d.limited && !d.SoldOut) fresh = me.limitedBoost;
        else
        {
            double now = me.NetworkManager != null && me.IsSpawned ? me.NetworkManager.ServerTime.Time : d.createdAt;
            float minutes = (float)Math.Max(0d, now - d.createdAt) / 60f;
            fresh = me.originalityBoost * Mathf.Pow(0.5f, minutes / me.originalityHalfLifeMinutes);
        }
        float popular = Mathf.Min(me.maxPopularity, d.sold * me.popularityPerSale);
        return (1f + fresh) * (1f + popular);
    }

    /* ========================= LOOKS ========================= */

    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color");
    private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap"), MainTexId = Shader.PropertyToID("_MainTex");
    private static readonly int BaseMapStId = Shader.PropertyToID("_BaseMap_ST"), MainTexStId = Shader.PropertyToID("_MainTex_ST");
    private static MaterialPropertyBlock block, empty;

    /// <summary>Take any paint or design look off a renderer (back to its own materials).</summary>
    public static void ClearLook(Renderer r)
    {
        if (r == null) return;
        empty ??= new MaterialPropertyBlock();
        int n = r.sharedMaterials.Length;
        for (int i = 0; i < n; i++) r.SetPropertyBlock(empty, i);
    }

    // A painted design's picture on every material of a renderer (its colors baked in: nothing tinted).
    private static void SetPicture(Renderer r, Texture picture, int slot = -1)
    {
        if (r == null) return;
        block ??= new MaterialPropertyBlock();
        int n = r.sharedMaterials.Length;
        var st = new Vector4(1f, 1f, 0f, 0f);
        for (int i = 0; i < n; i++)
        {
            if (slot >= 0 && i != slot) continue;
            block.Clear();
            block.SetColor(BaseColorId, Color.white); block.SetColor(ColorId, Color.white);
            block.SetTexture(BaseMapId, picture); block.SetTexture(MainTexId, picture);
            block.SetVector(BaseMapStId, st); block.SetVector(MainTexStId, st);
            r.SetPropertyBlock(block, i);
        }
    }

    // A color and texture on every material of a renderer (null color: the material's own).
    private static void SetLook(Renderer r, Color? color, DesignTexture tex, int slot = -1)
    {
        if (r == null) return;
        block ??= new MaterialPropertyBlock();
        int n = r.sharedMaterials.Length;
        for (int i = 0; i < n; i++)
        {
            if (slot >= 0 && i != slot) continue;
            block.Clear();
            if (color.HasValue) { block.SetColor(BaseColorId, color.Value); block.SetColor(ColorId, color.Value); }
            if (tex != null && tex.texture != null)
            {
                var st = new Vector4(tex.tiling.x, tex.tiling.y, 0f, 0f);
                block.SetTexture(BaseMapId, tex.texture); block.SetTexture(MainTexId, tex.texture);
                block.SetVector(BaseMapStId, st); block.SetVector(MainTexStId, st);
            }
            r.SetPropertyBlock(block, i);
        }
    }

    /// <summary>
    /// One mesh of a worn piece in a design: the main one its color and texture, the trim its trim. Slot: just that
    /// material of the mesh (a mesh with several), or -1 every one.
    /// </summary>
    public static void DressPiece(Renderer r, PlayerBody.Piece p, PlayerBody.MeshRole role, Design d, int slot = -1)
    {
        bool hasMain = PaintPalette.TryGetColor(d.color, out Color main);
        var tex = Instance != null ? Instance.TextureOf(d) : null;
        switch (role)
        {
            case PlayerBody.MeshRole.Main:
                // Painted at a Design Station: its picture (drawn on these same meshes, so it lines up).
                var picture = Instance != null ? Instance.PictureFor(d, r, slot) : null;
                if (picture != null) SetPicture(r, picture, slot);
                else SetLook(r, hasMain ? main : (Color?)null, tex, slot);
                break;
            case PlayerBody.MeshRole.Trim:
                if (d.trim != 0 && PaintPalette.TryGetColor(d.trim, out Color trim)) SetLook(r, trim, null, slot);
                else if (hasMain && p.trim != PlayerBody.TrimStyle.OwnColor) SetLook(r, PlayerBody.TrimColor(p, main), null, slot);
                break;
        }
    }

    /// <summary>
    /// A model in a design (stock that isn't batched): what its PaintParts paint (all of it, without any) in the
    /// design's color and texture, trim materials in its trim color; the rest (a hanger) as it is.
    /// </summary>
    public static void DressModel(GameObject go, int itemId, GameObject prefab = null)
    {
        if (go == null || !TryGet(itemId, out var d)) return;
        bool hasMain = PaintPalette.TryGetColor(d.color, out Color main);
        var tex = Instance != null ? Instance.TextureOf(d) : null;
        var targets = PaintParts.TargetsInCopy(prefab != null ? prefab : go, go);
        Color trim = TrimOf(d, main);
        foreach (var r in go.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (targets != null && !targets.Contains((r, -1)) && !targets.Contains((r, i))) continue;
                bool isTrim = mats[i] != null && mats[i].name.IndexOf("trim", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isTrim) { if (hasMain || d.trim != 0) SetLook(r, trim, null, i); }
                else
                {
                    var picture = ShelfPicture(d, itemId, DesignWrap.MeshOf(r), mats.Length > 1 ? i : -1);
                    if (picture != null) SetPicture(r, picture, i);
                    else SetLook(r, hasMain ? main : (Color?)null, tex, i);
                }
            }
        }
    }

    /// <summary>
    /// A painted design on a store model (hanging or folded): its places on the body borrowed from the worn mesh of
    /// the same clothing (it has to be made from it: the same vertices). Null: not painted, or no match.
    /// </summary>
    private static Texture2D ShelfPicture(Design d, int itemId, Mesh mesh, int submesh)
    {
        if (Instance == null || mesh == null || !Instance.HasPicture(d)) return null;
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemId, out var def)) return null;
        var places = DesignWrap.BorrowedPositions(mesh, PlayerBody.PieceIn(PlayerBody.Clothes, def));
        return places != null ? Instance.PictureFor(d, mesh, places, submesh) : null;
    }

    // A design's trim color: its own, else its main color a shade darker.
    private static Color TrimOf(Design d, Color main) =>
        d.trim != 0 && PaintPalette.TryGetColor(d.trim, out Color t) ? t : Color.Lerp(main, Color.black, 0.25f);

    private static readonly Dictionary<(Material, int), Material> DesignMaterials = new();
    private static readonly Dictionary<(Material, int, int), Material> PictureMaterials = new();
    private static readonly Dictionary<(List<StockBatcher.PartShape>, int), List<StockBatcher.PartShape>> DesignShapes = new();

    /// <summary>Batched stock: the shape's parts in a design's color and texture (cached).</summary>
    public static List<StockBatcher.PartShape> ShapeFor(List<StockBatcher.PartShape> shape, int itemId)
    {
        if (shape == null || !TryGet(itemId, out var d)) return shape;
        if (DesignShapes.TryGetValue((shape, itemId), out var done)) return done;
        bool hasMain = PaintPalette.TryGetColor(d.color, out Color main);
        var tex = Instance != null ? Instance.TextureOf(d) : null;
        if (!hasMain && (tex == null || tex.texture == null) && (Instance == null || !Instance.HasPicture(d))) return shape;
        done = new List<StockBatcher.PartShape>(shape.Count);
        Color trim = TrimOf(d, main);
        foreach (var p in shape)
        {
            if (!p.paintable) { done.Add(p); continue; } // (a hanger: its own colors)
            if (p.trim)
            {
                if (!DesignMaterials.TryGetValue((p.material, -itemId), out var tm) || tm == null)
                {
                    tm = new Material(p.material) { name = p.material.name + " (design " + d.number + " trim)", enableInstancing = true };
                    if (hasMain || d.trim != 0)
                    {
                        if (tm.HasProperty(BaseColorId)) tm.SetColor(BaseColorId, trim);
                        if (tm.HasProperty(ColorId)) tm.SetColor(ColorId, trim);
                    }
                    DesignMaterials[(p.material, -itemId)] = tm;
                }
                done.Add(p.With(tm));
                continue;
            }
            var picture = ShelfPicture(d, itemId, p.mesh, p.submesh);
            if (picture != null)
            {
                // Painted: the picture laid on this mesh (its own material per mesh).
                var pk = (p.material, itemId * 1000 + p.submesh, p.mesh.GetInstanceID());
                if (!PictureMaterials.TryGetValue(pk, out var pm) || pm == null)
                {
                    pm = new Material(p.material) { name = p.material.name + " (design " + d.number + " picture)", enableInstancing = true };
                    if (pm.HasProperty(BaseColorId)) pm.SetColor(BaseColorId, Color.white);
                    if (pm.HasProperty(ColorId)) pm.SetColor(ColorId, Color.white);
                    if (pm.HasProperty(BaseMapId)) { pm.SetTexture(BaseMapId, picture); pm.SetTextureScale(BaseMapId, Vector2.one); }
                    if (pm.HasProperty(MainTexId)) { pm.SetTexture(MainTexId, picture); pm.SetTextureScale(MainTexId, Vector2.one); }
                    PictureMaterials[pk] = pm;
                }
                done.Add(p.With(pm));
                continue;
            }
            if (!DesignMaterials.TryGetValue((p.material, itemId), out var m) || m == null)
            {
                m = new Material(p.material) { name = p.material.name + " (design " + d.number + ")", enableInstancing = true };
                if (hasMain)
                {
                    if (m.HasProperty(BaseColorId)) m.SetColor(BaseColorId, main);
                    if (m.HasProperty(ColorId)) m.SetColor(ColorId, main);
                }
                if (tex != null && tex.texture != null)
                {
                    if (m.HasProperty(BaseMapId)) { m.SetTexture(BaseMapId, tex.texture); m.SetTextureScale(BaseMapId, tex.tiling); }
                    if (m.HasProperty(MainTexId)) { m.SetTexture(MainTexId, tex.texture); m.SetTextureScale(MainTexId, tex.tiling); }
                }
                DesignMaterials[(p.material, itemId)] = m;
            }
            done.Add(p.With(m));
        }
        DesignShapes[(shape, itemId)] = done;
        return done;
    }
}
