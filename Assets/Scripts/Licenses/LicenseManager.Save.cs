using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Licenses' part of a save: who holds which, and how long since each was last used.</summary>
public partial class LicenseManager
{
    public string SaveKey => "licenses";
    public int SaveOrder => -5;

    [Serializable]
    private class SavedLicenses
    {
        public List<SavedHeld> held = new();
    }

    [Serializable] private struct SavedHeld { public int license; public ulong team; public bool used; public float secondsSinceUsed; }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new SavedLicenses();
        double now = NetworkManager.ServerTime.Time;
        foreach (var h in held)
        {
            bool used = lastUsed.TryGetValue((h.licenseId, h.teamId), out double last);
            s.held.Add(new SavedHeld
            {
                license = h.licenseId, team = teams.Note(h.teamId), used = used, secondsSinceUsed = used ? (float)(now - last) : 0f,
            });
        }
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedLicenses>(json);
        if (s == null) return;
        double now = NetworkManager.ServerTime.Time;
        held.Clear();
        lastUsed.Clear();
        foreach (var h in s.held)
        {
            if (!byId.ContainsKey(h.license)) continue; // a license taken out of the list since
            ulong team = teams.Map(h.team);
            held.Add(new Held { licenseId = h.license, teamId = team });
            if (h.used) lastUsed[(h.license, team)] = now - h.secondsSinceUsed;
        }
    }
}
