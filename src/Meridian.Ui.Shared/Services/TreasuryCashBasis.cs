using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Groups externally reported account cash by the currency it was reported in, so a treasury total
/// never adds one currency to another and never counts an unobserved account as zero.
/// </summary>
/// <remarks>
/// The inputs are balance observations from banks, brokers and custodians. This type sums them; it
/// does not convert currencies, age observations against a policy, or compare them with ledger cash.
/// Those remain with FX, freshness and reconciliation owners.
/// </remarks>
public static class TreasuryCashBasis
{
    /// <summary>Currency label for an account that declares none.</summary>
    public const string UnspecifiedCurrency = "UNSPECIFIED";

    /// <summary>
    /// Builds the per-currency cash positions for <paramref name="accounts"/> and the totals for
    /// <paramref name="reportingCurrency"/> alone.
    /// </summary>
    /// <param name="accounts">Account rows carrying their latest balance observation, if any.</param>
    /// <param name="reportingCurrency">Currency the caller labels its totals with.</param>
    public static TreasuryCashBasisResult Build(
        IReadOnlyList<FundAccountSummary> accounts,
        string? reportingCurrency)
    {
        ArgumentNullException.ThrowIfNull(accounts);

        var reporting = NormalizeCurrency(reportingCurrency);
        var positions = accounts
            .GroupBy(static account => ObservationCurrency(account), StringComparer.Ordinal)
            .Select(group => BuildPosition(group.Key, group.Select(static account =>
                new Observation(account.LastSnapshotDate, account.CashBalance, account.ReportedPendingSettlement)).ToArray(), reporting))
            .OrderByDescending(static position => position.IsReportingCurrency)
            .ThenBy(static position => position.Currency, StringComparer.Ordinal)
            .ToArray();

        var reportingPosition = positions.FirstOrDefault(static position => position.IsReportingCurrency);
        var highlights = BuildHighlights(positions, reporting);

        return new TreasuryCashBasisResult(
            ReportingCurrency: reporting,
            ReportingCash: reportingPosition?.ReportedCash ?? 0m,
            ReportingPendingSettlement: reportingPosition?.ReportedPendingSettlement ?? 0m,
            Positions: positions,
            Highlights: highlights,
            Note: highlights.Count == 0 ? null : string.Join(" ", highlights));
    }

    /// <summary>Upper-cases and trims a currency code; a blank code becomes <see cref="UnspecifiedCurrency"/>.</summary>
    public static string NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? UnspecifiedCurrency : currency.Trim().ToUpperInvariant();

    // An observed balance is in the currency its source reported; an unobserved account can only be
    // placed by the currency the account is expected to report in.
    internal static string ObservationCurrency(FundAccountSummary account)
        => NormalizeCurrency(
            HasObservation(account) && account.BalanceCurrency is not null
                ? account.BalanceCurrency
                : account.BaseCurrency);

    internal static bool HasObservation(FundAccountSummary account) => account.LastSnapshotDate is not null;

    // BrokeragePortfolioSyncService.EnrichSharedReadServicesAsync records a zero
    // placeholder, without observing a settlement value. Preserve the stored record.
    internal static decimal? ReportedSettlement(AccountBalanceSnapshotDto? snapshot) =>
        snapshot?.PendingSettlement == 0m && snapshot.Source?.StartsWith("brokerage-sync:", StringComparison.OrdinalIgnoreCase) == true
            ? null
            : snapshot?.PendingSettlement;

    internal readonly record struct Observation(DateOnly? LastSnapshotDate, decimal CashBalance, decimal? ReportedPendingSettlement);

