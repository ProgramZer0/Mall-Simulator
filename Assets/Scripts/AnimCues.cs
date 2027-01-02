using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>Every animation the game asks for. Mapped to Animator parameters in AnimCues.</summary>
public enum AnimCue
{
    None = 0,
    // Player: moments (Triggers)
    PickUp, PutDown, Stock, TakeStock, Paint, Scan, PriceScan,
    // Player: states (Bools), kept up to date on every machine
    Holding, CarryingCrate, PushingCart, UsingPhone,
    // Customers: moments (Triggers; Browse is a Bool: on the whole time they look at a shelf or vendor cart)
    Browse, TakeItem, Pay, ReactHappy, ReactUnhappy,
    // Customers: states (Bools)
    Running, Lost,
    // Added later (kept at the end so filled-in slots keep their place)
    Asking,          // customer (Bool): waiting by a player to ask the way (a wave, a hand up)
    CarryingPackage, // customer (Bool): the delivery guy holding the package in both hands
    HandOver,        // customer (Trigger): the delivery guy handing the package over
    Riding,          // customer (Bool): standing on an escalator
    Point,           // player (Trigger): pointing a customer the way
    HoldingTool,     // player (Bool): the paint brush or price scanner out
    Crouching,       // player (Bool): crouched (kept up to date on every machine)
    Sitting,         // customer (Bool): sitting on a bench (a Seat MallSpot)
    Talking,         // customer (Bool): a group stopped in the hallway chatting
    PushingStroller, // customer (Bool): a parent pushing a stroller
    Happy,           // customer (Bool): pleased with the last store (a while after leaving it)
    Unhappy,         // customer (Bool): put out by the last store
}

/// <summary>
/// Animation hooks: put it on the player prefab, or a customer look prefab, next to (or above) its
/// Animator. Each cue has a slot with the Animator parameter it sets: a Trigger fires for moments
/// (Stock, Paint, Pay...), a Bool is set for states (Holding, Pushing Cart, Running...). The parameter's
/// type in the Animator decides which. Left empty, or not in the Animator: nothing happens, so models
/// without those animations are fine. Walking: a float "Speed" (m/s) is set for you when the Animator
/// has one.
///
/// On a player it also keeps Holding, Carrying Crate and Pushing Cart up to date on every machine from
/// what's already synced (what they hold, the cart they push). Other cues come from the game
/// (Sfx.ForAll for players, CustomerManager for customers).
/// </summary>
public class AnimCues : MonoBehaviour
{
    [Serializable]
    public class Slot
    {
        [HideInInspector] public string name;
        public AnimCue cue;
        [Tooltip("The Animator parameter (Trigger or Bool). Empty: nothing.")]
        public string parameter;
    }

    [SerializeField] private Animator animator;
    [SerializeField] private Slot[] slots = Array.Empty<Slot>();
    [Tooltip("Set a float \"Speed\" (m/s) from how it moves, when the Animator has one (customers already do this).")]
    [SerializeField] private bool setSpeed = true;
    [Tooltip("Also set, when the Animator has them: \"MoveX\" (m/s sideways, right +), \"MoveZ\" (m/s forward, back -) " +
             "for a 2D strafe blend, and \"Turn\" (degrees/s turning, right +) for turn-in-place clips.")]
    [SerializeField] private bool setDirection = true;

    [Header("Head look (players, Humanoid)")]
    [Tooltip("The head (and a little of the chest) turns to where the player's looking: up, down, and side to side " +
             "when free-looking. Needs a Humanoid avatar and IK Pass ticked on the base layer in the Animator.")]
    [SerializeField] private bool headLook = true;
    [SerializeField, Range(0f, 1f)] private float headWeight = 1f;
    [SerializeField, Range(0f, 1f)] private float bodyWeight = 0.25f;
    [Tooltip("Limits how far the head turns: 0 = as far as the look goes, 0.5 = half way (about 90°), 1 = not at all.")]
    [SerializeField, Range(0f, 1f)] private float clamp = 0.5f;

