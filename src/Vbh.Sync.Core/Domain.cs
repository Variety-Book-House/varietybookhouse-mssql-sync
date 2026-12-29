using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Vbh.Sync.Core;

/// <summary>One row of dbo.VBH_Change_Log.</summary>
public sealed class ChangeEntry
{
    public const char SourceProduct = 'P'; // Product_Info
    public const char SourceStock = 'S';   // Admin_Stock

    public long LogId { get; set; }
    public long ProductId { get; set; }
    public char Source { get; set; }
    public char Op { get; set; }
    public DateTime ChangedAt { get; set; }
    public int Attempts { get; set; }
}

/// <summary>The current state of one product, read from Product_Info + masters + Admin_Stock.</summary>
public sealed class ProductRow
{
    public long ProductId { get; set; }
    public string? Title { get; set; }
    public decimal? Mrp { get; set; }
    public string? Barcode { get; set; }
    public string? Publisher { get; set; }
    public string? Subject { get; set; }
    public string? Author { get; set; }
    /// <summary>Admin_Stock.Qty, a varchar in MSSQL. Null when there is no stock row.</summary>
    public string? Qty { get; set; }
}

public static class SyncActions
{
    public const string Created = "created";
    public const string Updated = "updated";
}

/// <summary>One item of the POST /api/sync/products body. Null members are not serialised.</summary>
public sealed class SyncItem
{
    [JsonProperty("mssqlProductId")] public long MssqlProductId { get; set; }
    [JsonProperty("action")] public string Action { get; set; } = SyncActions.Updated;
    [JsonProperty("barcode")] public string Barcode { get; set; } = "";
    [JsonProperty("barcodeShared")] public bool BarcodeShared { get; set; }
    [JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)] public string? Title { get; set; }
    [JsonProperty("mrp", NullValueHandling = NullValueHandling.Ignore)] public decimal? Mrp { get; set; }
    [JsonProperty("stock", NullValueHandling = NullValueHandling.Ignore)] public int? Stock { get; set; }
    [JsonProperty("author", NullValueHandling = NullValueHandling.Ignore)] public string? Author { get; set; }
    [JsonProperty("publisher", NullValueHandling = NullValueHandling.Ignore)] public string? Publisher { get; set; }
    [JsonProperty("subject", NullValueHandling = NullValueHandling.Ignore)] public string? Subject { get; set; }
}

/// <summary>An item to send, together with the log rows it settles.</summary>
public sealed class PlannedItem
{
    public PlannedItem(SyncItem item, IReadOnlyList<ChangeEntry> entries)
    {
        Item = item;
        Entries = entries;
    }

    public SyncItem Item { get; }
    public IReadOnlyList<ChangeEntry> Entries { get; }
}

/// <summary>Result of <see cref="PayloadBuilder.Build"/>.</summary>
public sealed class PayloadPlan
{
    public List<PlannedItem> Items { get; } = new List<PlannedItem>();
    /// <summary>Log rows of products that no longer exist in Product_Info (deletes are ignored).</summary>
    public List<long> DeletedProductLogIds { get; } = new List<long>();
    /// <summary>Log rows of products whose barcode is empty or "0" (cannot be matched).</summary>
    public List<long> NoBarcodeLogIds { get; } = new List<long>();
    public int DeletedProducts { get; set; }
    public int NoBarcodeProducts { get; set; }
}

/// <summary>Website per-item statuses (see docs/CONTRACT.md).</summary>
public static class SyncStatuses
{
    public const string Updated = "updated";
    public const string Inserted = "inserted";
    public const string SkippedUnmatched = "skipped_unmatched";
    public const string SkippedAmbiguous = "skipped_ambiguous";
    public const string SkippedInsertDisabled = "skipped_insert_disabled";
    public const string SkippedNoChange = "skipped_no_change";
    public const string Invalid = "invalid";
    public const string Error = "error";

    /// <summary>True for statuses after which the log rows can be deleted.</summary>
    public static bool IsProcessed(string? status) =>
        status == Updated || status == Inserted
        || (status != null && status.StartsWith("skipped_", StringComparison.Ordinal));
}
