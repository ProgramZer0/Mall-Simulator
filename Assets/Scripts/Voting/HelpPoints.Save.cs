using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Help points' part of a save. Points belong to players, not teams, and a player's connection id changes every
/// session, so they're saved by player name and given back when a player with that name joins
/// (MallManager calls ServerPlayerJoined).
/// </summary>
public partial class HelpPoints
{
    public string SaveKey => "helpPoints";
    public int SaveOrder => 0;

    [Serializable]
    private class SavedHelpPoints
    {
        public List<SavedPlayerPoints> players = new();
    }

    [Serializable] private struct SavedPlayerPoints { public string name; public int points; }

    private readonly Dictionary<string, int> waitingByName = new(StringComparer.OrdinalIgnoreCase); // host: loaded, not back yet
    private readonly Dictionary<ulong, string> namesSeen = new(); // host: each player's name (kept after they leave)

    /// <summary>Host: a player joined: noted by name, and given back their saved points.</summary>
    public void ServerPlayerJoined(ulong clientId)
    {
        if (!IsServer || MallConnection.Instance == null) return;
        string name = MallConnection.Instance.NameOf(clientId);
        if (string.IsNullOrWhiteSpace(name)) return;
        namesSeen[clientId] = name;
        if (!waitingByName.TryGetValue(name, out int saved)) return;
        waitingByName.Remove(name);
        for (int i = 0; i < points.Count; i++)
            if (points[i].clientId == clientId) { var p = points[i]; p.points += saved; points[i] = p; return; }
        points.Add(new PlayerPoints { clientId = clientId, points = saved });
    }

    public string CaptureSave(SaveTeams teams)
    {
        var byName = new Dictionary<string, int>(waitingByName, StringComparer.OrdinalIgnoreCase);
        foreach (var p in points)
        {
            string name = namesSeen.TryGetValue(p.clientId, out var n) ? n
                : MallConnection.Instance != null ? MallConnection.Instance.NameOf(p.clientId) : null;
            if (string.IsNullOrWhiteSpace(name)) continue;
            byName.TryGetValue(name, out int had);
            byName[name] = had + p.points;
        }
        var s = new SavedHelpPoints();
        foreach (var kv in byName) if (kv.Value != 0) s.players.Add(new SavedPlayerPoints { name = kv.Key, points = kv.Value });
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedHelpPoints>(json);
        if (s == null) return;
        waitingByName.Clear();
        foreach (var p in s.players) if (!string.IsNullOrWhiteSpace(p.name)) waitingByName[p.name] = p.points;
    }
}
