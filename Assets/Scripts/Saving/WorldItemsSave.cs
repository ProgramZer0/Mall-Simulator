using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The save's carts and everything set down in the mall: shelves and what's on them, loose products and their
/// price tags, crates (units left), boxes (what's inside, who it's held for), mannequins (clothes, pose), doors
/// and windows in walls, things hung on walls, and what rides on each cart. Items in players' hands are saved
/// with the players (part 4). SaveSystem adds this next to itself.
///
/// Loading clears the mall's items and puts the saved ones back exactly where they were: settled ones frozen in
/// place (so stacks can't topple while the rest arrive), ones still falling left to fall.
/// </summary>
public class WorldItemsSave : MonoBehaviour, ISaveable
{
    public string SaveKey => "items";
    public int SaveOrder => 50; // after the stores (their walls hold windows, doors and hung things)

    [Serializable]
    private class ItemsSave
    {
        public List<CartRecord> carts = new();
        public List<ItemRecord> items = new();
        public List<DoorRecord> doors = new(); // doors that are part of the scene (store fronts): locked or not
        public bool hasSceneItems;             // the scene's own items (each store's starter door, counter...) are in it
    }

    [Serializable]
    private class DoorRecord
    {
        public string key;
        public bool locked;
    }

    [Serializable]
    private class CartRecord
    {
        public string key;
        public Vector3 position;
        public Quaternion rotation;
    }

    [Serializable]
    private class ItemRecord
    {
        public int item;           // catalog id (its size or design included)
        public float worth;        // dollars it cost (a part-used crate: its share; a box: what's in it), for a refund if it's gone from the game
        public uint prefab;        // the network prefab (how boxes come back)
        public Vector3 position;   // world; on a cart: in the cart's space
        public Quaternion rotation;
        public string cart;        // riding on this cart (CartRecord.key), or empty
        public bool frozen, onWall;
        public int units;          // a crate's products left (0: not a crate)
        public int price;          // a loose product's price tag, cents
        public uint paint;
        public bool locked;        // a door
        public bool isBox;
        public int boxItem, boxUnits;
        public uint boxPaint;
        public ulong boxTeam = ulong.MaxValue;
        public float boxHoldSeconds;
        public bool hasMannequin;
        public Dress dress;
        public int pose;
        public List<Zone> stock;   // a shelf's zones (null: not a shelf)
        public List<CounterItem> counter; // a checkout counter: what was on it (back on it as left behind)
    }

    [Serializable] private struct CounterItem { public int item, price, units; public bool whole; public uint paint; public float worth; }

    [Serializable]
    private struct Dress
    {
        public int top, bottom, shoes, hat;
        public uint topPaint, bottomPaint, shoesPaint, hatPaint;
    }

    [Serializable]
    private struct Zone
    {
        public int item, count, orient, seed, price, pricedItem;
        public uint paint;
        public int from, to, box, flags;
        public float each; // dollars one product is worth (its crate's price over how many it holds)
    }

    /* ========================= SAVING ========================= */

