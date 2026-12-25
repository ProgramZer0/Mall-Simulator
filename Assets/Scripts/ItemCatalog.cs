using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

public class ItemCatalog : MonoBehaviour
{
    public static ItemCatalog Instance { get; private set; }
    [Tooltip("Items whose entry is on their prefab (ItemData). Filled by Tools > Mall Sim > Items > Update " +
             "Item Catalog (and before Play); no need to edit by hand. The shop lists them in this order.")]
    [SerializeField] private List<ItemData> itemPrefabs = new();
    [Tooltip("Older items set up here instead of on their prefab. Tools > Mall Sim > Items > Move Catalog " +
             "Items Onto Prefabs moves them over.")]
    [SerializeField] private List<ItemDef> items = new();

    /// <summary>An item replaced by another in an update: saves holding the old one get the new one.</summary>
    [System.Serializable]
    public struct ItemRename
    {
        [Tooltip("The id of the item that was replaced (or taken out).")]
        public int oldId;
        [Tooltip("The id of the item that replaces it.")]
        public int newId;
        [Tooltip("For you: what changed (\"Silk Tee remade as Silk T-Shirt\").")]
        public string note;
    }

    [Header("Saves across updates")]
    [Tooltip("Items replaced in an update: a save holding the old id gets the new item instead (its stock, price " +
             "tags, orders, what players hold...), so it isn't refunded as gone. Sizes follow their item. A chain " +
             "(A → B, then B → C) is followed to the end. Never reuse an old id for a different item.")]
    [SerializeField] private List<ItemRename> renamedItems = new();

    [Header("Default Item Sounds")]
    [Tooltip("Used for any item that doesn't set its own Pickup Clip.")]
    [SerializeField] private AudioClip defaultPickupClip;
    [Tooltip("Used for any item that doesn't set its own Place Clip.")]
    [SerializeField] private AudioClip defaultPlaceClip;

    public AudioClip DefaultPickupClip => defaultPickupClip;

    [Header("Default Shipment Box")]
    [Tooltip("Box delivered for items that don't set their own Shipment Prefab. Needs a NetworkObject, " +
             "ItemPickupNet and ShipmentPackage, and must be in the NetworkManager's prefab list.")]
    [SerializeField] private NetworkObject defaultShipmentPrefab;

    public NetworkObject DefaultShipmentPrefab => defaultShipmentPrefab;

    // The highest item id ever given (Update Item Catalog). New items start above it, so a removed item's id is
    // never given to a different item (saves would load the new item as the old one).
    [SerializeField, HideInInspector] private int highestIdGiven;
#if UNITY_EDITOR
    public int HighestIdGiven { get => highestIdGiven; set => highestIdGiven = value; }
#endif

    /// <summary>What items of one size class use unless they set their own.</summary>
    [System.Serializable]
    public struct SizeDefaults
    {
        [Tooltip("Held in the player's hand (no NetworkObject needed).")]
        public GameObject hand;
        [Tooltip("The box it's delivered in (NetworkObject + ItemPickupNet + ShipmentPackage, in the network prefab list).")]
        public NetworkObject shipment;
    }

    [Header("Defaults by size (an item's Size Class)")]
    [Tooltip("Filled in by Update Item Catalog from prefabs named handSmall / shipmentSmall if left empty.")]
    [SerializeField] private SizeDefaults small;
    [Tooltip("Filled in by Update Item Catalog from prefabs named handMed / shipmentMed if left empty.")]
    [SerializeField] private SizeDefaults medium;
    [Tooltip("Filled in by Update Item Catalog from prefabs named handLrg / shipmentLrg if left empty.")]
    [SerializeField] private SizeDefaults large;
    [Tooltip("Filled in by Update Item Catalog from prefabs named handMisc / shipmentMisc if left empty.")]
    [SerializeField] private SizeDefaults misc;

