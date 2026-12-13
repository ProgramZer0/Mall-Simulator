using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>
/// The Design Station's full-screen designer (DesignStation opens it; made by code, nothing to set up).
///
/// Left: the clothing piece in 3D (the player's own model's mesh, so the picture lines up when it's worn), to
/// paint on. Tools: Brush, Eraser, Fill (the patch of one color under the click), Stamp (ClothingDesigns'
/// Stamps), Fill All, Clear, Undo / Redo, brush and stamp sizes, and the palette's colors (the ones the clothing
/// comes in). Left-drag paints, right-drag turns it, the wheel zooms. Ctrl+Z / Ctrl+Y undo and redo; [ and ]
/// change the size.
/// Right: the Clothing Maker's steps (pick the clothing, its quality, background texture, color, trim; then
/// name, price, crates, Limited / Exclusive, Make it), sending the picture with the design.
///
/// The picture is ClothingDesigns.PaintSize square, in palette ids, wrapped round the body (DesignWrap): painting
/// a spot of the piece paints that spot of the body, so the design fits any piece (switching pieces keeps it).
/// Unpainted pixels show the background (the texture and color picked). Painting needs the player model's
/// clothing meshes to have Read/Write on (their import settings).
/// </summary>
public class DesignStationScreen : MonoBehaviour
{
    private static DesignStationScreen instance;

    /// <summary>Is the designer open (on this machine)?</summary>
    public static bool IsOpen => instance != null && instance.open;

    public static void Open()
    {
        if (instance == null)
        {
            var go = new GameObject("Design Station Screen");
            instance = go.AddComponent<DesignStationScreen>();
            instance.BuildUI();
        }
        instance.Show();
    }

    private const int N = ClothingDesigns.PaintSize;
    private static readonly Vector3 StagePosition = new(0f, -5000f, 0f); // far under the mall: the camera sees only this

    private enum Tool { Brush, Eraser, Fill, Stamp }

    private bool open;
    private readonly PhoneUI.Style style = new() { rowHeight = 34f, fontSize = 18f, smallFontSize = 15f };

    // UI
    private Canvas canvas;
    private RawImage view;
    private RectTransform toolbar, palettePanel;
    private TMP_Text info;
    private ClothingMakerApp app;

    // The stage: the piece, a camera, lights.
    private Transform stage, modelRoot;
    private Camera cam;
    private RenderTexture target;
    private readonly List<MeshCollider> paintable = new();
    private readonly List<Renderer> mainParts = new(), trimParts = new();
    private readonly Dictionary<MeshCollider, int> mainSubmesh = new(); // a mesh with several materials: only its cloth is painted
    private PlayerBody.Piece piece;
    private float yaw = 180f, pitch = 8f, distance = 2f;
    private Vector3 focus;

    // The picture.
    private readonly byte[] pixels = new byte[N * N];
    private Color32[] background, palette;
    // Each paintable mesh shown with the picture laid on it (its own texture, through its map).
    private readonly List<(Renderer r, Texture2D tex, DesignWrap.Map map, Color32[] colors)> shown = new();
    private bool dirty;
    private readonly List<byte[]> undo = new(), redo = new();
    private const int MaxUndo = 30;

    private Tool tool = Tool.Brush;
    private byte paint = 1;
    private int size = 10, stampIndex, stampSize = 80; // (pixels across, of the picture wrapped round the body)
    private static readonly int[] Sizes = { 3, 6, 10, 16, 26, 40 };

    private ItemDef shownTemplate;
    private byte shownTexture, shownColor, shownTrim;
    private bool stroking, orbiting;
    private Vector2 lastUV;
    private float lastRadius = 0.15f; // how far the last painted spot was from the body's middle (for round brushes)
    private Vector3 lastMouse;

    private static ulong LocalTeam
    {
        get
        {
            var nm = NetworkManager.Singleton;
            return nm != null ? MallManager.GetTeamOf(nm.LocalClientId) : 0;
        }
    }

    /* ========================= OPEN / CLOSE ========================= */

