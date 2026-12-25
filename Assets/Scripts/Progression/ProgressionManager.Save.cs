using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Progression's part of a save: team levels and XP, store profit and points, perk ranks, and what each
/// team paid for its stock (for profit).</summary>
public partial class ProgressionManager
{
    public string SaveKey => "progression";
    public int SaveOrder => -5;

    [Serializable]
    private class SavedProgression
    {
        public List<SavedTeamLevel> teams = new();
        public List<SavedStoreProgress> stores = new();
        public List<SavedPerkRank> ranks = new();
        public List<SavedXpLeft> xpLeft = new();
        public List<SavedPaid> paid = new();
    }

    [Serializable] private struct SavedTeamLevel { public ulong team; public int xp, level; }
    [Serializable] private struct SavedStoreProgress { public int plot; public long profitCents; public int points; }
    [Serializable] private struct SavedPerkRank { public int plot, perk, rank; }
    [Serializable] private struct SavedXpLeft { public ulong team; public float xp; }
    [Serializable] private struct SavedPaid { public ulong team; public int item; public long products, cents; }

    public string CaptureSave(SaveTeams teamIds)
    {
        var s = new SavedProgression();
        foreach (var t in teams) s.teams.Add(new SavedTeamLevel { team = teamIds.Note(t.teamId), xp = t.xp, level = t.level });
        foreach (var p in stores) s.stores.Add(new SavedStoreProgress { plot = p.plotId, profitCents = p.profitCents, points = p.points });
        foreach (var r in ranks) s.ranks.Add(new SavedPerkRank { plot = r.plotId, perk = r.perkId, rank = r.rank });
        foreach (var kv in xpRemainder) s.xpLeft.Add(new SavedXpLeft { team = teamIds.Note(kv.Key), xp = kv.Value });
        foreach (var kv in paid)
            s.paid.Add(new SavedPaid { team = teamIds.Note(kv.Key.team), item = kv.Key.itemId, products = kv.Value.products, cents = kv.Value.cents });
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teamIds)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedProgression>(json);
        if (s == null) return;
        teams.Clear();
        foreach (var t in s.teams) teams.Add(new TeamLevel { teamId = teamIds.Map(t.team), xp = t.xp, level = t.level });
        stores.Clear();
        foreach (var p in s.stores) stores.Add(new StoreProgress { plotId = p.plot, profitCents = p.profitCents, points = p.points });
        ranks.Clear();
        foreach (var r in s.ranks) ranks.Add(new PerkRank { plotId = r.plot, perkId = r.perk, rank = r.rank });
        xpRemainder.Clear();
        foreach (var x in s.xpLeft) xpRemainder[teamIds.Map(x.team)] = x.xp;
        paid.Clear();
        foreach (var p in s.paid) paid[(teamIds.Map(p.team), SavedItems.Map(p.item))] = (p.products, p.cents);
        statCache.Clear();
    }
}
