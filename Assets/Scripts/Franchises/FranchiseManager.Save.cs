using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Franchises' part of a save: who holds each, how long their hold has left, and any auction running
/// (its top bid, already paid, and the time left). Times are kept as seconds left: the network clock starts over
/// every session.</summary>
public partial class FranchiseManager
{
    public string SaveKey => "franchises";
    public int SaveOrder => -5;

    [Serializable]
    private class SavedFranchises
    {
        public List<SavedFranchise> states = new();
    }

    [Serializable]
    private struct SavedFranchise
    {
        public int franchise;
        public ulong holder, topTeam, banned;
        public float heldLeft, auctionLeft;
        public bool bidding;
        public int topBid;
    }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new SavedFranchises();
        double now = NetworkManager.ServerTime.Time;
        foreach (var f in states)
            s.states.Add(new SavedFranchise
            {
                franchise = f.franchiseId, holder = teams.Note(f.holder), topTeam = teams.Note(f.topTeam), banned = teams.Note(f.banned),
                heldLeft = (float)(f.heldUntil - now), auctionLeft = (float)(f.auctionEnds - now), bidding = f.bidding, topBid = f.topBid,
            });
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedFranchises>(json);
        if (s == null) return;
        double now = NetworkManager.ServerTime.Time;
        foreach (var f in s.states)
            for (int i = 0; i < states.Count; i++)
            {
                if (states[i].franchiseId != f.franchise) continue; // (a franchise added since keeps its new schedule)
                states[i] = new State
                {
                    franchiseId = f.franchise, holder = teams.Map(f.holder), topTeam = teams.Map(f.topTeam), banned = teams.Map(f.banned),
                    heldUntil = now + f.heldLeft, auctionEnds = now + f.auctionLeft, bidding = f.bidding, topBid = f.topBid,
                };
                break;
            }
    }
}
