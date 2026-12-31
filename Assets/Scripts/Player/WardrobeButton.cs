using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// A wardrobe / mirror button (the lobby, or anywhere): F puts on the next (or previous) thing you own for one
/// slot (Top, Bottom, Shoes, Hat), in the colors you got them in. What you own: the starting clothes plus
/// everything you've worn from a store (PlayerBody). Put it on (or above) the button's collider; a mirror
/// with a Next and a Previous button per slot works well, or just Next.
/// </summary>
public class WardrobeButton : MonoBehaviour, IPlayerUsable
{
    public enum Mode { Next, Previous }

    [SerializeField] private PlayerBody.Slot slot = PlayerBody.Slot.Top;
    [SerializeField] private Mode mode = Mode.Next;
    [Tooltip("One more choice: nothing in this slot (no hat, bald). Off for tops, bottoms and shoes.")]
    [SerializeField] private bool canBeNone;
    [Tooltip("Optional: the prompt instead of the default.")]
    [SerializeField] private string promptOverride;
    [Tooltip("Played when it's used (a sound, a click animation...).")]
    [SerializeField] private UnityEvent onUsed;

    private void Reset() => canBeNone = slot == PlayerBody.Slot.Hat || slot == PlayerBody.Slot.Hair;

    private void OnValidate()
    {
        if ((slot == PlayerBody.Slot.Hat || slot == PlayerBody.Slot.Hair) && !canBeNone) canBeNone = true; // (no hat; bald)
    }

    public string Prompt(ulong clientId)
    {
        var body = PlayerBody.Local;
        if (body == null) return null;
        int at = body.WornIndex(slot, canBeNone, out int count);
        if (count <= 1 && at >= 0) return $"{SlotName}: you only have this one (buy more in the stores)";
        if (count == 0) return null;
        if (!string.IsNullOrEmpty(promptOverride)) return promptOverride;
        string which = mode == Mode.Next ? "Next" : "Previous";
        return $"F: {which} {SlotName.ToLowerInvariant()} ({Mathf.Max(0, at) + 1}/{count})";
    }

    public void Use(ulong clientId)
    {
        var body = PlayerBody.Local;
        if (body == null) return;
        body.Step(slot, mode == Mode.Next ? 1 : -1, canBeNone);
        onUsed?.Invoke();
    }

    private string SlotName => slot switch
    {
        PlayerBody.Slot.Top => "Top",
        PlayerBody.Slot.Bottom => "Bottoms",
        PlayerBody.Slot.Shoes => "Shoes",
        PlayerBody.Slot.Hair => "Hairstyle",
        _ => "Hat",
    };
}
