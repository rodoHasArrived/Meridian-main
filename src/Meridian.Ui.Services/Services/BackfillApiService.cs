using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Integrity;

namespace Meridian.Ui.Services;

/// <summary>
/// Service for managing backfill operations via the core API.
/// </summary>
public sealed class BackfillApiService
{
    private readonly ApiClientService _apiClient;

    // Keep the host URL (including any deployment path) out of the checkpoint file.
    internal ApiEndpointConfiguration Endpoint => _apiClient.Configuration;
    internal static string HostKey(string url) => Sha256Digest.ComputeUtf8(url);
    public string CurrentHostKey => HostKey(Endpoint.BaseUrl);
    public long EndpointRevision => Endpoint.Revision;
    public event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged
    {
        add => _apiClient.ServiceUrlChanged += value;
        remove => _apiClient.ServiceUrlChanged -= value;
    }

    public BackfillApiService() : this(ApiClientService.Instance) { }

    internal BackfillApiService(ApiClientService apiClient)
    {
        _apiClient = apiClient;
    }

    /// <summary>
    /// Gets the list of available backfill providers.
    /// </summary>
    public async Task<List<BackfillProviderInfo>> GetProvidersAsync(CancellationToken ct = default)
    {
        var result = (await _apiClient.GetCompleteResponseAsync<List<BackfillProviderInfo>>(UiApiRoutes.BackfillProviders, ct)
            .ConfigureAwait(false)).DataOrLoggedNull("Get backfill providers");
        return result ?? new List<BackfillProviderInfo>();
    }

    public Task<ApiResponse<List<BackfillProviderInfo>>> GetRequestProvidersAsync(CancellationToken ct = default) =>
        _apiClient.GetCompleteResponseAsync<List<BackfillProviderInfo>>($"{UiApiRoutes.BackfillProviders}?includeRoutes=true", ct);

    /// <summary>
    /// Gets the last backfill operation status.
    /// </summary>
    public async Task<BackfillResultDto?> GetLastStatusAsync(CancellationToken ct = default)
    {
        return (await GetLastStatusResponseAsync(ct).ConfigureAwait(false)).DataOrLoggedNull("Get last backfill status");
    }

    public Task<ApiResponse<BackfillResultDto>> GetLastStatusResponseAsync(CancellationToken ct = default) =>
        _apiClient.GetCompleteResponseAsync<BackfillResultDto>(UiApiRoutes.BackfillStatus, ct);

    /// <summary>
    /// Gets the typed live provider/fallback progress snapshot for the current or latest run.
    /// </summary>
    public async Task<BackfillRunProgressResponse?> GetProgressAsync(CancellationToken ct = default) =>
        (await _apiClient.GetCompleteResponseAsync<BackfillRunProgressResponse>(UiApiRoutes.BackfillProgress, ct).ConfigureAwait(false)).DataOrLoggedNull("Get backfill progress");

