using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

/// <summary>A store's part of a save: owner, expansions, paint, wall kits, built walls, prices, name, closed.</summary>
public partial class StorePlot
{
    public string SaveKey => $"plot:{plotId}";
    public int SaveOrder => 0;

    [Serializable]
    private class SavedPlot
    {
        public ulong owner = NoOwner;
        public int segments;
        public int floorPaint;
        public bool closed;
        public string name;
        public List<int> frontPaints = new();
        public List<int> frontOverrides = new();
        public List<int> panelPaints = new();
        public List<int> panelKits = new();
        public List<SavedPrice> prices = new();
        public List<SavedWall> walls = new();
    }

    [Serializable] private struct SavedPrice { public int item, cents, loose; }

    [Serializable]
    private struct SavedWall
    {
        public int id;
        public Vector3 a, b;
        public float height;
        public int paint, kitRight, kitLeft, kitShare;
    }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new SavedPlot
        {
            owner = teams.Note(ownerTeamId.Value),
            segments = purchasedSegments.Value,
            floorPaint = floorPaint.Value,
            closed = closedByOwner.Value,
            name = customName.Value.ToString(),
        };
        foreach (var v in frontPaints) s.frontPaints.Add(v);
        foreach (var v in frontOverrides) s.frontOverrides.Add(v);
        foreach (var v in wallPanelPaints) s.panelPaints.Add(v);
        foreach (var v in wallPanelKits) s.panelKits.Add(v);
        foreach (var p in storePrices) s.prices.Add(new SavedPrice { item = p.itemId, cents = p.cents, loose = p.loose });
        foreach (var w in builtWalls)
            s.walls.Add(new SavedWall { id = w.id, a = w.a, b = w.b, height = w.height, paint = w.paint, kitRight = w.kitRight, kitLeft = w.kitLeft, kitShare = w.kitShare });
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedPlot>(json);
        if (s == null) return;
        editorClientId.Value = NoOwner;
        ownerTeamId.Value = teams.Map(s.owner);
        purchasedSegments.Value = s.segments;
        floorPaint.Value = (byte)Mathf.Clamp(s.floorPaint, 0, 255);
        closedByOwner.Value = s.closed && ownerTeamId.Value != NoOwner;
        customName.Value = new FixedString64Bytes(string.IsNullOrEmpty(s.name) ? "" : s.name.Length > 60 ? s.name.Substring(0, 60) : s.name);

        frontPaints.Clear();
        foreach (var v in s.frontPaints) frontPaints.Add(v);
        frontOverrides.Clear();
        foreach (var v in s.frontOverrides) frontOverrides.Add((byte)Mathf.Clamp(v, 0, 255));
        wallPanelPaints.Clear();
        foreach (var v in s.panelPaints) wallPanelPaints.Add((byte)Mathf.Clamp(v, 0, 255));
        wallPanelKits.Clear();
        foreach (var v in s.panelKits) wallPanelKits.Add((byte)Mathf.Clamp(v, 0, 255));
        storePrices.Clear();
        foreach (var p in s.prices) storePrices.Add(new StorePrice { itemId = SavedItems.Map(p.item), cents = p.cents, loose = p.loose });
        builtWalls.Clear();
        foreach (var w in s.walls)
            builtWalls.Add(new BuiltWall
            {
                id = w.id, a = w.a, b = w.b, height = w.height, paint = (byte)Mathf.Clamp(w.paint, 0, 255),
                kitRight = (byte)Mathf.Clamp(w.kitRight, 0, 255), kitLeft = (byte)Mathf.Clamp(w.kitLeft, 0, 255),
                kitShare = (ushort)Mathf.Clamp(w.kitShare, 0, ushort.MaxValue)
            });
    }
}
