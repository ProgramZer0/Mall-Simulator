using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Which skin triangles each piece of clothing covers, worked out in the editor (Tools → Mall Sim → Characters →
/// Bake Skin Cover) instead of on every machine the first time the piece is worn. Lives at
/// Resources/SkinCoverBake. SkinCover reads it; anything not in it is still worked out at runtime as before.
/// Re-bake after changing a body or clothing model, or a Clothing Set's Covers Inside (the import hook and
/// Check Everything say when it's out of date).
/// </summary>
public class SkinCoverBake : ScriptableObject
{
    [Serializable]
    public class Entry
    {
        public Mesh skin;
        public Mesh cloth;
        [Tooltip("Worked out as Covers Inside (a dress).")]
        public bool inside;
        [Tooltip("The skin mesh's triangle count when baked (a different count: the model changed, not used).")]
        public int triangles;
        [Tooltip("Covered triangles, 32 to an int.")]
        public int[] bits;
    }

    [Serializable]
    public class Hem
    {
        public Mesh cloth;
        [Tooltip("Its lowest point as modeled, a height in its body model's space.")]
        public float lowest;
    }

    [Serializable]
    public class Source
    {
        public string path;
        public string hash;
    }

    public List<Entry> entries = new();
    public List<Hem> hems = new();
    [Tooltip("The models and Clothing Sets baked from, and their import hashes then (to tell when it's out of date).")]
    public List<Source> sources = new();
    public string bakedAt;

    public static bool[] Unpack(int[] bits, int count)
    {
        var result = new bool[count];
        if (bits == null) return result;
        for (int t = 0; t < count && (t >> 5) < bits.Length; t++)
            result[t] = (bits[t >> 5] & (1 << (t & 31))) != 0;
        return result;
    }

    public static int[] Pack(bool[] covered)
    {
        var bits = new int[(covered.Length + 31) >> 5];
        for (int t = 0; t < covered.Length; t++)
            if (covered[t]) bits[t >> 5] |= 1 << (t & 31);
        return bits;
    }
}