    /// <summary>Inspect the proposed range with the host without starting a download or queuing work.</summary>
    public async Task<BackfillRequestPreview> PreviewAsync(
        string provider, string[] symbols, DateTime from, DateTime to, string granularity, bool resume,
        CancellationToken ct = default)
    {
        var endpoint = Endpoint;
        var request = new Meridian.Contracts.Api.BackfillRequest
        {
            Provider = provider,
            Symbols = symbols.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            From = from.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
            To = to.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
            Granularity = granularity,
            ResumeFromCheckpoint = resume
        };
        var response = await _apiClient.PostAtEndpointOnceAsync<BackfillRequestPreview.Response>(
            endpoint, UiApiRoutes.BackfillRunPreview, request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (Endpoint != endpoint)
            return BackfillRequestPreview.Unavailable("The service changed. Review the selected connection.");
        if (!response.Success)
            return BackfillRequestPreview.Unavailable(response.StatusCode switch
            {
                401 or 403 => "Sign in and check backfill permissions to preview this request.",
                400 => "This request could not be planned. Check the provider, interval and dates.",
                _ => "Preview unavailable. Check the workstation service."
            });
        return BackfillRequestPreview.Present(request, response.Data);
    }

    /// <summary>
    /// Runs a backfill operation for the specified symbols.
    /// </summary>
    public Task<BackfillResultDto?> RunBackfillAsync(
        string provider,
        string[] symbols,
        string? from,
        string? to,
        string granularity = "Daily",
        CancellationToken ct = default) =>
        RunBackfillAsync(provider, symbols, from, to, granularity, resumeFromCheckpoint: false, ct);

    public Task<BackfillResultDto?> RunBackfillAsync(
        string provider,
        string[] symbols,
        string? from,
        string? to,
        string granularity,
        bool resumeFromCheckpoint,
        CancellationToken ct = default) =>
        RunAtHostAsync(Endpoint, provider, symbols, from, to, granularity, resumeFromCheckpoint, ct);

    internal async Task<BackfillResultDto?> RunAtHostAsync(
        ApiEndpointConfiguration endpoint, string provider, string[] symbols, string? from, string? to,
        string granularity, bool resumeFromCheckpoint, CancellationToken ct)
    {
        var request = new Meridian.Contracts.Api.BackfillRequest
        {
            Provider = provider,
            Symbols = symbols,
            From = from,
            To = to,
            Granularity = granularity,
            ResumeFromCheckpoint = resumeFromCheckpoint
        };

        var response = await _apiClient.PostAtEndpointOnceAsync<BackfillResultDto>(
            endpoint, UiApiRoutes.BackfillRun, request, ct).ConfigureAwait(false);

        if (response.Success)
        {
            return response.Data;
        }

        return new BackfillResultDto
        {
            Success = false,
            Error = BackfillResultEvidence.SafeDiagnostic(response.ErrorMessage) ?? "Backfill request failed"
        };
    }

    /// <summary>
    /// Checks the health of backfill providers.
    /// </summary>
    public async Task<BackfillHealthResponse?> CheckProviderHealthAsync(CancellationToken ct = default)
    {
        return (await _apiClient.GetWithResponseAsync<BackfillHealthResponse>(UiApiRoutes.BackfillHealth, ct).ConfigureAwait(false)).DataOrLoggedNull("Check backfill provider health");
    }

    // Match the immediate gap-fill route's default provider. Only the typed run
    // route accepts ResumeFromCheckpoint and can honor a request for missing bars.
    internal const string QuickFillProvider = "stooq";

    internal static (DateTime From, DateTime To) QuickFillRange(int lookbackDays)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookbackDays);
        var to = DateTime.UtcNow.Date;
        return (to.AddDays(1 - lookbackDays), to);
    }

    /// <summary>
    /// Compatibility projection for callers of the daily quick-fill preset.
    /// The synchronous operation supplies neither scheduling priority nor an execution ID.
    /// Return no confirmation if the submitted scope or coverage cannot be established.
    /// </summary>
    public async Task<BackfillExecutionResponse?> RunGapFillAsync(
        string[] symbols,
        int lookbackDays = 30,
        string priority = "High",
        CancellationToken ct = default)
    {
        var range = QuickFillRange(lookbackDays);
        var requested = symbols.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = await RunBackfillAsync(QuickFillProvider, requested,
            range.From.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
            range.To.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
            "Daily", resumeFromCheckpoint: true, ct).ConfigureAwait(false);
        if (result?.StartedUtc is not { } started || !BackfillResultEvidence.HasPassedHostChecks(result) ||
            !string.Equals(result.Provider, QuickFillProvider, StringComparison.OrdinalIgnoreCase) ||
            result.From != DateOnly.FromDateTime(range.From) || result.To != DateOnly.FromDateTime(range.To) ||
            !requested.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(result.Symbols!))
            return null;

        return new BackfillExecutionResponse
        {
            Status = "Completed",
            StartedAt = started.UtcDateTime,
            Symbols = requested
        };
    }

    /// <summary>
    /// Gets available backfill presets.
    /// </summary>
    public async Task<List<BackfillPreset>> GetPresetsAsync(CancellationToken ct = default)
    {
        var result = (await _apiClient.GetWithResponseAsync<List<BackfillPreset>>(UiApiRoutes.BackfillPresets, ct).ConfigureAwait(false)).DataOrLoggedNull("Get backfill presets");
        return result ?? new List<BackfillPreset>();
    }

    /// <summary>
    /// Gets backfill execution history.
    /// </summary>
    public async Task<List<BackfillExecution>> GetExecutionHistoryAsync(int limit = 50, CancellationToken ct = default)
    {
        var result = await GetExecutionHistoryResponseAsync(limit, ct);
        return result?.Executions.ToList() ?? new List<BackfillExecution>();
    }

    /// <summary>
    /// Gets the governed execution-history envelope, including typed remediation SLA evidence.
    /// </summary>
    public async Task<BackfillExecutionHistoryResponse?> GetExecutionHistoryResponseAsync(
        int limit = 50,
        CancellationToken ct = default) =>
        (await _apiClient.GetCompleteResponseAsync<BackfillExecutionHistoryResponse>(
            UiApiRoutes.WithQuery(UiApiRoutes.BackfillExecutions, $"limit={limit}"), ct).ConfigureAwait(false)).DataOrLoggedNull("Get backfill execution history");

    /// <summary>
    /// Gets backfill statistics.
    /// </summary>
    public async Task<BackfillStatistics?> GetStatisticsAsync(int? hours = null, CancellationToken ct = default)
    {
        var route = hours.HasValue
            ? UiApiRoutes.WithQuery(UiApiRoutes.BackfillStatistics, $"hours={hours.Value}")
            : UiApiRoutes.BackfillStatistics;

        return (await _apiClient.GetWithResponseAsync<BackfillStatistics>(route, ct).ConfigureAwait(false)).DataOrLoggedNull("Get backfill statistics");
    }

    /// <summary>
    /// Gets real gap analysis for a symbol from the quality monitoring service.
    /// Returns null when the backend is unreachable or has no data for the symbol.
    /// </summary>
    public async Task<SymbolGapAnalysisDto?> GetSymbolGapAnalysisAsync(
        string symbol,
        string? date = null,
        CancellationToken ct = default)
    {
        var route = UiApiRoutes.WithParam(UiApiRoutes.QualityGapsBySymbol, "symbol", symbol);
        if (date != null)
            route = UiApiRoutes.WithQuery(route, $"date={Uri.EscapeDataString(date)}");

        return (await _apiClient.GetWithResponseAsync<SymbolGapAnalysisDto>(route, ct).ConfigureAwait(false)).DataOrLoggedNull("Get symbol gap analysis");
    }
}

/// <summary>
/// Minimal DTO for deserializing the /api/quality/gaps/{symbol} response.
/// Only the fields used by the gap analysis UI are mapped here.
/// </summary>
public sealed class SymbolGapAnalysisDto
{
    public string Symbol { get; set; } = "";
    public int TotalGaps { get; set; }
    /// <summary>0–100 percentage of trading time with data present.</summary>
    public double DataAvailabilityPercent { get; set; }
}