    /// <summary>The defaults for a size class (empty for Auto).</summary>
    public SizeDefaults DefaultsFor(ItemDef.SizeClass size) => size switch
    {
        ItemDef.SizeClass.Small => small,
        ItemDef.SizeClass.Medium => medium,
        ItemDef.SizeClass.Large => large,
        ItemDef.SizeClass.Misc => misc,
        _ => default,
    };

    [Header("Debug")]
    [Tooltip("Log picking up, placing, stocking and sizes to the Console (see ItemDebug).")]
    [SerializeField] private bool debugItemLogs = true;
    public AudioClip DefaultPlaceClip => defaultPlaceClip;

    private Dictionary<int, ItemDef> map;
    private readonly Dictionary<int, List<ItemDef>> sizesOf = new();

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        ItemDebug.On = debugItemLogs;
        BuildAll();
        map = new Dictionary<int, ItemDef>();
        foreach (var it in all)
        {
            if (it == null) continue;
            if (it.id >= Sizes.FirstSizedId)
                Debug.LogWarning($"[ItemCatalog] '{it.displayName}' has id {it.id}: ids from {Sizes.FirstSizedId} up are " +
                                 "used for sizes. Give it a smaller one.");
            map[it.id] = it;
        }
        // Each size of a sized item is its own item (own id, price, stock, price tag), made here.
        foreach (var it in all)
        {
            if (it == null || it.sizes == ItemDef.SizeSet.None) continue;
            var list = new List<ItemDef>();
            for (int i = 0; i < Sizes.Count(it.sizes); i++)
            {
                var v = it.MakeSize(i);
                map[v.id] = v;
                list.Add(v);
            }
            sizesOf[it.id] = list;
            if (ItemDebug.On)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var v in list) sb.Append($"  {v.id} {v.SizeName} ${v.price} (market ${v.marketPrice:0.00})\n");
                ItemDebug.Log($"Sizes for '{it.displayName}' ({it.id}, {it.sizes}, step {it.sizePriceStep:P0}):\n{sb}");
            }
        }
    }

    // Every item: those set up on their prefabs (copies of their ItemData, with the prefab as the world
    // prefab), then the older ones listed here. A repeated id keeps the first.
    private List<ItemDef> all;

    private void BuildAll()
    {
        all = new List<ItemDef>();
        var seen = new HashSet<int>();
        foreach (var data in itemPrefabs)
        {
            if (data == null || data.item == null) continue;
            if (data.item.id <= 0)
            {
                Debug.LogWarning($"[ItemCatalog] '{data.name}' has no id yet: run Tools > Mall Sim > Items > Update Item Catalog.", data);
                continue;
            }
            var def = data.item.Copy();
            def.worldNetworkPrefab = data.GetComponent<NetworkObject>();
            if (!seen.Add(def.id))
            {
                Debug.LogWarning($"[ItemCatalog] '{data.name}' repeats id {def.id}: left out. Run Update Item Catalog.", data);
                continue;
            }
            all.Add(def);
        }
        foreach (var it in items)
        {
            if (it == null) continue;
            if (!seen.Add(it.id))
            {
                Debug.LogWarning($"[ItemCatalog] '{it.displayName}' (listed on the catalog) repeats id {it.id}: left out.", this);
                continue;
            }
            all.Add(it);
        }
    }

    /// <summary>
    /// The id an item from a save has now: followed through Renamed Items (a size: its item renamed, same size).
    /// Not renamed: the same id.
    /// </summary>
    public int Renamed(int id)
    {
        if (id == 0 || renamedItems == null || renamedItems.Count == 0) return id;
        if (Sizes.TrySplit(id, out int baseId, out int index))
        {
            int to = Renamed(baseId);
            return to != baseId ? Sizes.SizedId(to, index) : id;
        }
        for (int hops = 0; hops < 16; hops++) // (a loop in the list can't hang the game)
        {
            int next = id;
            foreach (var r in renamedItems) if (r.oldId == id && r.newId > 0) { next = r.newId; break; }
            if (next == id) break;
            id = next;
        }
        return id;
    }

    public bool TryGet(int id, out ItemDef def)
    {
        if (map == null) { def = null; return false; }
        return map.TryGetValue(id, out def);
    }

    /// <summary>
    /// Add an item made during play (a Clothing Maker design). It can be looked up by id like any other, but
    /// isn't in Items (the shop's list).
    /// </summary>
    public void Register(ItemDef def)
    {
        if (def == null) return;
        map ??= new Dictionary<int, ItemDef>();
        map[def.id] = def;
    }

    /// <summary>Take out an item added with Register.</summary>
    public void Unregister(int id)
    {
        if (map != null && ClothingDesigns.IsDesignId(id)) map.Remove(id);
    }

    /// <summary>A sized item's sizes, smallest first (null if it has none).</summary>
    public IReadOnlyList<ItemDef> GetSizes(int itemId)
    {
        int baseId = TryGet(itemId, out var def) ? def.BaseId : itemId;
        return sizesOf.TryGetValue(baseId, out var list) ? list : null;
    }