    public string CaptureSave(SaveTeams teams)
    {
        var s = new ItemsSave { hasSceneItems = true };
        var cartKeys = CartKeys();

        // Products in customers' baskets (off shelves, not paid for): on the store's checkout counter in the save,
        // left behind for a player to put away (the counter they're lined up at, else the store's). A store with no
        // counter: back on the shelf they came from.
        var toCounter = new Dictionary<CheckoutCounter, List<CounterItem>>();
        var unpaid = new Dictionary<StockContainer, List<(int zone, int item, uint paint)>>();
        if (CustomerManager.Instance != null)
            CustomerManager.Instance.ServerForEachUnpaidShelfItem((goingTo, fromShelf, zone, id, price, paint) =>
            {
                var till = IsSavedCounter(goingTo) ? goingTo : CounterFor(fromShelf);
                if (till != null)
                {
                    if (!toCounter.TryGetValue(till, out var onTill)) toCounter[till] = onTill = new List<CounterItem>();
                    onTill.Add(new CounterItem { item = id, price = price, units = 1, whole = false, paint = paint, worth = SavedItems.PerProduct(id) });
                    return;
                }
                if (!unpaid.TryGetValue(fromShelf, out var list)) unpaid[fromShelf] = list = new List<(int, int, uint)>();
                list.Add((zone, id, paint));
            });
        foreach (var kv in cartKeys)
            s.carts.Add(new CartRecord { key = kv.Value, position = kv.Key.transform.position, rotation = kv.Key.transform.rotation });

        foreach (var item in ItemPickupNet.All)
        {
            if (!IsSavable(item, out var cart)) continue;
            var r = new ItemRecord
            {
                item = item.ItemId,
                prefab = item.NetworkObject.PrefabIdHash,
                frozen = item.IsFrozen && !item.IsFalling,
                onWall = item.OnWall,
                units = item.IsStockCrate ? item.Units : 0,
                paint = item.Paint,
                worth = SavedItems.Worth(item.ItemId, item.IsStockCrate ? item.Units : 0),
            };
            if (cart != null && cartKeys.TryGetValue(cart, out string key))
            {
                r.cart = key;
                r.position = cart.transform.InverseTransformPoint(item.transform.position);
                r.rotation = Quaternion.Inverse(cart.transform.rotation) * item.transform.rotation;
            }
            else
            {
                r.position = item.transform.position;
                r.rotation = item.transform.rotation;
            }
            if (item.TryGetComponent<Sellable>(out var sellable)) r.price = sellable.Price;
            if (item.TryGetComponent<DoorNet>(out var door)) r.locked = door.ServerLockedFlag;
            if (item.TryGetComponent<ShipmentPackage>(out var box))
            {
                r.isBox = true;
                r.boxItem = box.ContainedItemId;
                r.boxUnits = box.ContainedUnits;
                r.boxPaint = box.ContainedPaint;
                r.boxTeam = teams.Note(box.OrderedBy);
                r.boxHoldSeconds = box.TryGetReservation(out _, out double left) ? (float)left : 0f;
                r.worth = SavedItems.Worth(box.ContainedItemId, box.ContainedUnits); // (what's in it, not the box)
            }
            if (item.GetComponentInChildren<Mannequin>() is Mannequin dummy)
            {
                var m = dummy.ServerSave();
                r.hasMannequin = true;
                r.pose = m.pose;
                r.dress = new Dress
                {
                    top = m.dress.top, bottom = m.dress.bottom, shoes = m.dress.shoes, hat = m.dress.hat,
                    topPaint = m.dress.topPaint, bottomPaint = m.dress.bottomPaint, shoesPaint = m.dress.shoesPaint, hatPaint = m.dress.hatPaint,
                };
            }
            if (item.TryGetComponent<StockContainer>(out var shelf) && shelf.ServerCopyStock() is StockContainer.ZoneStock[] zones)
            {
                if (unpaid.TryGetValue(shelf, out var back))
                    foreach (var (zone, id, paint) in back)
                    {
                        if (zone < 0 || zone >= zones.Length) continue;
                        var z = zones[zone];
                        if (z.count <= 0) { z.itemId = id; z.paint = paint; }
                        if (z.itemId != id) continue; // (the zone holds something else now)
                        z.count++;
                        zones[zone] = z;
                    }
                r.stock = new List<Zone>(zones.Length);
                foreach (var z in zones)
                    r.stock.Add(new Zone
                    {
                        item = z.itemId, count = z.count, orient = z.orient, seed = z.seed, price = z.price, pricedItem = z.pricedItem,
                        paint = z.paint, from = z.from, to = z.to, box = z.box, flags = z.flags,
                        each = z.count > 0 ? SavedItems.PerProduct(z.itemId) : 0f,
                    });
            }
            if (item.TryGetComponent<CheckoutCounter>(out var till))
            {
                var on = till.ServerCopyCounterItems();
                toCounter.TryGetValue(till, out var fromBaskets);
                if (on.Count > 0 || fromBaskets != null)
                {
                    r.counter = new List<CounterItem>(on.Count + (fromBaskets?.Count ?? 0));
                    foreach (var p in on)
                        r.counter.Add(new CounterItem
                        {
                            item = p.itemId, price = p.priceCents, units = p.units, whole = p.whole, paint = p.paint,
                            worth = p.whole ? SavedItems.Worth(p.itemId, p.units) : SavedItems.PerProduct(p.itemId) * Mathf.Max(1, p.units),
                        });
                    if (fromBaskets != null) r.counter.AddRange(fromBaskets);
                }
            }
            s.items.Add(r);
        }
        foreach (var kv in SceneDoors()) s.doors.Add(new DoorRecord { key = kv.Key, locked = kv.Value.ServerLockedFlag });
        return JsonUtility.ToJson(s);
    }

