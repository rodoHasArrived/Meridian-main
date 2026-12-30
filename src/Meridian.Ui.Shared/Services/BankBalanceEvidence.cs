using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Builds the same account-level balance evidence for both workstations.</summary>
public static class BankBalanceEvidence
{
    internal const string ValidatedPlaidSource = PlaidSyncScopeResolver.ValidatedPlaidSource;
    internal const string ValidatedPlaidTestSource = PlaidSyncScopeResolver.ValidatedPlaidTestSource;

    /// <summary>Chooses the latest retained snapshot on or before the review date.</summary>
    public static AccountBalanceSnapshotDto? LatestEligibleSnapshot(IEnumerable<AccountBalanceSnapshotDto> snapshots, DateOnly date)
        => snapshots.Where(snapshot => snapshot.AsOfDate <= date)
            .OrderByDescending(snapshot => snapshot.AsOfDate).ThenByDescending(snapshot => snapshot.RecordedAt).FirstOrDefault();

    internal static string ObservationStatus(AccountBalanceSnapshotDto? snapshot, DateOnly reviewDate) =>
        snapshot switch
        {
            null => "Missing",
            { Source: "PlaidCachedBalance" } => "Stale",
            _ when snapshot.AsOfDate < reviewDate || BankDate(snapshot) < reviewDate => "Stale",
            { Source: ValidatedPlaidSource or ValidatedPlaidTestSource, ProviderBalanceAt: null } => "Age unknown",
            _ => "Current"
        };

    private static DateOnly? BankDate(AccountBalanceSnapshotDto? snapshot) =>
        snapshot?.ProviderBalanceAt is { } time ? DateOnly.FromDateTime(time.UtcDateTime) : null;

    /// <summary>Uses an explicit statement header date and complete statement authority for a comparison.</summary>
    public static BankBalanceReviewDto Build(
        AccountSummaryDto account,
        AccountBalanceSnapshotDto? snapshot,
        IReadOnlyList<BankStatementLineDto> bankLines,
        DateOnly reviewDate)
    {
        var observation = snapshot is not null && snapshot.AccountId == account.AccountId && snapshot.AsOfDate <= reviewDate
            ? new BankBalanceObservationDto(snapshot.CashBalance, snapshot.Currency, snapshot.AsOfDate,
                snapshot.Source, snapshot.SnapshotId, snapshot.RecordedAt, snapshot.ProviderBalanceAt, snapshot.FetchedAt)
            : null;
        // Without the institution's own time, the snapshot date is only the day Meridian read it.
        var ageUnknown = observation is { Source: ValidatedPlaidSource or ValidatedPlaidTestSource, ProviderBalanceAt: null };
        // The bank's own date says how old the balance is. It does not move the balance to another day.
        var bankDate = BankDate(snapshot);
        var observationStatus = ObservationStatus(observation is null ? null : snapshot, reviewDate);

        var complete = bankLines.Where(line => line.AccountId == account.AccountId
            && line.IsTransactionFeed != true && line.StatementAsOfDate is { } date && date <= reviewDate).ToArray();
        var dates = complete.Where(line => MatchesCurrency(line.Currency, account.BaseCurrency))
            .Select(line => line.StatementAsOfDate!.Value).ToHashSet();
        var statementDate = observation is not null && dates.Contains(observation.Date)
            ? observation.Date
            : dates.Select(date => (DateOnly?)date).Max();
        var statement = statementDate is { } selectedDate
            ? SelectStatement(complete, account.BaseCurrency, selectedDate)
            : null;

        var status = (observation, statement) switch
        {
            (null, _) => "Balance observation is missing",
            (_, null) => "Statement closing evidence is unavailable",
            (var observed, var close) when !MatchesCurrency(observed.Currency, close.Currency) => "Currencies differ",
            (var observed, var close) when observed.Date != close.Date => "Evidence dates differ",
            ({ Source: not ValidatedPlaidSource }, _) => "A validated current provider balance is required",
            _ when ageUnknown => "Compared on the date Meridian read the balance · the bank did not say when it was last updated",
            (var observed, _) when bankDate < observed.Date =>
                $"Compared on the date Meridian read the balance · the bank last updated it on {bankDate:yyyy-MM-dd}",
            _ => "Same-date comparison · the observation may be intraday"
        };
        // Only a known independent, uncached source can be compared with a complete statement.
        var difference = observation is { Source: ValidatedPlaidSource } && statement is not null
            && observation.Date == statement.Date && MatchesCurrency(observation.Currency, statement.Currency)
            ? (decimal?)(observation.Amount - statement.Amount)
            : null;

        observation = observation switch
        {
            { Source: ValidatedPlaidSource } => observation with { Source = "Plaid current deposit balance (production)" },
            { Source: ValidatedPlaidTestSource } => observation with { Source = "Plaid current deposit balance (test environment)" },
            _ => observation
        };

        return new BankBalanceReviewDto(account.DisplayName, reviewDate, observationStatus, observation, statement, difference, status);
    }

    private static BankStatementClosingEvidenceDto? SelectStatement(
        IEnumerable<BankStatementLineDto> lines, string currency, DateOnly date)
    {
        // Resolve competing batches and revisions before currency filtering. Use the selected batch
        // metadata. A running balance on an earlier row is insufficient for this review.
        var candidates = lines.Where(line => line.StatementAsOfDate == date).ToArray();
        var selected = BankStatementClosingBalanceAuthority.SelectAuthoritativeLines(candidates);
        if (selected is not { Count: > 0 })
            return null;

        var currencyRows = selected.Where(line => MatchesCurrency(line.Currency, currency)).ToArray();
        if (currencyRows.Any(line => line.LineSequence is null or <= 0)
            || BankStatementClosingBalanceAuthority.SelectLatestLine(currencyRows, currency) is not { ClosingBalance: { } closing } final)
            return null;

        return new BankStatementClosingEvidenceDto(closing, final.Currency, date, final.BatchId, final.StatementRevision);
    }

    private static bool MatchesCurrency(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
