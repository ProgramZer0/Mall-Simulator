using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

/// <summary>
/// F1 (Bug Report Settings): a box to say what happened, then a report is saved as a zip
/// (persistentDataPath/BugReports) and, with a Discord webhook set, posted to it.
///
/// In the zip:
/// - report.txt: what they typed; game version, time, scene; system (CPU, GPU, memory, screen, quality);
///   performance (fps now, average, 1% low, worst frame, the last few minutes second by second, memory);
///   network (host or client, players, ping, join code); game (team, money, level, stores, customers, UI);
///   every error and exception this session (counted, with the first stack trace); anything added with
///   BugReporter.AddInfo.
/// - session.log: everything logged this session, time-stamped (Keep Lines).
/// - Player.log / Player-prev.log: Unity's own log files (the end of them), the previous one shows a crash.
/// - playtest.txt: this run's PlaytestLog (stats every 10 s, hitches, joins and leaves, F2 marks).
/// - screenshot.jpg.
/// Made by itself at start (no setup), and kept between scenes.
/// </summary>
public class BugReporter : MonoBehaviour
{
    private static BugReporter instance;
    private static readonly List<(string name, Func<string> info)> extras = new();

    /// <summary>More for the report: called when a report's made (keep it quick; exceptions are caught).</summary>
    public static void AddInfo(string name, Func<string> info)
    {
        extras.RemoveAll(e => e.name == name);
        if (info != null) extras.Add((name, info));
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (instance != null) return;
        var go = new GameObject("[BugReporter]") { hideFlags = HideFlags.HideInHierarchy };
        DontDestroyOnLoad(go);
        instance = go.AddComponent<BugReporter>();
    }

    private BugReportSettings settings;

    // The session's log, and its errors (counted).
    private readonly object logLock = new();
    private readonly Queue<string> lines = new();
    private readonly Dictionary<string, (int count, string first, string stack, LogType type)> errors = new();
    private int warnings;

    // Performance: the last frames, and the last minutes a second at a time.
    private readonly float[] frames = new float[1200];
    private int frameAt, frameCount;
    private readonly Queue<string> seconds = new();
    private float secondStart; private int secondFrames; private float secondWorst;

    // The box.
    private bool open, sending;
    private string note = "", status;
    private float statusUntil;
    private byte[] shot;
    private Action draw;
    private Rect window;

    private void Awake()
    {
        settings = Resources.Load<BugReportSettings>("BugReportSettings");
        if (settings == null) settings = ScriptableObject.CreateInstance<BugReportSettings>();
        Application.logMessageReceivedThreaded += OnLog;
        secondStart = Time.unscaledTime;
    }

    private void OnDestroy() => Application.logMessageReceivedThreaded -= OnLog;

    private void OnLog(string message, string stack, LogType type)
    {
        string stamp = DateTime.Now.ToString("HH:mm:ss.fff");
        lock (logLock)
        {
            lines.Enqueue($"[{stamp}] {Tag(type)} {message}" +
                          (type is LogType.Error or LogType.Exception or LogType.Assert && !string.IsNullOrEmpty(stack)
                              ? "\n" + stack.TrimEnd() : ""));
            while (lines.Count > settings.keepLines) lines.Dequeue();
            if (type == LogType.Warning) warnings++;
            if (type is LogType.Error or LogType.Exception or LogType.Assert)
            {
                string key = message.Length > 300 ? message.Substring(0, 300) : message;
                errors[key] = errors.TryGetValue(key, out var e) ? (e.count + 1, e.first, e.stack, e.type) : (1, stamp, stack, type);
            }
        }
    }

    private static string Tag(LogType t) => t switch
    {
        LogType.Error => "ERROR", LogType.Exception => "EXCEPTION", LogType.Assert => "ASSERT",
        LogType.Warning => "warn", _ => "info",
    };

