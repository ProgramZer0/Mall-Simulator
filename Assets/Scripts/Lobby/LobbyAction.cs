using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// A door or button in the lobby (the main menu scene) that does something with F. Put it on (or above)
/// the object's collider and pick what it does:
/// - New Mall: the host opens a new mall for everyone in the lobby (alone: single player).
/// - Load Save: the same, with Save Slot (see MallConnection.PendingSave; for the save system).
/// - Start Game: like New Mall, but only there while hosting for friends (the "start" button).
/// - Host: the terminal screen to host for friends (online code or IP). Only while playing alone.
/// - Join: the terminal screen to join a friend (code or IP). Only while playing alone.
/// - Leave Lobby: the host closes the lobby (back to alone), a friend leaves it.
/// - Change Name: the terminal screen with your name.
/// - Quit: quits the game.
/// - Plan New Mall (the drafting table): the host picks a new mall; it shows in the office window
///   (OfficeMall).
/// - Enter Mall (the door downstairs): the host opens the picked mall for everyone (alone: single
///   player). Needs one picked first when the scene has an OfficeMall.
///
/// With an OfficeMall in the scene, only the door starts the mall: New Mall then plans a new mall (like Plan New
/// Mall), Load Save picks its save, and Start Game and Enter Mall open whatever's picked.
///
/// Only When Usable: objects shown only while it does something for you (e.g. the start button only
/// while hosting). On Used: hook for a sound or animation (door opening...).
/// </summary>
public class LobbyAction : MonoBehaviour, IPlayerUsable
{
    public enum Kind { NewMall, LoadSave, StartGame, Host, Join, LeaveLobby, ChangeName, Quit, PlanNewMall, EnterMall }

    [SerializeField] private Kind action;
    [Tooltip("Load Save: the save this opens.")]
    [SerializeField] private string saveSlot = "1";
    [Tooltip("Optional: the prompt instead of the default (e.g. \"F: Open a new mall\").")]
    [SerializeField] private string promptOverride;
    [Tooltip("Shown only while this does something for you (e.g. the Start button only while hosting).")]
    [SerializeField] private GameObject[] onlyWhenUsable;
    [Tooltip("Played when it's used (a sound, a door opening animation...).")]
    [SerializeField] private UnityEvent onUsed;

    private static MallConnection Conn => MallConnection.Instance;

    private static int PlayerCount()
    {
        var nm = Unity.Netcode.NetworkManager.Singleton;
        return nm != null && nm.IsServer ? nm.ConnectedClientsIds.Count : FindObjectsByType<PlayerNameTag>(FindObjectsSortMode.None).Length;
    }

    // What it really does: with an office (it holds the pick), only the door starts the mall.
    private Kind Effective => OfficeMall.Instance == null ? action
        : action == Kind.NewMall ? Kind.PlanNewMall
        : action == Kind.StartGame ? Kind.EnterMall
        : action;

    // Load Save with an office: it picks its save (the door opens it).
    private bool PicksSave => action == Kind.LoadSave && OfficeMall.Instance != null;

