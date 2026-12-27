using System.Globalization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Margin;

/// <summary>Load state shared by the margin analysis panels.</summary>
public enum MarginPanelState
{
    NotLoaded,
    Loading,
    Ready,
    Empty,
    Invalid,
    PermissionDenied,
    Unavailable
}

/// <summary>Provider-reported financing for one account in one reported currency.</summary>
public sealed record FinancingCostRow(
    string Account,
    string Currency,
    string MarginInterestText,
    string BorrowFeesText,
    string CreditInterestText,
    string BorrowRebatesText,
    string ChargedNetText,
    string AccruedNotChargedText,
    string UnclassifiedText,
    string EventCountText,
    string PeriodText);

/// <summary>A provider borrow fee compared with the daily cost the same provider reported for the position.</summary>
public sealed record FinancingBorrowFeeRow(
    string Account,
    string Symbol,
    string Status,
    string ReportedDailyCostText,
    string LatestFeeText,
    string VarianceText);

/// <summary>
/// Desktop presentation of provider-reported financing charges over the shared
/// <c>/api/workstation/reconciliation/financing-costs</c> route. Every figure is the broker's own:
/// nothing is accrued, estimated or posted here, and currencies are never combined.
/// </summary>
public sealed class MarginFinancingCostWorkspace(IWorkstationMarginControlApiClient client)
{
    private readonly IWorkstationMarginControlApiClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public MarginPanelState State { get; private set; } = MarginPanelState.NotLoaded;

    public string StatusMessage { get; private set; } = "Financing costs have not been loaded.";

    public string AuthorityNote { get; private set; } = string.Empty;

    public IReadOnlyList<FinancingCostRow> Rows { get; private set; } = [];

    public IReadOnlyList<FinancingCostRow> CurrencyTotals { get; private set; } = [];

    public IReadOnlyList<FinancingBorrowFeeRow> BorrowFeeChecks { get; private set; } = [];

    public IReadOnlyList<string> Notes { get; private set; } = [];

    /// <summary>Loads charges between two inclusive dates; blank text asks for the server's default range.</summary>
    public async Task LoadAsync(string? fromText, string? toText, CancellationToken ct = default)
    {
        if (!TryParseDate(fromText, out var from) || !TryParseDate(toText, out var to))
        {
            Clear(MarginPanelState.Invalid, "Write dates as yyyy-MM-dd, or leave them blank for the server's default range.");
            return;
        }

        if (from is { } start && to is { } end && start > end)
        {
            Clear(MarginPanelState.Invalid, "The start date must not be after the end date.");
            return;
        }

        State = MarginPanelState.Loading;
        StatusMessage = "Loading provider financing charges…";
        var response = await _client.GetFinancingCostsAsync(from, to, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            Clear(FailureState(response), FailureMessage(response, "Financing costs"));
            return;
        }

        var center = response.Data;
        AuthorityNote = center.AuthorityNote ?? string.Empty;
        Rows = (center.Accounts ?? [])
            .SelectMany(account => (account.Currencies ?? []).Select(currency => ToRow($"{account.ProviderId} · {account.AccountId}", currency)))
            .ToArray();
        CurrencyTotals = (center.CurrencyTotals ?? [])
            .Select(static total => new FinancingCostRow(
                $"{total.AccountCount} account(s)",
                total.Currency ?? "Currency not reported",
                Amount(total.MarginInterest, total.Currency),
                Amount(total.BorrowFees, total.Currency),
                Amount(total.CreditInterest, total.Currency),
                Amount(total.BorrowRebates, total.Currency),
                Amount(total.ChargedNet, total.Currency),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty))
            .ToArray();
        BorrowFeeChecks = (center.Accounts ?? [])
            .SelectMany(account => (account.BorrowFeeChecks ?? []).Select(check => new FinancingBorrowFeeRow(
                $"{account.ProviderId} · {account.AccountId}",
                check.Symbol,
                check.Status,
                Amount(check.ReportedDailyCost, check.Currency),
                check.LatestDailyFee is null
                    ? MarginControlWorkspace.NotReported
                    : Amount(check.LatestDailyFee, check.Currency) + (check.LatestFeeDate is { } date ? $" on {date:yyyy-MM-dd}" : string.Empty),
                check.Variance is null ? MarginControlWorkspace.NotComparable : Amount(check.Variance, check.Currency))))
            .ToArray();
        Notes = (center.Accounts ?? [])
            .SelectMany(account => (account.Notes ?? []).Select(note => $"{account.ProviderId} · {account.AccountId}: {note}"))
            .ToArray();

        var range = center.FromDate is null && center.ToDate is null
            ? "the server's default range"
            : $"{center.FromDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "the first retained event"} to {center.ToDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "the latest retained event"}";
        if (Rows.Count == 0)
        {
            State = MarginPanelState.Empty;
            StatusMessage = $"No provider financing charges were retained for {range}. " + center.NextAction;
            return;
        }

        State = MarginPanelState.Ready;
        StatusMessage = $"{center.AccountCount} account(s), {center.EvidenceFileCount} statement file(s), {range}."
            + (center.DuplicateEventsSuppressed > 0 ? $" {center.DuplicateEventsSuppressed} duplicate event(s) counted once." : string.Empty)
            + (center.UnattributedEventCount > 0 ? $" {center.UnattributedEventCount} event(s) could not be attributed to an account." : string.Empty);
    }