    private void Show()
    {
        open = true;
        canvas.enabled = true;
        UIState.OpenMenu(this);
        System.Array.Clear(pixels, 0, pixels.Length);
        undo.Clear(); redo.Clear();
        shownTemplate = null;
        app.OnAppOpened();
        app.StartOver();
        palette = ClothingDesigns.PaletteTable();
        Refresh(force: true);
        if (cam != null) cam.enabled = true;
    }

    private void Close()
    {
        open = false;
        stroking = orbiting = false;
        canvas.enabled = false;
        app.OnAppClosed();
        if (cam != null) cam.enabled = false;
        ClearModel();
        UIState.CloseMenu(this);
    }

    private void OnDestroy()
    {
        if (instance == this) instance = null;
        UIState.CloseMenu(this);
        if (target != null) target.Release();
        ClearShown();
        if (stage != null) Destroy(stage.gameObject);
    }

    /* ========================= BUILDING THE SCREEN ========================= */

    private void BuildUI()
    {
        canvas = gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 900;
        var scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;
        gameObject.AddComponent<GraphicRaycaster>();
        var root = (RectTransform)transform;

        var bg = Panel("Background", root, new Color(0.07f, 0.08f, 0.1f, 0.97f));
        Stretch(bg, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);

        // Left: tools, the piece, colors.
        var left = Panel("Painter", root, new Color(0, 0, 0, 0));
        Stretch(left, Vector2.zero, new Vector2(0.66f, 1f), new Vector2(16f, 16f), new Vector2(-8f, -16f));
        toolbar = Panel("Tools", left, new Color(0, 0, 0, 0));
        Stretch(toolbar, new Vector2(0f, 1f), Vector2.one, new Vector2(0f, -92f), Vector2.zero);
        palettePanel = Panel("Colors", left, new Color(0, 0, 0, 0));
        Stretch(palettePanel, Vector2.zero, new Vector2(1f, 0f), Vector2.zero, new Vector2(0f, 130f));
        var viewRT = Panel("View", left, new Color(0, 0, 0, 0));
        Stretch(viewRT, Vector2.zero, Vector2.one, new Vector2(0f, 170f), new Vector2(0f, -96f));
        Destroy(viewRT.GetComponent<Image>());
        view = viewRT.gameObject.AddComponent<RawImage>();
        var infoRT = Panel("Info", left, new Color(0, 0, 0, 0));
        Stretch(infoRT, Vector2.zero, new Vector2(1f, 0f), new Vector2(0f, 134f), new Vector2(0f, 166f));
        info = Label(infoRT, "", 16f, TextAlignmentOptions.MidlineLeft);

        // Right: the Clothing Maker, and Close.
        var right = Panel("Maker", root, new Color(0.11f, 0.13f, 0.17f, 1f));
        Stretch(right, new Vector2(0.66f, 0f), Vector2.one, new Vector2(8f, 16f), new Vector2(-16f, -16f));
        var close = SmallButton(right, "Close (Esc)", 0f, 0f, 150f, 40f, Close);
        var crt = (RectTransform)close.transform;
        crt.anchorMin = crt.anchorMax = crt.pivot = Vector2.one;
        crt.anchoredPosition = new Vector2(-8f, -8f);
        var appRT = Panel("Clothing Maker", right, new Color(0, 0, 0, 0));
        Stretch(appRT, Vector2.zero, Vector2.one, new Vector2(8f, 8f), new Vector2(-8f, -56f));
        Destroy(appRT.GetComponent<Image>());
        app = appRT.gameObject.AddComponent<ClothingMakerApp>();
        app.AtStation = true;
        app.Picture = () => (byte[])pixels.Clone();

        BuildToolbar();
        canvas.enabled = false;
    }