    [Header("Body turn (players)")]
    [Tooltip("The body model lags behind where the player looks (the head turns first, see Head Look): standing " +
             "still it only turns once the look's this far round (degrees), then turns all the way (the Turn float).")]
    [SerializeField] private bool bodyTurn = true;
    [SerializeField, Range(10f, 120f)] private float standingTurnAt = 65f;
    [Tooltip("How fast the body turns round standing still (degrees/s).")]
    [SerializeField, Min(30f)] private float standingTurnSpeed = 280f;
    [Tooltip("Walking: the body follows the look this quickly (higher = tighter), never more than Walk Lag behind.")]
    [SerializeField, Min(0.5f)] private float walkFollow = 4f;
    [SerializeField, Range(0f, 90f)] private float walkLag = 30f;
    [Tooltip("Running (faster than Run Above, m/s): tighter still.")]
    [SerializeField, Min(0.5f)] private float runFollow = 10f;
    [SerializeField, Range(0f, 90f)] private float runLag = 10f;
    [SerializeField, Min(0.5f)] private float runAbove = 5.5f;

    public float StandingTurnAt => standingTurnAt;
    public float StandingTurnSpeed => standingTurnSpeed;
    public float WalkFollow => walkFollow;
    public float WalkLag => walkLag;
    public float RunFollow => runFollow;
    public float RunLag => runLag;
    public float RunAbove => runAbove;

    public float HeadWeight => headWeight;
    public float BodyWeight => bodyWeight;
    public float Clamp => clamp;

    private readonly Dictionary<AnimCue, (int hash, AnimatorControllerParameterType type)> map = new();
    private bool hasSpeed;
    private static readonly int SpeedId = Animator.StringToHash("Speed");
    private static readonly int MoveXId = Animator.StringToHash("MoveX"), MoveZId = Animator.StringToHash("MoveZ"), TurnId = Animator.StringToHash("Turn");
    private bool hasMoveX, hasMoveZ, hasTurn;
    private float moveX, moveZ, turn, lastYaw;
    private Vector3 lastPos;
    private float speed;
    private PlayerInventoryNet inventory; // a player: its synced states
    private PlayerController3D controller; // ...and its crouch
    private bool[] states;

    private void Awake()
    {
        if (animator == null) animator = GetComponentInChildren<Animator>();
        inventory = GetComponentInParent<PlayerInventoryNet>();
        controller = GetComponentInParent<PlayerController3D>();
        lastYaw = animator != null ? animator.transform.eulerAngles.y : transform.eulerAngles.y;
        // Head look runs in the Animator's IK pass, on the Animator's own object.
        if (headLook && controller != null && animator != null && animator.isHuman && !animator.TryGetComponent<HeadLookIK>(out _))
            animator.gameObject.AddComponent<HeadLookIK>().Set(this);
        if (bodyTurn && controller != null && animator != null && !animator.TryGetComponent<BodyTurn>(out _))
            animator.gameObject.AddComponent<BodyTurn>().Set(this);
        AddHands();
        states = new bool[Enum.GetValues(typeof(AnimCue)).Length];
        Map();
        lastPos = transform.position;
    }

    private void Map()
    {
        map.Clear();
        hasSpeed = false;
        hasMoveX = hasMoveZ = hasTurn = false;
        if (animator == null || animator.runtimeAnimatorController == null) return;
        var types = new Dictionary<int, AnimatorControllerParameterType>();
        foreach (var p in animator.parameters)
        {
            types[p.nameHash] = p.type;
            if (p.nameHash == SpeedId && p.type == AnimatorControllerParameterType.Float) hasSpeed = setSpeed;
            if (p.type == AnimatorControllerParameterType.Float && setDirection)
            {
                if (p.nameHash == MoveXId) hasMoveX = true;
                if (p.nameHash == MoveZId) hasMoveZ = true;
                if (p.nameHash == TurnId) hasTurn = true;
            }
        }
        foreach (var s in slots)
        {
            if (s == null || s.cue == AnimCue.None || string.IsNullOrWhiteSpace(s.parameter)) continue;
            int h = Animator.StringToHash(s.parameter.Trim());
            if (types.TryGetValue(h, out var t)) map[s.cue] = (h, t);
        }
    }

