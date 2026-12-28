using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Logging;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.Utilities;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>Identity and configuration revision that every acquisition from an instance carries.</summary>
/// <param name="InstanceId">Provider-instance identity; also the <c>Source</c> of admitted bars.</param>
/// <param name="ConnectorId">Provider-type identity from the definition.</param>
/// <param name="ConnectorVersion">Author version of the definition.</param>
/// <param name="DefinitionRevision">Content revision (<c>sha256:</c>) of the definition in force.</param>
/// <param name="InstanceRevision">Content revision of the definition plus this instance's settings.</param>
/// <param name="Environment">Instance environment label (production, sandbox, paper, ...).</param>
/// <param name="BaseHost">Host every request was confined to.</param>
/// <param name="PriceBasis">Declared price basis of admitted bars.</param>
/// <param name="Currency">Declared currency of admitted bars.</param>
public sealed record DeclarativeConnectorProvenance(
    string InstanceId,
    string ConnectorId,
    string ConnectorVersion,
    string DefinitionRevision,
    string InstanceRevision,
    string Environment,
    string BaseHost,
    HistoricalPriceBasis PriceBasis,
    string Currency);

/// <summary>One row the connector refused to admit, and why.</summary>
/// <param name="RowIndex">Zero-based row position across all pages.</param>
/// <param name="SessionDate">Session date when it could be read.</param>
/// <param name="Code">Stable reason code, for example <c>missing-field</c> or <c>instrument-mismatch</c>.</param>
/// <param name="Detail">Explanation safe to show an operator.</param>
public sealed record DeclarativeRowRejection(int RowIndex, DateOnly? SessionDate, string Code, string Detail);

/// <summary>Complete evidence of one historical-bar acquisition.</summary>
public sealed record DeclarativeBarAcquisition(
    DeclarativeConnectorProvenance Provenance,
    string RequestedSymbol,
    string ProviderSymbol,
    DateOnly? From,
    DateOnly? To,
    int PagesRequested,
    int RowsReceived,
    int DuplicateRowsCollapsed,
    DateTimeOffset ReceivedAtUtc,
    IReadOnlyList<HistoricalBar> Bars,
    IReadOnlyList<DeclarativeRowRejection> Rejections)
{
    /// <summary>
    /// <c>complete</c>: every in-range row admitted; <c>partial</c>: some rows rejected;
    /// <c>rejected</c>: admission refused the response and yielded no bars;
    /// <c>empty</c>: the provider returned no rows; <c>unresolved</c>: the instance has no provider
    /// identifier for any requested session, so nothing was requested; <c>failed</c>: the request
    /// failed (credential refused, throttled, timed out or HTTP error) before anything was admitted.
    /// </summary>
    public string Outcome
        => Rejections.Any(static r => DeclarativeAcquisitionFailureCodes.All.Contains(r.Code)) ? "failed"
            : PagesRequested == 0 && Rejections.Count > 0 && Rejections.All(static r => r.Code == UnresolvedInstrumentCode) ? "unresolved"
            : Bars.Count == 0 && HasRefusedRows ? "rejected"
            : RowsReceived == 0 && !Rejections.Any(static r => r.Code == UnresolvedInstrumentCode) ? "empty"
            : Rejections.Count == 0 ? "complete"
            : "partial";

    /// <summary>Rejection code for requested sessions that have no provider identifier.</summary>
    public const string UnresolvedInstrumentCode = "unresolved-instrument";

    /// <summary>Whether any row (or the response as a whole) was refused, as opposed to sessions only being unresolved.</summary>
    public bool HasRefusedRows => Rejections.Any(static r => r.Code != UnresolvedInstrumentCode);

    /// <summary>Requested windows that were never requested because the instance has no provider identifier for them.</summary>
    public IReadOnlyList<DeclarativeUnresolvedRange> UnresolvedRanges { get; init; } = [];

    /// <summary>Whether this acquisition's receipt was retained. Set once retention has been attempted.</summary>
    public HistoricalEvidenceRetention Evidence { get; init; } = HistoricalEvidenceRetention.NotRetained;

    /// <summary>Identity of the sealed receipt retained for this acquisition, when retained.</summary>
    public string? ReceiptId { get; init; }

    /// <summary>
    /// The provider-neutral evidence for this acquisition. <c>complete</c> and <c>partial</c> stay
    /// distinct from session coverage: a session the provider never returned is not a refusal.
    /// </summary>
    public HistoricalAcquisitionAttestation ToAttestation()
    {
        var byCode = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var rejection in Rejections)
            byCode[rejection.Code] = byCode.TryGetValue(rejection.Code, out var count) ? count + 1 : 1;

        var gaps = new List<HistoricalAcquisitionGap>();
        var unresolved = UnresolvedRanges.Count > 0
            ? UnresolvedRanges.Select(static r => new HistoricalAcquisitionGap(r.From, r.To, UnresolvedInstrumentCode))
            : Rejections.Where(static r => r.Code == UnresolvedInstrumentCode)
                // Without the ranges, an unresolved window cannot be bounded: it may cover any session.
                .Select(static r => new HistoricalAcquisitionGap(r.SessionDate, null, UnresolvedInstrumentCode, Dated: false));
        gaps.AddRange(unresolved);
        gaps.AddRange(Rejections.Where(static r => r.Code != UnresolvedInstrumentCode)
            .Select(static r => new HistoricalAcquisitionGap(r.SessionDate, r.SessionDate, r.Code, r.SessionDate.HasValue)));

        var completeness = Outcome switch
        {
            "complete" => HistoricalAcquisitionCompleteness.Complete,
            "failed" or "rejected" => HistoricalAcquisitionCompleteness.Failed,
            "empty" => HistoricalAcquisitionCompleteness.Empty,
            _ => HistoricalAcquisitionCompleteness.Partial
        };
        return new HistoricalAcquisitionAttestation(
            Provenance.InstanceId,
            completeness,
            RowsReceived,
            Bars.Count,
            Rejections.Count(static r => r.RowIndex >= 0),
            DuplicateRowsCollapsed,
            byCode,
            gaps.OrderBy(static g => g.From ?? DateOnly.MinValue).ToArray(),
            Evidence,
            ReceiptId,
            Provenance.InstanceRevision);
    }
}