    private static FinancingCostRow ToRow(string account, FinancingCostCurrencyDto currency)
    {
        var code = currency.Currency;
        var events = currency.ChargedEventCount.ToString(CultureInfo.InvariantCulture) + " charged";
        if (currency.AccruedEventCount > 0)
            events += $", {currency.AccruedEventCount} accrued";
        if (currency.UnclassifiedEventCount > 0)
            events += $", {currency.UnclassifiedEventCount} unclassified";
        return new FinancingCostRow(
            account,
            code ?? "Currency not reported",
            Amount(currency.MarginInterest, code),
            Amount(currency.BorrowFees, code),
            Amount(currency.CreditInterest, code),
            Amount(currency.BorrowRebates, code),
            Amount(currency.ChargedNet, code),
            Amount(currency.AccruedNotCharged, code),
            Amount(currency.UnclassifiedBasis, code),
            events,
            currency.FirstEventDate is null
                ? "No dated events"
                : $"{currency.FirstEventDate:yyyy-MM-dd} to {currency.LastEventDate:yyyy-MM-dd}");
    }

    private static string Amount(decimal? value, string? currency)
        => value is null ? MarginControlWorkspace.NotReported : MarginControlWorkspace.FormatAmount(value, currency ?? string.Empty);

    private void Clear(MarginPanelState state, string message)
    {
        State = state;
        StatusMessage = message;
        AuthorityNote = string.Empty;
        Rows = [];
        CurrencyTotals = [];
        BorrowFeeChecks = [];
        Notes = [];
    }

    internal static bool TryParseDate(string? text, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        value = parsed;
        return true;
    }

    internal static MarginPanelState FailureState<T>(ApiResponse<T> response) where T : class => response.StatusCode switch
    {
        400 => MarginPanelState.Invalid,
        401 or 403 => MarginPanelState.PermissionDenied,
        _ => MarginPanelState.Unavailable
    };

    internal static string FailureMessage<T>(ApiResponse<T> response, string subject) where T : class => response.StatusCode switch
    {
        400 => $"The server rejected the request: {MarginControlWorkspace.Describe(response.ErrorMessage, response.StatusCode)}",
        401 or 403 => $"You do not have permission to view {subject.ToLowerInvariant()} for this tenant and company.",
        501 => "Statement connector services are not registered on this server.",
        _ => response.IsConnectionError
            ? $"The workstation service is unreachable. {subject} were not loaded."
            : $"{subject} could not be loaded: {MarginControlWorkspace.Describe(response.ErrorMessage, response.StatusCode)}"
    };
}

