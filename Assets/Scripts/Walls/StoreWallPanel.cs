using UnityEngine;

/// <summary>
/// One wall of a store's own room (the walls the mall model gives it, not ones built in edit mode): a thin
/// box just in front of the model's wall, painted with the brush on its own (each panel its own color, synced
/// by the store). Hang things on it like any wall (it's on the walls layer).
///
/// Made by Tools > Mall Sim > Stores > Make Wall Panels (rays out from the store's floor space find the walls;
/// each straight run becomes a panel, wearing the material of the wall it covers). Listed in the store's Wall
/// Panels. A panel on a segment's false wall is made under that wall, so it goes when the segment's bought.
/// </summary>
[RequireComponent(typeof(BoxCollider))]
public class StoreWallPanel : MonoBehaviour
{
    [Tooltip("Made by Make Wall Panels (made again, and removed, by it). Untick to keep a panel you've changed by hand.")]
    public bool generated = true;
    [Tooltip("Its length along the wall (meters), for the paint fee.")]
    public float length = 1f;
    [Tooltip("Shown only while this is (a segment's false wall: the panel goes when the segment is bought).")]
    public GameObject showWith;

    public StorePlot Plot { get; private set; }
    public int Index { get; private set; } = -1;
    public float Length => length;

    private Renderer rend;

    public void Bind(StorePlot plot, int index)
    {
        Plot = plot;
        Index = index;
    }

    public void Apply(byte paint)
    {
        if (rend == null) rend = GetComponent<Renderer>();
        if (rend != null) PaintPalette.Apply(rend, -1, paint);
    }
}