    private void BuildToolbar()
    {
        foreach (Transform c in toolbar) Destroy(c.gameObject);
        float x = 0f, h = 40f;
        void B(string label, UnityAction a, float width = 112f)
        {
            SmallButton(toolbar, label, x, 0f, width, h, a);
            x += width + 6f;
        }
        string Mark(Tool t, string name) => tool == t ? $"<b>> {name}</b>" : name;
        B(Mark(Tool.Brush, "Brush"), () => SetTool(Tool.Brush));
        B(Mark(Tool.Eraser, "Eraser"), () => SetTool(Tool.Eraser));
        B(Mark(Tool.Fill, "Fill"), () => SetTool(Tool.Fill));
        B(Mark(Tool.Stamp, "Stamp"), () => SetTool(Tool.Stamp));
        B("Size -", () => ChangeSize(-1), 84f);
        B("Size +", () => ChangeSize(1), 84f);
        x = 0f;
        float row2 = 46f;
        void B2(string label, UnityAction a, float width = 112f)
        {
            SmallButton(toolbar, label, x, row2, width, h, a);
            x += width + 6f;
        }
        B2("Undo", Undo);
        B2("Redo", Redo);
        B2("Fill All", () => Act(() => System.Array.Fill(pixels, paint)));
        B2("Clear", () => Act(() => System.Array.Clear(pixels, 0, pixels.Length)));
        B2("< Stamp", () => { stampIndex--; SetTool(Tool.Stamp); }, 96f);
        B2("Stamp >", () => { stampIndex++; SetTool(Tool.Stamp); }, 96f);
    }

    private void BuildPalette()
    {
        foreach (Transform c in palettePanel) Destroy(c.gameObject);
        var p = PaintPalette.Instance;
        if (p == null) return;
        ulong team = LocalTeam;
        var ids = new List<byte>();
        for (int i = 1; i <= p.Count; i++)
            if (shownTemplate == null || ColorRules.Allows(shownTemplate, (byte)i, team, out _)) ids.Add((byte)i);
        if (ids.Count > 0 && !ids.Contains(paint)) paint = ids[0];
        const float s = 34f, gap = 5f;
        float width = Mathf.Max(s, palettePanel.rect.width > 1f ? palettePanel.rect.width : 1200f);
        int columns = Mathf.Max(1, Mathf.FloorToInt(width / (s + gap)));
        for (int k = 0; k < ids.Count; k++)
        {
            byte id = ids[k];
            var go = new GameObject("Color " + PaintPalette.NameOf(id), typeof(RectTransform), typeof(Image), typeof(Button));
            var rt = (RectTransform)go.transform;
            rt.SetParent(palettePanel, false);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(k % columns * (s + gap), -(k / columns) * (s + gap));
            rt.sizeDelta = new Vector2(s, s);
            var img = go.GetComponent<Image>();
            PaintPalette.StyleSwatch(img, id, Color.white, false);
            if (id == paint)
            {
                var o = go.AddComponent<Outline>();
                o.effectColor = Color.white;
                o.effectDistance = new Vector2(3f, -3f);
            }
            go.GetComponent<Button>().onClick.AddListener(() =>
            {
                paint = id;
                if (tool == Tool.Eraser) tool = Tool.Brush;
                BuildToolbar();
                BuildPalette();
            });
        }
    }

    /* ========================= FOLLOWING THE MAKER'S PICKS ========================= */

    private void Refresh(bool force = false)
    {
        var t = app.Template;
        if (force || t != shownTemplate)
        {
            shownTemplate = t;
            // (The picture is on the body, so it stays: it fits the new piece too.)
            BuildModel();
            BuildPalette();
            force = true;
        }
        if (force || app.TextureIndex != shownTexture || app.MainColor != shownColor)
        {
            shownTexture = app.TextureIndex;
            shownColor = app.MainColor;
            var cd = ClothingDesigns.Instance;
            background = cd != null ? cd.Background(shownTexture, shownColor) : new Color32[DesignWrap.BakeSize * DesignWrap.BakeSize];
            dirty = true;
        }
        if (force || app.TrimColorId != shownTrim)
        {
            shownTrim = app.TrimColorId;
            ColorTrim();
        }
    }

    /* ========================= THE STAGE ========================= */