/// <summary>One account's modeled outcome under the stress scenario.</summary>
public sealed record MarginStressResultRow(
    string Account,
    string Currency,
    string Coverage,
    string BaselineEquityText,
    string StressedEquityText,
    string EquityChangeText,
    string StressedHeadroomText,
    string BreachText,
    string IncrementalFinancingText,
    string HeadroomAfterFinancingText,
    string MoveToZeroHeadroomText,
    string NotModeledText,
    string WarningsText);

/// <summary>A retained stress run, listed read-only.</summary>
public sealed record MarginStressRunRow(
    string RunId,
    string ExecutedText,
    string ExecutedBy,
    string ScenarioNames,
    int AccountCount,
    int ModeledBreachCount,
    string Note);

/// <summary>
/// Desktop hypothetical margin stress over the shared stress route. One scenario at a time: a
/// uniform price change, optional financing rates and a horizon, applied to the latest retained
/// account snapshots. Results are model output, never balances or broker requirements. The desktop
/// always sends <c>Retain = false</c>, so a desktop run writes no evidence; retained runs are listed
/// read-only and are created and verified in the browser workstation.
/// </summary>
public sealed class MarginStressWorkspace(IWorkstationMarginControlApiClient client)
{
    private readonly IWorkstationMarginControlApiClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public MarginPanelState State { get; private set; } = MarginPanelState.NotLoaded;

    public string StatusMessage { get; private set; } = "Enter a scenario and run it against the retained account snapshots.";

    public IReadOnlyList<MarginStressResultRow> Results { get; private set; } = [];

    public IReadOnlyList<string> Limitations { get; private set; } = [];

    public string AuthorityNote { get; private set; } = string.Empty;

    public IReadOnlyList<MarginStressRunRow> RetainedRuns { get; private set; } = [];

    public string RetainedRunsMessage { get; private set; } = "Retained stress runs have not been loaded.";

    /// <summary>
    /// Validates the scenario as the browser does and returns the request, or the problems with it.
    /// Blank optional rates stay unset rather than becoming zero.
    /// </summary>
    public static (MarginStressRunRequestDto? Request, IReadOnlyList<string> Errors) BuildRequest(
        string? name, string? priceChangePercent, string? baseRatePercent, string? stressedRatePercent, string? horizonDays)
    {
        var errors = new List<string>();
        var label = string.IsNullOrWhiteSpace(name) ? "The scenario" : name.Trim();
        if (string.IsNullOrWhiteSpace(name))
            errors.Add("The scenario needs a name.");

        decimal? Number(string? text, string what, bool required)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                if (required)
                    errors.Add($"{label}: {what} is required.");
                return null;
            }

            if (!decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            {
                errors.Add($"{label}: {what} must be a number.");
                return null;
            }

            return value;
        }

        var priceChange = Number(priceChangePercent, "price change", required: true);
        if (priceChange <= -100m)
            errors.Add($"{label}: a price cannot fall 100% or more.");
        var baseRate = Number(baseRatePercent, "base financing rate", required: false);
        var stressedRate = Number(stressedRatePercent, "stressed financing rate", required: false);
        var horizon = Number(horizonDays, "horizon days", required: true);
        if (horizon is { } days && (days < 1m || decimal.Truncate(days) != days))
            errors.Add($"{label}: horizon days must be a whole number of at least 1.");

        if (errors.Count > 0)
            return (null, errors);