    internal static TreasuryCashPositionDto BuildPosition(
        string currency,
        IReadOnlyList<Observation> accounts,
        string reportingCurrency)
    {
        var observed = accounts.Where(static account => account.LastSnapshotDate.HasValue).ToArray();
        var withPending = observed.Where(static account => account.ReportedPendingSettlement is not null).ToArray();

        return new TreasuryCashPositionDto(
            Currency: currency,
            IsReportingCurrency: string.Equals(currency, reportingCurrency, StringComparison.Ordinal),
            ReportedCash: currency == UnspecifiedCurrency || observed.Length == 0 ? null : observed.Sum(static account => account.CashBalance),
            ReportedPendingSettlement: currency == UnspecifiedCurrency || withPending.Length == 0
                ? null
                : withPending.Sum(static account => account.ReportedPendingSettlement!.Value),
            AccountCount: accounts.Count,
            AccountsWithoutObservation: accounts.Count - observed.Length,
            AccountsWithoutPendingSettlement: observed.Length - withPending.Length,
            OldestObservationDate: observed.Length == 0 ? null : observed.Min(static account => account.LastSnapshotDate!.Value),
            LatestObservationDate: observed.Length == 0 ? null : observed.Max(static account => account.LastSnapshotDate!.Value));
    }

    private static IReadOnlyList<string> BuildHighlights(
        IReadOnlyList<TreasuryCashPositionDto> positions,
        string reportingCurrency)
    {
        var highlights = new List<string>(4);

        var otherCurrencies = positions
            .Where(static position => !position.IsReportingCurrency && position.ReportedCash is not null)
            .Select(static position => position.ReportedPendingSettlement is { } pending && pending != 0m
                ? $"{FormatAmount(position.ReportedCash!.Value)} {position.Currency} with {FormatAmount(pending)} {position.Currency} pending settlement"
                : $"{FormatAmount(position.ReportedCash!.Value)} {position.Currency}")
            .ToArray();
        if (otherCurrencies.Length > 0)
        {
            // Name the pending settlement too: a reader of the reporting-currency total must not
            // conclude that nothing is pending when it is pending in another currency.
            highlights.Add(
                $"Cash reported in other currencies ({string.Join(", ", otherCurrencies)}) is shown separately and is not converted into {reportingCurrency}.");
        }

        if (positions.Any(static position => position.Currency == UnspecifiedCurrency &&
            position.AccountCount > position.AccountsWithoutObservation))
        {
            highlights.Add("Observations without a currency are excluded from cash and settlement totals.");
        }

        var unobserved = positions.Sum(static position => position.AccountsWithoutObservation);
        if (unobserved > 0)
        {
            highlights.Add(
                $"{unobserved} account(s) have no balance observation; their cash is unknown and is not counted as zero.");
        }

        var observedCount = positions.Sum(static position => position.AccountCount - position.AccountsWithoutObservation);
        var withoutPending = positions.Sum(static position => position.AccountsWithoutPendingSettlement);
        if (withoutPending > 0)
        {
            highlights.Add(
                $"Pending settlement was not reported for {withoutPending} of {observedCount} observed account(s); the pending total covers only the accounts that reported it.");
        }

        var oldest = positions
            .Where(static position => position.OldestObservationDate is not null)
            .Select(static position => position.OldestObservationDate!.Value)
            .DefaultIfEmpty()
            .Min();
        var latest = positions
            .Where(static position => position.LatestObservationDate is not null)
            .Select(static position => position.LatestObservationDate!.Value)
            .DefaultIfEmpty()
            .Max();
        if (observedCount > 1 && oldest != latest)
        {
            highlights.Add(
                $"Cash observations span {FormatDate(oldest)} to {FormatDate(latest)}; the total combines balances reported on different dates.");
        }

        return highlights;
    }

    private static string FormatAmount(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture);

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>Per-currency cash positions and the totals for the reporting currency alone.</summary>
/// <param name="ReportingCurrency">Normalized currency the totals are in.</param>
/// <param name="ReportingCash">Reported cash in the reporting currency; zero when none is observed.</param>
/// <param name="ReportingPendingSettlement">Reported pending settlement in the reporting currency.</param>
/// <param name="Positions">One position per currency, reporting currency first.</param>
/// <param name="Highlights">Operator-facing statements of what the totals leave out.</param>
/// <param name="Note">The highlights as one sentence group, or <see langword="null"/> when complete.</param>
public sealed record TreasuryCashBasisResult(
    string ReportingCurrency,
    decimal ReportingCash,
    decimal ReportingPendingSettlement,
    IReadOnlyList<TreasuryCashPositionDto> Positions,
    IReadOnlyList<string> Highlights,
    string? Note);
