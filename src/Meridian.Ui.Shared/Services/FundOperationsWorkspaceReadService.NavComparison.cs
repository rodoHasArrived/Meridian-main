using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FundOperationsWorkspaceReadService
{
    /// <summary>
    /// Ledger NAV at <paramref name="asOf"/> against NAV at <paramref name="baselineAsOf"/> (default: the
    /// end of the calendar month before <paramref name="asOf"/>), in total and by asset class. Each
    /// date uses the same retained ledger source. The response identifies whether it used the
    /// configured Primary ledger or retained strategy-run journals.
    /// </summary>
    public async Task<PeriodComparisonDto> GetNavComparisonAsync(
        string fundProfileId,
        DateTimeOffset? asOf,
        DateTimeOffset? baselineAsOf,
        string? currency,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fundProfileId);
        ct.ThrowIfCancellationRequested();

        var normalizedFundProfileId = fundProfileId.Trim();
        var currentAsOf = asOf ?? _timeProvider.GetUtcNow();
        var baselineAt = baselineAsOf ?? PriorMonthEnd(currentAsOf);
        var generatedAt = DateTimeOffset.UtcNow;
        var current = PointInTimeWindow(currentAsOf, isPartial: asOf is null);
        var baseline = PointInTimeWindow(baselineAt, isPartial: false);
        var runs = await LoadRunsAsync(CaptureContext(normalizedFundProfileId, currentAsOf), ct).ConfigureAwait(false);
        var displayName = ResolveDisplayName(normalizedFundProfileId, runs);
        var baseCurrency = ResolveCurrency(currency, []);

        if (baselineAt >= currentAsOf)
        {
            return new PeriodComparisonDto(
                PeriodComparisonStatus.Incompatible,
                "The prior date must be before the current date.",
                displayName, baseCurrency, current, baseline, [], [], generatedAt)
            { Basis = NavLedgerBasis };
        }

        // One ledger book as of the current date serves both sides: NAV attribution reads only the
        // entries timestamped on or before the date it is asked for.
        var book = await BuildLedgerBookAsync(normalizedFundProfileId, runs, currentAsOf, ct).ConfigureAwait(false);
        var currentNav = await BuildNavSummaryAsync(normalizedFundProfileId, baseCurrency, book, currentAsOf, ct).ConfigureAwait(false);
        var baselineNav = await BuildNavSummaryAsync(normalizedFundProfileId, baseCurrency, book, baselineAt, ct).ConfigureAwait(false);

        var notes = new List<string>
        {
            NavLedgerSourceNote,
            "Ledger NAV includes entries up to each requested date. Account observations and undated financing summaries are outside this comparison.",
            "Asset classes come from the ledger's NAV attribution; a class present on only one side is compared with zero."
        };

        if (currentNav.ComponentCount == 0 || baselineNav.ComponentCount == 0)
        {
            var missingDate = currentNav.ComponentCount == 0 ? current.End : baseline.End;
            return new PeriodComparisonDto(
                PeriodComparisonStatus.Unavailable,
                $"The ledger has no NAV components as of {missingDate.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}.",
                displayName, currentNav.Currency, current, baseline, [], notes, generatedAt)
            { Basis = NavLedgerBasis };
        }

        return new PeriodComparisonDto(
            PeriodComparisonStatus.Ready, null, displayName, currentNav.Currency, current, baseline,
            NavComparisonLines(currentNav, baselineNav), notes, generatedAt)
        { Basis = NavLedgerBasis };
    }

    /// <summary>Total NAV, then each asset class held on either side; a class missing from one side is zero there.</summary>
    private static List<PeriodComparisonLineDto> NavComparisonLines(FundNavAttributionSummaryDto currentNav, FundNavAttributionSummaryDto baselineNav)
    {
        var currentByClass = currentNav.AssetClassExposure.ToDictionary(static item => item.AssetClass, static item => item.NetBalance, StringComparer.OrdinalIgnoreCase);
        var baselineByClass = baselineNav.AssetClassExposure.ToDictionary(static item => item.AssetClass, static item => item.NetBalance, StringComparer.OrdinalIgnoreCase);
        var lines = new List<PeriodComparisonLineDto>
        {
            PeriodComparisonLineDto.Create("total", "Total NAV", currentNav.TotalNav, baselineNav.TotalNav, isTotal: true)
        };
        lines.AddRange(currentByClass.Keys.Union(baselineByClass.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static key => key, StringComparer.OrdinalIgnoreCase)
            .Select(key => PeriodComparisonLineDto.Create(
                $"asset-class:{key}",
                key,
                currentByClass.GetValueOrDefault(key),
                baselineByClass.GetValueOrDefault(key))));
        return lines;
    }

    private string NavLedgerBasis => _ledgerJournalStore is null
        ? "Retained strategy-run journals"
        : "Posted ledger, configured Primary projection";

    private string NavLedgerSourceNote => _ledgerJournalStore is null
        ? "Source: retained strategy-run journals. These results describe run attribution."
        : "Source: configured Primary posted-ledger projection.";

    /// <summary>The last instant of the calendar month before <paramref name="asOf"/>, in UTC.</summary>
    internal static DateTimeOffset PriorMonthEnd(DateTimeOffset asOf)
    {
        var utc = asOf.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(-1);
    }

    private static PeriodComparisonWindowDto PointInTimeWindow(DateTimeOffset asOf, bool isPartial)
    {
        var day = DateOnly.FromDateTime(asOf.UtcDateTime);
        return new PeriodComparisonWindowDto(
            $"As of {day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}",
            Start: null,
            End: day,
            IsPartial: isPartial);
    }
}
