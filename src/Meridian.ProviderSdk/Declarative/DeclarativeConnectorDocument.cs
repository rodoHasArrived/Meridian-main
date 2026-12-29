using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>Host policy applied while validating a definition for one provider instance.</summary>
/// <param name="AllowPrivateNetwork">
/// Operator-owned permission (never part of a shareable definition) to reach loopback, private
/// or link-local addresses, for example a local test server. Plain HTTP is accepted only for a
/// loopback host under this permission.
/// </param>
public sealed record DeclarativeConnectorValidationOptions(bool AllowPrivateNetwork = false);

/// <summary>Authentication presentation.</summary>
public enum DeclarativeAuthenticationType
{
    /// <summary>No credential is sent.</summary>
    None,
    /// <summary><c>Authorization: Bearer &lt;secret&gt;</c>.</summary>
    Bearer,
    /// <summary>A named request header.</summary>
    Header,
    /// <summary>A named query parameter. Redacted from logs and provenance.</summary>
    Query
}

/// <summary>Which instances share one request budget.</summary>
public enum DeclarativeRateLimitScope
{
    /// <summary>Instances presenting the same secret share a budget.</summary>
    Credential,
    /// <summary>All instances of the provider share a budget.</summary>
    Connector,
    /// <summary>Each instance has its own budget.</summary>
    Instance
}

/// <summary>How a row's date field is interpreted.</summary>
public enum DeclarativeTimestampMeaning
{
    /// <summary>The value is the exchange session date.</summary>
    SessionDate,
    /// <summary>The value is a Unix-seconds instant, converted in the exchange time zone.</summary>
    UnixSeconds
}

/// <summary>Wire format of historical-bar response pages.</summary>
public enum DeclarativeResponseFormat
{
    /// <summary>A JSON document; rows are found with <c>rowsPath</c>.</summary>
    Json,
    /// <summary>A delimited table with a header row; fields name header columns.</summary>
    Csv
}

/// <summary>A validated definition with defaults applied and typed values. Immutable.</summary>
public sealed record DeclarativeConnectorSpec
{
    /// <summary>Provider-type identifier.</summary>
    public required string ConnectorId { get; init; }
    /// <summary>Display name.</summary>
    public required string DisplayName { get; init; }
    /// <summary>Author version.</summary>
    public required string ConnectorVersion { get; init; }
    /// <summary>Content revision (<c>sha256:</c> of the exported definition).</summary>
    public required string Revision { get; init; }
    /// <summary>Base address.</summary>
    public required Uri BaseUri { get; init; }
    /// <summary>Authentication type.</summary>
    public required DeclarativeAuthenticationType AuthenticationType { get; init; }
    /// <summary>Default secret reference.</summary>
    public string? SecretReference { get; init; }
    /// <summary>Header or query name for the secret.</summary>
    public string? AuthenticationName { get; init; }
    /// <summary>Requests per window.</summary>
    public required int RateLimitRequests { get; init; }
    /// <summary>Window length.</summary>
    public required TimeSpan RateLimitWindow { get; init; }
    /// <summary>Budget sharing scope.</summary>
    public required DeclarativeRateLimitScope RateLimitScope { get; init; }
    /// <summary>Concurrent requests across instances.</summary>
    public required int MaxConcurrentRequests { get; init; }
    /// <summary>Per-request timeout.</summary>
    public required TimeSpan Timeout { get; init; }
    /// <summary>Response size bound.</summary>
    public required int MaxResponseBytes { get; init; }
    /// <summary>Symbol case rule: upper, lower or preserve.</summary>
    public required string SymbolCase { get; init; }
    /// <summary>Daily historical-bar capability, when the definition declares one.</summary>
    public DeclarativeHistoricalBarsSpec? HistoricalBars { get; init; }
    /// <summary>Reference exchange-rate fixing capability, when the definition declares one.</summary>
    public DeclarativeFxFixingsSpec? FxFixings { get; init; }
    /// <summary>Interest-rate fixing capability, when the definition declares one.</summary>
    public DeclarativeRateFixingsSpec? RateFixings { get; init; }
    /// <summary>Declared basis of historical bars; unknown when the definition declares no bars.</summary>
    public HistoricalPriceBasis PriceBasis => HistoricalBars?.PriceBasis ?? HistoricalPriceBasis.Unknown;
    /// <summary>Declared currency of historical bars, or the base currency of a definition that only publishes fixings.</summary>
    public string Currency => HistoricalBars?.Currency ?? FxFixings?.BaseCurrency ?? string.Empty;
    /// <summary>Markets the historical bars cover.</summary>
    public IReadOnlyList<string> Markets => HistoricalBars?.Markets ?? [];
    /// <summary>Read capabilities the definition declares, by their property names.</summary>
    public IReadOnlyList<string> Capabilities =>
    [
        .. HistoricalBars is null ? Array.Empty<string>() : ["historicalBars"],
        .. CorporateActions is null ? Array.Empty<string>() : ["corporateActions"],
        .. FxFixings is null ? Array.Empty<string>() : ["fxFixings"],
        .. RateFixings is null ? Array.Empty<string>() : ["rateFixings"]
    ];
    /// <summary>
    /// Upstream source this provider redistributes; the connector ID unless the definition declares
    /// one. Sources with the same lineage are one source when independent confirmations are counted.
    /// </summary>
    public required string UpstreamLineage { get; init; }
    /// <summary>Corporate-action capability, when the definition declares one.</summary>
    public DeclarativeCorporateActionsSpec? CorporateActions { get; init; }
}

