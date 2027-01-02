using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Saves and loads the mall (host only). Goes on the MallManager object; MallManager adds one if it's missing.
///
/// - Which save: the one picked in the lobby (MallConnection.PendingSave), loaded before stores are handed
///   out; a new mall goes into the first free slot ("1", "2"...).
/// - When: every Autosave Minutes, when the host presses Save Key (F5) or calls SaveNow, and when the host
///   leaves the mall or quits. The last saves are kept as backups.
/// - What: every ISaveable in the scene (stores, money... more systems join as they're done), the teams with
///   their players' names, and the security cameras' pictures (SecurityCamera) for the lobby monitors.
/// - Teams: players get their team (and stores) back by name when they join. While saving is on, a team whose
///   players all left keeps its stores (Keep Absent Teams), so a friend who drops out still has theirs.
/// </summary>
public class SaveSystem : MonoBehaviour
{
    [Tooltip("Save this often while the host plays, in minutes (0: never by itself).")]
    [SerializeField, Min(0f)] private float autosaveMinutes = 5f;
    [Tooltip("The host saves now with this key (None: no key).")]
    [SerializeField] private KeyCode saveKey = KeyCode.F5;
    [Tooltip("Save when the host leaves the mall or quits the game.")]
    [SerializeField] private bool saveOnLeave = true;
    [Tooltip("A team whose players all left keeps its stores, money and progress (they're in the save, and theirs " +
             "again when one of them joins). Off: their stores are freed as before.")]
    [SerializeField] private bool keepAbsentTeams = true;
    [Tooltip("Picture size of each security camera, in pixels.")]
    [SerializeField] private Vector2Int cameraSize = new(640, 360);
    [Tooltip("Log what's saved and loaded.")]
    [SerializeField] private bool logSaves = true;

    public static SaveSystem Instance { get; private set; }

    /// <summary>The slot this mall saves into (null until it's set: a client never has one).</summary>
    public string Slot { get; private set; }
    /// <summary>True once loading (or starting new) is done: saves can happen.</summary>
    public bool Ready { get; private set; }
    public bool KeepAbsentTeams => keepAbsentTeams && Ready;

    public event Action<string> Saved; // (slot)

    private float nextAutosave, playMinutesBefore, sessionStart;
    private bool saving, savedOnLeave;
    private bool spreading;                                  // a spread save (SaveSpread) under way
    private System.Threading.Tasks.Task spreadWrite;         // its file being written
    // Teams and the names of players who've been on them (this session and from the save).
    private readonly Dictionary<ulong, HashSet<string>> teamNames = new();
    private readonly HashSet<ulong> claimed = new(); // loaded teams someone has come back to

    private static bool IsHost => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;

