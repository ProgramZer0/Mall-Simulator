using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Events' part of a save: the season and how far into it, the events running (and their time left), and each
/// event's trigger clocks (when it next rolls or repeats, whether its one-time start already happened, its starts
/// this season). Kept by each event's asset name, so reordering the Events list doesn't mix them up, and as
/// seconds (the network clock starts over every session).
/// </summary>
public partial class MallEventManager
{
    public string SaveKey => "events";
    public int SaveOrder => -20;

    [Serializable]
    private class SavedEvents
    {
        public string season;            // the current season's asset name (empty: none)
        public bool seasonRunning;
        public float secondsIntoSeason, secondsIntoSession;
        public List<SavedEventState> events = new();
    }

    [Serializable]
    private struct SavedEventState
    {
        public string name;
        public bool active;
        public float runFor, leftToRun;  // running: seconds since it started, and left
        public bool firedOnce;
        public float nextRepeatIn, nextRollIn;
        public int timesThisSeason;
    }

    public string CaptureSave(SaveTeams teams)
    {
        double now = NetworkManager.ServerTime.Time;
        var season = CurrentSeason;
        var s = new SavedEvents
        {
            season = season != null ? season.name : "",
            seasonRunning = seasonRunning,
            secondsIntoSeason = (float)(now - seasonStart),
            secondsIntoSession = (float)(now - sessionStart),
        };
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e == null) continue;
            var st = new SavedEventState
            {
                name = e.name,
                firedOnce = firedOnce != null && firedOnce[i],
                nextRepeatIn = nextRepeat != null ? (float)(nextRepeat[i] - now) : 0f,
                nextRollIn = nextRoll != null ? (float)(nextRoll[i] - now) : 0f,
                timesThisSeason = timesThisSeason != null ? timesThisSeason[i] : 0,
            };
            foreach (var a in active)
                if (a.eventIndex == i)
                {
                    st.active = true;
                    st.runFor = (float)(now - a.startTime);
                    st.leftToRun = (float)(a.endTime - now);
                }
            s.events.Add(st);
        }
        return JsonUtility.ToJson(s);
    }

    public void RestoreSave(string json, SaveTeams teams)
    {
        if (!IsServer || nextRoll == null) return;
        var s = JsonUtility.FromJson<SavedEvents>(json);
        if (s == null) return;
        double now = NetworkManager.ServerTime.Time;

        sessionStart = now - s.secondsIntoSession;
        seasonStart = now - s.secondsIntoSeason;
        int seasonIndex = seasons.FindIndex(x => x != null && x.name == s.season);
        if (seasonIndex >= 0)
        {
            currentSeason.Value = seasonIndex;
            seasonRunning = s.seasonRunning;
        }

        active.Clear();
        foreach (var st in s.events)
        {
            int i = events.FindIndex(x => x != null && x.name == st.name);
            if (i < 0) continue; // an event taken out of the list since
            firedOnce[i] = st.firedOnce;
            nextRepeat[i] = now + st.nextRepeatIn;
            nextRoll[i] = now + st.nextRollIn;
            timesThisSeason[i] = st.timesThisSeason;
            if (st.active && st.leftToRun > 0f)
                active.Add(new ActiveEvent { eventIndex = i, startTime = now - st.runFor, endTime = now + st.leftToRun });
        }
        MarketModifiers.Invalidate();
    }
}
