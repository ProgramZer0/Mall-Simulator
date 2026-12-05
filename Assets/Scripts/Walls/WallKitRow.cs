using UnityEngine;

/// <summary>On a wall kit's row over a store wall panel: clicks and the brush find the panel through it.</summary>
public class WallKitRow : MonoBehaviour
{
    public StoreWallPanel Panel;

    /// <summary>Every kit row over a store wall panel (for edit mode: hidden from behind, like the panels).</summary>
    public static readonly System.Collections.Generic.List<WallKitRow> All = new();
    private void OnEnable() => All.Add(this);
    private void OnDisable() => All.Remove(this);

    /// <summary>The panel under a collider: the panel itself, or a kit row over it.</summary>
    public static StoreWallPanel PanelOf(Transform t)
    {
        if (t == null) return null;
        var panel = t.GetComponentInParent<StoreWallPanel>();
        if (panel != null) return panel.Leader; // a strip over a door: the panel it's painted with
        var row = t.GetComponentInParent<WallKitRow>();
        return row != null ? row.Panel : null;
    }
}