#if UNITY_EDITOR
    // Items used to have one Category; move it into Categories so nothing set up is lost.
    private void OnValidate()
    {
        all = null; // rebuilt from the lists next time it's asked
        if (items == null) return;
        bool changed = false;
        foreach (var it in items)
        {
            if (it == null) continue;
            if (it.MigrateCategory()) changed = true;
            it.CategoriesChanged();
        }
        if (changed) UnityEditor.EditorUtility.SetDirty(this);
    }
#endif

    /// <summary>Every item in the catalog, in the order listed (the shop shows them in this order).</summary>
    public IReadOnlyList<ItemDef> Items
    {
        get
        {
            if (all == null) BuildAll();
            return all;
        }
    }
}

[System.Serializable]
public class ItemDef
{
    public int id;
    public string displayName;
    [Tooltip("Held in the player's hand. Empty: the ItemCatalog's default for its Size Class.")]
    public GameObject handVisualPrefab;
    public NetworkObject worldNetworkPrefab;

    public enum SizeClass { Auto, Small, Medium, Large, Misc }
    [Tooltip("Picks the default hand model and delivery box (ItemCatalog → Defaults by size). Auto: set from the " +
             "prefab's folder (Small / Med / Lrg / Misc) by Update Item Catalog.")]
    public SizeClass sizeClass = SizeClass.Auto;

    [Tooltip("Hung on a wall, it faces into the wall (its model's front is the other way round): tick to turn it " +
             "round. R still flips it when placing.")]
    public bool wallFacesOtherWay;
    [Tooltip("On shelves, only one layer: its products are never stacked on top of each other (perfume, bottles).")]
    public bool noStacking;
    [Tooltip("Can be painted with the paint brush once it's bought and placed. Off: it keeps the color it was " +
             "ordered in. (Stock never can.)")]
    public bool canRepaint = true;

    /// <summary>What's held in the hand: its own, else its size's default.</summary>
    public GameObject HandVisualPrefab
    {
        get
        {
            if (handVisualPrefab != null) return handVisualPrefab;
            var catalog = ItemCatalog.Instance;
            return catalog != null ? catalog.DefaultsFor(sizeClass).hand : null;
        }
    }

    [Header("Buying")]
    [Tooltip("List this item in the shop monitor's buy menu.")]
    public bool showInShop = true;
    [Tooltip("Picture shown in the buy menu.")]
    public Sprite icon;
    [Tooltip("Groups like Shelves, Products, Decor, Clothing. An item can be in several. Events target them, " +
             "and the buy menu search matches them as well as the name.")]
    public List<string> categories = new();
    [Tooltip("Old single category; it's moved into Categories automatically.")]
    [HideInInspector] public string category;

    [System.NonSerialized] private HashSet<string> categorySet;

