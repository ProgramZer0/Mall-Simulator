using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Every piece of clothing (shared by the player bodies, the customer looks and mannequins): the mesh it is on
/// the models (the same name everywhere), its slot, the body parts it covers (hidden under it), the store
/// categories it's bought as, and how often customers wear it.
///
/// Create → Mall Sim → Clothing Set; put it on PlayerBody (Clothing) and CustomerManager (Clothing).
/// Example Covers: tank top = Lower Torso; T-shirt = Upper + Lower Torso; long sleeve = both torsos, upper and
/// lower arms (not hands); shorts = Hips + Upper Legs; pants = Hips + Upper + Lower Legs; shoes = Feet.
/// </summary>
[CreateAssetMenu(menuName = "Mall Sim/Clothing Set", fileName = "Clothing Set")]
public class ClothingSet : ScriptableObject
{
    public List<PlayerBody.Piece> garments = new();

    [Tooltip("How many customers wear a hat (0-1), when their look has any.")]
    [Range(0f, 1f)] public float customerHatChance = 0.2f;

    [Tooltip("Bald: how often customers have no hair, weighed against the hairstyles' Customer Weights (a hairstyle " +
             "at weight 1 and Bald at 1: half are bald). 0: never bald.")]
    [Min(0f)] public float customerBaldWeight = 0f;
    [Tooltip("Bald, for women (the female model): its own weight, usually much smaller.")]
    [Min(0f)] public float femaleBaldWeight = 0.02f;

    [System.Serializable]
    public class WeightedColor
    {
        public string name;
        public Color color = Color.black;
        [Tooltip("How often, against the other colors in play.")]
        [Min(0f)] public float weight = 1f;
    }

    [Header("Hair colors (customers)")]
    [Tooltip("Also use the main hair colors (the natural ones, on the CustomerManager).")]
    public bool useMainHairColors = true;
    [Tooltip("This personality's own hair colors, weighed with the main ones (goth: black, dyed purple...).")]
    public List<WeightedColor> hairColors = new();

    /// <summary>The garment a mesh belongs to (its main mesh, trim or an extra part), or -1.</summary>
    public int IndexOfMesh(string meshName) => PlayerBody.PieceOfMesh(garments, meshName, out _);

    public int IndexOfMesh(string meshName, out PlayerBody.MeshRole role) => PlayerBody.PieceOfMesh(garments, meshName, out role);
}
