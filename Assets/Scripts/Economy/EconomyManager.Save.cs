using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>The economy's part of a save: each team's money, and which teams already got their starting money.
/// (Orders and trucks join in a later step.)</summary>
public partial class EconomyManager
{
    public string SaveKey => "economy";
    public int SaveOrder => -10; // before the stores

    [Serializable]
    private class EconomySave
    {
        public List<TeamAmount> money = new();
        public List<ulong> startingMoneyGiven = new();
    }

    [Serializable] private struct TeamAmount { public ulong team; public int money; }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new EconomySave();
        foreach (var m in money) s.money.Add(new TeamAmount { team = teams.Note(m.teamId), money = m.money });
        foreach (var t in startingMoneyGiven) s.startingMoneyGiven.Add(teams.Note(t));
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<EconomySave>(json);
        if (s == null) return;
        money.Clear();
        foreach (var m in s.money) money.Add(new TeamMoney { teamId = teams.Map(m.team), money = m.money });
        startingMoneyGiven.Clear();
        foreach (var t in s.startingMoneyGiven) startingMoneyGiven.Add(teams.Map(t));
    }
}
