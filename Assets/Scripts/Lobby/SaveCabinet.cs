using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>
/// The office's filing cabinet (the lobby): the host opens it with F and flips through the saves, one file each,
/// newest first. A or Left: the one before; D or Right: the next. At either end there's nothing more (no wrap).
/// F, Enter or Space picks the file: it goes up in the office (OfficeMall) and the Enter Mall door opens it.
/// Esc, Tab or Backspace closes the cabinet. The lobby's security monitors show the file you're looking at.
/// With no OfficeMall in the scene, picking a file opens it straight away.
///
/// Setup: on the cabinet (or above its collider). Make the panel (a Canvas, or a world-space one on the cabinet)
/// and drag its parts in. Every part is optional: leave out any you don't want.
/// - Panel: shown while the cabinet is open.
/// - File page: the texts for one save; No Saves Page: shown instead when there are none.
/// - Picture: a RawImage for the save's first security camera picture.
/// - Buttons: the same as the keys, for the mouse.
/// - Events: hooks for sounds and animations (drawer sliding out, paper flipping, a stamp...).
/// Players who joined the host see "The host picks the save": saves are on the host's machine.
/// </summary>
public class SaveCabinet : MonoBehaviour, IPlayerUsable
{
    [Header("Panel")]
    [SerializeField] private GameObject panel;
    [Tooltip("The file's page (the texts and picture). Hidden when there are no saves.")]
    [SerializeField] private GameObject filePage;
    [Tooltip("Shown instead of the file's page when there are no saves.")]
    [SerializeField] private GameObject noSavesPage;

    [Header("One save")]
    [SerializeField] private TMP_Text title;       // "Save 3"
    [SerializeField] private TMP_Text savedAt;     // "Saved Dec 21, 10:42 PM"
    [SerializeField] private TMP_Text playTime;    // "Played 4h 12m"
    [SerializeField] private TMP_Text players;     // "Caleb, Sam"
    [SerializeField] private TMP_Text money;       // "$12,345"
    [SerializeField] private TMP_Text stores;      // "3 stores"
    [Tooltip("Which file this is: \"2 / 5\".")]
    [SerializeField] private TMP_Text page;
    [Tooltip("Shows \"Picked\" when this file is the one already picked in the office.")]
    [SerializeField] private GameObject pickedMark;
    [SerializeField] private RawImage picture;
    [SerializeField] private Texture noPicture;

    [Header("Buttons (optional, same as the keys)")]
    [SerializeField] private Button previousButton;
    [SerializeField] private Button nextButton;
    [SerializeField] private Button pickButton;
    [SerializeField] private Button closeButton;

    [Header("Events")]
    [SerializeField] private UnityEvent onOpened;
    [SerializeField] private UnityEvent onClosed;
    [Tooltip("Went to another file (a paper sound).")]
    [SerializeField] private UnityEvent onFlipped;
    [Tooltip("Tried to go past the first or last file.")]
    [SerializeField] private UnityEvent onEnd;
    [SerializeField] private UnityEvent onPicked;

    private readonly List<string> slots = new();
    private int index;
    private bool open;
    private int openedFrame;
    private int countForPrompt = -1;
    private float countCheckedAt = -10f;

    private static MallConnection Conn => MallConnection.Instance;

    /// <summary>Open on this machine?</summary>
    public bool IsOpen => open;

    /// <summary>The save on the open page (null: none).</summary>
    public string Current => index >= 0 && index < slots.Count ? slots[index] : null;

    private void Awake()
    {
        if (panel != null) panel.SetActive(false);
        if (previousButton != null) previousButton.onClick.AddListener(() => Flip(-1));
        if (nextButton != null) nextButton.onClick.AddListener(() => Flip(+1));
        if (pickButton != null) pickButton.onClick.AddListener(Pick);
        if (closeButton != null) closeButton.onClick.AddListener(Close);
    }

    private void OnDisable()
    {
        if (open) Close();
    }

    private static bool IsHost(MallConnection c) =>
        c != null && (c.CurrentMode == MallConnection.Mode.Solo || c.CurrentMode == MallConnection.Mode.Hosting);

    /* ========================= F ========================= */

    public string Prompt(ulong clientId)
    {
        var c = Conn;
        if (c == null || !c.InLobby || open) return null;
        if (!IsHost(c)) return c.CurrentMode == MallConnection.Mode.Client ? "The host picks the save" : null;
        // (Counting reads the disk: not every frame.)
        if (Time.unscaledTime - countCheckedAt > 2f)
        {
            countCheckedAt = Time.unscaledTime;
            countForPrompt = SaveFiles.AllSlots().Count;
        }
        return countForPrompt switch
        {
            0 => "F: Look through the saves (none yet)",
            1 => "F: Look through the saves (1 save)",
            _ => $"F: Look through the saves ({countForPrompt} saves)",
        };
    }