/// <summary>Validated daily historical-bar capability with typed values.</summary>
public sealed record DeclarativeHistoricalBarsSpec
{
    /// <summary>Path template.</summary>
    public required string PathTemplate { get; init; }
    /// <summary>Query template in declaration order.</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> QueryTemplate { get; init; }
    /// <summary>Request date format.</summary>
    public required string RequestDateFormat { get; init; }
    /// <summary>Wire format of response pages.</summary>
    public DeclarativeResponseFormat ResponseFormat { get; init; } = DeclarativeResponseFormat.Json;
    /// <summary>
    /// CSV only: the header column read for each bar field, keyed by the field name
    /// (<c>date</c>, <c>open</c>, <c>high</c>, <c>low</c>, <c>close</c>, <c>volume</c>, and
    /// <c>symbol</c>/<c>currency</c> when mapped). Field paths then read <c>$.&lt;field&gt;</c>
    /// from the converted row.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> CsvColumns { get; init; } = [];
    /// <summary>CSV only: field delimiter.</summary>
    public char CsvDelimiter { get; init; } = ',';
    /// <summary>Rows path.</summary>
    public required DeclarativeJsonPath RowsPath { get; init; }
    /// <summary>Date field.</summary>
    public required DeclarativeJsonPath DateField { get; init; }
    /// <summary>Open field.</summary>
    public required DeclarativeJsonPath OpenField { get; init; }
    /// <summary>High field.</summary>
    public required DeclarativeJsonPath HighField { get; init; }
    /// <summary>Low field.</summary>
    public required DeclarativeJsonPath LowField { get; init; }
    /// <summary>Close field.</summary>
    public required DeclarativeJsonPath CloseField { get; init; }
    /// <summary>Volume field.</summary>
    public required DeclarativeJsonPath VolumeField { get; init; }
    /// <summary>Optional instrument field.</summary>
    public DeclarativeJsonPath? SymbolField { get; init; }
    /// <summary>Optional currency field.</summary>
    public DeclarativeJsonPath? CurrencyField { get; init; }
    /// <summary>Optional cursor path.</summary>
    public DeclarativeJsonPath? CursorPath { get; init; }
    /// <summary>Cursor query parameter.</summary>
    public string? CursorParameter { get; init; }
    /// <summary>Maximum pages per request.</summary>
    public required int MaxPages { get; init; }
    /// <summary>Declared price basis (never unknown).</summary>
    public required HistoricalPriceBasis PriceBasis { get; init; }
    /// <summary>Date interpretation.</summary>
    public required DeclarativeTimestampMeaning TimestampMeaning { get; init; }
    /// <summary>Session-date format.</summary>
    public required string DateFormat { get; init; }
    /// <summary>Exchange time zone for instants.</summary>
    public TimeZoneInfo? ExchangeTimeZone { get; init; }
    /// <summary>ISO 4217 currency.</summary>
    public required string Currency { get; init; }
    /// <summary>Markets covered.</summary>
    public required IReadOnlyList<string> Markets { get; init; }
}

