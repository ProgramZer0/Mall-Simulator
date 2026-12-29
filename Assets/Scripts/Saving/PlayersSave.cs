using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The save's players, by name: the clothes they've got, what they're wearing, and what's in their hands.
/// Players who come back (in a loaded mall, or later in the same session) get them back as they join. Body and skin
/// tone aren't saved: they're each player's own settings. SaveSystem adds this next to itself.
///
/// A player who leaves keeps their record (taken every few seconds while they play), so a save made after they've
/// gone still has them, and so does the session if they rejoin.
/// </summary>
public class PlayersSave : MonoBehaviour, ISaveable
{
    public string SaveKey => "players";
    public int SaveOrder => 60;

    [Serializable]
    private class PlayersFile
    {
        public List<PlayerRecord> players = new();
    }

    [Serializable]
    private class PlayerRecord
    {
        public string name;
        public PlayerBody.Look look;
        public bool hasLook;
        public List<OwnedPiece> owned = new();
        public int heldItem, heldUnits;
        public uint heldPaint;
        public bool heldBoxed;
        public ulong heldFromTeam = ulong.MaxValue, heldOrderedBy = ulong.MaxValue;
        public float heldWorth; // for a refund if what they held is gone from the game
        public bool hasSpot;    // where they were standing, facing yaw
        public Vector3 spot;
        public float yaw;
    }

    [Serializable] private struct OwnedPiece { public int piece, color, item; }

    private const float SnapshotEvery = 3f;

    // Records waiting for their player (team ids already this session's), and the latest of each player here now.
    private readonly Dictionary<string, PlayerRecord> waiting = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, PlayerRecord> latest = new();
    private NetworkManager hooked;
    // Where each player (by name) was last standing, kept for when they come back (taken once).
    private readonly Dictionary<string, (Vector3 pos, float yaw)> spots = new(StringComparer.OrdinalIgnoreCase);

    public static PlayersSave Instance { get; private set; }
    private void Awake() => Instance = this;