    // A checkout counter customers can use that this save keeps (so what's put on it comes back).
    private static bool IsSavedCounter(CheckoutCounter c) =>
        c != null && c.IsSpawned && !c.IsForSale && c.TryGetComponent<ItemPickupNet>(out var item) && IsSavable(item, out _);

    // The counter in the shelf's store (the nearest, if there are several), or null.
    private static CheckoutCounter CounterFor(StockContainer shelf)
    {
        if (shelf == null || MallManager.Instance == null) return null;
        var plot = MallManager.Instance.GetPlotAt(shelf.transform.position + Vector3.up * 0.1f);
        if (plot == null) return null;
        CheckoutCounter best = null;
        float bestDist = float.MaxValue;
        foreach (var c in CheckoutCounter.All)
        {
            if (!IsSavedCounter(c) || c.Plot != plot) continue;
            float d = (c.transform.position - shelf.transform.position).sqrMagnitude;
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return best;
    }

    // Set down in the mall (or riding a cart), not in someone's hands or a customer's.
    // Set down in the mall (or riding a cart), not in someone's hands or a customer's. The scene's own items
    // (each store's starter door, counter, button, monitor: placed under their store) count too, when the
    // catalog can make them again: loading puts back the saved ones, so a moved starter door isn't doubled.
    private static bool IsSavable(ItemPickupNet item, out CartNet cart)
    {
        cart = null;
        if (item == null || !item.IsSpawned || !item.gameObject.activeInHierarchy) return false;
        var parent = item.transform.parent;
        if (parent == null) return true;
        cart = parent.GetComponent<CartNet>();
        if (cart != null) return true;
        return IsRemakeableSceneItem(item);
    }

    private static bool IsRemakeableSceneItem(ItemPickupNet item) =>
        item.NetworkObject.IsSceneObject == true && ItemCatalog.Instance != null &&
        ItemCatalog.Instance.TryGet(item.ItemId, out var def) && def.worldNetworkPrefab != null;

    // The scene's own doors (not ones players put in walls), by name and place (the same every session).
    private static Dictionary<string, DoorNet> SceneDoors()
    {
        var doors = new Dictionary<string, DoorNet>();
        foreach (var d in DoorNet.All)
        {
            if (d == null || !d.IsSpawned || d.NetworkObject.IsSceneObject != true || d.GetComponent<ItemPickupNet>() != null) continue;
            Vector3 p = d.transform.position;
            doors[$"{d.name}@{Mathf.RoundToInt(p.x * 10f)},{Mathf.RoundToInt(p.y * 10f)},{Mathf.RoundToInt(p.z * 10f)}"] = d;
        }
        return doors;
    }

    // Each cart by its store and home spot (the same in every session: scene carts and upgraded carts alike).
    private static Dictionary<CartNet, string> CartKeys()
    {
        var keys = new Dictionary<CartNet, string>();
        foreach (var group in CartNet.All.Where(c => c != null && c.IsSpawned)
                                         .GroupBy(c => c.HomeStore != null ? c.HomeStore.PlotId : -1))
        {
            int i = 0;
            foreach (var cart in group.OrderBy(c => Mathf.Round(c.HomePose.position.x * 10f))
                                      .ThenBy(c => Mathf.Round(c.HomePose.position.z * 10f))
                                      .ThenBy(c => c.HomePose.position.y))
                keys[cart] = $"{group.Key}:{i++}";
        }
        return keys;
    }

    /* ========================= LOADING ========================= */

    public void RestoreSave(string json, SaveTeams teams)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsServer) return;
        var s = JsonUtility.FromJson<ItemsSave>(json);
        if (s == null) return;

        // 1. Carts back where they were left.
        var cartsByKey = new Dictionary<string, CartNet>();
        foreach (var kv in CartKeys()) cartsByKey[kv.Value] = kv.Key;
        foreach (var c in s.carts)
            if (cartsByKey.TryGetValue(c.key, out var cart)) cart.ServerPlace(c.position, c.rotation);
        Physics.SyncTransforms();

