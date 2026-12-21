using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

/// <summary>
/// Tools → Mall Sim → Animations → Push With Arms Only.
/// The push pose (Pushing Cart / Push Stroller) played on the Arms / UpperBody layers, whose masks also take the
/// back and chest (and the head on customers), so the clip's lean took over the upper body. This moves every push
/// state in the Animator Controllers under Assets/Animations onto its own "Push" layer (last, weight 1, IK Pass for
/// the hands on the handle; weight 0, faded in by HandsOnHandle while a Push… bool is on) with an arms-only mask: the legs, back and head keep walking / idling as usual, and the
/// arms reach for the handle. Safe to run again (it finishes or re-checks a controller's Push layer).
/// </summary>
public static class PushArmsOnlyTool
{
    private const string LayerName = "Push";

    [MenuItem("Tools/Mall Sim/Animations/Push With Arms Only", priority = 1)]
    private static void Run()
    {
        var log = new List<string>();
        foreach (var guid in AssetDatabase.FindAssets("t:AnimatorController", new[] { "Assets/Animations" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var ac = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            if (ac != null) log.Add($"{System.IO.Path.GetFileName(path)}: {Process(ac, path)}");
        }
        AssetDatabase.SaveAssets();
        Debug.Log("[Push] Arms-only push:\n  " + string.Join("\n  ", log));
    }

    private static bool IsPush(AnimatorState s) =>
        s != null && (s.name.IndexOf("Push", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                      (s.motion != null && s.motion.name.IndexOf("Push", System.StringComparison.OrdinalIgnoreCase) >= 0));

    // Safe to run again: finds (or makes) the Push layer and its mask, moves any push states still on other layers,
    // and (re)applies the layer's settings, so a controller left half done is finished.
    private static string Process(AnimatorController ac, string path)
    {
        var layers = ac.layers;
        int pushLayer = System.Array.FindIndex(layers, l => l.name == LayerName);

        // Push states still on other layers, with what starts them (names read now: they're removed below).
        var found = new List<(int layer, AnimatorStateMachine sm, AnimatorState state, string name, AnimatorCondition[] when)>();
        for (int li = 0; li < layers.Length; li++)
        {
            if (li == pushLayer) continue;
            foreach (var (sm, st) in States(layers[li].stateMachine))
                if (IsPush(st)) found.Add((li, sm, st, st.name, StartConditions(layers[li].stateMachine, st)));
        }
        if (pushLayer < 0 && found.Count == 0) return "no push state: nothing to do.";

        // The arms-only mask: the one made before, else a new one from the push layer's mask (transforms kept).
        string dir = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        string maskPath = dir + "/" + ac.name + " PushArms.mask";
        var mask = AssetDatabase.LoadAssetAtPath<AvatarMask>(maskPath);
        if (mask == null)
        {
            var from = found.Count > 0 ? layers[found[0].layer].avatarMask : null;
            mask = new AvatarMask { name = ac.name + " PushArms" };
            if (from != null)
            {
                mask.transformCount = from.transformCount;
                for (int i = 0; i < from.transformCount; i++)
                {
                    mask.SetTransformPath(i, from.GetTransformPath(i));
                    mask.SetTransformActive(i, from.GetTransformActive(i));
                }
            }
            AssetDatabase.CreateAsset(mask, maskPath);
        }
        for (int p = 0; p < (int)AvatarMaskBodyPart.LastBodyPart; p++)
        {
            var part = (AvatarMaskBodyPart)p;
            bool arms = part is AvatarMaskBodyPart.LeftArm or AvatarMaskBodyPart.RightArm or AvatarMaskBodyPart.LeftFingers
                or AvatarMaskBodyPart.RightFingers or AvatarMaskBodyPart.LeftHandIK or AvatarMaskBodyPart.RightHandIK;
            mask.SetHumanoidBodyPartActive(part, arms);
        }
        EditorUtility.SetDirty(mask);

        // The Push layer and its "Not Pushing" state.
        if (pushLayer < 0)
        {
            ac.AddLayer(LayerName);
            layers = ac.layers;
            pushLayer = layers.Length - 1;
        }
        var psm = layers[pushLayer].stateMachine;
        var none = psm.states.Select(c => c.state).FirstOrDefault(x => x != null && x.name == "Not Pushing") ?? psm.AddState("Not Pushing");
        none.motion = null;
        none.writeDefaultValues = false;
        psm.defaultState = none;

        var moved = new List<string>();
        foreach (var (li, sm, st, name, when) in found)
        {
            if (when.Length == 0) { moved.Add($"'{name}' NOT moved (nothing starts it: no conditions)"); continue; }
            var copy = psm.states.Select(c => c.state).FirstOrDefault(x => x != null && x.name == name);
            if (copy == null)
            {
                copy = psm.AddState(name);
                copy.motion = st.motion;
                copy.speed = st.speed;
                copy.speedParameter = st.speedParameter;
                copy.speedParameterActive = st.speedParameterActive;
                copy.cycleOffset = st.cycleOffset;
                copy.mirror = st.mirror;
                copy.writeDefaultValues = st.writeDefaultValues;
                var on = none.AddTransition(copy);
                on.hasExitTime = false;
                on.duration = 0.2f;
                foreach (var c in when) on.AddCondition(c.mode, c.threshold, c.parameter);
                foreach (var c in when)
                {
                    // Off when any start condition stops holding.
                    var off = copy.AddTransition(none);
                    off.hasExitTime = false;
                    off.duration = 0.2f;
                    off.AddCondition(Opposite(c.mode), c.threshold, c.parameter);
                }
            }
            string from = layers[li].name;
            string conds = string.Join(" and ", when.Select(c => $"{c.parameter} {c.mode}"));
            sm.RemoveState(st); // (gone from the old layer, its transitions with it)
            moved.Add($"'{name}' (from {from}, when {conds})");
        }

        // Settings, every time (a run stopped half way left them unset).
        layers[pushLayer].defaultWeight = 0f; // (HandsOnHandle fades it in while a Push… bool is on)
        layers[pushLayer].avatarMask = mask;
        layers[pushLayer].iKPass = true;
        for (int li = 0; li < layers.Length; li++)
            if (layers[li].name is "Arms" or "UpperBody") layers[li].iKPass = false; // (the Head layer keeps its own)
        ac.layers = layers;
        EditorUtility.SetDirty(ac);
        int pushStates = psm.states.Count(c => c.state != null && c.state != none);
        return (moved.Count > 0 ? $"moved {string.Join(", ", moved)}; " : "nothing left to move; ") +
               $"Push layer has {pushStates} push state(s), mask {System.IO.Path.GetFileName(maskPath)}, weight 0, IK on.";
    }

    private static IEnumerable<(AnimatorStateMachine, AnimatorState)> States(AnimatorStateMachine sm)
    {
        foreach (var cs in sm.states) yield return (sm, cs.state);
        foreach (var child in sm.stateMachines)
            foreach (var x in States(child.stateMachine)) yield return x;
    }

    // What starts a state: the conditions on the first transition into it (from Any State or another state).
    private static AnimatorCondition[] StartConditions(AnimatorStateMachine root, AnimatorState target)
    {
        foreach (var t in AllTransitions(root))
            if (t.destinationState == target && t.conditions.Length > 0) return t.conditions;
        return new AnimatorCondition[0];
    }

    private static IEnumerable<AnimatorStateTransition> AllTransitions(AnimatorStateMachine sm)
    {
        foreach (var t in sm.anyStateTransitions) yield return t;
        foreach (var cs in sm.states)
            foreach (var t in cs.state.transitions) yield return t;
        foreach (var child in sm.stateMachines)
            foreach (var t in AllTransitions(child.stateMachine)) yield return t;
    }

    private static AnimatorConditionMode Opposite(AnimatorConditionMode m) => m switch
    {
        AnimatorConditionMode.If => AnimatorConditionMode.IfNot,
        AnimatorConditionMode.IfNot => AnimatorConditionMode.If,
        AnimatorConditionMode.Greater => AnimatorConditionMode.Less,
        AnimatorConditionMode.Less => AnimatorConditionMode.Greater,
        AnimatorConditionMode.Equals => AnimatorConditionMode.NotEqual,
        AnimatorConditionMode.NotEqual => AnimatorConditionMode.Equals,
        _ => m,
    };
}
