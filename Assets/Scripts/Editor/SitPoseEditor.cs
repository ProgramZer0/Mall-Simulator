using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

/// <summary>
/// Tools → Mall Sim → Animations → Pose Editor (sit, push).
/// Fixes a humanoid sit clip (thighs not level, leaning back, sinking into the seat) without leaving Unity:
/// pick the clip and a customer in the scene, move the sliders while it previews, then Save. The fix is baked
/// into a copy (Assets/Animations/Edited/&lt;folder&gt; &lt;clip&gt; Fixed.anim), so it costs nothing at runtime.
/// "Save + Use In Controllers" also swaps the copy in wherever the original clip is used.
/// Sliders are humanoid muscle amounts (1 = the avatar's limit for that muscle) added to every frame; for
/// Stand To Sit / Sit To Stand use Ramp In / Ramp Out so the standing end stays as it was.
/// </summary>
public class SitPoseEditor : EditorWindow
{
    private enum Ramp { WholeClip, RampIn, RampOut }

    private class Row
    {
        public string label, tip;
        public string[] props;
        public float range;
        public Row(string label, float range, string tip, params string[] props)
        { this.label = label; this.range = range; this.tip = tip; this.props = props; }
    }

    // What usually needs fixing on a sit. Both sides move together.
    private static readonly Row[] Rows =
    {
        new("Thighs Up / Down", 0.6f, "Upper Leg Front-Back. Lifts or drops the thighs at the hip: use this to get them level " +
            "(90° to the body).", "Left Upper Leg Front-Back", "Right Upper Leg Front-Back"),
        new("Knees Bend", 0.6f, "Lower Leg Stretch. Bends or straightens the knees (shins under the seat or out in front).",
            "Left Lower Leg Stretch", "Right Lower Leg Stretch"),
        new("Feet Up / Down", 0.6f, "Foot Up-Down. Flattens the feet on the floor.",
            "Left Foot Up-Down", "Right Foot Up-Down"),
        new("Knees Apart", 0.4f, "Upper Leg In-Out. Spreads or closes the knees.",
            "Left Upper Leg In-Out", "Right Upper Leg In-Out"),
        new("Lower Back Lean", 0.6f, "Spine Front-Back. Leans the body forward or back from the hips (sits up straight).",
            "Spine Front-Back"),
        new("Chest Lean", 0.6f, "Chest Front-Back (and Upper Chest). Fine lean of the upper body.",
            "Chest Front-Back", "UpperChest Front-Back"),
        new("Seat Height", 0.3f, "RootT.y. Raises or lowers the whole body (meters, roughly): out of or onto the seat.",
            "RootT.y"),
        new("Seat Forward / Back", 0.3f, "RootT.z. Moves the whole body forward or back on the seat (meters, roughly).",
            "RootT.z"),
        // Upper body (pushing, holding): with hand IK on a handle, these mostly change the arms' shape on the way there.
        new("Arms Up / Down", 0.6f, "Arm Down-Up. Raises or lowers both upper arms at the shoulder.",
            "Left Arm Down-Up", "Right Arm Down-Up"),
        new("Arms Forward / Back", 0.6f, "Arm Front-Back. Swings both upper arms forward or back.",
            "Left Arm Front-Back", "Right Arm Front-Back"),
        new("Elbows Bend", 0.6f, "Forearm Stretch. Bends or straightens both elbows.",
            "Left Forearm Stretch", "Right Forearm Stretch"),
        new("Shoulders Up / Down", 0.6f, "Shoulder Down-Up. Shrugs or drops both shoulders.",
            "Left Shoulder Down-Up", "Right Shoulder Down-Up"),
        new("Head Down / Up", 0.6f, "Head Nod Down-Up (and Neck). Tips the head and neck.",
            "Head Nod Down-Up", "Neck Nod Down-Up"),
    };