        // 2. Whatever's in the mall now goes (a new mall's starting things), so nothing is doubled. (A save from
        //    before the scene's own items were saved keeps them where the scene has them.)
        foreach (var item in ItemPickupNet.All.ToArray())
        {
            if (!IsSavable(item, out _)) continue;
            if (!s.hasSceneItems && item.transform.parent != null && item.transform.parent.GetComponent<CartNet>() == null) continue;
            var no = item.NetworkObject;
            // Scene objects are only despawned and hidden (destroying them upsets Netcode).
            if (no.IsSceneObject == true) { no.Despawn(false); item.gameObject.SetActive(false); }
            else no.Despawn(true);
        }

        // 3. The saved items.
        var prefabs = PrefabsByHash(nm);
        int made = 0, missing = 0;
        foreach (var r in s.items)
        {
            try
            {
                if (Spawn(r, teams, prefabs, cartsByKey)) made++;
                else missing++;
            }
            catch (Exception e) { missing++; Debug.LogException(e, this); }
        }
        // 4. The scene's doors locked (or not) as they were (after the stores, whose owners lock their doors).
        var sceneDoors = SceneDoors();
        foreach (var d in s.doors)
            if (sceneDoors.TryGetValue(d.key, out var door) && door.ServerLockedFlag != d.locked) door.ServerSetLocked(d.locked);

