using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// A kind of customer (a teen, a bargain hunter, a collector...). Make as many as you like with
/// Create > Mall Sim > Customer Personality and add them to StoreAppealSettings → Personalities.
///
/// A personality decides how much each item is worth to that customer:
///   value = how much they like it (Likes) × how the price looks to them (Price Sensitivity, against the
///           item's market price) × how rare it is to them (Exotic Love) × the item's attractiveness and
///           demand (events and seasons move those).
/// Stores then add those values up (what's seen from the hallway, and everything inside) and weigh in
/// store quality (Looks Matter). See StoreAppeal.
/// </summary>
[CreateAssetMenu(menuName = "Mall Sim/Customer Personality", fileName = "New Personality")]
public class CustomerPersonality : ScriptableObject
{
    [Serializable]
    public class Like
    {
        [Tooltip("An item category (the catalog's Categories, not case sensitive).")]
        public string category;
        [Tooltip("How much they like it: 1 = a lot, 2 = can't resist, 0.5 = a bit.")]
        [Range(0f, 2f)] public float weight = 1f;
    }

    [Header("About")]
    public string displayName = "Shopper";
    [TextArea] public string description;
    [Tooltip("How common they are compared with the others (2 = twice as common as 1).")]
    [Min(0f)] public float spawnWeight = 1f;
    [Tooltip("A bystander: here to walk the halls, never goes into a store (strolls from spot to spot, " +
             "stopping a while at each). Put one in a family group for a parent out walking with a child.")]
    public bool bystander = false;

    [Header("Taste")]
    public List<Like> likes = new();
    [Tooltip("Interest in things that aren't in Likes (0 = none at all).")]
    [Range(0f, 1f)] public float otherThings = 0.2f;
    [Tooltip("How much price matters: 0 = don't care, 1 = normal, 2 = very careful. Prices are judged " +
             "against the item's market price.")]
    [Range(0f, 2f)] public float priceSensitivity = 1f;
    [Tooltip("How much rare and exotic items draw them: 0 = not at all, 2 = collector.")]
    [Range(0f, 2f)] public float exoticLove = 0.5f;
    [Tooltip("How much store quality (the right decor for what it sells) sways them: 0 = not at all, 2 = a lot.")]
    [Range(0f, 2f)] public float looksMatter = 1f;
    [Tooltip("Chance they wander into an open store even if nothing in the window catches their eye.")]
    [Range(0f, 1f)] public float curiosity = 0.1f;

    [Header("Colors")]
    [Tooltip("How much this kind of customer likes each color (-1 put off, 0 neutral, 1 love it). Every palette " +
             "color is listed, neutral, once a PaintPalette is in the open scene; colors not listed are neutral. " +
             "Adds to the item's own Color Tastes.")]
    public List<ColorTaste> colorTastes = new();

#if UNITY_EDITOR
    private void OnValidate()
    {
        // Every palette color, neutral unless set (the palette in the open scene).
        var palette = PaintPalette.Instance != null ? PaintPalette.Instance : FindFirstObjectByType<PaintPalette>();
        if (palette == null) return;
        colorTastes ??= new List<ColorTaste>();
        bool original = true, added = false;
        foreach (var name in palette.Names())
        {
            if (original) { original = false; continue; } // (Original: the model's own colors, no taste)
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!colorTastes.Exists(t => t != null && string.Equals(t.color, name, System.StringComparison.OrdinalIgnoreCase)))
            {
                colorTastes.Add(new ColorTaste { color = name, weight = 0f });
                added = true;
            }
        }
        if (added) UnityEditor.EditorUtility.SetDirty(this);
        ColorRules.Forget();
    }