    [SerializeField] private AnimationClip source;
    [SerializeField] private GameObject model;
    [SerializeField] private Ramp ramp;
    [SerializeField] private float[] offsets = new float[Rows.Length];
    [SerializeField] private float time01 = 0.5f;
    [SerializeField] private bool previewing, showOriginal;

    private AnimationClip preview;
    private readonly Dictionary<string, Vector2> ranges = new(); // clip's min/max of each muscle row
    private Vector2 scroll;

    [MenuItem("Tools/Mall Sim/Animations/Pose Editor (sit, push)", priority = 0)]
    private static void Open() => GetWindow<SitPoseEditor>("Pose Editor").minSize = new Vector2(360, 520);

    private void OnDisable() => StopPreview();

    private void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        EditorGUILayout.HelpBox("Pick the ORIGINAL clip (the one in the FBX: a sit, the push...) and a character in the scene, " +
            "then Preview and move the sliders. Save bakes it into a Fixed copy. (Pushing: the hands go onto the handle by " +
            "themselves; fix the lean, shoulders and head here.)", MessageType.None);

        EditorGUI.BeginChangeCheck();
        var newSource = (AnimationClip)EditorGUILayout.ObjectField("Clip", source, typeof(AnimationClip), false);
        if (newSource != source) { SaveOffsets(); source = newSource; LoadOffsets(); MeasureRanges(); }
        model = (GameObject)EditorGUILayout.ObjectField(new GUIContent("Preview On", "A customer (with its Animator and " +
            "Avatar) in the open scene. Put it on a bench to judge the seat."), model, typeof(GameObject), true);
        ramp = (Ramp)EditorGUILayout.EnumPopup(new GUIContent("Apply", "Whole Clip: sitting idles. Ramp In: Stand To Sit " +
            "(none at the start, all of it at the end). Ramp Out: Sit To Stand."), ramp);

        if (source != null && AssetDatabase.GetAssetPath(source).EndsWith(" Fixed.anim"))
            EditorGUILayout.HelpBox("This is already a Fixed copy: pick the original clip instead, or the changes stack.",
                MessageType.Warning);
        if (source != null && !source.humanMotion)
            EditorGUILayout.HelpBox("Not a humanoid clip: set the FBX's Rig to Humanoid first.", MessageType.Warning);

        EditorGUILayout.Space();
        for (int i = 0; i < Rows.Length; i++)
        {
            var r = Rows[i];
            offsets[i] = EditorGUILayout.Slider(new GUIContent(r.label, r.tip), offsets[i], -r.range, r.range);
            if (ranges.TryGetValue(r.props[0], out var mm) && !r.props[0].StartsWith("Root"))
            {
                float lo = mm.x + offsets[i], hi = mm.y + offsets[i];
                bool limit = lo < -0.98f || hi > 0.98f;
                var style = limit ? EditorStyles.boldLabel : EditorStyles.miniLabel;
                EditorGUILayout.LabelField(" ", $"clip {mm.x:0.00}…{mm.y:0.00}" + (limit ? "  → at the avatar's limit " +
                    "(widen it in the Avatar's Muscles tab, or the extra does nothing)" : ""), style);
            }
        }
        if (GUILayout.Button("Reset Sliders")) for (int i = 0; i < offsets.Length; i++) offsets[i] = 0f;

        EditorGUILayout.Space();
        using (new EditorGUILayout.HorizontalScope())
        {
            GUI.enabled = source != null && model != null;
            if (GUILayout.Button(previewing ? "Stop Preview" : "Preview")) { if (previewing) StopPreview(); else previewing = true; }
            GUI.enabled = true;
            showOriginal = GUILayout.Toggle(showOriginal, "Show Original", "Button", GUILayout.Width(110));
        }
        time01 = EditorGUILayout.Slider("Time", time01, 0f, 1f);
        bool changed = EditorGUI.EndChangeCheck();

