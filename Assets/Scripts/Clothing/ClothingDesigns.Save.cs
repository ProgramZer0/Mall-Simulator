using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

/// <summary>
/// The Clothing Maker's part of a save: every design (what it's made from, its texture and colors, name, the
/// designer's team, making cost, limited / exclusive, ordered, made and sold) and its painted picture. Loaded
/// first of all, so the designs are items again before anything holding one (shelves, mannequins, players,
/// orders) comes back. The pictures go to everyone as usual (players joining later get them as they join).
/// </summary>
public partial class ClothingDesigns
{
    public string SaveKey => "designs";
    public int SaveOrder => -30; // before everything that can hold a design

    [Serializable]
    private class SavedDesigns
    {
        public int nextNumber = 1;
        public List<SavedDesign> designs = new();
    }

    [Serializable]
    private class SavedDesign
    {
        public int number, template, texture, color, trim;
        public string name;
        public ulong team;
        public int cost;
        public bool limited, exclusive, ordered;
        public int units, sold;
        public float minutesOld;   // how long ago it was made (the network clock starts over every session)
        public string picture;     // its painted picture, compressed, base64 (empty: none)
    }

    public string CaptureSave(SaveTeams teams)
    {
        var s = new SavedDesigns { nextNumber = nextNumber };
        double now = NetworkManager.ServerTime.Time;
        foreach (var d in designs)
        {
            string pic = "";
            if (packed.TryGetValue(d.number, out var data) && data != null) pic = Convert.ToBase64String(data);
            else if (painted.TryGetValue(d.number, out var raw) && raw != null) pic = Convert.ToBase64String(Pack(raw));
            s.designs.Add(new SavedDesign
            {
                number = d.number, template = d.template, texture = d.texture, color = d.color, trim = d.trim,
                name = d.name.ToString(), team = teams.Note(d.team), cost = d.cost,
                limited = d.limited, exclusive = d.exclusive, ordered = d.ordered, units = d.units, sold = d.sold,
                minutesOld = (float)Math.Max(0d, now - d.createdAt) / 60f, picture = pic,
            });
        }
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer) return;
        var s = JsonUtility.FromJson<SavedDesigns>(json);
        if (s == null) return;
        double now = NetworkManager.ServerTime.Time;

        designs.Clear();
        painted.Clear();
        packed.Clear();
        int highest = 0;
        foreach (var sd in s.designs)
        {
            if (sd.number <= 0 || sd.number >= ushort.MaxValue || FirstId + sd.number >= Sizes.FirstSizedId) continue;
            var number = (ushort)sd.number;
            highest = Mathf.Max(highest, sd.number);

            // Its picture first, so it's there when its stock is drawn.
            if (!string.IsNullOrEmpty(sd.picture))
            {
                try
                {
                    byte[] data = Convert.FromBase64String(sd.picture);
                    byte[] raw = Unpack(data);
                    if (raw != null)
                    {
                        packed[number] = data;
                        SetPicture(number, raw);
                        SendPicture(number, RpcTarget.NotServer); // (anyone here already; later ones get it as they join)
                    }
                }
                catch (FormatException) { Debug.LogWarning($"[Saves] Design '{sd.name}': its picture couldn't be read (kept plain).", this); }
            }

            designs.Add(new Design
            {
                number = number, template = sd.template, texture = (byte)Mathf.Clamp(sd.texture, 0, 255),
                color = (byte)Mathf.Clamp(sd.color, 0, 255), trim = (byte)Mathf.Clamp(sd.trim, 0, 255),
                name = new FixedString32Bytes(string.IsNullOrEmpty(sd.name) ? "" : sd.name.Length > MaxNameLength ? sd.name.Substring(0, MaxNameLength) : sd.name),
                team = teams.Map(sd.team), cost = sd.cost, limited = sd.limited, exclusive = sd.exclusive, ordered = sd.ordered,
                units = sd.units, sold = sd.sold, createdAt = now - sd.minutesOld * 60.0,
            }); // (in the catalog again straight away: Reindex)
        }
        nextNumber = (ushort)Mathf.Clamp(Mathf.Max(s.nextNumber, highest + 1), 1, ushort.MaxValue);

        int missing = 0;
        foreach (var d in designs) if (!registered.Contains(d.Id)) missing++;
        if (missing > 0)
            Debug.LogWarning($"[Saves] {missing} design(s) couldn't be made items again: the clothing they're made from is gone from the catalog.", this);
        Debug.Log($"[Saves] Designs: {designs.Count} back.", this);
    }
}