#endif

    [Header("Shopping")]
    [Tooltip("Chance they head straight for stores that sell what they like (they know the mall), instead " +
             "of wandering to a random store and following whatever catches their eye on the way.")]
    [Range(0f, 1f)] public float knowsTheMall = 0.3f;
    [Tooltip("Dollars they bring to the mall (random between).")]
    public Vector2 budgetDollars = new(20f, 150f);
    [Tooltip("How many things they'd like to buy on this visit (random between, inclusive).")]
    public Vector2Int wantItems = new(1, 4);
    [Tooltip("Chance one of these customers is a shoplifter (0.02 = 1 in 50). Mall events can change it.")]
    [Range(0f, 1f)] public float shopliftChance = 0.02f;
    [Tooltip("Chance they pay with cash at the checkout (the rest pay by card). 0.5 = half and half.")]
    [Range(0f, 1f)] public float cashChance = 0.5f;

    /// <summary>How much they like this item (the best match among its categories).</summary>
    public float LikeOf(ItemDef def)
    {
        if (def == null) return 0f;
        float best = -1f;
        if (likes != null)
            foreach (var like in likes)
                if (like != null && def.HasCategory(like.category)) best = Mathf.Max(best, like.weight);
        return best >= 0f ? best : otherThings;
    }

    public string Name => string.IsNullOrEmpty(displayName) ? name : displayName;

    [Header("Body and clothes (the Customer Manager's Male / Female Customer models)")]
    [Tooltip("How many of them are women (0: all men, 1: all women).")]
    [Range(0f, 1f)] public float femaleChance = 0.5f;
    [Tooltip("What they wear: each one gets a random piece per slot from this (by Customer Weight). Empty: the " +
             "Customer Manager's Clothing.")]
    public ClothingSet clothing;

    [Serializable]
    public class Outfit
    {
        [Tooltip("Their top's color (a dress too).")]
        public Color shirt = Color.white;
        [Tooltip("Their bottom's color.")]
        public Color pants = new(0.25f, 0.35f, 0.55f);
        [Tooltip("How often this one is picked compared with the others (2 = twice as often).")]
        [Min(0f)] public float weight = 1f;
    }

    [Header("Outfit")]
    [Tooltip("Color combinations they wear: each customer picks one (by Weight), then varies it a little (Outfit " +
             "Variation). Empty: the Shirt / Pants Color below.")]
    public List<Outfit> outfits = new();
    [Tooltip("The color of their \"Shirt\" (each one a little different, see Outfit Variation). Clear (alpha 0): " +
             "picked from this personality's name, so every personality gets its own.")]
    public Color shirtColor = Color.clear;
    [Tooltip("The color of their \"Pants\". Clear: a darker shade of the shirt color.")]
    public Color pantsColor = Color.clear;
    [Tooltip("How much each customer's colors vary from the above (0 = all exactly the same).")]
    [Range(0f, 0.3f)] public float outfitVariation = 0.06f;

    /// <summary>A shirt and pants color for one customer (host side; sent to everyone packed).</summary>
    public (Color shirt, Color pants) PickOutfit()
    {
        if (outfits != null && outfits.Count > 0)
        {
            float total = 0f;
            foreach (var o in outfits) if (o != null) total += Mathf.Max(0f, o.weight);
            if (total > 0f)
            {
                float roll = UnityEngine.Random.value * total;
                foreach (var o in outfits)
                {
                    if (o == null || o.weight <= 0f) continue;
                    roll -= o.weight;
                    if (roll <= 0f) return (Vary(o.shirt), Vary(o.pants));
                }
            }
        }
        uint hash = 2166136261u; // the same every run (string.GetHashCode isn't always)
        foreach (char ch in Name) hash = unchecked((hash ^ ch) * 16777619u);
        float hue = (hash % 1000u) / 1000f;
        Color shirt = shirtColor.a > 0f ? shirtColor : Color.HSVToRGB(hue, 0.6f, 0.85f);
        Color pants = pantsColor.a > 0f ? pantsColor : Color.HSVToRGB(hue, 0.45f, 0.4f);
        return (Vary(shirt), Vary(pants));
    }

    private Color Vary(Color c)
    {
        if (outfitVariation <= 0f) return c;
        Color.RGBToHSV(c, out float h, out float s, out float v);
        h = Mathf.Repeat(h + UnityEngine.Random.Range(-outfitVariation, outfitVariation) * 0.5f, 1f);
        s = Mathf.Clamp01(s + UnityEngine.Random.Range(-outfitVariation, outfitVariation));
        v = Mathf.Clamp01(v + UnityEngine.Random.Range(-outfitVariation, outfitVariation));
        return Color.HSVToRGB(h, s, v);
    }
}
