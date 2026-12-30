using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Where a delivery truck parks at a loading dock. Put it on the dock floor where the back of the truck
/// should stop, its blue arrow (Z) pointing out of the dock (the way the truck drives off). It belongs to the
/// LoadingDockZone it's in (Dock, if not set); any store whose shipment spots are in that dock can have its
/// trucks park here (one truck per store at a time).
///
/// Door (optional): the dock's rolling door for this bay (a plain model with a collider, no NetworkObject or
/// DoorNet). Shut until the truck parked here is opened: its team presses F on the door (or the truck), it
/// rolls up by Door Open Offset (its own space), and comes down when the truck leaves. Door sounds optional.
///
/// Light: a lamp over the bay inside the dock, green while a truck is parked here, red when there's none (made by
/// itself over the door; Light Point to put it somewhere else).
/// </summary>
public class TruckBay : MonoBehaviour, IPlayerUsable
{
    public static readonly List<TruckBay> All = new();

    [Header("Dock door (optional)")]
    [SerializeField] private Transform door;
    [SerializeField] private Vector3 doorOpenOffset = new(0f, 2.6f, 0f);
    [SerializeField, Min(0.05f)] private float doorSeconds = 1.5f;
    [Tooltip("Once as it starts to roll up, and as it starts to come down.")]
    [SerializeField] private AudioClip doorOpenSound, doorCloseSound;
    [Tooltip("Plays while it's moving (the rattle).")]
    [SerializeField] private AudioClip doorMovingLoop;
    [SerializeField, Range(0f, 1f)] private float doorVolume = 0.8f;

    /// <summary>How long its door takes to open or shut.</summary>
    public float DoorSeconds => door != null ? doorSeconds : 0f;

    private Vector3 doorClosedPos;
    private float doorT;
    private bool doorWasOpen;
    private AudioSource doorAudio, doorLoop;

    [Tooltip("Someone this close (meters) to the shut door's space counts as standing in the doorway: the door " +
             "won't come down on them (it goes back up, as if they were in the truck).")]
    [SerializeField, Min(0f)] private float doorwayMargin = 0.8f;

    private Bounds doorwayBounds;
    private bool hasDoorway;

    /// <summary>Is this point in the doorway, where the dock door comes down (with Doorway Margin)?</summary>
    public bool DoorwayContains(Vector3 p) => hasDoorway && doorwayBounds.Contains(p);

    private void Awake()
    {
        if (door == null) return;
        doorClosedPos = door.localPosition;
        // The shut door's space, from floor to its top, grown by Doorway Margin across and through it.
        bool any = false;
        foreach (var r in door.GetComponentsInChildren<Renderer>())
        {
            if (!any) { doorwayBounds = r.bounds; any = true; } else doorwayBounds.Encapsulate(r.bounds);
        }
        if (!any) foreach (var c in door.GetComponentsInChildren<Collider>())
        {
            if (!any) { doorwayBounds = c.bounds; any = true; } else doorwayBounds.Encapsulate(c.bounds);
        }
        if (any)
        {
            doorwayBounds.Expand(new Vector3(doorwayMargin * 2f, 0.4f, doorwayMargin * 2f));
            hasDoorway = true;
        }
        // F on the door itself (it may not be under the bay).
        if (!door.IsChildOf(transform) && !door.TryGetComponent<TruckBayDoor>(out _)) door.gameObject.AddComponent<TruckBayDoor>().bay = this;
    }

    /// <summary>The truck parked at (or driving in or out of) this bay, if any.</summary>
    public DeliveryTruck Truck
    {
        get
        {
            int i = Index;
            foreach (var t in DeliveryTruck.All) if (t != null && t.BayIndex == i) return t;
            return null;
        }
    }

    public string Prompt(ulong clientId) { var t = Truck; return t != null ? t.Prompt(clientId) : null; }

    public void Use(ulong clientId) { var t = Truck; if (t != null) t.Use(clientId); }

