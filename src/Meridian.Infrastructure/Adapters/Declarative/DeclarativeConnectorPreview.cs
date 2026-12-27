using System.Net;
using System.Text;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.ReferenceRates;
using Meridian.Core.Config;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Declarative;

/// <summary>A connector definition plus sample provider responses to preview offline.</summary>
/// <param name="Definition">Connector definition JSON.</param>
/// <param name="Symbol">Canonical symbol the preview requests bars for.</param>
/// <param name="From">First requested session, when bounded.</param>
/// <param name="To">Last requested session, when bounded.</param>
/// <param name="SamplePages">
/// Response bodies served, in order, to the requests the connector makes (one per page). They are
/// pasted by the operator; nothing is fetched from the provider.
/// </param>
/// <param name="Currencies">
/// Currencies to preview exchange-rate fixings for, instead of bars for <paramref name="Symbol"/>.
/// Both window dates are then required.
/// </param>
public sealed record DeclarativeConnectorPreviewRequest(
    string? Definition,
    string? Symbol,
    DateOnly? From,
    DateOnly? To,
    IReadOnlyList<string>? SamplePages,
    IReadOnlyList<string>? Currencies = null,
    string? RateSeries = null);

/// <summary>A request the connector would send, with any credential replaced by <c>***</c>.</summary>
public sealed record DeclarativePreviewRequestLine(int Page, string Url, bool CredentialAttached);

/// <summary>
/// What the production admission pipeline did with sample responses: the requests it built, the
/// bars it admitted and every refusal with its stable reason code.
/// </summary>
/// <param name="Valid">Whether the definition is valid; when false only <paramref name="Diagnostics"/> is meaningful.</param>
/// <param name="Diagnostics">Definition or request problems.</param>
/// <param name="ConnectorId">Provider type.</param>
/// <param name="DefinitionRevision">Content revision of the definition previewed.</param>
/// <param name="PriceBasis">Declared basis of admitted bars.</param>
/// <param name="Currency">Declared currency of admitted bars.</param>
/// <param name="Outcome">Acquisition outcome, as a receipt would record it.</param>
/// <param name="Error">Why the acquisition admitted nothing, when it did not.</param>
/// <param name="Requests">Requests built, in order.</param>
/// <param name="RowsReceived">Rows read from the sample pages.</param>
/// <param name="DuplicateRowsCollapsed">Identical duplicate rows collapsed.</param>
/// <param name="Bars">Admitted bars (at most <see cref="DeclarativeConnectorPreview.MaxBarsReturned"/>).</param>
/// <param name="BarsOmitted">Admitted bars not returned because of the cap.</param>
/// <param name="RejectionsByCode">Refusals per reason code.</param>
/// <param name="Rejections">Refused rows (at most <see cref="DeclarativeConnectorEvidence.MaxRejectionSamples"/>).</param>
/// <param name="UnusedSamplePages">Sample pages the connector never requested (pagination stopped earlier).</param>
/// <param name="FxFixings">Admitted exchange-rate fixings, when the preview asked for currencies.</param>
/// <param name="RateFixings">Admitted interest-rate fixings, when the preview asked for a rate series.</param>
public sealed record DeclarativeConnectorPreviewResult(
    bool Valid,
    IReadOnlyList<DeclarativeConnectorDiagnostic> Diagnostics,
    string? ConnectorId = null,
    string? DefinitionRevision = null,
    string? PriceBasis = null,
    string? Currency = null,
    string? Outcome = null,
    string? Error = null,
    IReadOnlyList<DeclarativePreviewRequestLine>? Requests = null,
    int RowsReceived = 0,
    int DuplicateRowsCollapsed = 0,
    IReadOnlyList<HistoricalBar>? Bars = null,
    int BarsOmitted = 0,
    IReadOnlyDictionary<string, int>? RejectionsByCode = null,
    IReadOnlyList<DeclarativeRejectionSample>? Rejections = null,
    int UnusedSamplePages = 0,
    ReferenceFxFixingBatch? FxFixings = null,
    DeclarativeRateFixingBatch? RateFixings = null);

