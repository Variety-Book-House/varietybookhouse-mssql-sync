using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

public class HttpSyncApiTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond { get; set; } = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public TimeSpan Delay { get; set; }
        public HttpRequestMessage? Last;
        public string? LastBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync();
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
            return await Respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly SyncItem[] OneItem = { new SyncItem { MssqlProductId = 42, Action = "updated", Barcode = "100042", Stock = 3 } };

    [Fact]
    public async Task Posts_bearer_json_to_route_and_parses_results()
    {
        var h = new Handler { Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, "{\"dryRun\":false,\"summary\":{},\"results\":[{\"mssqlProductId\":42,\"status\":\"updated\",\"productId\":\"uuid-1\"}]}")) };
        using var api = new HttpSyncApi("https://example.test/", "the-key", TimeSpan.FromSeconds(10), h);

        var r = await api.PostAsync(OneItem, dryRun: false, CancellationToken.None);

        Assert.Equal(ApiOutcome.Ok, r.Outcome);
        Assert.Equal("updated", r.Results[0].Status);
        Assert.Equal(42, r.Results[0].MssqlProductId);
        Assert.Equal("uuid-1", r.Results[0].ProductId);
        Assert.Equal(HttpMethod.Post, h.Last!.Method);
        Assert.Equal("https://example.test/api/sync/products", h.Last.RequestUri!.ToString());
        Assert.Equal("Bearer", h.Last.Headers.Authorization!.Scheme);
        Assert.Equal("the-key", h.Last.Headers.Authorization.Parameter);
        Assert.Equal("application/json", h.Last.Content!.Headers.ContentType!.MediaType);
        var body = JObject.Parse(h.LastBody!);
        Assert.Equal(42, body["items"]![0]!.Value<long>("mssqlProductId"));
        Assert.Null(body["items"]![0]!["title"]);
    }

    [Fact]
    public async Task Dry_run_adds_query_string()
    {
        var h = new Handler { Respond = _ => Task.FromResult(Json(HttpStatusCode.OK, "{\"results\":[{\"mssqlProductId\":42,\"status\":\"skipped_unmatched\"}]}")) };
        using var api = new HttpSyncApi("https://example.test", "k", TimeSpan.FromSeconds(10), h);
        await api.PostAsync(OneItem, dryRun: true, CancellationToken.None);
        Assert.Equal("https://example.test/api/sync/products?dryRun=1", h.Last!.RequestUri!.ToString());
    }

    [Theory]
    [InlineData(401, ApiOutcome.ConfigError)]
    [InlineData(403, ApiOutcome.ConfigError)]
    [InlineData(404, ApiOutcome.ConfigError)]
    [InlineData(503, ApiOutcome.ConfigError)]
    [InlineData(400, ApiOutcome.BadRequest)]
    [InlineData(413, ApiOutcome.BadRequest)]
    [InlineData(500, ApiOutcome.Transient)]
    [InlineData(502, ApiOutcome.Transient)]
    [InlineData(408, ApiOutcome.Transient)]
    [InlineData(429, ApiOutcome.Transient)]
    public async Task Status_codes_map_to_outcomes(int code, ApiOutcome expected)
    {
        var h = new Handler { Respond = _ => Task.FromResult(Json((HttpStatusCode)code, "{\"error\":\"nope\"}")) };
        using var api = new HttpSyncApi("https://example.test", "k", TimeSpan.FromSeconds(10), h);
        var r = await api.PostAsync(OneItem, false, CancellationToken.None);
        Assert.Equal(expected, r.Outcome);
        Assert.Equal(code, r.HttpStatus);
        Assert.Equal("nope", r.Error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"summary\":{}}")]
    [InlineData("{\"results\":[]}")]
    public void Unusable_200_bodies_are_transient(string body)
    {
        Assert.Equal(ApiOutcome.Transient, HttpSyncApi.Interpret(200, body, 1).Outcome);
    }

    [Fact]
    public void Null_id_in_results_is_kept_as_null()
    {
        var r = HttpSyncApi.Interpret(200, "{\"results\":[{\"mssqlProductId\":null,\"status\":\"invalid\",\"reason\":\"x\"}]}", 1);
        Assert.Null(r.Results[0].MssqlProductId);
        Assert.Equal("x", r.Results[0].Reason);
    }

    [Fact]
    public async Task Network_error_is_transient()
    {
        var h = new Handler { Respond = _ => throw new HttpRequestException("connection refused") };
        using var api = new HttpSyncApi("https://example.test", "k", TimeSpan.FromSeconds(10), h);
        var r = await api.PostAsync(OneItem, false, CancellationToken.None);
        Assert.Equal(ApiOutcome.Transient, r.Outcome);
        Assert.Contains("connection refused", r.Error);
    }

    [Fact]
    public async Task Timeout_is_transient_but_caller_cancellation_throws()
    {
        var h = new Handler { Delay = TimeSpan.FromSeconds(5) };
        using var api = new HttpSyncApi("https://example.test", "k", TimeSpan.FromMilliseconds(100), h);
        var r = await api.PostAsync(OneItem, false, CancellationToken.None);
        Assert.Equal(ApiOutcome.Transient, r.Outcome);
        Assert.Contains("timed out", r.Error);

        using var api2 = new HttpSyncApi("https://example.test", "k", TimeSpan.FromSeconds(30), h);
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api2.PostAsync(OneItem, false, cts.Token));
    }

    [Fact]
    public async Task Error_text_never_contains_more_than_the_error_field()
    {
        var h = new Handler { Respond = _ => Task.FromResult(Json(HttpStatusCode.InternalServerError, "<html>stack trace with secrets</html>")) };
        using var api = new HttpSyncApi("https://example.test", "k", TimeSpan.FromSeconds(10), h);
        var r = await api.PostAsync(OneItem, false, CancellationToken.None);
        Assert.Equal("non-JSON body", r.Error);
    }
}