    /// <summary>Is the item in this category (not case sensitive)? Quick: a set built once.</summary>
    public bool HasCategory(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (categorySet == null)
        {
            categorySet = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var c in Categories) categorySet.Add(c);
        }
        return categorySet.Contains(name.Trim());
    }

    /// <summary>Every category (including an old single Category not moved over yet).</summary>
    public IEnumerable<string> Categories
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(category)) yield return category.Trim();
            if (categories == null) yield break;
            foreach (var c in categories)
                if (!string.IsNullOrWhiteSpace(c)) yield return c.Trim();
        }
    }

    /// <summary>Forget the cached category set (after editing Categories).</summary>
    public void CategoriesChanged() => categorySet = null;

    /// <summary>Editor: move an old single Category into Categories. True if anything changed.</summary>
    public bool MigrateCategory()
    {
        if (string.IsNullOrWhiteSpace(category)) return false;
        categories ??= new List<string>();
        bool have = false;
        foreach (var c in categories)
            if (string.Equals(c?.Trim(), category.Trim(), System.StringComparison.OrdinalIgnoreCase)) have = true;
        if (!have) categories.Insert(0, category.Trim());
        category = null;
        categorySet = null;
        return true;
    }
    [Tooltip("Cost of one when ordered.")]
    public int price = 10;

    public enum SizeSet { None, Clothing, Shoes }
    [Tooltip("Clothing: XS to XXL. Shoes: 4 to 12. Each size becomes its own item (own stock and price tag); " +
             "the shop shows this item once and asks which sizes.")]
    public SizeSet sizes = SizeSet.None;
    [Tooltip("Each size up from the middle (M, or 8) costs this much more, each size down this much less " +
             "(0.03 = 3%). Market price too.")]
    [Range(0f, 0.25f)] public float sizePriceStep = 0.03f;

    /// <summary>A Clothing Maker design: the clothing crate it's made from (0 for anything else).</summary>
    [System.NonSerialized] public int designOf;
    public bool IsDesign => designOf != 0;
    /// <summary>The id its world prefab's ItemPickupNet has (a size's item, a design's crate, else its own).</summary>
    public int PrefabItemId => IsDesign ? designOf : BaseId;

    [System.NonSerialized] private ItemDef sizeOf;   // a size: the item it's a size of
    [System.NonSerialized] private int sizeIndex = -1;

    /// <summary>The item this is a size of (itself if it isn't a size).</summary>
    public ItemDef BaseDef => sizeOf ?? this;
    public int BaseId => BaseDef.id;
    public bool IsSize => sizeOf != null;
    /// <summary>Which size (0 = smallest), -1 if it isn't a size.</summary>
    public int SizeIndex => sizeIndex;
    public string SizeName => IsSize ? Sizes.Name(sizeOf.sizes, sizeIndex) : "";

    /// <summary>A copy of this entry (the catalog uses copies of what's on prefabs, so play never changes them).</summary>
    public ItemDef Copy()
    {
        var c = (ItemDef)MemberwiseClone();
        c.categories = categories != null ? new List<string>(categories) : new List<string>();
        c.categorySet = null;
        c.ghostTemplate = null;
        c.localBoundsComputed = false;
        c.sizeOf = null;
        c.sizeIndex = -1;
        return c;
    }

    /// <summary>One size of this item (ItemCatalog makes them).</summary>
    public ItemDef MakeSize(int index)
    {
        var v = (ItemDef)MemberwiseClone();
        v.sizeOf = this;
        v.sizeIndex = index;
        v.id = Sizes.SizedId(id, index);
        v.displayName = $"{displayName} ({Sizes.Name(sizes, index)})";
        v.showInShop = false; // the shop lists the item once
        float scale = 1f + sizePriceStep * (index - Sizes.Middle(sizes));
        v.price = Mathf.Max(1, Mathf.RoundToInt(price * scale));
        v.marketPrice = marketPrice * scale;
        v.categorySet = null;
        v.ghostTemplate = null;
        return v;
    }
    [Tooltip("Team level needed to order it (0 or 1 = from the start). Shown locked in the shop until then.")]
    [Min(0)] public int minLevel = 0;
    [Tooltip("Can come up in the special market even though it's not in the shop (Show In Shop off): a " +
             "market-only item. Shop items can always come up there.")]
    public bool inSpecialMarket = false;
    [Tooltip("How often it comes up as a special market deal, compared with other items (0 = never).")]
    [Min(0f)] public float specialMarketWeight = 1f;

    /// <summary>Can it come up in the special market? (In the shop, or ticked In Special Market.)</summary>
    public bool CanBeInSpecialMarket => (showInShop || inSpecialMarket) && specialMarketWeight > 0f;
    [Tooltip("How rare it is. Customers who love exotic things are drawn to rarer items.")]
    public Rarity rarity = Rarity.Common;

    public enum Rarity { Common, Uncommon, Rare, Exotic }
    [Tooltip("What one is really worth to customers, in dollars (cents allowed, e.g. 24.99). Not shown to the " +
             "player: their prices are judged against it (and it'll move with events and seasons). For stock " +
             "crates this is per product (one shirt), not the whole crate.")]
    public float marketPrice = 0f;
    [Header("Colors")]
    [Tooltip("Only these colors (Original always can). Empty: its categories' (PaintPalette → Limits), else any " +
             "color that isn't Exclusive. Its franchise's colors are always extra. Exclusive colors listed here can be used.")]
    [PaletteColor] public List<string> colors = new();
    [Tooltip("How each color suits this item with customers (a white washing machine +, a green one -). Colors " +
             "not listed: neutral. Adds to each customer's own color taste.")]
    public List<ColorTaste> colorTastes = new();

    [Header("Delivery")]
    [Tooltip("Default seconds from ordering until it arrives (used when the order doesn't give its own time).")]
    public float deliverySeconds = 30f;
    [Tooltip("What arrives at the shipment area: a box (NetworkObject + ItemPickupNet + ShipmentPackage). " +
             "Picking it up gives you this item; placing it puts down the real item. Empty = the catalog's " +
             "box for its Size Class, else its default box (or, if that's empty too, the item itself).")]
    public NetworkObject shipmentPrefab;

    /// <summary>Market value of one (one product, for stock crates), in cents. 0 = not set.</summary>
    public int MarketPriceCents => Mathf.Max(0, Mathf.RoundToInt(marketPrice * 100f));

    /// <summary>The object to deliver for this item.</summary>
    public NetworkObject GetShipmentPrefab()
    {
        if (shipmentPrefab != null) return shipmentPrefab;
        var catalog = ItemCatalog.Instance;
        if (catalog != null)
        {
            var bySize = catalog.DefaultsFor(sizeClass).shipment;
            if (bySize != null) return bySize;
            if (catalog.DefaultShipmentPrefab != null) return catalog.DefaultShipmentPrefab;
        }
        return worldNetworkPrefab;
    }

    [Header("Sounds (leave empty to use the catalog defaults)")]
    public AudioClip pickupClip;
    public AudioClip placeClip;

    public AudioClip PickupClip => pickupClip != null ? pickupClip
        : ItemCatalog.Instance != null ? ItemCatalog.Instance.DefaultPickupClip : null;
    public AudioClip PlaceClip => placeClip != null ? placeClip
        : ItemCatalog.Instance != null ? ItemCatalog.Instance.DefaultPlaceClip : null;

    [System.NonSerialized] private GameObject ghostTemplate;
    [System.NonSerialized] private bool localBoundsComputed;
    [System.NonSerialized] private Bounds localBounds;

    /// <summary>Physical size of the world prefab in its own local space (cached).</summary>
    public Bounds LocalBounds
    {
        get
        {
            if (sizeOf != null) return sizeOf.LocalBounds; // same model
            if (!localBoundsComputed && worldNetworkPrefab != null)
            {
                localBounds = PlacementCheck.ComputeLocalBounds(worldNetworkPrefab.gameObject);
                localBoundsComputed = true;
            }
            return localBounds;
        }
    }

    /// <summary>
    /// Inactive, transparent, component-stripped copy of the world prefab.
    /// Built once per item and reused; Instantiate it to show a preview.
    /// </summary>
    public GameObject GetGhostPrefab()
    {
        if (sizeOf != null) return sizeOf.GetGhostPrefab(); // one per model, not per size
        if (ghostTemplate != null) return ghostTemplate;
        if (worldNetworkPrefab == null) return null;

        // Starting opacity only; PlayerInteractInput sets the real per-ghost opacity.
        ghostTemplate = GhostBuilder.BuildTemplate(worldNetworkPrefab.gameObject, 0.45f);
        return ghostTemplate;
    }
}
/// <summary>
/// Clothing and shoe sizes. A size of an item is its own item: id FirstSizedId + item id * 16 + size.
/// </summary>
public static class Sizes
{
    public const int FirstSizedId = 1_000_000;
    private static readonly string[] Clothing = { "XS", "S", "M", "L", "XL", "XXL" };
    private static readonly string[] Shoes = { "4", "5", "6", "7", "8", "9", "10", "11", "12" };