    // Every machine moves the door from the truck's synced door state (no networking of its own).
    private void Update()
    {
        UpdateLamp();
        if (door == null) return;
        var t = Truck;
        bool open = t != null && t.DoorOpen;
        if (open != doorWasOpen)
        {
            doorWasOpen = open;
            var clip = open ? doorOpenSound : doorCloseSound;
            if (clip != null) Source(ref doorAudio, "Dock Door", null).PlayOneShot(clip, doorVolume);
        }
        float was = doorT;
        doorT = Mathf.MoveTowards(doorT, open ? 1f : 0f, Time.deltaTime / doorSeconds);
        door.localPosition = doorClosedPos + doorOpenOffset * doorT;
        if (doorMovingLoop != null)
        {
            bool moving = !Mathf.Approximately(was, doorT);
            var loop = Source(ref doorLoop, "Dock Door Rattle", doorMovingLoop);
            if (moving && !loop.isPlaying) loop.Play();
            else if (!moving && loop.isPlaying) loop.Stop();
        }
    }

    private AudioSource Source(ref AudioSource src, string label, AudioClip loop)
    {
        if (src != null) return src;
        var go = new GameObject(label);
        go.transform.SetParent(door, false);
        src = go.AddComponent<AudioSource>();
        ProgramZer0.SoundSystem.WorldAudio.ConfigureSource(src);
        src.playOnAwake = false;
        src.volume = doorVolume;
        if (loop != null) { src.clip = loop; src.loop = true; }
        return src;
    }

    [Header("Light")]
    [Tooltip("A lamp over the bay: green while a truck is parked here, red when there's none.")]
    [SerializeField] private bool showLight = true;
    [Tooltip("Where the lamp goes. Empty: over the dock door, just inside the dock (over the bay if it has no door).")]
    [SerializeField] private Transform lightPoint;
    [SerializeField] private Color truckHereColor = new(0.2f, 1f, 0.3f);
    [SerializeField] private Color noTruckColor = new(1f, 0.15f, 0.12f);
    [SerializeField, Min(0.02f)] private float lampSize = 0.18f;
    [Tooltip("How brightly it glows (its emission; brighter shows up more with bloom).")]
    [SerializeField, Min(0f)] private float lampGlow = 2.5f;
    [Tooltip("Your dock light model (a prefab): put at the lamp spot, facing the way the bay faces, instead of the " +
             "plain ball. Its glowing part turns green or red. Leave empty for the ball.")]
    [SerializeField] private GameObject lampPrefab;
    [Tooltip("Or one already placed in the scene for this bay (wins over Lamp Prefab).")]
    [SerializeField] private GameObject lampModel;
    [Tooltip("Which material on the model glows (its slot number on the renderer). -1: the one named like " +
             "Glow Material Name, or every material if none is.")]
    [SerializeField] private int glowMaterialIndex = -1;
    [Tooltip("The model's glowing material is the one whose name has this in it (when Glow Material Index is -1).")]
    [SerializeField] private string glowMaterialName = "light";

    private Renderer lamp;
    private int lampSlot = -1;   // the glowing material's slot (-1: all of them)
    private Light lampLight;     // a real light in the model, if it has one (colored too)
    private MaterialPropertyBlock lampBlock;
    private int lampState = -1;
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color"),
                                EmissionId = Shader.PropertyToID("_EmissionColor");

