using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Store edit mode (GDD 11b). Goes on the player prefab next to PlayerController.
///
/// 0          enter edit mode (standing in your own store) / save and leave
/// WASD / QE  pan / turn the top-down camera, mouse wheel zooms
/// RMB drag   rotate (orbit) the camera, or pan it (Right Drag setting); RMB click deselects
/// Click      select an item in your store; click and drag an item to slide it across the floor
///            click a front wall kit box (bought in the shop), then a storefront section: it becomes
///            that type, and the old type goes back in a box nearby
/// X          cycle Move (arrows) -> Rotate (rings) -> no handles
/// R          straight to Rotate (rings) for the selected item; again to hide them
/// Drag       an arrow to slide along that axis (stops on contact), a ring to rotate
///            (snaps to 15 degrees; hold Ctrl to turn freely)
///            Let go of something with nothing under it and it drops onto whatever's below (together with
///            anything on top of it); things on a wall stay there (Settle On Release)
/// Click      a delivery box holding a window or door (bought in the shop, set down in the store):
///            the piece comes out and follows the mouse along your walls; click to put it in. More boxes
///            of the same piece follow on until there are none left (RMB / Esc stops). Drag pieces
///            along walls to move them, R turns them around, Delete takes them out: they go back in a
///            box on the floor nearby (straight away). Removing a built wall does the same for
///            the pieces in it.
/// Esc        cancel the current drag / deselect
///
/// The edit camera shows only your store: everything above it (Cutaway) and everything
/// beside it (Hide Neighbours, see StoreEditIsolation) is left out of the view.
///
/// Networking: entering edit mode, the host takes the store's items out of the world and
/// sends this player a list of them; this player edits local copies, so nothing goes over
/// the network while dragging. Leaving, the final positions go back to the host, which
/// checks each one and respawns the items (anything invalid returns to where it was).
/// Nobody else can see in during renovation, so they don't need live updates.
/// </summary>
public class StoreEditController : NetworkBehaviour
{
    private enum Tool { None, Move, Rotate }

    // Items per network message, to stay well under the transport's payload limit.
    private const int ChunkSize = 64;

    [Header("Keys")]
    [SerializeField] private KeyCode toggleKey = KeyCode.Alpha0;
    [SerializeField] private KeyCode toolKey = KeyCode.X;
    [Tooltip("Let go of something (after dragging, sliding or turning it) with nothing under it and it drops onto " +
             "whatever's below, with anything on top of it. Things on a wall stay there. Off: things hang where they're put.")]
    [SerializeField] private bool settleOnRelease = true;
    [Tooltip("Moving something up with the arrows: the bottom of it goes no higher than this above the store's " +
             "floor (meters). 0: up to the ceiling.")]
    [SerializeField, Min(0f)] private float maxLiftHeight = 2.2f;
    [Tooltip("Turning something with the rings into the floor (or what it's on): lift it just enough to turn, so " +
             "something lying flat can be stood back up. Letting go drops it back down.")]
    [SerializeField] private bool liftToRotate = true;
    [Tooltip("How long the drop takes, in seconds.")]
    [SerializeField, Min(0.01f)] private float settleSeconds = 0.25f;
    [Tooltip("Wall tool: build walls between two clicked points (needs BuiltWallSettings in the scene).")]
    [SerializeField] private KeyCode wallToolKey = KeyCode.B;
    [Tooltip("Wall tool: switch between full-height and half-height walls.")]
    [SerializeField] private KeyCode wallHeightKey = KeyCode.H;
    [Tooltip("Hides / shows the key list in the edit HUD (remembered between games). If it's the same key " +
             "as Wall Height Key, it does nothing in the wall tool (there it switches the height).")]
    [SerializeField] private KeyCode controlsKey = KeyCode.H;
    [Tooltip("Wall tool: switch between building and removing walls (holding Shift also removes).")]
    [SerializeField] private KeyCode wallEraseKey = KeyCode.E;
    [Tooltip("Takes the selected window or door out of the store (part refund).")]
    [SerializeField] private KeyCode removeKey = KeyCode.Delete;
    [Tooltip("Log (on the host) which items couldn't keep their new spot when edit mode is saved, and why.")]
    [SerializeField] private bool logEditSave = true;
    [Tooltip("Log each step of starting edit mode (key press, checks on this machine, the host's answer), and why " +
             "the key was ignored, to track down edit mode not starting.")]
    [SerializeField] private bool logEditStart = true;
    [Tooltip("Log why a window or door dragged over the floor can't be put back in its box there.")]
    [SerializeField] private bool logBoxDrop;

    private void LogStart(string text)
    {
        if (logEditStart) Debug.Log($"[StoreEdit] Start (client {OwnerClientId}): {text}", this);
    }
    [Tooltip("Wall items dragged onto a wall from the floor view hang this high (their middle), in meters above the floor.")]
    [SerializeField] private float wallHangHeight = 1.5f;
    [Tooltip("Dragging a wall item: the mouse within this many meters of a wall (on the floor) snaps it onto the wall.")]
    [SerializeField] private float wallSnapDistance = 0.6f;

    private enum RightDrag { Orbit, Pan }

    [Header("Camera")]
    [Tooltip("Starting down-angle of the camera, in degrees.")]
    [SerializeField] private float pitch = 55f;
    [Tooltip("What holding the right mouse button and moving the mouse does.")]
    [SerializeField] private RightDrag rightDrag = RightDrag.Orbit;
    [Tooltip("Degrees the camera turns per pixel of right-drag (Orbit).")]
    [SerializeField] private float orbitSensitivity = 0.25f;
    [SerializeField] private float minPitch = 25f;
    [SerializeField] private float maxPitch = 89f;
    [Tooltip("Pixels the mouse must move before a press counts as a drag rather than a click.")]
    [SerializeField] private float clickDragThreshold = 5f;
    [SerializeField] private float startDistance = 12f;
    [SerializeField] private float minDistance = 4f;
    [SerializeField] private float maxDistance = 30f;
    [SerializeField] private float panSpeed = 10f;
    [SerializeField] private float turnSpeed = 90f;
    [SerializeField] private float zoomStep = 1.5f;
    [Tooltip("How far past the store's edges the camera may pan.")]
    [SerializeField] private float panMargin = 2f;
    [Tooltip("Layers the edit camera never draws. Rarely needed now that the cutaway hides " +
             "everything above the store; use it for odd cases like a tall sign poking into view.")]
    [SerializeField] private LayerMask hiddenInEditView;

    [Header("Hide Neighbours")]
    [Tooltip("Hide everything outside your store in the edit camera (neighbouring stores, the " +
             "hallway, other players and NPCs). Walls and floors touching your store stay visible.")]
    [SerializeField] private bool hideOutsideStore = true;
    [Tooltip("Things within this many meters of your store's space still show (e.g. its walls).")]
    [SerializeField] private float outsideMargin = 0.3f;
    [Tooltip("Index (in the URP asset's Renderer List) of the renderer that has the " +
             "'MallSim/Edit Plot Clip' full-screen pass. It cuts walls and floors exactly at the " +
             "store's edge. -1 = use the default renderer (no exact cut, whole objects only).")]
    [SerializeField] private int editRendererIndex = -1;
    [Tooltip("Fill the hidden area with a plain colour instead of the sky.")]
    [SerializeField] private bool solidBackground = true;
    [SerializeField] private Color backgroundColor = new(0.08f, 0.09f, 0.11f, 1f);

    [Header("Cutaway")]
    [Tooltip("Hide everything above the store (floor above, upstairs players, NPCs, items) " +
             "in the edit camera only.")]
    [SerializeField] private bool cutaway = true;
    [Tooltip("Moves the cut up (+) or down (-) from the store's cut height, in meters.")]
    [SerializeField] private float cutOffset = 0f;

    [Header("Handles")]
    [Tooltip("How close (pixels) the mouse must be to an arrow or ring to grab it.")]
    [SerializeField] private float grabRadiusPixels = 14f;
    [Tooltip("Clicks this many times the grab radius from a handle are ignored instead of deselecting.")]
    [SerializeField] private float nearMissFactor = 2.5f;
    [SerializeField] private float rotateDegreesPerPixel = 0.5f;
    [Tooltip("Rotating with the rings snaps to this many degrees (hold Ctrl to turn freely). 0 = never snap.")]
    [SerializeField] private float snapAngle = 15f;
    [Tooltip("Selected item: jump straight to the rotate rings.")]
    [SerializeField] private KeyCode rotateKey = KeyCode.R;
    [Tooltip("Line thickness per meter of camera distance.")]
    [SerializeField] private float lineWidth = 0.006f;

    [Header("HUD")]
    [Tooltip("Draw the built-in (IMGUI) help box while editing. Only used when there's no StoreEditHud " +
             "in the scene; with one, the Canvas HUD shows instead.")]
    [SerializeField] private bool showHud = true;

    private static readonly Color BoxColor = new(1f, 1f, 1f, 0.9f);
    private static readonly Color BoxGravityColor = new(0.3f, 0.9f, 1f, 0.9f);
    private static readonly Color SlotColor = new(1f, 0.75f, 0.2f, 0.95f);

    // Storefront section being changed (-1 = none) and its on-screen module panel.
    private int selectedSlot = -1;

    private PlayerInteractInput interact;
    private Camera playerCam;
    private Camera editCam;
    private StoreEditIsolation isolation;
    private StoreEditHandles handles;
    private StorePlot editPlot;

    // Camera
    private Vector3 pivot;
    private float yaw;
    private float camPitch;
    private float distance;
    private bool rmbHeld, rmbDragging, rmbClicked;
    private Vector2 rmbPressPos, rmbLast;

    // Click-and-drag an item across the floor
    private bool freeDragPending, freeDragging;
    private Vector2 lmbPressPos;
    private Plane freePlane;
    private Vector3 freeOffset;

    // Local copies of the store's items (index = position in the host's session list)
    private readonly List<EditLocalItem> localItems = new();
    private int clientSessionId = -1;
    private bool finishing;
    private float finishStartedAt;

    // Selection and dragging
    private EditLocalItem selected;
    private Tool tool;
    private int hoverHandle = StoreEditHandles.None;
    private int dragHandle = StoreEditHandles.None;
    private Vector3 dragStartPos;
    private Quaternion dragStartRot;
    private Vector3 dragPivot;
    private float dragStartT;
    private float rotateRaw;
    private Vector2 dragTangent;
    private Vector2 lastMouse;
    private readonly Vector3[] ringBuffer = new Vector3[StoreEditHandles.RingSegments];

    // Server: final positions arriving from the editor
    private Vector3[] pendingPositions;
    private Quaternion[] pendingRotations;
    private int pendingSessionId = -1;
    private readonly List<StorePlot.NewEditItem> pendingAdded = new();

    // Windows and doors: bought this session, taken out this session, being placed now.
    private readonly List<EditLocalItem> addedItems = new();
    private EditLocalItem placing;
    private bool placingShown;
    // Delivery boxes the pieces came out of (hidden here until saved), and the one being placed from now.
    private readonly Dictionary<EditLocalItem, ShipmentPackage> addedFrom = new();
    private ShipmentPackage placingBox;
    private readonly Dictionary<ShipmentPackage, List<(Renderer r, Collider c)>> hiddenBoxes = new();
    private readonly Dictionary<ShipmentPackage, Rigidbody> heldStill = new(); // hidden boxes we stopped falling
    private string openingInfo;

    /// <summary>True while this player is in edit mode. PlayerController / PlayerInteractInput pause on it.</summary>
    public bool IsEditing => editPlot != null;

    // Which copy stands in for which real item (by the real one's network id), and which copies were made.
    private readonly Dictionary<ulong, int> editIndexOfLive = new();
    private readonly HashSet<int> createdCopies = new();

    /// <summary>The store being edited (null: not editing).</summary>
    public StorePlot EditPlot => editPlot;
    /// <summary>The copies of the store's items (by session index; null: taken out, or never made).</summary>
    public IReadOnlyList<EditLocalItem> EditCopies => localItems;
    /// <summary>Windows, doors and wall items put in this edit (no real object yet).</summary>
    public IReadOnlyList<EditLocalItem> AddedEditCopies => addedItems;
    /// <summary>The item selected in edit mode (null: none).</summary>
    public EditLocalItem SelectedEditCopy => selected;
    /// <summary>Something's being dragged or placed right now.</summary>
    public bool EditBusy => (selected != null && selected.IsDragging) || placing != null || kitBox != null;

    /// <summary>
    /// The edit copy of a real item (or of what's on it): true and the copy; true and null: taken out this
    /// edit; false: not part of the edit.
    /// </summary>
    public bool TryGetEditCopy(Component real, out EditLocalItem copy)
    {
        copy = null;
        if (real == null || !IsEditing) return false;
        var no = real.GetComponentInParent<NetworkObject>();
        if (no == null || !editIndexOfLive.TryGetValue(no.NetworkObjectId, out int index)) return false;
        if (index < localItems.Count) copy = localItems[index];
        return copy != null || createdCopies.Contains(index);
    }

    /// <summary>The real item a copy stands in for (null: bought this edit, or not found).</summary>
    public NetworkObject RealOf(EditLocalItem copy) => copy != null ? RealAt(copy.Index) : null;

    /// <summary>The real item at a session index (null: none, or not found).</summary>
    public NetworkObject RealAt(int index)
    {
        if (index < 0 || NetworkManager == null) return null;
        foreach (var kv in editIndexOfLive)
            if (kv.Value == index)
                return NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(kv.Key, out var no) ? no : null;
        return null;
    }

    /* ========================= LIFECYCLE ========================= */

    private void Awake()
    {
        interact = GetComponent<PlayerInteractInput>();
        if (GetComponent<EditAppealView>() == null) gameObject.AddComponent<EditAppealView>(); // the appeal view (V)
    }

    public override void OnNetworkSpawn()
    {
        if (IsOwner) playerCam = GetComponentInChildren<Camera>(true);
    }

    public override void OnNetworkDespawn()
    {
        if (IsOwner && IsEditing) ExitView();
        ClearLocalItems();
    }

    public override void OnDestroy()
    {
        ClearLocalItems();
        ShowLive();
        if (editCam != null) Destroy(editCam.gameObject);
        if (handles != null) Destroy(handles.gameObject);
        base.OnDestroy();
    }

    private System.Action drawHud;

    private void Update()
    {
        // Built-in HUD, only without a StoreEditHud in the scene.
        bool builtIn = IsOwner && StoreEditHud.Instance == null &&
                       ((Time.time < refusalUntil && !string.IsNullOrEmpty(refusalMessage)) || (IsEditing && showHud));
        ImGuiHost.Set(this, builtIn ? drawHud ??= DrawBuiltInHud : null);
        if (!IsOwner || !IsSpawned) return;

        // A menu is open: ignore edit-mode keys and mouse until it closes.
        bool menuOpen = UIState.IsMenuOpen;

        bool togglePressed = Input.GetKeyDown(toggleKey) || (toggleKey == KeyCode.Alpha0 && Input.GetKeyDown(KeyCode.Keypad0));
        if (togglePressed && menuOpen) LogStart($"key ignored: a menu counts as open ({UIState.Describe()}).");
        else if (togglePressed && PriceScanner.LocalTyping) LogStart("key ignored: typing a price into the scanner.");
        else if (togglePressed)
        {
            if (IsEditing) Finish();
            else TryStart();
        }

        SyncEditState();
        if (!IsEditing) return;

        if (!menuOpen)
        {
            UpdateCamera();
            if (!finishing && Input.GetKeyDown(controlsKey) && !(wallTool && controlsKey == wallHeightKey))
                ControlsHidden = !ControlsHidden;
            if (!finishing) UpdateTools();
        }
        if (!finishing) CheckOpeningsAfterWallChange();
        DrawHandles();
    }

    /* ========================= ENTER / EXIT ========================= */

    private void TryStart()
    {
        var mall = MallManager.Instance;
        if (mall == null)
        {
            Debug.Log("[StoreEdit] No MallManager in the scene, so there are no stores to edit.");
            return;
        }

        var plot = mall.GetPlotAt(transform.position);
        if (plot == null || !plot.IsAuthorized(OwnerClientId))
        {
            Debug.Log("[StoreEdit] Stand inside your own store to edit it.");
            LogStart(plot == null
                ? $"not in any store (at {transform.position})."
                : $"'{plot.DisplayName}' isn't yours (owner team {plot.OwnerTeamId}, mine {MallManager.GetTeamOf(OwnerClientId)}).");
            return;
        }
        if (plot.IsRenovating && plot.EditorClientId != OwnerClientId)
        {
            Debug.Log("[StoreEdit] Someone else is already editing this store.");
            LogStart($"'{plot.DisplayName}' is being edited by client {plot.EditorClientId}.");
            return;
        }

        LogStart($"asking the host to edit '{plot.DisplayName}' (finishing {finishing}).");
        RequestStartEditRpc();
    }

