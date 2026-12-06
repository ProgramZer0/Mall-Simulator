using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

/// <summary>
/// The phone's Clothing Maker app: design your own clothes, then order, sell and wear them (ClothingDesigns).
///
/// New design: pick the clothing type (T-Shirts...), its quality (the crate it's made from: Cheap, Basic,
/// Standard, Advanced, Luxury, each locked until its tier is), a texture or plain, its color, its trim color
/// (or from the color), then name it, set its shelf price and how many crates, Limited Drop / Exclusive, and
/// Make it. The home page lists your designs and other teams' open ones, to order more.
///
/// New designs are painted at a Design Station (DesignStationScreen hosts this app beside its painter, At Station);
/// on the phone it lists the designs and orders more.
///
/// Every control is a normal UI button or slider, so keyboard and gamepad navigation work.
///
/// Setup: like the Help app (duplicate that app object under the phone prefab's screen and swap HelpApp for
/// this). Needs a ClothingDesigns in the scene (on the MallManager object). Unlocks at ClothingDesigns' Unlock
/// Level (20).
/// </summary>
public class ClothingMakerApp : MonoBehaviour, IPhoneApp
{
    [SerializeField] private string appName = "Clothing Maker";
    [SerializeField] private Sprite icon;
    [SerializeField] private PhoneUI.Style style = new();
    [Tooltip("Size of a color swatch (and the gap round it).")]
    [SerializeField] private float swatchSize = 34f;

    /// <summary>Hosted by a Design Station's screen (new designs are made here, with its painted picture).</summary>
    [System.NonSerialized] public bool AtStation;
    /// <summary>At a station: the picture painted so far (Paint Size squared palette ids), sent with Make.</summary>
    public System.Func<byte[]> Picture;
    /// <summary>The clothing, texture or colors picked changed (the station's painter follows them).</summary>
    public event System.Action DesignChanged;

    public ItemDef Template => template;
    public byte TextureIndex => texture;
    public byte MainColor => color;
    public byte TrimColorId => trim;

    public string AppName => appName;
    public Sprite Icon => icon;
    public int Badge => 0;

    public string LockedReason
    {
        get
        {
            var cd = ClothingDesigns.Instance;
            if (cd == null) return "Not set up";
            return ProgressionManager.LevelOf(LocalTeam) >= cd.UnlockLevel ? null : $"Level {cd.UnlockLevel}";
        }
    }

    private enum Page { Home, Type, Quality, Texture, Color, Trim, Finish }

    private RectTransform content;
    private Page page = Page.Home;

    // The design being made.
    private string typeName;
    private ItemDef template;
    private byte texture, color, trim;
    private string designName = "";
    private float markup = 1.3f;
    private int crates = 1;
    private bool limited, exclusive;
    private int storeIndex;

    private string status;
    private TMP_Text summary;
    private string shape;
    private float nextRefresh;

    private static ulong LocalTeam
    {
        get
        {
            var nm = NetworkManager.Singleton;
            return nm != null ? MallManager.GetTeamOf(nm.LocalClientId) : 0;
        }
    }

    public void OnAppOpened()
    {
        if (content == null) content = PhoneUI.ScrollPage((RectTransform)transform);
        ClothingDesigns.Answered += OnAnswered;
        Build();
    }

    public void OnAppClosed() => ClothingDesigns.Answered -= OnAnswered;

    private void OnDestroy() => ClothingDesigns.Answered -= OnAnswered;

    private void OnAnswered(EconomyManager.OrderResult result, string why)
    {
        if (result == EconomyManager.OrderResult.Ordered)
        {
            status = "<color=#6f6>Ordered! It'll arrive at your shipment area.</color>";
            if (page == Page.Finish) { page = AtStation ? Page.Type : Page.Home; ResetDesign(); DesignChanged?.Invoke(); }
        }
        else status = "<color=#f77>" + (string.IsNullOrEmpty(why) ? BuyMenu.Describe(result) : why) + "</color>";
        Build();
    }

    // The home page is rebuilt when designs are added or can't be ordered any more (not on every sale:
    // rebuilding under the mouse eats clicks).
    private void Update()
    {
        if (content == null || page != Page.Home || Time.unscaledTime < nextRefresh) return;
        nextRefresh = Time.unscaledTime + 0.5f;
        if (Shape() != shape) Build();
    }