    private void Update()
    {
        // Frame times.
        float dt = Time.unscaledDeltaTime;
        frames[frameAt] = dt;
        frameAt = (frameAt + 1) % frames.Length;
        frameCount = Mathf.Min(frameCount + 1, frames.Length);
        secondFrames++;
        secondWorst = Mathf.Max(secondWorst, dt);
        if (Time.unscaledTime - secondStart >= 1f)
        {
            float span = Time.unscaledTime - secondStart;
            seconds.Enqueue($"{DateTime.Now:HH:mm:ss}  {secondFrames / span,5:0} fps  worst {secondWorst * 1000f,5:0} ms");
            while (seconds.Count > 300) seconds.Dequeue();
            secondStart = Time.unscaledTime;
            secondFrames = 0;
            secondWorst = 0f;
        }

        if (!open && !sending && Input.GetKeyDown(settings.key)) StartCoroutine(Open());
        if (open && !sending && Input.GetKeyDown(KeyCode.Escape)) { UIState.MarkEscapeTaken(); Close(); }
        if (status != null && !open && Time.unscaledTime > statusUntil) { status = null; ImGuiHost.Set(this, null); }
    }

    private IEnumerator Open()
    {
        shot = null;
        if (settings.screenshot)
        {
            yield return new WaitForEndOfFrame();
            try
            {
                var tex = ScreenCapture.CaptureScreenshotAsTexture();
                shot = tex.EncodeToJPG(80);
                Destroy(tex);
            }
            catch (Exception e) { Debug.LogWarning($"[BugReporter] No screenshot: {e.Message}"); }
        }
        open = true;
        note = "";
        status = null;
        window = new Rect(Screen.width * 0.5f - 260f, Screen.height * 0.5f - 170f, 520f, 340f);
        UIState.OpenMenu(this);
        ImGuiHost.Set(this, draw ??= Draw);
    }

    private void Close()
    {
        open = false;
        UIState.CloseMenu(this);
        if (status == null) ImGuiHost.Set(this, null);
    }

    private void Draw()
    {
        if (open)
        {
            window = GUI.ModalWindow(91731, window, DrawWindow, "Report a bug");
            return;
        }
        if (status == null) return;
        var style = new GUIStyle(GUI.skin.box) { fontSize = 14, alignment = TextAnchor.MiddleCenter, wordWrap = true };
        GUI.Box(new Rect(Screen.width * 0.5f - 230f, 20f, 460f, 56f), status, style);
    }

    private void DrawWindow(int id)
    {
        GUILayout.Label("What happened? What were you doing, and what did you expect? (Everything else is added for you.)");
        GUI.SetNextControlName("BugNote");
        note = GUILayout.TextArea(note, 2000, GUILayout.ExpandHeight(true));
        if (GUI.GetNameOfFocusedControl() != "BugNote") GUI.FocusControl("BugNote");
        GUILayout.Label(shot != null ? "A screenshot from when you pressed the key is attached." : "No screenshot.");
        if (status != null) GUILayout.Label(status);
        GUILayout.BeginHorizontal();
        GUI.enabled = !sending;
        if (GUILayout.Button(sending ? "Sending..." : "Send", GUILayout.Height(30f))) StartCoroutine(Send());
        if (GUILayout.Button("Cancel", GUILayout.Height(30f))) Close();
        GUI.enabled = true;
        GUILayout.EndHorizontal();
        GUI.DragWindow();
    }

    private IEnumerator Send()
    {
        sending = true;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string who = SafeName(LocalName());
        string dir = Path.Combine(Application.persistentDataPath, "BugReports");
        string zipPath = Path.Combine(dir, $"bug_{stamp}_{who}.zip");
        string report = "";
        bool saved = false;
        try
        {
            Directory.CreateDirectory(dir);
            report = BuildReport();
            using (var file = new FileStream(zipPath, FileMode.Create))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                Add(zip, "report.txt", Encoding.UTF8.GetBytes(report));
                string session;
                lock (logLock) session = string.Join("\n", lines);
                Add(zip, "session.log", Encoding.UTF8.GetBytes(session));
                AddTail(zip, "Player.log", Application.consoleLogPath);
                if (!string.IsNullOrEmpty(Application.consoleLogPath))
                    AddTail(zip, "Player-prev.log", Path.Combine(Path.GetDirectoryName(Application.consoleLogPath) ?? "", "Player-prev.log"));
                AddTail(zip, "playtest.txt", PlaytestLog.FilePath); // stats every 10 s, hitches, joins and leaves
                if (shot != null) Add(zip, "screenshot.jpg", shot);
            }
            saved = true;
            Debug.Log($"[BugReporter] Saved {zipPath}");
        }
        catch (Exception e) { Debug.LogException(e); }

