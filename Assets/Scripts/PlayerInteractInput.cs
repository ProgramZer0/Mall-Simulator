using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

public class PlayerInteractInput : NetworkBehaviour
{
    [SerializeField] private float interactRange = 3f;
    [SerializeField] private LayerMask interactMask;
    [SerializeField] private LayerMask pickupMask;
    [SerializeField] private LayerMask placementMask;
    [SerializeField] private LayerMask placementBlockingMask;
    [Tooltip("Layers wall items (pictures, signs) can hang on, e.g. your walls layer. Built walls should use it too. " +
             "Nothing ticked = the walls layer.")]
    [SerializeField] private LayerMask wallMask;

    private Camera cam;
    private PlayerInventoryNet inventory;
    private StoreEditController storeEdit;

    /// <summary>Layers placed items may not overlap. Shared with store edit mode.</summary>
    public LayerMask PlacementBlockingMask => placementBlockingMask;
    /// <summary>Layers items can be picked up from. Edit mode clicks items on these.</summary>
    public LayerMask PickupMask => pickupMask;
    /// <summary>Surfaces items are placed on (floors, shelves, walls). Edit mode hangs wall items on these.</summary>
    public LayerMask PlacementMask => placementMask;
    /// <summary>Layers ticked in Wall Mask (see EffectiveWallMask for what is used when none are).</summary>
    public LayerMask WallMask => wallMask;

    [Header("Rotation")]
    [Tooltip("Degrees per second while holding < or > in preview.")]
    [SerializeField] private float fineRotateSpeed = 45f;

    private float placeRotationY;
    private GameObject ghostPreview;
    private bool previewActive;

    // After a place request, keep the hand item hidden until the server answers.
    // If the server rejects the place (HeldItemId never changes), it reappears after this.
    [SerializeField] private float placeResponseTimeout = 0.5f;
    private float placePendingUntil = -1f;
    private float stockQuietUntil = -1f; // no shelf highlights/prompts until then (just put something down)

    [Header("Ghost Settings")]
    [Tooltip("How strongly an invalid placement is washed toward Invalid Color. 0 = no tint at all.")]
    [Range(0f, 1f)]
    [SerializeField] private float invalidTintStrength = 0.35f;
    [SerializeField] private Color invalidColor = new(1f, 0.25f, 0.25f, 1f);
    [Tooltip("Opacity of the preview when the item can be placed there.")]
    [Range(0.02f, 1f)]
    [SerializeField] private float validAlpha = 0.45f;
    [Tooltip("Opacity when the spot is blocked. Keep it below Valid Alpha so blocked ghosts look fainter.")]
    [Range(0.02f, 1f)]
    [SerializeField] private float invalidAlpha = 0.2f;

    /// <summary>Preview opacity when placeable. Safe to set at runtime (e.g. from a settings slider).</summary>
    public float ValidGhostAlpha
    {
        get => validAlpha;
        set { validAlpha = Mathf.Clamp(value, 0.02f, 1f); ghostShownValid = null; }
    }

    /// <summary>Preview opacity when blocked. Safe to set at runtime.</summary>
    public float InvalidGhostAlpha
    {
        get => invalidAlpha;
        set { invalidAlpha = Mathf.Clamp(value, 0.02f, 1f); ghostShownValid = null; }
    }

    // Lets Inspector tweaks during Play mode show up on the current ghost immediately.
    private void OnValidate() => ghostShownValid = null;

    [Header("Debug")]
    [Tooltip("Draw the fit-test box and log what it overlaps (once a second) while previewing.")]
    [SerializeField] private bool debugPlacement;
    [Tooltip("Log (once a second) everything the crosshair ray passes through and what each one counts as: " +
             "seen through (text, LookThrough), a checkout part, or what blocks.")]
    [SerializeField] private bool debugLook;
    private float nextLookLog;

    private readonly List<(Material mat, Color original)> ghostMaterials = new();
    private bool? ghostShownValid;

    private void Awake()
    {
        inventory = GetComponent<PlayerInventoryNet>();
        storeEdit = GetComponent<StoreEditController>();
        // Shelf products are on their own layer (ShelfStockLayer): look for them wherever loose items are.
        interactMask = ShelfStockLayer.With(interactMask);
        pickupMask = ShelfStockLayer.With(pickupMask);
        placementMask = ShelfStockLayer.With(placementMask);
        placementBlockingMask = ShelfStockLayer.With(placementBlockingMask);
    }

    public override void OnNetworkSpawn()
    {
        if (IsOwner)
            cam = GetComponentInChildren<Camera>(true);
    }

    private System.Action drawPrompt;

    private static readonly Unity.Profiling.ProfilerMarker LookMarker = new("Interact.LookedAt");
    private static readonly Unity.Profiling.ProfilerMarker StockMarker = new("Interact.StockTarget");
    private static readonly Unity.Profiling.ProfilerMarker CustomerMarker = new("Interact.Customer");
    private static readonly Unity.Profiling.ProfilerMarker PlaceMarker = new("Interact.Placement");

    private void Update()
    {
        // Fallback prompt (only when there's no InteractPromptUI on the HUD).
        ImGuiHost.Set(this, IsOwner && InteractPromptUI.Instance == null ? drawPrompt ??= DrawPrompt : null);
        if (!IsOwner || cam == null) return;
        if (!MallManager.PlayReady || (PlayerController3D.Local != null && !PlayerController3D.Local.HasArrived)) return; // still loading

        // Store edit mode, an open menu, or a hand tool out (the paint brush or price scanner has the
        // clicks and keys to itself): drop any placement preview and stand by.
        if ((storeEdit != null && storeEdit.IsEditing) || UIState.IsMenuOpen || UIState.MenuClosedThisFrame ||
            PaintBrush.LocalActive || PriceScanner.LocalActive)
        {
            lookedAtSign = null;
            lookedAtMonitor = null;
            lookedAtVote = null;
            lookedAtStoreButton = null;
            lookedAtUsable = null;
            lookedAtMannequin = null;
            lookedAtCustomer = 0;
            lookedAtBroken = null;
            lookedAtCart = null;
            lookedAtOtherCart = null;
            lookedAtDoor = null;
            lookedAtCounter = null;
            lookedAtCheckoutPart = null;
            lookedAtPickup = null;
            lookedAtBuy = null;
            lookedAtBuriedCartItem = false;
            ClearStockTarget();
            if (previewActive || ghostPreview != null)
            {
                previewActive = false;
                DestroyGhost();
                inventory.SetHandVisualHidden(false);
            }
            inventory.SetHandVisualFaded(false);
            return;
        }

        // Answering a customer's "where's ...?": pointing out a store takes the clicks.
        if (DirectionsAnswer.Active)
        {
            lookedAtCustomer = 0;
            DirectionsAnswer.Tick(cam);
            return;
        }

        using (LookMarker.Auto()) UpdateLookedAtSign();
        using (StockMarker.Auto()) UpdateStockTarget();
        using (CustomerMarker.Auto()) UpdateLookedAtCustomer();
        HandleInteract();
        var placing = PlaceMarker.Auto();
        HandleRotation();
        // Stocking from the held crate: out of sight entirely, so it doesn't block the shelf.
        hideForStocking = stockTarget != null && !stockTargetIsTake && !previewActive;
        HandlePlacement();

        placing.Dispose();

        // See-through while placing, so you can see where it's going.
        inventory.SetHandVisualFaded(previewActive);
    }

    /* ========================= INTERACT ========================= */

    private ForSaleSign lookedAtSign;
    private CartNet lookedAtCart; // a cart you could start pushing
    private CartNet lookedAtOtherCart; // another store's cart (to report if it's left in the way)
    private DoorNet lookedAtDoor; // a door you can open/close with F (and maybe lock with L)
    private CheckoutCounter lookedAtCounter;        // your store's checkout counter
    private CheckoutClickable lookedAtCheckoutPart; // a part of it to click: something on the belt, a key, the drawer...
    private ItemPickupNet lookedAtPickup;           // something F would pick up (empty hands)
    private NetworkObject lookedAtBuy;              // something for sale in another player's store
    private int lookedAtBuyZone = -1;               // a shelf zone (one product), or -1 for a loose item
    private int lookedAtBuyPrice;                   // cents
    private VoteButton lookedAtVote;                // a mall vote kiosk's button
    private StoreOpenButton lookedAtStoreButton;    // a store's open/closed button
    private IPlayerUsable lookedAtUsable;           // anything else F uses (lobby doors, look buttons...)
    private ushort lookedAtCustomer;                // a customer close enough to stop (0 = none)
    private Breakable lookedAtBroken;               // a broken light or screen (to report), maybe far off
    private BreakManager.State lookedAtBrokenState;
    private bool lookedAtBuriedCartItem; // something with other things stacked on it (on a cart or not)
    private string buriedPrompt;         // ...its name, and what's on it
    [Tooltip("Lock / unlock a door your store owns.")]
    [SerializeField] private KeyCode doorLockKey = KeyCode.L;
    [Tooltip("Put on the clothing you're holding (PlayerBody). Q is only used in edit mode.")]
    [SerializeField] private KeyCode wearKey = KeyCode.Q;
    [Tooltip("Looking at a mannequin in your store: its next pose.")]
    [SerializeField] private KeyCode poseKey = KeyCode.P;
    private Mannequin lookedAtMannequin;
    private CartNet pushedCart;   // the cart you're pushing
    private ShopMonitor lookedAtMonitor;
    private bool hideForStocking; // the held crate is out of sight while stocking from it

    // A customer in front of you, closer than whatever else you're looking at.
    private float nextCustomerLook;

    // Ten times a second is plenty for "F: stop them" (it checks every customer's position).
    private void UpdateLookedAtCustomer()
    {
        if (Time.time < nextCustomerLook) return;
        nextCustomerLook = Time.time + 0.1f;
        lookedAtCustomer = 0;
        var customers = CustomerManager.Instance;
        if (customers == null) return;
        ushort id = customers.CustomerInView(cam, out _);
        if (id == 0) return;
        lookedAtCustomer = id;
    }

