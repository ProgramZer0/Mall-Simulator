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

    /// <summary>The garment with this mesh name, or -1.</summary>
    public int IndexOfMesh(string meshName)
    {
        for (int i = 0; i < garments.Count; i++)
            if (garments[i] != null && string.Equals(garments[i].mesh, meshName, System.StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
