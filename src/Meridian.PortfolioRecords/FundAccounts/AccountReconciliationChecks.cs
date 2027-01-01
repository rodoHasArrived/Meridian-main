using Meridian.Contracts.FundStructure;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>
/// Shared reconciliation-check builders for <see cref="InMemoryFundAccountService"/> and
/// <see cref="PostgresFundAccountService"/>. Every check compares two genuinely independent
/// sources; when no independent counterpart exists for a value, the check is reported as
/// <see cref="StatusUnverified"/> instead of fabricating agreement. "Matched" only ever
/// appears when two independently sourced values were actually compared and agreed.
/// </summary>
internal static class AccountReconciliationChecks
{
    internal const string StatusMatched = "Matched";
    internal const string StatusBreak = "Break";
    internal const string StatusUnverified = "Unverified";

    internal const string RunStatusMatched = "Matched";
    internal const string RunStatusBreaks = "Breaks";
    internal const string RunStatusUnverified = "Unverified";

    /// <summary>An unverified check is not a break: no independent counterpart was available to compare.</summary>
    internal static bool IsUnverified(AccountReconciliationResultDto result) =>
        string.Equals(result.Status, StatusUnverified, StringComparison.OrdinalIgnoreCase);

    /// <summary>Check categories whose variance is a cash amount (as opposed to a count).</summary>
    internal static bool IsMonetaryCategory(string category) =>
        string.Equals(category, "Cash", StringComparison.Ordinal) ||
        string.Equals(category, "Continuity", StringComparison.Ordinal) ||
        string.Equals(category, "SecuritiesValue", StringComparison.Ordinal);

    /// <summary>A break is a check where two independently sourced values were compared and disagreed.</summary>
    internal static bool IsBreak(AccountReconciliationResultDto result) =>
        !result.IsMatch && !IsUnverified(result);

    /// <summary>
    /// Assemble checks for one account and date from the service's selected evidence.
    /// Omit absent checks, but retain unverified observations in the run.
    /// </summary>
    internal static (AccountReconciliationRunDto Run, List<AccountReconciliationResultDto> Results) BuildAccountRun(
        ReconcileAccountRequest request,
        DateTimeOffset now,
        IReadOnlyList<AccountBalanceSnapshotDto> snapshots,
        IReadOnlyList<BankStatementLineDto> bankLines,
        IReadOnlyList<CustodianPositionLineDto> positions,
        IReadOnlyList<CustodianStatementBatchDto> custodianBatches)
    {
        var runId = Guid.NewGuid();
        var results = new List<AccountReconciliationResultDto>(3);
        var latest = snapshots.OrderByDescending(s => s.RecordedAt).FirstOrDefault();
        if (BuildCashBalanceCheck(runId, latest, bankLines) is { } cash)
            results.Add(cash);
        if (BuildCashContinuityCheck(runId, snapshots) is { } continuity)
            results.Add(continuity);
        if (BuildPositionCountCheck(runId, positions, custodianBatches) is { } count)
            results.Add(count);

        var run = BuildRunSummary(runId, request.AccountId, request.AsOfDate, request.RequestedBy, now, results);
        return (run, results);
    }

    /// <summary>
    /// Compares the internally recorded balance-snapshot cash balance (source A) against the
    /// external bank-statement closing balance ingested for the same as-of date and the same
    /// currency (source B) — a USD snapshot must never match or break against, say, an EUR
    /// closing balance. When either side is missing (including when only foreign-currency
    /// closing balances exist), the check reports <see cref="StatusUnverified"/> because no
    /// independent comparison was possible. Returns <c>null</c> when neither side has any data.
    /// </summary>
    internal static AccountReconciliationResultDto? BuildCashBalanceCheck(
        Guid runId,
        AccountBalanceSnapshotDto? snapshot,
        IReadOnlyList<BankStatementLineDto> bankLinesForDate)
    {
        var closingBalanceInSnapshotCurrency = snapshot is null
            ? null
            : BankStatementClosingBalanceAuthority.SelectClosingBalance(bankLinesForDate, snapshot.Currency);
        var closingBalanceAnyCurrency = LatestClosingBalance(bankLinesForDate);

        if (snapshot is null && closingBalanceAnyCurrency is null)
        {
            return null;
        }

        if (snapshot is not null && closingBalanceInSnapshotCurrency is not null)
        {
            var variance = closingBalanceInSnapshotCurrency.Value - snapshot.CashBalance;
            return new AccountReconciliationResultDto(
                Guid.NewGuid(),
                runId,
                CheckLabel: "CashBalance",
                IsMatch: variance == 0m,
                Category: "Cash",
                Status: variance == 0m ? StatusMatched : StatusBreak,
                ExpectedAmount: snapshot.CashBalance,
                ActualAmount: closingBalanceInSnapshotCurrency.Value,
                Variance: variance,
                Reason: variance == 0m
                    ? "Recorded cash balance agrees with the bank statement closing balance."
                    : "Recorded cash balance diverges from the bank statement closing balance.");
        }

        if (snapshot is not null)
        {
            return new AccountReconciliationResultDto(
                Guid.NewGuid(),
                runId,
                CheckLabel: "CashBalance",
                IsMatch: false,
                Category: "Cash",
                Status: StatusUnverified,
                ExpectedAmount: snapshot.CashBalance,
                ActualAmount: null,
                Variance: null,
                Reason: closingBalanceAnyCurrency is null
                    ? "No independent source was available to verify the recorded cash balance: no unambiguous authoritative bank statement closing balance exists for the as-of date."
                    : $"No independent source was available to verify the recorded cash balance: bank statement closing balances exist for the as-of date, but none in the snapshot currency ({snapshot.Currency}).");
        }

        return new AccountReconciliationResultDto(
            Guid.NewGuid(),
            runId,
            CheckLabel: "CashBalance",
            IsMatch: false,
            Category: "Cash",
            Status: StatusUnverified,
            ExpectedAmount: null,
            ActualAmount: closingBalanceAnyCurrency,
            Variance: null,
            Reason: "A bank statement closing balance exists, but no internally recorded balance snapshot was available for the as-of date.");
    }