    /// <summary>Send every local copy's final position to the host, then ask it to finish.</summary>
    private void Finish()
    {
        // Pressing 0 again after a few seconds re-sends, in case the first attempt was lost.
        if (finishing && Time.time - finishStartedAt < 3f) return;
        CancelPlacing();
        if (editPlot != null && editPlot.HasStorefrontWalls && !LocalStorefrontHasDoor())
        {
            ShowEditMessage("Your storefront needs at least one door (N to buy one).");
            return;
        }
        FinishSettling(); // anything still dropping lands before it's sent
        finishing = true;
        finishStartedAt = Time.time;
        StopApplyingKit();
        Deselect();
        selectedSlot = -1;

        int count = localItems.Count;
        for (int start = 0; start < count; start += ChunkSize)
        {
            int n = Mathf.Min(ChunkSize, count - start);
            var positions = new Vector3[n];
            var rotations = new Quaternion[n];
            for (int k = 0; k < n; k++)
            {
                var item = localItems[start + k];
                // A missing copy sends "no position", so the host keeps that item where it was.
                positions[k] = item != null ? item.transform.position : Vector3.positiveInfinity;
                rotations[k] = item != null ? item.transform.rotation : Quaternion.identity;
            }
            SubmitEditPosesRpc(clientSessionId, start, positions, rotations);
        }

        // Windows and doors taken out or bought this session.
        var newIds = new List<int>();
        var newPositions = new List<Vector3>();
        var newRotations = new List<Quaternion>();
        var newPaints = new List<uint>();
        var newBoxes = new List<ulong>();
        foreach (var item in addedItems)
        {
            if (item == null || !addedFrom.TryGetValue(item, out var box) || box == null) continue;
            newIds.Add(item.Def.id);
            newPositions.Add(item.transform.position);
            newRotations.Add(item.transform.rotation);
            newPaints.Add(item.Paint);
            newBoxes.Add(box.NetworkObjectId);
        }
        SubmitEditChangesRpc(clientSessionId, newIds.ToArray(), newPositions.ToArray(), newRotations.ToArray(),
                             newPaints.ToArray(), newBoxes.ToArray());

        FinishEditRpc(clientSessionId);
        // The local copies stay until the host has saved (see SyncEditState): by then the items it replaced
        // at their new places have arrived.
    }

    /// <summary>Follows the host's decision: enter/leave the view when the synced edit state changes.</summary>
    private void SyncEditState()
    {
        var target = MallManager.Instance != null ? MallManager.Instance.GetPlotEditedBy(OwnerClientId) : null;
        if (target == editPlot) return;

        if (editPlot != null) ExitView();
        if (target != null) EnterView(target);
    }

