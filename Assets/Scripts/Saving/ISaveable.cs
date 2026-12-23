using System.Collections.Generic;

/// <summary>
/// Something in the mall scene that goes into a save (host only). SaveSystem finds every one in the scene when
/// saving and loading. Capture returns its part as JSON (JsonUtility of a [Serializable] class); Restore puts it
/// back from that JSON. Team ids in a save are mapped to this session's ids through SaveTeams.
/// </summary>
public interface ISaveable
{
    /// <summary>Unique in the save ("economy", "plot:12").</summary>
    string SaveKey { get; }
    /// <summary>Lower restores first (stores before what's in them).</summary>
    int SaveOrder { get; }
    string CaptureSave(SaveTeams teams);
    void RestoreSave(string json, SaveTeams teams);
}

/// <summary>
/// Teams across sessions. A team's id is its founder's connection id, which changes every session, so a save
/// keeps each team with its players' names, and loading gives each saved team a new id here. Players with those
/// names get their team back when they join (SaveSystem.TryClaimTeam).
/// </summary>
public class SaveTeams
{
    /// <summary>Saved team ids get these new ids on load (far above any connection id).</summary>
    public const ulong LoadedBase = 1_000_000_000UL;

    private readonly Dictionary<ulong, ulong> map = new();
    private readonly HashSet<ulong> used = new();

    /// <summary>Saving: note a team id the save uses (so it's in the save's team list).</summary>
    public ulong Note(ulong teamId)
    {
        if (teamId != StorePlot.NoOwner) used.Add(teamId);
        return teamId;
    }

    public IEnumerable<ulong> Used => used;

    /// <summary>Loading: a saved team id → its id this session (no owner stays no owner).</summary>
    public ulong Map(ulong savedId)
    {
        if (savedId == StorePlot.NoOwner) return savedId;
        if (!map.TryGetValue(savedId, out var live)) map[savedId] = live = LoadedBase + (ulong)map.Count;
        return live;
    }

    public bool Has(ulong savedId) => map.ContainsKey(savedId);
}
