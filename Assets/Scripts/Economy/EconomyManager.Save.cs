using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The economy's part of a save: each team's money (and who already got their starting money), and every
/// delivery with its time left. Trucks parked at a dock come back parked at the same bay, door as it was, with the
/// boxes still in them (those are saved as items; once they're back, the truck counts them as its load again).
/// A truck still driving in, a delivery guy on his way and a truck waiting for a bay arrive again right away.
/// Times are kept as seconds left (the network clock starts over every session).
/// </summary>
public partial class EconomyManager
{
    public string SaveKey => "economy";
    public int SaveOrder => -10; // before the stores

    [Serializable]
    private class EconomySave
    {
        public List<TeamAmount> money = new();
        public List<ulong> startingMoneyGiven = new();
        public List<TeamAmount> centsLeftOver = new();
        public int nextOrderId = 1;
        public List<SavedOrder> orders = new();
        public List<SavedOrderLine> lines = new();
        public List<SavedQueuedBox> queued = new();
        public List<SavedLoan> loans = new();
        public List<SavedBank> bank = new();
    }

    [Serializable] private struct TeamAmount { public ulong team; public int money; }

    [Serializable]
    private struct SavedOrder
    {
        public int id, plot, boxCount, cost, truckSize, stage;
        public ulong team;
        public float left, deadlineLeft;
        public bool blocked, inLine, sentOff;
        public int bay;        // parked truck: its bay (-1: none)
        public bool loaded;    // parked truck: its load was put in
    }

    [Serializable] private struct SavedOrderLine { public int order, item, quantity, paint; public float worth; }

    [Serializable]
    private struct SavedQueuedBox
    {
        public uint prefab;
        public int item, plot, paint, truckOrder;
        public ulong team;
        public Vector3 position;
        public Quaternion rotation;
        public float worth;
    }

    private readonly HashSet<int> adoptAfterLoad = new(); // trucks brought back: their boxes, once the items are back

    public string CaptureSave(SaveTeams teams)
    {
        double now = NetworkManager.ServerTime.Time;
        var s = new EconomySave { nextOrderId = nextOrderId };
        CaptureLoans(teams, s.loans, s.bank);
        foreach (var m in money) s.money.Add(new TeamAmount { team = teams.Note(m.teamId), money = m.money });
        foreach (var t in startingMoneyGiven) s.startingMoneyGiven.Add(teams.Note(t));
        foreach (var kv in centsLeftOver) if (kv.Value != 0) s.centsLeftOver.Add(new TeamAmount { team = teams.Note(kv.Key), money = kv.Value });
        foreach (var o in orders)
        {
            var truck = o.truckSize >= 0 ? TruckFor(o.orderId) : null;
            s.orders.Add(new SavedOrder
            {
                id = o.orderId, plot = o.plotId, boxCount = o.boxCount, cost = o.cost, truckSize = o.truckSize, stage = o.stage,
                team = teams.Note(o.teamId), left = o.RemainingAt(now), deadlineLeft = (float)(o.deadline - now),
                blocked = o.blocked, inLine = o.inLine, sentOff = sentOff.Contains(o.orderId),
                bay = truck != null ? truck.BayIndex : -1, loaded = loadedTrucks.Contains(o.orderId),
            });
        }
        foreach (var l in orderLines)
            s.lines.Add(new SavedOrderLine { order = l.orderId, item = l.itemId, quantity = l.quantity, paint = l.paint, worth = SavedItems.PriceOf(l.itemId) * l.quantity });
        foreach (var q in queued)
        {
            if (q.prefab == null) continue;
            s.queued.Add(new SavedQueuedBox
            {
                prefab = q.prefab.PrefabIdHash, item = q.itemId, plot = q.plotId, paint = q.paint, truckOrder = q.truckOrder,
                team = teams.Note(q.teamId), position = q.pose.position, rotation = q.pose.rotation, worth = SavedItems.PriceOf(q.itemId),
            });
        }
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<EconomySave>(json);
        if (s == null) return;
        double now = NetworkManager.ServerTime.Time;

        money.Clear();
        foreach (var m in s.money) money.Add(new TeamMoney { teamId = teams.Map(m.team), money = m.money });
        startingMoneyGiven.Clear();
        foreach (var t in s.startingMoneyGiven) startingMoneyGiven.Add(teams.Map(t));
        centsLeftOver.Clear();
        foreach (var c in s.centsLeftOver) centsLeftOver[teams.Map(c.team)] = c.money;
        RestoreLoans(teams, s.loans, s.bank);

        // Saves from before orders were saved have none (and nextOrderId 1): nothing changes.
        if (s.orders.Count == 0 && s.queued.Count == 0) { nextOrderId = Mathf.Max(nextOrderId, s.nextOrderId); return; }

        nextOrderId = Mathf.Max(nextOrderId, s.nextOrderId);
        orderLines.Clear();
        // Lines for items gone from the game since: paid back to the team that ordered them. An order left with
        // nothing in it doesn't come.
        var orderTeam = new Dictionary<int, ulong>();
        foreach (var so in s.orders) orderTeam[so.id] = teams.Map(so.team);
        var kept = new HashSet<int>();
        var emptied = new HashSet<int>();
        foreach (var l in s.lines)
        {
            if (!SavedItems.TryGet(l.item, out int lineItem, out _))
            {
                SavedItems.Refund(orderTeam.TryGetValue(l.order, out ulong who) ? who : StorePlot.NoOwner, l.worth, Mathf.Max(1, l.quantity));
                emptied.Add(l.order);
                continue;
            }
            kept.Add(l.order);
            orderLines.Add(new OrderLine { orderId = l.order, itemId = lineItem, quantity = l.quantity, paint = (byte)Mathf.Clamp(l.paint, 0, 255) });
        }
        emptied.ExceptWith(kept);
        orders.Clear();
        foreach (var so in s.orders)
        {
            if (emptied.Contains(so.id)) continue; // (everything in it is gone from the game: paid back)
            var o = new OrderInfo
            {
                orderId = so.id, teamId = teams.Map(so.team), plotId = so.plot, boxCount = so.boxCount, cost = so.cost,
                remaining = Mathf.Max(0f, so.left), stampTime = now, blocked = so.blocked, inLine = so.inLine,
                truckSize = (sbyte)so.truckSize, stage = (byte)so.stage, deadline = now + so.deadlineLeft,
            };
            if (so.sentOff) sentOff.Add(o.orderId);

            if (o.truckSize == OrderInfo.ByHand && o.stage != OrderInfo.OnItsWay)
            {
                // The delivery guy was on his way in (or waiting): he sets off again now.
                o.stage = OrderInfo.OnItsWay;
                o.remaining = 0f;
            }
            else if (o.truckSize >= 0 && o.stage >= OrderInfo.AtDock)
            {
                bool parked = so.loaded && ServerParkTruckAgain(ref o, so.bay);
                if (!parked)
                {
                    // Still driving in when saved (nothing in it yet), or its bay's gone: it arrives again now.
                    o.stage = OrderInfo.OnItsWay;
                    o.remaining = 0f;
                }
            }
            else if (o.truckSize >= 0 && o.stage == OrderInfo.WaitingForBay) o.remaining = 0f;
            orders.Add(o);
        }

        // Boxes that were still coming down (one at a time) come down again.
        var prefabs = WorldItemsSave.PrefabsByHash(NetworkManager);
        float boxAt = Time.time;
        foreach (var q in s.queued)
        {
            if (!SavedItems.TryGet(q.item, out int boxed, out _)) { SavedItems.Refund(teams.Map(q.team), q.worth); continue; }
            if (!prefabs.TryGetValue(q.prefab, out var prefab)) continue;
            queued.Add(new QueuedBox
            {
                prefab = prefab, itemId = boxed, plotId = q.plot, paint = (byte)Mathf.Clamp(q.paint, 0, 255),
                pose = new Pose(q.position, q.rotation), teamId = teams.Map(q.team), truckOrder = q.truckOrder,
                at = boxAt += Mathf.Max(0.05f, boxSpawnInterval),
            });
        }
    }

