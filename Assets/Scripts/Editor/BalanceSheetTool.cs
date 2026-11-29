#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

/// <summary>
/// The balancing pass, as a spreadsheet:
/// - Export Balance Sheet: every item prefab (ItemData) to Balancing/items.csv (next to Assets, so it can be
///   committed): what it is (categories, rarity, sizes, size class, level, crate amount, physical size, decor,
///   sellable) and its numbers now (price = order cost, market price = MSRP to customers, delivery seconds),
///   plus empty new_price / new_market_price / new_delivery_seconds columns. Also every customer personality
///   (Balancing/personalities.json) for the taste pass.
/// - Import Balance Sheet: reads the new_ columns back (blank = leave it) and sets them on the prefabs, by path
///   (then id). Rows for crates made from BoxStock are skipped: those copy their product, so set the product.
///   Then runs nothing else: run Update Item Catalog afterwards so made crates pick up their products' numbers.
/// Tools > Mall Sim > Items.
/// </summary>
public static class BalanceSheetTool
{
    private const string Folder = "Balancing";
    private static string SheetPath => Path.Combine(Folder, "items.csv");

    private static readonly string[] Columns =
    {
        "path", "id", "name", "kind", "categories", "rarity", "sizes", "size_class", "min_level", "in_shop",
        "special_market", "units_per_crate", "size_m", "decor", "sellable",
        "price", "market_price", "delivery_seconds",
        "new_price", "new_market_price", "new_delivery_seconds", "notes",
    };

