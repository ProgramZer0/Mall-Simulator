using System.Collections.Generic;
using System.Linq;
using TMPro;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// The office's filing cabinets (the lobby): one per save slot (SaveDrawer), for the malls already saved (new malls
/// are planned at the drafting table, and saved into the first empty cabinet). The host uses the cabinets with F
/// (one spot for all of them, not each drawer) and starts at the save picked in the office, else the last one
/// played, else the first. That cabinet's drawer slides out with its files, the sign above it shows the save's name
/// and when it was last played, the security monitors show its cameras, and the camera moves in.
/// - A or Left / D or Right: on to the next cabinet with a save (empty ones are passed by; nothing past the ends).
/// - F, Enter or Space: pick this save. It goes up in the office (OfficeMall) and the door (Enter Mall) opens it.
///   It never starts the mall itself; it needs an OfficeMall in the scene (it can go on this same object).
/// - Delete: delete this save (press it again within Delete Confirm Seconds; the sign asks). The files go to
///   Saves/.deleted, so it can still be moved back by hand.
/// - R: name the slot (with Name Field set): type, then Enter (Esc: keep the old name).
/// - Esc: close the drawer and step back.
/// Everyone sees the drawer open, its files and its sign; only the host uses the cabinets (the saves are on
/// their machine).
///
/// Setup: on the object the cabinets are under, with a NetworkObject. F: a collider on this object or under it
/// (e.g. a Box Collider around the whole row of cabinets; the cabinets' own colliders work too). Drawers: the
/// cabinets in order (left to right); empty: the SaveDrawers under this object, by slot.
/// </summary>
public class SaveCabinets : NetworkBehaviour, IPlayerUsable
{
    [Tooltip("The cabinets, left to right. Empty: the SaveDrawers under this object, by slot.")]
    [SerializeField] private SaveDrawer[] drawers;
    [Tooltip("How long the camera takes to move between cabinets, in seconds.")]
    [SerializeField, Min(0.01f)] private float zoomSeconds = 0.4f;
    [Tooltip("Optional: a text box for naming the slot (R). Hidden until then.")]
    [SerializeField] private TMP_InputField nameField;
    [Tooltip("Optional: the keys, on screen while a cabinet is open (\"A/D: next cabinet  F: pick  R: name  Esc: back\").")]
    [SerializeField] private GameObject keysHint;

    [Header("Texts")]
    [SerializeField] private string playedFormat = "Last played {0:MMM d, yyyy  h:mm tt}";

    [Header("Events")]
    [SerializeField] private UnityEvent onOpened;
    [SerializeField] private UnityEvent onClosed;
    [Tooltip("Went to another cabinet (a drawer sound).")]
    [SerializeField] private UnityEvent onSwitched;
    [Tooltip("Tried to go past the first or last cabinet.")]
    [SerializeField] private UnityEvent onEnd;
    [SerializeField] private UnityEvent onPicked;
    [Tooltip("Delete pressed once (\"press it again to delete\": a warning sound).")]
    [SerializeField] private UnityEvent onDeleteAsked;
    [SerializeField] private UnityEvent onDeleted;

    [Header("Deleting")]
    [Tooltip("Seconds to press Delete again to really delete the save.")]
    [SerializeField, Min(0.5f)] private float deleteConfirmSeconds = 3f;
    [SerializeField] private string deleteAskText = "Press Delete again to delete this save";
    [Tooltip("Optional: shown while it's waiting for the second Delete (a red warning).")]
    [SerializeField] private GameObject deleteWarning;

    private float deleteAskedAt = -100f;
    private int deleteAskedIndex = -1;

    // Synced: the open cabinet (-1: none), which slots have a save (bits, by cabinet), the open one's sign.
    private readonly NetworkVariable<int> openIndex = new(-1);
    private readonly NetworkVariable<int> filled = new(0);
    private readonly NetworkVariable<FixedString64Bytes> openName = new();
    private readonly NetworkVariable<FixedString128Bytes> openPlayed = new();

    public static SaveCabinets Instance { get; private set; }

    private bool browsing;        // this machine (the host) is at the cabinets
    private bool naming;
    private int openedFrame;
    private int shownOpen = -1;

    // The camera: where it was (to go back), and the move it's making.
    private Camera viewCam;
    private Transform camParent;
    private Vector3 camLocalPos, moveFromPos;
    private Quaternion camLocalRot, moveFromRot;
    private float moveT = 1f;
    private bool movingBack;

    private static MallConnection Conn => MallConnection.Instance;

