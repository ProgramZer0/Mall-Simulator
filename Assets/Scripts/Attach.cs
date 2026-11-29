using UnityEngine;

/// <summary>
/// Putting something in a hand (or on any anchor) at its own size. A bone in an imported armature is often
/// scaled (Blender's 100x / 0.01x), and anything parented under it got that too: a soda the size of a person.
/// This parents it, then undoes the parent's scale, so it's exactly as big as its prefab, and the offset is
/// in meters too.
/// </summary>
public static class Attach
{
    /// <param name="keepScaleOf">Still scaled with this (a customer's look, drawn smaller for a child).</param>
    public static void To(Transform t, Transform parent, Vector3 offsetMeters, Quaternion localRotation, Transform keepScaleOf = null)
    {
        if (t == null) return;
        Vector3 size = t.localScale; // a fresh instance: its prefab's size, in the world
        t.SetParent(parent, false);
        Vector3 s = parent != null ? parent.lossyScale : Vector3.one;
        if (keepScaleOf != null) s = Divide(s, keepScaleOf.lossyScale);
        t.localScale = Divide(size, s);
        t.localPosition = Divide(offsetMeters, s);
        t.localRotation = localRotation;
    }

    public static void To(Transform t, Transform parent, Transform keepScaleOf = null) =>
        To(t, parent, Vector3.zero, Quaternion.identity, keepScaleOf);

    private static Vector3 Divide(Vector3 a, Vector3 b) => new(
        Mathf.Approximately(b.x, 0f) ? a.x : a.x / b.x,
        Mathf.Approximately(b.y, 0f) ? a.y : a.y / b.y,
        Mathf.Approximately(b.z, 0f) ? a.z : a.z / b.z);
}
