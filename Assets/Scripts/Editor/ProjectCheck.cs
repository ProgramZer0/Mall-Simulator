using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

/// <summary>
/// Tools → Mall Sim → Check Everything: one pass over the whole project, for anything missed.
///   1. Update Item Catalog (as from its menu, quietly).
///   2. The Mall Setup check on every store (the open scene).
///   3. Whether the Skin Cover bake is up to date.
///   4. Items: no categories, no price, unknown colors, categories that look like typos of each other.
///   5. Customer personalities and groups: never used, bad ranges, likes for categories no item has.
///   6. Clothing Sets: used by nothing, empty or repeated pieces, pieces on no model, a model piece in no set,
///      a customer body with nothing to wear in a slot.
///   7. Every ScriptableObject and prefab: missing references, missing scripts, empty list slots, category and
///      color names that don't exist.
/// Errors and warnings go to the Console one by one (click to find the asset); notes are grouped. The whole
/// report is also written to Logs/CheckEverything.txt.
/// </summary>
public static class ProjectCheck
{
    private enum Level { Error, Warning, Note }

    private struct Finding
    {
        public Level level;
        public string section, text;
        public Object target;
    }

    private static readonly List<Finding> found = new();
    private static string section;

    private static void Add(Level level, string text, Object target = null) =>
        found.Add(new Finding { level = level, section = section, text = text, target = target });

    [MenuItem("Tools/Mall Sim/Check Everything", priority = 2)]
    public static void Run()
    {
        found.Clear();
        try
        {
            Step("Item catalog", 0.05f);
            string catalog = ItemSetupTool.UpdateCatalog(quiet: true);
            foreach (var line in catalog.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                Add(line.Contains("add one") || line.Contains("Out of ids") ? Level.Warning : Level.Note, line);

            Step("Mall setup", 0.2f);
            foreach (var (level, text, target, store) in MallSetupWindow.CheckResults())
            {
                var lv = level == "Error" ? Level.Error : level == "Warning" ? Level.Warning : Level.Note;
                Add(lv, store != null ? $"{store}: {text}" : text, target);
            }

            Step("Skin Cover bake", 0.35f);
            foreach (var p in SkinCoverBaker.Problems()) Add(Level.Warning, p, AssetDatabase.LoadAssetAtPath<Object>(SkinCoverBaker.AssetPath));

            Step("Items", 0.45f);
            var items = ItemSetupTool.ItemPrefabs();
            var categories = CheckItems(items);
            var palette = PaletteNames();

            Step("Licenses and franchises", 0.55f);
            CheckLicenses(items, categories);

            Step("Personalities and groups", 0.6f);
            var personalities = LoadAll<CustomerPersonality>();
            var groups = LoadAll<CustomerGroupDef>();
            CheckPersonalities(personalities, groups);
            CheckGroups(groups);

            Step("Clothing Sets", 0.7f);
            CheckClothing(personalities);

            Step("Event decorations", 0.75f);
            CheckDecorations();

            Step("Every ScriptableObject and prefab", 0.8f);
            CheckAssets(categories, palette);
        }
        finally { EditorUtility.ClearProgressBar(); }

        Report();
    }

    private static void Step(string name, float progress)
    {
        section = name;
        EditorUtility.DisplayProgressBar("Check Everything", name, progress);
    }

    /* ========================= ITEMS ========================= */

    // Every item category (as written, with how many items have it).
    private static Dictionary<string, int> CheckItems(List<ItemData> items)
    {
        var cats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var spelled = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase); // each way it's written
        var palette = PaletteNames();
        var names = new Dictionary<string, List<ItemData>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in items)
        {
            var def = d.item;
            if (def == null) { Add(Level.Error, $"'{d.name}' has an ItemData with no item.", d); continue; }
            var list = def.Categories.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            if (list.Count == 0) Add(Level.Warning, $"'{d.name}' has no categories: no customer likes it, no license or event finds it.", d);
            foreach (var c in list)
            {
                string k = c.Trim();
                cats[k] = cats.TryGetValue(k, out int n) ? n + 1 : 1;
                if (!spelled.TryGetValue(k, out var set)) spelled[k] = set = new HashSet<string>();
                set.Add(k);
            }
            if (def.showInShop && def.price <= 0) Add(Level.Warning, $"'{d.name}' is in the shop with a price of {def.price}.", d);
            // (World Network Prefab is filled in from the prefab's own NetworkObject when the catalog loads.)
            if (def.showInShop && d.GetComponent<Unity.Netcode.NetworkObject>() == null)
                Add(Level.Warning, $"'{d.name}' is in the shop but its prefab has no NetworkObject on its root: it can't be placed in the world.", d);
            if (palette != null && def.colors != null)
                foreach (var c in def.colors)
                    if (!string.IsNullOrWhiteSpace(c) && !palette.Contains(c.Trim()))
                        Add(Level.Warning, $"'{d.name}' lists color '{c}', which isn't in the paint palette{Closest(c, palette)}.", d);
            if (def.showInShop && !string.IsNullOrWhiteSpace(def.displayName))
            {
                if (!names.TryGetValue(def.displayName.Trim(), out var same)) names[def.displayName.Trim()] = same = new List<ItemData>();
                same.Add(d);
            }
        }
        foreach (var kv in names.Where(kv => kv.Value.Count > 1))
            Add(Level.Note, $"{kv.Value.Count} shop items are called '{kv.Key}': {string.Join(", ", kv.Value.Take(5).Select(d => d.name))}" +
                            (kv.Value.Count > 5 ? "…" : "") + ".", kv.Value[0]);