    private void Awake()
    {
        Instance = this;
        if (drawers == null || drawers.Length == 0)
            drawers = GetComponentsInChildren<SaveDrawer>(true)
                .Where(d => d.HasDrawer) // (a stray SaveDrawer with nothing set isn't a cabinet)
                .GroupBy(d => d.Slot).Select(g => g.First())
                .OrderBy(d => int.TryParse(d.Slot, out int n) ? n : int.MaxValue).ThenBy(d => d.Slot).ToArray();
        drawers = drawers.Where(d => d != null).ToArray();
        foreach (var stray in GetComponentsInChildren<SaveDrawer>(true))
            if (!drawers.Contains(stray))
                Debug.LogWarning($"[Lobby] '{stray.name}' has a SaveDrawer that isn't one of the cabinets (not in Drawers, nothing set, " +
                                 "or the same slot as another): it does nothing. Remove it.", stray);
        if (nameField != null) nameField.gameObject.SetActive(false);
        if (keysHint != null) keysHint.SetActive(false);
        if (deleteWarning != null) deleteWarning.SetActive(false);
    }

    public override void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (browsing) UIState.CloseMenu(this);
        base.OnDestroy();
    }

    public override void OnNetworkSpawn()
    {
        openIndex.OnValueChanged += OnOpenChanged;
        filled.OnValueChanged += OnFilledChanged;
        openName.OnValueChanged += OnSignChanged;
        openPlayed.OnValueChanged += OnSignPlayedChanged;
        if (IsServer) RefreshFilled();
        ShowAll(instant: true);
        if (OfficeMall.Instance == null)
            Debug.LogWarning("[Lobby] No OfficeMall in the scene: the filing cabinets can't pick a save for the door. Add an object " +
                             "with a NetworkObject and OfficeMall (its window fields can stay empty).", this);
    }

    public override void OnNetworkDespawn()
    {
        openIndex.OnValueChanged -= OnOpenChanged;
        filled.OnValueChanged -= OnFilledChanged;
        openName.OnValueChanged -= OnSignChanged;
        openPlayed.OnValueChanged -= OnSignPlayedChanged;
        if (browsing) Exit();
    }

    private static bool IsHostHere(MallConnection c) =>
        c != null && (c.CurrentMode == MallConnection.Mode.Solo || c.CurrentMode == MallConnection.Mode.Hosting);

    /* ========================= F ON A CABINET ========================= */

    public string Prompt(ulong clientId)
    {
        var c = Conn;
        if (c == null || !c.InLobby || browsing || !IsSpawned || drawers.Length == 0) return null;
        if (!IsHostHere(c)) return c.CurrentMode == MallConnection.Mode.Client ? "The host picks the save" : null;
        int saves = 0;
        for (int i = 0; i < drawers.Length && i < 31; i++) if ((filled.Value & (1 << i)) != 0) saves++;
        return saves == 0 ? "No saves yet (plan a new mall at the drafting table)" : saves == 1 ? "F: Look through the saves (1 save)" : $"F: Look through the saves ({saves} saves)";
    }

    public void Use(ulong clientId) => Enter();

    private bool HasSave(int i) => i >= 0 && i < drawers.Length && i < 31 && (filled.Value & (1 << i)) != 0;

    // The next cabinet with a save from i, going step (-1 or +1); -1: none.
    private int NextWithSave(int i, int step)
    {
        for (int j = i + step; j >= 0 && j < drawers.Length; j += step) if (HasSave(j)) return j;
        return -1;
    }

    /// <summary>Host: start at the cabinets (on the save picked in the office, else the last played, else the first).</summary>
    public void Enter()
    {
        var c = Conn;
        if (browsing || drawers.Length == 0 || !IsServer || !IsHostHere(c) || !c.InLobby) return;
        RefreshFilled();
        string start = OfficeMall.Instance != null ? OfficeMall.Instance.SaveToLoad : null;
        start ??= SaveFiles.LastPlayed;
        int i = start != null ? System.Array.FindIndex(drawers, d => d != null && d.Slot == SaveFiles.Clean(start)) : -1;
        if (!HasSave(i)) i = NextWithSave(-1, +1);
        if (i < 0) return; // no saves (the drafting table makes new malls)
        browsing = true;
        openedFrame = Time.frameCount; // (the F that opened it isn't also a pick)
        UIState.OpenMenu(this);
        if (keysHint != null) keysHint.SetActive(true);

        viewCam = Camera.main;
        if (viewCam != null)
        {
            camParent = viewCam.transform.parent;
            camLocalPos = viewCam.transform.localPosition;
            camLocalRot = viewCam.transform.localRotation;
        }
        OpenCabinet(i);
        onOpened?.Invoke();
    }

    /// <summary>Close the drawer and step back.</summary>
    public void Exit()
    {
        if (!browsing) return;
        browsing = false;
        StopNaming(keep: false);
        CancelDelete();
        if (keysHint != null) keysHint.SetActive(false);
        if (IsServer && IsSpawned) openIndex.Value = -1;
        UIState.CloseMenu(this);
        StartMove(back: true);
        onClosed?.Invoke();
    }

    /* ========================= AT THE CABINETS (the host) ========================= */

    private void Update()
    {
        if (!browsing) return;
        var c = Conn;
        if (!IsHostHere(c) || !c.InLobby || !IsSpawned) { Exit(); return; } // (became a guest, or the mall's starting)

        int i = openIndex.Value;
        if (i >= 0 && i < drawers.Length) SecurityMonitor.Preview(drawers[i].Slot); // the monitors show its cameras

        if (naming)
        {
            if (UIState.TakeEscape()) StopNaming(keep: false);
            else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) StopNaming(keep: true);
            return;
        }

        if (deleteAskedIndex >= 0 && (deleteAskedIndex != i || Time.unscaledTime - deleteAskedAt > deleteConfirmSeconds))
            CancelDelete();
        if (UIState.TakeEscape()) { if (deleteAskedIndex >= 0) CancelDelete(); else Exit(); return; }
        if (Input.GetKeyDown(KeyCode.Delete)) { AskOrDelete(); return; }
        if (Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.LeftArrow)) Step(-1);
        else if (Input.GetKeyDown(KeyCode.D) || Input.GetKeyDown(KeyCode.RightArrow)) Step(+1);
        else if (Input.GetKeyDown(KeyCode.R) && nameField != null) StartNaming();
        else if (Time.frameCount != openedFrame &&
                 (Input.GetKeyDown(KeyCode.F) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.Space)))
            Pick();
    }

    /// <summary>The cabinet to the left (-1) or right (+1). Nothing past the ends.</summary>
    public void Step(int step)
    {
        if (!browsing) return;
        int to = NextWithSave(openIndex.Value, step < 0 ? -1 : 1);
        if (to < 0) { onEnd?.Invoke(); return; }
        OpenCabinet(to);
        onSwitched?.Invoke();
    }

    /// <summary>Pick the open save: up in the office for the door (Enter Mall) to open. It never starts the mall itself.</summary>
    public void Pick()
    {
        int i = openIndex.Value;
        if (!browsing || i < 0 || i >= drawers.Length) return;
        string slot = drawers[i].Slot;
        if (!SaveFiles.Exists(slot)) return; // (only saved malls; new ones are the drafting table's)
        if (OfficeMall.Instance == null)
        {
            Debug.LogError("[Lobby] The filing cabinets need an OfficeMall in the scene (it holds the pick for the door): add one " +
                           "(an object with a NetworkObject and OfficeMall; its window fields can stay empty).", this);
            return;
        }
        OfficeMall.Instance.ChooseSave(slot);
        onPicked?.Invoke();
        Exit();
    }

    /* ========================= DELETING ========================= */

    private void AskOrDelete()
    {
        int i = openIndex.Value;
        if (!HasSave(i)) return;
        if (deleteAskedIndex != i)
        {
            deleteAskedIndex = i;
            deleteAskedAt = Time.unscaledTime;
            openPlayed.Value = new FixedString128Bytes(Fit(deleteAskText, 120));
            if (deleteWarning != null) deleteWarning.SetActive(true);
            onDeleteAsked?.Invoke();
            return;
        }

        CancelDelete();
        string slot = drawers[i].Slot;
        if (!SaveFiles.Delete(slot)) return;
        if (OfficeMall.Instance != null && OfficeMall.Instance.SaveToLoad == slot) OfficeMall.Instance.ChooseSave(null);
        RefreshFilled();
        onDeleted?.Invoke();
        // On to the next save (this side first, then the other); none left: step back.
        int next = NextWithSave(i, +1);
        if (next < 0) next = NextWithSave(i, -1);
        if (next < 0) { Exit(); return; }
        OpenCabinet(next);
        onSwitched?.Invoke();
    }

    private void CancelDelete()
    {
        if (deleteAskedIndex < 0) return;
        int was = deleteAskedIndex;
        deleteAskedIndex = -1;
        if (deleteWarning != null) deleteWarning.SetActive(false);
        if (was == openIndex.Value && HasSave(was)) FillSign(was); // (the sign back to the save)
    }

    /// <summary>Every cabinet has a save (the drafting table can't plan a new mall till one's deleted).</summary>
    public bool AllFull
    {
        get
        {
            if (drawers == null || drawers.Length == 0 || !IsSpawned) return false;
            for (int i = 0; i < drawers.Length && i < 31; i++) if (!HasSave(i)) return false;
            return true;
        }
    }

    // Host: this cabinet open (the last one shuts), its sign filled in, the camera on its way.
    private void OpenCabinet(int i)
    {
        RefreshFilled();
        FillSign(i);
        openIndex.Value = i;
        StartMove(back: false);
    }

    // Host: the sign for cabinet i (its save's name and when it was last played).
    private void FillSign(int i)
    {
        string slot = drawers[i].Slot;
        bool has = SaveFiles.Exists(slot);
        var meta = has ? SaveFiles.ReadMeta(slot) : null;
        string played = !has ? ""
            : meta != null && meta.SavedAt != System.DateTime.MinValue ? string.Format(playedFormat, meta.SavedAt) : "Saved";
        openName.Value = new FixedString64Bytes(Fit(has ? SaveFiles.NameOf(slot) : "", 60));
        openPlayed.Value = new FixedString128Bytes(Fit(played, 120));
    }

    private static string Fit(string s, int max) => s.Length <= max ? s : s.Substring(0, max);

    // Host: which slots have a save.
    private void RefreshFilled()
    {
        int mask = 0;
        for (int i = 0; i < drawers.Length && i < 31; i++)
            if (drawers[i] != null && SaveFiles.Exists(drawers[i].Slot)) mask |= 1 << i;
        filled.Value = mask;
    }

    /* ========================= NAMING (R) ========================= */

    private void StartNaming()
    {
        int i = openIndex.Value;
        if (i < 0 || i >= drawers.Length) return;
        naming = true;
        nameField.gameObject.SetActive(true);
        nameField.characterLimit = SaveFiles.MaxNameLength;
        nameField.text = SaveFiles.NameOf(drawers[i].Slot) == SaveFiles.DefaultNameOf(drawers[i].Slot) ? "" : SaveFiles.NameOf(drawers[i].Slot);
        nameField.Select();
        nameField.ActivateInputField();
    }

    private void StopNaming(bool keep)
    {
        if (!naming) return;
        naming = false;
        int i = openIndex.Value;
        if (keep && i >= 0 && i < drawers.Length && nameField != null)
        {
            string slot = drawers[i].Slot;
            SaveFiles.SetName(slot, nameField.text);
            OpenCabinet(i); // (the sign with the new name)
            if (OfficeMall.Instance != null && OfficeMall.Instance.SaveToLoad == slot) OfficeMall.Instance.ChooseSave(slot);
        }
        if (nameField != null)
        {
            nameField.DeactivateInputField();
            nameField.gameObject.SetActive(false);
        }
    }

    /* ========================= SHOWN ON EVERY MACHINE ========================= */

    private void OnOpenChanged(int was, int now) => ShowAll(instant: false);
    private void OnFilledChanged(int was, int now) => ShowAll(instant: false);
    private void OnSignChanged(FixedString64Bytes a, FixedString64Bytes b) => ShowSign();
    private void OnSignPlayedChanged(FixedString128Bytes a, FixedString128Bytes b) => ShowSign();

    private void ShowAll(bool instant)
    {
        int open = openIndex.Value;
        for (int i = 0; i < drawers.Length; i++)
        {
            if (drawers[i] == null) continue;
            drawers[i].ShowFiles((filled.Value & (1 << i)) != 0);
            if (instant || i == open || i == shownOpen) drawers[i].ShowOpen(i == open, instant);
        }
        shownOpen = open;
        ShowSign();
    }

    private void ShowSign()
    {
        int i = openIndex.Value;
        if (i >= 0 && i < drawers.Length && drawers[i] != null) drawers[i].ShowInfo(openName.Value.ToString(), openPlayed.Value.ToString());
    }

    /* ========================= THE CAMERA ========================= */

    private void StartMove(bool back)
    {
        if (viewCam == null) return;
        moveFromPos = viewCam.transform.position;
        moveFromRot = viewCam.transform.rotation;
        moveT = 0f;
        movingBack = back;
    }

    // After the player's own camera code (which stands still while a menu is open).
    private void LateUpdate()
    {
        if (viewCam == null || moveT >= 1f && !browsing) return;
        moveT = Mathf.Min(1f, moveT + Time.unscaledDeltaTime / zoomSeconds);
        float t = moveT * moveT * (3f - 2f * moveT);
        if (!movingBack)
        {
            int i = openIndex.Value;
            var view = i >= 0 && i < drawers.Length && drawers[i] != null ? drawers[i].View : null;
            if (view == null) return; // (no view for this cabinet: the camera stays where it is)
            viewCam.transform.SetPositionAndRotation(Vector3.Lerp(moveFromPos, view.position, t), Quaternion.Slerp(moveFromRot, view.rotation, t));
            return;
        }
        Vector3 homePos = camParent != null ? camParent.TransformPoint(camLocalPos) : camLocalPos;
        Quaternion homeRot = camParent != null ? camParent.rotation * camLocalRot : camLocalRot;
        viewCam.transform.SetPositionAndRotation(Vector3.Lerp(moveFromPos, homePos, t), Quaternion.Slerp(moveFromRot, homeRot, t));
        if (moveT >= 1f)
        {
            viewCam.transform.localPosition = camLocalPos;
            viewCam.transform.localRotation = camLocalRot;
            viewCam = null;
        }
    }
}