        var scenario = new MarginStressScenarioDto(
            Name: name!.Trim(),
            EquityPriceChangePercent: priceChange!.Value,
            SymbolShocks: [],
            BaseFinancingRatePercent: baseRate,
            StressedFinancingRatePercent: stressedRate,
            HorizonDays: (int)horizon!.Value,
            DayCountBasis: 360);
        return (new MarginStressRunRequestDto(Scenarios: [scenario], Retain: false), errors);
    }

    public async Task RunAsync(
        string? name, string? priceChangePercent, string? baseRatePercent, string? stressedRatePercent, string? horizonDays,
        CancellationToken ct = default)
    {
        var (request, errors) = BuildRequest(name, priceChangePercent, baseRatePercent, stressedRatePercent, horizonDays);
        if (request is null)
        {
            ClearResults(MarginPanelState.Invalid, string.Join(" ", errors));
            return;
        }

        State = MarginPanelState.Loading;
        StatusMessage = "Running the hypothetical scenario…";
        var response = await _client.RunStressAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            ClearResults(MarginFinancingCostWorkspace.FailureState(response), MarginFinancingCostWorkspace.FailureMessage(response, "Stress results"));
            return;
        }

        var run = response.Data;
        var scenario = run.Scenarios?.FirstOrDefault();
        AuthorityNote = run.AuthorityNote ?? string.Empty;
        Limitations = run.Limitations ?? [];
        Results = (scenario?.Accounts ?? []).Select(ToRow).ToArray();
        if (Results.Count == 0)
        {
            State = MarginPanelState.Empty;
            StatusMessage = "No retained account snapshot is visible to stress.";
            return;
        }

        State = MarginPanelState.Ready;
        var breaches = Results.Count(static row => row.BreachText == "Modeled breach");
        StatusMessage = $"Hypothetical: {scenario!.Scenario.Name} on {Results.Count} account(s) with model {run.ModelVersion}; "
            + $"{breaches} modeled breach(es). Not retained.";
    }

    public async Task LoadRetainedRunsAsync(CancellationToken ct = default)
    {
        var response = await _client.ListStressRunsAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!response.Success || response.Data is null)
        {
            RetainedRuns = [];
            RetainedRunsMessage = MarginFinancingCostWorkspace.FailureMessage(response, "Retained stress runs");
            return;
        }

        RetainedRuns = response.Data
            .Select(static run => new MarginStressRunRow(
                run.RunId,
                MarginControlWorkspace.FormatTimestamp(run.ExecutedAtUtc),
                run.ExecutedBy ?? "Not recorded",
                string.Join(", ", run.ScenarioNames ?? []),
                run.AccountCount,
                run.ModeledBreachCount,
                run.Note ?? string.Empty))
            .ToArray();
        RetainedRunsMessage = RetainedRuns.Count == 0
            ? "No stress runs are retained yet. Retain and verify runs in the browser workstation."
            : $"{RetainedRuns.Count} retained run(s). Open and verify them in the browser workstation.";
    }

    private static MarginStressResultRow ToRow(MarginStressAccountResultDto account)
    {
        var currency = account.Currency;
        string Money(decimal? value) => value is null ? MarginControlWorkspace.NotComparable : MarginControlWorkspace.FormatAmount(value, currency);
        var change = Money(account.EquityChange)
            + (account.EquityChangePercent is { } percent ? $" ({percent.ToString("0.##", CultureInfo.InvariantCulture)}%)" : string.Empty);
        return new MarginStressResultRow(
            Account: $"{account.ProviderId} · {account.AccountId}",
            Currency: string.IsNullOrWhiteSpace(currency) ? "Currency not reported" : currency,
            Coverage: account.Coverage,
            BaselineEquityText: Money(account.BaselineEquity),
            StressedEquityText: Money(account.StressedEquity),
            EquityChangeText: change,
            StressedHeadroomText: Money(account.StressedModeledHeadroom),
            BreachText: account.ModeledBreach switch { true => "Modeled breach", false => "No modeled breach", null => "Not modeled" },
            IncrementalFinancingText: Money(account.IncrementalFinancingCost),
            HeadroomAfterFinancingText: Money(account.StressedHeadroomAfterFinancing),
            MoveToZeroHeadroomText: account.UniformPriceChangeToZeroHeadroomPercent is { } move
                ? $"{move.ToString("0.##", CultureInfo.InvariantCulture)}%"
                : account.ReverseStressStatus,
            NotModeledText: account.NotModeledPositionCount == 0
                ? "None"
                : $"{account.NotModeledPositionCount} position(s), {MarginControlWorkspace.FormatAmount(account.NotModeledMarketValue, currency)}",
            WarningsText: account.Warnings is { Count: > 0 } warnings ? string.Join(" ", warnings) : string.Empty);
    }

    private void ClearResults(MarginPanelState state, string message)
    {
        State = state;
        StatusMessage = message;
        Results = [];
        Limitations = [];
        AuthorityNote = string.Empty;
    }
}
