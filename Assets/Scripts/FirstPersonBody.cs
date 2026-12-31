using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Your own body in first person, without seeing the inside of your head: put it on the player model
/// (next to its Animator). On your own player only, the head bone is shrunk to nothing every frame (after the
/// animation), and anything listed in Hide (hair, a hat, glasses, a separate head mesh) only casts shadows.
/// Everyone else sees the whole body as normal.
///
/// The clean way: a second, headless body mesh in the same FBX (skinned to the same armature, so the one Animator
/// moves both). Put the full body in Hide and the headless one in First Person Only, and untick Hide Head:
/// you see the headless body (no shadow from it), everyone else sees the full one, and your shadow has a head.
/// </summary>
public class FirstPersonBody : MonoBehaviour
{
    [Tooltip("Shrink the head bone on your own player (a Humanoid's Head, or Head Bone below).")]
    [SerializeField] private bool hideHead = true;
    [Tooltip("Optional: the head bone, if the model isn't Humanoid.")]
    [SerializeField] private Transform headBone;
    [Tooltip("Meshes you shouldn't see on your own player (they still cast shadows).")]
    [SerializeField] private Renderer[] hide = new Renderer[0];
    [Tooltip("Also hidden on your own player (shadows only): every mesh whose name starts with one of these. " +
             "(Hairstyles and hats in the clothing set, Hair and Hat slots, are hidden whatever they're called.)")]
    [SerializeField] private string[] hideNamed = { "Hair", "Hat" };
    [Tooltip("Meshes only you see on your own player (a headless body): no shadow, and hidden for everyone else.")]
    [SerializeField] private Renderer[] firstPersonOnly = new Renderer[0];
    [Tooltip("The shrunk head is also pushed this far back and down (meters), so the neck and shoulder faces it " +
             "drags along stretch away behind the camera, not in front of it when you look down.")]
    [SerializeField, Min(0f)] private float tuckHeadBack = 0.35f;

    private NetworkObject net;
    private Transform head;
    private Vector3 headScale = Vector3.one;
    private Vector3 headPos;
    private Transform player;
    private int shown = -1; // -1 not set yet, 0 everyone else's view, 1 your own

    private void Awake()
    {
        net = GetComponentInParent<NetworkObject>();
        head = headBone;
        if (head == null)
        {
            var animator = GetComponent<Animator>();
            if (animator != null && animator.isHuman) head = animator.GetBoneTransform(HumanBodyBones.Head);
        }
        if (head != null) { headScale = head.localScale; headPos = head.localPosition; }
        player = net != null ? net.transform : transform;
    }

    private bool Mine => net != null && net.IsSpawned && net.IsOwner;

    private void LateUpdate()
    {
        bool mine = Mine;
        if (shown != (mine ? 1 : 0))
        {
            shown = mine ? 1 : 0;
            foreach (var r in hide)
                if (r != null) r.shadowCastingMode = mine ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.On;
            // Hairstyles and hats (by their slot in the clothing set, or by name): shadows only on your own player.
            var wearer = GetComponentInParent<PlayerBody>();
            foreach (var r in GetComponentsInChildren<Renderer>(true))
                if (NamedToHide(r.gameObject.name) || (wearer != null && wearer.IsHeadPiece(r, transform)))
                    r.shadowCastingMode = mine ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.On;
            foreach (var r in firstPersonOnly)
                if (r != null)
                {
                    r.enabled = mine;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                }
            if (!mine && head != null) Restore();
        }
        if (mine && hideHead && head != null)
        {
            head.localScale = Vector3.one * 0.001f;
            // From where it was (the Animator only turns bones, so it's put back from its own spot each frame).
            Vector3 back = (-player.forward - player.up * 0.5f).normalized * tuckHeadBack;
            head.localPosition = headPos + (head.parent != null ? head.parent.InverseTransformVector(back) : back);
        }
    }

    private bool NamedToHide(string meshName)
    {
        if (hideNamed == null) return false;
        foreach (var start in hideNamed)
            if (!string.IsNullOrEmpty(start) && meshName.StartsWith(start, System.StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Restore()
    {
        head.localScale = headScale;
        head.localPosition = headPos;
    }

    private void OnDisable()
    {
        if (head != null) Restore();
    }
}
