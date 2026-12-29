using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>A certified closing capital balance used as the residual value of a capital account.</summary>
/// <param name="Amount">Closing Partners' Capital for the account at <paramref name="AsOf"/>.</param>
/// <param name="Currency">Currency of <paramref name="Amount"/>.</param>
/// <param name="AsOf">The certified run's cutoff date.</param>
/// <param name="Source">Provenance label, for example <c>certified-partners-capital:{runId}</c>.</param>
public sealed record PrivateCapitalResidualValue(decimal Amount, string Currency, DateOnly AsOf, string Source);

/// <summary>
/// Since-inception private-capital performance (paid-in, distributions, DPI, RVPI, TVPI, and the net
/// money-weighted return) for investor capital accounts and for the fund's limited partners. The
/// money-weighted figure comes from the shared return kernel (<see cref="ReturnMeasurement"/>); this
/// class only decides which subledger entries are external flows and what the residual value is.
/// See <see cref="PrivateCapitalPerformanceDto"/> for the stated methodology.
/// </summary>
public static class PrivateCapitalPerformanceCalculator
{
    /// <summary>Source label on the money-weighted figure.</summary>
    public const string ReturnSource = "private-capital-subledger+certified-partners-capital";

    private const int MultipleDecimals = 4;

    public const string PaidInKind = "PaidIn";
    public const string DistributionKind = "Distribution";

    /// <summary>Measures one capital account from its subledger entries and an optional certified residual.</summary>
    /// <param name="asOf">
    /// The measurement date when there is no residual. With a residual, its as-of date is used and flows
    /// after it are excluded, so flows and value describe the same date.
    /// </param>
    public static PrivateCapitalPerformanceDto MeasureInvestor(
        string capitalAccountId,
        string? investorId,
        string currency,
        IEnumerable<PrivateCapitalCapitalAccountSubledgerEntryDto> entries,
        PrivateCapitalResidualValue? residual,
        DateOnly? asOf = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capitalAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        ArgumentNullException.ThrowIfNull(entries);

        var reasons = new List<string>();
        var reviewRequired = false;
        var flows = new List<PrivateCapitalPerformanceFlowDto>();
        var excluded = new List<PrivateCapitalPerformanceExclusionDto>();
        var cutoff = residual?.AsOf ?? asOf;

        if (residual is not null && !SameCurrency(residual.Currency, currency))
        {
            reasons.Add($"The certified residual is in {residual.Currency}, not the account currency {currency}; it is not used.");
            residual = null;
            reviewRequired = true;
        }

        foreach (var entry in entries
            .OrderBy(static e => e.EffectiveDate)
            .ThenBy(static e => e.SubledgerEntryId, StringComparer.Ordinal))
        {
            if (entry.ApprovalState is ManualJournalEntryStatusDto.Rejected
                or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked)
            {
                excluded.Add(Exclude(entry, $"Journal is {entry.ApprovalState}; the flow does not stand."));
                continue;
            }

            if (cutoff is { } date && entry.EffectiveDate > date)
            {
                excluded.Add(Exclude(entry, $"Dated after the measurement date {date:yyyy-MM-dd}."));
                continue;
            }

            if (!SameCurrency(entry.Currency, currency))
            {
                excluded.Add(Exclude(entry, $"In {entry.Currency}, not {currency}; amounts in different currencies are never summed."));
                reviewRequired = true;
                reasons.Add($"Entry {entry.SubledgerEntryId} is in {entry.Currency}; measure that currency separately.");
                continue;
            }

            string? kind = entry.EntryType switch
            {
                ManualJournalEntryTypeDto.CapitalCall or ManualJournalEntryTypeDto.Subscription => PaidInKind,
                ManualJournalEntryTypeDto.Distribution or ManualJournalEntryTypeDto.Redemption => DistributionKind,
                _ => null
            };

            if (entry.EntryType == ManualJournalEntryTypeDto.ManagementFee)
            {
                excluded.Add(Exclude(entry, "Management fee charged to the capital account: part of the net return, not an external flow."));
                continue;
            }

            if (entry.EntryType == ManualJournalEntryTypeDto.LpTransfer)
            {
                excluded.Add(Exclude(entry, "LP transfer: no declared convention for transferred interests."));
                reviewRequired = true;
                reasons.Add($"LP transfer {entry.SubledgerEntryId} needs a declared transfer convention before performance can be reported.");
                continue;
            }

            if (kind is null)
            {
                excluded.Add(Exclude(entry, $"Entry type {entry.EntryType} is not a capital flow."));
                continue;
            }

            if (entry.GrossAmount < 0m)
            {
                excluded.Add(Exclude(entry, "Negative gross amount; the direction of the flow is ambiguous."));
                reviewRequired = true;
                reasons.Add($"Entry {entry.SubledgerEntryId} has a negative gross amount and cannot be classified.");
                continue;
            }

            var isPosted = entry.IsPosted || entry.ApprovalState is ManualJournalEntryStatusDto.Posted
                or ManualJournalEntryStatusDto.CloseLocked;
            flows.Add(new PrivateCapitalPerformanceFlowDto(
                entry.EffectiveDate, kind, entry.GrossAmount, entry.FundEventType, entry.SubledgerEntryId,
                entry.CapitalAccountId, isPosted));
        }

        return Build(
            PrivateCapitalPerformanceDto.InvestorScope, capitalAccountId, investorId, currency,
            flows, excluded, residual, cutoff, reasons, reviewRequired);
    }