        if (missing > 0)
            Debug.LogWarning($"[Saves] {missing} saved item(s) couldn't come back (their item or prefab is gone from the catalog / " +
                             "Network Prefabs list).", this);
        Debug.Log($"[Saves] Items: {made} put back, {s.carts.Count} cart(s) placed.", this);
    }

    /// <summary>Every network prefab by its hash (what a save keeps to make one again).</summary>
    internal static Dictionary<uint, NetworkObject> PrefabsByHash(NetworkManager nm)
    {
        var map = new Dictionary<uint, NetworkObject>();
        var list = nm.NetworkConfig?.Prefabs?.Prefabs;
        if (list == null) return map;
        foreach (var p in list)
            if (p?.Prefab != null && p.Prefab.TryGetComponent<NetworkObject>(out var no)) map[no.PrefabIdHash] = no;
        return map;
    }

    private static bool Spawn(ItemRecord r, SaveTeams teams, Dictionary<uint, NetworkObject> prefabs, Dictionary<string, CartNet> carts)
    {
        CartNet cart = !string.IsNullOrEmpty(r.cart) && carts.TryGetValue(r.cart, out var c) ? c : null;
        Vector3 pos = cart != null ? cart.transform.TransformPoint(r.position) : r.position;
        Quaternion rot = cart != null ? cart.transform.rotation * r.rotation : r.rotation;
        if (!IsFinite(pos) || !IsFinite(rot)) return false;
        // Whose store it was in (a thing gone from the game is paid back to them).
        ulong team = cart != null && cart.HomeStore != null && cart.HomeStore.HasOwner ? cart.HomeStore.OwnerTeamId : SavedItems.TeamAt(pos);

        // Boxes by their prefab (or the box their contents ship in); everything else by the catalog. Gone from the
        // game (or what's in the box is): its worth back to the store's team instead.
        NetworkObject prefab = null;
        bool known = SavedItems.TryGet(r.item, out int itemId, out var def);
        int boxItem = 0;
        if (r.isBox)
        {
            if (!SavedItems.TryGet(r.boxItem, out boxItem, out var inside)) { RefundAll(r, team); return false; }
            if (!prefabs.TryGetValue(r.prefab, out prefab))
            {
                prefab = PlacementCheck.CartBoxOf(inside);
                if (prefab == null) prefab = inside.GetShipmentPrefab();
            }
        }
        else if (known && def.worldNetworkPrefab != null) prefab = def.worldNetworkPrefab;
        else { RefundAll(r, team); return false; }
        if (prefab == null) return false;

        var spawned = UnityEngine.Object.Instantiate(prefab, pos, rot);
        if (spawned.TryGetComponent<ItemPickupNet>(out var item))
        {
            if (!r.isBox && known && (def.IsSize || def.IsDesign || itemId != r.item)) item.ServerSetItemId(itemId);
            if (cart != null) item.ServerPrepareFrozen(carried: true);
            else if (r.frozen || r.onWall) item.ServerPrepareFrozen(r.onWall);
            if (r.units > 0) item.ServerSetUnits(r.units);
            if (r.paint != 0) item.ServerSetPaint(r.paint);
        }
        if (r.price > 0 && spawned.TryGetComponent<Sellable>(out var sellable)) sellable.ServerSetPrice(r.price, restore: true);
        if (r.isBox && spawned.TryGetComponent<ShipmentPackage>(out var box))
        {
            box.ServerSetContents(boxItem);
            if (r.boxUnits > 0) box.ServerSetUnits(r.boxUnits);
            box.ServerSetPaint(r.boxPaint);
        }
        if (r.stock != null && spawned.TryGetComponent<StockContainer>(out var shelf))
        {
            var zones = new StockContainer.ZoneStock[r.stock.Count];
            for (int i = 0; i < zones.Length; i++)
            {
                var z = r.stock[i];
                int zoneItem = 0, count = z.count;
                // A product gone from the game: paid back, and the spot's left empty.
                if (z.item != 0 && !SavedItems.TryGet(z.item, out zoneItem, out _))
                {
                    if (count > 0) SavedItems.Refund(team, z.each * count, count);
                    zoneItem = 0;
                    count = 0;
                }
                int priced = z.pricedItem != 0 && SavedItems.TryGet(z.pricedItem, out int pricedNow, out _) ? pricedNow : 0;
                zones[i] = new StockContainer.ZoneStock
                {
                    itemId = zoneItem, count = count, orient = z.orient, seed = z.seed, price = z.price, pricedItem = priced,
                    paint = z.paint, from = (ushort)z.from, to = (ushort)z.to, box = (byte)z.box, flags = (byte)z.flags,
                };
            }
            shelf.ServerPrepareStock(zones);
        }
        if (r.hasMannequin && spawned.GetComponentInChildren<Mannequin>() is Mannequin dummy)
            dummy.ServerRestore(new Mannequin.Saved
            {
                set = true, pose = (byte)r.pose,
                dress = new Mannequin.Dress
                {
                    // (a piece gone from the game: that slot's left bare)
                    top = SavedItems.MapOrZero(r.dress.top), bottom = SavedItems.MapOrZero(r.dress.bottom),
                    shoes = SavedItems.MapOrZero(r.dress.shoes), hat = SavedItems.MapOrZero(r.dress.hat),
                    topPaint = r.dress.topPaint, bottomPaint = r.dress.bottomPaint, shoesPaint = r.dress.shoesPaint, hatPaint = r.dress.hatPaint,
                },
            });

        spawned.Spawn(true);

        if (cart != null) cart.ServerLoad(spawned);
        if (r.isBox && spawned.TryGetComponent<ShipmentPackage>(out var placed))
            placed.ServerReserve(teams.Map(r.boxTeam), r.boxHoldSeconds);
        if (spawned.TryGetComponent<DoorNet>(out var door) && door.ServerLockedFlag != r.locked) door.ServerSetLocked(r.locked);
        if (r.counter != null && r.counter.Count > 0 && spawned.TryGetComponent<CheckoutCounter>(out var till))
        {
            var left = new List<CheckoutCounter.Purchase>(r.counter.Count);
            foreach (var p in r.counter)
            {
                if (!SavedItems.TryGet(p.item, out int now, out _)) { SavedItems.Refund(team, p.worth); continue; }
                left.Add(new CheckoutCounter.Purchase { itemId = now, priceCents = p.price, units = p.units, whole = p.whole, paint = p.paint });
            }
            if (left.Count > 0) till.ServerLeaveOnCounter(left); // waiting for a player to put them back
        }
        return true;
    }

    // A saved thing that can't come back: it, what's stocked on it and what was on it (a counter), paid back.
    private static void RefundAll(ItemRecord r, ulong team)
    {
        SavedItems.Refund(team, r.worth);
        if (r.stock != null)
            foreach (var z in r.stock) if (z.count > 0) SavedItems.Refund(team, z.each * z.count, z.count);
        if (r.counter != null)
            foreach (var p in r.counter) SavedItems.Refund(team, p.worth);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

    private static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.x) && float.IsFinite(q.y) && float.IsFinite(q.z) && float.IsFinite(q.w) &&
        q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w > 1e-6f;
}
