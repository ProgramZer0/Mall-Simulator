using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unity.Netcode;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Item setup without typing ids. Each item keeps its catalog entry on its own prefab (ItemData); this
/// gives ids and keeps everything in step:
///
/// Tools > Mall Sim > Items > Update Item Catalog (and automatically before Play, see "Update Before Play"):
/// - Finds every prefab with an ItemData.
/// - Gives any without an id (or with one another item already has) the next free id, and writes it to
///   its ItemPickupNet too. Ids already given never change. Each id remembers the prefab it was given to, so
///   when a prefab is copied (or a variant made), the copy gets the new id and the original keeps its own.
///   And an id is never given out twice: a removed item's id isn't reused (the catalog keeps the highest given).
/// - Lists them all on the open scene's ItemCatalog (by id), and adds any missing ones to the network
///   prefab list.
/// - Size Class left on Auto: set from the prefab's folder (Small / Med / Lrg / Misc), which picks its
///   default hand model and delivery box (ItemCatalog → Defaults by size).
/// - A new item that's one product on a shelf or rack (a stock crate's Shelf or Hang Prefab) starts out
///   not in the shop (you buy the crate). Change it afterwards if you like; it's only set once.
/// - Empty Defaults by size on the ItemCatalog are filled from prefabs named handSmall / handMed / handLrg /
///   handMisc and shipmentSmall / shipmentMed / shipmentLrg / shipmentMisc (and Default Shipment Prefab
///   from one named shipment).
///
/// - Stock crates for products without one are made first (StockBoxGenerator): product models in a folder
///   per product under the BoxStock box's folder, named (or in folders named) "hang" or "fold".
///
/// Tools > Mall Sim > Items > Move Catalog Items Onto Prefabs: one time, for items set up on the
/// ItemCatalog the old way. Each moves onto its world prefab as an ItemData, keeping its id.
///
/// New item: make the prefab (NetworkObject, ItemPickupNet, and an ItemData with its name, price and
/// the rest), then press Play (or run Update Item Catalog). That's it.
/// </summary>
[InitializeOnLoad]
public static class ItemSetupTool
{
    private const string AutoKey = "MallSim.UpdateItemsBeforePlay";
    private const string MenuRoot = "Tools/Mall Sim/Items/";

