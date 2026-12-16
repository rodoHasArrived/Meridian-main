using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Margin;

/// <summary>What the margin workspace can currently show.</summary>
public enum MarginControlLoadState
{
    NotLoaded,
    Loading,
    Ready,
    Empty,
    PermissionDenied,
    Unavailable
}

/// <summary>Outcome of one certification attempt as the operator should read it.</summary>
public enum MarginCertificationOutcome
{
    Certified,
    NotSent,
    Refused,
    NoteRejected,
    PermissionDenied,
    NotFound,
    Failed
}

/// <summary>Result of <see cref="MarginControlWorkspace.CertifyAsync"/>.</summary>
public sealed record MarginCertificationAttempt(MarginCertificationOutcome Outcome, string Message);

/// <summary>
/// One provider account as the desktop shows it. Every figure comes from the server's
/// <see cref="MarginControlAccountDto"/>; a figure the provider did not report reads
/// "Not reported" and is never shown as zero.
/// </summary>
public sealed record MarginAccountRow(
    string Key,
    string ProviderId,
    string AccountId,
    string Title,
    string AsOfText,
    string Currency,
    string MarginRegime,
    string RiskLevel,
    string SnapshotPhase,
    string CertificationState,
    string EquityText,
    string CashText,
    string BuyingPowerText,
    string ProviderInitialText,
    string ProviderMaintenanceText,
    string ProviderExcessText,
    string ShadowModelName,
    string ShadowInitialText,
    string ShadowMaintenanceText,
    string ShadowExcessText,
    string MaintenanceVarianceText,
    string ActivityCompleteText,
    string RestrictionsText,
    string EvidencePath,
    bool CanCertify,
    string ReadinessCode,
    string ReadinessHeadline,
    string ReadinessReason,
    string ReadinessNextStep,
    string CertificationSummary,
    IReadOnlyList<MarginPositionRow> Positions,
    MarginBorrowSummary Borrow);

/// <summary>
/// Provider-reported securities borrow for one account. Every figure is the provider's own; an
/// unreported cost is never shown as zero and mixed currencies are not totalled.
/// </summary>
public sealed record MarginBorrowSummary(
    bool HasBorrowSection,
    string BorrowRowsText,
    string DailyCostText,
    string CollateralText,
    string ShortsWithoutBorrowText,
    IReadOnlyList<MarginBorrowRecallRow> Recalls);

/// <summary>A recalled, scheduled-recall or unavailable borrow.</summary>
public sealed record MarginBorrowRecallRow(string Label, string Symbol, string QuantityText, string Status, string RecallDateText);

/// <summary>One position contribution to the diagnostic shadow requirement.</summary>
public sealed record MarginPositionRow(
    string Symbol,
    string SecurityText,
    string QuantityText,
    string MarketValueText,
    string ShadowInitialText,
    string ShadowMaintenanceText,
    string BorrowText);

/// <summary>One provider's accounts in one reported currency.</summary>
public sealed record MarginPrimeRow(
    string ProviderId,
    string CurrencyText,
    int AccountCount,
    string TotalEquityText,
    string ProviderMaintenanceText,
    string ProviderExcessText,
    int CriticalAccountCount);

/// <summary>A server alert, unchanged except for display order (the server's).</summary>
public sealed record MarginAlertRow(
    string Severity,
    string ProviderId,
    string AccountId,
    string Code,
    string Message,
    string SuggestedAction);

/// <summary>
/// Desktop presentation of the Margin Control Center over the shared workstation routes.
/// <para>
/// Provider-reported margin and restrictions are authoritative; Meridian's shadow figures are
/// diagnostic. The workspace formats what the server returns and never recomputes provider
/// totals, shadow margin or certification readiness: whether a snapshot may be certified comes
/// from <see cref="MarginControlAccountDto.CertificationReadiness"/>, and the server re-checks it
/// when the certification is submitted.
/// </para>
/// </summary>
public sealed class MarginControlWorkspace(IWorkstationMarginControlApiClient client)
{
    public const string NotReported = "Not reported";
    public const string NotComparable = "Not comparable";

    private readonly IWorkstationMarginControlApiClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public MarginControlLoadState State { get; private set; } = MarginControlLoadState.NotLoaded;

    /// <summary>The operator-facing statement for the current state.</summary>
    public string StatusMessage { get; private set; } = "Margin evidence has not been loaded.";

    public MarginControlCenterDto? Center { get; private set; }

    public IReadOnlyList<MarginAccountRow> Accounts { get; private set; } = [];

    public IReadOnlyList<MarginPrimeRow> Primes { get; private set; } = [];

    public IReadOnlyList<MarginAlertRow> Alerts { get; private set; } = [];

    public string AuthorityNote => Center?.AuthorityNote ?? string.Empty;

    public string NextAction => Center?.NextAction ?? string.Empty;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        State = MarginControlLoadState.Loading;
        StatusMessage = "Loading retained margin evidence…";
        var response = await _client.GetCenterAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (!response.Success || response.Data is null)
        {
            // Keep no stale rows: a failed reload must not leave the previous snapshot looking current.
            Clear();
            (State, StatusMessage) = response.StatusCode switch
            {
                401 or 403 => (MarginControlLoadState.PermissionDenied,
                    "You do not have permission to view margin evidence for this tenant and company."),
                501 => (MarginControlLoadState.Unavailable,
                    "Statement connector services are not registered on this server, so no margin evidence is available."),
                _ => (MarginControlLoadState.Unavailable, response.IsConnectionError
                    ? "The workstation service is unreachable. Margin evidence was not loaded."
                    : $"Margin evidence could not be loaded: {Describe(response.ErrorMessage, response.StatusCode)}")
            };
            return;
        }