/// <summary>
/// Runs a definition against operator-supplied sample responses through the same
/// <see cref="DeclarativeHistoricalDataProvider"/> that serves backfill, with an in-memory
/// transport. It is the authoring loop of a connector: see what would be requested, admitted and
/// refused before anything is registered.
/// </summary>
/// <remarks>
/// A preview contacts no network, reads no secret (a placeholder that is never sent anywhere stands
/// in for the credential), retains no evidence and registers nothing. The definition must pass the
/// same validation as a registered one, including the public-HTTPS network policy, so a preview
/// cannot be used to approve a definition that registration would refuse.
/// </remarks>
public static class DeclarativeConnectorPreview
{
    /// <summary>Sample pages accepted per preview.</summary>
    public const int MaxSamplePages = 10;

    /// <summary>Admitted bars returned per preview.</summary>
    public const int MaxBarsReturned = 500;

    /// <summary>Instance identity used for previews; never registered.</summary>
    public const string PreviewInstanceId = "connector-preview";

    private const string PlaceholderSecret = "preview-placeholder-credential";

    /// <summary>Runs the preview.</summary>
    public static async Task<DeclarativeConnectorPreviewResult> RunAsync(
        DeclarativeConnectorPreviewRequest request, TimeProvider? timeProvider = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<DeclarativeConnectorDiagnostic>();
        if (string.IsNullOrWhiteSpace(request.Definition))
            problems.Add(new("definition", "required", "Supply the connector definition JSON."));
        var previewsFixings = request.Currencies is { Count: > 0 };
        var previewsRates = !string.IsNullOrWhiteSpace(request.RateSeries);
        if (previewsFixings && previewsRates)
            problems.Add(new("rateSeries", "ambiguous-preview", "Preview currencies or a rate series, not both."));
        if ((previewsFixings || previewsRates) && (request.From is null || request.To is null))
            problems.Add(new("from", "required", "Supply both window dates to preview fixings."));
        if (string.IsNullOrWhiteSpace(request.Symbol) && !previewsFixings && !previewsRates)
            problems.Add(new("symbol", "required", "Supply the symbol to preview."));
        if (request.From is { } f && request.To is { } t && f > t)
            problems.Add(new("from", "invalid-range", "from must not be after to."));
        var pages = request.SamplePages ?? [];
        if (pages.Count == 0)
            problems.Add(new("samplePages", "required", "Supply at least one sample response page."));
        else if (pages.Count > MaxSamplePages)
            problems.Add(new("samplePages", "too-many-pages", $"At most {MaxSamplePages} sample pages can be previewed."));
        if (problems.Count > 0)
            return new(false, problems);

        var transport = new SampleTransport(pages);
        using var runtime = new DeclarativeConnectorRuntime(
            new PlaceholderSecretResolver(), _ => transport, timeProvider: timeProvider, enableResilience: false);
        var report = runtime.Discover(
            [new DeclarativeConnectorInstanceConfig(PreviewInstanceId, "connector-preview.json", Enabled: true)],
            _ => request.Definition!);
        if (report.Instances.Count == 0)
            return new(false, report.Failures.SelectMany(static x => x.Diagnostics).ToArray());

        var descriptor = report.Instances[0];
        var spec = descriptor.Spec;
        if (previewsRates && spec.RateFixings is null)
            return new(false, [new("rateSeries", "capability-not-declared", "The definition declares no rateFixings.")],
                spec.ConnectorId, spec.Revision);
        if (!previewsRates && (previewsFixings ? spec.FxFixings is null : spec.HistoricalBars is null))
            return new(false, [previewsFixings
                ? new("currencies", "capability-not-declared", "The definition declares no fxFixings. Preview it with a symbol.")
                : new("symbol", "capability-not-declared", "The definition declares no historicalBars. Preview its fixings with currencies.")],
                spec.ConnectorId, spec.Revision);
        using var provider = runtime.Activate(descriptor, out var failure);
        if (provider is null)
            return new(false, failure?.Diagnostics ?? [], spec.ConnectorId, spec.Revision);

        string? error = null;
        if (previewsRates)
        {
            DeclarativeRateFixingBatch? rates = null;
            try
            {
                rates = await provider.GetRateFixingsAsync(request.RateSeries!, request.From!.Value, request.To!.Value, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error = ex is ArgumentException ? ex.Message : Redact(ex.Message);
            }

            return new(true, [], spec.ConnectorId, spec.Revision, null, rates?.Observations.FirstOrDefault()?.Currency,
                rates is null ? "rejected" : rates.Observations.Count == 0 ? "empty" : "complete", error, transport.Lines,
                UnusedSamplePages: Math.Max(0, pages.Count - transport.Served), RateFixings: rates);
        }

        if (previewsFixings)
        {
            ReferenceFxFixingBatch? batch = null;
            try
            {
                batch = await provider.GetFxFixingsAsync(request.Currencies!, request.From!.Value, request.To!.Value, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error = Redact(ex.Message);
            }

            return new(true, [], spec.ConnectorId, spec.Revision, null, spec.FxFixings!.BaseCurrency,
                batch is null ? "rejected" : batch.Fixings.Count == 0 ? "empty" : "complete", error, transport.Lines,
                UnusedSamplePages: Math.Max(0, pages.Count - transport.Served), FxFixings: batch);
        }

        DeclarativeBarAcquisition? acquisition;
        try
        {
            acquisition = await provider.AcquireAsync(request.Symbol!, request.From, request.To, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The provider publishes evidence for every refusal or failure before throwing.
            acquisition = DeclarativeResponseRejectedException.EvidenceFor(ex);
            error = ex is ArgumentException ? ex.Message : Redact(ex.Message);
            if (acquisition is null)
                return new(true, [new("symbol", "request-refused", error)], spec.ConnectorId, spec.Revision,
                    spec.PriceBasis.ToString(), spec.Currency, "rejected", error, transport.Lines);
        }

        var receipt = DeclarativeEvidenceRecorder.ToReceipt(acquisition!, null);
        var bars = acquisition!.Bars;
        return new(true, [], spec.ConnectorId, spec.Revision, spec.PriceBasis.ToString(), spec.Currency,
            receipt.Outcome, error, transport.Lines, acquisition.RowsReceived, acquisition.DuplicateRowsCollapsed,
            bars.Take(MaxBarsReturned).ToArray(), Math.Max(0, bars.Count - MaxBarsReturned),
            receipt.RejectionsByCode, receipt.RejectionSamples, Math.Max(0, pages.Count - transport.Served));
    }

    private static string Redact(string text) => text.Replace(PlaceholderSecret, "***", StringComparison.Ordinal);

    private sealed class PlaceholderSecretResolver : IDeclarativeConnectorSecretResolver
    {
        public string? Resolve(string secretReference) => PlaceholderSecret;

        public string Describe(string secretReference) => "(preview: no secret is read)";
    }

    /// <summary>Serves sample pages in request order and records each request. Never opens a socket.</summary>
    private sealed class SampleTransport(IReadOnlyList<string> pages) : HttpMessageHandler
    {
        private readonly List<DeclarativePreviewRequestLine> _lines = [];
        private int _served;

        public int Served => Volatile.Read(ref _served);

        public IReadOnlyList<DeclarativePreviewRequestLine> Lines
        {
            get
            {
                lock (_lines)
                    return _lines.ToArray();
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _served) - 1;
            var url = Redact(request.RequestUri?.ToString() ?? string.Empty);
            var credential = request.Headers.Authorization is not null ||
                             request.Headers.Any(static h => h.Value.Any(static v => v.Contains(PlaceholderSecret, StringComparison.Ordinal))) ||
                             (request.RequestUri?.ToString().Contains(PlaceholderSecret, StringComparison.Ordinal) ?? false);
            lock (_lines)
                _lines.Add(new(index + 1, url, credential));

            if (index >= pages.Count)
            {
                Interlocked.Exchange(ref _served, pages.Count);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    RequestMessage = request,
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(pages[index], Encoding.UTF8, "application/json")
            });
        }
    }
}
