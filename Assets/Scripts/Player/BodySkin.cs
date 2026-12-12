using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>Parts of a body's skin (each its own mesh), so clothing can hide what it covers.</summary>
[Flags]
public enum BodyPart
{
    None = 0,
    UpperTorso = 1 << 0, // chest and shoulders
    LowerTorso = 1 << 1, // belly and waist
    UpperArms = 1 << 2,
    LowerArms = 1 << 3,  // forearms
    Hands = 1 << 4,
    Hips = 1 << 5,
    UpperLegs = 1 << 6,  // thighs
    LowerLegs = 1 << 7,  // shins and calves
    Feet = 1 << 8,
    Neck = 1 << 9,
    Head = 1 << 10,
    Knees = 1 << 11,     // between upper and lower legs (long shorts cover them, short ones don't)
}

/// <summary>
/// On a body model (a player body or a customer look): which of its meshes are which part of the skin. Clothing
/// hides the parts it covers (PlayerBody / ClothingSet: each piece's Covers), so skin never pokes through, and the
/// skin tone tints all of them.
///
/// Leave Parts empty to find them by mesh name when the game starts (or right-click → Find Parts By Name to
/// see and fix what it finds): names like UpperTorso, Upper_Torso, LowerArm_L, Forearm.R, Thigh, Shin, Feet,
/// Head... (not case sensitive; spaces, _ - and . ignored; L/R pairs both count).
/// </summary>
public class BodySkin : MonoBehaviour
{
    [Serializable]
    public class Entry
    {
        public BodyPart part;
        public Renderer[] renderers = new Renderer[0];
    }

    [SerializeField] private List<Entry> parts = new();

    private bool found;

    /// <summary>
    /// Is the body's skin split into parts (arms, legs, torso...)? Just a head found (Head next to one whole Body
    /// mesh) isn't: that skin hides by itself (SkinCover).
    /// </summary>
    public bool IsSplit
    {
        get
        {
            EnsureFound();
            foreach (var e in parts)
                if (e.part != BodyPart.None && e.part != BodyPart.Head && e.renderers != null && Array.Exists(e.renderers, r => r != null)) return true;
            return false;
        }
    }

    public bool HasParts
    {
        get
        {
            EnsureFound();
            foreach (var e in parts) if (e.renderers != null && e.renderers.Length > 0) return true;
            return false;
        }
    }

    /// <summary>
    /// Show every part but the covered ones. A mesh that's more than one part (Arms: upper and lower; NeckHands)
    /// hides only when all of them are covered.
    /// </summary>
    public void Show(BodyPart covered)
    {
        EnsureFound();
        foreach (var e in parts)
        {
            if (e.renderers == null) continue;
            bool on = e.part == BodyPart.None || (covered & e.part) != e.part;
            foreach (var r in e.renderers) if (r != null) r.enabled = on;
        }
    }

    /// <summary>Every skin renderer (to tint the skin tone).</summary>
    public IEnumerable<Renderer> Renderers
    {
        get
        {
            EnsureFound();
            foreach (var e in parts)
                if (e.renderers != null)
                    foreach (var r in e.renderers) if (r != null) yield return r;
        }
    }

    private void EnsureFound()
    {
        if (found) return;
        found = true;
        bool any = false;
        foreach (var e in parts) if (e.renderers != null && e.renderers.Length > 0) { any = true; break; }
        if (!any) FindByName();
    }

    [ContextMenu("Find Parts By Name")]
    private void FindByName()
    {
        var byPart = new Dictionary<BodyPart, List<Renderer>>();
        foreach (var r in GetComponentsInChildren<Renderer>(true))
        {
            var part = PartOf(r.gameObject.name);
            if (part == BodyPart.None) continue;
            if (!byPart.TryGetValue(part, out var list)) byPart[part] = list = new List<Renderer>();
            list.Add(r);
        }
        parts.Clear();
        foreach (var kv in byPart) parts.Add(new Entry { part = kv.Key, renderers = kv.Value.ToArray() });
        found = true;
#if UNITY_EDITOR
        if (!Application.isPlaying) UnityEditor.EditorUtility.SetDirty(this);
#endif
    }

    /// <summary>Which body part a mesh is, by its name (None: not a skin part).</summary>
    public static BodyPart PartOf(string meshName)
    {
        string n = meshName.ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "").Replace(".", "");
        if (n.Contains("neck") && n.Contains("hand")) return BodyPart.Neck | BodyPart.Hands; // NeckHands
        if (n.Contains("uppertorso") || n.Contains("chest")) return BodyPart.UpperTorso;
        if (n.Contains("lowertorso") || n.Contains("belly") || n.Contains("stomach") || n.Contains("waist")) return BodyPart.LowerTorso;
        if (n.Contains("upperarm")) return BodyPart.UpperArms;
        if (n.Contains("lowerarm") || n.Contains("forearm")) return BodyPart.LowerArms;
        if (n.Contains("hand")) return BodyPart.Hands;
        if (n == "arms" || n == "arm" || n.StartsWith("arms") || n.EndsWith("arms")) return BodyPart.UpperArms | BodyPart.LowerArms; // one mesh for both
        if (n.Contains("knee")) return BodyPart.Knees;
        if (n.Contains("hips") || n.Contains("pelvis")) return BodyPart.Hips;
        if (n.Contains("upperleg") || n.Contains("thigh")) return BodyPart.UpperLegs;
        if (n.Contains("lowerleg") || n.Contains("shin") || n.Contains("calf") || n.Contains("calves")) return BodyPart.LowerLegs;
        if (n.Contains("feet") || n.Contains("foot")) return BodyPart.Feet;
        if (n.Contains("neck")) return BodyPart.Neck;
        if (n == "head" || n.EndsWith("head")) return BodyPart.Head;
        return BodyPart.None;
    }
}