    private void EnsureStage()
    {
        if (stage != null) return;
        stage = new GameObject("Design Station Stage").transform;
        stage.position = StagePosition;
        modelRoot = new GameObject("Piece").transform;
        modelRoot.SetParent(stage, false);
        var camGO = new GameObject("Design Station Camera");
        camGO.transform.SetParent(stage, false);
        cam = camGO.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.2f, 0.22f, 0.26f);
        cam.nearClipPlane = 0.02f;
        cam.farClipPlane = 30f;
        cam.fieldOfView = 30f;
        cam.depth = -50f;
        target = new RenderTexture(1024, 1024, 24) { name = "Design Station View", antiAliasing = 4 };
        cam.targetTexture = target;
        view.texture = target;
        // Lights that only reach the stage (it's far from everything else).
        foreach (var (pos, intensity) in new[] { (new Vector3(0.6f, 0.8f, -1.2f), 2.2f), (new Vector3(-0.8f, 0.4f, 1.4f), 1.2f) })
        {
            var l = new GameObject("Light").AddComponent<Light>();
            l.transform.SetParent(camGO.transform, false);
            l.transform.localPosition = pos;
            l.type = LightType.Point;
            l.range = 12f;
            l.intensity = intensity;
        }
    }

    private void ClearShown()
    {
        foreach (var s in shown) if (s.tex != null) Destroy(s.tex);
        shown.Clear();
    }

    private void ClearModel()
    {
        paintable.Clear(); mainParts.Clear(); trimParts.Clear(); mainSubmesh.Clear();
        ClearShown();
        if (modelRoot == null) return;
        foreach (Transform c in modelRoot) Destroy(c.gameObject);
    }

    // The piece from the player's own model, as it is unposed (its mesh), the main mesh paintable.
    private void BuildModel()
    {
        EnsureStage();
        ClearModel();
        var clothes = PlayerBody.Clothes;
        int index = shownTemplate != null ? PlayerBody.PieceIn(clothes, shownTemplate) : -1;
        var body = PlayerBody.Local != null ? PlayerBody.Local.ActiveModel : null;
        if (index < 0 || body == null) return;
        piece = clothes[index];
        var bounds = new Bounds();
        bool any = false;
        foreach (var r in body.GetComponentsInChildren<Renderer>(true))
        {
            if (PlayerBody.PieceOfRenderer(clothes, r, body.transform, out var role) != index) continue;
            Mesh mesh = r is SkinnedMeshRenderer smr ? smr.sharedMesh : r.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;
            if (mesh == null) continue;
            var go = new GameObject(r.name);
            go.transform.SetParent(modelRoot, false);
            Matrix4x4 rel = body.transform.worldToLocalMatrix * r.transform.localToWorldMatrix;
            go.transform.localPosition = rel.GetColumn(3);
            go.transform.localRotation = rel.rotation;
            go.transform.localScale = rel.lossyScale;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            var own = PlayerBody.OwnMaterials(r);
            mr.sharedMaterials = own;
            if (role == PlayerBody.MeshRole.Main)
            {
                mainParts.Add(mr);
                var col = go.AddComponent<MeshCollider>();
                col.sharedMesh = mesh;
                paintable.Add(col);
                int cloth = own != null && own.Length > 1 ? PlayerBody.MainSlotOf(piece, own, r.name) : -1;
                if (cloth >= 0) mainSubmesh[col] = cloth;
                // Where its vertices are on the body (as worn), and each texel's spot on the picture.
                var map = DesignWrap.MapOf(mesh, DesignWrap.RestPositions(r), cloth, N);
                if (map != null)
                {
                    var tex = new Texture2D(DesignWrap.BakeSize, DesignWrap.BakeSize, TextureFormat.RGBA32, false)
                        { name = "Design (painting)", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                    shown.Add((mr, tex, map, new Color32[DesignWrap.BakeSize * DesignWrap.BakeSize]));
                }
            }
            else if (role == PlayerBody.MeshRole.Trim) trimParts.Add(mr);
            if (!any) { bounds = mr.bounds; any = true; } else bounds.Encapsulate(mr.bounds);
        }
        if (!any) return;
        focus = bounds.center;
        distance = Mathf.Max(0.5f, bounds.extents.magnitude * 3.2f);
        foreach (var r in mainParts) ShowPicture(r);
        ColorTrim();
        dirty = true;
    }

    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor"), ColorId = Shader.PropertyToID("_Color");
    private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap"), MainTexId = Shader.PropertyToID("_MainTex");
    private static readonly int BaseMapStId = Shader.PropertyToID("_BaseMap_ST"), MainTexStId = Shader.PropertyToID("_MainTex_ST");

    private void ShowPicture(Renderer r)
    {
        var live = shown.Find(s => s.r == r).tex;
        if (live == null) return;
        var block = new MaterialPropertyBlock();
        block.SetColor(BaseColorId, Color.white); block.SetColor(ColorId, Color.white);
        block.SetTexture(BaseMapId, live); block.SetTexture(MainTexId, live);
        var st = new Vector4(1f, 1f, 0f, 0f);
        block.SetVector(BaseMapStId, st); block.SetVector(MainTexStId, st);
        var mats = r.sharedMaterials;
        for (int i = 0; i < mats.Length; i++)
        {
            // Several materials: the picture on the cloth, trim colored, the rest as on the model.
            var role = PlayerBody.SlotRole(piece, PlayerBody.MeshRole.Main, mats, i, r.name);
            if (role == PlayerBody.MeshRole.Main) r.SetPropertyBlock(block, i);
            else if (role == PlayerBody.MeshRole.Trim) TrimSlot(r, i);
        }
    }

    private Color? TrimColorNow()
    {
        bool hasMain = PaintPalette.TryGetColor(app.MainColor, out Color main);
        return app.TrimColorId != 0 && PaintPalette.TryGetColor(app.TrimColorId, out Color t) ? t
             : hasMain && piece.trim != PlayerBody.TrimStyle.OwnColor ? PlayerBody.TrimColor(piece, main) : (Color?)null;
    }

    private void TrimSlot(Renderer r, int slot)
    {
        var c = TrimColorNow();
        var block = new MaterialPropertyBlock();
        if (c.HasValue) { block.SetColor(BaseColorId, c.Value); block.SetColor(ColorId, c.Value); }
        r.SetPropertyBlock(block, slot);
    }

    // The trim in its color (or from the main color, like when it's worn).
    private void ColorTrim()
    {
        bool hasMain = PaintPalette.TryGetColor(app.MainColor, out Color main);
        foreach (var r in mainParts)
        {
            var mats = r.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
                if (PlayerBody.SlotRole(piece, PlayerBody.MeshRole.Main, mats, i, r.name) == PlayerBody.MeshRole.Trim) TrimSlot(r, i);
        }
        foreach (var r in trimParts)
        {
            Color? c = app.TrimColorId != 0 && PaintPalette.TryGetColor(app.TrimColorId, out Color t) ? t
                     : hasMain && piece.trim != PlayerBody.TrimStyle.OwnColor ? PlayerBody.TrimColor(piece, main) : (Color?)null;
            var block = new MaterialPropertyBlock();
            if (c.HasValue) { block.SetColor(BaseColorId, c.Value); block.SetColor(ColorId, c.Value); }
            for (int i = 0; i < r.sharedMaterials.Length; i++) r.SetPropertyBlock(block, i);
        }
    }

    /* ========================= EVERY FRAME ========================= */

    private void Update()
    {
        if (!open) return;
        if (UIState.TakeEscape()) { Close(); return; }
        Refresh();

        bool typing = PhoneUI.Typing();
        if (!typing)
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (ctrl && Input.GetKeyDown(KeyCode.Z)) { if (shift) Redo(); else Undo(); }
            else if (ctrl && Input.GetKeyDown(KeyCode.Y)) Redo();
            if (Input.GetKeyDown(KeyCode.LeftBracket)) ChangeSize(-1);
            if (Input.GetKeyDown(KeyCode.RightBracket)) ChangeSize(1);
        }

        Vector3 mouse = Input.mousePosition;
        bool over = view != null && RectTransformUtility.RectangleContainsScreenPoint(view.rectTransform, mouse, null);

        // Turn and zoom.
        if (Input.GetMouseButtonDown(1) && over) orbiting = true;
        if (!Input.GetMouseButton(1)) orbiting = false;
        if (orbiting)
        {
            Vector3 d = mouse - lastMouse;
            yaw += d.x * 0.4f;
            pitch = Mathf.Clamp(pitch - d.y * 0.3f, -80f, 80f);
        }
        if (over && Mathf.Abs(Input.mouseScrollDelta.y) > 0.01f)
            distance = Mathf.Clamp(distance * (1f - Input.mouseScrollDelta.y * 0.1f), 0.3f, 20f);
        lastMouse = mouse;

        // Paint.
        if (Input.GetMouseButtonDown(0) && over && TryUV(mouse, out Vector2 uv))
        {
            PushUndo();
            if (tool == Tool.Fill) Flood(uv, paint);
            else if (tool == Tool.Stamp) Stamp(uv);
            else { stroking = true; Dab(uv); lastUV = uv; }
            dirty = true;
        }
        if (!Input.GetMouseButton(0)) stroking = false;
        if (stroking && TryUV(mouse, out uv) && uv != lastUV)
        {
            Line(lastUV, uv);
            lastUV = uv;
            dirty = true;
        }

        if (cam != null)
        {
            cam.transform.position = focus + Quaternion.Euler(pitch, yaw, 0f) * new Vector3(0f, 0f, -distance);
            cam.transform.LookAt(focus);
        }
        if (dirty) Recompose();
        UpdateInfo();
    }

    private void Recompose()
    {
        dirty = false;
        if (background == null) return;
        foreach (var s in shown)
        {
            DesignWrap.Lay(s.map, pixels, background, palette, s.colors);
            s.tex.SetPixels32(s.colors);
            s.tex.Apply(false);
        }
    }

    private void UpdateInfo()
    {
        if (info == null) return;
        string what = shownTemplate == null ? "Pick the clothing on the right to start painting."
                    : paintable.Count == 0 ? "Your character model has no mesh for this clothing to paint."
                    : tool switch
                    {
                        Tool.Eraser => $"Eraser, size {size}",
                        Tool.Fill => $"Fill with {PaintPalette.NameOf(paint)}",
                        Tool.Stamp => $"Stamp {StampName()}, size {stampSize}, in {PaintPalette.NameOf(paint)}",
                        _ => $"Brush, size {size}, {PaintPalette.NameOf(paint)}",
                    };
        info.text = $"{what}     <color=#9aa>Left-drag: paint   Right-drag: turn   Wheel: zoom   Ctrl+Z / Ctrl+Y   [ ]: size</color>";
    }

    private string StampName()
    {
        var stamps = ClothingDesigns.Instance != null ? ClothingDesigns.Instance.Stamps : null;
        if (stamps == null || stamps.Count == 0) return "(none: add some to ClothingDesigns)";
        var s = stamps[Mod(stampIndex, stamps.Count)];
        return s != null ? s.name : "?";
    }

    private static int Mod(int a, int n) => (a % n + n) % n;

    /* ========================= PAINTING ========================= */

    // Where on the picture the mouse is (the nearest paintable mesh under it).
    private bool TryUV(Vector3 mouse, out Vector2 uv)
    {
        uv = default;
        if (cam == null || paintable.Count == 0) return false;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(view.rectTransform, mouse, null, out Vector2 local)) return false;
        Rect r = view.rectTransform.rect;
        var ray = cam.ViewportPointToRay(new Vector3((local.x - r.x) / r.width, (local.y - r.y) / r.height, 0f));
        float best = float.MaxValue;
        bool hit = false;
        foreach (var col in paintable)
            if (col != null && col.Raycast(ray, out RaycastHit h, 100f) && h.distance < best)
            {
                best = h.distance;
                // The spot on the body (the piece stands on the stage as it's worn: the stage's space is the body's).
                Vector3 body = modelRoot.InverseTransformPoint(h.point);
                uv = DesignWrap.UV(body);
                lastRadius = Mathf.Max(0.05f, new Vector2(body.x, body.z).magnitude);
                // A mesh with several materials: only its cloth takes paint (not the trim or buttons on it).
                hit = !mainSubmesh.TryGetValue(col, out int sub) || SubmeshOf(col.sharedMesh, h.triangleIndex) == sub;
            }
        return hit;
    }

    private static int SubmeshOf(Mesh mesh, int triangle)
    {
        if (mesh == null || triangle < 0) return -1;
        int index = triangle * 3;
        for (int s = 0; s < mesh.subMeshCount; s++)
        {
            var d = mesh.GetSubMesh(s);
            if (index >= d.indexStart && index < d.indexStart + d.indexCount) return s;
        }
        return -1;
    }

    private byte Ink => tool == Tool.Eraser ? (byte)0 : paint;

    // Across, a pixel is a slice of the way round (bigger further out); up, it's a slice of the body's height:
    // how many pixels up make as much as one across here, so a dab is round on the body.
    private float Squash => Mathf.Clamp(2f * Mathf.PI * lastRadius / DesignWrap.Height, 0.1f, 4f);

    private void Dab(Vector2 uv)
    {
        int cx = Mathf.FloorToInt(uv.x * N), cy = Mathf.FloorToInt(uv.y * N), r = size;
        int ry = Mathf.Max(1, Mathf.RoundToInt(r * Squash));
        byte ink = Ink;
        for (int dy = -ry; dy <= ry; dy++)
        {
            int y = cy + dy;
            if (y < 0 || y >= N) continue;
            float fy = dy / (float)ry;
            for (int dx = -r; dx <= r; dx++)
            {
                float fx = dx / (float)Mathf.Max(1, r);
                if (fx * fx + fy * fy > 1f) continue;
                int x = ((cx + dx) % N + N) % N; // (round the back and on)
                pixels[y * N + x] = ink;
            }
        }
    }

    // A stroke from the last spot (a jump across a seam of the UVs is just a new dab).
    private void Line(Vector2 from, Vector2 to)
    {
        // (Across the back's seam: the short way round.)
        if (to.x - from.x > 0.5f) from.x += 1f; else if (from.x - to.x > 0.5f) from.x -= 1f;
        if ((to - from).magnitude > 0.12f) { Dab(to); return; }
        float px = (to - from).magnitude * N;
        int steps = Mathf.Max(1, Mathf.CeilToInt(px / Mathf.Max(1f, size * 0.5f)));
        for (int i = 1; i <= steps; i++) Dab(Vector2.Lerp(from, to, i / (float)steps));
    }

    // The patch of one color under the click, in another (it stops at the UVs' edges).
    private void Flood(Vector2 uv, byte ink)
    {
        int x0 = Mathf.Clamp(Mathf.FloorToInt(uv.x * N), 0, N - 1), y0 = Mathf.Clamp(Mathf.FloorToInt(uv.y * N), 0, N - 1);
        byte from = pixels[y0 * N + x0];
        if (from == ink) return;
        var stack = new Stack<int>();
        stack.Push(y0 * N + x0);
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            if (pixels[i] != from) continue;
            pixels[i] = ink;
            int x = i % N, y = i / N;
            stack.Push(x > 0 ? i - 1 : i + N - 1); // (round the back and on)
            stack.Push(x < N - 1 ? i + 1 : i - N + 1);
            if (y > 0) stack.Push(i - N);
            if (y < N - 1) stack.Push(i + N);
        }
    }

    private void Stamp(Vector2 uv)
    {
        var stamps = ClothingDesigns.Instance != null ? ClothingDesigns.Instance.Stamps : null;
        if (stamps == null || stamps.Count == 0) return;
        var s = stamps[Mod(stampIndex, stamps.Count)];
        if (s == null) return;
        if (!s.isReadable) { Debug.LogWarning($"[Design Station] Stamp '{s.name}' needs Read/Write on in its import settings.", s); return; }
        // As tall on the body as it is wide (the picture reads left to right from outside, all the way round).
        int w = stampSize, h = Mathf.Max(2, Mathf.RoundToInt(stampSize * Squash));
        int cx = Mathf.FloorToInt(uv.x * N), cy = Mathf.FloorToInt(uv.y * N);
        for (int py = 0; py < h; py++)
        {
            int y = cy - h / 2 + py;
            if (y < 0 || y >= N) continue;
            for (int px = 0; px < w; px++)
            {
                int x = ((cx - w / 2 + px) % N + N) % N;
                if (s.GetPixelBilinear((px + 0.5f) / w, (py + 0.5f) / h).a > 0.5f) pixels[y * N + x] = paint;
            }
        }
    }

    private void Act(System.Action change)
    {
        PushUndo();
        change();
        dirty = true;
    }

    private void PushUndo()
    {
        undo.Add((byte[])pixels.Clone());
        if (undo.Count > MaxUndo) undo.RemoveAt(0);
        redo.Clear();
    }

    private void Undo()
    {
        if (undo.Count == 0) return;
        redo.Add((byte[])pixels.Clone());
        var last = undo[undo.Count - 1];
        undo.RemoveAt(undo.Count - 1);
        System.Buffer.BlockCopy(last, 0, pixels, 0, pixels.Length);
        dirty = true;
    }

    private void Redo()
    {
        if (redo.Count == 0) return;
        undo.Add((byte[])pixels.Clone());
        var next = redo[redo.Count - 1];
        redo.RemoveAt(redo.Count - 1);
        System.Buffer.BlockCopy(next, 0, pixels, 0, pixels.Length);
        dirty = true;
    }

    private void SetTool(Tool t)
    {
        tool = t;
        BuildToolbar();
    }

    private void ChangeSize(int step)
    {
        if (tool == Tool.Stamp)
        {
            stampSize = Mathf.Clamp(stampSize + step * 16, 16, 256);
            return;
        }
        int i = System.Array.IndexOf(Sizes, size);
        if (i < 0) i = 2;
        size = Sizes[Mathf.Clamp(i + step, 0, Sizes.Length - 1)];
    }

    /* ========================= UI BITS ========================= */

    private static RectTransform Panel(string name, RectTransform parent, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        var rt = (RectTransform)go.transform;
        rt.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.color = color;
        img.raycastTarget = color.a > 0f;
        return rt;
    }

    private static void Stretch(RectTransform rt, Vector2 min, Vector2 max, Vector2 offsetMin, Vector2 offsetMax)
    {
        rt.anchorMin = min;
        rt.anchorMax = max;
        rt.offsetMin = offsetMin;
        rt.offsetMax = offsetMax;
    }

    private static TMP_Text Label(RectTransform parent, string text, float fontSize, TextAlignmentOptions align)
    {
        var go = new GameObject("Text", typeof(RectTransform));
        var rt = (RectTransform)go.transform;
        rt.SetParent(parent, false);
        Stretch(rt, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
        var t = go.AddComponent<TextMeshProUGUI>();
        t.text = text;
        t.fontSize = fontSize;
        t.alignment = align;
        t.color = new Color(0.92f, 0.94f, 0.97f);
        t.raycastTarget = false;
        return t;
    }

    // A button at X, Y (down from the top-left of Parent), the shared button if there is one.
    private Button SmallButton(RectTransform parent, string label, float x, float y, float w, float h, UnityAction onClick)
    {
        var prefab = CodeButton.Shared != null ? CodeButton.Shared : CodeButton.PhonePrefab;
        Button b;
        if (prefab != null) b = CodeButton.Make(prefab, parent, label, onClick);
        else
        {
            var rt0 = Panel("Button", parent, style.button);
            b = rt0.gameObject.AddComponent<Button>();
            b.targetGraphic = rt0.GetComponent<Image>();
            if (onClick != null) b.onClick.AddListener(onClick);
            Label(rt0, label, 17f, TextAlignmentOptions.Center);
        }
        var rt = (RectTransform)b.transform;
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(x, -y);
        rt.sizeDelta = new Vector2(w, h);
        var text = b.GetComponentInChildren<TMP_Text>(true);
        if (text != null) text.richText = true;
        return b;
    }
}
