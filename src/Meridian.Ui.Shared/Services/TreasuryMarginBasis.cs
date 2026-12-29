using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>One brokerage account and what its broker last reported, if anything.</summary>
public sealed record TreasuryMarginAccount(Guid AccountId, string? BaseCurrency, BrokerReportedAccountStateDto? State);

public sealed record TreasuryMarginBasisResult(
    decimal ReportingMarginDebit,
    IReadOnlyList<TreasuryMarginPositionDto> Positions,
    IReadOnlyList<string> Highlights);

/// <summary>
/// Groups broker-reported margin debit by currency, so a treasury figure never adds one currency to
/// another and never counts a broker that reported nothing as owing nothing.
/// </summary>
/// <remarks>
/// The input is each broker's own statement at its own time. This type sums it. It does not convert
/// currencies, apply a freshness policy, or compare with the ledger's loan payable; and it does not
/// use buying power, which is capacity to borrow and not a debt.
/// </remarks>
public static class TreasuryMarginBasis
{
    /// <summary>Account types that can carry a broker margin debit.</summary>
    public static bool CanCarryMargin(AccountTypeDto accountType)
        => accountType is AccountTypeDto.Brokerage or AccountTypeDto.PrimeBroker or AccountTypeDto.Margin;

    public static TreasuryMarginBasisResult Build(IReadOnlyList<TreasuryMarginAccount> accounts, string? reportingCurrency)
    {
        ArgumentNullException.ThrowIfNull(accounts);

        var reporting = TreasuryCashBasis.NormalizeCurrency(reportingCurrency);
        var positions = accounts
            .GroupBy(static account => TreasuryCashBasis.NormalizeCurrency(
                HasObservation(account) && !string.IsNullOrWhiteSpace(account.State!.Currency)
                    ? account.State.Currency
                    : account.BaseCurrency), StringComparer.Ordinal)
            .Select(group =>
            {
                var observed = group.Where(HasObservation).ToArray();
                return new TreasuryMarginPositionDto(
                    Currency: group.Key,
                    IsReportingCurrency: string.Equals(group.Key, reporting, StringComparison.Ordinal),
                    ReportedMarginDebit: observed.Length == 0 ? null : observed.Sum(static account => account.State!.MarginDebit!.Value),
                    AccountCount: group.Count(),
                    AccountsWithoutObservation: group.Count() - observed.Length,
                    OldestObservationAt: observed.Length == 0 ? null : observed.Min(static account => account.State!.ReportedAt!.Value),
                    LatestObservationAt: observed.Length == 0 ? null : observed.Max(static account => account.State!.ReportedAt!.Value));
            })
            .OrderByDescending(static position => position.IsReportingCurrency)
            .ThenBy(static position => position.Currency, StringComparer.Ordinal)
            .ToArray();

        var highlights = new List<string>(2);
        var other = positions
            .Where(static position => !position.IsReportingCurrency && position.ReportedMarginDebit is > 0m)
            .Select(static position => $"{position.ReportedMarginDebit!.Value.ToString("N2", CultureInfo.InvariantCulture)} {position.Currency}")
            .ToArray();
        if (other.Length > 0)
            highlights.Add($"Margin debit reported in other currencies ({string.Join(", ", other)}) is shown separately and is not converted into {reporting}.");

        // A broker that reports negative cash is reporting its loan there, so cash is already net of it.
        var netOfLoan = accounts.Count(static account => account.State is { Cash: < 0m, MarginDebit: > 0m } && HasObservation(account));
        if (netOfLoan > 0)
        {
            highlights.Add($"Reported cash is already net of the margin debit for {netOfLoan.ToString(CultureInfo.InvariantCulture)} brokerage account(s); taking the debit off cash again would count the loan twice.");
        }

        var unobserved = positions.Sum(static position => position.AccountsWithoutObservation);
        if (unobserved > 0)
        {
            highlights.Add(unobserved == 1
                ? "1 brokerage account's margin debit is unknown (no broker report, or figures that cannot show a loan) and is not counted as zero."
                : $"{unobserved.ToString(CultureInfo.InvariantCulture)} brokerage accounts' margin debit is unknown (no broker report, or figures that cannot show a loan) and is not counted as zero.");
        }

        return new TreasuryMarginBasisResult(
            positions.FirstOrDefault(static position => position.IsReportingCurrency)?.ReportedMarginDebit ?? 0m,
            positions,
            highlights);
    }

    // A debit is known only when the broker's figures show it, at a known time.
    private static bool HasObservation(TreasuryMarginAccount account)
        => account.State is { MarginDebit: not null, ReportedAt: not null };
}
