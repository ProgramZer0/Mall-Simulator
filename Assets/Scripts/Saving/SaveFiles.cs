using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// Where saves live and what's in them, for the game (SaveSystem) and the lobby (Load Save doors, the security
/// monitors). Each save slot is a folder under the player's save folder (Application.persistentDataPath/Saves):
///   save.json           the mall (teams and each system's part)
///   save.bak1..3.json   the last saves before it (in case one goes bad)
///   meta.json           what the lobby shows (when, who, the camera names)
///   cam0..5.jpg         the security cameras' pictures
/// </summary>
public static class SaveFiles
{
    public const int CameraCount = 6;
    public const int Backups = 3;

    public static string Root => Path.Combine(Application.persistentDataPath, "Saves");
    public static string Dir(string slot) => Path.Combine(Root, Clean(slot));
    public static string MainFile(string slot) => Path.Combine(Dir(slot), "save.json");
    public static string BackupFile(string slot, int n) => Path.Combine(Dir(slot), $"save.bak{n}.json");
    public static string MetaFile(string slot) => Path.Combine(Dir(slot), "meta.json");
    public static string CameraFile(string slot, int i) => Path.Combine(Dir(slot), $"cam{i}.jpg");

    /// <summary>What the lobby shows for a save.</summary>
    [Serializable]
    public class Meta
    {
        public string slot;
        public string savedAt;       // ISO 8601, local time
        public float playMinutes;    // in this mall, all sessions
        public List<string> players = new();
        public int money;            // all teams together
        public int storesOwned;
        public List<string> cameras = new(); // each picture's camera name
        public List<float> cameraViews = new(); // how much of each picture a monitor shows at once (1 or missing: all, a still)
        public string version;

        public DateTime SavedAt => DateTime.TryParse(savedAt, out var t) ? t : DateTime.MinValue;
    }

    /// <summary>A slot name safe as a folder name.</summary>
    public static string Clean(string slot)
    {
        if (string.IsNullOrWhiteSpace(slot)) return "1";
        var chars = slot.Trim().ToCharArray();
        foreach (char bad in Path.GetInvalidFileNameChars())
            for (int i = 0; i < chars.Length; i++) if (chars[i] == bad) chars[i] = '_';
        return new string(chars);
    }

    public static bool Exists(string slot) => !string.IsNullOrEmpty(slot) && File.Exists(MainFile(slot));

    /// <summary>Every save on this machine, the most recently saved first.</summary>
    public static List<string> AllSlots()
    {
        var slots = new List<(string slot, DateTime at)>();
        try
        {
            if (Directory.Exists(Root))
                foreach (var dir in Directory.GetDirectories(Root))
                {
                    string slot = Path.GetFileName(dir);
                    if (!Exists(slot)) continue;
                    var meta = ReadMeta(slot);
                    slots.Add((slot, meta != null && meta.SavedAt != DateTime.MinValue ? meta.SavedAt : File.GetLastWriteTime(MainFile(slot))));
                }
        }
        catch (Exception e) { Debug.LogWarning($"[Saves] Couldn't list the saves: {e.Message}"); }
        slots.Sort((a, b) => b.at.CompareTo(a.at));
        return slots.ConvertAll(s => s.slot);
    }

    public static string NameFile(string slot) => Path.Combine(Dir(slot), "name.txt");

    /// <summary>A slot's name: the one given it (the filing cabinet), else "Mall 3". A slot can be named before it
    /// has a save (the new mall started in it keeps the name).</summary>
    public static string NameOf(string slot)
    {
        try
        {
            string path = NameFile(slot);
            if (File.Exists(path))
            {
                string n = File.ReadAllText(path).Trim();
                if (n.Length > 0) return n;
            }
        }
        catch (Exception e) { Debug.LogWarning($"[Saves] Couldn't read slot {slot}'s name: {e.Message}"); }
        return DefaultNameOf(slot);
    }

    /// <summary>A slot's name when it hasn't been given one ("Mall 3").</summary>
    public static string DefaultNameOf(string slot) => int.TryParse(slot, out _) ? $"Mall {slot}" : slot;

    public const int MaxNameLength = 40;

    /// <summary>The folder deleted saves are moved into (hidden from the game; can be put back by hand).</summary>
    public static string DeletedRoot => Path.Combine(Root, ".deleted");

