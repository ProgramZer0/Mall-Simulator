using UnityEngine;

/// <summary>
/// A player's body model turning a beat behind where they look (added by AnimCues; its Body Turn settings).
/// The player object (and camera) turns with the mouse; this keeps the model's own facing and lets it lag:
/// - Standing still: the head turns first (HeadLookIK). Only once the look is Standing Turn At degrees round
///   does the body turn, all the way, at Standing Turn Speed (AnimCues sets "Turn" from it: turn-in-place clips).
/// - Walking: the body follows smoothly, at most Walk Lag behind. Running: tighter (Run Lag).
/// Runs on every machine from the synced player rotation, so nothing extra is sent.
///
/// The hand (what's held: a box, the scanner) turns with the body, not the look, so it stays in the arms
/// while the head looks round: the Hand Anchor is put under a pivot at the player's feet that this turns.
/// </summary>
public class BodyTurn : MonoBehaviour
{
    private AnimCues cues;
    private Transform player;
    private Quaternion baseLocal;
    private float bodyYaw;
    private bool turning;
    private Vector3 lastPos;
    private float speed;
    private Transform handPivot; // turns the hand with the body


    public void Set(AnimCues owner) => cues = owner;

    private void Awake()
    {
        var pc = GetComponentInParent<PlayerController3D>();
        player = pc != null ? pc.transform : transform.parent;
        baseLocal = transform.localRotation;
        if (player != null)
        {
            bodyYaw = player.eulerAngles.y;
            lastPos = player.position;
            PivotHand();
        }
    }

    // The hand anchor (straight under the player) moved under a pivot at the player's origin, keeping where
    // it is; turning the pivot swings the hand round with the body.
    private void PivotHand()
    {
        var inv = player.GetComponentInChildren<PlayerInventoryNet>(true);
        var hand = inv != null ? inv.HandAnchor : null;
        if (hand == null || hand.parent != player) return;
        var pivot = new GameObject("Hand Pivot (turns with the body)").transform;
        pivot.SetParent(player, false);
        pivot.gameObject.layer = hand.gameObject.layer;
        hand.SetParent(pivot, false); // the pivot sits at the player's origin, so local stays the same
        handPivot = pivot;
    }

    private void LateUpdate()
    {
        if (cues == null || player == null) return;
        float dt = Time.deltaTime;
        if (dt <= 0f) return;

        Vector3 d = player.position - lastPos;
        lastPos = player.position;
        d.y = 0f;
        float now = d.magnitude / dt;
        if (now > 20f) { now = 0f; bodyYaw = player.eulerAngles.y; } // a teleport: just face the way they look
        speed = Mathf.Lerp(speed, now, 1f - Mathf.Exp(-10f * dt));

        float lookYaw = player.eulerAngles.y;
        float off = Mathf.DeltaAngle(bodyYaw, lookYaw); // how far the look is round from the body (right +)

        if (speed < 0.3f)
        {
            // Standing: the head covers it, until it's too far round; then the body turns all the way.
            if (Mathf.Abs(off) > cues.StandingTurnAt) turning = true;
            if (turning)
            {
                bodyYaw = Mathf.MoveTowardsAngle(bodyYaw, lookYaw, cues.StandingTurnSpeed * dt);
                if (Mathf.Abs(Mathf.DeltaAngle(bodyYaw, lookYaw)) < 2f) turning = false;
            }
        }
        else
        {
            turning = false;
            bool running = speed > cues.RunAbove;
            float follow = running ? cues.RunFollow : cues.WalkFollow;
            float lag = running ? cues.RunLag : cues.WalkLag;
            bodyYaw = Mathf.LerpAngle(bodyYaw, lookYaw, 1f - Mathf.Exp(-follow * dt));
            off = Mathf.DeltaAngle(bodyYaw, lookYaw);
            if (Mathf.Abs(off) > lag) bodyYaw = lookYaw - Mathf.Sign(off) * lag;
        }

        var turn = Quaternion.Euler(0f, Mathf.DeltaAngle(lookYaw, bodyYaw), 0f);
        transform.localRotation = turn * baseLocal;
        if (handPivot != null) handPivot.localRotation = turn;
    }

    private void OnDisable()
    {
        transform.localRotation = baseLocal;
        if (handPivot != null) handPivot.localRotation = Quaternion.identity;
    }
}
