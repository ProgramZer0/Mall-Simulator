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
/// arms reach for the handle. Run once; running again skips controllers that already have a Push layer.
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

    private static string Process(AnimatorController ac, string path)
    {
        if (ac.layers.Any(l => l.name == LayerName)) return "already has a Push layer: skipped.";

        // The push states, the layer they're on, and the conditions that start them.
        var found = new List<(int layer, AnimatorStateMachine sm, AnimatorState state, AnimatorCondition[] when)>();
        var layers = ac.layers;
        for (int li = 0; li < layers.Length; li++)
            foreach (var (sm, st) in States(layers[li].stateMachine))
                if (IsPush(st)) found.Add((li, sm, st, StartConditions(layers[li].stateMachine, st)));
        if (found.Count == 0) return "no push state: nothing to do.";

        // Arms-only mask, from the push layer's mask (its transforms kept), body and head off.
        var from = layers[found[0].layer].avatarMask;
        var mask = new AvatarMask { name = ac.name + " PushArms" };
        for (int p = 0; p < (int)AvatarMaskBodyPart.LastBodyPart; p++)
        {
            var part = (AvatarMaskBodyPart)p;
            bool arms = part is AvatarMaskBodyPart.LeftArm or AvatarMaskBodyPart.RightArm or AvatarMaskBodyPart.LeftFingers
                or AvatarMaskBodyPart.RightFingers or AvatarMaskBodyPart.LeftHandIK or AvatarMaskBodyPart.RightHandIK;
            mask.SetHumanoidBodyPartActive(part, arms);
        }
        if (from != null)
        {
            mask.transformCount = from.transformCount;
            for (int i = 0; i < from.transformCount; i++)
            {
                mask.SetTransformPath(i, from.GetTransformPath(i));
                mask.SetTransformActive(i, from.GetTransformActive(i));
            }
        }
        string maskPath = AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.GetDirectoryName(path) + "/" + mask.name + ".mask");
        AssetDatabase.CreateAsset(mask, maskPath);

        // The Push layer: "Not Pushing" (nothing) and each push state, switched by the same conditions.
        ac.AddLayer(LayerName);
        layers = ac.layers;
        int pushLayer = layers.Length - 1;
        layers[pushLayer].defaultWeight = 0f; // (HandsOnHandle fades it in while a Push… bool is on)
        layers[pushLayer].avatarMask = mask;
        layers[pushLayer].iKPass = true;
        var psm = layers[pushLayer].stateMachine;
        var none = psm.AddState("Not Pushing");
        none.writeDefaultValues = false;
        psm.defaultState = none;
        var moved = new List<string>();
        foreach (var (li, sm, st, when) in found)
        {
            if (when.Length == 0) { moved.Add($"'{st.name}' NOT moved (nothing starts it: no conditions)"); continue; }
            var copy = psm.AddState(st.name);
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
            sm.RemoveState(st); // (gone from the old layer, its transitions with it)
            moved.Add($"'{st.name}' (from {layers[li].name}, when {string.Join(" and ", when.Select(c => $"{c.parameter} {c.mode}"))})");
        }
        // The old layers don't need IK any more for the push (the head layer keeps its own).
        foreach (int li in found.Select(f => f.layer).Distinct())
            if (layers[li].name is "Arms" or "UpperBody") layers[li].iKPass = false;
        ac.layers = layers;
        EditorUtility.SetDirty(ac);
        return $"moved {string.Join(", ", moved)} to a Push layer with mask {System.IO.Path.GetFileName(maskPath)}.";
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