    private static decimal? LatestClosingBalance(IEnumerable<BankStatementLineDto> lines) =>
        BankStatementClosingBalanceAuthority.SelectClosingBalance(lines);

    /// <summary>
    /// Compares run-derived cash to independently synced cash in the same currency.
    /// Foreign-currency sync evidence cannot verify or break the internal balance.
    /// Callers supply one account's snapshots for the reconciliation as-of date.
    /// </summary>
    internal static AccountReconciliationResultDto? BuildCashContinuityCheck(
        Guid runId,
        IReadOnlyList<AccountBalanceSnapshotDto> snapshots)
    {
        var runDerived = snapshots
            .Where(static snapshot => !IsBrokerageSync(snapshot) && !StatementBalanceSource.IsStatement(snapshot.Source)
                && !ObservedBalanceSource.IsObserved(snapshot.Source))
            .OrderByDescending(static snapshot => snapshot.RecordedAt)
            .FirstOrDefault();
        var syncedSnapshots = snapshots.Where(IsBrokerageSync).ToArray();
        if (runDerived is null || syncedSnapshots.Length == 0)
        {
            return null;
        }

        var accountSync = syncedSnapshots
            .Where(snapshot => string.Equals(snapshot.Currency, runDerived.Currency, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static snapshot => snapshot.RecordedAt)
            .FirstOrDefault();
        var variance = accountSync?.CashBalance - runDerived.CashBalance;
        return new AccountReconciliationResultDto(
            Guid.NewGuid(),
            runId,
            CheckLabel: "RunVsAccountSyncCashContinuity",
            IsMatch: variance == 0m,
            Category: "Continuity",
            Status: accountSync is null ? StatusUnverified : variance == 0m ? StatusMatched : StatusBreak,
            ExpectedAmount: runDerived.CashBalance,
            ActualAmount: accountSync?.CashBalance,
            Variance: variance,
            Reason: accountSync is null
                ? $"No account-sync balance exists in the run-derived snapshot currency ({runDerived.Currency})."
                : variance == 0m
                    ? "Run-derived and account-sync-derived balances agree."
                    : "Run-derived and account-sync-derived balances diverge.");
    }

    private static bool IsBrokerageSync(AccountBalanceSnapshotDto snapshot) =>
        snapshot.Source?.StartsWith("brokerage-sync:", StringComparison.OrdinalIgnoreCase) == true;

    internal static (IReadOnlyList<CustodianPositionLineDto> Positions, IReadOnlyList<CustodianStatementBatchDto> Batches)
        SelectCustodianState(Guid accountId, DateOnly date, IReadOnlyList<CustodianPositionLineDto> positions,
            IReadOnlyList<CustodianStatementBatchDto> batches)
    {
        var fullStates = batches.Where(batch => batch.AccountId == accountId && batch.AsOfDate == date
            && batch.Authority is { IsFullSnapshot: true }).ToArray();
        if (fullStates.Length == 0)
            return (positions, batches);
        // Preserve legacy observation checks only where no canonical full state exists. Once a
        // full state is declared, ambiguity, rejection or corrupt retained membership blocks the
        // financial read instead of silently falling back to a union of historical observations.
        var selected = CustodianHoldingSnapshotSelector.Select(accountId, date, null, fullStates, positions)
            ?? throw new InvalidOperationException("Custodian reconciliation requires an accepted full statement for the exact date.");
        return (selected.Lines, new[] { selected.Batch });
    }

    /// <summary>
    /// Compares the custodian statement's declared line count (source A, batch header metadata
    /// captured at ingestion) against the count of persisted custodian position records for the
    /// as-of date (source B). When no batch metadata exists to declare an expected count, the
    /// check reports <see cref="StatusUnverified"/>. Returns <c>null</c> when neither positions
    /// nor batch metadata exist for the date.
    /// </summary>
    internal static AccountReconciliationResultDto? BuildPositionCountCheck(
        Guid runId,
        IReadOnlyList<CustodianPositionLineDto> positionsForDate,
        IReadOnlyList<CustodianStatementBatchDto> batchesForDate)
    {
        var latestBatch = batchesForDate
            .OrderBy(static batch => batch.IngestedAt)
            .ThenBy(static batch => batch.BatchId)
            .LastOrDefault();

        if (positionsForDate.Count == 0 && latestBatch is null)
        {
            return null;
        }

        if (latestBatch is not null)
        {
            var variance = positionsForDate.Count - latestBatch.LineCount;
            return new AccountReconciliationResultDto(
                Guid.NewGuid(),
                runId,
                CheckLabel: "PositionCount",
                IsMatch: variance == 0,
                Category: "Positions",
                Status: variance == 0 ? StatusMatched : StatusBreak,
                ExpectedAmount: latestBatch.LineCount,
                ActualAmount: positionsForDate.Count,
                Variance: variance,
                Reason: variance == 0
                    ? "Persisted custodian position lines agree with the latest statement's declared line count."
                    : "Persisted custodian position line count diverges from the latest statement's declared line count.");
        }

        return new AccountReconciliationResultDto(
            Guid.NewGuid(),
            runId,
            CheckLabel: "PositionCount",
            IsMatch: false,
            Category: "Positions",
            Status: StatusUnverified,
            ExpectedAmount: null,
            ActualAmount: positionsForDate.Count,
            Variance: null,
            Reason: "No custodian statement batch metadata was available to verify the persisted position line count.");
    }

    /// <summary>
    /// Turns an operator's statement comparison into retained checks. The outcome comes from the two values,
    /// so a caller can neither claim a match nor invent a break.
    /// </summary>
    internal static List<AccountReconciliationResultDto> BuildStatementTieOut(Guid runId, RecordStatementTieOutRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestedBy);
        if (request.Checks.Count == 0
            || request.Checks.Any(static check => !StatementTieOut.IsTieOut(check.Label) || check.Tolerance < 0m)
            || request.Checks.DistinctBy(static check => check.Label, StringComparer.OrdinalIgnoreCase).Count() != request.Checks.Count)
            throw new ArgumentException("A statement check needs at least one uniquely named comparison.", nameof(request));

        return request.Checks.Select(check =>
        {
            var variance = check.Recorded - check.Stated;
            var matched = variance is { } difference && Math.Abs(difference) <= check.Tolerance;
            return new AccountReconciliationResultDto(Guid.NewGuid(), runId, check.Label, matched, check.Category,
                variance is null ? StatusUnverified : matched ? StatusMatched : StatusBreak,
                check.Stated, check.Recorded, variance, check.Reason);
        }).ToList();
    }