        string result = saved ? $"Saved: {zipPath}" : "Couldn't save the report (see the log).";
        if (saved && !string.IsNullOrEmpty(settings.discordWebhook))
        {
            string summary = $"**Bug report** from **{LocalName()}** ({Role()}) at {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
                             $"Version {Application.version}, scene {SceneManager.GetActiveScene().name}, " +
                             $"{ErrorCount()} error(s) this session\n> " + Trim(note.Replace("\n", "\n> "), 1500);
            // The multipart body is built by hand: UnityWebRequest's own (List<IMultipartFormSection>) makes Discord
            // drop the connection (curl error 92, HTTP/2 PROTOCOL_ERROR).
            byte[] zipBytes = File.ReadAllBytes(zipPath);
            bool zipFits = zipBytes.Length <= MaxDiscordBytes - (shot?.Length ?? 0) - 64 * 1024;
            var files = new List<(string name, byte[] data, string type)>();
            if (zipFits) files.Add((Path.GetFileName(zipPath), zipBytes, "application/zip"));
            if (shot != null) files.Add(("screenshot.jpg", shot, "image/jpeg"));
            string text = zipFits ? summary : summary + $"\n(The zip was too big to attach, {zipBytes.Length / 1048576f:0.0} MB: it's saved on their machine.)";

            string error = null;
            yield return StartCoroutine(PostToDiscord(text, files, e => error = e));
            if (error != null && files.Count > 0)
            {
                // Try once more with just the text, so at least the note gets through.
                Debug.LogWarning($"[BugReporter] Discord (with files): {error}. Trying again without them.");
                string firstError = error;
                error = null;
                yield return StartCoroutine(PostToDiscord(summary + "\n(Couldn't attach the files: " + firstError + ")",
                                           new List<(string, byte[], string)>(), e => error = e));
            }
            bool ok = error == null;
            result = ok ? "Sent, thanks! (A copy's saved too.)" : $"Saved, but sending failed ({error}). The zip is at {zipPath}";
            if (!ok) Debug.LogWarning($"[BugReporter] Discord: {error}");
        }