        // Categories that look like typos of each other (case doesn't matter: categories ignore it).
        var keys = cats.Keys.ToList();
        for (int i = 0; i < keys.Count; i++)
            for (int j = i + 1; j < keys.Count; j++)
            {
                string a = keys[i], b = keys[j];
                if (Similar(a, b))
                    Add(Level.Warning, $"Item categories '{a}' ({cats[a]} item(s)) and '{b}' ({cats[b]} item(s)) look like the same one " +
                                       "spelled two ways: something looking for one won't find the other.");
            }
        return cats;
    }

    /* ========================= LICENSES AND FRANCHISES ========================= */

    private static void CheckLicenses(List<ItemData> items, Dictionary<string, int> categories)
    {
        var defs = items.Where(d => d.item != null).ToList();
        var licenses = LoadAll<LicenseDef>();
        var franchises = LoadAll<FranchiseDef>();
        var all = licenses.Select(l => (obj: (Object)l, kind: "License", name: l.displayName, id: l.id, cats: l.AllCategories.ToList(),
                                        covers: (Func<ItemDef, bool>)l.Covers))
            .Concat(franchises.Select(f => (obj: (Object)f, kind: "Franchise", name: f.displayName, id: f.id, cats: f.AllCategories.ToList(),
                                            covers: (Func<ItemDef, bool>)f.Covers)))
            .ToList();

        foreach (var (obj, kind, name, _, cats, covers) in all)
        {
            if (cats.Count == 0) { Add(Level.Warning, $"{kind} '{name}' has no categories: it covers nothing.", obj); continue; }
            var covered = defs.Where(d => covers(d.item)).ToList();
            var inShop = covered.Where(d => d.item.showInShop).ToList();
            if (covered.Count == 0) Add(Level.Warning, $"{kind} '{name}' ({string.Join(", ", cats)}) covers no items.", obj);
            else if (inShop.Count == 0) Add(Level.Warning, $"{kind} '{name}' only covers items that aren't in the shop: {List(covered)}.", obj);
            else Add(Level.Note, $"{kind} '{name}' ({string.Join(", ", cats)}) covers {inShop.Count} shop item(s): {List(inShop)}.", obj);

            // A category spelled like another one that more items have ("HighTop" vs "High Tops").
            foreach (var c in cats.Where(c => !string.IsNullOrWhiteSpace(c)))
            {
                categories.TryGetValue(c.Trim(), out int mine);
                foreach (var other in categories.Keys)
                {
                    if (string.Equals(other, c.Trim(), StringComparison.OrdinalIgnoreCase) || !Similar(c, other)) continue;
                    int theirs = categories[other];
                    var whose = defs.Where(d => d.item.Categories.Any(x => string.Equals(x?.Trim(), c.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
                    Add(Level.Warning, $"{kind} '{name}' has category '{c}', which {mine} item(s) have" +
                                       (whose.Count > 0 ? $" ({List(whose)})" : "") + $", but '{other}' is on {theirs} item(s): is that the one you meant?", obj);
                }
            }
        }

        if (franchises.Count > 0)
            foreach (var f in franchises)
                foreach (var c in f.needsCategories.Where(c => !string.IsNullOrWhiteSpace(c)))
                    if (!defs.Any(d => d.item.showInShop && d.item.HasCategory(c)))
                        Add(Level.Warning, $"Franchise '{f.displayName}' needs '{c}' but no shop item has it: nobody can ever qualify.", f);

        foreach (var g in licenses.GroupBy(l => l.id).Where(g => g.Count() > 1))
            Add(Level.Error, $"{g.Count()} licenses share id {g.Key}: {string.Join(", ", g.Select(l => l.name))} (ids must be unique).", g.First());
        foreach (var g in franchises.GroupBy(f => f.id).Where(g => g.Count() > 1))
            Add(Level.Error, $"{g.Count()} franchises share id {g.Key}: {string.Join(", ", g.Select(f => f.name))} (ids must be unique).", g.First());
    }

    private static string List(List<ItemData> items) =>
        string.Join(", ", items.Take(6).Select(d => string.IsNullOrWhiteSpace(d.item.displayName) ? d.name : d.item.displayName)) +
        (items.Count > 6 ? $" and {items.Count - 6} more" : "");

    /* ========================= PERSONALITIES AND GROUPS ========================= */

    private static void CheckPersonalities(List<CustomerPersonality> all, List<CustomerGroupDef> groups)
    {
        var settings = Object.FindFirstObjectByType<StoreAppealSettings>(FindObjectsInactive.Include);
        var inGroups = new HashSet<CustomerPersonality>(groups.SelectMany(g =>
            (g.personalities ?? new List<CustomerPersonality>()).Concat(g.childPersonalities ?? new List<CustomerPersonality>())).Where(p => p != null));
        // Children (a group's Child Personalities) come with their parents: no money of their own is right.
        var children = new HashSet<CustomerPersonality>(groups.SelectMany(g => g.childPersonalities ?? new List<CustomerPersonality>()).Where(p => p != null));
        if (settings == null) Add(Level.Note, "No StoreAppealSettings in the open scene: couldn't check which personalities come to the mall.");
        var byName = new Dictionary<string, List<CustomerPersonality>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in all)
        {
            string path = AssetDatabase.GetAssetPath(p);
            bool inResources = path.Contains("/Resources/Customer Personalities/");
            if (settings != null)
            {
                bool listed = settings.personalities.Contains(p) || inResources && settings.alsoFromResources || inGroups.Contains(p);
                if (!listed)
                    Add(Level.Warning, $"Personality '{p.Name}' never comes to the mall: not in StoreAppealSettings → Personalities, " +
                                       "not in Resources/Customer Personalities, and in no Customer Group.", p);
            }
            if (p.spawnWeight <= 0f && !inGroups.Contains(p))
                Add(Level.Warning, $"Personality '{p.Name}' has Spawn Weight 0 and is in no group: never seen.", p);
            if (p.clothing == null) Add(Level.Note, $"Personality '{p.Name}' has no Clothing Set: wears the Customer Manager's Clothing.", p);
            if ((p.outfits == null || p.outfits.Count == 0) && p.shirtColor.a <= 0f)
                Add(Level.Note, $"Personality '{p.Name}' has no Outfits: its colors are picked from its name.", p);
            else if (p.outfits != null && p.outfits.Count > 0 && p.outfits.All(o => o == null || o.weight <= 0f))
                Add(Level.Warning, $"Personality '{p.Name}': every Outfit has weight 0 (none is ever picked).", p);
            if (p.budgetDollars.x > p.budgetDollars.y) Add(Level.Warning, $"Personality '{p.Name}': Budget Dollars min is more than max.", p);
            if (p.budgetDollars.y <= 0f && !p.bystander && !children.Contains(p)) Add(Level.Warning, $"Personality '{p.Name}' brings no money but isn't a bystander.", p);
            if (p.wantItems.x > p.wantItems.y) Add(Level.Warning, $"Personality '{p.Name}': Want Items min is more than max.", p);
            if ((p.likes == null || p.likes.Count == 0) && !p.bystander && !children.Contains(p)) Add(Level.Note, $"Personality '{p.Name}' likes nothing in particular.", p);
            if (p.colorTastes != null)
                foreach (var g in p.colorTastes.Where(t => t != null && !string.IsNullOrEmpty(t.color))
                             .GroupBy(t => t.color, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                    Add(Level.Warning, $"Personality '{p.Name}' lists color '{g.Key}' {g.Count()} times in Color Tastes.", p);
            if (!byName.TryGetValue(p.Name, out var same)) byName[p.Name] = same = new List<CustomerPersonality>();
            same.Add(p);
        }
        foreach (var kv in byName.Where(kv => kv.Value.Count > 1))
            Add(Level.Warning, $"{kv.Value.Count} personalities are called '{kv.Key}': " +
                               string.Join(", ", kv.Value.Select(AssetDatabase.GetAssetPath)) + ".", kv.Value[0]);
    }

    private static void CheckGroups(List<CustomerGroupDef> groups)
    {
        foreach (var g in groups)
        {
            if (g.size.x > g.size.y) Add(Level.Warning, $"Group '{g.Name}': Size min is more than max.", g);
            if (g.adults.x > g.adults.y) Add(Level.Warning, $"Group '{g.Name}': Adults min is more than max.", g);
            if (g.children.x > g.children.y) Add(Level.Warning, $"Group '{g.Name}': Children min is more than max.", g);
            if (g.kind == CustomerGroupDef.Kind.Family && (g.childPersonalities == null || !g.childPersonalities.Any(p => p != null)))
                Add(Level.Warning, $"Family group '{g.Name}' has no Child Personalities.", g);
            if (g.kind != CustomerGroupDef.Kind.Family && g.size.y < 2) Add(Level.Warning, $"Group '{g.Name}' is at most {g.size.y} person.", g);
        }
    }

    /* ========================= CLOTHING ========================= */

    private static void CheckClothing(List<CustomerPersonality> personalities)
    {
        var sets = SkinCoverBaker.AllSets();
        var used = new HashSet<ClothingSet>(personalities.Where(p => p.clothing != null).Select(p => p.clothing));
        var customerSets = new HashSet<ClothingSet>(used);

        // Sets on scene objects and prefabs (PlayerBody, Mannequin, CustomerManager...).
        var holders = new List<Component>();
        foreach (var (_, go) in ItemSetupTool.AllPrefabs())
        {
            holders.AddRange(go.GetComponentsInChildren<PlayerBody>(true));
            holders.AddRange(go.GetComponentsInChildren<Mannequin>(true));
        }
        holders.AddRange(Object.FindObjectsByType<PlayerBody>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        holders.AddRange(Object.FindObjectsByType<Mannequin>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        var manager = Object.FindFirstObjectByType<CustomerManager>(FindObjectsInactive.Include);
        if (manager != null) holders.Add(manager);
        foreach (var h in holders)
        {
            var it = new SerializedObject(h).GetIterator();
            while (it.Next(true))
                if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue is ClothingSet s)
                {
                    used.Add(s);
                    if (h is CustomerManager) customerSets.Add(s);
                }
        }

        foreach (var s in sets)
        {
            if (!used.Contains(s))
                Add(Level.Warning, $"Clothing Set '{s.name}' is used by nothing (no personality, PlayerBody, Mannequin or Customer Manager).", s);
            if (s.garments == null || s.garments.Count == 0) { Add(Level.Warning, $"Clothing Set '{s.name}' is empty.", s); continue; }
            for (int i = 0; i < s.garments.Count; i++)
                if (s.garments[i] == null || string.IsNullOrWhiteSpace(s.garments[i].mesh))
                    Add(Level.Warning, $"Clothing Set '{s.name}': piece {i} has no Mesh name.", s);
            foreach (var g in s.garments.Where(p => p != null && !string.IsNullOrWhiteSpace(p.mesh))
                         .GroupBy(p => p.mesh.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                Add(Level.Warning, $"Clothing Set '{s.name}' lists '{g.Key}' {g.Count()} times (only the first is used).", s);
        }

        // Body models: the meshes on them, clothing and not.
        var models = SkinCoverBaker.BodyModels(sets);
        var meshesOn = new Dictionary<string, HashSet<string>>();
        foreach (var path in models)
        {
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var names = new HashSet<string>(go.GetComponentsInChildren<Renderer>(true).Select(r => r.gameObject.name), StringComparer.OrdinalIgnoreCase);
            meshesOn[path] = names;
            foreach (var n in names)
                if (!PlayerBody.IsSkinName(n) && !IgnoredModelMesh(n) && !sets.Any(s => s.IndexOfMesh(n) >= 0))
                    Add(Level.Warning, $"'{Path.GetFileName(path)}' has a mesh '{n}' that's in no Clothing Set: it's never switched off " +
                                       "(worn all the time, over everything). Add it to a set, or name it like Body/Head if it's skin.", go);
        }

        // Customer sets against the customer models.
        GameObject male = null, female = null;
        if (manager != null)
        {
            var so = new SerializedObject(manager);
            male = so.FindProperty("maleCustomer")?.objectReferenceValue as GameObject;
            female = so.FindProperty("femaleCustomer")?.objectReferenceValue as GameObject;
        }
        var bodies = new List<(string label, HashSet<string> names)>();
        if (male != null) bodies.Add(("male", Names(male)));
        if (female != null) bodies.Add(("female", Names(female)));
        if (manager != null && bodies.Count == 0) Add(Level.Note, "Customer Manager has no Male / Female Customer: customer sets not checked against the models.", manager);
        foreach (var s in customerSets.Where(s => s.garments != null))
        {
            if (bodies.Count == 0) break;
            foreach (var p in s.garments.Where(p => p != null && !string.IsNullOrWhiteSpace(p.mesh) && p.customerWeight > 0f))
                if (!bodies.Any(b => b.names.Any(n => PlayerBody.PieceOfMesh(new[] { p }, n, out _) == 0)))
                    Add(Level.Note, $"Clothing Set '{s.name}': '{p.mesh}' isn't on either customer model (never worn by customers).", s);
            foreach (var (label, names) in bodies)
                foreach (var slot in new[] { PlayerBody.Slot.Top, PlayerBody.Slot.Bottom, PlayerBody.Slot.Shoes })
                {
                    float w = s.garments.Where(p => p != null && p.slot == slot && p.customerWeight > 0f &&
                                                    names.Any(n => PlayerBody.PieceOfMesh(new[] { p }, n, out _) == 0)).Sum(p => p.customerWeight);
                    if (w <= 0f) Add(Level.Warning, $"Clothing Set '{s.name}': a {label} customer has no {slot} to wear from it.", s);
                }
        }
    }

    // Meshes on the body models that are only there for modeling (going away later): not flagged as worn by everyone.
    private static bool IgnoredModelMesh(string name) => name.IndexOf("Template", StringComparison.OrdinalIgnoreCase) >= 0;

    private static HashSet<string> Names(GameObject go) =>
        new(go.GetComponentsInChildren<Renderer>(true).Select(r => r.gameObject.name), StringComparer.OrdinalIgnoreCase);

    /* ========================= EVENT DECORATIONS ========================= */

    private static void CheckDecorations()
    {
        var decorations = Object.FindObjectsByType<EventDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        if (decorations.Length == 0) return;
        var manager = Object.FindFirstObjectByType<MallEventManager>(FindObjectsInactive.Include);
        var known = new HashSet<MallEventDef>();
        if (manager != null)
        {
            var so = new SerializedObject(manager);
            foreach (var name in new[] { "events", "seasons" })
            {
                var list = so.FindProperty(name);
                for (int i = 0; list != null && i < list.arraySize; i++)
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue is MallEventDef e) known.Add(e);
            }
        }
        else Add(Level.Warning, "There are event decorations but no MallEventManager in the open scene: they never show.");
        foreach (var d in decorations)
        {
            if (d.events == null || !d.events.Any(e => e != null))
                Add(Level.Warning, $"Event decoration '{d.name}' has no events: it never shows.", d);
            else if (manager != null)
                foreach (var e in d.events.Where(e => e != null && !known.Contains(e)))
                    Add(Level.Warning, $"Event decoration '{d.name}' is for '{e.displayName}', which isn't in the MallEventManager's " +
                                       "Events or Seasons: it never runs.", d);
            if (d.GetComponentInParent<Unity.Netcode.NetworkObject>(true) != null)
                Add(Level.Warning, $"Event decoration '{d.name}' is on (or under) a NetworkObject: keep decorations plain scene objects.", d);
        }
    }

    /* ========================= EVERY ASSET ========================= */

    private static void CheckAssets(Dictionary<string, int> categories, HashSet<string> palette)
    {
        // ScriptableObjects that can't load (missing script).
        foreach (var file in Directory.GetFiles("Assets", "*.asset", SearchOption.AllDirectories))
        {
            string path = file.Replace('\\', '/');
            if (AssetDatabase.GetMainAssetTypeAtPath(path) == null || AssetDatabase.LoadMainAssetAtPath(path) == null)
                Add(Level.Error, $"'{path}' can't be loaded (its script is missing or was renamed).");
        }

        // Our own ScriptableObjects: references, list slots, category and color names.
        foreach (var guid in AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (obj is not ScriptableObject so || so.GetType().Assembly.GetName().Name.StartsWith("Assembly-CSharp") == false || so is SkinCoverBake) continue;
                CheckFields(so, categories, palette);
            }
        }

        // Prefabs and the open scene: missing scripts and missing references.
        foreach (var (path, go) in ItemSetupTool.AllPrefabs())
        {
            int missing = go.GetComponentsInChildren<Transform>(true).Sum(t => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(t.gameObject));
            if (missing > 0) Add(Level.Warning, $"Prefab '{path}' has {missing} missing script(s).", go);
            foreach (var c in go.GetComponentsInChildren<MonoBehaviour>(true))
                if (c != null && c.GetType().Assembly.GetName().Name.StartsWith("Assembly-CSharp")) MissingRefs(c, $"prefab '{Path.GetFileName(path)}'", go);
        }
        for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
            if (!scene.isLoaded) continue;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    int missing = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(t.gameObject);
                    if (missing > 0) Add(Level.Warning, $"'{PathOf(t)}' in scene '{scene.name}' has {missing} missing script(s).", t.gameObject);
                }
                foreach (var c in root.GetComponentsInChildren<MonoBehaviour>(true))
                    if (c != null && c.GetType().Assembly.GetName().Name.StartsWith("Assembly-CSharp")) MissingRefs(c, $"scene '{scene.name}'", c);
            }
        }
    }

    private static void CheckFields(ScriptableObject so, Dictionary<string, int> categories, HashSet<string> palette)
    {
        string where = $"{so.GetType().Name} '{so.name}'";
        var it = new SerializedObject(so).GetIterator();
        while (it.Next(true))
        {
            if (it.propertyType == SerializedPropertyType.ObjectReference)
            {
                if (it.objectReferenceValue == null && it.objectReferenceInstanceIDValue != 0)
                    Add(Level.Error, $"{where}: {Nice(it.propertyPath)} points at something that's gone (deleted or moved out of the project).", so);
                else if (it.objectReferenceValue == null && it.propertyPath.EndsWith("]") && it.propertyPath.Contains(".Array.data["))
                    Add(Level.Warning, $"{where}: {Nice(it.propertyPath)} is an empty slot in a list.", so);
                continue;
            }
            if (it.propertyType != SerializedPropertyType.String) continue;
            string value = it.stringValue?.Trim();
            if (string.IsNullOrEmpty(value)) continue;
            string path = it.propertyPath.ToLowerInvariant();
            string field = LastField(path);
            if (field.Contains("categor") && categories.Count > 0 && !categories.ContainsKey(value))
                Add(Level.Warning, $"{where}: {Nice(it.propertyPath)} is '{value}', which no item has as a category{Closest(value, categories.Keys)}.", so);
            else if (palette != null && (field == "color" || field == "colors") && !palette.Contains(value))
                Add(Level.Warning, $"{where}: {Nice(it.propertyPath)} is '{value}', which isn't in the paint palette{Closest(value, palette)}.", so);
        }
    }

    private static void MissingRefs(Component c, string where, Object ping)
    {
        var it = new SerializedObject(c).GetIterator();
        while (it.Next(true))
            if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue == null && it.objectReferenceInstanceIDValue != 0)
                Add(Level.Warning, $"{c.GetType().Name} on '{PathOf(c.transform)}' ({where}): {Nice(it.propertyPath)} points at something that's gone.", ping);
    }

    /* ========================= REPORT ========================= */

    private static void Report()
    {
        int errors = found.Count(f => f.level == Level.Error), warnings = found.Count(f => f.level == Level.Warning),
            notes = found.Count(f => f.level == Level.Note);
        var file = new StringBuilder();
        file.AppendLine($"Check Everything, {DateTime.Now:yyyy-MM-dd HH:mm}: {errors} error(s), {warnings} warning(s), {notes} note(s).");
        foreach (var group in found.GroupBy(f => f.section))
        {
            file.AppendLine().AppendLine($"== {group.Key} ==");
            foreach (var f in group.OrderBy(f => f.level)) file.AppendLine($"[{f.level}] {f.text}");
            foreach (var f in group.Where(f => f.level != Level.Note))
            {
                string line = $"[Check: {f.section}] {f.text}";
                if (f.level == Level.Error) Debug.LogError(line, f.target);
                else Debug.LogWarning(line, f.target);
            }
            var groupNotes = group.Where(f => f.level == Level.Note).Select(f => "  " + f.text).ToList();
            if (groupNotes.Count > 0) Debug.Log($"[Check: {group.Key}] {groupNotes.Count} note(s):\n{string.Join("\n", groupNotes)}");
        }
        string outPath = Path.Combine("Logs", "CheckEverything.txt");
        try
        {
            Directory.CreateDirectory("Logs");
            File.WriteAllText(outPath, file.ToString());
        }
        catch (Exception e) { Debug.LogWarning($"[Check] Couldn't write {outPath}: {e.Message}"); }
        string summary = $"[Check] Everything checked: {errors} error(s), {warnings} warning(s), {notes} note(s). Full report: {outPath}";
        if (errors > 0) Debug.LogError(summary);
        else if (warnings > 0) Debug.LogWarning(summary);
        else Debug.Log(summary);
    }

    /* ========================= HELPERS ========================= */

    private static List<T> LoadAll<T>() where T : Object =>
        AssetDatabase.FindAssets("t:" + typeof(T).Name, new[] { "Assets" })
            .Select(g => AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(g))).Where(x => x != null).ToList();

    // The paint palette's color names (null: no palette in the open scene, colors not checked).
    private static HashSet<string> PaletteNames()
    {
        var palette = PaintPalette.Instance != null ? PaintPalette.Instance : Object.FindFirstObjectByType<PaintPalette>(FindObjectsInactive.Include);
        if (palette == null) return null;
        return new HashSet<string>(palette.Names().Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);
    }

    private static string LastField(string propertyPath)
    {
        // "likes.Array.data[2].category" → "category"; "colors.Array.data[0]" → "colors".
        var parts = propertyPath.Split('.').Where(p => p != "array" && !p.StartsWith("data[")).ToArray();
        return parts.Length > 0 ? parts[^1] : propertyPath;
    }

    private static string Nice(string propertyPath) => propertyPath.Replace(".Array.data[", "[");

    private static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;

    private static string Closest(string value, IEnumerable<string> options)
    {
        string best = null;
        int bestD = int.MaxValue;
        foreach (var o in options)
        {
            int d = Distance(value.ToLowerInvariant(), o.ToLowerInvariant());
            if (d < bestD) { bestD = d; best = o; }
        }
        return best != null && bestD <= Math.Max(2, value.Length / 3) ? $" (did you mean '{best}'?)" : "";
    }

    // Two categories that are probably one spelled two ways: the same but for spaces or dashes ("Kitchen Ware" /
    // "Kitchenware"), one is the other + "s" ("TV" / "TVs"), or the same length with a letter or two swapped
    // ("Dumpbells" / "Dumbbells"). Not words that only differ by an added letter ("Dresses" / "Dressers").
    private static bool Similar(string a, string b)
    {
        string x = a.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        string y = b.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        if (x == y) return true;
        if (x + "s" == y || y + "s" == x) return true;
        if (x.Length != y.Length || x.Length < 5) return false;
        int diff = 0;
        for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) diff++;
        return diff <= (x.Length >= 8 ? 2 : 1);
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