    /// <summary>
    /// Aggregates investor figures of one currency into the fund's LP-level figures. The residual is the
    /// sum of every account's certified residual only when every account has one at the same date;
    /// otherwise it is missing, never a partial sum.
    /// </summary>
    public static IReadOnlyList<PrivateCapitalPerformanceDto> MeasureFund(IEnumerable<PrivateCapitalPerformanceDto> investors)
    {
        ArgumentNullException.ThrowIfNull(investors);

        return investors
            .Where(static p => p.Scope == PrivateCapitalPerformanceDto.InvestorScope)
            .GroupBy(static p => p.Currency.ToUpperInvariant(), StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var accounts = group.ToArray();
                var reasons = new List<string>();
                var reviewRequired = accounts.Any(static a => a.Status == nameof(ReturnFigureStatus.ReviewRequired));
                if (reviewRequired)
                    reasons.Add("At least one investor account is review-required; see its reasons.");

                var asOfDates = accounts.Select(static a => a.AsOf).Distinct().ToArray();
                PrivateCapitalResidualValue? residual = null;
                var missing = accounts.Where(static a => a.ResidualValue is null)
                    .Select(static a => a.CapitalAccountId ?? "")
                    .ToArray();
                if (missing.Length > 0)
                {
                    reasons.Add($"No certified residual for {string.Join(", ", missing)}; the fund residual is missing, not a partial sum.");
                }
                else if (asOfDates.Length != 1 || asOfDates[0] is null)
                {
                    reasons.Add("Investor residuals are certified at different dates; the fund residual is not summed.");
                    reviewRequired = true;
                }
                else
                {
                    var sources = accounts.Select(static a => a.ResidualValueSource).Distinct(StringComparer.Ordinal).ToArray();
                    residual = new PrivateCapitalResidualValue(
                        accounts.Sum(static a => a.ResidualValue!.Value), group.Key, asOfDates[0]!.Value,
                        sources.Length == 1 ? sources[0] ?? "" : string.Join("; ", sources));
                }

                var cutoff = residual?.AsOf ?? accounts.Max(static a => a.AsOf);
                var flows = accounts.SelectMany(static a => a.Flows)
                    .Where(f => cutoff is null || f.Date <= cutoff)
                    .ToList();
                var excluded = accounts.SelectMany(static a => a.ExcludedEntries).ToList();

                return Build(
                    PrivateCapitalPerformanceDto.FundScope, null, null, accounts[0].Currency,
                    flows, excluded, residual, cutoff, reasons, reviewRequired);
            })
            .ToArray();
    }

    /// <summary>
    /// Adds investor and fund performance to a capital-account workbench. Residual values come only
    /// from the certified Partners' Capital <c>Closing</c> rows already attached to the workbench.
    /// </summary>
    public static CapitalAccountWorkbenchDto Attach(CapitalAccountWorkbenchDto workbench, DateOnly? certifiedAsOf)
    {
        ArgumentNullException.ThrowIfNull(workbench);

        // Certified rows are keyed by investor. An investor with more than one capital account in a currency
        // cannot be matched to one closing row, and sharing it would count the residual twice at fund level.
        var sharedInvestorKeys = workbench.InvestorAccounts
            .Where(static a => a.InvestorId is not null)
            .GroupBy(static a => $"{a.InvestorId!.Trim().ToUpperInvariant()}|{a.Currency.Trim().ToUpperInvariant()}", StringComparer.Ordinal)
            .Where(static g => g.Count() > 1)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var accounts = workbench.InvestorAccounts
            .Select(account => account with
            {
                Performance = MeasureAccount(account, workbench.CertifiedCapitalRunId, certifiedAsOf,
                    account.InvestorId is not null && sharedInvestorKeys.Contains(
                        $"{account.InvestorId.Trim().ToUpperInvariant()}|{account.Currency.Trim().ToUpperInvariant()}"))
            })
            .ToArray();

        return workbench with
        {
            InvestorAccounts = accounts,
            FundPerformance = MeasureFund(accounts.Select(static a => a.Performance!))
        };
    }

    private static PrivateCapitalPerformanceDto MeasureAccount(
        CapitalAccountWorkbenchInvestorAccountDto account, string? runId, DateOnly? certifiedAsOf, bool investorHasSeveralAccounts)
    {
        string? residualReason = null;
        var residual = investorHasSeveralAccounts
            ? null
            : ResolveResidual(account, runId, certifiedAsOf, out residualReason);
        if (investorHasSeveralAccounts && runId is not null)
            residualReason = "The investor has more than one capital account in this currency; certified closing capital is per investor, so no account uses it.";
        var measured = MeasureInvestor(account.CapitalAccountId, account.InvestorId, account.Currency,
            account.SubledgerEntries, residual);
        return residualReason is null ? measured : measured with { Reasons = [.. measured.Reasons, residualReason] };
    }

    private static PrivateCapitalResidualValue? ResolveResidual(
        CapitalAccountWorkbenchInvestorAccountDto account,
        string? runId,
        DateOnly? certifiedAsOf,
        out string? reason)
    {
        reason = null;
        if (runId is null || certifiedAsOf is null || account.CertifiedCapitalAmounts is not { Count: > 0 } amounts)
            return null;

        var closing = amounts
            .Where(a => a.StatementRow is { Measure: "Closing", ComparisonPeriodId: null }
                && SameCurrency(a.Currency, account.Currency))
            .ToArray();
        if (closing.Length == 1)
            return new PrivateCapitalResidualValue(closing[0].Amount, closing[0].Currency, certifiedAsOf.Value,
                $"certified-partners-capital:{runId}");

        reason = closing.Length == 0
            ? $"Certified run {runId} has no {account.Currency} closing capital row for this investor."
            : $"Certified run {runId} has {closing.Length} {account.Currency} closing capital rows for this investor; none is chosen.";
        return null;
    }

    private static PrivateCapitalPerformanceDto Build(
        string scope,
        string? capitalAccountId,
        string? investorId,
        string currency,
        IReadOnlyList<PrivateCapitalPerformanceFlowDto> flows,
        IReadOnlyList<PrivateCapitalPerformanceExclusionDto> excluded,
        PrivateCapitalResidualValue? residual,
        DateOnly? cutoff,
        List<string> reasons,
        bool reviewRequired)
    {
        var ordered = flows
            .OrderBy(static f => f.Date)
            .ThenBy(static f => f.CapitalAccountId, StringComparer.Ordinal)
            .ThenBy(static f => f.SubledgerEntryId, StringComparer.Ordinal)
            .ToArray();
        var paidIn = ordered.Where(static f => f.Kind == PaidInKind).Sum(static f => f.Amount);
        var distributed = ordered.Where(static f => f.Kind == DistributionKind).Sum(static f => f.Amount);
        var inception = ordered.Where(static f => f.Kind == PaidInKind).Select(static f => (DateOnly?)f.Date).FirstOrDefault();
        var asOf = residual?.AsOf ?? cutoff ?? ordered.Select(static f => (DateOnly?)f.Date).LastOrDefault();
        var proForma = ordered.Any(static f => !f.IsPosted);
        if (inception is { } firstPaidIn && ordered.Any(f => f.Kind == DistributionKind && f.Date < firstPaidIn))
        {
            reasons.Add("A distribution is dated before the first paid-in capital; the inception date is not defensible.");
            reviewRequired = true;
        }

        decimal? dpi = null, rvpi = null, tvpi = null;
        if (paidIn > 0m)
        {
            dpi = Round(distributed / paidIn);
            if (residual is not null)
            {
                rvpi = Round(residual.Amount / paidIn);
                tvpi = Round((distributed + residual.Amount) / paidIn);
            }
        }
        else
        {
            reasons.Add("No paid-in capital on or before the measurement date; multiples are undefined.");
        }

        if (residual is null)
            reasons.Add("No released certified closing capital: residual value, RVPI, TVPI, and the net return are missing, not zero.");

        if (proForma)
            reasons.Add("Pro-forma: at least one flow is not yet posted to the ledger.");

        PerformanceReturnFigureDto? netReturn = null;
        if (residual is not null && inception is { } start && paidIn > 0m)
        {
            netReturn = MeasureNetReturn(currency, ordered, residual, start);
            if (netReturn.Status == nameof(ReturnFigureStatus.ReviewRequired))
                reviewRequired = true;
        }

        var status = reviewRequired
            ? nameof(ReturnFigureStatus.ReviewRequired)
            : proForma ? nameof(ReturnFigureStatus.ProForma) : nameof(ReturnFigureStatus.Reported);

        return new PrivateCapitalPerformanceDto(
            scope, capitalAccountId, investorId, currency, inception, asOf, paidIn, distributed,
            residual?.Amount, residual?.Source, dpi, rvpi, tvpi, netReturn, status,
            reasons.Distinct(StringComparer.Ordinal).ToArray(), ordered, excluded);
    }

    /// <summary>
    /// The inception date is the opening valuation point: its end-of-day value is the net capital that
    /// changed hands that day, so no return accrues before money is invested. Later flows are external
    /// flows (+ paid in, − distributed) and the certified residual is the closing valuation.
    /// </summary>
    private static PerformanceReturnFigureDto MeasureNetReturn(
        string currency,
        IReadOnlyList<PrivateCapitalPerformanceFlowDto> flows,
        PrivateCapitalResidualValue residual,
        DateOnly inception)
    {
        static decimal Signed(PrivateCapitalPerformanceFlowDto f) => f.Kind == PaidInKind ? f.Amount : -f.Amount;
        static ReturnInputBasis Basis(bool posted) => posted ? ReturnInputBasis.Posted : ReturnInputBasis.ProForma;

        var opening = flows.Where(f => f.Date == inception).ToArray();
        var points = new[]
        {
            new ReturnValuationPoint(inception, opening.Sum(Signed), currency, Basis(opening.All(static f => f.IsPosted))),
            new ReturnValuationPoint(residual.AsOf, residual.Amount, currency, ReturnInputBasis.Posted)
        };
        var external = flows
            .Where(f => f.Date > inception)
            .Select(f => new ReturnExternalFlow(f.Date, Signed(f), currency, Basis(f.IsPosted)))
            .ToArray();

        return PerformanceReturnFigures.ToDto(ReturnMeasurement.moneyWeighted(currency, points, external), ReturnSource);
    }

    private static decimal Round(decimal value) => Math.Round(value, MultipleDecimals, MidpointRounding.AwayFromZero);

    private static bool SameCurrency(string? left, string? right)
        => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static PrivateCapitalPerformanceExclusionDto Exclude(PrivateCapitalCapitalAccountSubledgerEntryDto entry, string reason)
        => new(entry.SubledgerEntryId, entry.FundEventType, entry.EffectiveDate, entry.GrossAmount, reason);
}