    // One slot per cue (the parameter defaults to the cue's name), keeping what's filled in.
    private void OnValidate()
    {
        var old = new Dictionary<AnimCue, Slot>();
        if (slots != null) foreach (var s in slots) if (s != null && !old.ContainsKey(s.cue)) old[s.cue] = s;
        var list = new List<Slot>();
        foreach (AnimCue c in Enum.GetValues(typeof(AnimCue)))
        {
            if (c == AnimCue.None) continue;
            if (!old.TryGetValue(c, out var s)) s = new Slot { cue = c, parameter = c.ToString() };
            s.name = c.ToString();
            list.Add(s);
        }
        slots = list.ToArray();
    }

    /// <summary>
    /// Drive another Animator (the player switched body): its parameters mapped, head look and body turn added to
    /// it, and every state that's on (Bools) set on it too.
    /// </summary>
    // Hands on the cart's handle while pushing one (IK, on the Animator's own object): on every body's Animator.
    private void AddHands()
    {
        if (inventory == null || animator == null || !animator.isHuman || animator.TryGetComponent<HandsOnHandle>(out _)) return;
        var hands = animator.gameObject.AddComponent<HandsOnHandle>();
        hands.Source = () =>
        {
            if (inventory == null || !inventory.IsSpawned) return null;
            var cart = CartNet.GetPushedBy(inventory.OwnerClientId);
            return cart != null && cart.TryGrips(out var g) ? g : null;
        };
    }

    public void UseAnimator(Animator a)
    {
        if (a == null || a == animator) return;
        animator = a;
        if (headLook && controller != null && animator.isHuman && !animator.TryGetComponent<HeadLookIK>(out _))
            animator.gameObject.AddComponent<HeadLookIK>().Set(this);
        if (bodyTurn && controller != null && !animator.TryGetComponent<BodyTurn>(out _))
            animator.gameObject.AddComponent<BodyTurn>().Set(this);
        AddHands();
        Map();
        lastYaw = animator.transform.eulerAngles.y;
        if (states == null) return;
        for (int i = 0; i < states.Length; i++)
            if (states[i] && map.TryGetValue((AnimCue)i, out var p) && p.type == AnimatorControllerParameterType.Bool)
                animator.SetBool(p.hash, true);
    }

    /// <summary>A moment (Trigger) or a state turned on (Bool).</summary>
    public void Fire(AnimCue cue, bool on = true)
    {
        if (cue == AnimCue.None) return;
        if ((int)cue < states.Length) states[(int)cue] = on;
        if (animator == null || !map.TryGetValue(cue, out var p)) return;
        switch (p.type)
        {
            case AnimatorControllerParameterType.Trigger: if (on) animator.SetTrigger(p.hash); break;
            case AnimatorControllerParameterType.Bool: animator.SetBool(p.hash, on); break;
            case AnimatorControllerParameterType.Float: animator.SetFloat(p.hash, on ? 1f : 0f); break;
            case AnimatorControllerParameterType.Int: animator.SetInteger(p.hash, on ? 1 : 0); break;
        }
    }

    /// <summary>The AnimCues on (or above, or under) an object, if any: fire a cue on it.</summary>
    public static void Fire(GameObject on, AnimCue cue, bool state = true)
    {
        if (on == null || cue == AnimCue.None) return;
        var a = on.GetComponentInChildren<AnimCues>();
        if (a == null) a = on.GetComponentInParent<AnimCues>();
        if (a != null) a.Fire(cue, state);
    }

    private void Update() => Step(Time.deltaTime);