/// <summary>Outcome of parsing and validating a definition document.</summary>
/// <param name="Definition">The parsed definition, when the document was well-formed JSON of the right shape.</param>
/// <param name="Spec">The validated spec; null whenever <paramref name="Diagnostics"/> is non-empty.</param>
/// <param name="Diagnostics">Every problem found. Any diagnostic blocks admission.</param>
public sealed record DeclarativeConnectorParseResult(
    DeclarativeConnectorDefinition? Definition,
    DeclarativeConnectorSpec? Spec,
    IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics)
{
    /// <summary>True when the definition can be activated.</summary>
    public bool IsValid => Spec is not null && Diagnostics.Count == 0;
}

/// <summary>
/// Parses, validates, fingerprints and exports declarative connector definitions.
/// </summary>
public static partial class DeclarativeConnectorDocument
{
    /// <summary>The only supported schema version.</summary>
    public const int SupportedSchemaVersion = 1;

    private static readonly string[] KnownPlaceholders = ["symbol", "startDate", "endDate"];

    /// <summary>
    /// Identifiers a definition or instance may not claim: built-in provider families, their
    /// accepted aliases, the compiled reference-rate publishers and Meridian's aggregate providers.
    /// </summary>
    public static IReadOnlySet<string> ReservedIds { get; } = ProviderIdentity.CanonicalFamilyIds
        .Concat(ProviderIdentity.Aliases.Keys.Select(static k => k.ToLowerInvariant()))
        .Concat(ProviderIdentity.Aliases.Values)
        .Concat(["composite", "ib-sim", "ib-flex", "stocksharp", "quickbooks", "declarative", "ecb", "nyfed"])
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parses and validates a definition document.</summary>
    public static DeclarativeConnectorParseResult Parse(string json, DeclarativeConnectorValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        DeclarativeConnectorDefinition? definition;
        try
        {
            definition = JsonSerializer.Deserialize(json, DeclarativeConnectorJsonContext.Default.DeclarativeConnectorDefinition);
        }
        catch (JsonException ex)
        {
            // System.Text.Json names the offending property for unknown members, which is how an
            // undeclared capability (for example "submitOrders") is reported.
            var path = string.IsNullOrEmpty(ex.Path) ? "$" : ex.Path;
            return new(null, null, [new(path, "malformed-document", ex.Message)]);
        }

        if (definition is null)
            return new(null, null, [new("$", "malformed-document", "The document is empty.")]);

        return Validate(definition, options);
    }