    [MenuItem("Tools/Mall Sim/Items/Export Balance Sheet", priority = 30)]
    private static void Export()
    {
        Directory.CreateDirectory(Folder);
        var template = StockBoxGenerator.Template;
        var rows = new List<string[]>();
        foreach (var (path, go, data) in ItemPrefabs())
        {
            var it = data.item;
            var pickup = go.GetComponent<ItemPickupNet>();
            bool crate = pickup != null && pickup.IsStockCrate;
            bool made = StockBoxGenerator.IsMadeCrate(go, template);
            string kind = made ? "crate (made: edit its product)" : crate ? "crate (hand made)" : "item";

            // Physical size: the product's for a crate, else the item's.
            Bounds b = default;
            try
            {
                var model = crate && pickup.ShelfPrefab != null ? pickup.ShelfPrefab : go;
                b = PlacementCheck.ComputeLocalBounds(model);
            }
            catch { /* no renderers: leave it 0 */ }

            var decor = go.GetComponent<Decor>();
            string decorText = decor != null ? string.Join(" ", decor.features.Select(f => $"{f.name}:{f.amount:0.##}")) : "";
            rows.Add(new[]
            {
                path, it.id.ToString(), it.displayName, kind, string.Join("|", it.Categories), it.rarity.ToString(),
                it.sizes.ToString(), it.sizeClass.ToString(), it.minLevel.ToString(), it.showInShop ? "1" : "0",
                it.inSpecialMarket ? "1" : "0", crate ? pickup.UnitsPerCrate.ToString() : "",
                b.size == Vector3.zero ? "" : $"{b.size.x:0.00}x{b.size.y:0.00}x{b.size.z:0.00}",
                decorText, go.GetComponent<Sellable>() != null ? "1" : "0",
                it.price.ToString(), F(it.marketPrice), F(it.deliverySeconds),
                "", "", "", "",
            });
        }
        rows.Sort((a, c) => string.CompareOrdinal(a[4] + a[2], c[4] + c[2])); // by category, then name

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Columns));
        foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(Csv)));
        File.WriteAllText(SheetPath, sb.ToString(), new UTF8Encoding(true));

        ExportPersonalities();
        Debug.Log($"[BalanceSheet] Exported {rows.Count} items to {Path.GetFullPath(SheetPath)} (and personalities.json). " +
                  "Commit the Balancing folder, or send the files.");
        EditorUtility.RevealInFinder(SheetPath);
    }

    [MenuItem("Tools/Mall Sim/Items/Import Balance Sheet", priority = 31)]
    private static void Import()
    {
        if (!File.Exists(SheetPath))
        {
            EditorUtility.DisplayDialog("Import Balance Sheet", $"No {SheetPath} next to the Assets folder.", "OK");
            return;
        }
        var lines = ReadCsv(File.ReadAllText(SheetPath));
        if (lines.Count < 2) return;
        var head = lines[0];
        int Col(string name) => Array.IndexOf(head, name);
        int cPath = Col("path"), cId = Col("id"), cKind = Col("kind"),
            cPrice = Col("new_price"), cMarket = Col("new_market_price"), cDelivery = Col("new_delivery_seconds");
        if (cPath < 0 || cPrice < 0 || cMarket < 0 || cDelivery < 0)
        {
            Debug.LogError("[BalanceSheet] The sheet needs path, new_price, new_market_price and new_delivery_seconds columns.");
            return;
        }

        var byId = new Dictionary<int, (string path, GameObject go, ItemData data)>();
        foreach (var e in ItemPrefabs()) byId[e.data.item.id] = e;

        int changed = 0, skipped = 0, missing = 0;
        var problems = new List<string>();
        try
        {
            AssetDatabase.StartAssetEditing();
            for (int i = 1; i < lines.Count; i++)
            {
                var r = lines[i];
                string Get(int c) => c >= 0 && c < r.Length ? r[c].Trim() : "";
                string np = Get(cPrice), nm = Get(cMarket), nd = Get(cDelivery);
                if (np == "" && nm == "" && nd == "") continue;
                if (Get(cKind).StartsWith("crate (made")) { skipped++; continue; }

                var data = AssetDatabase.LoadAssetAtPath<GameObject>(Get(cPath))?.GetComponent<ItemData>();
                if (data == null && int.TryParse(Get(cId), out int id) && byId.TryGetValue(id, out var found)) data = found.data;
                if (data == null || data.item == null) { missing++; problems.Add($"row {i + 1}: not found ({Get(cPath)})"); continue; }

                Undo.RecordObject(data, "Import Balance Sheet");
                bool any = false;
                if (np != "")
                {
                    if (int.TryParse(np, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ||
                        (float.TryParse(np, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv) && (v = Mathf.RoundToInt(fv)) >= 0))
                    { data.item.price = Mathf.Max(0, v); any = true; }
                    else problems.Add($"row {i + 1}: new_price '{np}'");
                }
                if (nm != "")
                {
                    if (float.TryParse(nm.TrimStart('$'), NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    { data.item.marketPrice = Mathf.Max(0f, v); any = true; }
                    else problems.Add($"row {i + 1}: new_market_price '{nm}'");
                }
                if (nd != "")
                {
                    if (float.TryParse(nd, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    { data.item.deliverySeconds = Mathf.Max(0f, v); any = true; }
                    else problems.Add($"row {i + 1}: new_delivery_seconds '{nd}'");
                }
                if (!any) continue;
                EditorUtility.SetDirty(data);
                PrefabUtility.RecordPrefabInstancePropertyModifications(data);
                changed++;
            }
        }
        finally
        {
            AssetDatabase.StopAssetEditing();
            AssetDatabase.SaveAssets();
        }
        foreach (var p in problems) Debug.LogWarning("[BalanceSheet] " + p);
        Debug.Log($"[BalanceSheet] Updated {changed} item(s); skipped {skipped} made crate row(s) (set their products); " +
                  $"{missing} not found. Now run Tools > Mall Sim > Items > Update Item Catalog so crates copy their products.");
    }

    // Every prefab with an ItemData.
    private static IEnumerable<(string path, GameObject go, ItemData data)> ItemPrefabs()
    {
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var data = go != null ? go.GetComponent<ItemData>() : null;
            if (data == null || data.item == null) continue;
            yield return (path, go, data);
        }
    }

    private static void ExportPersonalities()
    {
        var found = AssetDatabase.FindAssets("t:CustomerPersonality")
            .Select(g => AssetDatabase.LoadAssetAtPath<CustomerPersonality>(AssetDatabase.GUIDToAssetPath(g)))
            .Where(p => p != null);
        var sb = new StringBuilder("[\n");
        bool first = true;
        foreach (var p in found)
        {
            if (!first) sb.Append(",\n");
            first = false;
            string json = EditorJsonUtility.ToJson(p, true);
            sb.Append("{\"asset\": \"").Append(AssetDatabase.GetAssetPath(p).Replace("\\", "/")).Append("\", \"data\": ")
              .Append(json).Append('}');
        }
        sb.Append("\n]\n");
        File.WriteAllText(Path.Combine(Folder, "personalities.json"), sb.ToString(), new UTF8Encoding(false));
    }

    private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Csv(string s)
    {
        s ??= "";
        return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    // A CSV reader that handles quotes (Excel and Google Sheets both write it this way).
    private static List<string[]> ReadCsv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else cell.Append(c);
                continue;
            }
            switch (c)
            {
                case '"': quoted = true; break;
                case ',': row.Add(cell.ToString()); cell.Clear(); break;
                case '\r': break;
                case '\n':
                    row.Add(cell.ToString()); cell.Clear();
                    if (row.Count > 1 || row[0].Length > 0) rows.Add(row.ToArray());
                    row = new List<string>();
                    break;
                case '﻿': break; // byte-order mark
                default: cell.Append(c); break;
            }
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }
}
#endif