    public static int Count(ItemDef.SizeSet set) => Names(set).Length;
    /// <summary>The size priced as the item itself (M, 8).</summary>
    public static int Middle(ItemDef.SizeSet set) => set == ItemDef.SizeSet.Clothing ? 2 : set == ItemDef.SizeSet.Shoes ? 4 : 0;
    public static string Name(ItemDef.SizeSet set, int index)
    {
        var names = Names(set);
        return index >= 0 && index < names.Length ? names[index] : "";
    }

    public static int SizedId(int itemId, int index) => FirstSizedId + itemId * 16 + index;

    /// <summary>Is this a size's id? Gives the item it's a size of and which size.</summary>
    public static bool TrySplit(int id, out int itemId, out int index)
    {
        itemId = id;
        index = -1;
        if (id < FirstSizedId) return false;
        itemId = (id - FirstSizedId) / 16;
        index = (id - FirstSizedId) % 16;
        return true;
    }

    private static string[] Names(ItemDef.SizeSet set) =>
        set == ItemDef.SizeSet.Clothing ? Clothing : set == ItemDef.SizeSet.Shoes ? Shoes : System.Array.Empty<string>();
}

/// <summary>
/// Console logs for picking up, placing, stocking and sizes ("[Items] ..."). Turn off with the
/// ItemCatalog's Debug Item Logs.
/// </summary>
public static class ItemDebug
{
    public static bool On = true;