    /// <summary>Validates an in-memory definition.</summary>
    public static DeclarativeConnectorParseResult Validate(
        DeclarativeConnectorDefinition definition,
        DeclarativeConnectorValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        options ??= new();
        var d = new List<DeclarativeConnectorDiagnostic>();
        void Add(string path, string code, string message) => d.Add(new(path, code, message));

        if (definition.SchemaVersion != SupportedSchemaVersion)
            Add("schemaVersion", "unsupported-schema-version", $"schemaVersion must be {SupportedSchemaVersion}.");

        ValidateIdentifier(definition.ConnectorId, "connectorId", d);

        if (string.IsNullOrWhiteSpace(definition.DisplayName) || definition.DisplayName.Length > 100)
            Add("displayName", "required", "displayName is required (at most 100 characters).");
        if (string.IsNullOrWhiteSpace(definition.ConnectorVersion) || definition.ConnectorVersion.Length > 32)
            Add("connectorVersion", "required", "connectorVersion is required (at most 32 characters) and is retained in provenance.");
        if (!string.Equals(definition.Transport, "rest", StringComparison.OrdinalIgnoreCase))
            Add("transport", "unsupported-transport", "Only the 'rest' transport is supported in schema version 1.");

        var baseUri = ValidateBaseUrl(definition.BaseUrl, "baseUrl", options, d);

        // Authentication
        var auth = definition.Authentication ?? new DeclarativeAuthentication { Type = "none" };
        var authType = DeclarativeAuthenticationType.None;
        if (!TryParseEnum(auth.Type, out authType))
            Add("authentication.type", "unsupported-value", "authentication.type must be none, bearer, header or query.");
        if (authType != DeclarativeAuthenticationType.None)
        {
            if (!IsSecretReference(auth.SecretReference))
                Add("authentication.secretReference", "invalid-secret-reference",
                    "authentication.secretReference must name a secret (lower-case letters, digits, '.', '_' or '-', at most 64). The secret value is never written in a definition.");
        }

        if (authType is DeclarativeAuthenticationType.Header or DeclarativeAuthenticationType.Query)
        {
            if (string.IsNullOrWhiteSpace(auth.Name) || !TokenName().IsMatch(auth.Name))
                Add("authentication.name", "invalid-name", "authentication.name must be a header or query-parameter name.");
            else if (authType == DeclarativeAuthenticationType.Header && ForbiddenHeaders.Contains(auth.Name))
                Add("authentication.name", "forbidden-header", $"The '{auth.Name}' header cannot carry a connector secret.");
        }

        // Budget
        var rate = definition.RateLimit ?? new DeclarativeRateLimit();
        var requests = rate.Requests ?? 60;
        var windowSeconds = rate.WindowSeconds ?? 60;
        var concurrency = rate.MaxConcurrentRequests ?? 2;
        if (requests is < 1 or > 100_000)
            Add("rateLimit.requests", "out-of-range", "rateLimit.requests must be between 1 and 100000.");
        if (windowSeconds is < 1 or > 86_400)
            Add("rateLimit.windowSeconds", "out-of-range", "rateLimit.windowSeconds must be between 1 and 86400.");
        if (concurrency is < 1 or > 16)
            Add("rateLimit.maxConcurrentRequests", "out-of-range", "rateLimit.maxConcurrentRequests must be between 1 and 16.");
        var scope = DeclarativeRateLimitScope.Credential;
        if (rate.Scope is not null && !TryParseEnum(rate.Scope, out scope))
            Add("rateLimit.scope", "unsupported-value", "rateLimit.scope must be credential, connector or instance.");

        var timeout = definition.TimeoutSeconds ?? 30;
        if (timeout is < 1 or > 30)
            Add("timeoutSeconds", "out-of-range", "timeoutSeconds must be between 1 and 30 (the per-attempt ceiling of the shared HTTP provider base).");
        var maxBytes = definition.MaxResponseBytes ?? 8 * 1024 * 1024;
        if (maxBytes is < 1024 or > 32 * 1024 * 1024)
            Add("maxResponseBytes", "out-of-range", "maxResponseBytes must be between 1024 and 33554432.");

        var symbolCase = (definition.Symbol?.Case ?? "upper").ToLowerInvariant();
        if (symbolCase is not ("upper" or "lower" or "preserve"))
            Add("symbol.case", "unsupported-value", "symbol.case must be upper, lower or preserve.");

        if (definition.UpstreamLineage is { } lineage && !IdentifierPattern().IsMatch(lineage))
            Add("upstreamLineage", "invalid-identifier",
                "upstreamLineage must be 2-48 lower-case letters, digits or hyphens naming the upstream source.");

        // Capabilities
        var corporateActions = definition.CorporateActions is null ? null : ValidateCorporateActions(definition.CorporateActions, d);
        var bars = definition.HistoricalBars is null ? null : ValidateBars(definition.HistoricalBars, d);
        var fixings = definition.FxFixings is null ? null : ValidateFxFixings(definition.FxFixings, d);
        var rateFixings = definition.RateFixings is null ? null : ValidateRateFixings(definition.RateFixings, d);
        if (definition.HistoricalBars is null && definition.FxFixings is null && definition.RateFixings is null)
            Add("historicalBars", "required", "A definition must declare at least one of historicalBars, fxFixings or rateFixings.");
        else if (definition.HistoricalBars is null && definition.CorporateActions is not null)
            Add("historicalBars", "required", "corporateActions requires the historicalBars capability of the same connection.");

        if (d.Count > 0 || baseUri is null)
            return new(definition, null, d);

        return new(definition, new DeclarativeConnectorSpec
        {
            ConnectorId = definition.ConnectorId!.Trim(),
            DisplayName = definition.DisplayName!.Trim(),
            ConnectorVersion = definition.ConnectorVersion!.Trim(),
            Revision = ComputeRevision(definition),
            BaseUri = baseUri,
            AuthenticationType = authType,
            SecretReference = authType == DeclarativeAuthenticationType.None ? null : auth.SecretReference,
            AuthenticationName = auth.Name,
            RateLimitRequests = requests,
            RateLimitWindow = TimeSpan.FromSeconds(windowSeconds),
            RateLimitScope = scope,
            MaxConcurrentRequests = concurrency,
            Timeout = TimeSpan.FromSeconds(timeout),
            MaxResponseBytes = maxBytes,
            SymbolCase = symbolCase,
            UpstreamLineage = definition.UpstreamLineage ?? definition.ConnectorId!.Trim(),
            HistoricalBars = bars,
            CorporateActions = corporateActions,
            FxFixings = fixings,
            RateFixings = rateFixings
        }, d);
    }

