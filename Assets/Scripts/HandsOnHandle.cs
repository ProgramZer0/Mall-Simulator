using System;
using UnityEngine;

/// <summary>
/// Puts both hands on a handle (a cart's, a stroller's) while pushing: humanoid hand IK onto two grip points,
/// blended in and out, with the elbows kept out to the sides. Goes on the object with the Animator (added at
/// runtime by AnimCues for players and CustomerView for customers); Source says where the grips are, or null when
/// not pushing. Needs IK Pass ticked on the Animator Controller layer the push pose plays on (Arms / UpperBody).
/// </summary>
public class HandsOnHandle : MonoBehaviour
{
    /// <summary>Where the hands go: each grip, the way the handle pushes (into the cart) and up.</summary>
    public struct Grip
    {
        public Vector3 left, right, forward, up;

        /// <summary>Grips either side of a handle's middle, Spread apart (handle's right = its local X).</summary>
        public static Grip Around(Transform handle, float spread)
        {
            Vector3 side = handle.right * (spread * 0.5f);
            return new Grip { left = handle.position - side, right = handle.position + side, forward = handle.forward, up = handle.up };
        }
    }

    /// <summary>Where the grips are now (null: not pushing).</summary>
    public Func<Grip?> Source;

    [Tooltip("How fast the hands go onto the handle and off it (weight per second).")]
    public float blendSpeed = 5f;
    [Tooltip("How much the elbows are pulled out to the sides and back (0: as the IK puts them).")]
    [Range(0f, 1f)] public float elbowHint = 0.5f;
    [Tooltip("Turn the hands to grip the handle too (palms down, fingers forward), not just put them there. Depends on the " +
             "rig's hand bones: try it, and leave it at 0 if the wrists twist.")]
    [Range(0f, 1f)] public float turnHands;

    private Animator animator;
    private float weight;
    private Grip last;
    private bool warned;

    private int pushLayer = -2;
    private int[] pushBools;
    private float layerWeight;

    private void Awake() => animator = GetComponent<Animator>();

    // The "Push" layer (arms only: Tools → Mall Sim → Animations → Push With Arms Only), faded in while any Push… bool
    // is on, out when none is (weight 0 otherwise, so it can't touch the arms when not pushing).
    private void LateUpdateLayer()
    {
        if (animator == null || animator.runtimeAnimatorController == null) return;
        if (pushLayer == -2)
        {
            pushLayer = animator.GetLayerIndex("Push");
            var list = new System.Collections.Generic.List<int>();
            foreach (var p in animator.parameters)
                if (p.type == AnimatorControllerParameterType.Bool && p.name.IndexOf("Push", StringComparison.OrdinalIgnoreCase) >= 0)
                    list.Add(p.nameHash);
            pushBools = list.ToArray();
        }
        if (pushLayer < 0) return;
        bool pushing = false;
        foreach (int h in pushBools) if (animator.GetBool(h)) { pushing = true; break; }
        float target = pushing ? 1f : 0f;
        if (Mathf.Approximately(layerWeight, target) && Mathf.Approximately(animator.GetLayerWeight(pushLayer), target)) return;
        layerWeight = Mathf.MoveTowards(layerWeight, target, Time.deltaTime * blendSpeed);
        animator.SetLayerWeight(pushLayer, layerWeight);
    }

    private float pushingSince = -1f;
    private bool ikSeen;

    private void Update()
    {
        LateUpdateLayer();
        // Pushing a while with no IK callback ever: IK Pass isn't ticked on the layer. Say so once.
        if (warned || ikSeen || Source == null) return;
        if (!Source().HasValue) { pushingSince = -1f; return; }
        if (pushingSince < 0f) pushingSince = Time.time;
        if (Time.time - pushingSince < 2f) return;
        warned = true;
        Debug.LogWarning($"[HandsOnHandle] '{name}' is pushing but its hands aren't put on the handle: tick IK Pass on the " +
                         "Animator Controller layer the push plays on (Arms / UpperBody).", this);
    }

    private void OnAnimatorIK(int layerIndex)
    {
        ikSeen = true;
        if (animator == null || !animator.isHuman) return;
        var grip = Source != null ? Source() : null;
        if (grip.HasValue) last = grip.Value;
        // (Called once per IK layer each frame: blend once a frame.)
        if (Time.frameCount != lastFrame)
        {
            lastFrame = Time.frameCount;
            weight = Mathf.MoveTowards(weight, grip.HasValue ? 1f : 0f, Time.deltaTime * blendSpeed);
        }
        if (weight <= 0f)
        {
            Goal(AvatarIKGoal.LeftHand, AvatarIKHint.LeftElbow, Vector3.zero, Vector3.zero, 0f);
            Goal(AvatarIKGoal.RightHand, AvatarIKHint.RightElbow, Vector3.zero, Vector3.zero, 0f);
            return;
        }
        Vector3 across = last.right - last.left;
        Vector3 side = across.sqrMagnitude > 1e-6f ? across.normalized : Vector3.Cross(last.up, last.forward);
        // Elbows back from the hands, out to the side and a bit down.
        Vector3 back = -last.forward * 0.35f - last.up * 0.15f;
        Goal(AvatarIKGoal.LeftHand, AvatarIKHint.LeftElbow, last.left, last.left + back - side * 0.25f, weight);
        Goal(AvatarIKGoal.RightHand, AvatarIKHint.RightElbow, last.right, last.right + back + side * 0.25f, weight);
        if (turnHands > 0f)
        {
            Quaternion palmsDown = Quaternion.LookRotation(last.forward, last.up);
            animator.SetIKRotationWeight(AvatarIKGoal.LeftHand, weight * turnHands);
            animator.SetIKRotationWeight(AvatarIKGoal.RightHand, weight * turnHands);
            animator.SetIKRotation(AvatarIKGoal.LeftHand, palmsDown);
            animator.SetIKRotation(AvatarIKGoal.RightHand, palmsDown);
        }
        else
        {
            animator.SetIKRotationWeight(AvatarIKGoal.LeftHand, 0f);
            animator.SetIKRotationWeight(AvatarIKGoal.RightHand, 0f);
        }
    }

    private int lastFrame = -1;

    private void Goal(AvatarIKGoal hand, AvatarIKHint elbow, Vector3 at, Vector3 hint, float w)
    {
        animator.SetIKPositionWeight(hand, w);
        animator.SetIKHintPositionWeight(elbow, w * elbowHint);
        if (w <= 0f) return;
        animator.SetIKPosition(hand, at);
        animator.SetIKHintPosition(elbow, hint);
    }
}