    static ItemSetupTool()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state == PlayModeStateChange.ExitingEditMode && AutoUpdate) UpdateCatalog(quiet: true);
        };
    }

    private static bool AutoUpdate
    {
        get => EditorPrefs.GetBool(AutoKey, true);
        set => EditorPrefs.SetBool(AutoKey, value);
    }

    [MenuItem(MenuRoot + "Update Item Catalog", priority = 0)]
    private static void UpdateMenu() => UpdateCatalog(quiet: false);

    [MenuItem(MenuRoot + "Update Before Play", priority = 1)]
    private static void ToggleAuto() => AutoUpdate = !AutoUpdate;

    [MenuItem(MenuRoot + "Update Before Play", true)]
    private static bool ToggleAutoCheck()
    {
        Menu.SetChecked(MenuRoot + "Update Before Play", AutoUpdate);
        return true;
    }

    /* ========================= UPDATE ========================= */

    /// <summary>Give ids, fill the catalog and the network prefab list. Quiet: only log changes and problems.</summary>
    public static string UpdateCatalog(bool quiet)
    {
        var report = new StringBuilder();
        allPrefabs = LoadAllPrefabs();
        FillFromFolders(FindItemPrefabs(), report); // first, so made crates copy their products' categories
        NumberDefs<LicenseDef>(report, "License", l => l.id, (l, id) => l.id = id, l => l.displayName, (l, n) => l.displayName = n);
        NumberDefs<FranchiseDef>(report, "Franchise", f => f.id, (f, id) => f.id = id, f => f.displayName, (f, n) => f.displayName = n);
        ListInManager<LicenseDef, LicenseManager>("licenses", report);
        ListInManager<FranchiseDef, FranchiseManager>("franchises", report);
        int before = report.Length;
        StockBoxGenerator.Run(report); // crates for new products, so they get ids below
        if (report.Length != before) allPrefabs = LoadAllPrefabs(); // (something made or changed)
        var datas = FindItemPrefabs();
        var catalog = FindCatalog();

        // Ids in use: the older catalog entries, then items that already have one (first one found keeps a repeat).
        var used = new HashSet<int>();
        if (catalog != null)
            foreach (var it in LegacyItems(catalog)) if (it.id > 0) used.Add(it.id);
        var needId = new List<ItemData>();
        // The prefab an id was given to keeps it: owners first, so a copy (or variant) of one, carrying its id, is the
        // one given a new id, whichever is found first. (Saves hold items by id.)
        foreach (var d in datas.OrderBy(x => OwnsItsId(x) ? 0 : 1))
        {
            int id = d.item != null ? d.item.id : 0;
            if (id <= 0) needId.Add(d);
            else if (!used.Add(id))
            {
                report.AppendLine($"'{d.name}' had id {id}, which another item already has: given a new one.");
                needId.Add(d);
            }
        }
        // Above every id in use and every id ever given: a removed item's id is never given to another item.
        int next = Mathf.Max(used.Count > 0 ? used.Max() + 1 : 1, catalog != null ? catalog.HighestIdGiven + 1 : 1);
        var products = FindProductPrefabs();
        foreach (var d in needId)
        {
            bool isNew = d.item == null || d.item.id <= 0;
            while (used.Contains(next)) next++;
            if (next >= Sizes.FirstSizedId) { Debug.LogError("[Items] Out of ids (sizes start at " + Sizes.FirstSizedId + ")."); break; }
            d.item ??= new ItemDef();
            d.item.id = next;
            used.Add(next);
            if (isNew && products.Contains(d.gameObject) && d.item.showInShop)
            {
                d.item.showInShop = false; // one product: players buy the crate
                report.AppendLine($"'{d.name}' is one product on shelves/racks: not in the shop.");
            }
            EditorUtility.SetDirty(d);
            report.AppendLine($"'{d.name}' is item {next}.");
        }

        // The highest id given so far, kept on the catalog (so it's never handed out again).
        if (catalog != null)
        {
            int highest = catalog.HighestIdGiven;
            foreach (var d in datas) if (d.item != null && d.item.id < Sizes.FirstSizedId) highest = Mathf.Max(highest, d.item.id);
            foreach (int id in used) if (id < Sizes.FirstSizedId) highest = Mathf.Max(highest, id);
            if (highest != catalog.HighestIdGiven)
            {
                catalog.HighestIdGiven = highest;
                EditorUtility.SetDirty(catalog);
                if (!Application.isPlaying) EditorSceneManager.MarkSceneDirty(catalog.gameObject.scene);
            }
        }

        // Every id noted as its prefab's own from now on.
        foreach (var d in datas)
        {
            if (d.item == null || d.item.id <= 0) continue;
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(d));
            if (string.IsNullOrEmpty(guid) || d.idOwner == guid) continue;
            d.idOwner = guid;
            EditorUtility.SetDirty(d);
        }

        // Size class from the folder, where it's still Auto.
        foreach (var d in datas)
        {
            if (d.item == null || d.item.sizeClass != ItemDef.SizeClass.Auto) continue;
            var size = SizeFromFolder(AssetDatabase.GetAssetPath(d));
            if (size == ItemDef.SizeClass.Auto) continue;
            d.item.sizeClass = size;
            EditorUtility.SetDirty(d);
            report.AppendLine($"'{d.name}' is {size} (from its folder).");
        }

        // The ItemPickupNet's id, and what's needed to be an item.
        foreach (var d in datas)
        {
            if (!d.TryGetComponent<ItemPickupNet>(out var pickup))
                report.AppendLine($"'{d.name}' has an ItemData but no ItemPickupNet: add one.");
            else if (pickup.itemId != d.item.id)
            {
                pickup.itemId = d.item.id;
                EditorUtility.SetDirty(pickup);
            }
            if (!d.TryGetComponent<NetworkObject>(out _))
                report.AppendLine($"'{d.name}' has no NetworkObject: add one.");
        }

        // Names from the prefabs (unless kept), and icons from the models (where there's none).
        NameItems(datas, report);
        MakeIcons(datas, report, remake: false);

        // Every ItemCatalog lists them by id: the open scenes' (the mall and the main menu both have one),
        // and, run from the menu, those in the other Build Settings scenes too.
        var sorted = datas.OrderBy(d => d.item.id).ToList();
        lastSorted = sorted;
        var catalogs = Object.FindObjectsByType<ItemCatalog>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        foreach (var c in catalogs) WriteCatalog(c, sorted, report);
        if (!quiet && !Application.isPlaying) UpdateOtherScenes(sorted, report);
        else if (catalogs.Length == 0)
            report.AppendLine("No ItemCatalog in the open scene(s): run Update Item Catalog from the menu to fill the ones in your Build Settings scenes.");

        // Every item prefab in the network prefab list.
        int added = AddToNetworkPrefabs(datas.Select(d => d.gameObject));
        if (added > 0) report.AppendLine($"Added {added} item prefab(s) to the network prefab list.");

        allPrefabs = null;
        AssetDatabase.SaveAssets();
        if (report.Length > 0) Debug.Log($"[Items] Update Item Catalog ({datas.Count} item prefabs):\n{report}");
        else if (!quiet) Debug.Log($"[Items] Update Item Catalog: {datas.Count} item prefabs, all up to date.");
        Debug.Log(UnlockReport(datas));
        return report.ToString();
    }

    private static List<ItemData> lastSorted;

    // One catalog: its size defaults, and its list of item prefabs by id.
    private static void WriteCatalog(ItemCatalog catalog, List<ItemData> sorted, StringBuilder report)
    {
        var so = new SerializedObject(catalog);
        FillSizeDefaults(so, report);
        var list = so.FindProperty("itemPrefabs");
        bool same = list.arraySize == sorted.Count;
        for (int i = 0; same && i < sorted.Count; i++)
            same = list.GetArrayElementAtIndex(i).objectReferenceValue == sorted[i];
        if (same) { so.ApplyModifiedPropertiesWithoutUndo(); return; }
        list.arraySize = sorted.Count;
        for (int i = 0; i < sorted.Count; i++) list.GetArrayElementAtIndex(i).objectReferenceValue = sorted[i];
        so.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(catalog);
        if (!Application.isPlaying) EditorSceneManager.MarkSceneDirty(catalog.gameObject.scene);
        report.AppendLine($"ItemCatalog in '{catalog.gameObject.scene.name}' lists {sorted.Count} item prefab(s).");
    }

    // The Build Settings scenes that aren't open: opened beside the open ones, their catalog filled, saved, closed.
    private static void UpdateOtherScenes(List<ItemData> sorted, StringBuilder report)
    {
        foreach (var entry in EditorBuildSettings.scenes)
        {
            if (!entry.enabled || string.IsNullOrEmpty(entry.path)) continue;
            var open = UnityEngine.SceneManagement.SceneManager.GetSceneByPath(entry.path);
            if (open.IsValid() && open.isLoaded) continue; // done above
            var scene = EditorSceneManager.OpenScene(entry.path, OpenSceneMode.Additive);
            try
            {
                bool changed = false;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var c in root.GetComponentsInChildren<ItemCatalog>(true))
                    {
                        int before = report.Length;
                        WriteCatalog(c, sorted, report);
                        changed |= report.Length != before;
                    }
                if (changed) EditorSceneManager.SaveScene(scene);
            }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }
    }

    // A scene with an ItemCatalog opened in the editor: its list brought up to date straight away.
    [InitializeOnLoadMethod]
    private static void HookSceneOpened()
    {
        EditorSceneManager.sceneOpened += (scene, mode) =>
        {
            if (Application.isPlaying || lastSorted == null) return;
            var report = new StringBuilder();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var c in root.GetComponentsInChildren<ItemCatalog>(true))
                    if (lastSorted.All(d => d != null)) WriteCatalog(c, lastSorted, report);
            if (report.Length > 0) Debug.Log($"[Items] {report}");
        };
    }

    /* ========================= NAMES ========================= */

    // Each item's name from its prefab's name, tidied ("lowCuts_Stock" → "Low Cuts"), unless Keep Name is
    // ticked. A name that isn't one we gave (typed in) ticks Keep Name, so it's never overwritten.
    private static void NameItems(List<ItemData> datas, StringBuilder report)
    {
        string suffix = StockBoxGenerator.Settings(false)?.nameSuffix;
        foreach (var d in datas)
        {
            if (d.item == null || d.keepName) continue;
            string raw = d.name.Replace('_', ' ').Trim();
            string current = d.item.displayName ?? "";
            string baseName = d.name;
            if (!string.IsNullOrEmpty(suffix) && baseName.EndsWith(suffix)) baseName = baseName.Substring(0, baseName.Length - suffix.Length);
            string nice = NiceName(baseName);
            if (string.IsNullOrEmpty(nice)) continue;
            bool ours = string.IsNullOrWhiteSpace(current) || current == d.autoName || current == raw ||
                        current == baseName.Trim() || current == nice;
            if (!ours)
            {
                d.keepName = true; // typed in: theirs
                EditorUtility.SetDirty(d);
                continue;
            }
            if (current == nice && d.autoName == nice) continue;
            if (current != nice) report.AppendLine($"'{d.name}' is called \"{nice}\" (tick Keep Name on its ItemData to name it yourself).");
            d.item.displayName = nice;
            d.autoName = nice;
            EditorUtility.SetDirty(d);
        }
    }

    private static readonly HashSet<string> NoiseWords = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "prefab", "pf", "sm", "mdl", "mesh", "model", "fbx", "final", "new", "copy", "variant", "lod", "lod0", "geo", "obj",
    };
    private static readonly HashSet<string> SmallWords = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "of", "the", "with", "for", "on", "in", "to", "or",
    };

    /// <summary>A tidy display name from a prefab or file name: words split, noise dropped, Title Case.</summary>
    public static string NiceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        name = System.Text.RegularExpressions.Regex.Replace(name, @"\(\d+\)$", ""); // "(1)" copies
        // Word breaks: _ - . and spaces; lower→Upper ("lowCuts"); letters↔digits ("Shelf2"); "TVStand" → "TV Stand".
        string s = System.Text.RegularExpressions.Regex.Replace(name, @"[_\-\.]+", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])", " ");
        var words = new List<string>();
        foreach (var w in s.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
        {
            if (NoiseWords.Contains(w)) continue;
            if (w.Length > 1 && w.All(char.IsDigit) && words.Count > 0 && w.Length > 2) continue; // long number tags
            string word = w.All(char.IsUpper) && w.Length <= 4 ? w // TV, XL, USB
                        : words.Count > 0 && SmallWords.Contains(w) ? w.ToLowerInvariant()
                        : char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w.Substring(1).ToLowerInvariant() : "");
            words.Add(word);
        }
        return string.Join(" ", words);
    }

    /* ========================= ICONS ========================= */

    [MenuItem(MenuRoot + "Remake Item Icons", priority = 2)]
    private static void RemakeIconsMenu()
    {
        allPrefabs = LoadAllPrefabs();
        var report = new StringBuilder();
        MakeIcons(FindItemPrefabs(), report, remake: true);
        allPrefabs = null;
        AssetDatabase.SaveAssets();
        Debug.Log($"[Items] Remake Item Icons:\n{(report.Length > 0 ? report.ToString() : "nothing to make (items with an icon of their own keep it)")}");
    }

    // Items with no icon get one made from their model (Assets/Art/ItemIcons). Remake: also redo the ones
    // made before (after changing models or the icon angle). An icon you picked yourself is never touched.
    private static void MakeIcons(List<ItemData> datas, StringBuilder report, bool remake)
    {
        int made = 0;
        try
        {
            for (int i = 0; i < datas.Count; i++)
            {
                var d = datas[i];
                if (d.item == null || d.item.id <= 0) continue;
                bool ours = ItemIconMaker.IsMadeIcon(d.item.icon);
                bool turned = ours && d.iconMadeWith != d.iconTurn; // its Icon Turn was changed: shoot it again
                if (d.item.icon != null && !(ours && (remake || turned))) continue;
                if (EditorUtility.DisplayCancelableProgressBar("Item icons", d.name, i / (float)Mathf.Max(1, datas.Count))) break;
                var sprite = ItemIconMaker.Make(d.gameObject, $"{d.item.id}_{d.name}", d.iconTurn);
                if (sprite == null) { report.AppendLine($"'{d.name}': no icon made (nothing visible on the prefab)."); continue; }
                d.item.icon = sprite;
                d.iconMadeWith = d.iconTurn;
                EditorUtility.SetDirty(d);
                made++;
            }
        }
        finally { EditorUtility.ClearProgressBar(); }
        if (made > 0) report.AppendLine($"Made {made} item icon(s) in {ItemIconMaker.Folder}.");
    }

    /* ========================= UNLOCK REPORT ========================= */

    [MenuItem(MenuRoot + "Log Unlocks", priority = 11)]
    private static void UnlockReportMenu()
    {
        allPrefabs = LoadAllPrefabs();
        Debug.Log(UnlockReport(FindItemPrefabs()));
        allPrefabs = null;
    }

    /// <summary>
    /// Which item categories open up when: by level (ProgressionManager → Category Unlocks, in the open
    /// scene), by license, by franchise, and what's left (orderable from the start). With how many items
    /// each has, and unlocks naming a category no item has (a typo, or not made yet).
    /// </summary>
    private static string UnlockReport(List<ItemData> datas)
    {
        var cmp = System.StringComparer.OrdinalIgnoreCase;
        var items = new Dictionary<string, int>(cmp); // category → items in it
        foreach (var d in datas)
            if (d.item != null)
                foreach (var c in d.item.Categories.Distinct(cmp))
                    items[c] = items.TryGetValue(c, out int n) ? n + 1 : 1;
        var covered = new HashSet<string>(cmp);
        var missing = new List<string>();
        string Cat(string c)
        {
            c = c.Trim();
            covered.Add(c);
            return items.TryGetValue(c, out int n) ? $"{c} ({n})" : $"{c} (no items)";
        }
        void Missing(string c, string where) { if (!items.ContainsKey(c.Trim())) missing.Add($"{c.Trim()} ({where})"); }

        var sb = new StringBuilder("[Items] Unlocks (category (items in it)):\n");

        // Levels, in order.
        sb.Append("LEVELS\n");
        var pm = Object.FindFirstObjectByType<ProgressionManager>(FindObjectsInactive.Include);
        var byLevel = new SortedDictionary<int, List<string>>();
        if (pm != null)
        {
            var list = new SerializedObject(pm).FindProperty("categoryUnlocks");
            for (int i = 0; list != null && i < list.arraySize; i++)
            {
                var e = list.GetArrayElementAtIndex(i);
                string c = e.FindPropertyRelative("category").stringValue;
                int level = e.FindPropertyRelative("level").intValue;
                if (string.IsNullOrWhiteSpace(c)) continue;
                if (!byLevel.TryGetValue(level, out var at)) byLevel[level] = at = new List<string>();
                at.Add(c);
            }
        }
        if (pm == null) sb.Append("  (no ProgressionManager in the open scene)\n");
        else if (byLevel.Count == 0) sb.Append("  (none)\n");
        foreach (var kv in byLevel)
        {
            sb.Append($"  Level {kv.Key}: {string.Join(", ", kv.Value.Select(Cat))}\n");
            foreach (var c in kv.Value) Missing(c, $"level {kv.Key}");
        }

        // Licenses and franchises: the managers' lists in the open scene, else every one in the project.
        void Defs<T>(string title, string field, System.Func<T, string> describe, System.Func<T, IEnumerable<string>> cats)
            where T : ScriptableObject
        {
            sb.Append(title).Append('\n');
            var defs = new List<T>();
            var manager = typeof(T) == typeof(LicenseDef)
                ? (Object)Object.FindFirstObjectByType<LicenseManager>(FindObjectsInactive.Include)
                : Object.FindFirstObjectByType<FranchiseManager>(FindObjectsInactive.Include);
            if (manager != null)
            {
                var list = new SerializedObject(manager).FindProperty(field);
                for (int i = 0; list != null && i < list.arraySize; i++)
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue is T t) defs.Add(t);
            }
            else
                foreach (var guid in AssetDatabase.FindAssets($"t:{typeof(T).Name}"))
                    if (AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guid)) is T t) defs.Add(t);
            if (defs.Count == 0) sb.Append("  (none)\n");
            foreach (var d in defs)
            {
                var list = cats(d).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
                sb.Append($"  {describe(d)}: {(list.Count > 0 ? string.Join(", ", list.Select(Cat)) : "no categories")}\n");
                foreach (var c in list) Missing(c, describe(d));
            }
        }
        Defs<LicenseDef>("LICENSES", "licenses",
            l => $"{l.displayName} (${l.price:N0}{(l.minLevel > 1 ? $", level {l.minLevel}" : "")})", l => l.AllCategories);
        Defs<FranchiseDef>("FRANCHISES", "franchises",
            f => $"{f.displayName} (bids from ${f.startingBid:N0}{(f.minLevel > 1 ? $", level {f.minLevel}" : "")})", f => f.AllCategories);

        // Everything else: orderable from the start.
        var left = items.Keys.Where(c => !covered.Contains(c)).OrderBy(c => c, cmp).ToList();
        sb.Append("FROM THE START (no level, license or franchise)\n");
        sb.Append(left.Count > 0 ? $"  {string.Join(", ", left.Select(c => $"{c} ({items[c]})"))}\n" : "  (none)\n");

        if (missing.Count > 0)
            sb.Append($"NO ITEM HAS THESE (a typo, or not made yet)\n  {string.Join(", ", missing.Distinct(cmp))}\n");
        return sb.ToString();
    }

    // Every prefab in the project, loaded once per update (several passes read it).
    private static List<(string path, GameObject go)> allPrefabs;

    private static List<(string path, GameObject go)> LoadAllPrefabs()
    {
        var list = new List<(string, GameObject)>();
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (go != null) list.Add((path, go));
        }
        return list;
    }

    /// <summary>
    /// Licenses and franchises: each gets a unique id (one with 0, or one another already has, gets the next
    /// free number; the first found, by its path, keeps a shared one), and one still named the default
    /// ("License", "Franchise") or nothing is named after its asset. Ids already in use never change, so
    /// what players have bought stays theirs.
    /// </summary>
    private static void NumberDefs<T>(StringBuilder report, string defaultName, System.Func<T, int> getId,
                                      System.Action<T, int> setId, System.Func<T, string> getName,
                                      System.Action<T, string> setName) where T : ScriptableObject
    {
        var defs = AssetDatabase.FindAssets($"t:{typeof(T).Name}")
            .Select(AssetDatabase.GUIDToAssetPath)
            .OrderBy(p => p, System.StringComparer.Ordinal)
            .Select(p => (path: p, def: AssetDatabase.LoadAssetAtPath<T>(p)))
            .Where(x => x.def != null)
            .ToList();
        var used = new HashSet<int>();
        var renumber = new List<T>();
        foreach (var (_, def) in defs)
        {
            int id = getId(def);
            if (id <= 0 || !used.Add(id)) renumber.Add(def);
        }
        int next = 1;
        foreach (var def in renumber)
        {
            while (used.Contains(next)) next++;
            int was = getId(def);
            setId(def, next);
            used.Add(next);
            EditorUtility.SetDirty(def);
            report.AppendLine($"{defaultName} '{def.name}' had id {was}{(was > 0 ? " (another has it)" : "")}: now {next}.");
        }
        foreach (var (_, def) in defs)
        {
            string name = getName(def);
            if (!string.IsNullOrWhiteSpace(name) && name != defaultName) continue;
            setName(def, Words(def.name));
            EditorUtility.SetDirty(def);
            report.AppendLine($"{defaultName} '{def.name}' named '{Words(def.name)}'.");
        }
    }

    /// <summary>
    /// Every license (franchise) in the project in the open scene's LicenseManager (FranchiseManager) list,
    /// added at the end; nothing taken out, so you can still order them, or leave one out by deleting it.
    /// </summary>
    private static void ListInManager<TDef, TManager>(string field, StringBuilder report)
        where TDef : ScriptableObject where TManager : Object
    {
        var manager = Object.FindFirstObjectByType<TManager>(FindObjectsInactive.Include);
        if (manager == null) return;
        var so = new SerializedObject(manager);
        var list = so.FindProperty(field);
        if (list == null) return;
        var have = new HashSet<Object>();
        for (int i = 0; i < list.arraySize; i++)
        {
            var o = list.GetArrayElementAtIndex(i).objectReferenceValue;
            if (o != null) have.Add(o);
        }
        var added = new List<string>();
        foreach (var path in AssetDatabase.FindAssets($"t:{typeof(TDef).Name}").Select(AssetDatabase.GUIDToAssetPath)
                     .OrderBy(p => p, System.StringComparer.Ordinal))
        {
            var def = AssetDatabase.LoadAssetAtPath<TDef>(path);
            if (def == null || have.Contains(def)) continue;
            list.arraySize++;
            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = def;
            added.Add(def.name);
        }
        if (added.Count == 0) return;
        so.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(manager);
        if (!Application.isPlaying && manager is Component c) EditorSceneManager.MarkSceneDirty(c.gameObject.scene);
        report.AppendLine($"Added to the {typeof(TManager).Name}: {string.Join(", ", added)}.");
    }

    /// <summary>A name or folder name as words: underscores are spaces (and no doubled spaces).</summary>
    public static string Words(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string t = text.Replace('_', ' ');
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        return t.Trim();
    }

    // Folders that say where in the project, not what it is: not categories.
    private static readonly HashSet<string> NotCategories = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "assets", "prefabs", "items", "small", "sml", "sm", "med", "medium", "md", "lrg", "large", "lg", "misc",
        "stocks", "stock",
    };

    /// <summary>
    /// Categories from the folders an item's prefab is in: under Items, without the size folders, Stocks, or
    /// the item's own folder (that's just the item: Books/Book1/Book1.prefab is Books). Only its own folder
    /// left: that one. Items/Small/Stocks/Pants/Jeans/Cheap/x.prefab → Pants, Jeans.
    /// All: every folder name (only the size folders left out), for spotting categories that came from folders.
    /// </summary>
    public static List<string> FolderCategories(string assetPath, bool all = false)
    {
        var parts = assetPath.Replace('\\', '/').Split('/');
        int start = 0;
        for (int i = 0; i < parts.Length - 1; i++)
            if (string.Equals(parts[i], "Items", System.StringComparison.OrdinalIgnoreCase)) start = i + 1;
        int own = parts.Length - 2; // the folder the prefab is in
        var cats = new List<string>();
        string ownName = null;
        for (int i = start; i < parts.Length - 1; i++)
        {
            string c = Words(parts[i]);
            if (c.Length == 0 || SizeFolders.Contains(c)) continue;
            if (!all && NotCategories.Contains(c)) continue;
            if (!all && i == own) { ownName = c; continue; }
            if (!cats.Exists(x => string.Equals(x, c, System.StringComparison.OrdinalIgnoreCase))) cats.Add(c);
        }
        if (cats.Count == 0 && ownName != null) cats.Add(ownName);
        return cats;
    }

    private static readonly HashSet<string> SizeFolders = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "assets", "prefabs", "items", "small", "sml", "sm", "med", "medium", "md", "lrg", "large", "lg", "misc",
    };

    // Items with no categories get their folders'; names still the prefab's (underscores and all) get words.
    private static void FillFromFolders(List<ItemData> datas, StringBuilder report)
    {
        foreach (var d in datas)
        {
            if (d.item == null) continue;
            bool changed = false;
            // Given its folders' categories before some folders were left out (Stocks, its own folder): its
            // folders' categories as they are now. (Only when every category it has is one of its folders' names,
            // and it has all of today's: then they came from its folders, not from you.)
            var had = d.item.Categories.ToList();
            if (had.Count > 0)
            {
                string path = AssetDatabase.GetAssetPath(d);
                var now = FolderCategories(path);
                var folders = FolderCategories(path, all: true);
                var cmp = System.StringComparer.OrdinalIgnoreCase;
                bool fromFolders = had.All(c => folders.Contains(c, cmp)) && now.All(c => had.Contains(c, cmp));
                if (fromFolders && had.Count != now.Count)
                {
                    d.item.categories = now;
                    d.item.category = null;
                    d.item.CategoriesChanged();
                    report.AppendLine($"'{d.name}' categories: {string.Join(", ", now)} (left out {string.Join(", ", had.Where(c => !now.Contains(c, cmp)))}).");
                    changed = true;
                }
            }
            if (!d.item.Categories.Any())
            {
                var cats = FolderCategories(AssetDatabase.GetAssetPath(d));
                if (cats.Count > 0)
                {
                    d.item.categories = cats;
                    d.item.CategoriesChanged();
                    report.AppendLine($"'{d.name}' categories from its folders: {string.Join(", ", cats)}.");
                    changed = true;
                }
            }
            string name = d.item.displayName;
            if ((string.IsNullOrWhiteSpace(name) || name == d.gameObject.name) && Words(d.gameObject.name) != name)
            {
                d.item.displayName = Words(d.gameObject.name);
                changed = true;
            }
            if (changed) EditorUtility.SetDirty(d);
        }
    }

    // Small / Med / Lrg / Misc from the folders on the way to the prefab (Auto if none of them).
    private static ItemDef.SizeClass SizeFromFolder(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        for (int i = parts.Length - 2; i >= 0; i--) // nearest folder first
        {
            switch (parts[i].Trim().ToLowerInvariant())
            {
                case "small": case "sml": case "sm": return ItemDef.SizeClass.Small;
                case "med": case "medium": case "md": return ItemDef.SizeClass.Medium;
                case "lrg": case "large": case "lg": return ItemDef.SizeClass.Large;
                case "misc": return ItemDef.SizeClass.Misc;
            }
        }
        return ItemDef.SizeClass.Auto;
    }

    // Prefabs that are one product on a shelf or rack: in some stock crate's Shelf or Hang Prefabs.
    private static HashSet<GameObject> FindProductPrefabs()
    {
        var set = new HashSet<GameObject>();
        foreach (var (_, go) in allPrefabs)
        {
            if (!go.TryGetComponent<ItemPickupNet>(out var pickup) || !pickup.IsStockCrate) continue;
            var so = new SerializedObject(pickup);
            foreach (var listName in new[] { "shelfPrefabs", "hangPrefabs" })
            {
                var list = so.FindProperty(listName);
                if (list == null) continue;
                for (int i = 0; i < list.arraySize; i++)
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue is GameObject p && p != null) set.Add(p);
            }
        }
        return set;
    }

    // Empty catalog defaults, from prefabs named for them (handLrg, shipmentLrg...).
    private static void FillSizeDefaults(SerializedObject catalog, StringBuilder report)
    {
        var byName = new Dictionary<string, GameObject>();
        foreach (var (path, go) in allPrefabs)
        {
            string key = System.IO.Path.GetFileNameWithoutExtension(path).Replace(" ", "").Replace("_", "").ToLowerInvariant();
            if (!byName.ContainsKey(key)) byName[key] = go;
        }
        GameObject Named(string kind, params string[] sizes)
        {
            foreach (var size in sizes)
                if (byName.TryGetValue(kind + size, out var go) && go != null) return go;
            return null;
        }
        var slots = new (string field, string[] names)[]
        {
            ("small", new[] { "small", "sml", "sm" }),
            ("medium", new[] { "med", "medium", "md" }),
            ("large", new[] { "lrg", "large", "lg" }),
            ("misc", new[] { "misc" }),
        };
        bool changed = false;
        foreach (var (field, names) in slots)
        {
            var hand = catalog.FindProperty(field + ".hand");
            if (hand != null && hand.objectReferenceValue == null && Named("hand", names) is GameObject h)
            {
                hand.objectReferenceValue = h;
                report.AppendLine($"Catalog {field} hand: '{h.name}'.");
                changed = true;
            }
            var ship = catalog.FindProperty(field + ".shipment");
            if (ship != null && ship.objectReferenceValue == null && Named("shipment", names) is GameObject s &&
                s.TryGetComponent<NetworkObject>(out var sno))
            {
                ship.objectReferenceValue = sno;
                report.AppendLine($"Catalog {field} shipment: '{s.name}'.");
                changed = true;
            }
        }
        var def = catalog.FindProperty("defaultShipmentPrefab");
        if (def != null && def.objectReferenceValue == null && byName.TryGetValue("shipment", out var box) && box != null &&
            box.TryGetComponent<NetworkObject>(out var bno))
        {
            def.objectReferenceValue = bno;
            report.AppendLine($"Catalog default shipment: '{box.name}'.");
            changed = true;
        }
        if (changed)
        {
            catalog.ApplyModifiedPropertiesWithoutUndo();
            var target = (ItemCatalog)catalog.targetObject;
            EditorUtility.SetDirty(target);
            if (!Application.isPlaying) EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
        }
    }

    // Every prefab with an ItemData on its root, in a stable order (by path).
    /// <summary>Every item prefab's ItemData (Check Everything).</summary>
    public static List<ItemData> ItemPrefabs()
    {
        allPrefabs = LoadAllPrefabs();
        return FindItemPrefabs();
    }

    /// <summary>Every prefab in Assets (loaded for ItemPrefabs).</summary>
    public static List<(string path, GameObject go)> AllPrefabs() => allPrefabs ??= LoadAllPrefabs();

    private static List<ItemData> FindItemPrefabs()
    {
        var found = new List<ItemData>();
        var box = StockBoxGenerator.Template; // the stock box's ItemData is only the made crates' starting values
        foreach (var (_, go) in allPrefabs)
            if (go != box && go.TryGetComponent<ItemData>(out var d)) found.Add(d);
        return found.OrderBy(d => AssetDatabase.GetAssetPath(d)).ToList();
    }

    // Was this item's id given to this very prefab (not a copy or variant of the one it was given to)?
    private static bool OwnsItsId(ItemData d) =>
        d != null && !string.IsNullOrEmpty(d.idOwner) && d.idOwner == AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(d));

    private static ItemCatalog FindCatalog() =>
        Object.FindFirstObjectByType<ItemCatalog>(FindObjectsInactive.Include);

    // The older entries listed on the catalog itself.
    private static List<ItemDef> LegacyItems(ItemCatalog catalog)
    {
        var result = new List<ItemDef>();
        var prop = new SerializedObject(catalog).FindProperty("items");
        for (int i = 0; i < prop.arraySize; i++)
            if (prop.GetArrayElementAtIndex(i).boxedValue is ItemDef def) result.Add(def);
        return result;
    }

    private static int AddToNetworkPrefabs(IEnumerable<GameObject> prefabs)
    {
        var lists = AssetDatabase.FindAssets("t:NetworkPrefabsList")
            .Select(g => AssetDatabase.LoadAssetAtPath<NetworkPrefabsList>(AssetDatabase.GUIDToAssetPath(g)))
            .Where(l => l != null).ToList();
        if (lists.Count == 0) return 0;
        var target = lists.FirstOrDefault(l => l.name == "DefaultNetworkPrefabs") ?? lists[0];
        int added = 0;
        foreach (var go in prefabs)
        {
            if (go == null || !go.TryGetComponent<NetworkObject>(out _)) continue;
            if (lists.Any(l => l.PrefabList.Any(p => p != null && p.Prefab == go))) continue;
            target.Add(new NetworkPrefab { Prefab = go });
            added++;
        }
        if (added > 0) EditorUtility.SetDirty(target);
        return added;
    }

    /* ========================= MOVING OLD ITEMS ONTO PREFABS ========================= */

    [MenuItem(MenuRoot + "Move Catalog Items Onto Prefabs", priority = 20)]
    private static void MoveOntoPrefabs()
    {
        var catalog = FindCatalog();
        if (catalog == null)
        {
            EditorUtility.DisplayDialog("Move Catalog Items", "No ItemCatalog in the open scene.", "OK");
            return;
        }
        var so = new SerializedObject(catalog);
        var items = so.FindProperty("items");
        if (items.arraySize == 0)
        {
            EditorUtility.DisplayDialog("Move Catalog Items", "The ItemCatalog has no items listed on it: nothing to move.", "OK");
            return;
        }
        if (!EditorUtility.DisplayDialog("Move Catalog Items",
                $"Move the {items.arraySize} item(s) listed on the ItemCatalog onto their world prefabs (as ItemData), " +
                "keeping their ids? Items without a world prefab stay on the catalog.", "Move", "Cancel"))
            return;

        var report = new StringBuilder();
        var done = new HashSet<GameObject>();
        var moved = new List<int>();
        for (int i = 0; i < items.arraySize; i++)
        {
            if (items.GetArrayElementAtIndex(i).boxedValue is not ItemDef def) continue;
            var prefab = def.worldNetworkPrefab != null ? def.worldNetworkPrefab.gameObject : null;
            string label = $"{def.id} '{def.displayName}'";
            if (prefab == null) { report.AppendLine($"{label}: no world prefab, left on the catalog."); continue; }
            if (!done.Add(prefab))
            {
                report.AppendLine($"{label}: its prefab '{prefab.name}' is already another item's, left on the catalog.");
                continue;
            }
            string path = AssetDatabase.GetAssetPath(prefab);
            if (string.IsNullOrEmpty(path)) { report.AppendLine($"{label}: its world prefab isn't a prefab asset, left on the catalog."); continue; }

            var root = PrefabUtility.LoadPrefabContents(path);
            try
            {
                if (root.TryGetComponent<ItemData>(out var existing) && existing.item != null && existing.item.id > 0 &&
                    existing.item.id != def.id)
                {
                    report.AppendLine($"{label}: '{prefab.name}' already has an ItemData (item {existing.item.id}), left on the catalog.");
                    continue;
                }
                var data = existing != null ? existing : root.AddComponent<ItemData>();
                data.item = def.Copy();
                data.item.worldNetworkPrefab = null; // it's this prefab
                if (root.TryGetComponent<ItemPickupNet>(out var pickup)) pickup.itemId = def.id;
                PrefabUtility.SaveAsPrefabAsset(root, path);
                moved.Add(i);
                report.AppendLine($"{label} → '{path}'.");
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        // Off the catalog's own list (from the end, so the indexes stay right).
        for (int k = moved.Count - 1; k >= 0; k--) items.DeleteArrayElementAtIndex(moved[k]);
        so.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(catalog);
        EditorSceneManager.MarkSceneDirty(catalog.gameObject.scene);
        AssetDatabase.SaveAssets();
        Debug.Log($"[Items] Moved {moved.Count} item(s) onto their prefabs. Save the scene to keep the change.\n{report}");
        UpdateCatalog(quiet: false);
    }
}

/// <summary>
/// ItemData in the Inspector: the id shown (not edited; given by Tools > Mall Sim > Items > Update Item
/// Catalog), the rest of the entry as usual. Several selected at once can be edited together.
/// </summary>
[CustomEditor(typeof(ItemData)), CanEditMultipleObjects]
public class ItemDataEditor : Editor
{
    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        var id = serializedObject.FindProperty("item.id");
        string shown = id.hasMultipleDifferentValues ? "—" : id.intValue > 0 ? id.intValue.ToString() : "none yet (given before Play)";
        EditorGUILayout.LabelField("Item Id", shown);
        EditorGUILayout.PropertyField(serializedObject.FindProperty("keepName"));
        EditorGUILayout.PropertyField(serializedObject.FindProperty("iconTurn"));
        EditorGUILayout.Space(4);

        var prop = serializedObject.FindProperty("item");
        var end = prop.GetEndProperty();
        bool enter = true;
        while (prop.NextVisible(enter) && !SerializedProperty.EqualContents(prop, end))
        {
            enter = false;
            if (prop.name == "id" || prop.name == "worldNetworkPrefab") continue; // filled in for you
            EditorGUILayout.PropertyField(prop, true);
        }
        serializedObject.ApplyModifiedProperties();
    }
}