    /// <summary>
    /// This frame's movement into the Animator (and a player's states). Its own Update calls it; a customer's is
    /// switched off and the CustomerManager calls this in its one loop instead (hundreds of Updates cost more).
    /// </summary>
    public void Step(float dt)
    {
        if (hasSpeed && dt > 0f)
        {
            Vector3 d = transform.position - lastPos;
            d.y = 0f;
            float now = d.magnitude / dt;
            if (now > 20f) now = 0f; // a teleport, not walking
            speed = Mathf.Lerp(speed, now, 1f - Mathf.Exp(-10f * dt));
            animator.SetFloat(SpeedId, speed);
        }
        if ((hasMoveX || hasMoveZ || hasTurn) && dt > 0f && animator != null)
        {
            // Movement in its own frame (right +, forward +), and how fast it's turning.
            Vector3 d = transform.position - lastPos;
            d.y = 0f;
            Transform body = animator.transform; // the body model (it can lag behind the player's look)
            Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, body.eulerAngles.y, 0f)) * (d / dt);
            if (local.magnitude > 20f) local = Vector3.zero; // a teleport
            float k = 1f - Mathf.Exp(-10f * dt);
            moveX = Mathf.Lerp(moveX, local.x, k);
            moveZ = Mathf.Lerp(moveZ, local.z, k);
            float yaw = body.eulerAngles.y;
            float rate = Mathf.DeltaAngle(lastYaw, yaw) / dt;
            lastYaw = yaw;
            turn = Mathf.Lerp(turn, Mathf.Clamp(rate, -720f, 720f), k);
            if (hasMoveX) animator.SetFloat(MoveXId, moveX);
            if (hasMoveZ) animator.SetFloat(MoveZId, moveZ);
            if (hasTurn) animator.SetFloat(TurnId, turn);
        }
        lastPos = transform.position;

        // A player: states from what's synced.
        if (inventory != null && inventory.IsSpawned)
        {
            int held = inventory.HeldItemId.Value;
            SetState(AnimCue.Holding, held != 0);
            if (controller != null) SetState(AnimCue.Crouching, controller.IsCrouching);
            SetState(AnimCue.CarryingCrate, held != 0 && StockContainer.IsStockCrate(held));
            SetState(AnimCue.PushingCart, CartNet.GetPushedBy(inventory.OwnerClientId) != null);
        }
    }

    private void SetState(AnimCue cue, bool on)
    {
        if (states[(int)cue] == on) return;
        Fire(cue, on);
    }
}

/// <summary>
/// Added by AnimCues to a player's Animator: turns the head (and a little of the chest) to where the
/// player's looking, from their synced look angles. Needs IK Pass on the Animator's base layer.
/// </summary>
public class HeadLookIK : MonoBehaviour
{
    private AnimCues cues;
    private Animator animator;
    private PlayerController3D controller;
    private float weight;

    public void Set(AnimCues owner) => cues = owner;

    private void Awake()
    {
        animator = GetComponent<Animator>();
        controller = GetComponentInParent<PlayerController3D>();
    }

    private float since;
    private bool called, warned;

    // No IK pass ticked on any layer, OnAnimatorIK never comes: say so once.
    private void Update()
    {
        if (called || warned) return;
        since += Time.deltaTime;
        if (since < 3f) return;
        warned = true;
        Debug.LogWarning($"[HeadLookIK] The head can't turn on '{name}': tick IK Pass on a layer in its Animator " +
                         "Controller (the top layer that moves the head, so later layers don't undo it).", this);
    }

    // Any layer with IK Pass ticked (each layer's pass sets it for that layer).
    private void OnAnimatorIK(int layerIndex)
    {
        called = true;
        if (cues == null || controller == null || animator == null) return;
        // Your own player: no head look. Your head's hidden anyway, and bending the chest down as you look down
        // would push your shoulders up into the camera. Everyone else sees yours turn.
        if (controller.IsOwner) { animator.SetLookAtWeight(0f); return; }
        var head = animator.GetBoneTransform(HumanBodyBones.Head);
        if (head == null) return;
        weight = Mathf.MoveTowards(weight, 1f, Time.deltaTime * 4f); // faded in (no snap on spawn)
        Quaternion look = Quaternion.Euler(0f, controller.transform.eulerAngles.y, 0f) *
                          Quaternion.Euler(controller.LookPitch, controller.LookYaw, 0f);
        animator.SetLookAtWeight(weight, cues.BodyWeight, cues.HeadWeight, 0f, cues.Clamp);
        animator.SetLookAtPosition(head.position + look * Vector3.forward * 5f);
    }
}