    /// <summary>Host: where this player was last standing (from the save, or before they left), once.</summary>
    public bool TakeSpot(string playerName, out Vector3 position, out float yaw)
    {
        position = default;
        yaw = 0f;
        if (string.IsNullOrWhiteSpace(playerName) || !spots.TryGetValue(playerName, out var s)) return false;
        spots.Remove(playerName);
        position = s.pos;
        yaw = s.yaw;
        return true;
    }
    private float nextSnapshot, nextJoinCheck;

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (hooked != null) hooked.OnClientDisconnectCallback -= OnClientDisconnected;
    }

    private void Update()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsServer || !nm.IsListening) return;
        if (hooked != nm)
        {
            if (hooked != null) hooked.OnClientDisconnectCallback -= OnClientDisconnected;
            hooked = nm;
            nm.OnClientDisconnectCallback += OnClientDisconnected;
        }

        // Someone back whose record is waiting: theirs again.
        if (waiting.Count > 0 && Time.unscaledTime >= nextJoinCheck)
        {
            nextJoinCheck = Time.unscaledTime + 0.5f;
            foreach (var id in nm.ConnectedClientsIds)
            {
                string name = NameOf(id);
                if (name == null || !waiting.TryGetValue(name, out var rec)) continue;
                if (!TryGetPlayer(nm, id, out var body, out var inv)) continue; // not spawned yet: next check
                waiting.Remove(name);
                Apply(rec, body, inv);
                break; // (the list just changed; the rest on the next check)
            }
        }

        if (Time.unscaledTime >= nextSnapshot)
        {
            nextSnapshot = Time.unscaledTime + SnapshotEvery;
            foreach (var id in nm.ConnectedClientsIds)
                if (Take(nm, id) is PlayerRecord rec) latest[id] = rec;
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        var nm = NetworkManager.Singleton;
        var rec = nm != null && nm.IsServer ? Take(nm, clientId) : null; // (if their player's still there)
        if (rec == null) latest.TryGetValue(clientId, out rec);
        latest.Remove(clientId);
        if (rec != null && !string.IsNullOrWhiteSpace(rec.name))
        {
            waiting[rec.name] = rec;
            if (rec.hasSpot) spots[rec.name] = (rec.spot, rec.yaw);
        }
    }

    private static string NameOf(ulong clientId)
    {
        string name = MallConnection.Instance != null ? MallConnection.Instance.NameOf(clientId) : null;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static bool TryGetPlayer(NetworkManager nm, ulong clientId, out PlayerBody body, out PlayerInventoryNet inv)
    {
        body = null;
        inv = null;
        if (!nm.ConnectedClients.TryGetValue(clientId, out var client) || client.PlayerObject == null || !client.PlayerObject.IsSpawned) return false;
        body = client.PlayerObject.GetComponentInChildren<PlayerBody>();
        inv = client.PlayerObject.GetComponentInChildren<PlayerInventoryNet>();
        return body != null || inv != null;
    }

    // A player's record now (live team ids), or null.
    private static PlayerRecord Take(NetworkManager nm, ulong clientId)
    {
        string name = NameOf(clientId);
        if (name == null || !TryGetPlayer(nm, clientId, out var body, out var inv)) return null;
        var r = new PlayerRecord { name = name };
        // Where they stand: only once they're in (not where they appeared while loading).
        var player = nm.ConnectedClients[clientId].PlayerObject;
        if (player.TryGetComponent<PlayerController3D>(out var pc) && pc.HasArrived)
        {
            r.hasSpot = true;
            r.spot = pc.FeetPosition;
            r.yaw = player.transform.eulerAngles.y;
        }
        if (body != null && body.IsSpawned)
        {
            r.look = body.Current;
            r.hasLook = true;
            foreach (var (piece, color, item) in body.ServerOwned) r.owned.Add(new OwnedPiece { piece = piece, color = color, item = item });
        }
        if (inv != null && inv.IsSpawned && inv.HeldItemId.Value != 0)
        {
            r.heldItem = inv.HeldItemId.Value;
            r.heldUnits = inv.HeldUnits.Value;
            r.heldPaint = inv.HeldPaint.Value;
            r.heldBoxed = inv.HeldBoxed.Value;
            r.heldFromTeam = inv.HeldFromTeam.Value;
            r.heldOrderedBy = inv.ServerHeldOrderedBy;
            r.heldWorth = SavedItems.Worth(r.heldItem, r.heldUnits);
        }
        return r;
    }

    private void Apply(PlayerRecord r, PlayerBody body, PlayerInventoryNet inv)
    {
        if (body != null && r.hasLook)
        {
            var had = new List<(int, ushort, int)>();
            foreach (var o in r.owned) had.Add((o.piece, (ushort)Mathf.Clamp(o.color, 0, ushort.MaxValue), SavedItems.MapOrZero(o.item)));
            // What they wear, with each piece's item as it is now (renamed, or none if it's gone from the game).
            var look = r.look;
            foreach (PlayerBody.Slot slot in Enum.GetValues(typeof(PlayerBody.Slot)))
            {
                int piece = look.PieceIn(slot), worn = look.ItemIn(slot);
                if (piece != PlayerBody.None && worn != 0) look.Set(slot, (byte)piece, look.ColorIn(slot), SavedItems.MapOrZero(worn));
            }
            body.ServerRestoreOutfit(look, had);
        }
        if (inv != null && r.heldItem != 0)
        {
            if (SavedItems.TryGet(r.heldItem, out int held, out _))
                inv.ServerRestoreHeld(held, r.heldUnits, r.heldPaint, r.heldBoxed, r.heldFromTeam, r.heldOrderedBy);
            else
            {
                // Gone from the game since: paid back to their team.
                SavedItems.Refund(MallManager.GetTeamOf(inv.OwnerClientId), r.heldWorth);
                SavedItems.PayRefunds();
            }
        }
        Debug.Log($"[Saves] {r.name}: clothes{(r.heldItem != 0 ? " and what they were holding" : "")} given back.", this);
    }

    /* ========================= SAVE / LOAD ========================= */

    public string CaptureSave(SaveTeams teams)
    {
        var byName = new Dictionary<string, PlayerRecord>(waiting, StringComparer.OrdinalIgnoreCase);
        var nm = NetworkManager.Singleton;
        if (nm != null && nm.IsServer)
            foreach (var id in nm.ConnectedClientsIds)
                if (Take(nm, id) is PlayerRecord rec) byName[rec.name] = rec;

        var file = new PlayersFile();
        foreach (var rec in byName.Values)
        {
            var copy = JsonUtility.FromJson<PlayerRecord>(JsonUtility.ToJson(rec));
            copy.heldFromTeam = teams.Note(rec.heldFromTeam);
            copy.heldOrderedBy = teams.Note(rec.heldOrderedBy);
            file.players.Add(copy);
        }
        return JsonUtility.ToJson(file);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        var file = JsonUtility.FromJson<PlayersFile>(json);
        if (file == null) return;
        waiting.Clear();
        spots.Clear();
        foreach (var r in file.players)
        {
            if (string.IsNullOrWhiteSpace(r.name)) continue;
            r.heldFromTeam = teams.Map(r.heldFromTeam);
            r.heldOrderedBy = teams.Map(r.heldOrderedBy);
            waiting[r.name] = r; // given back as each one is here (the host straight away)
            if (r.hasSpot) spots[r.name] = (r.spot, r.yaw);
        }
        nextJoinCheck = 0f;
    }
}