    public static void Log(string message, Object context = null)
    {
        if (On) Debug.Log("[Items] " + message, context);
    }

    /// <summary>"7000123 'Sneakers (8)' (size 8 of 'Sneakers' 77, crate 12, Floor)" for logs.</summary>
    public static string Describe(int id)
    {
        if (id == 0) return "nothing (0)";
        if (ItemCatalog.Instance == null) return $"{id} (no ItemCatalog)";
        if (!ItemCatalog.Instance.TryGet(id, out var def))
        {
            string split = Sizes.TrySplit(id, out int baseId, out int index) ? $", looks like size {index} of item {baseId}" : "";
            return $"{id} (NOT IN THE CATALOG{split})";
        }
        var text = $"{id} '{def.displayName}'";
        var parts = new List<string>();
        if (def.IsSize) parts.Add($"size {def.SizeName} of '{def.BaseDef.displayName}' {def.BaseId}");
        if (def.worldNetworkPrefab == null) parts.Add("NO WORLD PREFAB");
        else
        {
            var p = def.worldNetworkPrefab.GetComponent<ItemPickupNet>();
            if (p == null) parts.Add("prefab has NO ItemPickupNet");
            else
            {
                if (p.itemId != def.BaseId) parts.Add($"PREFAB ItemPickupNet id is {p.itemId}, not {def.BaseId}");
                parts.Add(p.MountingType.ToString());
                if (p.IsStockCrate) parts.Add($"stock crate x{p.UnitsPerCrate}" +
                                              (p.ShelfPrefab == null && p.HangPrefab == null ? " (NO Shelf/Hang Prefab)" : ""));
            }
        }
        if (PlacementCheck.StaysBoxed(def)) parts.Add("stays boxed");
        return parts.Count > 0 ? $"{text} ({string.Join(", ", parts)})" : text;
    }
}