        Apply(response.Data);
    }

    /// <summary>
    /// Submits an end-of-day certification for the account's exact snapshot. Nothing is sent when
    /// the server did not publish the snapshot as certifiable or the note is blank. After any
    /// response that may have changed retained state, or that reports the snapshot changed, the
    /// workspace reloads so the operator sees the current server decision.
    /// </summary>
    public async Task<MarginCertificationAttempt> CertifyAsync(string accountKey, string? note, CancellationToken ct = default)
    {
        var account = Center?.Accounts.FirstOrDefault(item => KeyOf(item) == accountKey);
        if (account is null)
            return new(MarginCertificationOutcome.NotSent, "That account is no longer in the loaded margin evidence. Reload and select it again.");

        var readiness = account.CertificationReadiness;
        if (readiness is null)
        {
            return new(MarginCertificationOutcome.NotSent,
                "This server does not publish certification readiness, so the desktop will not certify. Use the browser workstation or update the server.");
        }

        if (!readiness.CanCertify)
            return new(MarginCertificationOutcome.NotSent, readiness.Reason);

        if (string.IsNullOrWhiteSpace(note))
            return new(MarginCertificationOutcome.NotSent, "Enter a certification note describing the evidence you reviewed.");

        var request = new MarginCertificationRequestDto(
            account.ProviderId, account.AccountId, account.AsOf, account.EvidencePath, note.Trim());
        var response = await _client.CertifyAsync(request, ct).ConfigureAwait(false);

        if (response.Success && response.Data is not null)
        {
            await LoadAsync(ct).ConfigureAwait(false);
            var result = response.Data;
            return new(MarginCertificationOutcome.Certified,
                $"Certified {result.ProviderId} · {result.AccountId} as of {FormatTimestamp(result.AsOf)} by {result.CertifiedBy}.");
        }

        var reason = Describe(response.ErrorMessage, response.StatusCode);
        switch (response.StatusCode)
        {
            case 400:
                return new(MarginCertificationOutcome.NoteRejected, $"The server rejected the note: {reason}");
            case 401 or 403:
                return new(MarginCertificationOutcome.PermissionDenied,
                    "You do not have permission to certify margin snapshots. Nothing was certified.");
            case 404:
                await LoadAsync(ct).ConfigureAwait(false);
                return new(MarginCertificationOutcome.NotFound,
                    "The snapshot is no longer visible to you. The margin evidence was reloaded; nothing was certified.");
            case 409:
                await LoadAsync(ct).ConfigureAwait(false);
                return new(MarginCertificationOutcome.Refused,
                    $"The server refused the certification: {reason} The margin evidence was reloaded.");
            default:
                // The outcome of a request that never got a status is unknown; reload so the
                // operator sees whether a certification was retained rather than assuming it was not.
                if (response.IsConnectionError || response.StatusCode == 0)
                {
                    await LoadAsync(ct).ConfigureAwait(false);
                    return new(MarginCertificationOutcome.Failed,
                        $"The certification response was not received ({reason}). Check the account's certification state after reload before trying again.");
                }

                return new(MarginCertificationOutcome.Failed, $"Certification failed: {reason}");
        }
    }

    public static string KeyOf(MarginControlAccountDto account)
        => $"{account.ProviderId}\u001f{account.AccountId}".ToUpperInvariant();

    /// <summary>
    /// Formats an amount with its ISO code and every reported decimal place (at least two), so a
    /// three-decimal currency or a sub-cent provider figure is not rounded away. A missing amount
    /// reads <see cref="NotReported"/>; a missing currency is stated rather than guessed.
    /// </summary>
    public static string FormatAmount(decimal? value, string? currency)
    {
        if (value is not { } amount)
            return NotReported;
        var code = currency?.Trim();
        if (string.IsNullOrEmpty(code))
            return "Currency not reported";
        if (string.Equals(code, MarginPositionCurrencies.Mixed, StringComparison.OrdinalIgnoreCase))
            return "Mixed currencies (not totalled)";
        return $"{code.ToUpperInvariant()} {amount.ToString("#,##0.00##########", CultureInfo.InvariantCulture)}";
    }

    public static string FormatQuantity(decimal value)
        => value.ToString("#,##0.##########", CultureInfo.InvariantCulture);

    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private void Apply(MarginControlCenterDto center)
    {
        Center = center;
        var accounts = center.Accounts ?? [];
        Accounts = accounts.Select(ToRow).ToArray();
        Primes = (center.PrimeSummaries ?? []).Select(ToPrimeRow).ToArray();
        Alerts = (center.Alerts ?? [])
            .Select(static alert => new MarginAlertRow(alert.Severity, alert.ProviderId, alert.AccountId, alert.Code, alert.Message, alert.SuggestedAction))
            .ToArray();

        if (accounts.Count == 0)
        {
            State = MarginControlLoadState.Empty;
            StatusMessage = "No retained margin evidence is visible. " + center.NextAction;
            return;
        }

        State = MarginControlLoadState.Ready;
        var ready = center.CertificationReadyAccountCount;
        StatusMessage = $"{accounts.Count} account(s) across {center.ProviderCount} provider(s) as of {FormatTimestamp(center.GeneratedAtUtc)}; "
            + $"{center.EndOfDayCertificationCandidateCount} awaiting end-of-day certification, {ready} ready to certify.";
    }

    private void Clear()
    {
        Center = null;
        Accounts = [];
        Primes = [];
        Alerts = [];
    }

    private static MarginAccountRow ToRow(MarginControlAccountDto account)
    {
        var currency = account.Currency;
        var readiness = account.CertificationReadiness;
        var (headline, reason, nextStep) = readiness switch
        {
            null => ("Readiness not published",
                "This server does not publish certification readiness for the snapshot.",
                "Use the browser workstation or update the server before certifying."),
            { CanCertify: true } => ("Ready to certify", readiness.Reason, readiness.NextStep),
            { Code: MarginCertificationReadinessCodes.AlreadyCertified } => ("Certified", readiness.Reason, readiness.NextStep),
            _ => ($"Not ready to certify · {BlockLabel(readiness.Code)}", readiness.Reason, readiness.NextStep)
        };

        return new MarginAccountRow(
            Key: KeyOf(account),
            ProviderId: account.ProviderId,
            AccountId: account.AccountId,
            Title: $"{account.ProviderId} · {account.AccountId}",
            AsOfText: FormatTimestamp(account.AsOf),
            Currency: string.IsNullOrWhiteSpace(currency) ? "Currency not reported" : currency.Trim().ToUpperInvariant(),
            MarginRegime: account.MarginRegime,
            RiskLevel: account.RiskLevel,
            SnapshotPhase: account.SnapshotPhase,
            CertificationState: account.CertificationState,
            // Cash, equity and buying power are non-nullable on the contract: the provider snapshot always carries them.
            EquityText: FormatAmount(account.Equity, currency),
            CashText: FormatAmount(account.Cash, currency),
            BuyingPowerText: FormatAmount(account.BuyingPower, currency),
            ProviderInitialText: FormatAmount(account.ProviderInitialMargin, currency),
            ProviderMaintenanceText: FormatAmount(account.ProviderMaintenanceMargin, currency),
            ProviderExcessText: FormatAmount(account.ProviderExcessLiquidity, currency),
            ShadowModelName: account.ShadowModelName,
            ShadowInitialText: FormatAmount(account.ShadowInitialMargin, currency),
            ShadowMaintenanceText: FormatAmount(account.ShadowMaintenanceMargin, currency),
            ShadowExcessText: FormatAmount(account.ShadowExcessLiquidity, currency),
            // Variance needs both the provider's and the shadow maintenance figure; without either it is not a zero difference.
            MaintenanceVarianceText: account.MaintenanceVariance is null ? NotComparable : FormatAmount(account.MaintenanceVariance, currency),
            ActivityCompleteText: account.ActivityComplete switch { null => NotReported, true => "Complete", false => "Incomplete" },
            RestrictionsText: account.Restrictions is { Count: > 0 } restrictions ? string.Join("; ", restrictions) : "None reported",
            EvidencePath: account.EvidencePath,
            CanCertify: readiness?.CanCertify == true,
            ReadinessCode: readiness?.Code ?? string.Empty,
            ReadinessHeadline: headline,
            ReadinessReason: reason,
            ReadinessNextStep: nextStep,
            CertificationSummary: account.CertifiedBy is null
                ? "Not certified"
                : $"Certified by {account.CertifiedBy}"
                  + (account.CertifiedAtUtc is { } at ? $" at {FormatTimestamp(at)}" : string.Empty)
                  + (string.IsNullOrWhiteSpace(account.CertificationNote) ? string.Empty : $" · {account.CertificationNote}"),
            Positions: (account.PositionContributions ?? []).Select(position => ToPositionRow(position, currency)).ToArray(),
            Borrow: ToBorrow(account.BorrowFinancing));
    }

    internal static MarginBorrowSummary ToBorrow(MarginBorrowFinancingDto? borrow)
    {
        if (borrow is null)
            return new MarginBorrowSummary(false, "No short or borrow evidence", NotReported, NotReported, "None", []);

        string Amount(decimal? value)
        {
            if (!borrow.ProviderReportsBorrows)
                return "Not in evidence";
            if (string.Equals(borrow.Currency, MarginPositionCurrencies.Mixed, StringComparison.OrdinalIgnoreCase))
                return "Mixed currencies (not totalled)";
            return value is null ? "Not fully reported" : FormatAmount(value, borrow.Currency);
        }

        return new MarginBorrowSummary(
            HasBorrowSection: true,
            BorrowRowsText: borrow.ProviderReportsBorrows
                ? borrow.BorrowPositionCount.ToString(CultureInfo.InvariantCulture)
                    + (borrow.UnpricedBorrowCount > 0 ? $" ({borrow.UnpricedBorrowCount} without a reported cost)" : string.Empty)
                : "Not in evidence",
            DailyCostText: Amount(borrow.ReportedDailyBorrowCost),
            CollateralText: Amount(borrow.ReportedBorrowCollateral),
            ShortsWithoutBorrowText: borrow.ShortSymbolsWithoutBorrow is { Count: > 0 } shorts ? string.Join(", ", shorts) : "None",
            Recalls: (borrow.RecallsAndUnavailable ?? [])
                .Select(static recall => new MarginBorrowRecallRow(
                    recall.Urgency switch
                    {
                        "Due" => "Recall due",
                        "Upcoming" => "Recall scheduled",
                        _ => "Borrow unavailable"
                    },
                    recall.Symbol,
                    FormatQuantity(recall.Quantity),
                    recall.Status,
                    recall.RecallDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? NotReported))
                .ToArray());
    }

    private static MarginPositionRow ToPositionRow(MarginPositionContributionDto position, string accountCurrency)
    {
        // A position reported in another currency is not presented in the account currency.
        var currency = position.Currency ?? accountCurrency;
        return new MarginPositionRow(
            Symbol: position.Symbol,
            SecurityText: position.SecurityId ?? "Unresolved provider symbol",
            QuantityText: FormatQuantity(position.Quantity),
            MarketValueText: FormatAmount(position.MarketValue, currency),
            ShadowInitialText: FormatAmount(position.ShadowInitialMargin, currency),
            ShadowMaintenanceText: FormatAmount(position.ShadowMaintenanceMargin, currency),
            BorrowText: position.BorrowStatus is null
                ? NotReported
                : position.BorrowRate is { } rate
                    ? $"{position.BorrowStatus} · {rate.ToString("0.####", CultureInfo.InvariantCulture)}%"
                    : position.BorrowStatus);
    }

    private static MarginPrimeRow ToPrimeRow(MarginControlPrimeSummaryDto prime)
    {
        // The server leaves totals null for an unrecognised currency and for any incomplete sum.
        var currencyText = prime.Currency ?? "Unrecognised currency (not totalled)";
        return new MarginPrimeRow(
            ProviderId: prime.ProviderId,
            CurrencyText: currencyText,
            AccountCount: prime.AccountCount,
            TotalEquityText: prime.Currency is null ? NotComparable : FormatAmount(prime.TotalEquity, prime.Currency),
            ProviderMaintenanceText: prime.Currency is null ? NotComparable : FormatTotal(prime.ProviderMaintenanceMargin, prime.Currency),
            ProviderExcessText: prime.Currency is null ? NotComparable : FormatTotal(prime.ProviderExcessLiquidity, prime.Currency),
            CriticalAccountCount: prime.CriticalAccountCount);
    }

    private static string FormatTotal(decimal? value, string currency)
        => value is null ? "Not fully reported" : FormatAmount(value, currency);

    private static string BlockLabel(string code) => code switch
    {
        MarginCertificationReadinessCodes.IntradayProvisional => "intraday snapshot",
        MarginCertificationReadinessCodes.StaleEvidence => "stale evidence",
        MarginCertificationReadinessCodes.IncompleteActivity => "provider activity incomplete",
        MarginCertificationReadinessCodes.CriticalProviderCondition => "critical provider condition",
        _ => code
    };

    /// <summary>
    /// The shared client returns an error response body verbatim. The margin routes answer
    /// <c>{ "error": "…" }</c> for refusals and a validation problem for a rejected note, so the
    /// operator is shown that sentence rather than the JSON around it.
    /// </summary>
    internal static string Describe(string? errorMessage, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
            return statusCode == 0 ? "no response" : $"HTTP {statusCode}";

        var text = errorMessage.Trim();
        if (!text.StartsWith('{'))
            return text;

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    if (field.Value.ValueKind == JsonValueKind.Array
                        && field.Value.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first)
                        return first.GetString()!;
                }
            }

            foreach (var name in new[] { "error", "detail", "title" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString()!;
            }
        }
        catch (JsonException)
        {
        }

        return text;
    }
}