    public void Use(ulong clientId)
    {
        if (!open && IsHost(Conn) && Conn.InLobby) Open();
    }

    /* ========================= OPEN / CLOSE ========================= */

    public void Open()
    {
        if (open) return;
        slots.Clear();
        slots.AddRange(SaveFiles.AllSlots());
        countForPrompt = slots.Count;
        countCheckedAt = Time.unscaledTime;

        // Start on the file already picked, else the last one played, else the newest.
        string start = OfficeMall.Instance != null ? OfficeMall.Instance.SaveToLoad : null;
        start ??= SaveFiles.LastPlayed;
        index = Mathf.Max(0, start != null ? slots.IndexOf(start) : 0);

        open = true;
        openedFrame = Time.frameCount; // (the F that opened it isn't also a pick)
        UIState.OpenMenu(this);
        if (panel != null) panel.SetActive(true);
        ShowPage();
        onOpened?.Invoke();
    }

    public void Close()
    {
        if (!open) return;
        open = false;
        UIState.CloseMenu(this);
        if (panel != null) panel.SetActive(false);
        onClosed?.Invoke();
    }

    /* ========================= FLIPPING AND PICKING ========================= */

    private void Update()
    {
        if (!open) return;
        var c = Conn;
        if (!IsHost(c) || !c.InLobby) { Close(); return; } // (became a guest, or the mall's starting)

        if (Current != null) SecurityMonitor.Preview(Current); // the monitors show this file's cameras

        if (UIState.TakeEscape() || Input.GetKeyDown(KeyCode.Tab) || Input.GetKeyDown(KeyCode.Backspace)) { Close(); return; }
        if (Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.LeftArrow)) Flip(-1);
        else if (Input.GetKeyDown(KeyCode.D) || Input.GetKeyDown(KeyCode.RightArrow)) Flip(+1);
        else if (Time.frameCount != openedFrame &&
                 (Input.GetKeyDown(KeyCode.F) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.Space)))
            Pick();
    }

    /// <summary>The file before (-1) or after (+1). Nothing past either end.</summary>
    public void Flip(int step)
    {
        if (!open) return;
        int to = index + step;
        if (slots.Count == 0 || to < 0 || to >= slots.Count) { onEnd?.Invoke(); return; }
        index = to;
        ShowPage();
        onFlipped?.Invoke();
    }

    /// <summary>Pick the open file: up in the office for the Enter Mall door (no office: open it now).</summary>
    public void Pick()
    {
        string slot = Current;
        if (!open || slot == null) return;
        if (OfficeMall.Instance != null)
        {
            OfficeMall.Instance.ChooseSave(slot);
            onPicked?.Invoke();
            Close();
            return;
        }
        string error = Conn != null ? Conn.StartGame(slot) : "Not connected";
        if (error != null)
        {
            MallConnection.LastMessage = error;
            Debug.LogWarning($"[Lobby] {error}", this);
            return;
        }
        onPicked?.Invoke();
        Close();
    }

    /* ========================= THE PAGE ========================= */

    private void ShowPage()
    {
        bool any = slots.Count > 0;
        if (filePage != null) filePage.SetActive(any);
        if (noSavesPage != null) noSavesPage.SetActive(!any);
        if (previousButton != null) previousButton.interactable = any && index > 0;
        if (nextButton != null) nextButton.interactable = any && index < slots.Count - 1;
        if (pickButton != null) pickButton.interactable = any;
        if (!any) return;

        string slot = slots[index];
        var meta = SaveFiles.ReadMeta(slot);
        Set(title, SaveFiles.NameOf(slot));
        Set(page, $"{index + 1} / {slots.Count}");
        Set(savedAt, meta != null && meta.SavedAt != System.DateTime.MinValue ? $"Saved {meta.SavedAt:MMM d, yyyy  h:mm tt}" : "Saved");
        Set(playTime, meta != null ? $"Played {PlayTime(meta.playMinutes)}" : "");
        Set(players, meta != null && meta.players.Count > 0 ? string.Join(", ", meta.players) : "No players");
        Set(money, meta != null ? $"${meta.money:N0}" : "");
        Set(stores, meta != null ? $"{meta.storesOwned} store{(meta.storesOwned == 1 ? "" : "s")}" : "");
        if (pickedMark != null) pickedMark.SetActive(OfficeMall.Instance != null && OfficeMall.Instance.SaveToLoad == slot);
        if (picture != null)
        {
            var tex = SaveFiles.LoadCamera(slot, 0);
            picture.texture = tex != null ? tex : noPicture;
            picture.enabled = picture.texture != null;
        }
    }

    private static void Set(TMP_Text text, string value)
    {
        if (text != null) text.text = value;
    }

    private static string PlayTime(float minutes)
    {
        int m = Mathf.Max(0, Mathf.RoundToInt(minutes));
        return m < 60 ? $"{m}m" : $"{m / 60}h {m % 60:00}m";
    }
}