    /// <summary>
    /// Builds the run summary. A run is only "Matched" when at least one check ran and every
    /// check compared two independent values that agreed. Unverified checks demote the run to
    /// "Unverified" without counting as breaks; an empty run is likewise "Unverified" because
    /// nothing was compared.
    /// </summary>
    internal static AccountReconciliationRunDto BuildRunSummary(
        Guid runId,
        Guid accountId,
        DateOnly asOfDate,
        string requestedBy,
        DateTimeOffset now,
        IReadOnlyList<AccountReconciliationResultDto> results)
    {
        var breaks = results.Count(IsBreak);
        var matched = results.Count(static result => result.IsMatch);

        var status = breaks > 0
            ? RunStatusBreaks
            : matched == results.Count && results.Count > 0
                ? RunStatusMatched
                : RunStatusUnverified;

        return new AccountReconciliationRunDto(
            runId,
            accountId,
            asOfDate,
            Status: status,
            TotalChecks: results.Count,
            TotalMatched: matched,
            TotalBreaks: breaks,
            // A monetary total: only cash-denominated checks contribute. The position-count
            // check's variance is a number of lines, and adding it to cash variances produced
            // a figure in no unit at all.
            BreakAmountTotal: results
                .Where(result => IsBreak(result) && result.Variance.HasValue && IsMonetaryCategory(result.Category))
                .Sum(static result => Math.Abs(result.Variance!.Value)),
            RequestedAt: now,
            CompletedAt: now,
            requestedBy);
    }
}