    private void MakeLamp()
    {
        if (!showLight || lamp != null) return;
        Vector3 at;
        if (lightPoint != null) at = lightPoint.position;
        else if (hasDoorway)
            at = new Vector3(doorwayBounds.center.x, doorwayBounds.max.y - 0.2f + lampSize, doorwayBounds.center.z) - transform.forward * 0.35f;
        else at = transform.position + Vector3.up * 3f - transform.forward * 0.35f;

        // Your model: placed (or already there), its glowing material made to glow.
        GameObject model = lampModel;
        if (model == null && lampPrefab != null)
        {
            model = Instantiate(lampPrefab, at, transform.rotation, transform);
            model.name = "Bay Light";
            Vector3 parentScale = transform.lossyScale, own = lampPrefab.transform.localScale; // (its own size, whatever the bay's scale)
            model.transform.localScale = new Vector3(own.x / Mathf.Max(0.0001f, Mathf.Abs(parentScale.x)),
                                                     own.y / Mathf.Max(0.0001f, Mathf.Abs(parentScale.y)),
                                                     own.z / Mathf.Max(0.0001f, Mathf.Abs(parentScale.z)));
        }
        if (model != null)
        {
            lampLight = model.GetComponentInChildren<Light>(true);
            foreach (var r in model.GetComponentsInChildren<Renderer>(true))
            {
                var mats = r.sharedMaterials;
                int slot = glowMaterialIndex;
                if (slot < 0 && !string.IsNullOrEmpty(glowMaterialName))
                    for (int i = 0; i < mats.Length; i++)
                        if (mats[i] != null && mats[i].name.IndexOf(glowMaterialName, System.StringComparison.OrdinalIgnoreCase) >= 0) { slot = i; break; }
                if (slot >= mats.Length) continue;
                if (glowMaterialIndex < 0 && slot < 0 && lamp != null) continue; // (named part not here: try other renderers)
                lamp = r;
                lampSlot = slot;
                // Its own copy of the glowing material, with emission on (colors go on with a property block).
                for (int i = 0; i < mats.Length; i++)
                {
                    if ((slot >= 0 && i != slot) || mats[i] == null) continue;
                    mats[i] = new Material(mats[i]) { name = mats[i].name + " (Bay Light)" };
                    mats[i].EnableKeyword("_EMISSION");
                    mats[i].globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
                }
                r.sharedMaterials = mats;
                if (slot >= 0) break; // found the glowing part
            }
            if (lamp == null) Debug.LogWarning($"[TruckBay] {name}: the dock light model has no renderer to light up.", model);
            lampBlock = new MaterialPropertyBlock();
            return;
        }

        var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        go.name = "Bay Light";
        if (go.TryGetComponent<Collider>(out var col)) Destroy(col);
        go.transform.SetParent(transform, true);
        go.transform.position = at;
        go.transform.localScale = Vector3.one * lampSize / Mathf.Max(0.0001f, transform.lossyScale.x);
        lamp = go.GetComponent<Renderer>();
        lamp.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        var m = new Material(lamp.sharedMaterial) { name = "Bay Light" };
        m.EnableKeyword("_EMISSION");
        m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
        lamp.sharedMaterial = m;
        lampBlock = new MaterialPropertyBlock();
    }

    // Green while a truck is parked here, red otherwise (every machine, from the trucks' synced state).
    private void UpdateLamp()
    {
        if (!showLight) return;
        if (lamp == null) MakeLamp();
        if (lamp == null) return;
        var t = Truck;
        int state = t != null && t.CurrentPhase == DeliveryTruck.Phase.Parked ? 1 : 0;
        if (state == lampState) return;
        lampState = state;
        Color c = state == 1 ? truckHereColor : noTruckColor;
        lampBlock.SetColor(BaseColorId, c);
        lampBlock.SetColor(ColorId, c);
        lampBlock.SetColor(EmissionId, c * lampGlow);
        if (lampSlot >= 0) lamp.SetPropertyBlock(lampBlock, lampSlot);
        else lamp.SetPropertyBlock(lampBlock);
        if (lampLight != null) lampLight.color = c;
    }

    [Tooltip("The dock this bay serves. Empty: the LoadingDockZone it stands in.")]
    [SerializeField] private LoadingDockZone dock;

    public LoadingDockZone Dock => dock != null ? dock : dock = LoadingDockZone.GetDockAt(transform.position + Vector3.up * 0.1f);

    /// <summary>Its place in All (the same on every machine: sorted by name, then position).</summary>
    public int Index => All.IndexOf(this);

    private void OnEnable()
    {
        All.Add(this);
        All.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.name, b.name);
            return c != 0 ? c : a.transform.position.sqrMagnitude.CompareTo(b.transform.position.sqrMagnitude);
        });
    }

    private void OnDisable() => All.Remove(this);

    private void OnDrawGizmos()
    {
        Gizmos.color = new Color(1f, 0.7f, 0.2f, 0.9f);
        Gizmos.matrix = transform.localToWorldMatrix;
        Gizmos.DrawWireCube(new Vector3(0f, 1.5f, 4f), new Vector3(2.6f, 3f, 8f)); // about where a truck goes
        Gizmos.DrawLine(Vector3.zero, Vector3.forward * 2f);
    }
}
