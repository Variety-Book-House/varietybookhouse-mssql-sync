using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class PayloadBuilderTests
{
    private static ChangeEntry E(long logId, long pid, char src, char op) => new ChangeEntry { LogId = logId, ProductId = pid, Source = src, Op = op };

    private static ProductRow Row(long id, string? barcode = "100001", string? qty = "4") => new ProductRow
    {
        ProductId = id, Barcode = barcode, Qty = qty, Title = "  GOOD HOMES 150 ", Mrp = 150.50m,
        Author = " Ruskin Bond ", Publisher = "Rupa", Subject = "Fiction",
    };

    private static readonly Dictionary<string, long> NoMax = new Dictionary<string, long>();

    private static JObject Json(SyncItem item) => JObject.Parse(HttpSyncApi.SerializeBody(new[] { item }))["items"]![0]!.Value<JObject>()!;

    [Fact]
    public void Created_item_carries_all_fields()
    {
        var plan = PayloadBuilder.Build(new[] { E(1, 7, 'P', 'I'), E(2, 7, 'S', 'I') }, new[] { Row(7) }, NoMax);
        var item = Assert.Single(plan.Items).Item;
        Assert.Equal(SyncActions.Created, item.Action);
        var json = Json(item);
        Assert.Equal(new[] { "mssqlProductId", "action", "barcode", "barcodeShared", "title", "mrp", "stock", "author", "publisher", "subject" }.OrderBy(x => x),
            json.Properties().Select(p => p.Name).OrderBy(x => x));
        Assert.Equal(7, json.Value<long>("mssqlProductId"));
        Assert.Equal("GOOD HOMES 150", json.Value<string>("title"));
        Assert.Equal(150.50m, json.Value<decimal>("mrp"));
        Assert.Equal(JTokenType.Float, json["mrp"]!.Type); // a JSON number, not a string
        Assert.Equal(4, json.Value<int>("stock"));
        Assert.Equal("Ruskin Bond", json.Value<string>("author"));
        Assert.False(json.Value<bool>("barcodeShared"));
        Assert.Equal(new long[] { 1, 2 }, plan.Items[0].Entries.Select(e => e.LogId));
    }

    [Fact]
    public void Updated_item_carries_only_stock()
    {
        var plan = PayloadBuilder.Build(new[] { E(1, 7, 'S', 'U'), E(2, 7, 'P', 'U') }, new[] { Row(7) }, NoMax);
        var item = Assert.Single(plan.Items).Item;
        Assert.Equal(SyncActions.Updated, item.Action);
        var json = Json(item);
        Assert.Equal(new[] { "action", "barcode", "barcodeShared", "mssqlProductId", "stock" }, json.Properties().Select(p => p.Name).OrderBy(x => x));
    }

    [Fact]
    public void Stock_insert_alone_is_an_update()
    {
        var plan = PayloadBuilder.Build(new[] { E(1, 7, 'S', 'I') }, new[] { Row(7) }, NoMax);
        Assert.Equal(SyncActions.Updated, plan.Items[0].Item.Action);
    }

    [Theory]
    [InlineData("NA")]
    [InlineData("na")]
    [InlineData("N/A")]
    [InlineData("   ")]
    [InlineData("")]
    public void Junk_text_is_omitted(string junk)
    {
        var r = Row(7);
        r.Author = junk; r.Publisher = junk; r.Subject = junk; r.Title = junk;
        var item = PayloadBuilder.Build(new[] { E(1, 7, 'P', 'I') }, new[] { r }, NoMax).Items[0].Item;
        var json = Json(item);
        Assert.Null(json["author"]);
        Assert.Null(json["publisher"]);
        Assert.Null(json["subject"]);
        Assert.Null(json["title"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData(" 0 ")]
    public void Empty_or_zero_barcode_is_not_sent(string? barcode)
    {
        var plan = PayloadBuilder.Build(new[] { E(1, 7, 'P', 'I'), E(2, 7, 'S', 'U') }, new[] { Row(7, barcode) }, NoMax);
        Assert.Empty(plan.Items);
        Assert.Equal(1, plan.NoBarcodeProducts);
        Assert.Equal(new long[] { 1, 2 }, plan.NoBarcodeLogIds);
    }

    [Fact]
    public void Barcode_is_trimmed()
    {
        var item = PayloadBuilder.Build(new[] { E(1, 7, 'S', 'U') }, new[] { Row(7, "  ABC12 ") }, NoMax).Items[0].Item;
        Assert.Equal("ABC12", item.Barcode);
    }

    [Fact]
    public void Deleted_product_sends_nothing()
    {
        var plan = PayloadBuilder.Build(new[] { E(1, 9, 'P', 'D'), E(2, 9, 'S', 'D') }, new ProductRow[0], NoMax);
        Assert.Empty(plan.Items);
        Assert.Equal(1, plan.DeletedProducts);
        Assert.Equal(new long[] { 1, 2 }, plan.DeletedProductLogIds);
    }

    [Fact]
    public void Newer_duplicate_barcode_marks_older_product_shared()
    {
        var max = new Dictionary<string, long> { ["DUP1"] = 20 };
        var plan = PayloadBuilder.Build(new[] { E(1, 10, 'S', 'U'), E(2, 20, 'S', 'U') }, new[] { Row(10, "DUP1"), Row(20, "DUP1") }, max);
        Assert.True(plan.Items.Single(i => i.Item.MssqlProductId == 10).Item.BarcodeShared);
        Assert.False(plan.Items.Single(i => i.Item.MssqlProductId == 20).Item.BarcodeShared);
    }

    [Theory]
    [InlineData("12", 12)]
    [InlineData(" 7 ", 7)]
    [InlineData("3.9", 3)]
    [InlineData("-5", 0)]
    [InlineData("-0.5", 0)]
    [InlineData("0", 0)]
    [InlineData("99999999999", int.MaxValue)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    [InlineData("1,000", null)]
    [InlineData(null, null)]
    public void Stock_is_floored_clamped_or_omitted(string? qty, int? expected)
    {
        Assert.Equal(expected, PayloadBuilder.ParseStock(qty));
        var item = PayloadBuilder.Build(new[] { E(1, 7, 'S', 'U') }, new[] { Row(7, qty: qty) }, NoMax).Items[0].Item;
        Assert.Equal(expected, item.Stock);
        if (expected == null) Assert.Null(Json(item)["stock"]);
    }

    [Fact]
    public void Items_are_ordered_by_oldest_log_row()
    {
        var plan = PayloadBuilder.Build(new[] { E(5, 2, 'S', 'U'), E(1, 3, 'S', 'U'), E(9, 2, 'S', 'U') }, new[] { Row(2, "A"), Row(3, "B") }, NoMax);
        Assert.Equal(new long[] { 3, 2 }, plan.Items.Select(i => i.Item.MssqlProductId));
        Assert.Equal(new long[] { 5, 9 }, plan.Items[1].Entries.Select(e => e.LogId));
    }

    [Theory]
    [InlineData(250, 100, new[] { 100, 100, 50 })]
    [InlineData(400, 200, new[] { 200, 200 })]
    [InlineData(1, 100, new[] { 1 })]
    [InlineData(0, 100, new int[0])]
    public void Chunking(int count, int size, int[] expected)
    {
        var items = Enumerable.Range(0, count).ToList();
        var chunks = PayloadBuilder.Chunk(items, size).ToList();
        Assert.Equal(expected, chunks.Select(c => c.Count));
        Assert.Equal(items, chunks.SelectMany(c => c));
    }

    [Fact]
    public void Chunk_size_over_200_is_rejected()
    {
        Assert.Throws<System.ArgumentOutOfRangeException>(() => PayloadBuilder.Chunk(new[] { 1 }, 201).ToList());
    }
}