    /// <summary>Is the player looking at a for-sale wall of an unowned store, or at their shop monitor?</summary>
    private void UpdateLookedAtSign()
    {
        lookedAtSign = null;
        lookedAtMonitor = null;
        lookedAtVote = null;
        lookedAtStoreButton = null;
        lookedAtUsable = null;
        lookedAtMannequin = null;
        lookedAtCart = null;
        lookedAtOtherCart = null;
        lookedAtDoor = null;
        lookedAtCounter = null;
        lookedAtCheckoutPart = null;
        lookedAtPickup = null;
        lookedAtBuriedCartItem = false;
        lookedAtBroken = null;
        pushedCart = CartNet.GetPushedBy(OwnerClientId);
        FindPickupTarget();
        FindBuyTarget();
        if (LookRaycast(out RaycastHit hit))
        {
            // A cart's body (not something riding on it), with empty hands.
            var cart = hit.collider.GetComponentInParent<CartNet>();
            if (cart != null && pushedCart == null && inventory.HeldItemId.Value == 0 && cart.CanUse(OwnerClientId) &&
                !cart.IsPushed && hit.collider.GetComponentInParent<ItemPickupNet>() == null &&
                cart.InGrabRange(transform.position)) // close enough to its handle
                lookedAtCart = cart;
            // Another store's cart (its body), close by: maybe left in the way.
            else if (cart != null && pushedCart == null && !cart.CanUse(OwnerClientId) && !cart.IsPushed &&
                     hit.collider.GetComponentInParent<ItemPickupNet>() == null &&
                     Vector3.Distance(transform.position, cart.BodyCenter) <= 4f &&
                     cart.ReportPrompt(OwnerClientId) != null)
                lookedAtOtherCart = cart;

            if (inventory.HeldItemId.Value == 0)
            {
                // Something you could pick up, but with things on it: they come off first.
                var under = hit.collider.GetComponentInParent<ItemPickupNet>();
                var onTop = under != null && under.IsSpawned && !under.EditModeOnly &&
                    MallManager.CanPickupOrPlace(OwnerClientId, transform.position, under.transform.position, hallwayPickup: under.IsStockCrate || under.GetComponent<ShipmentPackage>() != null)
                    ? under.ItemOnTop() : null;
                lookedAtBuriedCartItem = onTop != null;
                if (onTop != null)
                    buriedPrompt = $"{CheckoutCounter.NameOf(under.ItemId)}: pick up the {CheckoutCounter.NameOf(onTop.ItemId)} on top first";
            }

            var door = hit.collider.GetComponentInParent<DoorNet>();
            if (door != null && door.IsSpawned && door.IsManual) lookedAtDoor = door;

            // Checkout: a clickable part (belt items and the customer's money aren't children of the counter).
            var part = hit.collider.GetComponentInParent<CheckoutClickable>();
            var counter = part != null ? part.Counter : hit.collider.GetComponentInParent<CheckoutCounter>();
            if (part == null && counter != null) part = CheckoutPartBehind(counter, hit.distance);
            if (counter != null && counter.IsSpawned && counter.CanUse(OwnerClientId))
            {
                lookedAtCounter = counter;
                lookedAtCheckoutPart = part;
            }

            var sign = hit.collider.GetComponentInParent<ForSaleSign>();
            if (sign != null && sign.Plot != null && sign.Plot.IsForSale) lookedAtSign = sign;

            var monitor = hit.collider.GetComponentInParent<ShopMonitor>();
            if (monitor != null && monitor.CanUse(OwnerClientId)) lookedAtMonitor = monitor;

            var vote = hit.collider.GetComponentInParent<VoteButton>();
            if (vote != null && vote.Prompt(OwnerClientId) != null) lookedAtVote = vote;

            var openButton = hit.collider.GetComponentInParent<StoreOpenButton>();
            if (openButton != null && openButton.Prompt(OwnerClientId) != null) lookedAtStoreButton = openButton;

            var usable = hit.collider.GetComponentInParent<IPlayerUsable>();
            if (usable != null && (!(usable is Behaviour ub) || ub.isActiveAndEnabled) && usable.Prompt(OwnerClientId) != null)
                lookedAtUsable = usable;

            var mannequin = hit.collider.GetComponentInParent<Mannequin>();
            if (mannequin != null && mannequin.CanPose(OwnerClientId)) lookedAtMannequin = mannequin;
        }

        // Something broken (a light, a screen), maybe up on the ceiling: report it (empty hands).
        var breaks = BreakManager.Instance;
        if (breaks != null && breaks.IsSpawned && inventory.HeldItemId.Value == 0)
            lookedAtBroken = breaks.FindLooked(cam.transform.position, cam.transform.forward, out lookedAtBrokenState);
    }

    private string BrokenPrompt() => lookedAtBrokenState == BreakManager.State.Reported
        ? $"Broken {lookedAtBroken.Noun}: reported, maintenance is on the way"
        : $"F: Report broken {lookedAtBroken.Noun}";

    // Reporting it is what F does: nothing else is in front of you.
    private bool OnlyBrokenLooked => lookedAtBroken != null && lookedAtPickup == null && lookedAtCustomer == 0 &&
        pushedCart == null && lookedAtCart == null && lookedAtDoor == null && lookedAtCounter == null &&
        lookedAtMonitor == null && lookedAtSign == null && lookedAtVote == null && lookedAtBuy == null && stockTarget == null &&
        lookedAtStoreButton == null && lookedAtUsable == null;

    private static readonly RaycastHit[] partHits = new RaycastHit[16];
    private static readonly RaycastHit[] lookHits = new RaycastHit[16];

    // What the crosshair is on, looking through text: a label or screen text with a collider on it
    // (e.g. the card reader's total) mustn't stop the button or part behind it being clicked.
    private bool LookRaycast(out RaycastHit hit)
    {
        hit = default;
        int n = Physics.RaycastNonAlloc(cam.transform.position, cam.transform.forward, lookHits, interactRange,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        bool found = false;
        for (int i = 0; i < n; i++)
        {
            var h = lookHits[i];
            if (h.distance >= best || LookThrough.Ignore(h.collider)) continue; // text, screens: see through them
            hit = h;
            best = h.distance;
            found = true;
        }
        if (debugLook && Time.time >= nextLookLog) LogLook(n, found ? hit.collider : null);
        return found;
    }

    private void LogLook(int n, Collider chosen)
    {
        nextLookLog = Time.time + 1f;
        var lines = new System.Text.StringBuilder($"[Look] {n} hit(s) along the crosshair (nearest wins, unless seen through):");
        var sorted = new List<RaycastHit>();
        for (int i = 0; i < n; i++) sorted.Add(lookHits[i]);
        sorted.Sort((a, b) => a.distance.CompareTo(b.distance));
        foreach (var h in sorted)
        {
            var c = h.collider;
            var part = c.GetComponentInParent<CheckoutClickable>();
            var through = c.GetComponentInParent<LookThrough>();
            string what = LookThrough.Ignore(c)
                ? (c.TryGetComponent<TMPro.TMP_Text>(out _) ? "seen through (text)"
                   : through != null ? $"seen through (LookThrough on '{through.name}')" : "seen through (canvas)")
                : part != null ? $"checkout part {part.action}" : "solid";
            lines.Append($"\n  {h.distance:0.00} m  '{c.name}' (layer {LayerMask.LayerToName(c.gameObject.layer)}): {what}" +
                         (c == chosen ? "   <- looked at" : ""));
        }
        LogSeenButNotSolid(lines, n);
        Debug.Log(lines.ToString(), chosen);
    }

    // Debug Look: things drawn under the crosshair that the ray went straight through (no collider hit),
    // with why: no collider, switched off, a trigger, a layer the look skips, ignoring the player... For
    // "I could see it but not pick it up, and walked through it". Slow (searches the scene): debug only.
    private void LogSeenButNotSolid(System.Text.StringBuilder lines, int n)
    {
        var ray = new Ray(cam.transform.position, cam.transform.forward);
        var hitRoots = new HashSet<Transform>();
        for (int i = 0; i < n; i++) if (lookHits[i].collider != null) hitRoots.Add(lookHits[i].collider.transform.root);
        var cc = GetComponentInParent<CharacterController>();
        var reported = new HashSet<GameObject>();
        foreach (var r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r is ParticleSystemRenderer) continue;
            if (!r.bounds.IntersectRay(ray, out float d) || d > interactRange) continue;
            if (r.transform.IsChildOf(transform) || hitRoots.Contains(r.transform.root)) continue; // (the player; things the ray hit)
            var item = r.GetComponentInParent<ItemPickupNet>();
            var owner = item != null ? item.gameObject : r.transform.root.gameObject;
            if (!reported.Add(owner)) continue;
            var sb = new System.Text.StringBuilder($"\n  SEEN, NOT HIT: {d:0.00} m  '{owner.name}' (renderer '{r.name}', root '{r.transform.root.name}')");
            if (item != null)
                sb.Append($" item {ItemDebug.Describe(item.ItemId)}, spawned {item.IsSpawned}, frozen {item.IsFrozen}, on cart {item.IsOnCart}, " +
                          $"parent '{(item.transform.parent != null ? item.transform.parent.name : "none")}'");
            var cols = owner.GetComponentsInChildren<Collider>(true);
            if (cols.Length == 0) sb.Append("; NO colliders");
            foreach (var c in cols)
                sb.Append($"; collider '{c.name}' {c.GetType().Name} enabled {c.enabled}, active {c.gameObject.activeInHierarchy}, trigger {c.isTrigger}, " +
                          $"layer {LayerMask.LayerToName(c.gameObject.layer)}" +
                          (cc != null && c.enabled && cc.enabled ? $", ignores you {Physics.GetIgnoreCollision(cc, c)}" : ""));
            lines.Append(sb);
        }
    }

    // The counter's body hit first: a clickable part of it just behind (the card reader, a key...) inside
    // the counter's own collider still counts, so overlapping colliders don't make parts unclickable.
    private CheckoutClickable CheckoutPartBehind(CheckoutCounter counter, float bodyDistance)
    {
        int n = Physics.RaycastNonAlloc(cam.transform.position, cam.transform.forward, partHits, interactRange,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        CheckoutClickable best = null;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var h = partHits[i];
            if (h.distance >= bestDistance || h.distance > bodyDistance + 0.25f || LookThrough.Ignore(h.collider)) continue;
            var p = h.collider.GetComponentInParent<CheckoutClickable>();
            if (p == null || p.Counter != counter) continue;
            best = p;
            bestDistance = h.distance;
        }
        return best;
    }

    /* ========================= STOCKING ========================= */

    [Header("Stocking")]
    [Tooltip("Opacity of the preview showing where a stock crate will go.")]
    [Range(0.02f, 1f)]
    [SerializeField] private float stockPreviewAlpha = 0.45f;

    [Tooltip("While holding a stock crate: put the product you're looking at back into the crate.")]
    [SerializeField] private KeyCode putBackKey = KeyCode.G;
    [Tooltip("Turn the products a quarter turn: the next ones you stock in an empty spot, or the ones already in the spot you're looking at.")]
    [SerializeField] private KeyCode stockTurnKey = KeyCode.R;
    [Tooltip("Shelves: stand products up / lay them down (front facing up). Rails: tip the model 90 degrees.")]
    [SerializeField] private KeyCode stockLayKey = KeyCode.T;