    /// <summary>What it does for this machine right now (null: nothing).</summary>
    private string DefaultPrompt()
    {
        var c = Conn;
        if (c == null) return null;
        var mode = c.CurrentMode;
        bool host = mode == MallConnection.Mode.Solo || mode == MallConnection.Mode.Hosting;
        if (PicksSave)
        {
            if (!c.InLobby) return null;
            if (!host) return mode == MallConnection.Mode.Client ? "The host picks the save" : null;
            SecurityMonitor.Preview(saveSlot);
            if (!SaveFiles.Exists(saveSlot)) return $"Save {saveSlot}: empty";
            return OfficeMall.Instance.SaveToLoad == saveSlot ? $"{SaveFiles.NameOf(saveSlot)} is picked" : $"F: Pick {SaveFiles.NameOf(saveSlot)}";
        }
        switch (Effective)
        {
            case Kind.NewMall:
            case Kind.LoadSave:
            case Kind.StartGame:
                if (!c.InLobby) return null;
                if (action == Kind.StartGame && mode != MallConnection.Mode.Hosting && mode != MallConnection.Mode.Client) return null;
                if (mode == MallConnection.Mode.Client) return action == Kind.StartGame ? "Waiting for the host to start the mall" : null;
                if (!host) return null;
                if (action == Kind.LoadSave) SecurityMonitor.Preview(saveSlot); // the monitors show this save's cameras
                if (action == Kind.LoadSave && !SaveFiles.Exists(saveSlot)) return $"Save {saveSlot}: empty";
                string what = action == Kind.LoadSave ? $"Load save {saveSlot} ({SaveFiles.Describe(saveSlot)})" : action == Kind.NewMall ? "Open a new mall" : "Start the mall";
                return mode == MallConnection.Mode.Solo ? $"F: {what}" : $"F: {what} for everyone ({PlayerCount()} players)";
            case Kind.Host:
                return mode == MallConnection.Mode.Solo && c.InLobby ? "F: Host a mall for friends" : null;
            case Kind.Join:
                return mode == MallConnection.Mode.Solo && c.InLobby ? "F: Join a friend's mall" : null;
            case Kind.LeaveLobby:
                if (!c.InLobby) return null;
                return mode == MallConnection.Mode.Hosting ? "F: Close the lobby (play alone)"
                     : mode == MallConnection.Mode.Client ? "F: Leave the lobby" : null;
            case Kind.ChangeName:
                return "F: Change your name";
            case Kind.PlanNewMall:
            {
                if (!c.InLobby) return null;
                var office = OfficeMall.Instance;
                if (office == null) return null;
                if (!host) return "The host plans the mall";
                if (SaveCabinets.Instance != null && SaveCabinets.Instance.AllFull && office.Choice != OfficeMall.NewMall)
                    return "The filing cabinets are full: delete a save first (Delete at the cabinets)";
                return office.Choice == OfficeMall.NewMall ? "A new mall is planned" : "F: Plan a new mall";
            }
            case Kind.EnterMall:
            {
                if (!c.InLobby) return null;
                if (mode == MallConnection.Mode.Client) return "Waiting for the host to open the mall";
                if (!host) return null;
                var office = OfficeMall.Instance;
                if (office != null && !office.HasChoice) return "Plan a new mall at the drafting table, or pick a save at the filing cabinets";
                return mode == MallConnection.Mode.Solo ? "F: Enter the mall" : $"F: Enter the mall with everyone ({PlayerCount()} players)";
            }
            case Kind.Quit:
                return "F: Quit the game";
        }
        return null;
    }

    public string Prompt(ulong clientId)
    {
        string p = DefaultPrompt();
        if (p == null) return null;
        return !string.IsNullOrEmpty(promptOverride) && p.StartsWith("F:") ? promptOverride : p;
    }

    public void Use(ulong clientId)
    {
        var c = Conn;
        if (c == null || DefaultPrompt() is not string p || !p.StartsWith("F:")) return;
        string error = null;
        if (PicksSave) { OfficeMall.Instance.ChooseSave(saveSlot); onUsed?.Invoke(); return; }
        switch (Effective)
        {
            case Kind.NewMall:
            case Kind.StartGame: error = c.StartGame(); break;
            case Kind.LoadSave: error = c.StartGame(saveSlot); break;
            case Kind.Host: MainMenu.Open(MainMenu.Page.Host); break;
            case Kind.Join: MainMenu.Open(MainMenu.Page.Join); break;
            case Kind.ChangeName: MainMenu.Open(MainMenu.Page.Name); break;
            case Kind.LeaveLobby: c.Leave(); break;
            case Kind.Quit: MainMenu.Quit(); break;
            case Kind.PlanNewMall: if (OfficeMall.Instance != null) OfficeMall.Instance.ChooseNew(); break;
            case Kind.EnterMall: error = c.StartGame(OfficeMall.Instance != null ? OfficeMall.Instance.SaveToLoad : null); break;
        }
        if (error != null)
        {
            MallConnection.LastMessage = error;
            Debug.LogWarning($"[Lobby] {error}", this);
        }
        else onUsed?.Invoke();
    }

    private void Update()
    {
        if (onlyWhenUsable == null || onlyWhenUsable.Length == 0) return;
        bool show = DefaultPrompt() != null;
        foreach (var go in onlyWhenUsable)
            if (go != null && go != gameObject && go.activeSelf != show) go.SetActive(show);
    }
}