    private void EnterView(StorePlot plot)
    {
        LogStart($"entering edit view of '{plot.DisplayName}'.");
        editPlot = plot;
        StockBatcher.Paused = true; // shelf stock outside the store isn't drawn in edit view (edit copies show this store's)
        checkedWallVersion = seenWallVersion = CuttableWall.Version; // only check after walls change during this session
        finishing = false;
        if (editCam == null) CreateEditCamera();
        if (handles == null) handles = StoreEditHandles.Create();

        // Hide everything outside this store from the edit camera.
        isolation.Plot = plot;
        isolation.Margin = outsideMargin;
        isolation.AlwaysShow = new[] { handles.transform };
        isolation.Background = backgroundColor;
        isolation.enabled = hideOutsideStore;
        if (hideOutsideStore && solidBackground)
        {
            editCam.clearFlags = CameraClearFlags.SolidColor;
            editCam.backgroundColor = backgroundColor;
        }
        else if (playerCam != null)
        {
            editCam.clearFlags = playerCam.clearFlags;
            editCam.backgroundColor = playerCam.backgroundColor;
        }

        Bounds b = plot.GetWorldBounds();
        pivot = new Vector3(b.center.x, b.min.y, b.center.z);
        yaw = transform.eulerAngles.y;
        camPitch = Mathf.Clamp(pitch, minPitch, maxPitch);
        distance = Mathf.Clamp(startDistance, minDistance, maxDistance);
        rmbHeld = rmbDragging = rmbClicked = false;
        ApplyCamera();

        if (playerCam != null) playerCam.enabled = false;
        editCam.enabled = true;

        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    private void ExitView()
    {
        StockBatcher.Paused = false;
        SetWallTool(false);
        Deselect();
        selectedSlot = -1;
        ClearLocalItems();
        ShowLive();
        clientSessionId = -1;
        finishing = false;

        if (handles != null) handles.HideAll();
        if (isolation != null) isolation.enabled = false; // turns everything it hid back on
        if (editCam != null)
        {
            editCam.ResetProjectionMatrix();
            editCam.enabled = false;
        }
        cutActive = false;
        if (playerCam != null) playerCam.enabled = true;

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
        editPlot = null;
    }

    private void CreateEditCamera()
    {
        var go = new GameObject("[StoreEditCamera]");
        editCam = go.AddComponent<Camera>();
        if (playerCam != null) editCam.CopyFrom(playerCam);
        editCam.cullingMask &= ~hiddenInEditView.value;
        editCam.enabled = false;

        isolation = go.AddComponent<StoreEditIsolation>();
        isolation.enabled = false;

        // Match the player camera's URP settings (post-processing, anti-aliasing), and switch
        // to the edit renderer that holds the exact-edge cut if one is set.
        var editData = editCam.GetUniversalAdditionalCameraData();
        if (playerCam != null && playerCam.TryGetComponent<UniversalAdditionalCameraData>(out var playerData))
        {
            editData.renderPostProcessing = playerData.renderPostProcessing;
            editData.antialiasing = playerData.antialiasing;
            editData.antialiasingQuality = playerData.antialiasingQuality;
        }
        if (editRendererIndex >= 0) editData.SetRenderer(editRendererIndex);
    }

    private void ClearLocalItems()
    {
        foreach (var item in localItems)
            if (item != null) Destroy(item.gameObject);
        localItems.Clear();
        editIndexOfLive.Clear();
        createdCopies.Clear();
        foreach (var item in addedItems)
            if (item != null) Destroy(item.gameObject);
        addedItems.Clear();
        if (placing != null) Destroy(placing.gameObject);
        placing = null;
        placingBox = null;
        kitBox = null;
        addedFrom.Clear();
        ShowAllBoxes();
        openingInfo = null;
        selected = null;
    }

    /* ========================= CAMERA ========================= */

    private void UpdateCamera()
    {
        float dt = Time.deltaTime;
        Quaternion flat = Quaternion.Euler(0f, yaw, 0f);
        Vector3 fwd = flat * Vector3.forward;
        Vector3 right = flat * Vector3.right;

        float x = (Input.GetKey(KeyCode.D) ? 1f : 0f) - (Input.GetKey(KeyCode.A) ? 1f : 0f);
        float z = (Input.GetKey(KeyCode.W) ? 1f : 0f) - (Input.GetKey(KeyCode.S) ? 1f : 0f);
        float speed = panSpeed * (distance / Mathf.Max(0.01f, startDistance));
        pivot += (right * x + fwd * z) * speed * dt;

        if (Input.GetKey(KeyCode.Q)) yaw -= turnSpeed * dt;
        if (Input.GetKey(KeyCode.E)) yaw += turnSpeed * dt;

        float scroll = Input.mouseScrollDelta.y;
        if (scroll != 0f) distance = Mathf.Clamp(distance - scroll * zoomStep, minDistance, maxDistance);

        // Right mouse: drag moves the camera, a plain click (no drag) deselects.
        Vector2 mouse = Input.mousePosition;
        rmbClicked = false;
        if (Input.GetMouseButtonDown(1))
        {
            rmbHeld = true;
            rmbDragging = false;
            rmbPressPos = rmbLast = mouse;
        }
        if (rmbHeld && Input.GetMouseButton(1))
        {
            if (!rmbDragging && (mouse - rmbPressPos).sqrMagnitude > clickDragThreshold * clickDragThreshold)
                rmbDragging = true;

            if (rmbDragging)
            {
                Vector2 d = mouse - rmbLast;
                if (rightDrag == RightDrag.Orbit)
                {
                    yaw += d.x * orbitSensitivity;
                    camPitch = Mathf.Clamp(camPitch - d.y * orbitSensitivity, minPitch, maxPitch);
                }
                else
                {
                    // Grab-the-floor panning: the store moves with the mouse.
                    float metersPerPixel = 2f * distance * Mathf.Tan(editCam.fieldOfView * 0.5f * Mathf.Deg2Rad)
                                           / Mathf.Max(1, Screen.height);
                    pivot -= (right * d.x + fwd * d.y) * metersPerPixel;
                }
            }
            rmbLast = mouse;
        }
        if (rmbHeld && Input.GetMouseButtonUp(1))
        {
            rmbClicked = !rmbDragging;
            rmbHeld = rmbDragging = false;
        }

        Bounds b = editPlot.GetWorldBounds();
        pivot.x = Mathf.Clamp(pivot.x, b.min.x - panMargin, b.max.x + panMargin);
        pivot.z = Mathf.Clamp(pivot.z, b.min.z - panMargin, b.max.z + panMargin);

        ApplyCamera();
    }

    private void ApplyCamera()
    {
        Quaternion rot = Quaternion.Euler(camPitch, yaw, 0f);
        editCam.transform.SetPositionAndRotation(pivot - rot * Vector3.forward * distance, rot);
        ApplyCutaway();
    }

    /* ========================= CUTAWAY ========================= */

    private bool cutActive;
    private float cutY;

    /// <summary>
    /// Replaces the edit camera's near clipping plane with a flat plane at the store's cut
    /// height, so nothing above it is drawn: the slab of the floor above, and anything
    /// standing on it. Only this camera is affected; nobody else's view changes.
    /// </summary>
    private void ApplyCutaway()
    {
        editCam.ResetProjectionMatrix();
        cutActive = false;
        if (!cutaway || editPlot == null) return;

        cutY = editPlot.GetEditCutHeight() + cutOffset;

        // Only works while the camera is above the cut. When zoomed in below it, the camera
        // looks down and can't see above the cut anyway, so the normal view is fine.
        if (editCam.transform.position.y <= cutY + 0.05f) return;

        // Plane facing down: keeps everything below cutY. Expressed in camera space.
        Matrix4x4 view = editCam.worldToCameraMatrix;
        Vector3 cpos = view.MultiplyPoint(new Vector3(0f, cutY, 0f));
        Vector3 cnormal = view.MultiplyVector(Vector3.down).normalized;
        var plane = new Vector4(cnormal.x, cnormal.y, cnormal.z, -Vector3.Dot(cpos, cnormal));

        editCam.projectionMatrix = editCam.CalculateObliqueMatrix(plane);
        cutActive = true;
    }

    /// <summary>
    /// Mouse ray for clicking, started just below the cut so it can't hit hidden things
    /// above it (like the bottom of the floor slab).
    /// </summary>
    private Ray EditRay(Vector2 mouse)
    {
        Ray ray = editCam.ScreenPointToRay(mouse);
        float start = cutY - 0.01f;
        if (cutActive && ray.direction.y < -1e-4f && ray.origin.y > start)
            ray.origin += ray.direction * ((ray.origin.y - start) / -ray.direction.y);
        return ray;
    }

    /* ========================= TOOLS ========================= */

    private void UpdateTools()
    {
        Vector2 mouse = Input.mousePosition;
        Ray ray = EditRay(mouse);

        if (dragHandle != StoreEditHandles.None)
        {
            if (selected == null) dragHandle = StoreEditHandles.None;
            else if (UIState.TakeEscape()) CancelDrag();
            else if (Input.GetMouseButton(0)) ContinueDrag(ray, mouse);
            else EndDrag();

            lastMouse = mouse;
            return;
        }

        if (freeDragPending || freeDragging)
        {
            UpdateFreeDrag(ray, mouse);
            lastMouse = mouse;
            return;
        }

        if (placing != null)
        {
            UpdatePlacing(ray, mouse);
            lastMouse = mouse;
            return;
        }

        if (kitBox != null)
        {
            UpdateApplyingKit(ray);
            lastMouse = mouse;
            return;
        }

        if (Input.GetKeyDown(wallToolKey)) SetWallTool(!wallTool);
        if (wallTool)
        {
            UpdateWallTool(ray, mouse);
            lastMouse = mouse;
            return;
        }

        if (selected != null && selected.Opening != null)
        {
            // Windows and doors stay in their wall: no arrows, rings or gravity.
            tool = Tool.None;
            if (Input.GetKeyDown(rotateKey)) FlipOpening(selected);
            if (Input.GetKeyDown(removeKey) || Input.GetKeyDown(KeyCode.Backspace)) RemoveEditItems(new List<EditLocalItem> { selected }, null);
            else if (UIState.TakeEscape() || rmbClicked) Deselect();
        }
        else if (selected != null)
        {
            if (Input.GetKeyDown(removeKey))
                ShowEditMessage("Only windows and doors can be removed here.");
            if (Input.GetKeyDown(toolKey))
                tool = tool == Tool.None ? Tool.Move : tool == Tool.Move ? Tool.Rotate : Tool.None; // None -> Move -> Rotate -> None
            if (Input.GetKeyDown(rotateKey) && !FlipOnWall()) // on a wall: turn it round; otherwise the rings
                tool = tool == Tool.Rotate ? Tool.None : Tool.Rotate;

            if (UIState.TakeEscape() || rmbClicked)
                Deselect();
        }

        hoverHandle = PickHandle(mouse, grabRadiusPixels);

        if (Input.GetMouseButtonDown(0))
        {
            if (hoverHandle != StoreEditHandles.None)
                BeginDrag(hoverHandle, ray, mouse);
            else if (PickHandle(mouse, grabRadiusPixels * nearMissFactor) == StoreEditHandles.None)
                TrySelect(ray, mouse); // a near-miss on a handle keeps the selection instead
        }

        lastMouse = mouse;
    }

    private void TrySelect(Ray ray, Vector2 mouse)
    {
        int mask = interact != null ? interact.PickupMask.value : Physics.DefaultRaycastLayers;
        if (Physics.Raycast(ray, out RaycastHit hit, 500f, mask, QueryTriggerInteraction.Ignore))
        {
            // A delivery box with a window or door in it: take the piece out and place it.
            var box = hit.collider.GetComponentInParent<ShipmentPackage>();
            if (box != null && IsUsablePieceBox(box))
            {
                if (ItemCatalog.Instance.TryGet(box.ContainedItemId, out var boxed) && FrontWallKit.IsKit(boxed))
                    StartApplyingKit(box);
                else
                    StartPlacing(box);
                return;
            }

            var item = hit.collider.GetComponentInParent<EditLocalItem>();
            if (item != null && IsBusyCounter(RealOf(item)))
            {
                Deselect();
                ShowEditMessage("Someone's checking out at this counter: it stays put until they're served.");
                return;
            }
            if (item != null)
            {
                if (item != selected) Select(item);

                // Get ready to slide it if the mouse moves before the button is released.
                freeDragPending = true;
                lmbPressPos = mouse;
                freePlane = new Plane(Vector3.up, hit.point);
                freeOffset = item.transform.position - hit.point;
                freeOffset.y = 0f;
                return;
            }
        }

        if (TryPickFrontSlot(ray, out _))
        {
            Deselect();
            ShowEditMessage("To change this part of your storefront, click a front wall kit box (bought in the shop), then this.");
            return;
        }

        if (TryPickWallPanel(ray, out int panelIndex))
        {
            Deselect();
            int kit = editPlot.GetWallPanelKit(panelIndex);
            if (kit != 0 && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
            {
                int hung = CountHungOnPanel(panelIndex);
                if (hung > 0) ShowEditMessage($"Take the {hung} thing{(hung == 1 ? "" : "s")} hung on this wall off first.");
                else
                {
                    RequestRemovePanelKitRpc(panelIndex);
                    ShowEditMessage($"{editPlot.GetWallPanelKitName(panelIndex)} taken down: it's back in a box nearby.");
                }
            }
            else
                ShowEditMessage(kit != 0
                    ? $"This wall is {editPlot.GetWallPanelKitName(panelIndex)}. Shift+click to take it down (back in a box), or click another wall kit box, then this."
                    : "To change this wall, click a wall kit box (bought in the shop), then this.");
            return;
        }

        if (TryPickBuiltWallFace(ray, out int wallId, out _))
        {
            Deselect();
            int kit = editPlot.GetBuiltWallKit(wallId);
            if (kit != 0 && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
            {
                RequestRemoveBuiltWallKitRpc(wallId);
                ShowEditMessage($"{editPlot.GetBuiltWallKitName(wallId)} taken down: it's back in a box nearby.");
            }
            else if (kit != 0)
                ShowEditMessage($"This wall is {editPlot.GetBuiltWallKitName(wallId)}. Shift+click to take it down (back in a box), or click another wall kit box, then this.");
            // (A plain built wall: nothing to say, so clicks for building and painting aren't talked over.)
            return;
        }

        Deselect();
    }

    // A checkout counter with a customer at it (or their things on it) can't be moved or removed in edit mode.
    private static bool IsBusyCounter(Component real) =>
        real != null && real.TryGetComponent<CheckoutCounter>(out var counter) && counter.IsBusy;

    /* ========================= STOREFRONT ========================= */

    /// <summary>
    /// Did the click land on one of this store's storefront sections? The renovation wall in
    /// front of it is looked through; anything else in the way blocks the click.
    /// </summary>
    private bool TryPickFrontSlot(Ray ray, out int slot)
    {
        slot = -1;
        var hits = Physics.RaycastAll(ray, 500f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
        foreach (var hit in hits)
        {
            if (editPlot.IsStorefrontCover(hit.collider.transform)) continue;
            return editPlot.TryGetFrontSlot(hit.collider.transform, out slot);
        }
        return false;
    }

    // Things hung on a storefront section (as edited here). Swapping the section would leave them
    // floating, so they have to come off first. Windows and doors in it are checked after the swap:
    // any that no longer fit are taken out and refunded.
    private int CountHungOnFrontSlot(int index)
    {
        var shown = editPlot != null ? editPlot.GetFrontSlotShown(index) : null;
        if (shown == null) return 0;
        bool IsSection(Collider c) => c.transform.IsChildOf(shown.transform);
        float floor = editPlot.FloorHeight;
        int n = 0;
        void Check(EditLocalItem item)
        {
            if (item == null || !item.gameObject.activeInHierarchy || item.Opening != null) return;
            Transform t = item.transform;
            if (PlacementCheck.IsHungAgainst(item.Def, t.position, t.rotation, floor, IsSection)) n++;
        }
        foreach (var item in localItems) Check(item);
        foreach (var item in addedItems) Check(item);
        return n;
    }

    /* ---- front wall kits: click a kit box, then a storefront section ---- */

    private ShipmentPackage kitBox;
    private string kitInfo;

    private void StartApplyingKit(ShipmentPackage box)
    {
        CancelPlacing();
        Deselect();
        kitBox = box;
        selectedSlot = -1;
        kitInfo = null;
    }

    private bool warnedIdClash;

    private void StopApplyingKit(string message = null)
    {
        kitBox = null;
        selectedSlot = -1;
        kitInfo = null;
        if (!string.IsNullOrEmpty(message)) ShowEditMessage(message);
    }

    /// <summary>A kit box is picked: the storefront section under the mouse is outlined; click to put it up.</summary>
    private void UpdateApplyingKit(Ray ray)
    {
        if (UIState.TakeEscape() || rmbClicked || kitBox == null || !kitBox.IsSpawned ||
            !ItemCatalog.Instance.TryGet(kitBox.ContainedItemId, out var def) || !FrontWallKit.TryGetModule(def, out var module))
        {
            StopApplyingKit();
            return;
        }

        // A store wall (one of its wall panels) under the mouse, if the kit can go on those.
        if (TryPickWallPanel(ray, out int panelIndex))
        {
            selectedSlot = -1;
            UpdateApplyingPanelKit(def, module, panelIndex);
            return;
        }
        // A wall built in the store (the kit goes on both its sides).
        if (TryPickBuiltWallFace(ray, out int wallId, out _))
        {
            selectedSlot = -1;
            UpdateApplyingBuiltWallKit(module, wallId);
            return;
        }

        string where = module.OnStorefront && module.OnStoreWalls ? "a section of your storefront or one of your store's walls"
                     : module.OnStoreWalls ? "one of your store's walls" : "a section of your storefront";
        if (!TryPickFrontSlot(ray, out int slot))
        {
            selectedSlot = -1;
            kitInfo = $"{module.DisplayName}: click {where}";
            return;
        }
        selectedSlot = slot; // outlined
        if (!module.OnStorefront)
        {
            kitInfo = $"{module.DisplayName} goes on your store's walls, not the storefront";
            return;
        }

        string why = null;
        int hung = CountHungOnFrontSlot(slot);
        if (editPlot.GetFrontModuleId(slot) == module.ModuleId)
        {
            // The same id but not the same wall: two module types were given one Module Id.
            string here = editPlot.GetFrontModuleName(slot);
            why = here != module.DisplayName
                ? $"Can't swap: this section ({here}) and {module.DisplayName} both have Module Id {module.ModuleId}. Give each WallModule its own Module Id"
                : $"This section is already {module.DisplayName}";
            if (here != module.DisplayName && !warnedIdClash)
            {
                warnedIdClash = true;
                Debug.LogWarning($"[StoreEdit] Front wall types share Module Id {module.ModuleId}: '{here}' (in the scene) and " +
                                 $"'{module.DisplayName}' (kit '{def.displayName}'). Every WallModule needs its own Module Id (1-255).", module);
            }
        }
        else if (editPlot.WouldRemoveLastEntrance(slot, module.ModuleId)) why = "Your store needs at least one doorway";
        else if (hung > 0) why = $"Take the {hung} thing{(hung == 1 ? "" : "s")} hung on this section off first";
        kitInfo = why ?? $"Click: put up {module.DisplayName} here (now {editPlot.GetFrontModuleName(slot)})";

        if (!Input.GetMouseButtonDown(0) || why != null) return;
        int old = editPlot.GetFrontModuleId(slot);
        RequestApplyFrontKitRpc(slot, kitBox.NetworkObjectId);
        StopApplyingKit(FrontWallKit.TryFindKitItem(old, out _)
            ? $"{module.DisplayName} put up. The old front is back in a box nearby."
            : $"{module.DisplayName} put up.");
    }

    // A kit picked and one of the store's walls under the mouse: click to put it up on that wall.
    private void UpdateApplyingPanelKit(ItemDef def, WallModule module, int index)
    {
        string why = null;
        int now = editPlot.GetWallPanelKit(index);
        if (!module.OnStoreWalls) why = $"{module.DisplayName} only goes on the storefront";
        else if (now == module.ModuleId) why = $"This wall is already {module.DisplayName}";
        else
        {
            int hung = CountHungOnPanel(index);
            if (hung > 0) why = $"Take the {hung} thing{(hung == 1 ? "" : "s")} hung on this wall off first";
        }
        kitInfo = why ?? $"Click: put up {module.DisplayName} on this wall (now {editPlot.GetWallPanelKitName(index)})";
        if (!Input.GetMouseButtonDown(0) || why != null) return;
        RequestApplyPanelKitRpc(index, kitBox.NetworkObjectId);
        StopApplyingKit(now != 0 && FrontWallKit.TryFindKitItem(now, out _)
            ? $"{module.DisplayName} put up. The old wall kit is back in a box nearby."
            : $"{module.DisplayName} put up.");
    }

    // A kit picked and a built wall under the mouse: click to put it up (the whole wall, both sides).
    private void UpdateApplyingBuiltWallKit(WallModule module, int wallId)
    {
        string why = null;
        int now = editPlot.GetBuiltWallKit(wallId);
        bool both = editPlot.TryGetBuiltWallById(wallId, out var w) && w.kitRight == w.kitLeft;
        if (!module.OnStoreWalls) why = $"{module.DisplayName} only goes on the storefront";
        else if (now == module.ModuleId && both) why = $"This wall is already {module.DisplayName}";
        else
        {
            int hung = CountHungOnBuiltWall(wallId, 0) + CountHungOnBuiltWall(wallId, 1);
            if (hung > 0) why = $"Take the {hung} thing{(hung == 1 ? "" : "s")} hung on this wall off first";
        }
        kitInfo = why ?? $"Click: put up {module.DisplayName} on this wall, both sides (now {editPlot.GetBuiltWallKitName(wallId)})";
        if (!Input.GetMouseButtonDown(0) || why != null) return;
        RequestApplyBuiltWallKitRpc(wallId, kitBox.NetworkObjectId);
        StopApplyingKit(now != 0 && now != module.ModuleId && FrontWallKit.TryFindKitItem(now, out _)
            ? $"{module.DisplayName} put up. The old wall kit is back in a box nearby."
            : $"{module.DisplayName} put up.");
    }

    // A wall built in this store under the mouse (it, not something in front of it), and which side was clicked.
    private bool TryPickBuiltWallFace(Ray ray, out int wallId, out int side)
    {
        wallId = -1;
        side = 0;
        if (editPlot == null) return false;
        var hits = Physics.RaycastAll(ray, 500f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
        foreach (var hit in hits)
        {
            if (editPlot.IsStorefrontCover(hit.collider.transform)) continue;
            var piece = hit.collider.GetComponentInParent<BuiltWallPiece>();
            if (piece == null || piece.Plot != editPlot || !editPlot.TryGetBuiltWallById(piece.WallId, out var w)) return false;
            wallId = w.id;
            side = w.SideOf(hit.point);
            return true;
        }
        return false;
    }

    // One of this store's walls (a wall panel, or the kit over one) under the mouse.
    private bool TryPickWallPanel(Ray ray, out int index)
    {
        index = -1;
        if (editPlot == null) return false;
        var hits = Physics.RaycastAll(ray, 500f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
        foreach (var hit in hits)
        {
            if (editPlot.IsStorefrontCover(hit.collider.transform)) continue;
            var panel = WallKitRow.PanelOf(hit.collider.transform);
            if (panel == null || panel.Plot != editPlot || panel.Index < 0) return false;
            index = panel.Index;
            return true;
        }
        return false;
    }

    // Things hung on one of the store's walls (as edited here): a new kit's surface is somewhere else.
    private int CountHungOnPanel(int index)
    {
        if (!editPlot.TryGetWallPanel(index, out var panel)) return 0;
        bool IsWall(Collider c) => c.transform.IsChildOf(panel.transform) ||
                                   (panel.KitRow != null && c.transform.IsChildOf(panel.KitRow.transform));
        float floor = editPlot.FloorHeight;
        int n = 0;
        void Check(EditLocalItem item)
        {
            if (item == null || !item.gameObject.activeInHierarchy || item.Opening != null) return;
            Transform t = item.transform;
            if (PlacementCheck.IsHungAgainst(item.Def, t.position, t.rotation, floor, IsWall)) n++;
        }
        foreach (var item in localItems) Check(item);
        foreach (var item in addedItems) Check(item);
        return n;
    }

    // Things hung on one side of a built wall (a kit can't go up over them).
    private int CountHungOnBuiltWall(int wallId, int side)
    {
        if (!editPlot.TryGetBuiltWallById(wallId, out var wall)) return 0;
        bool IsWall(Collider c)
        {
            var piece = c.GetComponentInParent<BuiltWallPiece>();
            return piece != null && piece.Plot == editPlot && piece.WallId == wallId;
        }
        float floor = editPlot.FloorHeight;
        int n = 0;
        void Check(EditLocalItem item)
        {
            if (item == null || !item.gameObject.activeInHierarchy || item.Opening != null) return;
            Transform t = item.transform;
            if (wall.SideOf(t.position) == side && PlacementCheck.IsHungAgainst(item.Def, t.position, t.rotation, floor, IsWall)) n++;
        }
        foreach (var item in localItems) Check(item);
        foreach (var item in addedItems) Check(item);
        return n;
    }

    /* ========================= CLICK-AND-DRAG ========================= */

    private void UpdateFreeDrag(Ray ray, Vector2 mouse)
    {
        if (selected == null)
        {
            freeDragPending = freeDragging = false;
            return;
        }

        if (freeDragPending)
        {
            if (!Input.GetMouseButton(0)) { freeDragPending = false; return; } // just a click
            if ((mouse - lmbPressPos).sqrMagnitude < clickDragThreshold * clickDragThreshold) return;

            freeDragPending = false;
            freeDragging = true;
            dragStartPos = selected.transform.position;
            dragStartRot = selected.transform.rotation;
            selected.SetDragging(true);
            GatherRiders(selected);
        }

        if (UIState.TakeEscape())
        {
            freeDragging = false;
            HideBoxDrop(selected);
            selected.SetPose(dragStartPos, dragStartRot);
            selected.SetFaded(false);
            selected.SetDragging(false);
            return;
        }
        if (!Input.GetMouseButton(0))
        {
            freeDragging = false;
            var dropped = selected;
            dropped.SetDragging(false);
            SettleOpening(dropped, dragStartPos, dragStartRot); // may box it (and deselect it)
            return;
        }

        // Wall items follow the mouse onto walls (and FloorOrWall items onto floors too).
        if (DragOnSurfaces(ray)) return;

        if (!freePlane.Raycast(ray, out float enter)) return;

        Vector3 pos = selected.transform.position;
        Vector3 target = ray.GetPoint(enter) + freeOffset;
        target.y = pos.y;

        // Slide toward the mouse; on contact, keep sliding along whichever side is free.
        Vector3 reached = Step(pos, target - pos);
        Vector3 rest = target - reached;
        if (rest.sqrMagnitude > 1e-6f)
        {
            reached = Step(reached, new Vector3(rest.x, 0f, 0f));
            reached = Step(reached, new Vector3(0f, 0f, rest.z));
        }

        if ((reached - pos).sqrMagnitude > 1e-10f)
            selected.SetPose(reached, selected.transform.rotation);
    }

    private static readonly RaycastHit[] SurfaceHits = new RaycastHit[16];

    /// <summary>
    /// For items that can hang on walls: put the item where the mouse points. On a wall it hangs
    /// there (back flat on the wall, upright); on a floor or shelf top it stands there if it's a
    /// FloorOrWall item. Spots that overlap something or leave the store are skipped. Returns false
    /// for ordinary floor items, which slide as before.
    /// </summary>
    private bool DragOnSurfaces(Ray ray)
    {
        if (selected.Opening != null)
        {
            DragOpening(selected, ray);
            return true;
        }

        var def = selected.Def;
        var mounting = PlacementCheck.GetMounting(def);
        if (mounting == ItemPickupNet.Mounting.Floor) return false;

        int mask = interact != null ? interact.PlacementMask.value : Physics.DefaultRaycastLayers;
        int n = Physics.RaycastNonAlloc(ray, SurfaceHits, 500f, mask, QueryTriggerInteraction.Ignore);

        // Nearest hit that isn't the item itself.
        int best = -1;
        for (int i = 0; i < n; i++)
        {
            if (SurfaceHits[i].collider.transform.IsChildOf(selected.transform)) continue;
            if (best < 0 || SurfaceHits[i].distance < SurfaceHits[best].distance) best = i;
        }
        if (best < 0) return true;
        var hit = SurfaceHits[best];

        Vector3 pos;
        Quaternion rot;
        if (PlacementCheck.IsWallNormal(hit.normal) && PlacementCheck.IsWallLayer(hit.collider, WallMask()))
        {
            KeepFacingWallPose(def, hit.point, hit.normal, out pos, out rot);
        }
        else if (TryNearbyWall(def, hit.point, out Vector3 wallPoint, out Vector3 wallNormal))
        {
            // From above you mostly see floor, so a wall near the mouse counts: the item stays on it
            // (at its current height) instead of dropping to the floor the moment the mouse slips off.
            KeepFacingWallPose(def, wallPoint, wallNormal, out pos, out rot);
        }
        else if (mounting == ItemPickupNet.Mounting.FloorOrWall && hit.normal.y > 0.7f)
        {
            // Off the wall onto the floor: standing the way its prefab does, facing the way it faced.
            rot = PlacementCheck.Upright(def, PlacementCheck.YawOf(def, selected.transform.rotation));
            pos = hit.point + Vector3.up * PlacementCheck.PivotHeightAboveBase(def, rot);
        }
        else return true; // wall-only item over a floor: stay where it is

        if (editPlot.ContainsItem(def, pos, rot) && PlacementCheck.IsClear(def, pos, rot, EditMask(), selected.transform))
            selected.SetPose(pos, rot);
        return true;
    }

    private static readonly Vector3[] SnapDirs =
    {
        new(1, 0, 0), new(-1, 0, 0), new(0, 0, 1), new(0, 0, -1),
        new(0.7071f, 0, 0.7071f), new(-0.7071f, 0, 0.7071f), new(0.7071f, 0, -0.7071f), new(-0.7071f, 0, -0.7071f),
    };

    /// <summary>
    /// A wall within Wall Snap Distance of a floor point, found at hanging height: the selected item's
    /// current middle if it's already on a wall, otherwise Wall Hang Height above the floor.
    /// </summary>
    // Hung on a wall, with whichever face outward is closer to how it's turned now (so moving it along a
    // wall, or onto another, never spins it round; R turns it the other way).
    private void KeepFacingWallPose(ItemDef def, Vector3 point, Vector3 normal, out Vector3 pos, out Quaternion rot)
    {
        PlacementCheck.WallPose(def, point, normal, false, out pos, out rot);
        PlacementCheck.WallPose(def, point, normal, true, out Vector3 pos2, out Quaternion rot2);
        Quaternion now = selected.transform.rotation;
        if (Quaternion.Angle(now, rot2) < Quaternion.Angle(now, rot)) { pos = pos2; rot = rot2; }
    }

    // R on an item hung on a wall: the other face outward, on the same wall. True if it was on a wall.
    private bool FlipOnWall()
    {
        var def = selected.Def;
        if (def == null || PlacementCheck.GetMounting(def) == ItemPickupNet.Mounting.Floor ||
            !PlacementCheck.HasWallBehind(def, selected.transform.position, selected.transform.rotation, WallMask()) ||
            !TryNearbyWall(def, selected.transform.position, out Vector3 point, out Vector3 normal)) return false;
        PlacementCheck.WallPose(def, point, normal, false, out Vector3 pos, out Quaternion rot);
        PlacementCheck.WallPose(def, point, normal, true, out Vector3 pos2, out Quaternion rot2);
        Quaternion now = selected.transform.rotation;
        if (Quaternion.Angle(now, rot2) > Quaternion.Angle(now, rot)) { pos = pos2; rot = rot2; } // the far one
        if (PlacementCheck.IsClear(def, pos, rot, EditMask(), selected.transform)) selected.SetPose(pos, rot);
        else ShowEditMessage("No room to turn it around here.");
        return true;
    }

    private bool TryNearbyWall(ItemDef def, Vector3 floorPoint, out Vector3 wallPoint, out Vector3 wallNormal)
    {
        wallPoint = wallNormal = default;
        float hangY = editPlot.FloorHeight + wallHangHeight;
        if (PlacementCheck.HasWallBehind(def, selected.transform.position, selected.transform.rotation, WallMask()) &&
            PlacementCheck.GetTestBox(def, selected.transform.position, selected.transform.rotation, out Vector3 c, out _))
            hangY = c.y;

        Vector3 from = new(floorPoint.x, hangY, floorPoint.z);
        float best = float.MaxValue;
        foreach (var dir in SnapDirs)
        {
            if (!Physics.Raycast(from, dir, out RaycastHit h, wallSnapDistance, WallMask(), QueryTriggerInteraction.Ignore)) continue;
            if (!PlacementCheck.IsWallNormal(h.normal) || h.collider.transform.IsChildOf(selected.transform) || h.distance >= best) continue;
            best = h.distance;
            wallPoint = h.point;
            wallNormal = h.normal;
        }
        return best < float.MaxValue;
    }

    /// <summary>Move the selected item by delta, stopping at the first thing it touches.</summary>
    private Vector3 Step(Vector3 from, Vector3 delta)
    {
        float dist = delta.magnitude;
        if (dist < 1e-5f) return from;

        Quaternion rot = selected.transform.rotation;
        Vector3 dir = delta / dist;
        float allowed = PlacementCheck.CastDistance(selected.Def, from, rot, dir, dist, EditMask(), selected.transform);
        Vector3 next = from + dir * allowed;
        return editPlot.ContainsItem(selected.Def, next, rot) ? next : from;
    }

    private void Select(EditLocalItem item)
    {
        Deselect();
        selectedSlot = -1;
        selected = item;
        tool = Tool.None;
    }

    private void Deselect()
    {
        if (dragHandle != StoreEditHandles.None) CancelDrag();
        if (freeDragging && selected != null) selected.SetDragging(false);
        freeDragPending = freeDragging = false;
        hoverHandle = StoreEditHandles.None;
        selected = null;
        tool = Tool.None;
        if (handles != null) handles.HideAll();
    }

    /* ========================= THINGS ON TOP ========================= */

    // What's resting on the item being dragged (and on those, and so on), and where each sits on it: they
    // move and turn with it, so a box on a box doesn't stay floating where it was.
    private readonly List<(EditLocalItem item, Vector3 localPos, Quaternion localRot)> riders = new();
    private EditLocalItem ridersOn;

    private void GatherRiders(EditLocalItem carrier)
    {
        foreach (var (item, _, _) in riders) if (item != null) item.SetDragging(false);
        riders.Clear();
        ridersOn = carrier;
        if (carrier == null || carrier.Opening != null) return;

        var candidates = new List<EditLocalItem>();
        foreach (var c in localItems) if (c != null && c != carrier && c.Opening == null) candidates.Add(c);
        foreach (var c in addedItems) if (c != null && c != carrier && c.Opening == null) candidates.Add(c);

        var under = new List<EditLocalItem> { carrier };
        var taken = new HashSet<EditLocalItem> { carrier };
        for (int k = 0; k < under.Count; k++)
        {
            var below = under[k];
            foreach (var c in candidates)
            {
                if (taken.Contains(c) || !RestsOn(c, below)) continue;
                taken.Add(c);
                under.Add(c);
                riders.Add((c, carrier.transform.InverseTransformPoint(c.transform.position),
                            Quaternion.Inverse(carrier.transform.rotation) * c.transform.rotation));
                c.SetDragging(true); // held still while carried, even with gravity on
            }
        }
    }

    // Is Top standing on Below: straight down from the bottom of its middle, the first thing is Below.
    private static bool RestsOn(EditLocalItem top, EditLocalItem below)
    {
        if (!TryColliderBounds(top, out var b)) return false;
        Vector3 from = new(b.center.x, b.min.y + 0.05f, b.center.z);
        var hits = Physics.RaycastAll(from, Vector3.down, 0.35f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        Transform first = null;
        foreach (var h in hits)
        {
            if (h.collider.transform.IsChildOf(top.transform) || h.distance >= best) continue;
            best = h.distance;
            first = h.collider.transform;
        }
        return first != null && first.IsChildOf(below.transform);
    }

    private static bool TryColliderBounds(EditLocalItem item, out Bounds b)
    {
        b = default;
        bool any = false;
        foreach (var c in item.GetComponentsInChildren<Collider>())
        {
            if (!c.enabled || c.isTrigger) continue;
            if (!any) { b = c.bounds; any = true; } else b.Encapsulate(c.bounds);
        }
        return any;
    }

    // Each frame of a drag: the riders where they sit on it. Once it's let go they stay there (and fall
    // again if their gravity's on).
    private void CarryRiders()
    {
        if (riders.Count == 0) return;
        if (ridersOn != null)
        {
            var t = ridersOn.transform;
            foreach (var (item, localPos, localRot) in riders)
                if (item != null) item.SetPose(t.TransformPoint(localPos), t.rotation * localRot);
        }
        if (ridersOn == null || ridersOn != selected || !ridersOn.IsDragging)
        {
            foreach (var (item, _, _) in riders) if (item != null) item.SetDragging(false);
            riders.Clear();
            ridersOn = null;
        }
    }

    /* ========================= DRAGGING ========================= */

    private void BeginDrag(int handle, Ray ray, Vector2 mouse)
    {
        GetHandleGeometry(out Vector3 center, out _, out float radius);
        Vector3 axis = StoreEditHandles.Axes[handle];

        dragStartPos = selected.transform.position;
        dragStartRot = selected.transform.rotation;
        dragPivot = center;
        lastMouse = mouse;

        if (tool == Tool.Move)
        {
            dragStartT = AxisParam(ray, dragPivot, axis);
            if (float.IsNaN(dragStartT)) return; // looking straight down the axis
        }
        else
        {
            rotateRaw = 0f;

            // Turn the ring's on-screen direction at the grabbed spot into the drag direction.
            StoreEditHandles.FillRing(center, axis, radius, ringBuffer);
            Vector3 grab = ringBuffer[0];
            float best = float.MaxValue;
            foreach (var p in ringBuffer)
            {
                if (!ToScreen(p, out Vector2 s)) continue;
                float d = (s - mouse).sqrMagnitude;
                if (d < best) { best = d; grab = p; }
            }

            Vector3 tangent = Vector3.Cross(axis, grab - center).normalized;
            dragTangent = Vector2.right;
            if (ToScreen(grab, out Vector2 a) && ToScreen(grab + tangent * 0.25f, out Vector2 b) &&
                (b - a).sqrMagnitude > 1e-4f)
                dragTangent = (b - a).normalized;
        }

        dragHandle = handle;
        selected.SetDragging(true);
        GatherRiders(selected);
    }

    private void ContinueDrag(Ray ray, Vector2 mouse)
    {
        Vector3 axis = StoreEditHandles.Axes[dragHandle];
        Vector3 pos = selected.transform.position;
        Quaternion rot = selected.transform.rotation;
        int mask = EditMask();

        if (tool == Tool.Move)
        {
            float t = AxisParam(ray, dragPivot, axis);
            if (float.IsNaN(t)) return;

            // Slide from where the item is now toward the mouse, stopping at the first contact.
            Vector3 target = dragStartPos + axis * (t - dragStartT);
            // Not up near the ceiling: the bottom of it stays within Max Lift Height of the floor.
            if (maxLiftHeight > 0f && target.y > pos.y && TryColliderBounds(selected, out var lb))
            {
                float room = editPlot.FloorHeight + maxLiftHeight - lb.min.y; // how much higher it may go from here
                target.y = Mathf.Min(target.y, pos.y + Mathf.Max(0f, room));
            }
            Vector3 delta = target - pos;
            float dist = delta.magnitude;
            if (dist < 1e-5f) return;

            Vector3 dir = delta / dist;
            float allowed = PlacementCheck.CastDistance(selected.Def, pos, rot, dir, dist, mask, selected.transform);
            Vector3 next = pos + dir * allowed;
            if (editPlot.ContainsItem(selected.Def, next, rot)) selected.SetPose(next, rot);
        }
        else
        {
            rotateRaw += Vector2.Dot(mouse - lastMouse, dragTangent) * rotateDegreesPerPixel;
            bool snap = !(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)); // Ctrl = free
            float angle = snap && snapAngle > 0f ? Mathf.Round(rotateRaw / snapAngle) * snapAngle : rotateRaw;

            Quaternion q = Quaternion.AngleAxis(angle, axis);
            Quaternion nextRot = q * dragStartRot;
            Vector3 nextPos = dragPivot + q * (dragStartPos - dragPivot); // spin around the item's middle

            // Rotations that would push into something are skipped, so nothing ends up overlapping. Turning
            // into the floor (or what it sits on), it's lifted just enough to turn instead: something lying
            // flat can be stood back up. Letting go drops it back down (Settle).
            if (!editPlot.ContainsItem(selected.Def, nextPos, nextRot)) return;
            if (PlacementCheck.IsClear(selected.Def, nextPos, nextRot, mask, selected.transform))
            {
                selected.SetPose(nextPos, nextRot);
                return;
            }
            if (!liftToRotate) return;
            var size = selected.Def.LocalBounds.size;
            float most = Vector3.Scale(size, selected.transform.lossyScale).magnitude;
            for (float up = 0.04f; up <= most + 0.04f; up += 0.04f)
            {
                Vector3 lifted = nextPos + Vector3.up * up;
                if (!editPlot.ContainsItem(selected.Def, lifted, nextRot)) break;
                if (!PlacementCheck.IsClear(selected.Def, lifted, nextRot, mask, selected.transform)) continue;
                selected.SetPose(lifted, nextRot);
                break;
            }
        }
    }

    private void EndDrag()
    {
        dragHandle = StoreEditHandles.None;
        if (selected == null) return;
        selected.SetDragging(false);
        Settle(selected);
    }

    /* ========================= SETTLING (nothing floats) ========================= */

    private readonly List<(EditLocalItem item, Vector3 from, Vector3 to)> settling = new();
    private float settleStart;

    // Let go: with nothing under it, it drops onto what's below (with everything stacked on it).
    // Windows, doors and things on a wall stay where they are.
    private void Settle(EditLocalItem item)
    {
        if (!settleOnRelease || item == null || item.Opening != null || editPlot == null) return;
        var mounting = PlacementCheck.GetMounting(item.Def);
        if (mounting == ItemPickupNet.Mounting.Wall) return;
        if (mounting == ItemPickupNet.Mounting.FloorOrWall &&
            PlacementCheck.HasWallBehind(item.Def, item.transform.position, item.transform.rotation, WallMask())) return;

        var stack = StackOn(item);
        float drop = DropDistance(item, stack);
        if (drop < 0.01f) return;
        FinishSettling(); // one drop at a time
        foreach (var s in stack)
            if (s != null) settling.Add((s, s.transform.position, s.transform.position + Vector3.down * drop));
        settleStart = Time.time;
    }

    // It and everything resting on it (and on those).
    private List<EditLocalItem> StackOn(EditLocalItem item)
    {
        var stack = new List<EditLocalItem> { item };
        var candidates = new List<EditLocalItem>();
        foreach (var c in localItems) if (c != null && c != item && c.Opening == null) candidates.Add(c);
        foreach (var c in addedItems) if (c != null && c != item && c.Opening == null) candidates.Add(c);
        for (int k = 0; k < stack.Count; k++)
            foreach (var c in candidates)
                if (!stack.Contains(c) && RestsOn(c, stack[k])) stack.Add(c);
        return stack;
    }

    private static readonly RaycastHit[] DropHits = new RaycastHit[64];

    // How far it falls before landing on something (not in its stack): down to the store's floor at most.
    private float DropDistance(EditLocalItem item, List<EditLocalItem> stack)
    {
        if (!TryColliderBounds(item, out var b)) return 0f;
        const float lift = 0.01f; // the cast starts a hair up, so the floor it's standing on still counts
        Vector3 half = new(b.extents.x * 0.95f, Mathf.Max(0.005f, b.extents.y - lift), b.extents.z * 0.95f);
        Vector3 center = b.center + Vector3.up * lift;
        float toFloor = Mathf.Max(0f, b.min.y - editPlot.FloorHeight);
        int n = Physics.BoxCastNonAlloc(center, half, Vector3.down, DropHits, Quaternion.identity, toFloor + 0.5f,
                                        EditMask(), QueryTriggerInteraction.Ignore);
        float best = toFloor + lift;
        for (int i = 0; i < n; i++)
        {
            var h = DropHits[i];
            if (h.distance <= 0f) continue; // already overlapping it (beside it): not what it lands on
            bool own = false;
            foreach (var s in stack) if (s != null && h.collider.transform.IsChildOf(s.transform)) { own = true; break; }
            if (!own && h.distance < best) best = h.distance;
        }
        return Mathf.Max(0f, best - lift);
    }

    // Each frame: the drop, speeding up like a fall.
    private void UpdateSettling()
    {
        if (settling.Count == 0) return;
        float t = Mathf.Clamp01((Time.time - settleStart) / settleSeconds);
        float e = t * t;
        for (int i = settling.Count - 1; i >= 0; i--)
        {
            var (item, from, to) = settling[i];
            if (item == null || item.IsDragging) { settling.RemoveAt(i); continue; }
            item.SetPose(Vector3.Lerp(from, to, e), item.transform.rotation);
        }
        if (t >= 1f) settling.Clear();
    }

    // Put anything still dropping where it lands, straight away.
    private void FinishSettling()
    {
        foreach (var (item, _, to) in settling)
            if (item != null && !item.IsDragging) item.SetPose(to, item.transform.rotation);
        settling.Clear();
    }

    private void CancelDrag()
    {
        dragHandle = StoreEditHandles.None;
        if (selected == null) return;
        selected.SetPose(dragStartPos, dragStartRot);
        selected.SetDragging(false);
    }

    /* ========================= HANDLES ========================= */

    private void DrawHandles()
    {
        if (handles == null) return;

        // A storefront section is selected: outline it.
        if (selected == null && selectedSlot >= 0 && !finishing && selectedSlot < editPlot.FrontSlotCount)
        {
            Bounds sb = editPlot.GetFrontSlotBounds(selectedSlot);
            float w = Vector3.Distance(editCam.transform.position, sb.center) * lineWidth;
            handles.HideArrows();
            handles.HideRings();
            handles.DrawBox(sb.center, sb.extents, Quaternion.identity, SlotColor, w * 0.8f);
            return;
        }

        if (selected == null || finishing) { handles.HideAll(); return; }

        Vector3 pos = selected.transform.position;
        Quaternion rot = selected.transform.rotation;
        GetHandleGeometry(out Vector3 center, out float length, out float radius);
        float width = Vector3.Distance(editCam.transform.position, center) * lineWidth;

        if (PlacementCheck.GetTestBox(selected.Def, pos, rot, out Vector3 boxCenter, out Vector3 half))
            handles.DrawBox(boxCenter, half, rot, selected.Gravity ? BoxGravityColor : BoxColor, width * 0.6f);
        else
            handles.HideBox();

        switch (tool)
        {
            case Tool.Move:
                handles.DrawArrows(center, length, editCam.transform.forward, hoverHandle, dragHandle, width);
                handles.HideRings();
                break;
            case Tool.Rotate:
                handles.DrawRings(center, radius, hoverHandle, dragHandle, width);
                handles.HideArrows();
                break;
            default:
                handles.HideArrows();
                handles.HideRings();
                break;
        }
    }

    private void GetHandleGeometry(out Vector3 center, out float arrowLength, out float ringRadius)
    {
        float size = 0.5f;
        center = selected.transform.position;
        if (PlacementCheck.GetTestBox(selected.Def, selected.transform.position, selected.transform.rotation,
                                      out Vector3 c, out Vector3 half))
        {
            center = c;
            size = Mathf.Max(half.x, Mathf.Max(half.y, half.z));
        }
        arrowLength = size + 0.6f;
        ringRadius = size * 1.15f + 0.3f;
    }

    private int PickHandle(Vector2 mouse, float radiusPixels)
    {
        if (selected == null || tool == Tool.None) return StoreEditHandles.None;

        GetHandleGeometry(out Vector3 center, out float length, out float radius);
        int best = StoreEditHandles.None;
        float bestDist = radiusPixels;

        for (int i = 0; i < 3; i++)
        {
            Vector3 axis = StoreEditHandles.Axes[i];
            float d = float.MaxValue;

            if (tool == Tool.Move)
            {
                if (ToScreen(center, out Vector2 a) && ToScreen(center + axis * length, out Vector2 b))
                    d = DistanceToSegment(mouse, a, b);
            }
            else
            {
                StoreEditHandles.FillRing(center, axis, radius, ringBuffer);
                for (int k = 0; k < ringBuffer.Length; k++)
                {
                    if (ToScreen(ringBuffer[k], out Vector2 a) &&
                        ToScreen(ringBuffer[(k + 1) % ringBuffer.Length], out Vector2 b))
                        d = Mathf.Min(d, DistanceToSegment(mouse, a, b));
                }
            }

            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    /* ========================= WINDOWS AND DOORS ========================= */

    /// <summary>A box this player can take a window or door out of: in this store, holding a piece, not in use.</summary>
    private bool IsUsablePieceBox(ShipmentPackage box)
    {
        if (box == null || !box.IsSpawned || editPlot == null || hiddenBoxes.ContainsKey(box)) return false;
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(box.ContainedItemId, out var def)) return false;
        if (!WallOpening.IsOpening(def) && !FrontWallKit.IsKit(def)) return false;
        if (box.IsReservedAgainst(MallManager.GetTeamOf(OwnerClientId))) return false;
        return editPlot.IsInsideOrNear(box.transform.position, 1f);
    }

    /// <summary>Another box in this store with the same piece in it (to keep placing), or null.</summary>
    private ShipmentPackage NextPieceBox(int itemId)
    {
        foreach (var item in ItemPickupNet.All)
            if (item != null && item.TryGetComponent<ShipmentPackage>(out var box) && box.ContainedItemId == itemId &&
                IsUsablePieceBox(box)) return box;
        return null;
    }

    // While its piece is out (being placed, or placed but not saved yet) a box is hidden on this
    // machine only; the host uses it up on save. Cancelled or taken back out: it shows again.
    private void HideBox(ShipmentPackage box)
    {
        if (box == null || hiddenBoxes.ContainsKey(box)) return;
        var list = new List<(Renderer, Collider)>();
        foreach (var r in box.GetComponentsInChildren<Renderer>()) if (r.enabled) { r.enabled = false; list.Add((r, null)); }
        foreach (var c in box.GetComponentsInChildren<Collider>()) if (c.enabled) { c.enabled = false; list.Add((null, c)); }
        hiddenBoxes[box] = list;

        // Without its colliders a box that hasn't settled yet would fall through the floor (on the host,
        // whose physics is the real one), and by save time it's no longer in the store. Hold it still.
        if (box.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic)
        {
            rb.isKinematic = true;
            heldStill[box] = rb;
        }
    }

    private void ShowBox(ShipmentPackage box)
    {
        if (box == null || !hiddenBoxes.TryGetValue(box, out var list)) return;
        foreach (var (r, c) in list)
        {
            if (r != null) r.enabled = true;
            if (c != null) c.enabled = true;
        }
        hiddenBoxes.Remove(box);
        if (heldStill.TryGetValue(box, out var rb))
        {
            heldStill.Remove(box);
            // Let it settle again (unless it was frozen in place meanwhile).
            if (rb != null && !(box.TryGetComponent<ItemPickupNet>(out var p) && p.IsFrozen)) rb.isKinematic = false;
        }
    }

    private void ShowAllBoxes()
    {
        foreach (var box in new List<ShipmentPackage>(hiddenBoxes.Keys)) ShowBox(box);
        hiddenBoxes.Clear();
        heldStill.Clear();
    }

    /// <summary>
    /// A box was clicked: its piece comes out and follows the mouse along the walls. Every click puts
    /// one in, and the next box of the same piece is ready straight away; RMB or Esc stops.
    /// </summary>
    private void StartPlacing(ShipmentPackage box)
    {
        CancelPlacing();
        if (!ItemCatalog.Instance.TryGet(box.ContainedItemId, out var def)) return;
        Deselect();
        selectedSlot = -1;
        placingBox = box;
        HideBox(box);
        // Hidden until it's over a wall it fits in.
        placing = EditLocalItem.Create(def, -1, new Vector3(0f, -10000f, 0f), Quaternion.identity);
        placing.SetPaint(box.ContainedPaint);
        placing.gameObject.SetActive(false);
        openingInfo = "Point at one of your store's walls";
    }

    private void CancelPlacing()
    {
        HideBoxDrop(null);
        if (placing != null) Destroy(placing.gameObject);
        placing = null;
        if (placingBox != null) ShowBox(placingBox); // still boxed
        placingBox = null;
    }

    /// <summary>A window or door from a box follows the mouse along walls; click to put it there.</summary>
    private void UpdatePlacing(Ray ray, Vector2 mouse)
    {
        if (UIState.TakeEscape() || rmbClicked || placingBox == null || !placingBox.IsSpawned)
        {
            StopPlacing(null);
            return;
        }

        bool valid = DragOpening(placing, ray);
        if (Input.GetMouseButtonDown(0) && boxDropArmed)
        {
            string name = placing.Def.displayName;
            StopPlacing($"{name} stays in its box.");
            return;
        }
        if (!Input.GetMouseButtonDown(0) || !valid || !placing.gameObject.activeSelf) return;

        // Put in: its box is used up on save. The next box of the same piece is ready right away.
        var item = placing;
        addedFrom[item] = placingBox;
        placing = null;
        placingBox = null;
        item.SetFaded(false);
        addedItems.Add(item);
        var next = NextPieceBox(item.Def.id);
        if (next != null)
        {
            StartPlacing(next);
            openingInfo = "Put in. Click to put in another, RMB / Esc to stop";
        }
        else StopPlacing($"{item.Def.displayName} put in.");
    }

    /// <summary>Stop placing (RMB / Esc, or no boxes left).</summary>
    private void StopPlacing(string message)
    {
        CancelPlacing();
        openingInfo = null;
        if (!string.IsNullOrEmpty(message)) ShowEditMessage(message);
    }

    /// <summary>
    /// Move a window or door to the wall spot under the mouse, if it fits there. It keeps facing the
    /// same way on the wall it's in; on a new wall it faces the camera (R turns it around).
    /// </summary>
    private bool DragOpening(EditLocalItem item, Ray ray)
    {
        var o = item.Opening;
        if (!PickWallSpot(ray, item, out var wall, out float u, out float v))
        {
            // Over the store's floor: letting go there puts it back in its box.
            if (TryBoxDropSpot(ray, item, out Vector3 floorPoint, out string whyNot))
            {
                ShowBoxDrop(item, floorPoint);
                openingInfo = "Let go here: back in its box";
                return false;
            }
            HideBoxDrop(item);
            openingInfo = whyNot ?? "Point at one of your store's walls";
            item.SetFaded(true);
            return false;
        }
        HideBoxDrop(item);

        var settings = BuiltWallSettings.Instance;
        float step = settings != null ? settings.OpeningSnap : 0.25f;
        bool free = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        if (!free && step > 0f)
        {
            u = Mathf.Round(u / step) * step;
            v = Mathf.Round(v / step) * step;
        }

        bool onThisWall = item.gameObject.activeSelf && CuttableWall.HostOf(o) == wall;
        bool flip = onThisWall
            ? Vector3.Dot(o.Current.forward, wall.Normal) < 0f
            : Vector3.Dot(editCam.transform.forward, wall.Normal) > 0f;

        bool fits = wall.TryFit(o, u, v, flip, false, out Vector3 pos, out Quaternion rot, out string reason);
        if (fits && PlacementCheck.FindOpeningBlocker(item.Def, pos, rot, EditMask(), item.transform, false, editPlot) != null)
        {
            fits = false;
            reason = "Something is in the way";
        }

        // Shown where the mouse is either way; faded where it can't go. Letting go there puts it
        // back at the last spot that worked.
        if (!item.gameObject.activeSelf) item.gameObject.SetActive(true);
        item.SetPose(pos, rot);
        item.SetFaded(!fits);
        openingInfo = fits ? null : reason;
        if (fits)
        {
            lastValidOpening = item;
            lastValidOpeningPos = pos;
            lastValidOpeningRot = rot;
        }
        return fits;
    }

    // The last spot that worked for the window or door being moved (to go back to if dropped where it can't go).
    private EditLocalItem lastValidOpening;
    private Vector3 lastValidOpeningPos;
    private Quaternion lastValidOpeningRot;

    /* ---- dropping a piece on the floor puts it back in its box ---- */

    private bool boxDropArmed;
    private Vector3 boxDropPoint;
    private GameObject boxDropGhost;
    private GameObject boxDropGhostSource;

    // The store's floor under the mouse (away from its walls), where a dragged piece would be boxed.
    private bool TryBoxDropSpot(Ray ray, EditLocalItem item, out Vector3 point) => TryBoxDropSpot(ray, item, out point, out _);

    // Why Not: why it can't be boxed there (null: it's not over the store's floor at all).
    private bool TryBoxDropSpot(Ray ray, EditLocalItem item, out Vector3 point, out string whyNot)
    {
        point = default;
        whyNot = null;
        if (editPlot == null) return false;
        if (PlacementCheck.CartBoxOf(item.Def) == null)
        {
            whyNot = $"{item.Def.displayName} has no delivery box of its own (Shipment Prefab), so it can't be boxed";
            return false;
        }
        if (!new Plane(Vector3.up, new Vector3(0f, editPlot.FloorHeight, 0f)).Raycast(ray, out float enter)) return false;
        point = ray.GetPoint(enter);
        if (!editPlot.Contains(point + Vector3.up * 0.1f)) return false;
        // On the floor's real surface (the store's area can start a little above or below it, which would sink
        // the box into the floor or float it).
        if (Physics.Raycast(new Vector3(point.x, editPlot.FloorHeight + 1f, point.z), Vector3.down, out var floorHit, 2f,
                            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) &&
            Mathf.Abs(floorHit.point.y - editPlot.FloorHeight) < 0.5f && !floorHit.collider.transform.IsChildOf(item.transform))
            point.y = floorHit.point.y;
        // Room for the box there (the items being edited count too).
        var prefab = PlacementCheck.CartBoxOf(item.Def).gameObject;
        int ground = LayerMask.NameToLayer("Ground");
        int blocking = EditMask() & ~(ground >= 0 ? 1 << ground : 0);
        Quaternion rot = Quaternion.Euler(0f, editCam.transform.eulerAngles.y, 0f);
        if (PlacementCheck.FitsPrefab(prefab, point + Vector3.up * PlacementCheck.PivotHeightAboveBase(prefab), rot,
                                      blocking, Physics.DefaultRaycastLayers, out string why)) return true;
        whyNot = $"No room for its box here: {why}";
        if (logBoxDrop) Debug.Log($"[StoreEdit] Box drop at {point}: {whyNot}", this);
        return false;
    }

    // The piece hides (its hole closes) and a see-through box stands where it would go.
    private void ShowBoxDrop(EditLocalItem item, Vector3 floorPoint)
    {
        var prefab = PlacementCheck.CartBoxOf(item.Def).gameObject;
        if (boxDropGhost == null || boxDropGhostSource != prefab)
        {
            if (boxDropGhost != null) Destroy(boxDropGhost);
            boxDropGhost = Instantiate(GhostBuilder.BuildTemplate(prefab, 0.5f));
            foreach (var c in boxDropGhost.GetComponentsInChildren<Collider>()) c.enabled = false;
            boxDropGhostSource = prefab;
        }
        boxDropGhost.SetActive(true);
        boxDropGhost.transform.SetPositionAndRotation(
            floorPoint + Vector3.up * PlacementCheck.PivotHeightAboveBase(prefab),
            Quaternion.Euler(0f, editCam.transform.eulerAngles.y, 0f));
        if (item.gameObject.activeSelf) item.gameObject.SetActive(false);
        boxDropArmed = true;
        boxDropPoint = floorPoint;
    }

    private void HideBoxDrop(EditLocalItem item)
    {
        if (boxDropGhost != null) boxDropGhost.SetActive(false);
        boxDropArmed = false;
        if (item != null && item != placing && !item.gameObject.activeSelf) item.gameObject.SetActive(true);
    }

    /// <summary>
    /// A dragged window or door let go on the floor: back in a box there (one taken out of a box this
    /// session just goes back to that box).
    /// </summary>
    private void BoxOpening(EditLocalItem item, Vector3 floorPoint)
    {
        HideBoxDrop(null);
        if (item == null) return;
        if (selected == item) Deselect();
        bool fromSession = !addedItems.Contains(item) && item.Index >= 0;
        if (addedItems.Remove(item))
        {
            // Put in this edit, from a box: the box goes where it was let go (the host moves it there).
            if (addedFrom.TryGetValue(item, out var box) && box != null && box.IsSpawned)
            {
                hiddenBoxes.Remove(box); // (it's replaced by one at the drop spot)
                heldStill.Remove(box);
                RequestMovePieceBoxRpc(clientSessionId, box.NetworkObjectId, floorPoint);
            }
            else if (box != null) ShowBox(box);
            addedFrom.Remove(item);
        }
        else if (fromSession)
        {
            RequestBoxEditItemRpc(clientSessionId, item.Index, floorPoint);
            if (item.Index < localItems.Count) localItems[item.Index] = null;
        }
        ShowEditMessage($"{item.Def.displayName} is back in its box.");
        Destroy(item.gameObject);
    }

    /// <summary>A dragged window or door let go where it can't go: back to its last good spot.</summary>
    private void SettleOpening(EditLocalItem item, Vector3 fallbackPos, Quaternion fallbackRot)
    {
        if (item == null || item.Opening == null) return;
        if (boxDropArmed)
        {
            BoxOpening(item, boxDropPoint);
            return;
        }
        if (!item.gameObject.activeSelf) item.gameObject.SetActive(true);
        if (item.Faded)
        {
            if (lastValidOpening == item) item.SetPose(lastValidOpeningPos, lastValidOpeningRot);
            else item.SetPose(fallbackPos, fallbackRot);
            openingInfo = "It can't go there";
        }
        item.SetFaded(false);
    }

    /// <summary>
    /// The spot on one of this store's walls under the mouse (u along it, v up it). From above you
    /// mostly see floor, so a wall near the mouse on the floor counts too.
    /// </summary>
    private bool PickWallSpot(Ray ray, EditLocalItem item, out CuttableWall wall, out float u, out float v)
    {
        wall = null;
        u = v = 0f;
        float best = float.MaxValue;
        foreach (var w in CuttableWall.All)
        {
            if (w == null || w.Plot != editPlot) continue;
            if (w.Raycast(ray, out float wu, out float wv, out float d) && d < best)
            {
                best = d;
                wall = w;
                u = wu;
                v = wv;
            }
        }
        if (wall != null) return true;

        if (!new Plane(Vector3.up, new Vector3(0f, editPlot.FloorHeight, 0f)).Raycast(ray, out float enter)) return false;
        Vector3 floorPoint = ray.GetPoint(enter);
        best = wallSnapDistance;
        foreach (var w in CuttableWall.All)
        {
            if (w == null || w.Plot != editPlot) continue;
            Vector3 c = w.ToWall(floorPoint);
            if (c.x < 0f || c.x > w.Length) continue;
            float d = Mathf.Abs(c.z) - w.Thickness * 0.5f;
            if (d < best)
            {
                best = d;
                wall = w;
                u = c.x;
            }
        }
        if (wall == null) return false;

        // Keep its height if it's already in this wall; otherwise hanging height.
        var host = item.gameObject.activeSelf ? CuttableWall.HostOf(item.Opening) : null;
        v = host == wall ? wall.ToWall(item.Opening.Current.center).y : wall.FloorV + wallHangHeight;
        return true;
    }

    /// <summary>R: turn a window or door to face the other side of its wall.</summary>
    private void FlipOpening(EditLocalItem item)
    {
        var o = item.Opening;
        var wall = CuttableWall.HostOf(o);
        if (wall == null) return;

        Vector3 c = wall.ToWall(o.Current.center);
        bool flip = Vector3.Dot(o.Current.forward, wall.Normal) >= 0f; // facing out of Normal now: turn it
        if (wall.TryFit(o, c.x, c.y, flip, false, out Vector3 pos, out Quaternion rot, out string reason) &&
            PlacementCheck.FindOpeningBlocker(item.Def, pos, rot, EditMask(), item.transform, false, editPlot) == null)
        {
            item.SetPose(pos, rot);
            openingInfo = null;
        }
        else openingInfo = reason ?? "Something is in the way";
    }

    /// <summary>
    /// Take items out of the store: ones placed this session are just cancelled; the rest are sold back
    /// to the host straight away (part refund), then the wall (if any) comes down.
    /// </summary>
    private void RemoveEditItems(List<EditLocalItem> items, int? wallId)
    {
        Deselect();
        var indices = new List<int>();
        int refund = 0, count = 0, boxed = 0;
        string firstName = null;
        foreach (var item in items)
        {
            if (item == null) continue;
            count++;
            firstName ??= item.Def.displayName;
            if (addedItems.Remove(item))
            {
                // Taken back out before saving: it's still in its box.
                if (addedFrom.TryGetValue(item, out var box)) ShowBox(box);
                addedFrom.Remove(item);
                boxed++;
            }
            else if (item.Index >= 0)
            {
                indices.Add(item.Index);
                // Windows and doors go back in a box; wall items are sold back.
                if (item.Opening != null) boxed++;
                else refund += StorePlot.RemovalRefund(item.Def);
                if (item.Index < localItems.Count) localItems[item.Index] = null;
            }
            Destroy(item.gameObject);
        }

        if (indices.Count > 0) RequestRemoveEditItemsRpc(clientSessionId, indices.ToArray());
        if (wallId.HasValue) RequestRemoveWallRpc(wallId.Value);

        openingInfo = null;
        string back = boxed > 0 ? $"{(boxed == 1 ? "it goes" : $"{boxed} go")} back in a box" : null;
        string money = refund > 0 ? $"${refund} back" : null;
        string what = back != null && money != null ? $"{back}, {money}" : back ?? money;
        if (what != null)
            ShowEditMessage(count == 1 && !wallId.HasValue ? $"{firstName} removed: {what}." : $"Removed {count} item{(count == 1 ? "" : "s")}: {what}.");
    }

    /// <summary>
    /// Everything in or on a built wall: windows and doors in it, and wall items (pictures, signs) hung
    /// on it. Things standing on the floor against it don't count.
    /// </summary>
    private List<EditLocalItem> ItemsOnWall(BuiltWallPiece piece)
    {
        var result = new List<EditLocalItem>();
        var cuttable = piece.GetComponent<CuttableWall>();
        float floor = editPlot.FloorHeight;
        bool IsThisWall(Collider c) => c.GetComponentInParent<BuiltWallPiece>() == piece;

        void Check(EditLocalItem item)
        {
            if (item == null || !item.gameObject.activeInHierarchy) return;
            if (item.Opening != null)
            {
                if (cuttable != null && CuttableWall.HostOf(item.Opening) == cuttable) result.Add(item);
                return;
            }
            // Hung on it (whichever way the model is built): its box touches this wall, off the floor.
            Transform t = item.transform;
            if (PlacementCheck.IsHungAgainst(item.Def, t.position, t.rotation, floor, IsThisWall)) result.Add(item);
        }

        foreach (var item in localItems) Check(item);
        foreach (var item in addedItems) Check(item);
        return result;
    }

    /// <summary>Is there a door in this store's front wall (as edited here)?</summary>
    private bool LocalStorefrontHasDoor()
    {
        bool IsFrontDoor(WallOpening o)
        {
            if (o == null || !o.IsDoor || !o.isActiveAndEnabled) return false;
            var host = CuttableWall.HostOf(o);
            return host != null && host.Plot == editPlot && host.IsStorefront;
        }

        foreach (var item in localItems) if (item != null && IsFrontDoor(item.Opening)) return true;
        foreach (var item in addedItems) if (item != null && IsFrontDoor(item.Opening)) return true;
        // Doors that weren't part of the session (the real items are gone while editing, so only these).
        foreach (var o in WallOpening.All) if (!o.IsEditCopy && IsFrontDoor(o)) return true;
        return false;
    }

    /* ========================= WALL TOOL ========================= */

    private bool wallTool;
    private bool hasWallStart;
    private Vector3 wallStart;
    private bool wallHalf;
    private string wallInfo = "";
    private GameObject wallGhost;
    private GameObject wallGhostTemplate;
    private readonly List<Material> wallGhostMats = new();
    private bool? wallGhostShownValid;
    private static readonly Collider[] WallHits = new Collider[32];
    private static readonly Color WallGhostValid = new(0.6f, 0.9f, 1f, 0.45f);
    private static readonly Color WallGhostInvalid = new(1f, 0.3f, 0.3f, 0.35f);

    private void SetWallTool(bool on)
    {
        wallTool = on;
        hasWallStart = false;
        erasing = false;
        wallInfo = "";
        if (on)
        {
            Deselect();
            selectedSlot = -1;
        }
        else
        {
            DestroyWallGhost();
            DestroyEraseGhosts();
        }
    }

    /// <summary>
    /// Click a point, then another: a wall goes between them (ends on the grid, straight or 45
    /// degrees). The next wall starts where the last one ended. Shift+click a built wall removes it.
    /// </summary>
    private void UpdateWallTool(Ray ray, Vector2 mouse)
    {
        var settings = BuiltWallSettings.Instance;
        if (settings == null || settings.WallPrefab == null)
        {
            wallInfo = "Add BuiltWallSettings (with a Wall Prefab) to the MallManager object.";
            if (UIState.TakeEscape() || rmbClicked) SetWallTool(false);
            return;
        }

        if (Input.GetKeyDown(wallHeightKey)) wallHalf = !wallHalf;
        if (Input.GetKeyDown(wallEraseKey))
        {
            eraseMode = !eraseMode;
            erasing = false;
            hasWallStart = false;
            HideEraseGhosts();
        }

        bool cancel = UIState.TakeEscape() || rmbClicked;
        if (erasing && cancel)
        {
            erasing = false; // drop the erase, stay in the tool
            HideEraseGhosts();
            wallInfo = "";
            return;
        }
        if (eraseMode && cancel)
        {
            eraseMode = false; // back to building
            HideEraseGhosts();
            wallInfo = "";
            return;
        }
        if (cancel)
        {
            if (hasWallStart) hasWallStart = false; // stop the chain
            else { SetWallTool(false); return; }
        }

        bool click = Input.GetMouseButtonDown(0);

        // Remove mode (E, or hold Shift): see UpdateErase.
        if (erasing || eraseMode || Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
        {
            DestroyWallGhost();
            UpdateErase(ray, click);
            return;
        }
        HideEraseGhosts();

        // The point under the mouse on the store's floor, snapped to the grid.
        float floorY = editPlot.FloorHeight;
        if (!new Plane(Vector3.up, new Vector3(0f, floorY, 0f)).Raycast(ray, out float enter)) return;
        Vector3 point = settings.SnapToGrid(ray.GetPoint(enter));
        point.y = floorY;

        float height = wallHalf ? Mathf.Min(settings.HalfHeight, editPlot.BuiltWallFullHeight) : editPlot.BuiltWallFullHeight;
        string heightName = wallHalf ? "half" : "full";

        if (!hasWallStart)
        {
            // A post where the wall will start. Just outside the edge is fine: the wall gets slid onto it.
            bool inside = editPlot.IsInsideOrNear(point + Vector3.up * 0.1f, settings.GridSize * 0.5f + 0.01f);
            ShowWallGhost(point, point, height, inside);
            wallInfo = inside ? $"Click to start a {heightName} wall" : "Start inside your store";
            if (click && inside)
            {
                wallStart = point;
                hasWallStart = true;
            }
            return;
        }

        Vector3 end = settings.SnapEnd(wallStart, point);
        // Ends right by the store's edge reach it (the host does the same).
        Vector3 fitA = wallStart, fitB = end;
        editPlot.FitWallToEdges(ref fitA, ref fitB);
        float length = Vector3.Distance(fitA, fitB);

        // Drawn over or into walls on the same line: they join into one wall (only new length is paid).
        bool valid = editPlot.CanBuildWall(fitA, fitB, out string reason);
        StorePlot.WallPlan plan = default;
        if (valid) valid = editPlot.PlanWall(fitA, fitB, height, out plan, out reason);
        int cost = valid ? settings.GetCost(plan.addedLength, wallHalf) : settings.GetCost(length, wallHalf);
        if (valid && !CanAffordWall(cost)) { valid = false; reason = "Not enough money"; }
        if (valid && WallHitsEditItems(settings, fitA, fitB, height, plan.joins)) { valid = false; reason = "An item is in the way"; }

        // Show the whole wall it'll make.
        if (valid) ShowWallGhost(plan.a, plan.b, height, true);
        else ShowWallGhost(fitA, fitB, height, false);
        string joins = valid && plan.joins.Count > 0
            ? $", joins {plan.joins.Count} wall{(plan.joins.Count == 1 ? "" : "s")}"
            : "";
        wallInfo = valid
            ? $"{plan.addedLength:0.0} m {heightName} wall{joins}: ${cost}   (click to build)"
            : $"{length:0.0} m: {reason}";

        if (click && valid)
        {
            RequestBuildWallRpc(wallStart, end, wallHalf);
            wallStart = end; // chain: the next wall starts here
        }
    }

    /* ---------- Removing walls ---------- */

    private bool eraseMode;       // E: the wall tool removes instead of builds
    private bool erasing;         // first spot chosen
    private bool eraseDragging;   // mouse still held since the first spot
    private Vector2 erasePressMouse;
    private Vector3 eraseStart;
    private BuiltWall eraseLine;
    private readonly List<StorePlot.WallSpan> eraseSpans = new();
    private readonly List<GameObject> eraseGhosts = new();
    private readonly List<Material> eraseGhostMats = new();
    private GameObject eraseGhostTemplate;

    /// <summary>
    /// Removing walls (E toggles it; holding Shift works too). The wall under the mouse shows red.
    /// Click a spot on a wall to start, then click a second spot along the same line: everything
    /// between them shows red and is removed, leaving the rest of each wall standing. Clicking the same
    /// spot twice removes that whole wall. Pressing and dragging works as well. Spots slide along the
    /// wall in grid steps, and pointing at the wall itself or the floor beside it both work. Windows,
    /// doors and wall items on what's removed go too. Everything is part refunded.
    /// </summary>
    private void UpdateErase(Ray ray, bool click)
    {
        var settings = BuiltWallSettings.Instance;
        Vector2 mouse = Input.mousePosition;

        if (!erasing)
        {
            eraseSpans.Clear();
            bool onWall = TryEraseSpot(ray, null, out Vector3 spot, out BuiltWall wall);
            if (onWall) eraseSpans.Add(StorePlot.WallSpan.Whole(wall));
            ShowEraseGhosts(eraseSpans);
            wallInfo = onWall
                ? "Click a spot on this wall, then a second one: what's between goes. Same spot twice: the whole wall"
                : "Point at a built wall (or the floor beside it)";
            if (click && onWall)
            {
                erasing = true;
                eraseStart = spot;
                eraseLine = wall;
                erasePressMouse = mouse;
                eraseDragging = true;
            }
            return;
        }

        if (!TryEraseSpot(ray, eraseLine, out Vector3 end, out _)) end = eraseStart;
        bool sameSpot = (end - eraseStart).sqrMagnitude < 1e-4f;
        eraseSpans.Clear();
        if (!sameSpot) editPlot.GetEraseSpans(eraseStart, end, eraseSpans);
        else if (editPlot.TryGetBuiltWallById(eraseLine.id, out var whole)) eraseSpans.Add(StorePlot.WallSpan.Whole(whole));

        var items = ItemsInSpans(eraseSpans);

        // Things hung on the wall have to come off first (windows and doors in it go with it).
        int hung = 0;
        foreach (var item in items) if (item.Opening == null) hung++;
        if (hung > 0)
        {
            ShowEraseGhosts(eraseSpans);
            wallInfo = $"{hung} thing{(hung == 1 ? " is" : "s are")} hung on this wall: take {(hung == 1 ? "it" : "them")} off first   (Esc: cancel)";
            // Same timing as removing: a second click, or letting go after a drag, ends it (removing nothing).
            bool letGo = eraseDragging && !Input.GetMouseButton(0);
            if (letGo)
            {
                eraseDragging = false;
                if ((mouse - erasePressMouse).sqrMagnitude <= 12f * 12f) return; // it was a click: wait for the second one
            }
            else if (!click || eraseDragging) return;
            erasing = false;
            HideEraseGhosts();
            ShowEditMessage("Take what's hung on that wall off first.");
            return;
        }

        int refund = 0;
        float meters = 0f;
        float full = editPlot.BuiltWallFullHeight;
        foreach (var span in eraseSpans)
        {
            meters += span.Length;
            refund += settings.GetRefund(span.Length, span.wall.height < full - 0.01f);
        }
        foreach (var item in items)
            if (!addedItems.Contains(item) && item.Opening == null) refund += StorePlot.RemovalRefund(item.Def); // pieces go back in boxes

        ShowEraseGhosts(eraseSpans);
        string what = $"{meters:0.0} m of wall" +
                      (items.Count > 0 ? $" and {items.Count} thing{(items.Count == 1 ? "" : "s")} on it" : "") + $" (${refund} back)";
        wallInfo = sameSpot
            ? $"Click here again to remove the whole wall: {what}   (Esc: cancel)"
            : $"Click to remove {what}   (Esc: cancel)";

        // Done by a second click, or by letting go after dragging.
        bool released = eraseDragging && !Input.GetMouseButton(0);
        if (released)
        {
            eraseDragging = false;
            bool dragged = (mouse - erasePressMouse).sqrMagnitude > 12f * 12f;
            if (!dragged) return; // it was a click: wait for the second one
        }
        else if (!click || eraseDragging) return;

        erasing = false;
        HideEraseGhosts();
        if (eraseSpans.Count == 0) return;
        RemoveEditItems(items, null);
        if (sameSpot) RequestRemoveWallRpc(eraseLine.id);
        else RequestEraseWallsRpc(eraseStart, end);
        ShowEditMessage($"Removed {what}.");
    }

    /// <summary>
    /// The spot on a built wall under the mouse, slid along the wall to the nearest grid step. Line:
    /// stay on this wall's line (the second spot); otherwise the wall hit by the mouse, or the closest
    /// one to where the mouse meets the floor.
    /// </summary>
    private bool TryEraseSpot(Ray ray, BuiltWall? line, out Vector3 spot, out BuiltWall wall)
    {
        spot = default;
        wall = default;
        var settings = BuiltWallSettings.Instance;
        float floorY = editPlot.FloorHeight;

        Vector3 raw;
        bool found = false;
        var piece = PieceUnderMouse(ray, out RaycastHit hit);
        if (line.HasValue)
        {
            wall = line.Value;
            found = true;
            if (piece != null && piece.WallId == wall.id) raw = hit.point;
            else if (!new Plane(Vector3.up, new Vector3(0f, floorY, 0f)).Raycast(ray, out float e)) return false;
            else raw = ray.GetPoint(e);
            // Past the wall's end onto the next wall in line: aim at that wall's face.
            if (piece != null && piece.WallId != wall.id) raw = hit.point;
        }
        else if (piece != null && editPlot.TryGetBuiltWallById(piece.WallId, out wall))
        {
            raw = hit.point;
            found = true;
        }
        else
        {
            if (!new Plane(Vector3.up, new Vector3(0f, floorY, 0f)).Raycast(ray, out float e)) return false;
            raw = ray.GetPoint(e);
            float best = settings.Thickness * 0.5f + 0.4f;
            for (int i = 0; i < editPlot.BuiltWallCount; i++)
            {
                var w = editPlot.GetBuiltWall(i);
                float d = DistanceToSegmentFlat(raw, w.a, w.b);
                if (d < best) { best = d; wall = w; found = true; }
            }
        }
        if (!found) return false;

        // Slide along the wall's line in grid steps (a diagonal's grid points are a diagonal apart).
        Vector3 dir = wall.b - wall.a;
        dir.y = 0f;
        if (dir.sqrMagnitude < 1e-6f) return false;
        dir.Normalize();
        bool diagonal = Mathf.Abs(dir.x) > 0.1f && Mathf.Abs(dir.z) > 0.1f;
        float step = settings.GridSize * (diagonal ? Mathf.Sqrt(2f) : 1f);
        // Steps count from an end that's on the grid (an end slid onto the store's edge isn't).
        Vector3 basePoint = OnGrid(settings, wall.a) ? wall.a : OnGrid(settings, wall.b) ? wall.b : wall.a;
        float baseT = Vector3.Dot(Flat(basePoint - wall.a), dir);
        float t = Vector3.Dot(Flat(raw - wall.a), dir);
        if (!line.HasValue) t = Mathf.Clamp(t, 0f, wall.Length);
        t = baseT + Mathf.Round((t - baseT) / step) * step;
        // The wall's own ends count as spots too.
        float length = wall.Length;
        float tRaw = Vector3.Dot(Flat(raw - wall.a), dir);
        if (Mathf.Abs(tRaw) < step * 0.5f) t = 0f;
        else if (Mathf.Abs(tRaw - length) < step * 0.5f) t = length;
        spot = wall.a + dir * t;
        spot.y = floorY;
        return true;
    }

    private static Vector3 Flat(Vector3 v)
    {
        v.y = 0f;
        return v;
    }

    private static bool OnGrid(BuiltWallSettings settings, Vector3 p)
    {
        Vector3 g = settings.SnapToGrid(p);
        return Mathf.Abs(g.x - p.x) < 0.005f && Mathf.Abs(g.z - p.z) < 0.005f;
    }

    private static float DistanceToSegmentFlat(Vector3 p, Vector3 a, Vector3 b)
    {
        p.y = a.y = b.y = 0f;
        Vector3 ab = b - a;
        float t = ab.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
        return Vector3.Distance(p, a + ab * t);
    }

    private BuiltWallPiece PieceUnderMouse(Ray ray) => PieceUnderMouse(ray, out _);

    private BuiltWallPiece PieceUnderMouse(Ray ray, out RaycastHit hit)
    {
        if (!Physics.Raycast(ray, out hit, 500f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return null;
        var piece = hit.collider.GetComponentInParent<BuiltWallPiece>();
        return piece != null && piece.Plot == editPlot ? piece : null;
    }


    private BuiltWallPiece FindPiece(int wallId)
    {
        foreach (var w in CuttableWall.All)
            if (w != null && w.TryGetComponent<BuiltWallPiece>(out var p) && p.Plot == editPlot && p.WallId == wallId) return p;
        return null;
    }

    /// <summary>Windows, doors and wall items on the parts of walls about to be removed.</summary>
    private List<EditLocalItem> ItemsInSpans(List<StorePlot.WallSpan> spans)
    {
        var result = new List<EditLocalItem>();
        foreach (var span in spans)
        {
            var piece = FindPiece(span.wall.id);
            if (piece == null) continue;
            Vector3 d = span.Dir;
            foreach (var item in ItemsOnWall(piece))
            {
                if (result.Contains(item)) continue;
                Vector3 c;
                float reach;
                if (item.Opening != null)
                {
                    var shape = item.Opening.Current;
                    c = shape.center;
                    reach = shape.size.x * 0.5f;
                }
                else if (PlacementCheck.GetTestBox(item.Def, item.transform.position, item.transform.rotation, out c, out Vector3 half))
                    reach = Mathf.Max(half.x, half.z);
                else continue;

                // Windows and doors need the edge margin of wall beside them too, so one left right at the
                // new end of a wall (barely held) goes as well.
                float margin = item.Opening != null && BuiltWallSettings.Instance != null ? BuiltWallSettings.Instance.OpeningEdgeMargin : 0f;
                float t = Vector3.Dot(c - span.wall.a, d); // d is flat, so height doesn't count
                if (t + reach + margin > span.from && t - reach - margin < span.to) result.Add(item);
            }
        }
        return result;
    }

    private void ShowEraseGhosts(List<StorePlot.WallSpan> spans)
    {
        var settings = BuiltWallSettings.Instance;
        if (settings == null || settings.WallPrefab == null) return;
        if (eraseGhostTemplate == null) eraseGhostTemplate = GhostBuilder.BuildTemplate(settings.WallPrefab, WallGhostInvalid.a);

        while (eraseGhosts.Count < spans.Count)
        {
            var g = Instantiate(eraseGhostTemplate);
            g.SetActive(true);
            foreach (var c in g.GetComponentsInChildren<Collider>()) c.enabled = false;
            foreach (var r in g.GetComponentsInChildren<Renderer>())
                foreach (var m in r.materials)
                {
                    GhostBuilder.SetColor(m, WallGhostInvalid);
                    eraseGhostMats.Add(m);
                }
            eraseGhosts.Add(g);
        }

        for (int i = 0; i < eraseGhosts.Count; i++)
        {
            var g = eraseGhosts[i];
            bool on = i < spans.Count;
            g.SetActive(on);
            if (!on) continue;
            var span = spans[i];
            // A touch bigger than the wall so it shows over it.
            settings.GetWallPose(span.From, span.To, span.wall.height + 0.02f, 0.01f, 0.01f,
                                 out Vector3 pos, out Quaternion rot, out Vector3 scale);
            g.transform.SetPositionAndRotation(pos - Vector3.up * 0.01f, rot);
            g.transform.localScale = new Vector3(scale.x + 0.04f, scale.y, scale.z);
        }
    }

    private void HideEraseGhosts()
    {
        foreach (var g in eraseGhosts) if (g != null) g.SetActive(false);
    }

    private void DestroyEraseGhosts()
    {
        foreach (var m in eraseGhostMats) if (m != null) Destroy(m);
        eraseGhostMats.Clear();
        foreach (var g in eraseGhosts) if (g != null) Destroy(g);
        eraseGhosts.Clear();
    }

    [Rpc(SendTo.Server)]
    private void RequestEraseWallsRpc(Vector3 a, Vector3 b, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
        var settings = BuiltWallSettings.Instance;
        var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotEditedBy(OwnerClientId) : null;
        if (settings == null || plot == null) return;

        // The client already put both spots on a wall's line in grid steps; only what's there is removed.
        a.y = b.y = plot.FloorHeight;

        plot.ServerEraseWalls(a, b, out int refund);
        var econ = EconomyManager.Instance;
        if (econ != null && refund > 0) econ.ServerAddMoney(MallManager.GetTeamOf(OwnerClientId), refund);
    }

    private bool CanAffordWall(int cost)
    {
        var econ = EconomyManager.Instance;
        return econ == null || cost <= 0 || econ.GetMoneyOf(OwnerClientId) >= cost;
    }

    // The store's items are local copies while editing, so only this machine can check them.
    /// <summary>
    /// Would a wall from a to b go through an item? Windows and doors already in a wall it joins
    /// (Joins: wall ids) don't count; they stay in the joined wall.
    /// </summary>
    private bool WallHitsEditItems(BuiltWallSettings settings, Vector3 a, Vector3 b, float height, List<int> joins = null)
    {
        settings.GetWallPose(a, b, height, out Vector3 pos, out Quaternion rot, out Vector3 scale);
        Vector3 half = Vector3.Max(scale * 0.5f - Vector3.one * 0.02f, Vector3.one * 0.001f);
        int n = Physics.OverlapBoxNonAlloc(pos, half, WallHits, rot, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            var item = WallHits[i].GetComponentInParent<EditLocalItem>();
            if (item == null) continue;
            if (joins != null && item.Opening != null)
            {
                var host = CuttableWall.HostOf(item.Opening);
                var piece = host != null ? host.GetComponent<BuiltWallPiece>() : null;
                if (piece != null && joins.Contains(piece.WallId)) continue;
            }
            return true;
        }
        return false;
    }

    /* ---------- Keeping windows and doors valid ---------- */

    private int checkedWallVersion = -1;
    private int seenWallVersion = -1;
    private float wallsChangedAt;

    /// <summary>
    /// When walls are rebuilt (built, joined, cut or removed), every window and door being edited must
    /// still sit in one of this store's walls with room around it. Any that don't are taken out and
    /// refunded rather than left floating.
    /// </summary>
    private void CheckOpeningsAfterWallChange()
    {
        // Wait until the walls have settled (one change can arrive as several: old walls out, new in).
        if (seenWallVersion != CuttableWall.Version)
        {
            seenWallVersion = CuttableWall.Version;
            wallsChangedAt = Time.time;
        }
        if (checkedWallVersion == CuttableWall.Version || Time.time - wallsChangedAt < 0.3f) return;
        checkedWallVersion = CuttableWall.Version;

        var bad = new List<EditLocalItem>();
        void Check(EditLocalItem item)
        {
            if (item == null || item.Opening == null || !item.gameObject.activeInHierarchy) return;
            var o = item.Opening;
            var host = CuttableWall.HostOf(o);
            if (host != null && host.Plot == editPlot)
            {
                var shape = o.Current;
                Vector3 c = host.ToWall(shape.center);
                var hole = new Rect(c.x - shape.size.x * 0.5f, c.y - shape.size.y * 0.5f, shape.size.x, shape.size.y);
                if (host.CanFit(hole, o, false, out _)) return;
            }
            if (!ReseatOpening(item)) bad.Add(item);
        }
        foreach (var item in localItems) Check(item);
        foreach (var item in addedItems) Check(item);
        if (bad.Count == 0) return;

        RemoveEditItems(bad, null);
        ShowEditMessage($"{bad.Count} window{(bad.Count == 1 ? "" : "s")}/door{(bad.Count == 1 ? "" : "s")} had no room in the changed walls: back in {(bad.Count == 1 ? "its box" : "their boxes")}.");
    }

    /// <summary>
    /// A window or door whose wall was swapped for one that's thicker, thinner or set further in or
    /// out: move it straight in or out onto the new wall (same spot along it, doors back on the floor),
    /// if it fits there. False if no wall of this store is right there or it doesn't fit.
    /// </summary>
    private bool ReseatOpening(EditLocalItem item)
    {
        var o = item.Opening;
        var shape = o.Current;
        CuttableWall best = null;
        Vector3 at = default;
        foreach (var w in CuttableWall.All)
        {
            if (w == null || !w.isActiveAndEnabled || w.Plot != editPlot) continue;
            if (Mathf.Abs(Vector3.Dot(shape.forward, w.Normal)) < 0.9f) continue;
            Vector3 c = w.ToWall(shape.center);
            if (Mathf.Abs(c.z) > 1f || c.x <= 0f || c.x >= w.Length || c.y <= 0f || c.y >= w.Height) continue;
            if (best == null || Mathf.Abs(c.z) < Mathf.Abs(at.z)) { best = w; at = c; }
        }
        if (best == null) return false;

        bool flip = Vector3.Dot(shape.forward, best.Normal) < 0f;
        if (!best.TryFit(o, at.x, at.y, flip, false, out Vector3 pos, out Quaternion rot, out _)) return false;
        // TryFit keeps it inside the wall; it mustn't have slid sideways to get there.
        if (Mathf.Abs(best.ToWall(o.PivotFor(best.FromWall(at.x, at.y), rot)).x - best.ToWall(pos).x) > 0.01f) return false;
        if (PlacementCheck.FindOpeningBlocker(item.Def, pos, rot, EditMask(), item.transform, false, editPlot) != null) return false;
        item.SetPose(pos, rot);
        return true;
    }

    private void ShowWallGhost(Vector3 a, Vector3 b, float height, bool valid)
    {
        var settings = BuiltWallSettings.Instance;
        if (wallGhost == null)
        {
            if (wallGhostTemplate == null) wallGhostTemplate = GhostBuilder.BuildTemplate(settings.WallPrefab, WallGhostValid.a);
            wallGhost = Instantiate(wallGhostTemplate);
            wallGhost.SetActive(true);
            foreach (var c in wallGhost.GetComponentsInChildren<Collider>()) c.enabled = false;
            wallGhostMats.Clear();
            foreach (var r in wallGhost.GetComponentsInChildren<Renderer>()) wallGhostMats.AddRange(r.materials);
            wallGhostShownValid = null;
        }

        settings.GetWallPose(a, b, height, out Vector3 pos, out Quaternion rot, out Vector3 scale);
        wallGhost.transform.SetPositionAndRotation(pos, rot);
        wallGhost.transform.localScale = scale;

        if (wallGhostShownValid == valid) return;
        wallGhostShownValid = valid;
        foreach (var m in wallGhostMats) if (m != null) GhostBuilder.SetColor(m, valid ? WallGhostValid : WallGhostInvalid);
    }

    private void DestroyWallGhost()
    {
        foreach (var m in wallGhostMats) if (m != null) Destroy(m);
        wallGhostMats.Clear();
        if (wallGhost != null) Destroy(wallGhost);
        wallGhost = null;
    }

    [Rpc(SendTo.Server)]
    private void RequestBuildWallRpc(Vector3 a, Vector3 b, bool half, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
        var settings = BuiltWallSettings.Instance;
        var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotEditedBy(OwnerClientId) : null;
        if (settings == null || plot == null) return;

        // Same snapping the client used, so the wall can't be bent off the grid.
        a = settings.SnapToGrid(a);
        a.y = plot.FloorHeight;
        b = settings.SnapEnd(a, b);
        b.y = plot.FloorHeight;
        plot.FitWallToEdges(ref a, ref b);
        if (!plot.CanBuildWall(a, b, out _)) return;

        float height = half ? Mathf.Min(settings.HalfHeight, plot.BuiltWallFullHeight) : plot.BuiltWallFullHeight;
        if (!plot.PlanWall(a, b, height, out var plan, out _)) return;
        int cost = settings.GetCost(plan.addedLength, half);
        var econ = EconomyManager.Instance;
        if (econ != null && !econ.ServerTrySpend(MallManager.GetTeamOf(OwnerClientId), cost)) return;

        plot.ServerBuildPlannedWall(plan, height);
    }

    [Rpc(SendTo.Server)]
    private void RequestRemoveWallRpc(int wallId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
        var settings = BuiltWallSettings.Instance;
        var plot = MallManager.Instance != null ? MallManager.Instance.GetPlotEditedBy(OwnerClientId) : null;
        if (settings == null || plot == null || !plot.ServerRemoveWall(wallId, out var wall)) return;
        plot.ServerReturnWallKits(wall); // its wall kits go back in boxes

        bool half = wall.height < plot.BuiltWallFullHeight - 0.01f;
        var econ = EconomyManager.Instance;
        if (econ != null) econ.ServerAddMoney(MallManager.GetTeamOf(OwnerClientId), settings.GetRefund(wall.Length, half));
    }

    /* ========================= HUD ========================= */

    private string refusalMessage;
    private float refusalUntil;

    /// <summary>The host said no to edit mode; show why for a few seconds.</summary>
    [Rpc(SendTo.Owner)]
    private void EditRefusedRpc(string reason)
    {
        LogStart($"the host said no: {reason}");
        finishing = false; // e.g. a save the host turned down: keep editing
        ShowEditMessage(reason);
    }

    private void ShowEditMessage(string message)
    {
        refusalMessage = message;
        refusalUntil = Time.time + 4f;
        if (StoreEditHud.Instance != null) StoreEditHud.Instance.ShowMessage(message);
    }

    /* ========================= HUD ========================= */

    private string hudTitle, hudStatus, hudControls, hudInfo;

    // Keys in bold (TMP rich text); the built-in HUD strips the tags.
    private static string K(KeyCode key) => $"<b>{KeyName(key)}</b>";
    private static string K(string key) => $"<b>{key}</b>";

    private static string KeyName(KeyCode key) => key switch
    {
        KeyCode.Alpha0 => "0", KeyCode.Alpha1 => "1", KeyCode.Alpha2 => "2", KeyCode.Alpha3 => "3",
        KeyCode.Alpha4 => "4", KeyCode.Alpha5 => "5", KeyCode.Alpha6 => "6", KeyCode.Alpha7 => "7",
        KeyCode.Alpha8 => "8", KeyCode.Alpha9 => "9", KeyCode.Escape => "Esc",
        _ => key.ToString(),
    };

    /// <summary>What the HUD says right now: the mode, its state, the keys for it, and live feedback.</summary>
    private const string ControlsHiddenPref = "MallSim.EditControlsHidden";

    /// <summary>Is the key list hidden (only a small "show controls" hint)? Remembered on this computer.</summary>
    public bool ControlsHidden
    {
        get => PlayerPrefs.GetInt(ControlsHiddenPref, 0) == 1;
        set => PlayerPrefs.SetInt(ControlsHiddenPref, value ? 1 : 0);
    }

    private void BuildHud()
    {
        BuildHudTexts();
        string key = K(controlsKey);
        bool keyTaken = wallTool && controlsKey == wallHeightKey; // in the wall tool that key switches the height
        if (ControlsHidden)
            hudControls = keyTaken
                ? $"<size=60%>Controls hidden ({key} outside the wall tool to show them)</size>"
                : $"<size=60%>{key}: show controls</size>";
        else if (!keyTaken)
            hudControls += $"\n<size=70%>{key}: hide controls</size>";
    }

    private void BuildHudTexts()
    {
        if (wallTool)
        {
            hudTitle = eraseMode ? "WALL TOOL - REMOVING" : "WALL TOOL";
            hudStatus = $"Height: {(wallHalf ? "half" : "full")}";
            hudControls = eraseMode
                ? $"{K("Click")} a spot on a wall, then a second: remove what's between\n" +
                  $"Same spot twice: the whole wall   {K("Drag")}: works too\n" +
                  $"{K(wallEraseKey)} / {K("Esc")}: back to building   {K(wallToolKey)}: back to items"
                : $"{K("Click")}: start, {K("click")} again: build (keeps going from the end)\n" +
                  $"{K("RMB")} / {K("Esc")}: stop the chain (again: leave the tool)\n" +
                  $"{K(wallHeightKey)}: full / half height   {K(wallEraseKey)} (or hold {K("Shift")}): remove walls\n" +
                  $"{K(wallToolKey)}: back to items";
            hudInfo = wallInfo;
            return;
        }

        hudTitle = finishing ? "STORE EDIT MODE - saving..." : "STORE EDIT MODE";

        if (kitBox != null)
        {
            hudStatus = "Putting up a front wall kit";
            hudControls = $"{K("Click")} a section of your storefront   {K("RMB")} / {K("Esc")}: cancel";
            hudInfo = kitInfo;
            return;
        }

        if (placing != null)
        {
            hudStatus = $"Placing: {placing.Def.displayName}";
            hudControls = $"{K("Click")} a wall to place one (keeps placing)   {K("Ctrl")}: no snap\n" +
                          $"{K("RMB")} / {K("Esc")}: stop placing (back to the list)";
            hudInfo = openingInfo;
            return;
        }

        string itemName = selected == null ? "nothing (click an item)" : selected.Def.displayName;
        if (selected != null && selected.Opening != null)
        {
            hudStatus = $"Selected: {itemName}";
            hudControls = $"{K("Drag")} along a wall to move   {K("Ctrl")}: no snap\n" +
                          $"{K(rotateKey)}: turn around   {K(removeKey)}: remove (part refund)   {K("Esc")}: deselect";
            hudInfo = openingInfo;
            return;
        }

        string toolName = selected == null ? "-" : tool == Tool.None ? "none" : tool.ToString();
        hudStatus = $"Selected: {itemName}   Tool: {toolName}";
        hudControls = $"{K("Drag")} item: slide   {K("X")}: move > rotate > hide   {K(rotateKey)}: rotate (on a wall: turn around)\n" +
                      $"{K("Ctrl")}: no snap   {K("RMB")} drag: camera   {K("RMB")} click / {K("Esc")}: deselect\n" +
                      $"{K("Click")} a box: put in its window, door or front wall   {K(wallToolKey)}: build walls   {K(toggleKey)}: save & exit\n" +
                      $"{K(EditAppealView.ToggleKey)}: appeal view";
        hudInfo = openingInfo;
    }

    private void LateUpdate()
    {
        if (!IsOwner) return;
        CarryRiders();
        if (finishing) FinishSettling(); else UpdateSettling();
        var hud = StoreEditHud.Instance;
        if (hud == null) return;
        bool show = IsEditing;
        hud.SetVisible(show);
        if (!show) return;
        BuildHud();
        hud.SetTexts(hudTitle, hudStatus, hudControls, hudInfo);
    }

    private static string StripTags(string s) =>
        string.IsNullOrEmpty(s) ? "" : System.Text.RegularExpressions.Regex.Replace(s, "<.*?>", "");

    /// <summary>Built-in HUD, only when there's no StoreEditHud in the scene (and Show Hud is on).</summary>
    private void DrawBuiltInHud()
    {
        bool canvasHud = StoreEditHud.Instance != null;
        if (!canvasHud && IsOwner && Time.time < refusalUntil && !string.IsNullOrEmpty(refusalMessage))
        {
            var r = new Rect(Screen.width * 0.5f - 260f, Screen.height * 0.35f, 520f, 30f);
            GUI.Box(r, refusalMessage);
        }

        if (!IsOwner || !IsEditing) return;

        if (!canvasHud && showHud)
        {
            BuildHud();
            var lines = new List<string> { hudTitle, hudStatus };
            lines.AddRange(StripTags(hudControls).Split('\n'));
            if (!string.IsNullOrEmpty(hudInfo)) lines.Add(hudInfo);
            GUI.Box(new Rect(10, 10, 470, 16 + lines.Count * 20), GUIContent.none);
            for (int i = 0; i < lines.Count; i++)
                GUI.Label(new Rect(20, 16 + i * 20, 450, 20), lines[i]);
        }
    }

    /* ========================= HELPERS ========================= */

    private int WallMask() => interact != null ? interact.EffectiveWallMask : PlacementCheck.DefaultWallMask;

    /// <summary>Layers that stop an item: the placement blocking layers plus the floor.</summary>
    private int EditMask()
    {
        int mask = interact != null ? interact.PlacementBlockingMask.value : Physics.DefaultRaycastLayers;
        int ground = LayerMask.NameToLayer("Ground");
        if (ground >= 0) mask |= 1 << ground;
        return mask;
    }

    private bool ToScreen(Vector3 world, out Vector2 screen)
    {
        Vector3 s = editCam.WorldToScreenPoint(world);
        screen = s;
        return s.z > 0f;
    }

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.sqrMagnitude;
        float t = len2 > 1e-6f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2) : 0f;
        return Vector2.Distance(p, a + ab * t);
    }

    /// <summary>
    /// Where along the line (origin + axis * t) the mouse ray passes closest.
    /// NaN when the ray runs nearly parallel to the axis.
    /// </summary>
    private static float AxisParam(Ray ray, Vector3 origin, Vector3 axis)
    {
        Vector3 w0 = origin - ray.origin;
        float b = Vector3.Dot(axis, ray.direction);
        float d = Vector3.Dot(axis, w0);
        float e = Vector3.Dot(ray.direction, w0);
        float denom = 1f - b * b;
        if (denom < 1e-4f) return float.NaN;
        return (b * e - d) / denom;
    }

    /* ========================= NETWORK ========================= */

    /// <summary>
    /// Host: put up a front wall kit (from a box in the store) on one storefront section of the store
    /// this player is editing. The box is used up; the type it replaces goes back in a box nearby.
    /// </summary>
    [Rpc(SendTo.Server)]
    private void RequestApplyFrontKitRpc(int slot, ulong boxId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return;
        var plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || !plot.TryGetBoxInStore(boxId, out var box)) return;
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(box.ContainedItemId, out var def) ||
            !FrontWallKit.TryGetModule(def, out var module)) return;

        int old = plot.GetFrontModuleId(slot);
        if (old == module.ModuleId || !plot.ServerTrySetFrontModule(slot, module.ModuleId)) return;
        box.NetworkObject.Despawn(true);

        // The old type goes back in a box (if there's a kit for it), near that section.
        if (FrontWallKit.TryFindKitItem(old, out var oldKit))
            plot.ServerQueueBoxOnSave(oldKit.id, 0, plot.GetFrontSlotBounds(slot).center);
    }

    /// <summary>Host: put up a wall kit (from a box in the store) on one of the store's own walls.</summary>
    [Rpc(SendTo.Server)]
    private void RequestApplyPanelKitRpc(int index, ulong boxId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return;
        var plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || !plot.TryGetBoxInStore(boxId, out var box) || !plot.TryGetWallPanel(index, out var panel)) return;
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(box.ContainedItemId, out var def) ||
            !FrontWallKit.TryGetModule(def, out var module) || !module.OnStoreWalls) return;
        int old = plot.GetWallPanelKit(index);
        if (!plot.ServerTrySetWallPanelKit(index, module.ModuleId)) return;
        box.NetworkObject.Despawn(true);
        if (old != 0 && FrontWallKit.TryFindKitItem(old, out var oldKit))
            plot.ServerQueueBoxOnSave(oldKit.id, 0, panel.transform.position + panel.transform.forward * 0.6f);
    }

    /// <summary>Host: put up a wall kit (from a box in the store) on a wall built in the store, both sides.</summary>
    [Rpc(SendTo.Server)]
    private void RequestApplyBuiltWallKitRpc(int wallId, ulong boxId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return;
        var plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || !plot.TryGetBoxInStore(boxId, out var box) || !plot.TryGetBuiltWallById(wallId, out var wall)) return;
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(box.ContainedItemId, out var def) ||
            !FrontWallKit.TryGetModule(def, out var module) || !module.OnStoreWalls) return;
        if (!plot.ServerTrySetBuiltWallKit(wallId, module.ModuleId)) return;
        box.NetworkObject.Despawn(true);
        // What was up before goes back in a box (a side already this kit stays put).
        var gone = wall;
        if (gone.kitRight == module.ModuleId) gone.kitRight = 0;
        if (gone.kitLeft == module.ModuleId) gone.kitLeft = 0;
        plot.ServerReturnWallKits(gone);
    }

    /// <summary>Host: take the wall kit down off a built wall; it goes back in a box nearby.</summary>
    [Rpc(SendTo.Server)]
    private void RequestRemoveBuiltWallKitRpc(int wallId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return;
        var plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || !plot.TryGetBuiltWallById(wallId, out var wall)) return;
        if (wall.kitRight == 0 && wall.kitLeft == 0 || !plot.ServerTrySetBuiltWallKit(wallId, 0)) return;
        plot.ServerReturnWallKits(wall);
    }

    /// <summary>Host: take a wall kit down off one of the store's walls; it goes back in a box nearby.</summary>
    [Rpc(SendTo.Server)]
    private void RequestRemovePanelKitRpc(int index, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return;
        var plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || !plot.TryGetWallPanel(index, out var panel)) return;
        int old = plot.GetWallPanelKit(index);
        if (old == 0 || !plot.ServerTrySetWallPanelKit(index, 0)) return;
        if (FrontWallKit.TryFindKitItem(old, out var oldKit))
            plot.ServerQueueBoxOnSave(oldKit.id, 0, panel.transform.position + panel.transform.forward * 0.6f);
    }