        sending = false;
        status = result;
        statusUntil = Time.unscaledTime + 6f;
        if (saved) Close();
    }

    /* ---------- sending ---------- */

    // Discord's webhook upload limit (10 MB without boosts).
    private const int MaxDiscordBytes = 10 * 1024 * 1024;

    /// <summary>Post a message with files to the Discord webhook. Calls done(null) when it worked, else done(why).</summary>
    private IEnumerator PostToDiscord(string text, List<(string name, byte[] data, string type)> files, Action<string> done)
    {
        string boundary = "----MallSimBug" + Guid.NewGuid().ToString("N");
        var body = new MemoryStream();
        void Write(string str) { var b = Encoding.UTF8.GetBytes(str); body.Write(b, 0, b.Length); }

        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n");
        Write("{\"content\":" + Json(Trim(text, 1900)) + "}\r\n");
        for (int i = 0; i < files.Count; i++)
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"files[{i}]\"; filename=\"{files[i].name}\"\r\n" +
                  $"Content-Type: {files[i].type}\r\n\r\n");
            body.Write(files[i].data, 0, files[i].data.Length);
            Write("\r\n");
        }
        Write($"--{boundary}--\r\n");

        string url = (settings.discordWebhook ?? "").Trim();
        string contentType = $"multipart/form-data; boundary={boundary}";
        byte[] bytes = body.ToArray();

        // First with .NET's HttpClient over HTTP/1.1: Unity's own web requests (curl, HTTP/2) get their connection
        // dropped by Discord on some machines (curl error 92 / "Unable to read data").
        var task = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                using var msg = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url)
                {
                    Version = new Version(1, 1),
                    Content = new System.Net.Http.ByteArrayContent(bytes),
                };
                msg.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                using var response = await client.SendAsync(msg).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return null;
                string reply = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return $"{(int)response.StatusCode} {response.ReasonPhrase} {reply}".Trim();
            }
            catch (Exception e)
            {
                var inner = e;
                while (inner.InnerException != null) inner = inner.InnerException;
                return $"{e.GetType().Name}: {e.Message}" + (inner != e ? $" ({inner.Message})" : "");
            }
        });
        while (!task.IsCompleted) yield return null;
        string netError = task.Result;
        if (netError == null) { done(null); yield break; }
        Debug.LogWarning($"[BugReporter] HttpClient: {netError}. Trying UnityWebRequest.");

        // Then Unity's way.
        using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
        {
            uploadHandler = new UploadHandlerRaw(bytes) { contentType = contentType },
            downloadHandler = new DownloadHandlerBuffer(),
            timeout = 60,
        };
        req.SetRequestHeader("Content-Type", contentType);
        yield return req.SendWebRequest();
        if (req.result == UnityWebRequest.Result.Success) done(null);
        else done($"HttpClient: {netError} | UnityWebRequest: {req.responseCode} {req.error} {req.downloadHandler?.text}".Trim());
    }

    /* ---------- the report ---------- */

    private string BuildReport()
    {
        var sb = new StringBuilder(8192);
        void Header(string t) => sb.Append("\n== ").Append(t).Append(" ==\n");
        void Try(Action a) { try { a(); } catch (Exception e) { sb.Append("  (couldn't read: ").Append(e.Message).Append(")\n"); } }

        sb.Append("WHAT HAPPENED\n").Append(string.IsNullOrWhiteSpace(note) ? "(nothing typed)" : note.Trim()).Append('\n');

        Header("Game");
        sb.Append($"  Version {Application.version}   Unity {Application.unityVersion}   Build {Application.buildGUID}\n");
        sb.Append($"  Time {DateTime.Now:yyyy-MM-dd HH:mm:ss} (UTC{DateTimeOffset.Now:zzz})   Played {Time.realtimeSinceStartup / 60f:0.0} min\n");
        sb.Append($"  Scene {SceneManager.GetActiveScene().name}   Editor {Application.isEditor}   Platform {Application.platform}\n");

        Header("System");
        sb.Append($"  OS {SystemInfo.operatingSystem}\n");
        sb.Append($"  CPU {SystemInfo.processorType} ({SystemInfo.processorCount} threads)   RAM {SystemInfo.systemMemorySize} MB\n");
        sb.Append($"  GPU {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsMemorySize} MB, {SystemInfo.graphicsDeviceType}, {SystemInfo.graphicsDeviceVersion})\n");
        sb.Append($"  Screen {Screen.width}x{Screen.height} @ {Screen.currentResolution.refreshRateRatio.value:0} Hz, {Screen.fullScreenMode}   " +
                  $"Quality {QualitySettings.names[QualitySettings.GetQualityLevel()]}   VSync {QualitySettings.vSyncCount}   Target fps {Application.targetFrameRate}\n");

        Header("Performance");
        Try(() => sb.Append(Performance()));

        Header("Network");
        Try(() => sb.Append(Network()));

        Header("Player and mall");
        Try(() => sb.Append(Mall()));

        foreach (var (name, info) in extras)
        {
            Header(name);
            Try(() => sb.Append(info?.Invoke()).Append('\n'));
        }

        Header($"Errors this session ({ErrorCount()} total, {warnings} warnings)");
        lock (logLock)
        {
            if (errors.Count == 0) sb.Append("  none\n");
            foreach (var kv in errors)
            {
                sb.Append($"  x{kv.Value.count}  {kv.Value.type}  first at {kv.Value.first}\n  {kv.Key}\n");
                if (!string.IsNullOrEmpty(kv.Value.stack)) sb.Append("    ").Append(kv.Value.stack.TrimEnd().Replace("\n", "\n    ")).Append('\n');
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    private string Performance()
    {
        var sb = new StringBuilder();
        if (frameCount > 0)
        {
            var list = new List<float>(frameCount);
            for (int i = 0; i < frameCount; i++) list.Add(frames[i]);
            list.Sort();
            float sum = 0f;
            foreach (float f in list) sum += f;
            float avg = sum / list.Count;
            float low1 = list[Mathf.Clamp(Mathf.FloorToInt(list.Count * 0.99f), 0, list.Count - 1)];
            sb.Append($"  Last {list.Count} frames: avg {1f / avg:0} fps ({avg * 1000f:0.0} ms), 1% low {1f / low1:0} fps, " +
                      $"worst {list[^1] * 1000f:0} ms\n");
        }
        sb.Append($"  Memory: {Profiler.GetTotalAllocatedMemoryLong() / 1048576} MB allocated, " +
                  $"{Profiler.GetTotalReservedMemoryLong() / 1048576} MB reserved, managed {GC.GetTotalMemory(false) / 1048576} MB, " +
                  $"GC runs {GC.CollectionCount(0)}\n");
        sb.Append("  Last minutes, second by second:\n");
        foreach (var s in seconds) sb.Append("    ").Append(s).Append('\n');
        return sb.ToString();
    }

    private string Network()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening) return "  Not connected\n";
        var sb = new StringBuilder();
        var conn = MallConnection.Instance;
        sb.Append($"  {Role()}   Local client {nm.LocalClientId}   Mode {(conn != null ? conn.CurrentMode.ToString() : "?")}" +
                  $"   Join code {(conn != null ? conn.JoinCode : "")}\n");
        var utp = nm.NetworkConfig.NetworkTransport as UnityTransport;
        if (nm.IsServer)
        {
            foreach (ulong id in nm.ConnectedClientsIds)
                sb.Append($"  Player {id} {PlayerNameTag.NameOf(id)}" +
                          (id != nm.LocalClientId && utp != null ? $"  ping {utp.GetCurrentRtt(id)} ms" : "  (host)") + '\n');
        }
        else if (utp != null) sb.Append($"  Ping to host {utp.GetCurrentRtt(NetworkManager.ServerClientId)} ms\n");
        if (nm.SpawnManager != null) sb.Append($"  Spawned network objects {nm.SpawnManager.SpawnedObjectsList.Count}\n");
        return sb.ToString();
    }

    private string Mall()
    {
        var sb = new StringBuilder();
        var nm = NetworkManager.Singleton;
        var me = nm != null && nm.LocalClient != null ? nm.LocalClient.PlayerObject : null;
        if (me != null) sb.Append($"  Me {LocalName()} at {me.transform.position:F1} facing {me.transform.eulerAngles.y:0}°\n");
        if (nm != null && nm.IsListening)
        {
            ulong team = MallManager.GetTeamOf(nm.LocalClientId);
            sb.Append($"  Team {team}");
            if (EconomyManager.Instance != null) sb.Append($"   Money ${EconomyManager.Instance.LocalMoney:N0}");
            if (ProgressionManager.Instance != null) sb.Append($"   Level {ProgressionManager.Instance.LocalLevel}");
            sb.Append('\n');
        }
        sb.Append($"  Menus open: {UIState.Describe()}\n");
        if (MallManager.Instance != null)
        {
            sb.Append("  Stores:\n");
            foreach (var p in MallManager.Instance.Plots)
                if (p != null)
                    sb.Append($"    #{p.PlotId} {p.DisplayName}: " + (p.HasOwner ? $"team {p.OwnerTeamId}, {(p.IsOpen ? "open" : "closed")}" : "for sale") + '\n');
        }
        if (CustomerManager.Instance != null) sb.Append("  Customers: ").Append(CustomerManager.Instance.DebugSummary().Replace("\n", "\n    ")).Append('\n');
        return sb.ToString();
    }

    /* ---------- bits ---------- */

    private int ErrorCount()
    {
        lock (logLock)
        {
            int n = 0;
            foreach (var e in errors.Values) n += e.count;
            return n;
        }
    }

    private static string Role()
    {
        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening) return "offline";
        return nm.IsHost ? "host" : nm.IsServer ? "server" : "client";
    }

    private static string LocalName()
    {
        var nm = NetworkManager.Singleton;
        string n = nm != null && nm.IsListening ? PlayerNameTag.NameOf(nm.LocalClientId) : null;
        return string.IsNullOrEmpty(n) ? Environment.UserName : n;
    }

    private static string SafeName(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s ?? "") sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        return sb.Length > 0 ? sb.ToString() : "player";
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    // The end of a log file (it's still being written to: opened shared).
    private void AddTail(ZipArchive zip, string name, string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long max = (long)(settings.maxLogMegabytes * 1048576f);
            long start = Math.Max(0, f.Length - max);
            f.Seek(start, SeekOrigin.Begin);
            var data = new byte[f.Length - start];
            int read = 0;
            while (read < data.Length)
            {
                int n = f.Read(data, read, data.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < data.Length) Array.Resize(ref data, read);
            Add(zip, name, data);
        }
        catch (Exception e) { Debug.LogWarning($"[BugReporter] Couldn't read {path}: {e.Message}"); }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 3) + "...";

    private static string Json(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