    private int stockOrient; // the player's pick for empty spots (StockContainer.Orientation)

    private StockContainer stockTarget;
    private int stockZone = -1;       // F: the zone to stock, or (empty hands) the zone to take from
    private bool stockTargetIsTake;   // true: G takes a product off; false: F puts one from the held crate on
    private int putBackZone = -1;     // G: a zone holding the held crate's product, to put one back into it
    private int blockedZone = -1;     // holding a crate, no spot on this shelf takes it: the nearest one (to say why)
    private GameObject stockPreview;
    private GameObject stockPreviewSource;
    private static readonly Dictionary<GameObject, GameObject> StockGhostTemplates = new();

    /// <summary>
    /// Holding a stock crate: the zone nearest where you're looking that has room for it (F), and
    /// the nearest zone holding the same product if the crate has room for one back (G).
    /// Empty hands: the stocked zone nearest where you're looking (F).
    /// </summary>
    private void UpdateStockTarget()
    {
        stockTarget = null;
        stockZone = -1;
        putBackZone = -1;
        blockedZone = -1;

        int held = inventory.HeldItemId.Value;
        bool holdingCrate = held != 0 && StockContainer.IsStockCrate(held);
        bool placePending = Time.time < placePendingUntil || Time.time < stockQuietUntil;
        StockContainer.SplitView = cam.transform.forward; // a shelf spot not split yet splits the way you face it

        if ((held == 0 || holdingCrate) && !previewActive && !placePending &&
            Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit,
                interactRange, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
        {
            // Stock models live under a holder that follows the furniture, so check for that too.
            var container = hit.collider.GetComponentInParent<StockContainer>();
            if (container == null)
            {
                var holder = hit.collider.GetComponentInParent<StockVisualFollower>();
                if (holder != null) container = holder.Container;
            }
            if (container != null && container.IsSpawned &&
                MallManager.CanPickupOrPlace(OwnerClientId, transform.position, container.transform.position))
            {
                stockTargetIsTake = held == 0;
                uint? heldPaint = held != 0 ? inventory.HeldPaint.Value : (uint?)null; // a zone holds one color
                stockZone = container.FindNearestZone(hit.point, held, wantStock: held == 0, orient: stockOrient, paint: heldPaint);
                if (holdingCrate && inventory.HeldUnits.Value < StockContainer.GetUnitsPerCrate(held))
                    putBackZone = container.FindNearestZone(hit.point, held, wantStock: true, paint: heldPaint);
                if (stockZone >= 0 || putBackZone >= 0) stockTarget = container;
                else if (holdingCrate)
                {
                    // Nowhere on it takes this crate: say why (and let R / T find a way it fits).
                    blockedZone = container.NearestZone(hit.point);
                    if (blockedZone >= 0) stockTarget = container;
                }
            }
        }

        UpdateStockOutline(held);

        // Show the product where it'll go.
        if (stockTarget != null && !stockTargetIsTake && stockZone >= 0 &&
            stockTarget.TryGetNextSlot(stockZone, held, stockOrient, out Vector3 slotPos, out Quaternion slotRot,
                                       inventory.HeldPaint.Value))
            ShowStockPreview(stockTarget.GetNextModel(stockZone, held), slotPos, slotRot);
        else DestroyStockPreview();

        // Starting a new part of the spot: a line where it starts.
        if (stockTarget != null && !stockTargetIsTake && stockZone >= 0 &&
            stockTarget.TryGetSplitLine(stockZone, held, inventory.HeldPaint.Value, out Vector3 la, out Vector3 lb))
            ShowSplitLine(la, lb);
        else HideSplitLine();
    }

    [Tooltip("The line showing where a shelf spot will split when a different product is stocked into it.")]
    [SerializeField] private Color splitLineColor = new(1f, 0.85f, 0.2f, 1f);
    [SerializeField, Min(0.001f)] private float splitLineWidth = 0.015f;
    private LineRenderer splitLine;

    private void ShowSplitLine(Vector3 a, Vector3 b)
    {
        if (splitLine == null)
        {
            var go = new GameObject("Split Line");
            splitLine = go.AddComponent<LineRenderer>();
            splitLine.positionCount = 2;
            splitLine.useWorldSpace = true;
            splitLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            splitLine.receiveShadows = false;
            var shader = Shader.Find("Sprites/Default");
            if (shader != null) splitLine.material = new Material(shader);
        }
        splitLine.startWidth = splitLine.endWidth = splitLineWidth;
        splitLine.startColor = splitLine.endColor = splitLineColor;
        splitLine.SetPosition(0, a);
        splitLine.SetPosition(1, b);
        splitLine.gameObject.SetActive(true);
    }

    private void HideSplitLine()
    {
        if (splitLine != null) splitLine.gameObject.SetActive(false);
    }

    private void ClearStockTarget()
    {
        stockTarget = null;
        stockZone = -1;
        putBackZone = -1;
        blockedZone = -1;
        DestroyStockPreview();
        HideSplitLine();
        if (IsOwner) TargetOutline.For(this).Hide();
    }

    [Tooltip("Outline colour for the product G would take off a shelf.")]
    [SerializeField] private Color takeOutlineColor = new(1f, 0.85f, 0.2f, 1f);
    [Tooltip("Outline colour for the shelf space F would stock (or G would take back from).")]
    [SerializeField] private Color stockOutlineColor = new(0.3f, 0.9f, 1f, 1f);
    [Tooltip("Outline colour for a shelf space the held crate's product can't go in.")]
    [SerializeField] private Color blockedOutlineColor = new(1f, 0.35f, 0.3f, 1f);

    // Box what F (or G) would act on: the product it takes, or the space it stocks.
    private void UpdateStockOutline(int held)
    {
        var outline = TargetOutline.For(this);
        if (stockTarget == null) { outline.Hide(); return; }
        if (stockZone < 0 && putBackZone < 0)
        {
            // Can't stock here: the nearest spot, in the "no" colour.
            if (blockedZone >= 0 && stockTarget.TryGetZoneBox(blockedZone, out Vector3 bc, out Quaternion br, out Vector3 bs))
                outline.ShowBox(bc, br, bs, blockedOutlineColor);
            else outline.Hide();
            return;
        }

        if (stockTargetIsTake && stockZone >= 0)
        {
            var model = stockTarget.GetTakeModel(stockZone);
            if (model != null) { outline.ShowObject(model, takeOutlineColor); return; }
        }
        int zone = stockZone >= 0 ? stockZone : putBackZone;
        if (zone == putBackZone && stockZone < 0)
        {
            var model = stockTarget.GetTakeModel(zone); // G would take this one back into the crate
            if (model != null) { outline.ShowObject(model, takeOutlineColor); return; }
        }
        if (zone >= 0 && stockTarget.TryGetZoneBox(zone, out Vector3 c, out Quaternion r, out Vector3 s))
            outline.ShowBox(c, r, s, stockOutlineColor);
        else outline.Hide();
    }


    private void ShowStockPreview(GameObject prefab, Vector3 position, Quaternion rotation)
    {
        if (prefab == null) { DestroyStockPreview(); return; }

        if (stockPreview == null || stockPreviewSource != prefab)
        {
            DestroyStockPreview();
            if (!StockGhostTemplates.TryGetValue(prefab, out var template) || template == null)
                StockGhostTemplates[prefab] = template = GhostBuilder.BuildTemplate(prefab, stockPreviewAlpha);
            stockPreview = Instantiate(template);
            stockPreview.SetActive(true);
            foreach (var c in stockPreview.GetComponentsInChildren<Collider>()) c.enabled = false;
            stockPreviewSource = prefab;
        }
        stockPreview.transform.SetPositionAndRotation(position, rotation);
    }

    private void DestroyStockPreview()
    {
        if (stockPreview != null) Destroy(stockPreview);
        stockPreview = null;
        stockPreviewSource = null;
    }

    public override void OnDestroy()
    {
        DestroyStockPreview();
        if (splitLine != null) { if (splitLine.material != null) Destroy(splitLine.material); Destroy(splitLine.gameObject); }
        TargetOutline.Release(this);
        base.OnDestroy();
    }

    private static GUIStyle promptStyle; // made once; a new GUIStyle every OnGUI call makes garbage
    private static readonly GUIContent PromptContent = new();

    // Something for sale in someone else's open store: a loose item (empty hands) or one product off a
    // shelf (empty hands, or a crate of it with room). Same price rule as the host's.
    private void FindBuyTarget()
    {
        lookedAtBuy = null;
        lookedAtBuyZone = -1;
        lookedAtBuyPrice = 0;
        if (pushedCart != null) return;
        if (!Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit, interactRange, pickupMask)) return;
        var no = hit.collider.GetComponentInParent<NetworkObject>();
        if (no == null || !no.IsSpawned) return;

        int held = inventory.HeldItemId.Value;
        if (no.TryGetComponent<StockContainer>(out var shelf) && shelf.HasStock)
        {
            int zone = shelf.FindNearestZone(hit.point, held, wantStock: true);
            if (zone < 0) return;
            if (held != 0 && inventory.HeldUnits.Value >= StockContainer.GetUnitsPerCrate(held)) return;
            int price = PlayerInventoryNet.BuyPrice(OwnerClientId, no, zone, out _);
            if (price <= 0) return;
            lookedAtBuy = no;
            lookedAtBuyZone = zone;
            lookedAtBuyPrice = price;
            return;
        }

        if (held != 0) return;
        int loose = PlayerInventoryNet.BuyPrice(OwnerClientId, no, -1, out _);
        if (loose <= 0) return;
        lookedAtBuy = no;
        lookedAtBuyPrice = loose;
    }

    // A store for sale: its price, or why this team can't own another one yet.
    private string SignPrompt()
    {
        var plot = lookedAtSign.Plot;
        string why = MallManager.Instance != null ? MallManager.Instance.WhyCantOwnMore(MallManager.GetTeamOf(OwnerClientId)) : null;
        return why ?? $"F: Buy {plot.DisplayName} ({plot.Price})";
    }

    private string BuyPrompt()
    {
        int id = lookedAtBuyZone >= 0 && lookedAtBuy.TryGetComponent<StockContainer>(out var shelf)
            ? shelf.GetZone(lookedAtBuyZone).itemId
            : lookedAtBuy.TryGetComponent<ItemPickupNet>(out var item) ? item.ItemId : 0;
        string what = lookedAtBuyZone >= 0 ? $"1 {ItemName(id)}" : ItemName(id);
        return $"F: Buy {what} for {Sellable.FormatPrice(lookedAtBuyPrice)}";
    }