        EditorGUILayout.Space();
        GUI.enabled = source != null && source.humanMotion;
        if (GUILayout.Button("Save Fixed Copy")) Save(false);
        if (GUILayout.Button("Save + Use In Controllers")) Save(true);
        GUI.enabled = true;
        EditorGUILayout.EndScrollView();

        if (changed) { SaveOffsets(); preview = null; }
        if (previewing) Sample();
    }

    // ---------- preview ----------

    private void Sample()
    {
        if (source == null || model == null) { StopPreview(); return; }
        if (preview == null) preview = Build(source);
        var clip = showOriginal ? source : preview;
        if (!AnimationMode.InAnimationMode()) AnimationMode.StartAnimationMode();
        AnimationMode.BeginSampling();
        AnimationMode.SampleAnimationClip(model, clip, time01 * clip.length);
        AnimationMode.EndSampling();
        SceneView.RepaintAll();
    }

    private void StopPreview()
    {
        previewing = false;
        if (AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
    }

    // ---------- the fixed clip ----------

    private float OffsetFor(string prop)
    {
        for (int i = 0; i < Rows.Length; i++)
            if (Array.IndexOf(Rows[i].props, prop) >= 0) return offsets[i];
        return 0f;
    }

    /// <summary>The source with the offsets added (ramped for stand/sit clips).</summary>
    private AnimationClip Build(AnimationClip src)
    {
        var dst = new AnimationClip { frameRate = src.frameRate, name = src.name + " Fixed" };
        float len = Mathf.Max(src.length, 0.0001f);
        foreach (var b in AnimationUtility.GetCurveBindings(src))
        {
            var curve = AnimationUtility.GetEditorCurve(src, b);
            float off = b.type == typeof(Animator) ? OffsetFor(b.propertyName) : 0f;
            if (off != 0f && curve != null)
            {
                // Linear ramp: weight w(t), slope dw/dt added to the tangents so the curve stays smooth.
                float slope = ramp == Ramp.RampIn ? off / len : ramp == Ramp.RampOut ? -off / len : 0f;
                var keys = curve.keys;
                for (int k = 0; k < keys.Length; k++)
                {
                    float t = keys[k].time / len;
                    float w = ramp == Ramp.RampIn ? t : ramp == Ramp.RampOut ? 1f - t : 1f;
                    keys[k].value += off * w;
                    keys[k].inTangent += slope;
                    keys[k].outTangent += slope;
                }
                curve.keys = keys;
            }
            AnimationUtility.SetEditorCurve(dst, b, curve);
        }
        foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(src))
            AnimationUtility.SetObjectReferenceCurve(dst, b, AnimationUtility.GetObjectReferenceCurve(src, b));
        AnimationUtility.SetAnimationClipSettings(dst, AnimationUtility.GetAnimationClipSettings(src));
        AnimationUtility.SetAnimationEvents(dst, AnimationUtility.GetAnimationEvents(src));
        return dst;
    }

    private void Save(bool useInControllers)
    {
        var built = Build(source);
        string srcPath = AssetDatabase.GetAssetPath(source);
        // "Assets/Animations/CustomerMale/clips/..." → "CustomerMale" so male/female clips of the same name don't clash.
        var parts = srcPath.Split('/');
        string folder = parts.Length > 3 && parts[1] == "Animations" ? parts[2] + " " : "";
        const string dir = "Assets/Animations/Edited";
        if (!AssetDatabase.IsValidFolder(dir)) AssetDatabase.CreateFolder("Assets/Animations", "Edited");
        string path = $"{dir}/{folder}{source.name} Fixed.anim";

        var existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        AnimationClip saved;
        if (existing != null) // keep its GUID so anything already using it stays linked
        {
            built.name = existing.name;
            EditorUtility.CopySerialized(built, existing);
            EditorUtility.SetDirty(existing);
            saved = existing;
        }
        else
        {
            AssetDatabase.CreateAsset(built, path);
            saved = built;
        }
        AssetDatabase.SaveAssets();

        int swapped = useInControllers ? UseInControllers(source, saved) : 0;
        Debug.Log($"[SitPoseEditor] Saved {path}" + (useInControllers ? $"; swapped into {swapped} state(s)/blend " +
            "tree slot(s)." : ". Drag it into the Animator state to use it."), saved);
        EditorGUIUtility.PingObject(saved);
    }

    private static int UseInControllers(AnimationClip from, AnimationClip to)
    {
        int n = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:AnimatorController"))
        {
            var ac = AssetDatabase.LoadAssetAtPath<AnimatorController>(AssetDatabase.GUIDToAssetPath(guid));
            if (ac == null) continue;
            int before = n;
            foreach (var layer in ac.layers) n += Swap(layer.stateMachine, from, to);
            if (n != before) EditorUtility.SetDirty(ac);
        }
        AssetDatabase.SaveAssets();
        return n;
    }

    private static int Swap(AnimatorStateMachine sm, AnimationClip from, AnimationClip to)
    {
        int n = 0;
        foreach (var cs in sm.states)
        {
            if (cs.state.motion == from) { Undo.RecordObject(cs.state, "Use Fixed Sit Clip"); cs.state.motion = to; n++; EditorUtility.SetDirty(cs.state); }
            else if (cs.state.motion is BlendTree bt) n += Swap(bt, from, to);
        }
        foreach (var child in sm.stateMachines) n += Swap(child.stateMachine, from, to);
        return n;
    }

    private static int Swap(BlendTree bt, AnimationClip from, AnimationClip to)
    {
        int n = 0;
        var kids = bt.children;
        for (int i = 0; i < kids.Length; i++)
        {
            if (kids[i].motion == from) { kids[i].motion = to; n++; }
            else if (kids[i].motion is BlendTree sub) n += Swap(sub, from, to);
        }
        if (n > 0) { bt.children = kids; EditorUtility.SetDirty(bt); }
        return n;
    }

    // ---------- helpers ----------

    private void MeasureRanges()
    {
        ranges.Clear();
        if (source == null) return;
        foreach (var b in AnimationUtility.GetCurveBindings(source))
        {
            if (b.type != typeof(Animator)) continue;
            var c = AnimationUtility.GetEditorCurve(source, b);
            if (c == null || c.length == 0) continue;
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var k in c.keys) { lo = Mathf.Min(lo, k.value); hi = Mathf.Max(hi, k.value); }
            ranges[b.propertyName] = new Vector2(lo, hi);
        }
    }

    // Sliders remembered per clip, so reopening a clip picks up where you left off.
    private string PrefKey => source == null ? null :
        "MallSim.SitPose." + AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)) + "." + source.name;

    private void SaveOffsets()
    {
        if (PrefKey == null) return;
        EditorPrefs.SetString(PrefKey, ((int)ramp) + ";" + string.Join(";", Array.ConvertAll(offsets,
            f => f.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    private void LoadOffsets()
    {
        offsets = new float[Rows.Length];
        ramp = Ramp.WholeClip;
        if (PrefKey == null || !EditorPrefs.HasKey(PrefKey))
        {
            if (source != null && source.name.ToLower().Contains("stand to sit")) ramp = Ramp.RampIn;
            if (source != null && source.name.ToLower().Contains("sit to stand")) ramp = Ramp.RampOut;
            return;
        }
        var p = EditorPrefs.GetString(PrefKey).Split(';');
        if (p.Length > 0 && int.TryParse(p[0], out int r)) ramp = (Ramp)r;
        for (int i = 0; i < offsets.Length && i + 1 < p.Length; i++)
            float.TryParse(p[i + 1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out offsets[i]);
    }

    private void OnEnable()
    {
        if (offsets == null || offsets.Length != Rows.Length) offsets = new float[Rows.Length];
        MeasureRanges();
    }
}