    private static string Shape()
    {
        var cd = ClothingDesigns.Instance;
        if (cd == null) return "";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < cd.Count; i++) { var d = cd[i]; sb.Append(d.number).Append(d.SoldOut ? 's' : d.ordered ? 'o' : 'n'); }
        return sb.ToString();
    }

    private void ResetDesign()
    {
        typeName = null;
        template = null;
        texture = color = trim = 0;
        designName = "";
        markup = 1.3f;
        crates = 1;
        limited = exclusive = false;
    }

    private void Go(Page p)
    {
        page = p;
        status = null;
        Build();
        DesignChanged?.Invoke();
    }

    /// <summary>Back to the first page with nothing picked (the station opening again).</summary>
    public void StartOver()
    {
        ResetDesign();
        Go(AtStation ? Page.Type : Page.Home);
    }

    /* ========================= BUILDING ========================= */

    private float y;

    private void Build()
    {
        shape = Shape();
        summary = null;
        PhoneUI.Clear(content);
        y = style.padding;
        var cd = ClothingDesigns.Instance;
        if (cd == null) Line("Clothing Maker isn't set up in this mall.", true);
        else
            switch (page)
            {
                case Page.Home: BuildHome(cd); break;
                case Page.Type: BuildType(); break;
                case Page.Quality: BuildQuality(cd); break;
                case Page.Texture: BuildTexture(cd); break;
                case Page.Color: BuildColors(false); break;
                case Page.Trim: BuildColors(true); break;
                case Page.Finish: BuildFinish(cd); break;
            }
        content.sizeDelta = new Vector2(content.sizeDelta.x, y + style.padding);
        var first = content.GetComponentInChildren<Selectable>();
        var es = UnityEngine.EventSystems.EventSystem.current;
        if (first != null && es != null && es.currentSelectedGameObject == null) es.SetSelectedGameObject(first.gameObject); // for a gamepad
    }

    private TMP_Text Line(string text, bool small = false, float height = -1f)
    {
        float h = height > 0f ? height : style.rowHeight;
        var t = PhoneUI.Text(content, text, y, h, style, small);
        y += h;
        return t;
    }

    private Button Btn(string label, UnityAction onClick, bool interactable = true)
    {
        var b = PhoneUI.Button(content, label, y, style.rowHeight, style, onClick);
        b.interactable = interactable;
        y += style.rowHeight + style.spacing;
        return b;
    }

    private void Gap() => y += style.spacing * 2f;

    private void Header(string title, Page back)
    {
        Line($"<b>{title}</b>");
        if (!string.IsNullOrEmpty(status)) Line(status, true, style.rowHeight * 1.5f);
        Btn("< Back", () => Go(back));
        Gap();
    }

    /* ---------- home ---------- */

    private void BuildHome(ClothingDesigns cd)
    {
        Line("<b>Clothing Maker</b>");
        if (!string.IsNullOrEmpty(status)) Line(status, true, style.rowHeight * 1.5f);
        if (AtStation) Btn("New design", () => { ResetDesign(); Go(Page.Type); });
        else Line("Paint new designs at a Design Station in your store.", true, style.rowHeight * 1.5f);
        StoreRow();
        Gap();

        ulong team = LocalTeam;
        bool any = false;
        Line("<b>Your designs</b>", true);
        for (int i = 0; i < cd.Count; i++)
        {
            var d = cd[i];
            if (d.team != team) continue;
            any = true;
            DesignRow(cd, d);
        }
        if (!any) Line("None yet.", true);
        Gap();

        any = false;
        Line("<b>Other teams' designs</b>", true);
        for (int i = 0; i < cd.Count; i++)
        {
            var d = cd[i];
            if (d.team == team || d.exclusive || d.limited) continue;
            any = true;
            DesignRow(cd, d);
        }
        if (!any) Line("None open to everyone yet.", true);
    }

    private void DesignRow(ClothingDesigns cd, ClothingDesigns.Design d)
    {
        var catalog = ItemCatalog.Instance;
        string type = catalog != null && catalog.TryGet(d.template, out var t) ? t.displayName : "?";
        string tags = d.limited ? (d.SoldOut ? " · limited, sold out" : " · limited drop") : d.exclusive ? " · exclusive" : "";
        Line(d.name.ToString());
        Line($"{type}{tags} · made {d.units}, sold {d.sold}", true);
        bool can = catalog != null && catalog.TryGet(d.Id, out var def) && ClothingDesigns.CanOrder(LocalTeam, def, out _);
        if (can)
        {
            int id = d.Id, cost = d.cost;
            Btn($"Order a crate (${cost})", () => Order(id));
        }
        Gap();
    }

    private void Order(int designId)
    {
        var cd = ClothingDesigns.Instance;
        var plot = Store();
        if (cd == null) return;
        if (plot == null) { status = "<color=#f77>You need a store to deliver it to.</color>"; Build(); return; }
        status = "Ordering...";
        cd.OrderMore(designId, 1, plot.PlotId);
        Build();
    }

    /* ---------- the store it's delivered to ---------- */

    private List<StorePlot> Stores()
    {
        var list = new List<StorePlot>();
        var nm = NetworkManager.Singleton;
        var mall = MallManager.Instance;
        if (nm == null || mall == null) return list;
        foreach (var plot in mall.Plots)
            if (plot != null && plot.HasOwner && plot.IsAuthorized(nm.LocalClientId)) list.Add(plot);
        list.Sort((a, b) => a.PlotId.CompareTo(b.PlotId));
        return list;
    }

    private StorePlot Store()
    {
        var list = Stores();
        if (list.Count == 0) return null;
        storeIndex = (storeIndex % list.Count + list.Count) % list.Count;
        return list[storeIndex];
    }

    private void StoreRow()
    {
        var plot = Store();
        if (plot == null) { Line("You don't have a store to deliver to yet.", true); return; }
        int count = Stores().Count;
        Btn(count > 1 ? $"Deliver to: {plot.DisplayName} (change)" : $"Deliver to: {plot.DisplayName}",
            () => { storeIndex++; Build(); }, count > 1);
    }

    /* ---------- type and quality ---------- */

    private void BuildType()
    {
        Header("Pick the clothing", Page.Home);
        ulong team = LocalTeam;
        var seen = new List<string>();
        foreach (var def in ClothingDesigns.Templates)
        {
            string type = ClothingDesigns.TypeName(def);
            if (seen.Contains(type)) continue;
            seen.Add(type);
            int need = int.MaxValue;
            foreach (var other in ClothingDesigns.Templates)
                if (ClothingDesigns.TypeName(other) == type) need = Mathf.Min(need, ProgressionManager.LevelNeeded(other, team));
            bool open = need <= ProgressionManager.LevelOf(team);
            string t = type;
            Btn(open ? type : $"{type} (level {need})", () => { typeName = t; Go(Page.Quality); }, open);
        }
        if (seen.Count == 0) Line("No clothing can be designed yet.", true);
    }

    private void BuildQuality(ClothingDesigns cd)
    {
        Header($"{typeName}: which quality?", Page.Type);
        ulong team = LocalTeam;
        foreach (var def in ClothingDesigns.Templates)
        {
            if (ClothingDesigns.TypeName(def) != typeName) continue;
            bool open = ProgressionManager.CanOrder(team, def);
            var d = def;
            string label = open ? $"{def.displayName} (${cd.CostOf(def, 0, 0, 0)} a crate)"
                                : $"{def.displayName} (level {ProgressionManager.LevelNeeded(def, team)})";
            Btn(label, () => { template = d; texture = color = trim = 0; Go(Page.Texture); }, open);
        }
    }

    /* ---------- texture ---------- */

    private void BuildTexture(ClothingDesigns cd)
    {
        Header("Texture", Page.Quality);
        Btn(texture == 0 ? "> Plain" : "Plain", () => { texture = 0; Go(Page.Color); });
        int level = ProgressionManager.LevelOf(LocalTeam);
        for (int i = 0; i < cd.Textures.Count; i++)
        {
            var t = cd.Textures[i];
            if (t == null) continue;
            int need = ClothingDesigns.TextureLevel(t);
            byte id = (byte)(i + 1);
            string label = need > level ? $"{t.name} (level {need})" : $"{t.name} (+{t.costPercent:0}%)";
            Btn(texture == id ? "> " + label : label, () => { texture = id; Go(Page.Color); }, need <= level);
        }
    }

    /* ---------- colors ---------- */

    private void BuildColors(bool forTrim)
    {
        Header(forTrim ? "Trim color" : "Color", forTrim ? Page.Color : Page.Texture);
        byte chosen = forTrim ? trim : color;
        Line(forTrim ? $"Trim: {(trim == 0 ? "from the color" : PaintPalette.NameOf(trim))}"
                     : $"Color: {PaintPalette.NameOf(color)}", true);
        if (forTrim) Btn(trim == 0 ? "> From the color" : "From the color", () => { trim = 0; Go(Page.Finish); });

        // A grid of swatches: the colors this clothing comes in that the team can use.
        ulong team = LocalTeam;
        var ids = new List<byte>();
        if (!forTrim) ids.Add(0);
        var palette = PaintPalette.Instance;
        if (palette != null)
            for (int i = 1; i <= palette.Count; i++)
                if (ColorRules.Allows(template, (byte)i, team, out _)) ids.Add((byte)i);
        float width = Mathf.Max(swatchSize * 2f, ((RectTransform)transform).rect.width - style.padding * 2f);
        int columns = Mathf.Max(1, Mathf.FloorToInt(width / (swatchSize + style.spacing)));
        for (int k = 0; k < ids.Count; k++)
        {
            byte id = ids[k];
            float x = style.padding + k % columns * (swatchSize + style.spacing);
            float top = y + k / columns * (swatchSize + style.spacing);
            Swatch(id, x, top, id == chosen, () =>
            {
                if (forTrim) { trim = id; Go(Page.Finish); }
                else { color = id; Go(Page.Trim); }
            });
        }
        y += Mathf.CeilToInt(ids.Count / (float)columns) * (swatchSize + style.spacing);
    }

    private void Swatch(byte id, float x, float top, bool selected, UnityAction onClick)
    {
        var go = new GameObject("Swatch " + PaintPalette.NameOf(id), typeof(RectTransform), typeof(Image), typeof(Button));
        go.layer = content.gameObject.layer;
        var rt = (RectTransform)go.transform;
        rt.SetParent(content, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(x, -top);
        rt.sizeDelta = new Vector2(swatchSize, swatchSize);
        var img = go.GetComponent<Image>();
        PaintPalette.StyleSwatch(img, id, Color.white, false);
        go.AddComponent<PhoneThemeRole>().role = PhoneThemeRole.Role.Keep;
        if (selected)
        {
            var outline = go.AddComponent<Outline>();
            outline.effectColor = Color.white;
            outline.effectDistance = new Vector2(3f, -3f);
        }
        var b = go.GetComponent<Button>();
        b.targetGraphic = img;
        b.onClick.AddListener(onClick);
    }

    /* ---------- name, price, batch, make ---------- */

    private void BuildFinish(ClothingDesigns cd)
    {
        Header("Finish your design", Page.Trim);
        string tex = texture > 0 && texture <= cd.Textures.Count && cd.Textures[texture - 1] != null ? cd.Textures[texture - 1].name : "plain";
        Line($"{template.displayName}, {tex}, {PaintPalette.NameOf(color)}" +
             (trim != 0 ? $" with {PaintPalette.NameOf(trim)} trim" : ""), true, style.rowHeight * 1.5f);

        Line("Name", true);
        PhoneUI.Input(content, designName, "Name your design", y, style, ClothingDesigns.MaxNameLength, v => designName = v);
        y += style.rowHeight + style.spacing;

        Line("Shelf price", true);
        PhoneUI.Slider(content, y, style, 0.5f, 3f, markup, v => { markup = v; Summarize(cd); }, style.padding);
        y += style.rowHeight + style.spacing;

        Line("Crates", true);
        var crateSlider = PhoneUI.Slider(content, y, style, 1f, cd.MaxCratesPerBatch, crates, v => { crates = Mathf.RoundToInt(v); Summarize(cd); }, style.padding);
        crateSlider.wholeNumbers = true;
        y += style.rowHeight + style.spacing;

        Btn(limited ? "> Limited drop: only this batch, ever" : "Limited drop: off", () => { limited = !limited; Build(); });
        if (!limited)
            Btn(exclusive ? "> Exclusive: only your team can order it" : "Exclusive: off (anyone can order it)",
                () => { exclusive = !exclusive; Build(); });
        StoreRow();

        summary = Line("", true, style.rowHeight * 3f);
        Summarize(cd);
        Btn("Make it", () => Make(cd), Store() != null);
    }

    private int PriceCents(ClothingDesigns cd) =>
        Mathf.Max(1, Mathf.RoundToInt(cd.MarketPriceOf(template, texture) * markup) * 100 - 1); // $X.99

    private void Summarize(ClothingDesigns cd)
    {
        if (summary == null || template == null) return;
        int cost = cd.CostOf(template, texture, color, trim);
        int units = Mathf.Max(1, StockContainer.GetUnitsPerCrate(template.id));
        float worth = cd.MarketPriceOf(template, texture);
        summary.text = $"Price ${PriceCents(cd) / 100f:0.00} each (worth about ${worth:0.00} to customers)\n" +
                       $"Making: ${cost} a crate of {units} · {crates} crate{(crates == 1 ? "" : "s")}: ${cost * crates}";
    }

    private void Make(ClothingDesigns cd)
    {
        var plot = Store();
        if (plot == null || template == null) return;
        status = "Making it...";
        cd.Make(template.id, texture, color, trim, designName, PriceCents(cd), crates, limited, exclusive && !limited, plot.PlotId,
                AtStation && Picture != null ? Picture() : null);
        Build();
    }
}