    // Something F would pick up: same ray and rules as picking up, so the prompt only shows when it works.
    private void FindPickupTarget()
    {
        if (pushedCart != null) return;
        bool holding = inventory.HeldItemId.Value != 0;
        if (holding && !inventory.CanTopUpHeldCrate) return;
        if (!Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit, interactRange, pickupMask)) return;
        var pickup = hit.collider.GetComponentInParent<ItemPickupNet>();
        if (pickup == null || !pickup.IsSpawned || pickup.EditModeOnly) return;
        if (!MallManager.CanPickupOrPlace(OwnerClientId, transform.position, pickup.transform.position, hallwayPickup: pickup.IsStockCrate || pickup.GetComponent<ShipmentPackage>() != null)) return;
        if (pickup.HasItemOnTop()) return; // "take the things on top off first" says that
        if (pickup.TryGetComponent<StockContainer>(out var shelf) && shelf.HasStock) return;
        if (pickup.TryGetComponent<CheckoutCounter>(out var counter) && counter.IsBusy) return;
        if (pickup.TryGetComponent<ShipmentPackage>(out var box) &&
            MallManager.Instance != null && box.IsReservedAgainst(MallManager.GetTeamOf(OwnerClientId))) return;
        // Holding a crate with room: only more of the same (a crate on the floor, or a delivery box of it).
        if (holding && inventory.UnitsToTopUpFrom(pickup) <= 0) return;
        lookedAtPickup = pickup;
    }

    private string PickupPrompt()
    {
        if (lookedAtPickup == null) return null;
        if (inventory.HeldItemId.Value != 0)
        {
            int per = StockContainer.GetUnitsPerCrate(inventory.HeldItemId.Value);
            int add = Mathf.Min(per - inventory.HeldUnits.Value, inventory.UnitsToTopUpFrom(lookedAtPickup));
            return $"F: Add {add} to your box ({inventory.HeldUnits.Value + add}/{per})";
        }
        if (lookedAtPickup.TryGetComponent<ShipmentPackage>(out var box) && box.ContainedItemId != 0)
        {
            int boxPer = StockContainer.GetUnitsPerCrate(box.ContainedItemId);
            string count = boxPer > 0
                ? $", {(box.ContainedUnits > 0 ? Mathf.Min(box.ContainedUnits, boxPer) : boxPer)}/{boxPer}" : "";
            return $"F: Pick up {ItemName(box.ContainedItemId)} (box{count})";
        }
        if (lookedAtPickup.IsStockCrate)
            return $"F: Pick up {ItemName(lookedAtPickup.ItemId)} ({lookedAtPickup.Units}/{lookedAtPickup.UnitsPerCrate})";
        return $"F: Pick up {ItemName(lookedAtPickup.ItemId)}";
    }

    // Looking at the counter itself: what's going on there, and F picks it up when that's allowed.
    private string CounterBodyPrompt(CheckoutCounter counter)
    {
        string status = counter.StatusFor(OwnerClientId);
        bool canLift = inventory.HeldItemId.Value == 0 && !counter.IsBusy &&
                       counter.TryGetComponent<ItemPickupNet>(out var pickup) && !pickup.EditModeOnly;
        return canLift ? $"{status}   F: Pick up counter" : status;
    }

    /// <summary>The F prompt right now (null: nothing to show).</summary>
    private string CurrentPrompt()
    {
        if (IsOwner && DirectionsAnswer.Active) return DirectionsAnswer.Prompt;
        if (!IsOwner || (lookedAtSign == null && lookedAtMonitor == null && stockTarget == null &&
                         lookedAtCart == null && pushedCart == null && lookedAtDoor == null &&
                         lookedAtCounter == null && lookedAtPickup == null && lookedAtBuy == null && lookedAtVote == null && lookedAtStoreButton == null && lookedAtUsable == null &&
                         !lookedAtBuriedCartItem && lookedAtCustomer == 0 && lookedAtBroken == null && lookedAtOtherCart == null) ||
            (storeEdit != null && storeEdit.IsEditing) || UIState.IsMenuOpen) return null;

        return pushedCart != null ? "F: Let go of cart"
                    : lookedAtCart != null ? "F: Push cart"
                    : lookedAtOtherCart != null && lookedAtPickup == null ? lookedAtOtherCart.ReportPrompt(OwnerClientId)
                    : lookedAtDoor != null ? DoorPrompt()
                    : lookedAtCounter != null ? (lookedAtCheckoutPart != null
                        ? lookedAtCheckoutPart.Counter.PromptFor(lookedAtCheckoutPart, OwnerClientId) ?? CounterBodyPrompt(lookedAtCounter)
                        : CounterBodyPrompt(lookedAtCounter))
                    : lookedAtVote != null ? lookedAtVote.Prompt(OwnerClientId)
                    : lookedAtStoreButton != null ? lookedAtStoreButton.Prompt(OwnerClientId)
                    : lookedAtUsable != null ? lookedAtUsable.Prompt(OwnerClientId)
                    : lookedAtMonitor != null ? "F: Shop monitor"
                    : lookedAtSign != null ? SignPrompt()
                    : lookedAtBuy != null ? BuyPrompt()
                    : stockTarget != null ? StockPrompt()
                    : OnlyBrokenLooked ? BrokenPrompt()
                    : lookedAtBuriedCartItem ? buriedPrompt ?? "Take the things on top off first"
                    : lookedAtCustomer != 0 && lookedAtPickup == null ? CustomerPrompt()
                    : PickupPrompt();
    }

    private string CustomerPrompt()
    {
        var mark = CustomerManager.Instance != null ? CustomerManager.Instance.MarkOf(lookedAtCustomer) : CustomerManager.LostMark.None;
        return mark switch
        {
            CustomerManager.LostMark.LostChild => "F: Help them find their family",
            CustomerManager.LostMark.Following => "Following you: take them to their parents",
            CustomerManager.LostMark.Searching => "They lost their child: find them (Lost & Found on your phone)",
            CustomerManager.LostMark.Courier => "F: Take the package",
            CustomerManager.LostMark.Asking => "F: \"Excuse me!\" (they want directions)",
            _ => "F: Stop them and check their bag",
        };
    }

    // The prompt goes to the Canvas (InteractPromptUI) when there is one.
    /// <summary>Is the local player looking at something they can use (there's a prompt)? For the crosshair.</summary>
    public static bool LocalHasTarget { get; private set; }

    private void LateUpdate()
    {
        if (!IsOwner) return;
        string own = CurrentPrompt();
        string prompt = WithPosePrompt(WithWearPrompt(WithToolPrompt(own)));
        // Only a real target lights the crosshair, not the brush's idle hint.
        LocalHasTarget = !string.IsNullOrEmpty(own) || (prompt != null && prompt.StartsWith("Click"));
        if (PriceScanner.LocalTyping) LocalHasTarget = true;
        if (InteractPromptUI.Instance != null) InteractPromptUI.Instance.Show(prompt);
    }

    public override void OnNetworkDespawn()
    {
        if (IsOwner) LocalHasTarget = false;
        base.OnNetworkDespawn();
    }

    private PaintBrush brush;
    private PriceScanner scanner;

    // A hand tool that's out (paint brush, price scanner) is the only thing that shows (everything else
    // is off meanwhile).
    private string WithToolPrompt(string prompt)
    {
        if (UIState.IsMenuOpen) return prompt;
        if (brush != null || TryGetComponent(out brush))
            if (brush.IsActive && !string.IsNullOrEmpty(brush.Prompt)) return brush.Prompt;
        if (scanner != null || TryGetComponent(out scanner))
            if (scanner.IsActive && !string.IsNullOrEmpty(scanner.Prompt)) return scanner.Prompt;
        return prompt;
    }

    // Holding clothing: "Q: Wear it" goes after whatever else is shown.
    private string WithWearPrompt(string prompt)
    {
        string wear = WearPrompt();
        if (string.IsNullOrEmpty(wear)) return prompt;
        return string.IsNullOrEmpty(prompt) ? wear : $"{prompt}   {wear}";
    }

    // Looking at a mannequin with poses: "P: Next pose" goes after the rest.
    private string WithPosePrompt(string prompt)
    {
        if (lookedAtMannequin == null || UIState.IsMenuOpen || (storeEdit != null && storeEdit.IsEditing)) return prompt;
        string pose = $"{poseKey}: Next pose";
        return string.IsNullOrEmpty(prompt) ? pose : $"{prompt}   {pose}";
    }

    private string WearPrompt()
    {
        var body = PlayerBody.Local;
        if (!IsOwner || body == null || inventory == null || inventory.HeldItemId.Value == 0 || UIState.IsMenuOpen ||
            (storeEdit != null && storeEdit.IsEditing)) return null;
        return body.WearPrompt(inventory.HeldItemId.Value, inventory.HeldPaint.Value, wearKey);
    }

    /// <summary>Built-in prompt, only when there's no InteractPromptUI in the scene.</summary>
    private void DrawPrompt()
    {
        if (InteractPromptUI.Instance != null) return;
        string text = WithPosePrompt(WithWearPrompt(WithToolPrompt(CurrentPrompt())));
        if (string.IsNullOrEmpty(text)) return;
        promptStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 16, alignment = TextAnchor.MiddleCenter };
        PromptContent.text = text;
        Vector2 size = promptStyle.CalcSize(PromptContent) + new Vector2(20f, 10f);
        GUI.Box(new Rect((Screen.width - size.x) * 0.5f, Screen.height * 0.6f, size.x, size.y), PromptContent, promptStyle);
    }

    private string StockPrompt()
    {
        if (stockZone < 0 && putBackZone < 0) return CantStockNote() + OrientPrompt();
        if (stockTargetIsTake)
        {
            var z = stockTarget.GetZone(stockZone);
            return $"{putBackKey}: Take {ItemName(z.itemId)} ({z.count} on shelf)" + OrientPrompt();
        }

        int held = inventory.HeldItemId.Value;
        string text = $"{ItemName(held)}: {inventory.HeldUnits.Value}/{StockContainer.GetUnitsPerCrate(held)} in crate";
        if (stockZone >= 0 && SplittingAt(stockZone))
        {
            // Something else is there: this starts a new part of the spot, where its stock ends.
            var z = stockTarget.GetZone(stockZone);
            text = $"F: Start {ItemName(held)} here, after the {ItemName(z.itemId)}   ({inventory.HeldUnits.Value}/" +
                   $"{StockContainer.GetUnitsPerCrate(held)} in crate, room for {stockTarget.GetCapacity(stockZone, held, stockOrient, inventory.HeldPaint.Value)})";
        }
        else if (stockZone >= 0)
        {
            var z = stockTarget.GetZone(stockZone);
            text = $"F: Stock {text}   (shelf {(z.itemId == held ? z.count : 0)}/{stockTarget.GetCapacity(stockZone, held, stockOrient)})";
        }
        if (putBackZone >= 0) text += $"    {putBackKey}: Put back";
        return text + OrientPrompt();
    }

    // Only the keys that would do something: a way round the products can go that still fits.
    private string OrientPrompt()
    {
        int zone = OrientZone();
        if (zone < 0) return "";
        var z = stockTarget.GetZone(zone);
        bool own = z.count > 0 && !SplittingAt(zone); // (starting a new part: it's the held product being turned)
        int item = own ? z.itemId : inventory.HeldItemId.Value;
        bool tipped = StockContainer.Orientation.Lying(StockContainer.AllowedOrient(item, own ? z.orient : stockOrient));
        CanOrient(zone, out bool canTurn, out bool canLay);
        string text = "";
        if (canTurn) text += $"{stockTurnKey}: Turn";
        if (canLay)
            text += (text.Length > 0 ? "   " : "") + $"{stockLayKey}: " +
                    (stockTarget.IsHangRail(zone) ? "Tip over" : tipped ? "Stand up" : "Lay down");
        return text.Length > 0 ? "\n" + text : "";
    }

    // Can R (turn) / T (lay down, stand up, tip over) change this spot? Worked out a few times a second at most.
    private (StockContainer shelf, int zone, int item, int orient, int count) orientAsked;
    private (bool turn, bool lay) orientAnswer;
    private float orientAskedAt = -10f;

    private void CanOrient(int zone, out bool canTurn, out bool canLay)
    {
        var z = stockTarget.GetZone(zone);
        if (SplittingAt(zone)) z = default;
        int current = z.count > 0 ? z.orient : stockOrient;
        int itemId = z.count > 0 ? z.itemId : inventory.HeldItemId.Value;
        var key = (stockTarget, zone, itemId, current, z.count);
        if (!key.Equals(orientAsked) || Time.unscaledTime - orientAskedAt > 0.3f)
        {
            orientAsked = key;
            orientAskedAt = Time.unscaledTime;
            orientAnswer = (NextOrient(zone, turn: true) >= 0, NextOrient(zone, turn: false) >= 0);
        }
        (canTurn, canLay) = orientAnswer;
    }

    /// <summary>
    /// The next way round for this spot's products (or the held product, for an empty spot / a new part): R tries
    /// each further quarter turn, T lays it down (or stands it up, or tips it on a rail) and then tries its turns.
    /// A way it doesn't fit is skipped. -1: no other way fits (or it can only sit one way).
    /// </summary>
    private int NextOrient(int zone, bool turn)
    {
        var z = stockTarget.GetZone(zone);
        if (SplittingAt(zone)) z = default; // starting a new part: turn the held product, not what's there
        int current = z.count > 0 ? z.orient : stockOrient;
        int itemId = z.count > 0 ? z.itemId : inventory.HeldItemId.Value;
        if (!turn && !stockTarget.IsHangRail(zone) && !StockContainer.CanTip(itemId)) return -1; // only one way it can sit

        int step = stockTarget.IsHangRail(zone) ? 2 : 1; // clothes on a rail: only turned round, never along it
        for (int i = 1; i <= 4; i++)
        {
            int candidate = turn
                ? StockContainer.Orientation.Make(StockContainer.Orientation.Turns(current) + i * step, StockContainer.Orientation.Lying(current))
                : StockContainer.Orientation.Make(StockContainer.Orientation.Turns(current) + i - 1, !StockContainer.Orientation.Lying(current));
            if (candidate == current) continue;
            // Everything already there still fits that way (an empty spot: at least one does).
            if (itemId == 0 || stockTarget.CapacityAt(zone, itemId, candidate) >= Mathf.Max(1, z.count)) return candidate;
        }
        return -1;
    }

    // Stocking here would start a new part of the spot, after the different product that's there.
    private bool SplittingAt(int zone) =>
        stockTarget != null && !stockTargetIsTake && zone == stockZone && inventory.HeldItemId.Value != 0 &&
        stockTarget.WouldSplit(zone, inventory.HeldItemId.Value, inventory.HeldPaint.Value);

    // Why the held crate's product can't go on the shelf being looked at.
    private string CantStockNote()
    {
        int held = inventory.HeldItemId.Value;
        var z = stockTarget.GetZone(blockedZone);
        string kind = stockTarget.IsHangRail(blockedZone) ? "rack" : "shelf";
        if (z.count > 0 && z.itemId != held) return $"This {kind} spot has {ItemName(z.itemId)}, with no room left after it";
        if (stockTarget.IsCovered(blockedZone)) return $"This {kind} spot is covered: clear it to stock it";
        if (z.count > 0 && z.paint != inventory.HeldPaint.Value)
            return $"This {kind} spot has {(z.paint == 0 ? "plain" : PaintPalette.NameOf(PaintSet.Get(z.paint, 0)))} ones (one color per spot)";
        if (!stockTarget.Accepts(blockedZone, held)) return $"{ItemName(held)} can't go on a {kind}";
        if (z.count > 0) return $"This {kind} spot is full ({z.count})";
        return stockTarget.FitsAnyWay(blockedZone, held)
            ? $"{ItemName(held)} doesn't fit this way"
            : $"{ItemName(held)} doesn't fit on this {kind}";
    }

    /// <summary>
    /// The spot R / T act on: the one being stocked (or taken from), else the put-back one, else an empty
    /// spot the product would fit if it were turned.
    /// </summary>
    private int OrientZone()
    {
        if (stockTarget == null) return -1;
        if (stockZone >= 0) return stockZone;
        if (putBackZone >= 0) return putBackZone;
        return blockedZone >= 0 && stockTarget.GetZone(blockedZone).count == 0 &&
               stockTarget.FitsAnyWay(blockedZone, inventory.HeldItemId.Value) ? blockedZone : -1;
    }

    [Tooltip("Holding F / G: wait this long after the first one before repeating, in seconds.")]
    [SerializeField] private float stockRepeatDelay = 0.4f;
    [Tooltip("Holding F / G: seconds between each one after that.")]
    [SerializeField] private float stockRepeatInterval = 0.2f;

    private float fNextRepeat = -1f, gNextRepeat = -1f;
    private bool fRepeatTakes; // what holding F started doing: taking off (true) or stocking (false)

    // True on the press, then again every interval while the key is held (after the first delay).
    private bool Repeating(KeyCode key, ref float next)
    {
        if (Input.GetKeyDown(key)) { next = Time.time + stockRepeatDelay; return true; }
        if (!Input.GetKey(key)) { next = -1f; return false; }
        if (next < 0f || Time.time < next) return false;
        next = Time.time + stockRepeatInterval;
        return true;
    }

    /// <summary>
    /// R / T: a spot that already has products is changed for everyone (if they all still fit that
    /// way); an empty spot just changes how the next product will go in.
    /// </summary>
    private void HandleStockOrientation()
    {
        bool turn = Input.GetKeyDown(stockTurnKey);
        bool lay = Input.GetKeyDown(stockLayKey);
        int zone = OrientZone();
        if ((!turn && !lay) || zone < 0) return;

        var z = stockTarget.GetZone(zone);
        if (SplittingAt(zone)) z = default; // starting a new part: turn the held product, not what's there
        int itemId = z.count > 0 ? z.itemId : inventory.HeldItemId.Value;

        // The next way round that fits (if none does, nothing changes; the prompt doesn't offer the key then).
        int next = NextOrient(zone, turn);
        if (next < 0)
        {
            ItemDebug.Log($"R/T: no other way round fits for {ItemDebug.Describe(itemId)} in zone {zone}.");
            return;
        }

        if (z.count > 0) inventory.RequestOrientZoneServerRpc(stockTarget.NetworkObject, zone, next);
        stockOrient = next; // remember it for the next empty spot too
        orientAskedAt = -10f; // (the prompt checks again)
    }

    private string DoorPrompt()
    {
        string text = !lookedAtDoor.CanOpen(OwnerClientId) ? "Locked"
                    : lookedAtDoor.IsOpen ? "F: Close door" : "F: Open door";
        if (lookedAtDoor.CanLock(OwnerClientId))
            text += $"   {doorLockKey}: {(lookedAtDoor.IsLocked ? "Unlock" : "Lock")}";
        return text;
    }

    // Something left behind on the counter that would go into the held crate (same product, room left).
    private bool CanTopUpFrom(CheckoutClickable part) =>
        part.action == CheckoutClickable.Action.ScanItem && inventory.CanTopUpHeldCrate &&
        inventory.HeldPaint.Value == 0 && part.Counter != null &&
        part.Counter.TryGetLeftBehind(part.value, out int itemId) && itemId == inventory.HeldItemId.Value;

    private void DoStockAction()
    {
        if (stockTargetIsTake) inventory.RequestUnstockServerRpc(stockTarget.NetworkObject, stockZone);
        else
        {
            inventory.RequestStockServerRpc(stockTarget.NetworkObject, stockZone, stockOrient, cam.transform.forward);
            // Last product: the crate empties and goes away, so hide it until the server answers.
            if (inventory.HeldUnits.Value <= 1)
            {
                inventory.SetHandVisualHidden(true);
                placePendingUntil = Time.time + placeResponseTimeout;
                DestroyStockPreview();
            }
        }
    }

    private static string ItemName(int itemId) =>
        ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(itemId, out var def) ? def.displayName : "item";

    private void HandleInteract()
    {
        // Put a product back into the held crate (hold G to keep going).
        // With empty hands, G takes a product off into your hands (hold to keep taking).
        bool g = Repeating(putBackKey, ref gNextRepeat);
        if (g && stockTarget != null && putBackZone >= 0)
        {
            inventory.RequestUnstockServerRpc(stockTarget.NetworkObject, putBackZone);
            return;
        }
        if (g && stockTarget != null && stockTargetIsTake && stockZone >= 0 &&
            pushedCart == null && lookedAtCheckoutPart == null)
        {
            DoStockAction();
            return;
        }

        // Holding F keeps stocking (or taking off), a bit at a time, but only the same thing it
        // started doing: running out of crate doesn't turn into taking things back off.
        bool fPressed = Input.GetKeyDown(KeyCode.F);
        bool fRepeat = Repeating(KeyCode.F, ref fNextRepeat) && !fPressed;
        if (fPressed) fRepeatTakes = stockTargetIsTake;
        if (fRepeat)
        {
            if (lookedAtCounter != null) return;
            if (stockTarget != null && stockZone >= 0 && !stockTargetIsTake && !fRepeatTakes &&
                pushedCart == null && lookedAtCart == null && lookedAtDoor == null &&
                lookedAtMonitor == null && lookedAtSign == null)
                DoStockAction();
            return;
        }

        // Checkout: click (or F) the part you're looking at, with empty hands.
        // (F on a part with nothing to do right now, like the keypad with no customer: picks the counter up instead.)
        if (lookedAtCheckoutPart != null && (inventory.HeldItemId.Value == 0 || CanTopUpFrom(lookedAtCheckoutPart)) &&
            (Input.GetMouseButtonDown(0) ||
             (Input.GetKeyDown(KeyCode.F) && lookedAtCheckoutPart.Counter.PromptFor(lookedAtCheckoutPart, OwnerClientId) != null)))
        {
            lookedAtCheckoutPart.Counter.Click(lookedAtCheckoutPart);
            return;
        }

        HandleStockOrientation();

        // L: lock or unlock a door your store owns.
        if (Input.GetKeyDown(doorLockKey) && lookedAtDoor != null && lookedAtDoor.CanLock(OwnerClientId))
        {
            lookedAtDoor.RequestLockRpc();
            return;
        }

        // P: a mannequin's next pose.
        if (Input.GetKeyDown(poseKey) && lookedAtMannequin != null && lookedAtMannequin.CanPose(OwnerClientId))
        {
            lookedAtMannequin.NextPose();
            return;
        }

        // Q: put on the clothing in your hands.
        if (Input.GetKeyDown(wearKey) && PlayerBody.Local != null && WearPrompt() != null)
        {
            PlayerBody.Local.WearHeld(inventory.HeldItemId.Value, inventory.HeldPaint.Value);
            return;
        }

        if (!Input.GetKeyDown(KeyCode.F)) return;

        // Something broken and nothing else in front of you: report it (a help point).
        if (OnlyBrokenLooked)
        {
            if (lookedAtBrokenState == BreakManager.State.Broken && BreakManager.Instance != null) BreakManager.Instance.Report(lookedAtBroken);
            return;
        }

        // A customer and nothing else in front of you: stop them and check their bag (shoplifters).
        if (lookedAtCustomer != 0 && pushedCart == null && lookedAtCart == null && lookedAtDoor == null &&
            lookedAtCounter == null && lookedAtMonitor == null && lookedAtSign == null && lookedAtVote == null &&
            lookedAtBuy == null && lookedAtPickup == null && stockTarget == null && lookedAtStoreButton == null && lookedAtUsable == null &&
            CustomerManager.Instance != null)
        {
            // Parents looking for their lost child: F does nothing (no stopping them by mistake).
            if (CustomerManager.Instance.MarkOf(lookedAtCustomer) != CustomerManager.LostMark.Searching)
                CustomerManager.Instance.RequestStop(lookedAtCustomer);
            return;
        }

        // Carts: F lets go of the one you're pushing (and does nothing else), or starts pushing one.
        if (pushedCart != null)
        {
            pushedCart.RequestReleaseRpc();
            return;
        }
        if (lookedAtCart != null)
        {
            lookedAtCart.RequestPushRpc();
            return;
        }
        // Another store's cart left in the way: report it.
        if (lookedAtOtherCart != null && lookedAtPickup == null && lookedAtOtherCart.CanReport(OwnerClientId, out _))
        {
            Sfx.Play(Cue.Reported, lookedAtOtherCart.transform.position);
            lookedAtOtherCart.RequestReportRpc();
            return;
        }

        // Doors: F opens or closes (works with or without something in your hands).
        if (lookedAtDoor != null)
        {
            lookedAtDoor.RequestToggleRpc();
            return;
        }

        // Checkout: its parts are clicked (handled above); F on the counter itself picks it up like
        // anything else (the host refuses while a customer is at it).

        // The shop monitor opens the shop GUI for its store (local only; orders go through the host).
        if (lookedAtMonitor != null)
        {
            if (ShopUIController.Instance != null) ShopUIController.Instance.Open(lookedAtMonitor.GetPlot(), lookedAtMonitor, cam);
            else Debug.LogWarning("[PlayerInteractInput] No ShopUIController in the scene to open.");
            return;
        }

        // A mall vote kiosk's button: vote for that option (again to change your vote).
        if (lookedAtUsable != null)
        {
            lookedAtUsable.Use(OwnerClientId);
            return;
        }
        if (lookedAtStoreButton != null)
        {
            lookedAtStoreButton.Press(OwnerClientId);
            return;
        }
        if (lookedAtVote != null)
        {
            lookedAtVote.Press();
            return;
        }

        // Something for sale in another player's store: paid for straight away, into your hands.
        if (lookedAtBuy != null)
        {
            inventory.RequestBuyServerRpc(lookedAtBuy, lookedAtBuyZone);
            return;
        }

        // Buying a store from its for-sale wall works whether or not you're holding something.
        if (lookedAtSign != null)
        {
            if (MallManager.Instance != null)
                MallManager.Instance.RequestBuyFromSignServerRpc(lookedAtSign.Plot.PlotId);
            return;
        }

        // Stocking a shelf. Taking stock off is G only: F on a stocked shelf with empty hands does nothing
        // (not taking a product, and not picking the shelf up). An empty shelf is picked up as usual below.
        if (stockTarget != null && stockZone >= 0)
        {
            if (!stockTargetIsTake) DoStockAction();
            return;
        }

        if (inventory.HeldItemId.Value == 0)
        {
            if (Physics.Raycast(cam.transform.position, cam.transform.forward,
                out RaycastHit hit, interactRange, pickupMask))
            {
                var no = hit.collider.GetComponentInParent<NetworkObject>();
                var pickup = hit.collider.GetComponentInParent<ItemPickupNet>();

                if (no && pickup)
                    inventory.RequestPickupServerRpc(no);
            }
        }
        else if (lookedAtPickup != null && lookedAtPickup.IsSpawned)
            inventory.RequestPickupServerRpc(lookedAtPickup.NetworkObject); // tops up the held crate
        else
        {
            if (Physics.Raycast(cam.transform.position, cam.transform.forward,
                out RaycastHit hit, interactRange, interactMask))
            {
                var no = hit.collider.GetComponentInParent<NetworkObject>();
                var interactable = hit.collider.GetComponentInParent<InteractableNet>();

                if (no && interactable)
                    inventory.RequestUseOnServerRpc(no);
            }
        }
    }

    /* ========================= ROTATION ========================= */

    /// <summary>True while the placement preview is up.</summary>
    public bool IsPreviewing => ghostPreview != null;

    private void HandleRotation()
    {
        // Fine rotation while previewing: hold > to turn clockwise, < to turn counter-clockwise.
        // These are the , and . keys, so Shift isn't needed.
        if (IsPreviewing && !placingOnWall)
        {
            bool cw = Input.GetKey(KeyCode.Period); // >
            bool ccw = Input.GetKey(KeyCode.Comma);  // <
            float dir = (cw ? 1f : 0f) - (ccw ? 1f : 0f);
            if (dir != 0f)
                placeRotationY = Mathf.Repeat(placeRotationY + dir * fineRotateSpeed * Time.deltaTime, 360f);
        }

        // Tap R: jump to the next exact 90  step. After fine-tuning to e.g. 17 ,
        // a tap lands on 90 , so you can always get back to a clean right angle.
        if (Input.GetKeyDown(KeyCode.R))
        {
            // On a wall, R turns the item around (its other face outward) instead.
            if (IsPreviewing && placingOnWall) { wallFlip = !wallFlip; return; }

            float nextStep = (Mathf.Floor(placeRotationY / 90f + 0.001f) + 1f) * 90f;
            placeRotationY = Mathf.Repeat(nextStep, 360f);
        }
    }

    /* ========================= PLACEMENT ========================= */

    private int heldLogged = -1;
    private string problemLogged;

    private void HandlePlacement()
    {
        if (inventory.HeldItemId.Value != heldLogged)
        {
            heldLogged = inventory.HeldItemId.Value;
            if (heldLogged != 0) ItemDebug.Log($"Now holding {ItemDebug.Describe(heldLogged)}.");
        }
        if (inventory.HeldItemId.Value == 0)
        {
            // Just put down: a moment before shelves light up again (the item's on its way to everyone,
            // and whether it covers a shelf spot is only looked at again a moment later).
            if (placePendingUntil > 0f) stockQuietUntil = Time.time + 0.3f;
            DestroyGhost();
            previewActive = false;
            placePendingUntil = -1f;
            return;
        }

        bool placePending = Time.time < placePendingUntil;

        // Right-click toggles the preview on/off; Esc also cancels it.
        if (Input.GetMouseButtonDown(1) && !placePending)
        {
            previewActive = !previewActive;
            ItemDebug.Log($"Place preview {(previewActive ? "on" : "off")} for {ItemDebug.Describe(inventory.HeldItemId.Value)}.");
        }
        if (previewActive && UIState.TakeEscape())
            previewActive = false;

        bool previewing = previewActive;
        bool confirmPlace = Input.GetMouseButtonDown(0);

        if (previewing && !placePending)
        {
            UpdateGhostPreview();
            inventory.SetHandVisualHidden(false); // shown see-through (see Update), not hidden
        }
        else
        {
            DestroyGhost();
            // Cancelled (or server rejected the place): put the item back in hand.
            if (!placePending)
                inventory.SetHandVisualHidden(hideForStocking);
        }

        if (confirmPlace && previewing && ghostPreview == null)
            ItemDebug.Log("Click to place, but there's no preview (see the line above about the preview).");
        if (confirmPlace && ghostPreview != null)
        {
            if (!IsPlacementValid(ghostPreview))
            {
                ItemDebug.Log($"Can't place here: {PlacementProblem(ghostPreview)}.");
                return;
            }

            if (TryGetPlacementPose(out Vector3 pos, out Quaternion rot))
            {
                inventory.RequestPlaceServerRpc(pos, rot, placingOnWall, placingOnCart);
                DestroyGhost();
                previewActive = false;
                // Hidden so the item doesn't sit in the hand while the server confirms.
                inventory.SetHandVisualHidden(true);
                placePendingUntil = Time.time + placeResponseTimeout;
            }
        }
    }

    /* ========================= GHOST ========================= */

    private void UpdateGhostPreview()
    {
        // Work out the pose first: aiming at your cart switches the preview to the item's box.
        bool posed = TryGetPlacementPose(out Vector3 pos, out Quaternion rot);
        bool wantBox = (placingOnCart || placingBoxed) && cartBoxPrefab != null;
        if (ghostPreview != null && ghostIsBox != wantBox) DestroyGhost();

        if (ghostPreview == null)
            CreateGhost(wantBox ? cartBoxPrefab : null);

        if (ghostPreview == null) return;

        if (posed)
        {
            ghostPreview.transform.SetPositionAndRotation(pos, rot);
        }

        bool valid = IsPlacementValid(ghostPreview);
        UpdateGhostColor(valid);
        // Why it's red, once each time the reason changes.
        string problem = valid ? null : PlacementProblem(ghostPreview);
        if (problem != problemLogged)
        {
            problemLogged = problem;
            if (problem != null) ItemDebug.Log($"Preview red: {problem}" + (posed ? "" : " (no spot found under the crosshair)") + ".");
        }

        if (debugPlacement)
            DebugPlacement(ghostPreview.transform.position, ghostPreview.transform.rotation, valid);
    }

    private static readonly Dictionary<GameObject, GameObject> BoxGhostTemplates = new();
    private bool ghostIsBox;

    private void CreateGhost(GameObject boxPrefab = null)
    {
        if (!ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var def))
        {
            ItemDebug.Log($"No preview: {ItemDebug.Describe(inventory.HeldItemId.Value)}.");
            return;
        }

        GameObject prefab;
        if (boxPrefab != null)
        {
            if (!BoxGhostTemplates.TryGetValue(boxPrefab, out prefab) || prefab == null)
                BoxGhostTemplates[boxPrefab] = prefab = GhostBuilder.BuildTemplate(boxPrefab, validAlpha);
        }
        else prefab = def.GetGhostPrefab();
        if (prefab == null)
        {
            ItemDebug.Log($"No preview: couldn't build a ghost for {ItemDebug.Describe(def.id)}" +
                          (boxPrefab != null ? $" (as its box '{boxPrefab.name}')" : "") + ".");
            return;
        }
        ItemDebug.Log($"Preview made for {ItemDebug.Describe(def.id)}{(boxPrefab != null ? $" as its box '{boxPrefab.name}'" : "")}.");
        ghostIsBox = boxPrefab != null;

        ghostPreview = Instantiate(prefab);
        ghostPreview.SetActive(true);

        // Per-ghost material copies so tinting never touches the cached template.
        ghostMaterials.Clear();
        foreach (var r in ghostPreview.GetComponentsInChildren<Renderer>())
            foreach (var mat in r.materials)
                ghostMaterials.Add((mat, GhostBuilder.GetColor(mat)));

        ghostShownValid = null;
    }

    private void DestroyGhost()
    {
        if (ghostPreview == null) return;

        foreach (var (mat, _) in ghostMaterials)
            if (mat != null) Destroy(mat);
        ghostMaterials.Clear();

        Destroy(ghostPreview);
        ghostPreview = null;
        ghostShownValid = null;
    }

    /// <summary>
    /// Valid: the item's own colors, just transparent. Invalid: a light red wash.
    /// Only touches materials when validity actually changes.
    /// </summary>
    private void UpdateGhostColor(bool valid)
    {
        if (ghostShownValid == valid) return;
        ghostShownValid = valid;

        foreach (var (mat, original) in ghostMaterials)
        {
            if (mat == null) continue;

            Color c = valid ? original : Color.Lerp(original, invalidColor, invalidTintStrength);
            // Blocked ghosts fade out further, so "can't place" reads even when the
            // item's own color is close to the red tint.
            c.a = valid ? validAlpha : invalidAlpha;
            GhostBuilder.SetColor(mat, c);
        }
    }

    /* ========================= PLACEMENT LOGIC ========================= */

    // True while the preview is hung on a wall (wall items), so the fit test and the server know.
    private bool placingOnWall;
    // True while aiming at your own cart: the item goes on packed in its shipment box (if it has one).
    private bool placingOnCart;
    private bool placingBoxed; // a wall piece: it's set down in its box (see PlacementCheck.StaysBoxed)
    private GameObject cartBoxPrefab;
    private bool wallFlip; // R while on a wall: the other face outward

    /// <summary>Layers wall items hang on: the Wall Mask, or the "walls" layer if nothing's ticked.</summary>
    public int EffectiveWallMask => wallMask.value != 0 ? wallMask.value : PlacementCheck.DefaultWallMask;

    private bool TryGetPlacementPose(out Vector3 pos, out Quaternion rot)
    {
        placingOnWall = false;
        placingOnCart = false;
        placingBoxed = false;
        cartBoxPrefab = null;
        Vector3 rayStart = cam.transform.position + cam.transform.forward * 0.5f;

        Quaternion yaw = Quaternion.Euler(0f, placeRotationY, 0f);
        ItemDef def = null;
        if (ItemCatalog.Instance != null) ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out def);
        var mounting = PlacementCheck.GetMounting(def);
        bool boxed = PlacementCheck.StaysBoxed(def);

        if (Physics.Raycast(rayStart, cam.transform.forward,
            out RaycastHit hit, 5f, placementMask, QueryTriggerInteraction.Ignore))
        {
            // Out of a delivery box and aimed where deliveries go (or at the store it's for): it goes
            // back down in its box, the same rule the host uses.
            // (Checked a little above the floor too: the host checks the box's middle, and a dock's box may
            // start just above the floor, which made putting a box back work in some spots and not others.)
            Vector3 above = hit.point + Vector3.up * 0.25f;
            if (!boxed && inventory.HeldBoxed.Value && PlacementCheck.CartBoxOf(def) != null &&
                (MallManager.IsDeliveryArea(hit.point) || MallManager.IsDeliveryArea(above) ||
                 MallManager.IsDeliveringTo(OwnerClientId, inventory.HeldFromTeam.Value, transform.position, hit.point)))
                boxed = true;

            // Wall items aimed at a wall hang on it: upright, thinnest side against the wall. R turns
            // them around.
            if (!boxed && mounting != ItemPickupNet.Mounting.Floor && PlacementCheck.IsWallNormal(hit.normal) &&
                PlacementCheck.IsWallLayer(hit.collider, EffectiveWallMask))
            {
                PlacementCheck.WallPose(def, hit.point, hit.normal, wallFlip, out pos, out rot);
                placingOnWall = true;
                return true;
            }

            // Your own cart: the item goes on as its shipment box, sitting on what was aimed at.
            var cart = hit.collider.GetComponentInParent<CartNet>();
            if (cart == null) cart = CartNet.FindCartAt(hit.point + Vector3.up * 0.02f);
            // Aimed at the side of something on the cart: onto the cart beside it, not the floor.
            if (cart != null && cart.CanUse(OwnerClientId) && hit.normal.y < 0.7f &&
                TryCartBeside(def, cart, hit, out RaycastHit besideOnCart)) hit = besideOnCart;
            if (cart != null && cart.CanUse(OwnerClientId) && hit.normal.y >= 0.7f)
            {
                placingOnCart = true;
                // Square to the cart: its sides line up with the cart's, and R turns it in quarter turns
                // from there (fine < > turning is ignored on a cart).
                float quarter = Mathf.Round(placeRotationY / 90f) * 90f;
                yaw = Quaternion.Euler(0f, cart.Yaw + quarter, 0f);
                var box = PlacementCheck.CartBoxOf(def);
                if (box != null)
                {
                    cartBoxPrefab = box.gameObject;
                    rot = yaw;
                    pos = hit.point + rot * Vector3.up * PlacementCheck.PivotHeightAboveBase(cartBoxPrefab);
                    return true;
                }
            }

            // A wall piece goes down in its box, standing on what was aimed at.
            if (boxed)
            {
                placingBoxed = true;
                cartBoxPrefab = PlacementCheck.CartBoxOf(def).gameObject;
                rot = yaw;
                pos = hit.point + rot * Vector3.up * PlacementCheck.PivotHeightAboveBase(cartBoxPrefab);
                return true;
            }

            pos = hit.point;

            // Items always stand upright on their bottom (the way their prefab stands, e.g. a Blender
            // model's -90 on X), turned only by R / < >. Aiming at the side of something (a shelf, a
            // wall) puts the item on the floor right next to it, instead of leaving it hanging off
            // that side.
            rot = PlacementCheck.Upright(def, yaw);
            if (hit.normal.y < 0.7f && def != null && TryFloorBeside(def, hit, rot, out Vector3 beside))
                pos = beside;
        }
        else if (boxed)
        {
            placingBoxed = true;
            cartBoxPrefab = PlacementCheck.CartBoxOf(def).gameObject;
            pos = cam.transform.position + cam.transform.forward * 2f;
            rot = yaw;
            return true;
        }
        else
        {
            pos = cam.transform.position + cam.transform.forward * 2f;
            rot = PlacementCheck.Upright(def, yaw);
        }

        // Sit the item on the surface by its measured bottom, not its pivot,
        // so models with a centered pivot don't sink halfway into the floor.
        if (def != null) pos += Vector3.up * PlacementCheck.PivotHeightAboveBase(def, rot);

        return true;
    }

    /// <summary>
    /// The side of something riding a cart was aimed at: the top of whatever's just beside it on the same
    /// cart (its bed, or a box lower down), far enough out for the shipment box to fit.
    /// </summary>
    private bool TryCartBeside(ItemDef def, CartNet cart, RaycastHit side, out RaycastHit top)
    {
        top = default;
        var box = PlacementCheck.CartBoxOf(def);
        var rider = side.collider.GetComponentInParent<ItemPickupNet>();
        if (box == null || rider == null || !rider.IsOnCart) return false;
        Vector3 n = side.normal;
        n.y = 0f;
        if (n.sqrMagnitude < 1e-6f) return false;
        n.Normalize();

        // How far the box reaches toward the side, squared to the cart (as it'll be placed).
        var shape = ShipmentPacker.GetBox(box.gameObject);
        Quaternion rot = Quaternion.Euler(0f, cart.Yaw + Mathf.Round(placeRotationY / 90f) * 90f, 0f);
        float reach = Mathf.Abs(Vector3.Dot(rot * Vector3.right, n)) * shape.half.x +
                      Mathf.Abs(Vector3.Dot(rot * Vector3.forward, n)) * shape.half.z;
        Vector3 probe = side.point + n * (reach + 0.03f) + Vector3.up * 0.05f;
        if (!Physics.Raycast(probe, Vector3.down, out top, 3f, placementMask, QueryTriggerInteraction.Ignore) ||
            top.normal.y < 0.7f) return false;
        var under = top.collider.GetComponentInParent<CartNet>();
        if (under == null) under = CartNet.FindCartAt(top.point + Vector3.up * 0.02f);
        if (under != cart) return false; // past the cart's edge: let it go where it would have
        // The box's middle (not its pivot) goes out from the side.
        Vector3 off = rot * shape.pivotOffset;
        off.y = 0f;
        top.point -= off;
        return true;
    }

    /// <summary>The floor just in front of a side that was aimed at, far enough out for the item to fit.</summary>
    private bool TryFloorBeside(ItemDef def, RaycastHit side, Quaternion rot, out Vector3 floor)
    {
        floor = default;
        Vector3 n = side.normal;
        n.y = 0f;
        if (n.sqrMagnitude < 1e-6f) return false;
        n.Normalize();

        // How far the item reaches toward the side, turned the way it'll be placed.
        PlacementCheck.TurnedBox(def.LocalBounds, def.worldNetworkPrefab.transform.localScale, rot,
                                 out Vector3 centerOffset, out Vector3 e);
        float reach = Mathf.Abs(n.x) * e.x + Mathf.Abs(n.z) * e.z;
        centerOffset.y = 0f;

        Vector3 probe = side.point + n * (reach + 0.03f) + Vector3.up * 0.05f;
        if (!Physics.Raycast(probe, Vector3.down, out RaycastHit down, 5f, placementMask, QueryTriggerInteraction.Ignore) ||
            down.normal.y < 0.7f) return false;

        floor = down.point - centerOffset; // the item's middle (not its pivot) goes out from the side
        return true;
    }

    /* ========================= DEBUG ========================= */

    private float nextDebugLogTime;

    /// <summary>
    /// Draws the fit-test box (Scene view, or Game view with Gizmos on) and, once a second,
    /// logs every collider inside it and whether the fit test counts it.
    /// </summary>
    private void DebugPlacement(Vector3 pos, Quaternion rot, bool valid)
    {
        if (!ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var def)) return;

        if (!PlacementCheck.GetTestBox(def, pos, rot, out Vector3 center, out Vector3 half))
        {
            if (Time.time >= nextDebugLogTime)
            {
                nextDebugLogTime = Time.time + 1f;
                Debug.LogWarning($"[Placement] '{def.displayName}' has no measurable size " +
                                 "(no colliders or meshes found on its world prefab).", this);
            }
            return;
        }

        DrawBox(center, half, rot, valid ? Color.green : Color.red);

        if (Time.time < nextDebugLogTime) return;
        nextDebugLogTime = Time.time + 1f;

        int ground = LayerMask.NameToLayer("Ground");
        var all = Physics.OverlapBox(center, half, rot, ~0, QueryTriggerInteraction.Collide);

        var sb = new System.Text.StringBuilder();
        sb.Append($"[Placement] '{def.displayName}' valid={valid}, box size={(half * 2f):F2}, ")
          .Append($"overlapping {all.Length} collider(s):");

        foreach (var c in all)
        {
            int layer = c.gameObject.layer;
            bool inMask = (placementBlockingMask.value & (1 << layer)) != 0;

            string verdict =
                c.isTrigger ? "IGNORED (trigger)" :
                layer == ground ? "IGNORED (Ground layer never blocks)" :
                !inMask ? "IGNORED (layer not in Placement Blocking Mask)" :
                                   "BLOCKS";

            sb.Append($"\n  - '{c.name}' (root '{c.transform.root.name}') layer '{LayerMask.LayerToName(layer)}' -> {verdict}");
        }

        Debug.Log(sb.ToString(), this);
    }

    private static void DrawBox(Vector3 c, Vector3 h, Quaternion r, Color col)
    {
        Vector3 P(float x, float y, float z) => c + r * new Vector3(h.x * x, h.y * y, h.z * z);

        Vector3[] p =
        {
            P(-1,-1,-1), P( 1,-1,-1), P( 1,-1, 1), P(-1,-1, 1),
            P(-1, 1,-1), P( 1, 1,-1), P( 1, 1, 1), P(-1, 1, 1),
        };
        for (int i = 0; i < 4; i++)
        {
            Debug.DrawLine(p[i], p[(i + 1) % 4], col); // bottom
            Debug.DrawLine(p[i + 4], p[(i + 1) % 4 + 4], col); // top
            Debug.DrawLine(p[i], p[i + 4], col); // sides
        }
    }

    // Set down in your dock storage but partly outside it (the whole base has to be in it).
    private bool StickingOutOfStorage(GameObject ghost)
    {
        if (placingOnCart || ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var def)) return false;
        var box = placingBoxed && cartBoxPrefab != null ? cartBoxPrefab : null;
        return MallManager.SticksOutOfDockStorage(OwnerClientId, def, box, ghost.transform.position, ghost.transform.rotation);
    }

    // The first rule IsPlacementValid fails, in words (for logs).
    private string PlacementProblem(GameObject ghost)
    {
        if (ghost == null) return "no preview";
        Vector3 at = ghost.transform.position;
        bool dropOff = MallManager.IsDeliveringTo(OwnerClientId, inventory.HeldFromTeam.Value, transform.position, at);
        if (!dropOff && !MallManager.CanPickupOrPlace(OwnerClientId, transform.position, at)) return "store rules (not your store)";
        if (!dropOff && MallManager.IsOthersShipmentArea(OwnerClientId, at)) return "another store's shipment area";
        if (MallManager.IsInTruck(at)) return "in a delivery truck (things only come out)";
        if (!placingOnCart && MallManager.IsOnCheckoutCounter(at)) return "on a checkout counter";
        if (!placingOnWall && !placingOnCart && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var noStack) &&
            PlacementCheck.StacksOnSame(noStack, at, ghost.transform.rotation)) return "No Stacking: not on top of another one";
        if (MallManager.IsNoPlaceZone(OwnerClientId, at, inventory.HeldFromTeam.Value)) return "no-place zone (docks: only your store's dock storage or a cart)";
        if (StickingOutOfStorage(ghost)) return "hanging out of your dock storage";
        if ((placingOnCart || placingBoxed) && cartBoxPrefab != null)
            return FitsBoxAt(cartBoxPrefab, at, ghost.transform.rotation) ? "ok" : $"its box '{cartBoxPrefab.name}' doesn't fit";
        int id = inventory.HeldItemId.Value;
        if (!placingOnWall && !placingOnCart && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(id, out var def) &&
            PlacementCheck.GetMounting(def) == ItemPickupNet.Mounting.Wall) return "wall-only item not aimed at a wall";
        if (FitsAt(id, at, ghost.transform.rotation, placingOnWall)) return "ok";
        if (!placingOnWall && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(id, out var held))
        {
            int ground = LayerMask.NameToLayer("Ground");
            int blocking = placementBlockingMask.value;
            if (ground >= 0) blocking &= ~(1 << ground);
            return PlacementCheck.WhyNotFits(held, at, ghost.transform.rotation, blocking, placementMask);
        }
        return "blocked or no support on the wall (turn on Debug Placement for the boxes)";
    }

    private bool IsPlacementValid(GameObject ghost)
    {
        if (ghost == null) return false;

        // Same store rule the server applies, so the ghost goes red before you even click (dropping
        // another team's delivery off in their store is allowed).
        bool dropOff = MallManager.IsDeliveringTo(OwnerClientId, inventory.HeldFromTeam.Value, transform.position, ghost.transform.position);
        if (!dropOff && !MallManager.CanPickupOrPlace(OwnerClientId, transform.position, ghost.transform.position))
            return false;
        if (!dropOff && MallManager.IsOthersShipmentArea(OwnerClientId, ghost.transform.position))
            return false;
        if (MallManager.IsNoPlaceZone(OwnerClientId, ghost.transform.position, inventory.HeldFromTeam.Value)) // the docks: only your dock storage (or a cart)
            return false;
        if (StickingOutOfStorage(ghost)) return false; // all of it in your dock storage, not just where it's aimed
        if (MallManager.IsInTruck(ghost.transform.position)) return false; // trucks: things only come out
        if (!placingOnCart && MallManager.IsOnCheckoutCounter(ghost.transform.position)) return false; // not on the counter

        // Packed into its box on your cart, or a wall piece in its box.
        if ((placingOnCart || placingBoxed) && cartBoxPrefab != null)
            return FitsBoxAt(cartBoxPrefab, ghost.transform.position, ghost.transform.rotation);

        // A wall-only item has to be aimed at a wall (or go on a cart).
        if (!placingOnWall && !placingOnCart && ItemCatalog.Instance != null &&
            ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var def) &&
            PlacementCheck.GetMounting(def) == ItemPickupNet.Mounting.Wall)
            return false;
        // No Stacking: not on top of one of itself.
        if (!placingOnWall && !placingOnCart && ItemCatalog.Instance != null && ItemCatalog.Instance.TryGet(inventory.HeldItemId.Value, out var held2) &&
            PlacementCheck.StacksOnSame(held2, ghost.transform.position, ghost.transform.rotation))
            return false;

        return FitsAt(inventory.HeldItemId.Value, ghost.transform.position, ghost.transform.rotation, placingOnWall);
    }

    /// <summary>
    /// Fit test using this player's placement layers. Called on the owner for the preview
    /// and on the server before spawning (see PlayerInventoryNet.RequestPlaceServerRpc).
    /// </summary>
    /// <summary>Fit test for a shipment box set down on a cart (owner preview and server).</summary>
    public bool FitsBoxAt(GameObject boxPrefab, Vector3 position, Quaternion rotation)
    {
        int ground = LayerMask.NameToLayer("Ground");
        int blocking = placementBlockingMask.value;
        if (ground >= 0) blocking &= ~(1 << ground);
        if (!PlacementCheck.FitsPrefab(boxPrefab, position, rotation, blocking, placementMask)) return false;
        // On the floor (not a cart): not in the store's last clear doorway either.
        Vector3 center = PlacementCheck.PrefabCenter(boxPrefab, position, rotation);
        if (CartNet.FindCartAt(center) != null) return true;
        var shape = ShipmentPacker.GetBox(boxPrefab);
        return !PlacementCheck.BlocksLastDoorway(center, shape.half, rotation, null);
    }

    public bool FitsAt(int itemId, Vector3 position, Quaternion rotation, bool onWall = false)
    {
        if (ItemCatalog.Instance == null || !ItemCatalog.Instance.TryGet(itemId, out var def))
            return false;

        // The floor must never count as "in the way", even if it's ticked in the blocking mask.
        int ground = LayerMask.NameToLayer("Ground");
        int blocking = placementBlockingMask.value;
        if (ground >= 0) blocking &= ~(1 << ground);

        return onWall
            ? PlacementCheck.FitsOnWall(def, position, rotation, blocking, EffectiveWallMask)
            : PlacementCheck.Fits(def, position, rotation, blocking, placementMask);
    }
}