    // A truck that was parked at a dock: back at its bay, parked, door as it was. False if it can't be.
    private bool ServerParkTruckAgain(ref OrderInfo o, int bayIndex)
    {
        if (truckPrefabs.Length == 0 || bayIndex < 0 || bayIndex >= TruckBay.All.Count) return false;
        var bay = TruckBay.All[bayIndex];
        if (bay == null) return false;
        foreach (var other in DeliveryTruck.All) if (other != null && other.BayIndex == bayIndex) return false;
        var prefab = truckPrefabs[Mathf.Clamp(o.truckSize, 0, truckPrefabs.Length - 1)];
        if (prefab == null) return false;

        Quaternion prefabTurn = prefab.transform.rotation;
        var made = Instantiate(prefab, bay.transform.position, bay.transform.rotation * prefabTurn);
        made.NetworkObject.Spawn(true);
        made.ServerSetup(o.orderId, o.teamId, bay.Index, bay.transform.rotation, prefabTurn);
        made.ServerParked();
        loadedTrucks.Add(o.orderId);
        adoptAfterLoad.Add(o.orderId);

        double now = NetworkManager.ServerTime.Time;
        if (o.stage == OrderInfo.Closing)
        {
            // Was shutting to leave: it finishes that in a moment (with whatever's left on it, if it was sent off).
            o.stage = OrderInfo.Unloading;
            o.deadline = now + 0.5;
        }
        if (o.stage == OrderInfo.Unloading || o.stage == OrderInfo.Free) made.ServerSetDoor(true);
        if (o.stage == OrderInfo.Free) freed.Add(o.orderId); // (everyone was told already)
        return true;
    }

    /// <summary>Host, on the first order update after a load: each brought-back truck counts the boxes in its cargo
    /// area as its load again (they were loaded with the other items).</summary>
    private void ServerAdoptTruckBoxes()
    {
        foreach (int id in adoptAfterLoad)
        {
            var truck = TruckFor(id);
            if (truck == null) continue;
            var list = TruckBoxes(id);
            foreach (var item in ItemPickupNet.All)
                if (item != null && item.IsSpawned && item.transform.parent == null && truck.CargoContains(item.transform.position))
                    list.Add(item.NetworkObject);
        }
        adoptAfterLoad.Clear();
    }
}