    /// <summary>
    /// Serializes a definition for sharing. Definitions hold secret references only, so the
    /// export never contains a credential.
    /// </summary>
    public static string Export(DeclarativeConnectorDefinition definition)
        => JsonSerializer.Serialize(definition, DeclarativeConnectorJsonContext.Default.DeclarativeConnectorDefinition);

    /// <summary>Content revision of a definition: <c>sha256:</c> over its canonical export.</summary>
    public static string ComputeRevision(DeclarativeConnectorDefinition definition)
        => "sha256:" + Sha256Digest.ComputeUtf8(Export(definition));

    /// <summary>Validates a provider or instance identifier, adding diagnostics under <paramref name="path"/>.</summary>
    public static void ValidateIdentifier(string? id, string path, ICollection<DeclarativeConnectorDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(id) || !IdentifierPattern().IsMatch(id))
            diagnostics.Add(new(path, "invalid-identifier",
                $"{path} must be 2-48 lower-case letters, digits or hyphens, starting with a letter or digit."));
        else if (ReservedIds.Contains(id))
            diagnostics.Add(new(path, "reserved-identifier",
                $"'{id}' identifies a built-in Meridian provider and cannot be claimed by a declarative connector."));
    }

    /// <summary>
    /// Validates a base address: absolute, HTTPS (HTTP only for loopback with private-network
    /// permission), no credentials, query or fragment, and no private address without permission.
    /// </summary>
    public static Uri? ValidateBaseUrl(
        string? value,
        string path,
        DeclarativeConnectorValidationOptions options,
        ICollection<DeclarativeConnectorDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            diagnostics.Add(new(path, "invalid-url", $"{path} must be an absolute URL."));
            return null;
        }

        var before = diagnostics.Count;
        var loopback = uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        if (uri.Scheme == Uri.UriSchemeHttp && !(loopback && options.AllowPrivateNetwork))
            diagnostics.Add(new(path, "insecure-scheme", $"{path} must use https. Plain http is accepted only for a loopback test host with private-network permission."));
        else if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            diagnostics.Add(new(path, "insecure-scheme", $"{path} must use https."));
        if (!string.IsNullOrEmpty(uri.UserInfo))
            diagnostics.Add(new(path, "embedded-credential", $"{path} must not contain credentials. Use authentication.secretReference."));
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            diagnostics.Add(new(path, "invalid-url", $"{path} must not contain a query or fragment."));
        if (!options.AllowPrivateNetwork &&
            (loopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && DeclarativeNetworkPolicy.IsPrivateOrLocal(ip))))
            diagnostics.Add(new(path, "private-network", $"{path} addresses a loopback, private or link-local host. An operator must grant private-network permission on the instance."));

        return diagnostics.Count == before ? uri : null;
    }

    private static DeclarativeHistoricalBarsSpec? ValidateBars(DeclarativeHistoricalBarsCapability bars, List<DeclarativeConnectorDiagnostic> d)
    {
        void Add(string path, string code, string message) => d.Add(new(path, code, message));
        const string p = "historicalBars";

        if (!string.Equals(bars.Method ?? "GET", "GET", StringComparison.OrdinalIgnoreCase))
            Add($"{p}.method", "unsupported-value", "Only GET is supported: a read capability must not change provider state.");

        ValidateRequestPath(bars.Path, $"{p}.path", d);

        foreach (var (key, value) in bars.Query ?? new())
        {
            if (!TokenName().IsMatch(key))
                Add($"{p}.query.{key}", "invalid-name", "Query parameter names may contain letters, digits, '.', '_' and '-'.");
            ValidatePlaceholders(value ?? string.Empty, $"{p}.query.{key}", d);
        }

        if (bars.RequestDateFormat is { } requestFormat && !IsSafeDateFormat(requestFormat))
            Add($"{p}.requestDateFormat", "invalid-format", "requestDateFormat must be a date-only format such as yyyy-MM-dd or yyyyMMdd.");

        var responseFormat = DeclarativeResponseFormat.Json;
        if (bars.ResponseFormat is not null && !TryParseEnum(bars.ResponseFormat, out responseFormat))
            Add($"{p}.responseFormat", "unsupported-value", "responseFormat must be json or csv.");
        var f = bars.Fields;
        if (f is null)
            Add($"{p}.fields", "required", "fields is required.");

        DeclarativeJsonPath? rows;
        DeclarativeJsonPath?[] fields;
        DeclarativeJsonPath? symbol, currency;
        var csvColumns = new List<KeyValuePair<string, string>>();
        var delimiter = ',';
        if (responseFormat == DeclarativeResponseFormat.Csv)
        {
            if (bars.RowsPath is not null)
                Add($"{p}.rowsPath", "not-applicable", "rowsPath is not used with csv: every record after the header row is a row.");
            if (bars.Pagination is not null)
                Add($"{p}.pagination", "not-applicable", "Pagination is not supported with csv; a csv response must hold every requested session.");
            if (bars.Csv?.Delimiter is { } declared)
            {
                if (declared is not ("," or ";" or "|" or "\t"))
                    Add($"{p}.csv.delimiter", "unsupported-value", "csv.delimiter must be ',', ';', '|' or a tab.");
                else
                    delimiter = declared[0];
            }

            DeclarativeJsonPath? Column(string field, string? header, bool required)
            {
                if (header is null)
                {
                    if (required)
                        Add($"{p}.fields.{field}", "required", $"{p}.fields.{field} is required.");
                    return null;
                }

                if (!IsCsvColumnName(header))
                {
                    Add($"{p}.fields.{field}", "invalid-column",
                        "With csv, a field names a header column: 1-64 characters, no control characters, quotes or delimiter.");
                    return null;
                }

                if (header.Contains(delimiter))
                {
                    Add($"{p}.fields.{field}", "invalid-column", "A header column name cannot contain the delimiter.");
                    return null;
                }

                csvColumns.Add(new(field, header.Trim()));
                return DeclarativeJsonPath.Parse("$." + field);
            }

            rows = DeclarativeJsonPath.Parse("$");
            fields =
            [
                Column("date", f?.Date, true),
                Column("open", f?.Open, true),
                Column("high", f?.High, true),
                Column("low", f?.Low, true),
                Column("close", f?.Close, true),
                Column("volume", f?.Volume, true)
            ];
            symbol = Column("symbol", f?.Symbol, false);
            currency = Column("currency", f?.Currency, false);
        }
        else
        {
            if (bars.Csv is not null)
                Add($"{p}.csv", "not-applicable", "csv options require responseFormat csv.");
            rows = ParsePath(bars.RowsPath, $"{p}.rowsPath", d);
            fields =
            [
                ParsePath(f?.Date, $"{p}.fields.date", d),
                ParsePath(f?.Open, $"{p}.fields.open", d),
                ParsePath(f?.High, $"{p}.fields.high", d),
                ParsePath(f?.Low, $"{p}.fields.low", d),
                ParsePath(f?.Close, $"{p}.fields.close", d),
                ParsePath(f?.Volume, $"{p}.fields.volume", d)
            ];
            symbol = f?.Symbol is null ? null : ParsePath(f.Symbol, $"{p}.fields.symbol", d);
            currency = f?.Currency is null ? null : ParsePath(f.Currency, $"{p}.fields.currency", d);
        }

        DeclarativeJsonPath? cursor = null;
        if (bars.Pagination is { } page && responseFormat == DeclarativeResponseFormat.Json)
        {
            if (!string.Equals(page.Type, "cursor", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.pagination.type", "unsupported-value", "Only cursor pagination is supported. The cursor is sent as a query parameter; next-page URLs are never followed.");
            cursor = ParsePath(page.CursorPath, $"{p}.pagination.cursorPath", d);
            if (string.IsNullOrWhiteSpace(page.CursorParameter) || !TokenName().IsMatch(page.CursorParameter))
                Add($"{p}.pagination.cursorParameter", "invalid-name", "cursorParameter must be a query-parameter name.");
            if (page.MaxPages is < 1 or > 1000)
                Add($"{p}.pagination.maxPages", "out-of-range", "maxPages must be between 1 and 1000.");
        }

        var s = bars.Semantics;
        var basis = HistoricalPriceBasis.Unknown;
        var meaning = DeclarativeTimestampMeaning.SessionDate;
        TimeZoneInfo? zone = null;
        string? declaredCurrency = null;
        if (s is null)
        {
            Add($"{p}.semantics", "required", "semantics is required: Meridian does not infer the financial meaning of provider data.");
        }
        else
        {
            if (!TryParseEnum(s.PriceBasis, out basis) || basis == HistoricalPriceBasis.Unknown)
                Add($"{p}.semantics.priceBasis", "undeclared-price-basis",
                    "priceBasis must be raw, splitAdjusted, dividendAdjusted or fullyAdjusted as documented by the provider. Bars of unknown basis are not admitted.");
            if (!string.Equals(s.Interval, "daily", StringComparison.OrdinalIgnoreCase))
                Add($"{p}.semantics.interval", "unsupported-value", "Only the daily interval is supported in schema version 1.");
            if (!TryParseEnum(s.TimestampMeaning, out meaning))
                Add($"{p}.semantics.timestampMeaning", "unsupported-value", "timestampMeaning must be sessionDate or unixSeconds.");
            if (meaning == DeclarativeTimestampMeaning.SessionDate && s.DateFormat is { } format && !IsSafeDateFormat(format))
                Add($"{p}.semantics.dateFormat", "invalid-format", "dateFormat must be a date-only format such as yyyy-MM-dd.");
            if (meaning == DeclarativeTimestampMeaning.UnixSeconds)
            {
                if (string.IsNullOrWhiteSpace(s.ExchangeTimeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(s.ExchangeTimeZone, out zone))
                    Add($"{p}.semantics.exchangeTimeZone", "required",
                        "exchangeTimeZone (IANA, for example America/New_York) is required to turn an instant into a session date.");
            }

            if (string.IsNullOrWhiteSpace(s.Currency) || !CurrencyPattern().IsMatch(s.Currency))
                Add($"{p}.semantics.currency", "required", "currency must be a three-letter ISO 4217 code.");
            else
                declaredCurrency = ReadCurrency(s.Currency, $"{p}.semantics.currency", d);
        }

        if (rows is null || fields.Any(static x => x is null) || d.Count > 0)
            return null;

        return new DeclarativeHistoricalBarsSpec
        {
            PathTemplate = bars.Path!,
            QueryTemplate = (bars.Query ?? new()).ToList(),
            RequestDateFormat = bars.RequestDateFormat ?? "yyyy-MM-dd",
            ResponseFormat = responseFormat,
            CsvColumns = csvColumns,
            CsvDelimiter = delimiter,
            RowsPath = rows,
            DateField = fields[0]!,
            OpenField = fields[1]!,
            HighField = fields[2]!,
            LowField = fields[3]!,
            CloseField = fields[4]!,
            VolumeField = fields[5]!,
            SymbolField = symbol,
            CurrencyField = currency,
            CursorPath = cursor,
            CursorParameter = bars.Pagination?.CursorParameter,
            MaxPages = bars.Pagination?.MaxPages ?? (cursor is null ? 1 : 20),
            PriceBasis = basis,
            TimestampMeaning = meaning,
            DateFormat = s!.DateFormat ?? "yyyy-MM-dd",
            ExchangeTimeZone = zone,
            Currency = declaredCurrency!,
            Markets = (s.Markets ?? []).Select(static m => m.Trim().ToUpperInvariant()).Distinct().ToArray()
        };
    }

    /// <summary>
    /// The canonical code of a three-letter currency the definition states. Case is read before it is
    /// folded, so <c>GBp</c> is pence (<c>GBX</c>) and never pounds; a minor unit without an accepted
    /// code is refused with the reason.
    /// </summary>
    private static string? ReadCurrency(string stated, string location, List<DeclarativeConnectorDiagnostic> d)
    {
        if (ProviderCurrencyCodes.TryNormalize(stated, out var code, out var refusal))
            return code;
        d.Add(new(location, "unsupported-minor-unit", refusal!));
        return null;
    }

    private static bool IsCsvColumnName(string header)
    {
        var trimmed = header.Trim();
        return trimmed.Length is > 0 and <= 64 && !trimmed.Any(static c => char.IsControl(c) || c is '"');
    }

    private static void ValidateRequestPath(string? path, string location, List<DeclarativeConnectorDiagnostic> d, string[]? placeholders = null)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/' || path.Contains("//", StringComparison.Ordinal) ||
            path.Contains("..", StringComparison.Ordinal) || path.IndexOfAny(['?', '#', '\\', '%', '@']) >= 0 ||
            path.Contains("://", StringComparison.Ordinal))
            d.Add(new(location, "invalid-path", "path must be a relative path starting with '/', without '..', '//', '?', '#', '%', '@' or a scheme."));
        else
            ValidatePlaceholders(path, location, d, placeholders);
    }

    private static DeclarativeJsonPath? ParsePath(string? text, string location, List<DeclarativeConnectorDiagnostic> d)
    {
        if (DeclarativeJsonPath.TryParse(text, out var path, out var error))
            return path;
        d.Add(new(location, text is null ? "required" : "invalid-path", text is null ? $"{location} is required." : error!));
        return null;
    }

    private static void ValidatePlaceholders(string template, string location, List<DeclarativeConnectorDiagnostic> d, string[]? placeholders = null)
    {
        placeholders ??= KnownPlaceholders;
        foreach (Match match in Placeholder().Matches(template))
        {
            if (!placeholders.Contains(match.Groups[1].Value, StringComparer.Ordinal))
                d.Add(new(location, "unknown-placeholder",
                    $"Unknown placeholder '{match.Value}'. Allowed: {string.Join(", ", placeholders.Select(static name => "{{" + name + "}}"))}."));
        }

        var stripped = Placeholder().Replace(template, string.Empty);
        if (stripped.Contains('{') || stripped.Contains('}'))
            d.Add(new(location, "invalid-template", "Braces are only allowed in {{placeholder}} form."));
    }

    private static bool IsSafeDateFormat(string format)
        => format.Length is > 0 and <= 16 && format.All(static c => c is 'y' or 'M' or 'd' or '-' or '/' or '.') &&
           format.Contains("yyyy", StringComparison.Ordinal) && format.Contains("MM", StringComparison.Ordinal) &&
           format.Contains("dd", StringComparison.Ordinal);

    private static bool IsSecretReference(string? value) => value is not null && SecretReferencePattern().IsMatch(value);

    /// <summary>
    /// Parses a declared price basis name (<c>raw</c>, <c>splitAdjusted</c>, <c>dividendAdjusted</c>,
    /// <c>fullyAdjusted</c>); null for unknown, numeric or <c>unknown</c> values.
    /// </summary>
    public static HistoricalPriceBasis? ParsePriceBasis(string? value)
        => TryParseEnum<HistoricalPriceBasis>(value?.Trim(), out var basis) && basis != HistoricalPriceBasis.Unknown ? basis : null;

    private static bool TryParseEnum<T>(string? value, out T result) where T : struct, Enum
    {
        result = default;
        return !string.IsNullOrWhiteSpace(value) && !char.IsAsciiDigit(value[0]) &&
               Enum.TryParse(value, ignoreCase: true, out result) && Enum.IsDefined(result);
    }

    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Cookie", "Content-Length", "Transfer-Encoding", "Connection", "Proxy-Authorization", "Forwarded", "X-Forwarded-For"
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$")]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex SecretReferencePattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex TokenName();

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex CurrencyPattern();

    [GeneratedRegex(@"\{\{([A-Za-z]+)\}\}")]
    private static partial Regex Placeholder();
}

/// <summary>Network classification used for server-side request forgery protection.</summary>
public static class DeclarativeNetworkPolicy
{
    /// <summary>
    /// True for loopback, unspecified, private (RFC 1918 / unique-local), carrier-grade NAT,
    /// link-local and multicast addresses, including IPv4-mapped IPv6 forms.
    /// </summary>
    public static bool IsPrivateOrLocal(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.None))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || b[0] >= 224 ||
                   (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
               (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }
}
