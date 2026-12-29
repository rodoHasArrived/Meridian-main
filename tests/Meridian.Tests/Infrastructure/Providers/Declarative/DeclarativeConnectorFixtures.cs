using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Declarative;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>Deterministic synthetic definitions, responses and transport for declarative connector tests.</summary>
internal static class DeclarativeConnectorFixtures
{
    /// <summary>A previously unknown REST/JSON daily-bar provider ("acme-prices").</summary>
    public const string AcmeDefinition = """
        {
          "schemaVersion": 1,
          "connectorId": "acme-prices",
          "displayName": "Acme Prices",
          "connectorVersion": "1.0.0",
          "transport": "rest",
          "baseUrl": "https://api.acme.example",
          "authentication": { "type": "bearer", "secretReference": "acme-api-key" },
          "rateLimit": { "requests": 1000, "windowSeconds": 60, "maxConcurrentRequests": 4 },
          "historicalBars": {
            "method": "GET",
            "path": "/v1/prices/{{symbol}}",
            "query": { "start": "{{startDate}}", "end": "{{endDate}}", "interval": "1d" },
            "rowsPath": "$.data",
            "fields": {
              "date": "$.date", "open": "$.o", "high": "$.h", "low": "$.l", "close": "$.c", "volume": "$.v",
              "symbol": "$.ticker", "currency": "$.ccy"
            },
            "pagination": { "type": "cursor", "cursorPath": "$.next", "cursorParameter": "cursor", "maxPages": 5 },
            "semantics": { "priceBasis": "raw", "interval": "daily", "timestampMeaning": "sessionDate", "currency": "USD", "markets": ["US"] }
          }
        }
        """;

    public static string Row(string date, object open, object high, object low, object close, object volume, string ticker = "AAPL", string ccy = "USD")
        => $$"""{"date":"{{date}}","o":{{Json(open)}},"h":{{Json(high)}},"l":{{Json(low)}},"c":{{Json(close)}},"v":{{Json(volume)}},"ticker":"{{ticker}}","ccy":"{{ccy}}"}""";

    public static string Page(string? next, params string[] rows)
        => $$"""{"data":[{{string.Join(",", rows)}}],"next":{{(next is null ? "null" : $"\"{next}\"")}}}""";

    public static string GoodPage => Page(null,
        Row("2026-01-05", 100.0m, 102.5m, 99.5m, 101.25m, 1_000_000),
        Row("2026-01-06", 101.25m, 103m, 100m, 102m, 1_200_000));

    private static string Json(object value) => value switch
    {
        null => "null",
        string s => $"\"{s}\"",
        decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString()!
    };

    public static string ShippedDefinitionPath(string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "config", "connectors", file);
            if (File.Exists(path))
                return path;
        }

        throw new FileNotFoundException($"The definition {file} must ship under config/connectors.");
    }

    public static DeclarativeConnectorInstanceConfig Instance(string id, string? secretReference = null, int priority = 60, bool enabled = true,
        string definitionPath = "acme.json", string environment = "production", string? baseUrlOverride = null)
        => new(id, definitionPath, enabled, priority, secretReference, environment, BaseUrlOverride: baseUrlOverride);

    public static Func<string, string> Definitions(params (string Path, string Json)[] files)
    {
        var map = files.ToDictionary(f => Path.GetFullPath(f.Path), f => f.Json, StringComparer.Ordinal);
        return path => map.TryGetValue(path, out var json) ? json : throw new FileNotFoundException("missing", path);
    }

    public static DeclarativeConnectorRuntime Runtime(StubHandler handler, params (string Reference, string Value)[] secrets)
        => new(new DictionarySecretResolver(secrets.ToDictionary(s => s.Reference, s => s.Value)), _ => handler, enableResilience: false);
}

internal sealed class DictionarySecretResolver(IReadOnlyDictionary<string, string> secrets) : IDeclarativeConnectorSecretResolver
{
    public string? Resolve(string secretReference) => secrets.TryGetValue(secretReference, out var value) ? value : null;
    public string Describe(string secretReference) => $"TEST_SECRET[{secretReference}]";
}

/// <summary>In-memory transport that records requests and never touches the network.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
    private int _inFlight;
    private int _maxInFlight;

    public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((r, _) => Task.FromResult(respond(r))) { }

    public static StubHandler Json(string body) => new(_ => Ok(body));

    public ConcurrentQueue<(Uri Uri, string? Authorization)> Requests { get; } = new();

    public int MaxInFlight => Volatile.Read(ref _maxInFlight);

    public static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.RequestUri!, request.Headers.Authorization?.ToString()));
        var now = Interlocked.Increment(ref _inFlight);
        int seen;
        while (now > (seen = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
        {
        }

        try
        {
            var response = await _respond(request, cancellationToken).ConfigureAwait(false);
            response.RequestMessage ??= request;
            return response;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