/// <summary>Raised when a response cannot be admitted at all. Composite routing treats it as a provider failure.</summary>
public class DeclarativeResponseRejectedException(string message, DeclarativeBarAcquisition? acquisition = null)
    : Exception(message)
{
    /// <summary>Evidence gathered before the response was rejected, when any.</summary>
    public DeclarativeBarAcquisition? Acquisition { get; internal set; } = acquisition;

    // Preserve transport and throttling exception types so existing retry policies still apply.
    internal static DeclarativeBarAcquisition? EvidenceFor(Exception error) =>
        (error as DeclarativeResponseRejectedException)?.Acquisition
        ?? error.Data[typeof(DeclarativeBarAcquisition)] as DeclarativeBarAcquisition;
}

/// <summary>
/// Raised when an instance has no provider identifier for any requested session. No request is
/// sent; composite routing treats it as this source being unable to serve the request.
/// </summary>
public sealed class DeclarativeInstrumentUnresolvedException(string message, DeclarativeBarAcquisition acquisition)
    : DeclarativeResponseRejectedException(message, acquisition);

/// <summary>
/// Provider instance driven entirely by a validated <see cref="DeclarativeConnectorSpec"/>. When the
/// definition declares historical bars it is an ordinary <see cref="IHistoricalDataProvider"/>, so
/// backfill, composite failover and every downstream consumer use it without changes. An instance
/// that declares only other capabilities is never registered as a historical provider.
/// </summary>
/// <remarks>
/// Admission rules: a row with a missing or non-numeric price or volume, inconsistent OHLC, an
/// unreadable date, another instrument, or another currency is rejected and recorded, never
/// coerced to zero. Identical duplicate rows collapse; conflicting rows for the same session are
/// all rejected. If a non-empty response yields no admissible row the request fails with
/// <see cref="DeclarativeResponseRejectedException"/> so a compatible provider can be tried.
/// Every request stays on the definition's host, follows no redirects and is bounded by the
/// definition's timeout, response size, page count, request budget and shared concurrency gate.
/// </remarks>
public sealed partial class DeclarativeHistoricalDataProvider : BaseHistoricalDataProvider, IHistoricalAcquisitionEvidenceProvider
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaxAcquisitionPages = 1000;
    private const int MaxAcquisitionBytes = 64 * 1024 * 1024;
    private const int MaxAcquisitionRows = 250_000;
    private readonly DeclarativeConnectorSpec _spec;
    private readonly DeclarativeConnectorProvenance _provenance;
    private readonly RateLimiter? _sharedLimiter;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly string? _secretReference;
    private readonly string? _secret;
    private readonly TimeProvider _clock;
    private readonly DeclarativeEvidenceRecorder? _evidence;
    private readonly DeclarativeInstrumentMap _instruments;
    private readonly IDeclarativeInstrumentWindowSource? _windowSource;
    private DeclarativeBarAcquisition? _lastAcquisition;

    internal DeclarativeHistoricalDataProvider(
        DeclarativeConnectorSpec spec,
        DeclarativeConnectorProvenance provenance,
        int priority,
        HttpClient http,
        SemaphoreSlim concurrencyGate,
        RateLimiter? sharedLimiter,
        string? secretReference,
        string? secret,
        ILogger? log = null,
        TimeProvider? timeProvider = null,
        bool enableResilience = true,
        DeclarativeEvidenceRecorder? evidence = null,
        DeclarativeInstrumentMap? instruments = null,
        IDeclarativeInstrumentWindowSource? windowSource = null,
        IReadOnlyList<HistoricalDataUse>? permittedUses = null)
        : base(http, log, enableResilience, timeProvider,
            new BackfillProviderRuntimeOptions(priority, spec.RateLimitRequests, spec.RateLimitWindow))
    {
        _spec = spec;
        _provenance = provenance;
        _concurrencyGate = concurrencyGate;
        _sharedLimiter = sharedLimiter;
        _secretReference = secretReference;
        _secret = secret;
        _clock = timeProvider ?? TimeProvider.System;
        _evidence = evidence;
        _instruments = instruments ?? DeclarativeInstrumentMap.PassThrough;
        _windowSource = windowSource;
        PermittedUses = permittedUses;
        Capabilities = new HistoricalDataCapabilities
        {
            AdjustedPrices = spec.HistoricalBars is not null && spec.PriceBasis != HistoricalPriceBasis.Raw,
            SupportedMarkets = spec.Markets.ToList()
        };

        Http.Timeout = spec.Timeout + TimeSpan.FromSeconds(5);
        Http.MaxResponseContentBufferSize = spec.MaxResponseBytes;
        if (!string.IsNullOrEmpty(secret))
        {
            if (spec.AuthenticationType == DeclarativeAuthenticationType.Bearer)
                Http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
            else if (spec.AuthenticationType == DeclarativeAuthenticationType.Header)
                Http.DefaultRequestHeaders.TryAddWithoutValidation(spec.AuthenticationName!, secret);
        }
    }

    /// <inheritdoc />
    public override string Name => _provenance?.InstanceId ?? "declarative";

    /// <inheritdoc />
    public override string DisplayName => $"{_spec.DisplayName} ({_provenance.InstanceId})";

    /// <summary>The bar capability. Members that acquire bars refuse an instance that declares none before using it.</summary>
    private DeclarativeHistoricalBarsSpec Bars => _spec.HistoricalBars
        ?? throw new NotSupportedException($"{Name} does not declare the historical-bar capability.");

    /// <inheritdoc />
    public override string Description => _spec.HistoricalBars is null
        ? $"Declarative connector '{_spec.ConnectorId}' v{_spec.ConnectorVersion}: no historical bars, from {_spec.BaseUri.Host}."
        : $"Declarative connector '{_spec.ConnectorId}' v{_spec.ConnectorVersion}: daily {_spec.PriceBasis} bars in {_spec.Currency} from {_spec.BaseUri.Host}.";

    /// <inheritdoc />
    protected override string HttpClientName => "declarative-connector";

    /// <summary>Distinguishes datasets by declared basis so backfill resume never mixes bases.</summary>
    public override string CoverageFeed => $"declarative:{_spec.PriceBasis.ToString().ToLowerInvariant()}";

    /// <inheritdoc />
    public override int Priority => RuntimeOptions?.Priority ?? 60;

    /// <inheritdoc />
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? 60;

    /// <inheritdoc />
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public override HistoricalDataCapabilities Capabilities { get; } = HistoricalDataCapabilities.None;

    /// <summary>Identity and revision attached to every acquisition from this instance.</summary>
    public DeclarativeConnectorProvenance Provenance => _provenance;

    /// <summary>Uses the operator entitled this instance for; null when undeclared.</summary>
    public IReadOnlyList<HistoricalDataUse>? PermittedUses { get; }

    /// <inheritdoc />
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => _spec.PriceBasis;

    /// <summary>Effective-dated instrument identity this instance presents to its provider.</summary>
    public DeclarativeInstrumentMap Instruments => _instruments;

    /// <summary>
    /// True when each acquisition also loads instrument windows from an external source (for
    /// example Security Master), so <see cref="Instruments"/> alone does not describe every
    /// identifier the instance can present.
    /// </summary>
    public bool LoadsExternalInstrumentWindows => _windowSource is not null;

    /// <summary>
    /// The most recent acquisition evidence, including rejected rows. Diagnostic only: concurrent
    /// acquisitions overwrite it, so admission uses the evidence returned by
    /// <see cref="AcquireAsync"/> or <see cref="AcquireDailyBarsAsync"/>.
    /// </summary>
    public DeclarativeBarAcquisition? LastAcquisition => Volatile.Read(ref _lastAcquisition);

    /// <summary>Whether acquisitions are retained durably as receipts beside a retained configuration revision.</summary>
    public bool RetainsEvidence => _evidence is not null;

    /// <summary>Acquisitions whose receipt could not be retained. The acquisition itself is not failed for this.</summary>
    public int EvidenceRetentionFailures => _evidence?.Failures ?? 0;

    /// <summary>
    /// Health of this instance from its retained receipts, or null when the instance retains no
    /// evidence. Reads retained evidence only; the provider is never contacted.
    /// </summary>
    public Task<DeclarativeInstanceHealthAssessment?> AssessHealthAsync(
        DeclarativeInstanceHealthOptions? options = null, CancellationToken ct = default)
        => _evidence is null
            ? Task.FromResult<DeclarativeInstanceHealthAssessment?>(null)
            : AssessRetainedHealthAsync(_evidence, options, ct);

    private static async Task<DeclarativeInstanceHealthAssessment?> AssessRetainedHealthAsync(
        DeclarativeEvidenceRecorder evidence, DeclarativeInstanceHealthOptions? options, CancellationToken ct)
        => await evidence.AssessHealthAsync(options, ct).ConfigureAwait(false);

    /// <summary>Raised after every acquisition, admitted or rejected.</summary>
    public event Action<DeclarativeBarAcquisition>? AcquisitionCompleted;

    /// <inheritdoc />
    protected override RateLimiter RequestRateLimiter => _sharedLimiter ?? RateLimiter;

    /// <inheritdoc />
    protected override bool IsSensitiveQueryParameter(string key)
        => _spec.AuthenticationType == DeclarativeAuthenticationType.Query &&
           string.Equals(key, _spec.AuthenticationName, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override Task<bool> IsAvailableAsync(CancellationToken ct = default)
        // Availability is a configuration fact here: probing would spend the vendor's quota.
        => Task.FromResult(_spec.AuthenticationType == DeclarativeAuthenticationType.None || !string.IsNullOrEmpty(_secret));

    /// <inheritdoc />
    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await AcquireAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    /// <inheritdoc />
    public async Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var acquisition = await AcquireAsync(symbol, from, to, ct).ConfigureAwait(false);
        return new(acquisition.Bars, acquisition.ToAttestation());
    }

    /// <summary>Acquires daily bars and returns the full admission evidence.</summary>
    public async Task<DeclarativeBarAcquisition> AcquireAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        _ = Bars;
        ValidateSymbol(symbol);
        if (from is { } start && to is { } end && start > end)
            throw new ArgumentException("from must not be after to.", nameof(from));

        symbol = symbol.Trim();
        var resolution = (await ResolveInstrumentMapAsync(symbol, from, to, ct).ConfigureAwait(false)).Resolve(symbol, from, to);
        var segments = resolution.Segments
            .Select(segment => new PresentedSegment(PresentSymbol(segment.ProviderSymbol), segment.From, segment.To))
            .ToArray();
        var providerSymbol = DescribeProviderSymbol(segments, resolution);
        var rows = new List<(int Index, JsonElement Row, PresentedSegment Segment)>();
        var documents = new List<JsonDocument>();
        var pageDigests = new List<string>();
        var pageLimit = Bars.CursorPath is null ? MaxAcquisitionPages : Bars.MaxPages;
        var bytesReceived = 0L;
        var pages = 0;
        try
        {
            if (!resolution.CanServe)
                throw Unresolved(symbol, providerSymbol, from, to, resolution);

            foreach (var segment in segments)
            {
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    if (pages >= pageLimit)
                        throw Reject("The acquisition reached its total page limit before all requested sessions were acquired.", symbol, providerSymbol,
                            from, to, pages, rows.Count, "page-limit");
                    var url = BuildUrl(segment.ProviderSymbol, segment.From, segment.To, cursor);
                    var bodyBytes = await FetchPageAsync(url, symbol, "declarative-bars", ct).ConfigureAwait(false);
                    pages++;
                    bytesReceived += bodyBytes.Length;
                    pageDigests.Add(Sha256Digest.Compute(bodyBytes));
                    if (bytesReceived > MaxAcquisitionBytes)
                        throw Reject("The acquisition exceeded its aggregate response size limit.", symbol, providerSymbol,
                            from, to, pages, rows.Count, "acquisition-byte-limit");

                    if (Bars.ResponseFormat == DeclarativeResponseFormat.Csv)
                    {
                        // CSV pages are presented as JSON rows keyed by field name, so admission is identical.
                        if (!DeclarativeCsv.TryConvert(bodyBytes, Bars.CsvDelimiter, Bars.CsvColumns, MaxAcquisitionRows - rows.Count + 1,
                                out var converted, out var csvError))
                            throw Reject($"Response page {pages} from {Name}: {csvError}", symbol, providerSymbol, from, to, pages, rows.Count);
                        bodyBytes = converted;
                    }

                    JsonDocument document;
                    try
                    {
                        // JsonDocument can defer UTF-8 validation until a mapped field is read.
                        StrictUtf8.GetCharCount(bodyBytes);
                        document = JsonDocument.Parse(bodyBytes, new JsonDocumentOptions { MaxDepth = 64 });
                    }
                    catch (DecoderFallbackException)
                    {
                        throw Reject("The provider response is not valid UTF-8.", symbol, providerSymbol, from, to, pages, rows.Count);
                    }
                    catch (JsonException ex)
                    {
                        throw Reject($"Response page {pages} from {Name} is not valid JSON ({ex.Message}).", symbol, providerSymbol, from, to, pages, rows.Count);
                    }

                    documents.Add(document);
                    if (!Bars.RowsPath.TryRead(document.RootElement, out var rowArray) || rowArray.ValueKind != JsonValueKind.Array)
                        throw Reject($"Response page {pages} from {Name} has no array at '{Bars.RowsPath}'. The provider's response shape no longer matches the definition.",
                            symbol, providerSymbol, from, to, pages, rows.Count);

                    if (rowArray.GetArrayLength() > MaxAcquisitionRows - rows.Count)
                        throw Reject("The acquisition exceeded its aggregate row limit.", symbol, providerSymbol,
                            from, to, pages, rows.Count + rowArray.GetArrayLength(), "acquisition-row-limit");

                    foreach (var row in rowArray.EnumerateArray())
                        rows.Add((rows.Count, row, segment));

                    cursor = null;
                    if (Bars.CursorPath is not null && Bars.CursorPath.TryRead(document.RootElement, out var next))
                    {
                        cursor = next.ValueKind switch
                        {
                            JsonValueKind.Null => null,
                            JsonValueKind.String => next.GetString(),
                            JsonValueKind.Number => next.GetRawText(),
                            _ => throw Reject("The continuation cursor must be a string, number or null.",
                                symbol, providerSymbol, from, to, pages, rows.Count, "invalid-cursor")
                        };
                        if (string.IsNullOrEmpty(cursor))
                            cursor = null;
                    }

                    if (cursor is not null && !seenCursors.Add(cursor))
                        throw Reject("The provider repeated a continuation cursor.", symbol, providerSymbol,
                            from, to, pages, rows.Count, "repeated-cursor");
                } while (cursor is not null);
            }

            var acquisition = Admit(symbol, providerSymbol, from, to, pages, rows, resolution.Unresolved);
            if (acquisition.Bars.Count == 0 && acquisition.HasRefusedRows)
            {
                throw new DeclarativeResponseRejectedException(
                    $"{Name} returned {acquisition.RowsReceived} rows for {symbol} and none could be admitted: " +
                    string.Join(", ", acquisition.Rejections.GroupBy(static r => r.Code).Select(static g => $"{g.Key} x{g.Count()}")),
                    acquisition);
            }

            if (acquisition.Rejections.Count > 0)
                Log.Warning("Declarative provider {Provider} admitted {Admitted} and rejected {Rejected} rows for {Symbol}",
                    Name, acquisition.Bars.Count, acquisition.Rejections.Count, LogSanitizer.Sanitize(symbol));
            // Evidence is attached to this acquisition before anyone observes it, so the returned
            // value states whether its own receipt was retained.
            acquisition = await RetainEvidenceAsync(acquisition, pageDigests).ConfigureAwait(false);
            Publish(acquisition);
            return acquisition;
        }
        catch (DeclarativeResponseRejectedException ex) when (ex.Acquisition is not null)
        {
            // A refused response is evidence too: it explains why this source supplied nothing.
            ex.Acquisition = await RetainEvidenceAsync(ex.Acquisition, pageDigests).ConfigureAwait(false);
            Publish(ex.Acquisition);
            throw;
        }
        catch (Exception ex) when (ClassifyFailure(ex, ct) is { } failure)
        {
            // A failed request is evidence too: health and drift are derived from receipts. The
            // detail is fixed text, never the exception message, which may echo a request URL.
            var acquisition = new DeclarativeBarAcquisition(_provenance, symbol, providerSymbol, from, to, pages, rows.Count, 0,
                _clock.GetUtcNow(), Array.Empty<HistoricalBar>(), [new DeclarativeRowRejection(-1, null, failure.Code, failure.Detail)]);
            acquisition = await RetainEvidenceAsync(acquisition, pageDigests).ConfigureAwait(false);
            ex.Data[typeof(DeclarativeBarAcquisition)] = acquisition;
            Publish(acquisition);
            throw;
        }
        finally
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    /// <summary>
    /// Maps a request failure to a stable receipt code. Caller cancellation is not a provider
    /// failure and is never recorded.
    /// </summary>
    internal static (string Code, string Detail)? ClassifyFailure(Exception ex, CancellationToken ct)
        => ex switch
        {
            DeclarativeResponseRejectedException => null,
            OperationCanceledException when ct.IsCancellationRequested => null,
            UnauthorizedAccessException => (DeclarativeAcquisitionFailureCodes.AuthenticationFailed,
                "The provider refused the instance's credential (401/403)."),
            Meridian.Core.Exceptions.RateLimitException => (DeclarativeAcquisitionFailureCodes.Throttled,
                "The provider throttled the request."),
            Polly.Timeout.TimeoutRejectedException or TimeoutException or OperationCanceledException =>
                (DeclarativeAcquisitionFailureCodes.Timeout, "The request did not complete within the definition's timeout."),
            HttpRequestException http => (DeclarativeAcquisitionFailureCodes.TransportFailed, http.StatusCode is { } status
                ? $"The provider answered HTTP {(int)status}."
                : "The request failed before the provider answered."),
            _ => null
        };

    private async Task<byte[]> FetchPageAsync(string url, string symbol, string dataType, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var response = await ExecuteGetAsync(url, symbol, dataType, ct).ConfigureAwait(false);
            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && !string.Equals(finalUri.Host, _spec.BaseUri.Host, StringComparison.OrdinalIgnoreCase))
                throw new DeclarativeResponseRejectedException($"{Name} response came from '{finalUri.Host}', outside the definition's host.");

            if ((int)response.StatusCode is >= 300 and < 400)
                throw new DeclarativeResponseRejectedException($"{Name} answered with a redirect ({(int)response.StatusCode}); declarative connectors do not follow redirects.");

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw CreateRateLimitException($"{Name} rate limit exceeded (429) for {symbol}", symbol,
                    HttpResponseHandler.ExtractRetryAfter(response), response);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException(
                    $"{Name} rejected its credential ({(int)response.StatusCode}). Check secret reference '{_secretReference ?? "(none)"}' for this instance.");

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"{Name} returned {(int)response.StatusCode} for {symbol}.", null, response.StatusCode);

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > _spec.MaxResponseBytes)
                throw new DeclarativeResponseRejectedException($"{Name} response exceeded {_spec.MaxResponseBytes} bytes.");
            return bytes;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private DeclarativeBarAcquisition Admit(
        string symbol, string providerSymbol, DateOnly? from, DateOnly? to, int pages,
        List<(int Index, JsonElement Row, PresentedSegment Segment)> rows,
        IReadOnlyList<DeclarativeUnresolvedRange> unresolved)
    {
        var rejections = new List<DeclarativeRowRejection>();
        foreach (var range in unresolved)
            rejections.Add(new(-1, range.From, DeclarativeBarAcquisition.UnresolvedInstrumentCode,
                $"No provider identifier for {symbol} from {Describe(range.From)} to {Describe(range.To)}; those sessions were not requested."));
        var candidates = new List<(int Index, HistoricalBar Bar)>();
        foreach (var (index, row, segment) in rows)
        {
            if (!TryReadDate(row, out var date, out var dateError))
            {
                rejections.Add(new(index, null, "invalid-date", dateError));
                continue;
            }

            if ((segment.From.HasValue && date < segment.From.Value) || (segment.To.HasValue && date > segment.To.Value))
                continue; // Outside the request part: not an observation of what was asked for under this identifier.

            if (Bars.SymbolField is not null)
            {
                var rowSymbol = ReadString(row, Bars.SymbolField);
                if (rowSymbol is null)
                {
                    rejections.Add(new(index, date, "missing-field", "The mapped instrument field is absent; the row cannot be attributed."));
                    continue;
                }

                if (!string.Equals(rowSymbol, segment.ProviderSymbol, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(rowSymbol, symbol, StringComparison.OrdinalIgnoreCase))
                {
                    rejections.Add(new(index, date, "instrument-mismatch", $"Row is for '{rowSymbol}', not the requested '{symbol}'."));
                    continue;
                }
            }

            if (Bars.CurrencyField is not null)
            {
                var currency = ReadString(row, Bars.CurrencyField);
                // Case matters: a "GBp" row is in pence and does not match a GBP declaration.
                if (!string.Equals(ProviderCurrencyCodes.Canonicalize(currency), ProviderCurrencyCodes.Canonicalize(_spec.Currency), StringComparison.Ordinal))
                {
                    rejections.Add(new(index, date, "currency-mismatch",
                        $"Row currency '{currency ?? "(absent)"}' differs from the declared {_spec.Currency}."));
                    continue;
                }
            }

            string? fieldError = null;
            var open = ReadDecimal(row, Bars.OpenField, "open", ref fieldError);
            var high = ReadDecimal(row, Bars.HighField, "high", ref fieldError);
            var low = ReadDecimal(row, Bars.LowField, "low", ref fieldError);
            var close = ReadDecimal(row, Bars.CloseField, "close", ref fieldError);
            var volume = ReadDecimal(row, Bars.VolumeField, "volume", ref fieldError);
            if (fieldError is not null)
            {
                rejections.Add(new(index, date, fieldError.StartsWith("missing", StringComparison.Ordinal) ? "missing-field" : "non-numeric", fieldError));
                continue;
            }

            if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
            {
                rejections.Add(new(index, date, "non-positive-price", "Prices must be greater than zero."));
                continue;
            }

            if (low > high || open > high || close > high || open < low || close < low)
            {
                rejections.Add(new(index, date, "ohlc-inconsistent", "Open and close must lie between low and high."));
                continue;
            }

            if (volume < 0 || volume != decimal.Truncate(volume!.Value) || volume > long.MaxValue)
            {
                rejections.Add(new(index, date, "invalid-volume", "Volume must be a non-negative whole number."));
                continue;
            }

            candidates.Add((index, new HistoricalBar(symbol, date, open!.Value, high!.Value, low!.Value, close!.Value,
                (long)volume.Value, Source: Name, PriceBasis: _spec.PriceBasis)));
        }

        var bars = new List<HistoricalBar>();
        var duplicates = 0;
        foreach (var group in candidates.GroupBy(static c => c.Bar.SessionDate).OrderBy(static g => g.Key))
        {
            var first = group.First().Bar;
            if (group.All(c => SameObservation(c.Bar, first)))
            {
                duplicates += group.Count() - 1;
                bars.Add(first);
                continue;
            }

            foreach (var conflicting in group)
                rejections.Add(new(conflicting.Index, group.Key, "conflicting-duplicate",
                    "The provider returned different values for the same session; none is admitted."));
        }

        return new DeclarativeBarAcquisition(_provenance, symbol, providerSymbol, from, to, pages, rows.Count, duplicates,
            _clock.GetUtcNow(), bars, rejections.OrderBy(static r => r.RowIndex).ToArray())
        {
            UnresolvedRanges = unresolved
        };
    }

    private static bool SameObservation(HistoricalBar a, HistoricalBar b)
        => a.Open == b.Open && a.High == b.High && a.Low == b.Low && a.Close == b.Close && a.Volume == b.Volume;

    private bool TryReadDate(JsonElement row, out DateOnly date, out string error)
    {
        date = default;
        error = string.Empty;
        if (!Bars.DateField.TryRead(row, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            error = "The mapped date field is absent.";
            return false;
        }

        if (Bars.TimestampMeaning == DeclarativeTimestampMeaning.SessionDate)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            if (text is not null && DateOnly.TryParseExact(text, Bars.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                return true;
            error = $"Date '{text}' does not match the declared format {Bars.DateFormat}.";
            return false;
        }

        long seconds;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out seconds) ||
            value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
        {
            if (seconds is > -62_135_596_800 and < 253_402_300_800)
            {
                var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(seconds), Bars.ExchangeTimeZone!);
                date = DateOnly.FromDateTime(local.DateTime);
                return true;
            }
        }

        error = "The date field is not a Unix-seconds instant.";
        return false;
    }

    private static string? ReadString(JsonElement row, DeclarativeJsonPath path)
        => path.TryRead(row, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    private static decimal? ReadDecimal(JsonElement row, DeclarativeJsonPath path, string field, ref string? error)
    {
        if (error is not null)
            return null;
        if (!path.TryRead(row, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            error = $"missing {field}: the mapped field is absent or null. Missing values are never treated as zero.";
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            decimal.TryParse(value.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out number))
            return number;

        error = $"{field} is not a number.";
        return null;
    }

    /// <summary>
    /// The map for one acquisition: configured windows plus, when the instance loads them, windows
    /// from the external source (for example Security Master). An ambiguous combination is refused
    /// with evidence rather than reconciled.
    /// </summary>
    private async Task<DeclarativeInstrumentMap> ResolveInstrumentMapAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (combined, diagnostics) = await CombineInstrumentMapAsync(symbol, ct).ConfigureAwait(false);
        if (combined is not null)
            return combined;

        var message = $"{Name} cannot attribute {symbol}: {_windowSource.Name} identifiers conflict with configured windows ({diagnostics[0].Message}). Nothing was requested.";
        var acquisition = new DeclarativeBarAcquisition(_provenance, symbol, "(ambiguous)", from, to, 0, 0, 0,
            _clock.GetUtcNow(), Array.Empty<HistoricalBar>(),
            [new DeclarativeRowRejection(-1, from, diagnostics[0].Code, message)]);
        acquisition = await RetainEvidenceAsync(acquisition, []).ConfigureAwait(false);
        Publish(acquisition);
        throw new DeclarativeResponseRejectedException(message, acquisition);
    }

    /// <summary>
    /// Configured windows plus, when the instance loads them, external windows. Returns null with
    /// diagnostics when the two conflict. Records nothing.
    /// </summary>
    private async Task<(DeclarativeInstrumentMap? Map, IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics)> CombineInstrumentMapAsync(
        string symbol, CancellationToken ct)
    {
        if (_windowSource is null)
            return (_instruments, []);

        var external = await _windowSource.GetWindowsAsync(symbol, [_provenance.InstanceId, _spec.ConnectorId], ct).ConfigureAwait(false);
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        var combined = _instruments.Combine(
            external.Select(w => w with { CanonicalSymbol = symbol }), diagnostics);
        return (combined, diagnostics);
    }

    private sealed record PresentedSegment(string ProviderSymbol, DateOnly? From, DateOnly? To);

    private static string Describe(DateOnly? date)
        => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "(unbounded)";

    /// <summary>
    /// The identifier recorded on evidence: the single provider symbol, or every part as
    /// <c>SYMBOL@from..to</c> joined by ';' when the request spans an identifier change.
    /// </summary>
    private static string DescribeProviderSymbol(IReadOnlyList<PresentedSegment> segments, DeclarativeInstrumentResolution resolution)
        => segments.Count switch
        {
            0 => "(unresolved)",
            1 when resolution.Unresolved.Count == 0 => segments[0].ProviderSymbol,
            _ => string.Join(';', segments.Select(static s => $"{s.ProviderSymbol}@{Describe(s.From)}..{Describe(s.To)}"))
        };

    private DeclarativeResponseRejectedException Unresolved(
        string symbol, string providerSymbol, DateOnly? from, DateOnly? to, DeclarativeInstrumentResolution resolution)
    {
        var message = $"{Name} has no provider identifier for {symbol} on the requested sessions; nothing was requested.";
        var acquisition = new DeclarativeBarAcquisition(_provenance, symbol, providerSymbol, from, to, 0, 0, 0,
            _clock.GetUtcNow(), Array.Empty<HistoricalBar>(),
            resolution.Unresolved.Select(range => new DeclarativeRowRejection(-1, range.From, DeclarativeBarAcquisition.UnresolvedInstrumentCode,
                $"No provider identifier for {symbol} from {Describe(range.From)} to {Describe(range.To)}.")).ToArray())
        { UnresolvedRanges = resolution.Unresolved };
        return new DeclarativeInstrumentUnresolvedException(message, acquisition);
    }

    private string PresentSymbol(string symbol)
    {
        var trimmed = symbol.Trim();
        if (trimmed.Length > 64 || trimmed.All(static c => c == '.') || trimmed.Any(static c => char.IsControl(c) || c is '/' or '\\' or '?' or '#'))
            throw new ArgumentException($"Symbol '{symbol}' cannot be presented to a declarative connector.", nameof(symbol));
        return _spec.SymbolCase switch
        {
            "upper" => trimmed.ToUpperInvariant(),
            "lower" => trimmed.ToLowerInvariant(),
            _ => trimmed
        };
    }

    internal string BuildUrl(string providerSymbol, DateOnly? from, DateOnly? to, string? cursor)
        => BuildUrl(Bars.PathTemplate, Bars.QueryTemplate, Bars.RequestDateFormat, Bars.CursorParameter, providerSymbol, from, to, cursor);

    private string BuildUrl(
        string pathTemplate,
        IReadOnlyList<KeyValuePair<string, string>> queryTemplate,
        string requestDateFormat,
        string? cursorParameter,
        string providerSymbol,
        DateOnly? from,
        DateOnly? to,
        string? cursor)
    {
        var start = (from ?? new DateOnly(1970, 1, 1)).ToString(requestDateFormat, CultureInfo.InvariantCulture);
        var end = (to ?? DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime)).ToString(requestDateFormat, CultureInfo.InvariantCulture);
        string FillRaw(string template) => template
            .Replace("{{symbol}}", providerSymbol, StringComparison.Ordinal)
            .Replace("{{startDate}}", start, StringComparison.Ordinal)
            .Replace("{{endDate}}", end, StringComparison.Ordinal);
        string Fill(string template) => template
            .Replace("{{symbol}}", Uri.EscapeDataString(providerSymbol), StringComparison.Ordinal)
            .Replace("{{startDate}}", Uri.EscapeDataString(start), StringComparison.Ordinal)
            .Replace("{{endDate}}", Uri.EscapeDataString(end), StringComparison.Ordinal);

        var builder = new StringBuilder(_spec.BaseUri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
        builder.Append(Fill(pathTemplate));
        var separator = '?';
        void AppendQuery(string key, string value)
        {
            builder.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(value);
            separator = '&';
        }

        foreach (var (key, value) in queryTemplate)
            // The whole value is encoded, so neither substituted nor literal text can add parameters.
            AppendQuery(key, Uri.EscapeDataString(FillRaw(value)));
        if (cursor is not null)
            AppendQuery(cursorParameter!, Uri.EscapeDataString(cursor));
        if (_spec.AuthenticationType == DeclarativeAuthenticationType.Query && !string.IsNullOrEmpty(_secret))
            AppendQuery(_spec.AuthenticationName!, Uri.EscapeDataString(_secret));

        var url = builder.ToString();
        var uri = new Uri(url, UriKind.Absolute);
        if (!string.Equals(uri.Host, _spec.BaseUri.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != _spec.BaseUri.Port ||
            !uri.AbsolutePath.StartsWith(_spec.BaseUri.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
            throw new InvalidOperationException($"{Name} built a request outside its definition's base address.");
        return url;
    }

    private DeclarativeResponseRejectedException Reject(
        string message, string symbol, string providerSymbol, DateOnly? from, DateOnly? to, int pages, int rows, string code = "malformed-response")
    {
        var acquisition = new DeclarativeBarAcquisition(_provenance, symbol, providerSymbol, from, to, pages, rows, 0,
            _clock.GetUtcNow(), Array.Empty<HistoricalBar>(), [new DeclarativeRowRejection(-1, null, code, message)]);
        return new DeclarativeResponseRejectedException(message, acquisition);
    }

    /// <summary>The acquisition with the outcome of retaining its receipt attached.</summary>
    private async Task<DeclarativeBarAcquisition> RetainEvidenceAsync(DeclarativeBarAcquisition acquisition, IReadOnlyList<string> pageDigests)
    {
        if (_evidence is null)
            return acquisition;
        var receipt = await _evidence.RetainReceiptAsync(acquisition,
            pageDigests.Count == 0 ? null : DeclarativeConnectorEvidence.ComputeResponseDigest(pageDigests), Log).ConfigureAwait(false);
        return acquisition with
        {
            Evidence = receipt is null ? HistoricalEvidenceRetention.Failed : HistoricalEvidenceRetention.Retained,
            ReceiptId = receipt?.ReceiptId
        };
    }

    private void Publish(DeclarativeBarAcquisition acquisition)
    {
        Volatile.Write(ref _lastAcquisition, acquisition);
        try
        {
            AcquisitionCompleted?.Invoke(acquisition);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Declarative provider {Provider} acquisition observer failed", Name);
        }
    }
}