    /// <summary>
    /// Delete a save: its folder (save, backups, pictures, name) is moved into Saves/.deleted, where the game never
    /// looks, so a mistake can still be fixed by moving it back. False if it couldn't be.
    /// </summary>
    public static bool Delete(string slot)
    {
        try
        {
            string dir = Dir(slot);
            if (!Directory.Exists(dir)) return false;
            foreach (var key in new List<string>(cameraCache.Keys))
                if (key.StartsWith(dir, StringComparison.Ordinal))
                {
                    if (cameraCache[key].tex != null) UnityEngine.Object.Destroy(cameraCache[key].tex);
                    cameraCache.Remove(key);
                }
            Directory.CreateDirectory(DeletedRoot);
            string to = Path.Combine(DeletedRoot, $"{Clean(slot)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.Move(dir, to);
            if (PlayerPrefs.GetString("MallSim.LastSave", "") == slot) LastPlayed = null;
            Debug.Log($"[Saves] Save {slot} deleted (moved to {to}).");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[Saves] Couldn't delete save {slot}: {e.Message}");
            return false;
        }
    }

    /// <summary>Give a slot a name (empty: back to "Mall 3").</summary>
    public static void SetName(string slot, string name)
    {
        try
        {
            name = (name ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
            if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength).Trim();
            if (name.Length == 0) { if (File.Exists(NameFile(slot))) File.Delete(NameFile(slot)); return; }
            Directory.CreateDirectory(Dir(slot));
            File.WriteAllText(NameFile(slot), name);
        }
        catch (Exception e) { Debug.LogWarning($"[Saves] Couldn't name slot {slot}: {e.Message}"); }
    }

    /// <summary>The first slot number ("1", "2"...) with no save in it, for a new mall.</summary>
    public static string FirstFreeSlot()
    {
        for (int i = 1; i < 1000; i++) if (!Exists(i.ToString())) return i.ToString();
        return DateTime.Now.ToString("yyyyMMdd-HHmmss");
    }

    /// <summary>The save played most recently on this machine (null: none yet).</summary>
    public static string LastPlayed
    {
        get { var s = PlayerPrefs.GetString("MallSim.LastSave", ""); return Exists(s) ? s : null; }
        set { PlayerPrefs.SetString("MallSim.LastSave", value ?? ""); PlayerPrefs.Save(); }
    }

    public static Meta ReadMeta(string slot)
    {
        try
        {
            string path = MetaFile(slot);
            return File.Exists(path) ? JsonUtility.FromJson<Meta>(File.ReadAllText(path)) : null;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[Saves] Couldn't read save {slot}'s details: {e.Message}");
            return null;
        }
    }

    /// <summary>One line about a save, for prompts ("Caleb, Sam · 3 stores · saved Dec 21, 10:42 PM").</summary>
    public static string Describe(string slot)
    {
        var m = ReadMeta(slot);
        if (m == null) return Exists(slot) ? "saved" : "empty";
        string who = m.players.Count == 0 ? "" : string.Join(", ", m.players.GetRange(0, Mathf.Min(3, m.players.Count))) +
                                                   (m.players.Count > 3 ? $" +{m.players.Count - 3}" : "") + " · ";
        return $"{who}{m.storesOwned} store{(m.storesOwned == 1 ? "" : "s")} · saved {m.SavedAt:MMM d, h:mm tt}";
    }

    private static readonly Dictionary<string, (DateTime time, Texture2D tex)> cameraCache = new();

    /// <summary>A save's security camera picture (null: none). Cached until the file changes.</summary>
    public static Texture2D LoadCamera(string slot, int i)
    {
        string path = CameraFile(slot, i);
        if (!File.Exists(path)) return null;
        DateTime t = File.GetLastWriteTimeUtc(path);
        if (cameraCache.TryGetValue(path, out var c) && c.time == t && c.tex != null) return c.tex;
        var tex = new Texture2D(2, 2, TextureFormat.RGB24, false) { name = $"{slot} cam{i}", wrapMode = TextureWrapMode.Clamp };
        if (!tex.LoadImage(File.ReadAllBytes(path))) { UnityEngine.Object.Destroy(tex); return null; }
        if (c.tex != null) UnityEngine.Object.Destroy(c.tex);
        cameraCache[path] = (t, tex);
        return tex;
    }
}
