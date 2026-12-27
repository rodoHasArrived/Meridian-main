using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;

namespace Meridian.Ui.Services;

/// <summary>
/// One account-scoped portfolio read. Null positions mean the read failed, whereas an empty
/// collection means the caller has no visible rows. Only the server supplies monetary totals.
/// </summary>
public sealed record AggregatePortfolioExposurePresentation
{
    public IReadOnlyList<Position>? Positions { get; private init; }
    public string GrossCostText { get; private init; } = "Unavailable";
    public string NetCostText { get; private init; } = "Unavailable";
    public string CalculatedAtText { get; private init; } = "Unavailable";
    public string? CostCurrency { get; private init; }
    public string CoverageText { get; private init; } = "Waiting for portfolio evidence.";
    public IReadOnlyList<string> Top5Concentrations { get; private init; } = [];
    public bool HasConcentrations => Top5Concentrations.Count > 0;

    public static AggregatePortfolioExposurePresentation Unavailable(string reason) => new() { CoverageText = reason };

    public static async Task<AggregatePortfolioExposurePresentation> LoadAsync(
        ApiClientService api, CancellationToken ct = default)
    {
        var revision = api.Configuration.Revision;
        var response = await api.GetCompleteResponseAsync<Exposure>(
            $"{UiApiRoutes.PortfolioExposure}?includePositions=true", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (api.Configuration.Revision != revision)
            return Unavailable("Service changed. Refresh the portfolio.");

        if (response.Success && response.Data is { Positions: { } rows } report)
            return Present(rows, report);

        // A legacy host ignores the query parameter. Never pair its separately fetched
        // positions with the first response's amounts, timestamp or concentration ranking.
        if (response.Success || response.StatusCode is 404 or 501 or 503)
        {
            var fallback = await api.GetCompleteResponseAsync<List<Position>>(
                UiApiRoutes.PortfolioAggregate, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (api.Configuration.Revision != revision)
                return Unavailable("Service changed. Refresh the portfolio.");

            return fallback.Success && fallback.Data is { } positions
                ? Present(positions, null)
                : FailedRead(fallback.StatusCode);
        }

        return FailedRead(response.StatusCode);
    }

    private static AggregatePortfolioExposurePresentation FailedRead(int statusCode) =>
        Unavailable(statusCode switch
        {
            401 => "Sign in again to read the portfolio.",
            403 => "Access denied. Check trade-read permissions.",
            _ => "Portfolio read failed. Check the workstation service and refresh."
        });

    private static AggregatePortfolioExposurePresentation Present(IReadOnlyList<Position> rows, Exposure? report)
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rows.Any(row => string.IsNullOrWhiteSpace(row?.Symbol) || !symbols.Add(row.Symbol)))
            return Unavailable("Missing or duplicate portfolio symbols. Refresh the portfolio.");

        var result = new AggregatePortfolioExposurePresentation { Positions = rows };
        if (rows.Count == 0)
            return result with { CoverageText = "No positions in the authorized scope." };

        var gross = report?.GrossCostExposure;
        var net = report?.NetCostExposure;
        var total = rows.Sum(static row => row.Contributions?.Count ?? 0);
        var coverage = gross?.CoveredCount is { } covered && gross.TotalCount == total
            ? $"{covered} of {total} contributions have a known cost currency and multiplier. "
            : string.Empty;

        if (gross is not { Availability: WorkstationFinancialAvailability.Complete, Basis: nameof(Exposure.GrossCostExposure) }
            || net is not { Availability: WorkstationFinancialAvailability.Complete, Basis: nameof(Exposure.NetCostExposure) }
            || !CurrencyCodeCatalog.IsRecognized(gross.Currency) || net.Currency != gross.Currency
            || gross.TotalCount != total || net.TotalCount != total
            || rows.Any(static row => row.Contributions is not { Count: > 0 } || row.Contributions.Any(static c => c is null))
            || report?.AsOf is not { } asOf || asOf == default)
        {
            var reason = (gross?.Availability, net?.Availability) switch
            {
                (WorkstationFinancialAvailability.Stale, _) or (_, WorkstationFinancialAvailability.Stale)
                    => "Cost evidence is stale. Refresh before comparing.",
                (WorkstationFinancialAvailability.Partial, _) or (_, WorkstationFinancialAvailability.Partial)
                    => "Cost evidence covers only part of this portfolio.",
                _ => gross?.UnavailableReason ?? net?.UnavailableReason
                    ?? "Cost evidence is incomplete or unavailable for this read."
            };
            return result with { CoverageText = $"{coverage}Quantities only. {reason}" };
        }

        return result with
        {
            GrossCostText = $"{gross.Currency} {gross.ExactValue}",
            NetCostText = $"{net.Currency} {net.ExactValue}",
            CostCurrency = gross.Currency,
            CalculatedAtText = asOf.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
            CoverageText = coverage.TrimEnd(),
            Top5Concentrations = report.Top5Concentrations?.Where(symbols.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray() ?? []
        };
    }

    private sealed record Exposure(
        WorkstationFinancialValueDto? GrossCostExposure,
        WorkstationFinancialValueDto? NetCostExposure,
        DateTimeOffset? AsOf,
        IReadOnlyList<string>? Top5Concentrations,
        IReadOnlyList<Position>? Positions);

    public sealed record Contribution(string? RunId);

    public sealed record Position(
        string Symbol,
        decimal? TotalQuantity,
        decimal? LongQuantity,
        decimal? ShortQuantity,
        decimal? WeightedAverageCost,
        decimal? TotalUnrealisedPnl,
        IReadOnlyList<Contribution>? Contributions,
        MarkFreshnessAssessmentDto? MarkFreshness)
    {
        // The registry is case-insensitive. A run can contribute multiple accounts.
        public int? ContributingRuns => Contributions is { Count: > 0 } &&
            Contributions.All(static c => !string.IsNullOrWhiteSpace(c?.RunId))
            ? Contributions.Select(static c => c.RunId).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            : null;
    }
}
