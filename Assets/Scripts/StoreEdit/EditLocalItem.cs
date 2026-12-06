using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// A local, non-networked stand-in for an item while its store is in edit mode.
/// Built from the item's world prefab with all networking and gameplay scripts removed,
/// but keeping its look, colliders and Rigidbody, so it can be clicked, collides with the
/// other copies, and can fall when gravity is switched on for it.
/// </summary>
public class EditLocalItem : MonoBehaviour
{
    private static Transform holder;

    private Rigidbody rb;
    private bool dragging;
    private StockContainer stockSource; // the prefab's, if this item is a shelf
    private StockContainer.EditStock stock;

    /// <summary>Position of this item in the host's edit session list (-1: bought during this session).</summary>
    public int Index { get; private set; }
    public ItemDef Def { get; private set; }
    public bool Gravity { get; private set; }
    /// <summary>A window or door (it sits in a wall).</summary>
    public WallOpening Opening => GetComponent<WallOpening>();

    /// <summary>Its paint colors (PaintSet); painting itself is done with the paint brush outside edit mode.</summary>
    public uint Paint { get; private set; }
    public bool CanPaint => PaintParts.IsPaintable(Def);

    /// <summary>Show this copy in its paint color.</summary>
    public void SetPaint(uint set)
    {
        if (!CanPaint || !PaintSet.IsValid(set)) return;
        Paint = set;
        PaintParts.ApplySetToCopy(Def.worldNetworkPrefab.gameObject, gameObject, set);
    }

    public static EditLocalItem Create(ItemDef def, int index, Vector3 position, Quaternion rotation)
    {
        // Built under an inactive parent so none of the prefab's scripts ever wake up.
        var go = Instantiate(def.worldNetworkPrefab.gameObject, position, rotation, GetHolder());
        go.name = $"{def.worldNetworkPrefab.name} (editing)";

        DestroyAll<NetworkBehaviour>(go);
        DestroyAll<MonoBehaviour>(go);
        DestroyAll<NetworkObject>(go);
        DestroyAll<AudioSource>(go);

        go.transform.SetParent(null, true);

        var item = go.AddComponent<EditLocalItem>();
        item.Index = index;
        item.Def = def;
        item.rb = go.GetComponent<Rigidbody>();

        // Shelves: their stock zones are only markers, so they mustn't catch clicks here.
        item.stockSource = def.worldNetworkPrefab.GetComponent<StockContainer>();
        if (item.stockSource != null)
            foreach (var zone in item.stockSource.FindZonesOnCopy(go.transform))
                if (zone != null) zone.enabled = false;

        // Windows and doors keep cutting their hole while being moved around.
        if (def.worldNetworkPrefab.TryGetComponent<WallOpening>(out var opening))
            go.AddComponent<WallOpening>().CopyFrom(opening);

        item.ApplyKinematic();
        return item;
    }

    /// <summary>
    /// Look like the real item (a mannequin: which clothes are on, their colors, its pose): every part's
    /// shown / hidden, place, materials and colors copied over, part by part.
    /// </summary>
    public void CopyLookFrom(GameObject live)
    {
        if (live == null) return;
        foreach (var a in GetComponentsInChildren<Animator>(true)) a.enabled = false; // (nothing resets the pose)
        var mine = new Dictionary<string, Transform>();
        foreach (var t in GetComponentsInChildren<Transform>(true)) mine[PathOf(t, transform)] = t;
        var block = new MaterialPropertyBlock();
        foreach (var from in live.GetComponentsInChildren<Transform>(true))
        {
            if (!mine.TryGetValue(PathOf(from, live.transform), out var to) || to == transform) continue;
            to.localPosition = from.localPosition;
            to.localRotation = from.localRotation;
            to.localScale = from.localScale;
            if (to.gameObject.activeSelf != from.gameObject.activeSelf) to.gameObject.SetActive(from.gameObject.activeSelf);
            if (!from.TryGetComponent<Renderer>(out var rf) || !to.TryGetComponent<Renderer>(out var rt)) continue;
            rt.enabled = rf.enabled;
            rt.sharedMaterials = rf.sharedMaterials;
            for (int i = 0; i < rf.sharedMaterials.Length; i++)
            {
                rf.GetPropertyBlock(block, i);
                rt.SetPropertyBlock(block, i);
            }
        }
    }

