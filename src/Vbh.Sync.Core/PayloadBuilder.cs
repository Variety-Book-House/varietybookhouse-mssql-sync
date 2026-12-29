using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Vbh.Sync.Core;

/// <summary>
/// Pure mapping from drained log rows + current MSSQL rows to API items.
/// Rules (owner decisions, plan §4b):
/// - one item per Product_ID; deleted products send nothing;
/// - empty / "0" barcode: not sent;
/// - "created" if any entry is (P, I), else "updated";
/// - barcodeShared when another Product_Info row with the same barcode has a higher Product_ID;
/// - "updated" items carry only stock (the website never changes anything else on existing products).
/// </summary>
public static class PayloadBuilder
{
    public const int MaxChunkSize = 200;

    public static PayloadPlan Build(
        IEnumerable<ChangeEntry> entries,
        IEnumerable<ProductRow> rows,
        IReadOnlyDictionary<string, long> maxProductIdByBarcode)
    {
        var plan = new PayloadPlan();
        var byId = new Dictionary<long, ProductRow>();
        foreach (var r in rows)
        {
            if (!byId.ContainsKey(r.ProductId)) byId[r.ProductId] = r; // heaps: first row wins on duplicates
        }

        var groups = entries
            .GroupBy(e => e.ProductId)
            .Select(g => g.OrderBy(e => e.LogId).ToList())
            .OrderBy(g => g[0].LogId);

        foreach (var group in groups)
        {
            var productId = group[0].ProductId;
            if (!byId.TryGetValue(productId, out var row))
            {
                plan.DeletedProducts++;
                plan.DeletedProductLogIds.AddRange(group.Select(e => e.LogId));
                continue;
            }

            var barcode = NormalizeBarcode(row.Barcode);
            if (barcode == null)
            {
                plan.NoBarcodeProducts++;
                plan.NoBarcodeLogIds.AddRange(group.Select(e => e.LogId));
                continue;
            }

            var created = group.Any(e => e.Source == ChangeEntry.SourceProduct && e.Op == 'I');
            var shared = maxProductIdByBarcode.TryGetValue(barcode, out var maxId) && maxId > productId;

            var item = new SyncItem
            {
                MssqlProductId = productId,
                Action = created ? SyncActions.Created : SyncActions.Updated,
                Barcode = barcode,
                BarcodeShared = shared,
                Stock = ParseStock(row.Qty),
            };
            if (created)
            {
                item.Title = CleanText(row.Title);
                item.Mrp = row.Mrp;
                item.Author = CleanText(row.Author);
                item.Publisher = CleanText(row.Publisher);
                item.Subject = CleanText(row.Subject);
            }
            plan.Items.Add(new PlannedItem(item, group));
        }
        return plan;
    }

    /// <summary>Trimmed; null for null, blank, "NA" and "N/A" (case-insensitive).</summary>
    public static string? CleanText(string? value)
    {
        if (value == null) return null;
        var t = value.Trim();
        if (t.Length == 0) return null;
        if (string.Equals(t, "NA", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "N/A", StringComparison.OrdinalIgnoreCase)) return null;
        return t;
    }

    /// <summary>Trimmed barcode, or null when empty, whitespace or "0".</summary>
    public static string? NormalizeBarcode(string? value)
    {
        if (value == null) return null;
        var t = value.Trim();
        return t.Length == 0 || t == "0" ? null : t;
    }

    /// <summary>Floor of the numeric Qty, clamped to 0..int.MaxValue; null when not numeric.</summary>
    public static int? ParseStock(string? qty)
    {
        if (qty == null) return null;
        const NumberStyles styles = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite
            | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(qty, styles, CultureInfo.InvariantCulture, out var d)) return null;
        var floored = decimal.Floor(d);
        if (floored <= 0) return 0;
        if (floored >= int.MaxValue) return int.MaxValue;
        return (int)floored;
    }

    public static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> items, int size)
    {
        if (size < 1 || size > MaxChunkSize) throw new ArgumentOutOfRangeException(nameof(size), "chunk size must be 1.." + MaxChunkSize);
        for (var i = 0; i < items.Count; i += size)
        {
            var n = Math.Min(size, items.Count - i);
            var chunk = new List<T>(n);
            for (var j = 0; j < n; j++) chunk.Add(items[i + j]);
            yield return chunk;
        }
    }
}