    [Rpc(SendTo.Server)]
    private void RequestStartEditRpc(RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId)
        {
            LogStart($"host: ignored, sent by client {rpcParams.Receive.SenderClientId} for someone else's controller.");
            return;
        }
        LogStart("host: got the request.");
        ServerBeginEdit();
    }

    /// <summary>
    /// Host: start this player's edit mode in the store they stand in, and send them its items (also
    /// called by MallManager once a store has been cleared of other players).
    /// </summary>
    public void ServerBeginEdit()
    {
        if (!IsServer) return;
        var mall = MallManager.Instance;
        if (mall == null) { LogStart("host: no MallManager."); return; }
        if (!mall.ServerTryStartEdit(OwnerClientId, transform.position, out string reason))
        {
            LogStart($"host: refused at {transform.position}: {(string.IsNullOrEmpty(reason) ? "(no reason given)" : reason)}");
            if (!string.IsNullOrEmpty(reason)) EditRefusedRpc(reason);
            return;
        }

        var plot = mall.GetPlotEditedBy(OwnerClientId);
        if (plot == null) { LogStart("host: started, but no store shows this player as its editor."); return; }
        LogStart($"host: editing '{plot.DisplayName}', sending {plot.ServerEditSession.Count} items.");

        // Hand the editor the list of the store's items (and which real objects they are), a chunk at a time.
        var session = plot.ServerEditSession;
        int sessionId = plot.ServerEditSessionId;
        if (session.Count == 0)
        {
            ReceiveEditItemsRpc(sessionId, 0, new int[0], new Vector3[0], new Quaternion[0], new uint[0], new ulong[0]);
            return;
        }

        for (int start = 0; start < session.Count; start += ChunkSize)
        {
            int n = Mathf.Min(ChunkSize, session.Count - start);
            var ids = new int[n];
            var positions = new Vector3[n];
            var rotations = new Quaternion[n];
            var paints = new uint[n];
            var netIds = new ulong[n];
            for (int k = 0; k < n; k++)
            {
                var entry = session[start + k];
                ids[k] = entry.itemId;
                positions[k] = entry.position;
                rotations[k] = entry.rotation;
                paints[k] = entry.paint;
                netIds[k] = entry.live != null ? entry.live.NetworkObjectId : ulong.MaxValue;
            }
            ReceiveEditItemsRpc(sessionId, start, ids, positions, rotations, paints, netIds);
        }

        // Then what's on each shelf, so its stock shows (and moves with it) while editing.
        for (int i = 0; i < session.Count; i++)
        {
            var stock = session[i].stock;
            if (stock == null) continue;
            bool any = false;
            foreach (var z in stock) any |= z.count > 0;
            if (any) ReceiveEditStockRpc(sessionId, i, stock); // (each zone, and its part of the shelf if it's split)
        }
    }

    /// <summary>Editor: show the stock on one shelf's local copy (sent after its item).</summary>
    [Rpc(SendTo.Owner)]
    private void ReceiveEditStockRpc(int sessionId, int index, StockContainer.ZoneStock[] stock)
    {
        if (sessionId != clientSessionId || index < 0 || index >= localItems.Count || localItems[index] == null) return;
        localItems[index].ShowStock(stock);
    }

    /// <summary>Editor: build local copies of the store's items (and hide the real ones on this screen).</summary>
    [Rpc(SendTo.Owner)]
    private void ReceiveEditItemsRpc(int sessionId, int start, int[] itemIds, Vector3[] positions, Quaternion[] rotations,
                                     uint[] paints, ulong[] netIds)
    {
        if (sessionId != clientSessionId)
        {
            ClearLocalItems();
            ShowLive();
            clientSessionId = sessionId;
        }

        var catalog = ItemCatalog.Instance;
        for (int k = 0; k < itemIds.Length; k++)
        {
            int index = start + k;
            while (localItems.Count <= index) localItems.Add(null);
            if (localItems[index] != null) continue; // duplicate message
            if (netIds != null && k < netIds.Length && netIds[k] != ulong.MaxValue) editIndexOfLive[netIds[k]] = index;

            if (catalog == null || !catalog.TryGet(itemIds[k], out var def) || def.worldNetworkPrefab == null)
            {
                Debug.LogWarning($"[StoreEdit] No catalog entry for item id {itemIds[k]}; it will stay where it was.");
                continue;
            }
            localItems[index] = EditLocalItem.Create(def, index, positions[k], rotations[k]);
            createdCopies.Add(index);
            if (paints != null && k < paints.Length && paints[k] != 0) localItems[index].SetPaint(paints[k]); // shown as it is
            // A mannequin's copy shows its clothes and pose (copied from the real one, before it's hidden).
            if (netIds != null && k < netIds.Length && def.worldNetworkPrefab.GetComponentInChildren<Mannequin>(true) != null &&
                NetworkManager.Singleton != null && NetworkManager.Singleton.SpawnManager.SpawnedObjects.TryGetValue(netIds[k], out var liveObj))
                localItems[index].CopyLookFrom(liveObj.gameObject);
            if (netIds != null && k < netIds.Length) HideLive(netIds[k]);
        }
    }

    /* ========================= THE REAL ITEMS WHILE EDITING ========================= */

    // The store's real items stay in the world during edit mode; on the editor's screen they're hidden
    // and out of the way (no renderers, colliders or wall holes) while their copies are edited. Nothing
    // here is networked: everyone else still sees them.
    private readonly List<NetworkObject> hiddenLive = new();
    private readonly List<Renderer> hiddenRenderers = new();
    private readonly List<Collider> hiddenColliders = new();
    private readonly List<WallOpening> hiddenOpenings = new();

    private void HideLive(ulong netId)
    {
        var spawn = NetworkManager != null ? NetworkManager.SpawnManager : null;
        if (spawn == null || !spawn.SpawnedObjects.TryGetValue(netId, out var no) || no == null) return;
        hiddenLive.Add(no);
        foreach (var r in no.GetComponentsInChildren<Renderer>())
            if (r.enabled) { r.enabled = false; hiddenRenderers.Add(r); }
        foreach (var c in no.GetComponentsInChildren<Collider>())
            if (c.enabled) { c.enabled = false; hiddenColliders.Add(c); }
        foreach (var o in no.GetComponentsInChildren<WallOpening>())
            if (o.enabled) { o.enabled = false; hiddenOpenings.Add(o); }
        if (no.TryGetComponent<StockContainer>(out var container)) container.SetLocalVisualsShown(false);
    }

    // Leaving edit mode: show what's still there (what the host replaced or removed is already gone).
    private void ShowLive()
    {
        foreach (var r in hiddenRenderers) if (r != null) r.enabled = true;
        foreach (var c in hiddenColliders) if (c != null) c.enabled = true;
        foreach (var o in hiddenOpenings) if (o != null) o.enabled = true;
        foreach (var no in hiddenLive)
            if (no != null && no.TryGetComponent<StockContainer>(out var container)) container.SetLocalVisualsShown(true);
        hiddenLive.Clear();
        hiddenRenderers.Clear();
        hiddenColliders.Clear();
        hiddenOpenings.Clear();
    }

    /// <summary>Host: collect a chunk of the editor's final positions.</summary>
    [Rpc(SendTo.Server)]
    private void SubmitEditPosesRpc(int sessionId, int start, Vector3[] positions, Quaternion[] rotations,
                                    RpcParams rpcParams = default)
    {
        if (!ServerTryGetSession(rpcParams, sessionId, out var plot)) return;

        int n = Mathf.Min(positions.Length, rotations.Length);
        for (int k = 0; k < n; k++)
        {
            int index = start + k;
            if (index < 0 || index >= pendingPositions.Length) continue;
            if (index < plot.ServerEditSession.Count && IsBusyCounter(plot.ServerEditSession[index].live)) continue; // stays put
            pendingPositions[index] = positions[k];
            pendingRotations[index] = rotations[k];
        }
    }

    /// <summary>Host: the windows and doors the editor took out and bought (sent just before finishing).</summary>
    [Rpc(SendTo.Server)]
    private void SubmitEditChangesRpc(int sessionId, int[] newIds, Vector3[] newPositions,
                                      Quaternion[] newRotations, uint[] newPaints, ulong[] newBoxes,
                                      RpcParams rpcParams = default)
    {
        if (!ServerTryGetSession(rpcParams, sessionId, out _)) return;

        pendingAdded.Clear();
        if (newIds == null || newPositions == null || newRotations == null || newBoxes == null) return;
        int n = Mathf.Min(MaxNewPerSave, Mathf.Min(newIds.Length, Mathf.Min(newPositions.Length, newRotations.Length)));
        for (int k = 0; k < n; k++)
            pendingAdded.Add(new StorePlot.NewEditItem
            {
                itemId = newIds[k], position = newPositions[k], rotation = newRotations[k],
                paint = newPaints != null && k < newPaints.Length ? newPaints[k] : 0u,
                boxId = k < newBoxes.Length ? newBoxes[k] : ulong.MaxValue,
            });
    }

    private const int MaxNewPerSave = 64;

    /// <summary>Host: a window or door the editor dropped on the floor goes back in its box there.</summary>
    [Rpc(SendTo.Server)]
    private void RequestBoxEditItemRpc(int sessionId, int index, Vector3 at, RpcParams rpcParams = default)
    {
        if (!ServerTryGetSession(rpcParams, sessionId, out var plot)) return;
        var session = plot.ServerEditSession;
        if (index < 0 || index >= session.Count || ItemCatalog.Instance == null ||
            !ItemCatalog.Instance.TryGet(session[index].itemId, out var def) || !WallOpening.IsOpening(def)) return;
        plot.ServerRemoveEditItem(index, MallManager.GetTeamOf(OwnerClientId), out _, at);
    }

    /// <summary>
    /// Host: a window or door put in this edit from a box was dragged back onto the floor: its box goes there
    /// (a new box at that spot, holding the same, still held for whoever it was held for).
    /// </summary>
    [Rpc(SendTo.Server)]
    private void RequestMovePieceBoxRpc(int sessionId, ulong boxId, Vector3 at, RpcParams rpcParams = default)
    {
        if (!ServerTryGetSession(rpcParams, sessionId, out var plot)) return;
        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out var no) ||
            !no.TryGetComponent<ShipmentPackage>(out var box)) return;
        if (!plot.IsInsideOrNear(no.transform.position, 1f) || !plot.IsInsideOrNear(at, 0.5f)) return;
        int itemId = box.ContainedItemId;
        uint paint = box.ContainedPaint;
        bool held = box.TryGetReservation(out ulong team, out double left);
        no.Despawn(true);
        var moved = plot.ServerSpawnBoxNear(itemId, paint, at, exact: true);
        if (held && moved != null && moved.TryGetComponent<ShipmentPackage>(out var again)) again.ServerReserve(team, (float)left);
    }

    /// <summary>Host: sell back windows, doors and wall items the editor took out (by their place in the session).</summary>
    [Rpc(SendTo.Server)]
    private void RequestRemoveEditItemsRpc(int sessionId, int[] indices, RpcParams rpcParams = default)
    {
        if (indices == null || !ServerTryGetSession(rpcParams, sessionId, out var plot)) return;
        ulong team = MallManager.GetTeamOf(OwnerClientId);
        foreach (int i in indices)
        {
            if (i >= 0 && i < plot.ServerEditSession.Count && IsBusyCounter(plot.ServerEditSession[i].live)) continue;
            plot.ServerRemoveEditItem(i, team, out _);
        }
    }

    /// <summary>Host: after this save, will the store still have a door in its front wall?</summary>
    private bool ServerStorefrontHasDoor(StorePlot plot)
    {
        var catalog = ItemCatalog.Instance;
        if (catalog == null) return true;

        var session = plot.ServerEditSession;
        for (int i = 0; i < session.Count; i++)
        {
            if (session[i].removed || !catalog.TryGet(session[i].itemId, out var def)) continue;
            Vector3 pos = session[i].position;
            Quaternion rot = session[i].rotation;
            if (pendingPositions != null && i < pendingPositions.Length && float.IsFinite(pendingPositions[i].x))
            {
                pos = pendingPositions[i];
                rot = pendingRotations[i];
            }
            if (plot.IsStorefrontDoor(def, pos, rot)) return true;
        }
        foreach (var n in pendingAdded)
            if (catalog.TryGet(n.itemId, out var def) && plot.IsStorefrontDoor(def, n.position, n.rotation)) return true;
        foreach (var o in WallOpening.All)
        {
            if (o == null || o.IsEditCopy || !o.IsDoor) continue;
            if (plot.ServerIsInEditSession(o.gameObject)) continue; // counted above, where the editor put it
            var host = CuttableWall.HostOf(o);
            if (host != null && host.Plot == plot && host.IsStorefront) return true;
        }
        return false;
    }

    /// <summary>Host: save the edit (moved items go to the editor's position where it's valid).</summary>
    [Rpc(SendTo.Server)]
    private void FinishEditRpc(int sessionId, RpcParams rpcParams = default)
    {
        if (!ServerTryGetSession(rpcParams, sessionId, out var plot)) return;

        if (plot.HasStorefrontWalls && !ServerStorefrontHasDoor(plot))
        {
            EditRefusedRpc("Your storefront needs at least one door.");
            return;
        }

        int mask = EditMask();
        plot.ServerEndEdit(pendingPositions, pendingRotations, (def, pos, rot) =>
        {
            // Windows and doors sit inside a wall, so walls they can be cut into don't count.
            var blocker = WallOpening.IsOpening(def)
                ? PlacementCheck.FindOpeningBlocker(def, pos, rot, mask, null, true, plot)
                : PlacementCheck.FindBlockerIgnoringEditCopies(def, pos, rot, mask);
            if (blocker != null && logEditSave)
                Debug.LogWarning($"[StoreEdit] '{def.displayName}' can't stay where it was moved: it overlaps " +
                                 $"'{blocker.name}' (root '{blocker.transform.root.name}', layer " +
                                 $"'{LayerMask.LayerToName(blocker.gameObject.layer)}'). It goes back to where it was.", blocker);
            return blocker == null;
        }, logEditSave, pendingAdded, MallManager.GetTeamOf(OwnerClientId));

        pendingPositions = null;
        pendingRotations = null;
        pendingSessionId = -1;
        pendingAdded.Clear();
    }

    /// <summary>
    /// Host: is this message from the player who owns this controller, for the session they're
    /// editing right now? Sets up the position buffer (pre-filled with "keep where it was").
    /// </summary>
    private bool ServerTryGetSession(RpcParams rpcParams, int sessionId, out StorePlot plot)
    {
        plot = null;
        if (rpcParams.Receive.SenderClientId != OwnerClientId || MallManager.Instance == null) return false;

        plot = MallManager.Instance.GetPlotEditedBy(OwnerClientId);
        if (plot == null || plot.ServerEditSessionId != sessionId) return false;

        if (pendingSessionId != sessionId || pendingPositions == null)
        {
            int count = plot.ServerEditSession.Count;
            pendingPositions = new Vector3[count];
            pendingRotations = new Quaternion[count];
            for (int i = 0; i < count; i++)
            {
                pendingPositions[i] = Vector3.positiveInfinity;
                pendingRotations[i] = Quaternion.identity;
            }
            pendingSessionId = sessionId;
            pendingAdded.Clear();
        }
        return true;
    }
}
