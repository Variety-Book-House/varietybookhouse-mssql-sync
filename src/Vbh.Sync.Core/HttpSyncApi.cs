using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Vbh.Sync.Core;

/// <summary>Client for POST {baseUrl}/api/sync/products. See docs/CONTRACT.md.</summary>
public sealed class HttpSyncApi : ISyncApi, IDisposable
{
    public const string RoutePath = "/api/sync/products";
    private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
    {
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.None,
    };

    private readonly HttpClient _http;
    private readonly string _url;

    public HttpSyncApi(string baseUrl, string apiKey, TimeSpan timeout, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("baseUrl is required", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("apiKey is required", nameof(apiKey));
        _url = baseUrl.TrimEnd('/') + RoutePath;
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = timeout;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("VbhProductSync/1.0");
    }

    public static string SerializeBody(IReadOnlyList<SyncItem> items) =>
        JsonConvert.SerializeObject(new { items }, JsonSettings);

    public async Task<SyncApiResponse> PostAsync(IReadOnlyList<SyncItem> items, bool dryRun, CancellationToken ct)
    {
        var url = dryRun ? _url + "?dryRun=1" : _url;
        HttpResponseMessage response;
        string body;
        try
        {
            using (var content = new StringContent(SerializeBody(items), Encoding.UTF8, "application/json"))
            {
                response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
            }
            using (response)
            {
                body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return Interpret((int)response.StatusCode, body, items.Count);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "request timed out after " + _http.Timeout.TotalSeconds + " s" };
        }
        catch (HttpRequestException ex)
        {
            var inner = ex.InnerException != null ? " (" + ex.InnerException.Message + ")" : "";
            return new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "network error: " + ex.Message + inner };
        }
        catch (WebException ex)
        {
            return new SyncApiResponse { Outcome = ApiOutcome.Transient, Error = "network error: " + ex.Status };
        }
    }

    /// <summary>Maps an HTTP answer to an outcome. Public for tests.</summary>
    public static SyncApiResponse Interpret(int status, string body, int itemCount)
    {
        if (status == 200)
        {
            try
            {
                var json = JObject.Parse(body);
                if (!(json["results"] is JArray arr)) return Transient(status, "200 response without a results array");
                var results = new List<SyncResultDto>(arr.Count);
                foreach (var t in arr)
                {
                    if (!(t is JObject o)) { results.Add(new SyncResultDto()); continue; }
                    var idTok = o["mssqlProductId"];
                    results.Add(new SyncResultDto
                    {
                        MssqlProductId = idTok != null && idTok.Type == JTokenType.Integer ? idTok.Value<long>() : (long?)null,
                        Status = o.Value<string>("status") ?? "",
                        ProductId = o["productId"]?.Type == JTokenType.String ? o.Value<string>("productId") : null,
                        Reason = o["reason"]?.Type == JTokenType.String ? o.Value<string>("reason") : null,
                    });
                }
                if (results.Count != itemCount) return Transient(status, "expected " + itemCount + " results, got " + results.Count);
                return new SyncApiResponse { Outcome = ApiOutcome.Ok, HttpStatus = status, Results = results };
            }
            catch (JsonException)
            {
                return Transient(status, "unreadable 200 response");
            }
        }

        var error = ErrorText(body);
        switch (status)
        {
            case 401:
            case 403:
            case 404:
            case 405:
            case 503:
                return new SyncApiResponse { Outcome = ApiOutcome.ConfigError, HttpStatus = status, Error = error };
            case 400:
            case 413:
            case 422:
                return new SyncApiResponse { Outcome = ApiOutcome.BadRequest, HttpStatus = status, Error = error };
            default:
                return Transient(status, error);
        }
    }

    private static SyncApiResponse Transient(int status, string error) =>
        new SyncApiResponse { Outcome = ApiOutcome.Transient, HttpStatus = status, Error = error };

    /// <summary>The website's short {"error": "..."} text, never echoed request data.</summary>
    private static string ErrorText(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "empty body";
        try
        {
            var err = JObject.Parse(body).Value<string>("error");
            if (!string.IsNullOrEmpty(err)) return err!.Length > 200 ? err.Substring(0, 200) : err;
        }
        catch (JsonException)
        {
        }
        return "non-JSON body";
    }

    public void Dispose() => _http.Dispose();
}