    private void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        sessionStart = Time.realtimeSinceStartup;
        // The mall's items and carts (their own save part).
        if (!TryGetComponent<WorldItemsSave>(out _)) gameObject.AddComponent<WorldItemsSave>();
        // The players (by name): clothes, outfit, what's in their hands.
        if (!TryGetComponent<PlayersSave>(out _)) gameObject.AddComponent<PlayersSave>();
    }

    private void OnEnable()
    {
        Application.wantsToQuit += OnWantsToQuit;
    }

    private void OnDisable()
    {
        Application.wantsToQuit -= OnWantsToQuit;
        if (MallManager.Instance != null) MallManager.Instance.TeamsChanged -= RememberTeams;
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    /// <summary>Host, from MallConnection.Leave before the mall closes (everything's still there): save.</summary>
    public void SaveBeforeLeaving()
    {
        if (saveOnLeave && Ready && IsHost && !savedOnLeave) { savedOnLeave = true; SaveNow("leaving"); }
    }

    private bool OnWantsToQuit()
    {
        if (saveOnLeave && Ready && IsHost && !savedOnLeave) { savedOnLeave = true; SaveNow("quitting"); }
        return true;
    }

    private void Update()
    {
        if (!Ready || !IsHost) return;
        if (saveKey != KeyCode.None && Input.GetKeyDown(saveKey)) SaveSpread("F5");
        else if (autosaveMinutes > 0f && Time.realtimeSinceStartup >= nextAutosave) SaveSpread("autosave");
    }

    /* ========================= LOADING ========================= */

    /// <summary>
    /// Host, from MallManager once the stores are spawned and before anyone's given a store: load the save the
    /// lobby picked, or pick a free slot for a new mall.
    /// </summary>
    public IEnumerator LoadPending()
    {
        if (!IsHost) yield break;
        string pending = MallConnection.PendingSave;
        MallConnection.PendingSave = null;
        if (MallManager.Instance != null) { MallManager.Instance.TeamsChanged -= RememberTeams; MallManager.Instance.TeamsChanged += RememberTeams; }

        if (string.IsNullOrEmpty(pending) || pending == OfficeMall.NewMall || !SaveFiles.Exists(pending))
        {
            if (!string.IsNullOrEmpty(pending) && pending != OfficeMall.NewMall)
                Debug.LogWarning($"[Saves] There's no save {pending}: starting a new mall in it.", this);
            Slot = !string.IsNullOrEmpty(pending) && pending != OfficeMall.NewMall ? pending : SaveFiles.FirstFreeSlot();
            Begin();
            if (logSaves) Debug.Log($"[Saves] New mall: it saves into slot {Slot}.", this);
            yield break;
        }

        Slot = pending;
        // Everything that's saved must be spawned before it's restored.
        float giveUp = Time.realtimeSinceStartup + 10f;
        while (Time.realtimeSinceStartup < giveUp && Saveables().OfType<NetworkBehaviour>().Any(n => !n.IsSpawned)) yield return null;

        SaveData data = Read(Slot, out string from);
        if (data == null)
        {
            Debug.LogError($"[Saves] Save {Slot} couldn't be read (nor its backups): starting a new mall in it. The old files " +
                           $"are left in {SaveFiles.Dir(Slot)}.", this);
            Begin();
            yield break;
        }

        var teams = new SaveTeams();
        teamNames.Clear();
        foreach (var t in data.teams)
            teamNames[teams.Map(t.id)] = new HashSet<string>(t.names ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        playMinutesBefore = data.playMinutes;

        var sections = data.sections.ToDictionary(s => s.key, s => s.json);
        int restored = 0;
        var problems = new List<string>();
        foreach (var s in Saveables().OrderBy(x => x.SaveOrder))
        {
            if (!sections.TryGetValue(s.SaveKey, out var json)) continue;
            try { s.RestoreSave(json, teams); restored++; }
            catch (Exception e) { problems.Add($"{s.SaveKey}: {e.Message}"); Debug.LogException(e, s as UnityEngine.Object); }
        }
        SavedItems.PayRefunds(); // things gone from the game since this was saved: their worth back to their teams
        Begin();
        SaveFiles.LastPlayed = Slot;
        if (logSaves)
            Debug.Log($"[Saves] Loaded save {Slot}{(from != null ? $" (from {from})" : "")}: {restored} part(s), {data.teams.Count} team(s)" +
                      (problems.Count > 0 ? $"; problems: {string.Join("; ", problems)}" : "") + ".", this);
    }

    private void Begin()
    {
        Ready = true;
        nextAutosave = Time.realtimeSinceStartup + autosaveMinutes * 60f;
        RememberTeams();
    }

    /// <summary>
    /// Host, from MallManager when a player joins: their saved team, by name (false: none, they start as usual).
    /// Two players with one name: the first to join gets it.
    /// </summary>
    public bool TryClaimTeam(ulong clientId, out ulong teamId)
    {
        teamId = 0;
        if (!Ready || MallConnection.Instance == null) return false;
        string name = MallConnection.Instance.NameOf(clientId);
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var kv in teamNames)
        {
            if (kv.Key < SaveTeams.LoadedBase || !kv.Value.Contains(name)) continue;
            // Someone else with that name is already on it: not them.
            bool taken = false;
            foreach (var id in NetworkManager.Singleton.ConnectedClientsIds)
                if (id != clientId && MallManager.GetTeamOf(id) == kv.Key &&
                    string.Equals(MallConnection.Instance.NameOf(id), name, StringComparison.OrdinalIgnoreCase)) taken = true;
            if (taken) continue;
            teamId = kv.Key;
            claimed.Add(kv.Key);
            if (logSaves) Debug.Log($"[Saves] {name} is back: their team and stores are theirs again.", this);
            return true;
        }
        return false;
    }

    // Who's on which team now (names), added to who's been on them.
    private void RememberTeams()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsServer || MallConnection.Instance == null) return;
        foreach (var id in nm.ConnectedClientsIds)
        {
            string name = MallConnection.Instance.NameOf(id);
            if (string.IsNullOrWhiteSpace(name)) continue;
            // Not on a team yet (just joined, or a loaded mall waiting to give them theirs back): nothing to note.
            // (Noting them as a team of one would take their name off their saved team, and they'd get a new store.)
            if (!MallManager.IsOnATeam(id)) continue;
            ulong team = MallManager.GetTeamOf(id);
            foreach (var kv in teamNames) if (kv.Key != team) kv.Value.Remove(name); // moved teams
            if (!teamNames.TryGetValue(team, out var set)) teamNames[team] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(name);
        }
    }

    /* ========================= SAVING ========================= */

    /// <summary>Host: save the mall now (why: for the log).</summary>
    public bool SaveNow(string why = "saved")
    {
        if (!Ready || !IsHost || saving || string.IsNullOrEmpty(Slot)) return false;
        // A spread save still writing: let it finish first (this one writes the same files right after).
        if (spreadWrite != null && !spreadWrite.IsCompleted) { try { spreadWrite.Wait(); } catch { } }
        saving = true;
        try
        {
            var data = Gather();
            Directory.CreateDirectory(SaveFiles.Dir(Slot));
            WriteWithBackups(Slot, JsonUtility.ToJson(data, true));
            var meta = BuildMeta(data);
            meta.cameras = SecurityCamera.CaptureAll(Slot, cameraSize, SaveFiles.CameraCount, out var views);
            meta.cameraViews = views;
            File.WriteAllText(SaveFiles.MetaFile(Slot), JsonUtility.ToJson(meta, true));
            SaveFiles.LastPlayed = Slot;
            nextAutosave = Time.realtimeSinceStartup + autosaveMinutes * 60f;
            if (logSaves) Debug.Log($"[Saves] Saved slot {Slot} ({why}): {data.sections.Count} part(s), {data.teams.Count} team(s).", this);
            Saved?.Invoke(Slot);
            if (why == "F5" && NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyClientText(NetworkManager.ServerClientId, "Saved", $"The mall is saved (slot {Slot}).");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError($"[Saves] Saving slot {Slot} failed: {e.Message}", this);
            Debug.LogException(e, this);
            return false;
        }
        finally { saving = false; }
    }

    // What's saved, from everything that saves (main thread: it reads the game).
    private SaveData Gather()
    {
        RememberTeams();
        var teams = new SaveTeams();
        var data = new SaveData
        {
            version = SaveData.CurrentVersion,
            savedAt = DateTime.Now.ToString("o"),
            playMinutes = PlayMinutes,
            gameVersion = Application.version,
        };
        foreach (var s in Saveables())
        {
            try { data.sections.Add(new SaveData.Section { key = s.SaveKey, json = s.CaptureSave(teams) }); }
            catch (Exception e) { Debug.LogException(e, s as UnityEngine.Object); }
        }
        // Every team the save mentions, and every team someone's been on, with the names.
        var ids = new HashSet<ulong>(teams.Used);
        foreach (var kv in teamNames) if (kv.Value.Count > 0) ids.Add(kv.Key);
        foreach (var id in ids)
            data.teams.Add(new SaveData.TeamRecord
            {
                id = id,
                names = teamNames.TryGetValue(id, out var n) ? n.OrderBy(x => x).ToList() : new List<string>()
            });

        return data;
    }

    /// <summary>
    /// Host: save without a hitch (autosave, F5). The game is read in one frame, the file is written on another
    /// thread, and the security cameras take their pictures one per frame. Leaving and quitting still save all
    /// at once (SaveNow), since there's no next frame.
    /// </summary>
    public void SaveSpread(string why)
    {
        if (!Ready || !IsHost || saving || spreading || string.IsNullOrEmpty(Slot)) return;
        StartCoroutine(SavingSpread(why));
    }

    private IEnumerator SavingSpread(string why)
    {
        spreading = true;
        string slot = Slot;
        nextAutosave = Time.realtimeSinceStartup + autosaveMinutes * 60f;
        SaveData data;
        SaveFiles.Meta meta;
        System.Threading.Tasks.Task write;
        try
        {
            data = Gather();
            meta = BuildMeta(data);
            spreadWrite = write = System.Threading.Tasks.Task.Run(() =>
            {
                Directory.CreateDirectory(SaveFiles.Dir(slot));
                WriteWithBackups(slot, JsonUtility.ToJson(data, true)); // (JsonUtility works off the main thread)
            });
        }
        catch (Exception e)
        {
            Debug.LogError($"[Saves] Saving slot {slot} failed: {e.Message}", this);
            Debug.LogException(e, this);
            spreading = false;
            yield break;
        }

        var names = new List<string>();
        var views = new List<float>();
        yield return SecurityCamera.CaptureSpread(slot, cameraSize, SaveFiles.CameraCount, names, views);
        while (!write.IsCompleted) yield return null;

        try
        {
            if (write.IsFaulted) throw write.Exception?.GetBaseException() ?? new Exception("write failed");
            meta.cameras = names;
            meta.cameraViews = views;
            File.WriteAllText(SaveFiles.MetaFile(slot), JsonUtility.ToJson(meta, true));
            SaveFiles.LastPlayed = slot;
            if (logSaves) Debug.Log($"[Saves] Saved slot {slot} ({why}, spread): {data.sections.Count} part(s), {data.teams.Count} team(s).", this);
            Saved?.Invoke(slot);
            if (why == "F5" && NotificationManager.Instance != null)
                NotificationManager.Instance.ServerNotifyClientText(NetworkManager.ServerClientId, "Saved", $"The mall is saved (slot {slot}).");
        }
        catch (Exception e)
        {
            Debug.LogError($"[Saves] Saving slot {slot} failed: {e.Message}", this);
            Debug.LogException(e, this);
        }
        finally { spreading = false; }
    }

    private float PlayMinutes => playMinutesBefore + (Time.realtimeSinceStartup - sessionStart) / 60f;

    private SaveFiles.Meta BuildMeta(SaveData data)
    {
        var meta = new SaveFiles.Meta
        {
            slot = Slot,
            savedAt = data.savedAt,
            playMinutes = data.playMinutes,
            version = Application.version,
        };
        foreach (var t in data.teams) meta.players.AddRange(t.names);
        meta.players = meta.players.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (MallManager.Instance != null)
            foreach (var plot in FindObjectsByType<StorePlot>(FindObjectsSortMode.None)) if (plot.HasOwner) meta.storesOwned++;
        if (EconomyManager.Instance != null)
            foreach (var t in data.teams) meta.money += EconomyManager.Instance.GetTeamMoney(t.id);
        return meta;
    }

    // Write to a temporary file, then move the older saves down one backup and put it in place: a crash halfway
    // never leaves a broken save as the only one.
    private static void WriteWithBackups(string slot, string json)
    {
        string main = SaveFiles.MainFile(slot), temp = main + ".tmp";
        File.WriteAllText(temp, json);
        for (int n = SaveFiles.Backups; n >= 1; n--)
        {
            string to = SaveFiles.BackupFile(slot, n);
            string from = n == 1 ? main : SaveFiles.BackupFile(slot, n - 1);
            if (!File.Exists(from)) continue;
            if (File.Exists(to)) File.Delete(to);
            File.Move(from, to);
        }
        File.Move(temp, main);
    }

    // The save, or the newest backup that reads (from: which backup, null: the save itself).
    private static SaveData Read(string slot, out string from)
    {
        from = null;
        var files = new List<string> { SaveFiles.MainFile(slot) };
        for (int n = 1; n <= SaveFiles.Backups; n++) files.Add(SaveFiles.BackupFile(slot, n));
        foreach (var f in files)
        {
            try
            {
                if (!File.Exists(f)) continue;
                var data = JsonUtility.FromJson<SaveData>(File.ReadAllText(f));
                if (data == null || data.sections == null) continue;
                data.teams ??= new List<SaveData.TeamRecord>();
                if (f != files[0]) { from = Path.GetFileName(f); Debug.LogWarning($"[Saves] Save {slot} was damaged: loaded its backup {from}."); }
                return data;
            }
            catch (Exception e) { Debug.LogWarning($"[Saves] {Path.GetFileName(f)} in save {slot} couldn't be read: {e.Message}"); }
        }
        return null;
    }

    private static IEnumerable<ISaveable> Saveables()
    {
        var keys = new HashSet<string>();
        foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (mb is ISaveable s && keys.Add(s.SaveKey)) yield return s;
    }

    /// <summary>A save file.</summary>
    [Serializable]
    public class SaveData
    {
        public const int CurrentVersion = 1;
        public int version;
        public string savedAt;
        public float playMinutes;
        public string gameVersion;
        public List<TeamRecord> teams = new();
        public List<Section> sections = new();

        [Serializable]
        public class TeamRecord
        {
            public ulong id;
            public List<string> names = new();
        }

        [Serializable]
        public class Section
        {
            public string key;
            public string json;
        }
    }
}