    private static string PathOf(Transform t, Transform root)
    {
        var sb = new System.Text.StringBuilder();
        for (; t != null && t != root; t = t.parent) sb.Insert(0, "/" + t.name + "#" + t.GetSiblingIndex());
        return sb.ToString();
    }

    private static Transform GetHolder()
    {
        if (holder != null) return holder;
        var go = new GameObject("[EditItemBuilder]");
        go.SetActive(false);
        go.hideFlags = HideFlags.HideInHierarchy;
        DontDestroyOnLoad(go);
        holder = go.transform;
        return holder;
    }

    private static void DestroyAll<T>(GameObject root) where T : Component
    {
        // Back to front, so components added by [RequireComponent] go after the ones needing them.
        var comps = root.GetComponentsInChildren<T>(true);
        for (int i = comps.Length - 1; i >= 0; i--)
            if (comps[i] != null) DestroyImmediate(comps[i]);
    }

    /// <summary>Show what's on this shelf, so the stock moves with it while editing.</summary>
    public void ShowStock(StockContainer.ZoneStock[] zones)
    {
        if (stockSource == null) return;
        stock?.Clear();
        stock = stockSource.BuildStockOnCopy(transform, zones);
        transform.hasChanged = false;
    }

    // The stock is drawn without objects of its own, so it's moved along when the copy moves.
    private void LateUpdate()
    {
        if (stock == null || !transform.hasChanged) return;
        transform.hasChanged = false;
        stock.Follow(transform);
    }

    public void SetPose(Vector3 position, Quaternion rotation)
    {
        transform.SetPositionAndRotation(position, rotation);
        if (rb == null) return;

        rb.position = position;
        rb.rotation = rotation;
        if (!rb.isKinematic)
        {
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
        }
    }

    /// <summary>See-through (e.g. a window or door where it can't go).</summary>
    public bool Faded { get; private set; }

    /// <summary>
    /// While the appeal view has everything grey (EditAppealView), a renderer's real materials (null: as it
    /// is), so fading goes back to the real look, not the grey one.
    /// </summary>
    public static System.Func<Renderer, Material[]> RealMaterials;

    private Renderer[] fadeRenderers;
    private Material[][] fadeOriginal;
    private Material[][] fadeMaterials;

    /// <summary>Show the item see-through, or back to normal.</summary>
    public void SetFaded(bool on, float alpha = 0.3f)
    {
        if (on == Faded) return;
        Faded = on;

        if (fadeRenderers == null)
        {
            fadeRenderers = GetComponentsInChildren<Renderer>(true);
            fadeOriginal = new Material[fadeRenderers.Length][];
            for (int i = 0; i < fadeRenderers.Length; i++)
                fadeOriginal[i] = RealMaterials?.Invoke(fadeRenderers[i]) ?? fadeRenderers[i].sharedMaterials;
        }
        if (on && fadeMaterials == null)
        {
            fadeMaterials = new Material[fadeRenderers.Length][];
            for (int i = 0; i < fadeRenderers.Length; i++)
            {
                var src = fadeOriginal[i];
                fadeMaterials[i] = new Material[src.Length];
                for (int k = 0; k < src.Length; k++)
                    fadeMaterials[i][k] = src[k] != null ? GhostBuilder.MakeTransparent(src[k], alpha) : null;
            }
        }

        for (int i = 0; i < fadeRenderers.Length; i++)
            if (fadeRenderers[i] != null) fadeRenderers[i].sharedMaterials = on ? fadeMaterials[i] : fadeOriginal[i];
    }

    private void OnDestroy()
    {
        stock?.Clear();
        stock = null;
        if (fadeMaterials == null) return;
        foreach (var set in fadeMaterials)
            foreach (var m in set)
                if (m != null) Destroy(m);
    }

    /// <summary>Gravity on: falls and settles. Off: hangs exactly where it's put.</summary>
    public void SetGravity(bool on)
    {
        Gravity = on;
        ApplyKinematic();
    }

    /// <summary>Being dragged right now.</summary>
    public bool IsDragging => dragging;

    /// <summary>Held still while being dragged, even if gravity is on.</summary>
    public void SetDragging(bool on)
    {
        dragging = on;
        ApplyKinematic();
    }

    private void ApplyKinematic()
    {
        if (rb == null) return;

        bool kinematic = dragging || !Gravity;
        if (kinematic && !rb.isKinematic)
        {
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
        }
        rb.isKinematic = kinematic;
        if (!kinematic) rb.WakeUp();
    }
}
