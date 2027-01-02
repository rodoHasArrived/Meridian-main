using System.Globalization;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Microsoft.Extensions.Logging;
using Keys = Meridian.Contracts.Ledger.LedgerMonthCloseCheckKeys;
using State = Meridian.Contracts.Ledger.LedgerMonthCloseCheckStatus;

namespace Meridian.Application.Accounting.MonthClose;

/// <summary>
/// One list of everything a month of a ledger book still needs before it can be locked, for every account of the
/// book. It asks the services that decide each step and the shared close decision, and adds one comparison of
/// its own: the books against the month-end statement. It never decides that a month can be locked by itself.
/// </summary>
public sealed class MonthCloseReadService(
    ILedgerBookService books,
    IAccountQueryService accounts,
    IManualJournalEntryDraftStore drafts,
    IOperationsContinuityWorkflowService workflows,
    IFinancialOperationsCommandCenterReadService closeDecision,
    ISourceCoverageReader coverage,
    IEnumerable<IFinancialCloseContributor> controls,
    PostedAccountOpeningReader openings,
    StatementTradeService trades,
    StatementAgreementService agreement,
    ILogger<MonthCloseReadService> logger,
    TimeProvider? timeProvider = null)
{
    private const int MaxItems = 8;
    private const string Unread = "This could not be read. Reload, and check the service if it stays this way.";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly IFinancialCloseContributor[] _controls = [.. controls];

    /// <summary>
    /// Returns null when the chosen period is not in the book. Without one it reads the earliest month that has
    /// started and is not locked.
    /// </summary>
    public async Task<LedgerMonthCloseDto?> ReadAsync(LedgerBookDto book, Guid? periodId, string tenantId, string companyId, string actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        var periods = (await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: book.LedgerBookId), ct).ConfigureAwait(false))
            .Where(period => period.LedgerBookId == book.LedgerBookId).OrderBy(static period => period.StartDate).ToArray();
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var period = periodId is { } chosen ? periods.FirstOrDefault(candidate => candidate.PeriodId == chosen)
            : periods.FirstOrDefault(candidate => candidate.Status != LedgerPeriodStatusDto.HardClosed && candidate.StartDate <= today) ?? periods.LastOrDefault();
        if (period is null && periodId is not null)
            return null;
        var view = new LedgerMonthCloseDto(book.LedgerBookId, book.DisplayName, book.FundProfileId, book.BaseCurrency,
            [.. periods.Select(static row => new LedgerMonthClosePeriodDto(row.PeriodId, row.Label, row.StartDate, row.EndDate, row.Status,
                row.Version.ToString(CultureInfo.InvariantCulture)))],
            period?.PeriodId, LedgerMonthCloseStatus.NeedsWork, 0, [], [], null, []);
        if (period is null)
            return view with { Notes = ["The book has no accounting period yet. Create one first."] };

        var scope = new Scope(book, period, tenantId, companyId, actor);
        var members = (await accounts.ListAccountsAsync(null, null, null, ct).ConfigureAwait(false))
            .Where(account => LedgerBookPeriodRules.IsMember(book, period, account))
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = new List<LedgerMonthCloseAccountDto>();
        foreach (var account in members)
            rows.Add(new(account.AccountId, account.DisplayName, account.Institution, account.EntityId, await AccountAsync(scope, account, ct).ConfigureAwait(false)));

        var bookChecks = new List<LedgerMonthCloseCheckDto>();
        if (members.Length == 0)
            bookChecks.Add(Check(Keys.Account, State.Open, "No account belongs to the owner of this book in this month."));
        if (periods.Where(earlier => earlier.EndDate < period.StartDate && earlier.Status != LedgerPeriodStatusDto.HardClosed).ToArray() is { Length: > 0 } earlierOpen)
            bookChecks.Add(Check(Keys.EarlierMonth, State.Open, "Earlier months are not locked yet. Finish them first.", [.. earlierOpen.Select(static row => row.Label)]));
        bookChecks.Add(await GuardAsync(Keys.Journals, () => JournalsAsync(scope, ct), ct).ConfigureAwait(false));
        bookChecks.Add(period.Status == LedgerPeriodStatusDto.Open
            ? Check(Keys.SoftClose, State.Open, "The month is still open for posting. Close it to posting once everything above is settled.")
            : Check(Keys.SoftClose, State.Done, "The month is closed for ordinary posting."));
        LedgerMonthCloseTrialBalanceDto? balance = null;
        bookChecks.Add(await GuardAsync(Keys.TrialBalance, async () =>
        {
            (balance, var check) = await TrialBalanceAsync(scope, ct).ConfigureAwait(false);
            return check;
        }, ct).ConfigureAwait(false));
        var ready = false;
        if (period.Status == LedgerPeriodStatusDto.HardClosed)
        {
            bookChecks.Add(Check(Keys.SignOffs, State.Done, period.ClosedAt is { } at ? $"The month was locked on {Date(DateOnly.FromDateTime(at.UtcDateTime))}." : "The month is locked."));
        }
        else
        {
            var settled = rows.SelectMany(static row => row.Checks).Concat(bookChecks).ToArray();
            try
            {
                (ready, var decided) = await DecisionAsync(scope, members, settled, ct).ConfigureAwait(false);
                bookChecks.AddRange(decided);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The close decision of ledger book {LedgerBookId} could not be read", book.LedgerBookId);
                bookChecks.Add(Check(Keys.SignOffs, State.NotChecked, Unread));
            }
        }

        var open = rows.SelectMany(static row => row.Checks).Concat(bookChecks).Count(static check => check.Status is State.Open or State.NotChecked);
        return view with
        {
            Status = period.Status == LedgerPeriodStatusDto.HardClosed ? LedgerMonthCloseStatus.Locked
                : ready && open == 0 ? LedgerMonthCloseStatus.ReadyToLock : LedgerMonthCloseStatus.NeedsWork,
            OpenChecks = open,
            Accounts = rows,
            BookChecks = bookChecks,
            TrialBalance = balance,
            Notes = period.EndDate >= today ? [$"The month ends on {Date(period.EndDate)}, so activity and statements can still arrive."] : []
        };
    }

    private async Task<IReadOnlyList<LedgerMonthCloseCheckDto>> AccountAsync(Scope scope, AccountSummaryDto account, CancellationToken ct)
    {
        if (!account.IsActive || account.EntityId is null || account.EntityId == Guid.Empty)
            return [Check(Keys.Account, State.Open, account.IsActive
                ? "The account names no legal entity. Set one on the account first."
                : "The account is no longer active, but it was part of this month. Reactivate it until the month is locked.")];

        var month = scope.Period;
        var checks = new List<LedgerMonthCloseCheckDto>();
        var bank = account.AccountType == AccountTypeDto.Bank;
        PostedAccountOpening? opening = null;
        checks.Add(await GuardAsync(Keys.Opening, async () =>
        {
            opening = await openings.ReadAsync(scope.Book.LedgerBookId, account.AccountId, ct).ConfigureAwait(false);
            return opening is not null ? Check(Keys.Opening, State.Done, $"The books of this account start on {Date(opening.StatementDate.AddDays(1))}.")
                : bank ? Check(Keys.Opening, State.NotNeeded, "Bank accounts are not opened from a statement here. Their opening cash is a journal.")
                : Check(Keys.Opening, State.Open, "The account has no opening balances in the book yet.");
        }, ct).ConfigureAwait(false));
        if (opening is not null && opening.StatementDate >= month.EndDate)
            return checks;

        var subject = new CloseReadinessScopeDto(scope.Book.FundProfileId, scope.Book.LedgerBookId, account.AccountId, account.EntityId.Value.ToString("D"), month.PeriodId.ToString("D"));
        checks.Add(await GuardAsync(Keys.Statements, () => StatementsAsync(scope, subject, ct), ct).ConfigureAwait(false));
        checks.Add(await GuardAsync(Keys.Entries, () => ControlAsync(scope, subject, "classification", Keys.Entries,
            "Every entry of the accepted statements is posted or excluded.", "No accepted statement has entries for this month.", ct, Entries), ct).ConfigureAwait(false));

        IReadOnlyList<LedgerStatementTradeDto> monthTrades = [];
        var tradesRead = bank;
        if (!bank)
            checks.Add(opening is null ? Check(Keys.Trades, State.NotChecked, "Purchases and sales are checked once the opening balances are posted.")
                : await GuardAsync(Keys.Trades, async () =>
                {
                    var review = (await trades.ReviewAsync(scope.Book.LedgerBookId, account.AccountId, month.PeriodId, null, scope.TenantId, scope.CompanyId, scope.Actor, ct).ConfigureAwait(false))?.Review;
                    if (review is null)
                        return Check(Keys.Trades, State.NotChecked, Unread);
                    (monthTrades, tradesRead) = (review.Trades, true);
                    return Trades(review, month.Status == LedgerPeriodStatusDto.Open);
                }, ct).ConfigureAwait(false));
        checks.Add(await GuardAsync(Keys.StatementBalances, () => ControlAsync(scope, subject, "statement-continuity", Keys.StatementBalances,
            "Each statement starts where the one before it ended.", "No statement of this month gives a balance to follow.", ct), ct).ConfigureAwait(false));
        checks.Add(opening is null && !bank ? Check(Keys.Agreement, State.NotChecked, "The books are compared with the statement once the opening balances are posted.")
            : !tradesRead ? Check(Keys.Agreement, State.NotChecked, Unread)
            : await GuardAsync(Keys.Agreement, async () => Limit(await agreement.CompareAsync(scope.Book, account, month.EndDate, opening, monthTrades, ct).ConfigureAwait(false)), ct).ConfigureAwait(false));
        return checks;
    }

    private async Task<LedgerMonthCloseCheckDto> StatementsAsync(Scope scope, CloseReadinessScopeDto subject, CancellationToken ct)
    {
        var snapshot = await coverage.ReadAsync(subject, scope.TenantId, scope.CompanyId, ct).ConfigureAwait(false);
        var rows = snapshot?.Rows.Where(row => row.Expectation.Source.AccountId == subject.FundAccountId).ToArray() ?? [];
        if (rows.Length == 0)
            return Check(Keys.Statements, State.Open, "No statement is expected for this account yet. List the statements this month needs first.");
        var missing = rows.SelectMany(static row => row.Exceptions, static (row, issue) => (Dataset: row.Expectation.Source.Dataset, Issue: issue)).ToArray();
        var open = missing.Where(static row => row.Issue.Disposition is null).Select(static row => Missing(row.Dataset, row.Issue)).Distinct(StringComparer.Ordinal).ToArray();
        if (open.Length > 0)
            return Check(Keys.Statements, State.Open, "Statements are missing or incomplete.", open);
        var complete = await ControlAsync(scope, subject, "import-completeness", Keys.Statements, string.Empty, string.Empty, ct).ConfigureAwait(false);
        return complete.Status is State.Open or State.NotChecked ? complete
            : Check(Keys.Statements, State.Done, missing.Length == 0 ? "Every expected statement is here for the whole month."
                : $"Every expected statement is here, and {missing.Length} {(missing.Length == 1 ? "gap was" : "gaps were")} accepted with a written reason.");
    }

    private static string Missing(string dataset, CoverageException issue)
    {
        var what = dataset switch { "Activity" => "Activity", "Positions" => "Holdings", "Cash" => "Cash balance", _ => dataset };
        var days = issue.Start == issue.End ? Date(issue.Start) : $"{Date(issue.Start)} to {Date(issue.End)}";
        return issue.Kind switch
        {
            "MissingAccount" => $"{what}: no statement imported for {days}.",
            "Gap" => $"{what}: no statement covers {days}.",
            "Overlap" => $"{what}: two statements cover {days}, or repeat an entry.",
            "StaleSource" => $"{what}: the statement for {days} is past its deadline.",
            "ChangedMapping" => $"{what}: the file layout or account link for {days} changed.",
            "IncompletePages" => $"{what}: the statement for {days} is not complete.",
            _ => $"{what}: {issue.Kind} for {days}."
        };
    }

    /// <summary>Runs one of the controls the close itself uses. A control that does not apply is not needed.</summary>
    private async Task<LedgerMonthCloseCheckDto> ControlAsync(Scope scope, CloseReadinessScopeDto subject, string id, string key, string done, string none, CancellationToken ct,
        Func<FinancialCloseCheckDto, string>? explain = null)
    {
        if (_controls.FirstOrDefault(control => control.ContributorId == id) is not { } control)
            return Check(key, State.NotChecked, Unread);
        var result = await control.EvaluateAsync(subject, scope.TenantId, scope.CompanyId, ct).ConfigureAwait(false);
        return result switch
        {
            null => Check(key, State.NotNeeded, none),
            { Status: "Ready" } => Check(key, State.Done, done),
            { Status: "Blocked" } => Check(key, State.Open, explain?.Invoke(result) ?? result.Message ?? "This is not settled yet."),
            _ => Check(key, State.NotChecked, result.Message ?? Unread)
        };
    }

    /// <summary>The control names at most 25 open entries, so a full list means there may be more.</summary>
    private static string Entries(FinancialCloseCheckDto result) => result.RecordIds.Count(static id => id.StartsWith("event:", StringComparison.Ordinal)) switch
    {
        0 => "An accepted statement needs a decision before its entries can be checked.",
        1 => "1 statement entry is not posted or excluded yet.",
        >= 25 => "25 or more statement entries are not posted or excluded yet.",
        var count => $"{count} statement entries are not posted or excluded yet."
    };

    private static LedgerMonthCloseCheckDto Trades(LedgerStatementTradesReviewDto review, bool open)
    {
        var waiting = review.Trades.Where(static trade => trade.Status is LedgerStatementTradeStatus.Ready or LedgerStatementTradeStatus.Blocked)
            .Select(static trade => $"{Date(trade.TradeDate)} {(trade.Side == LedgerStatementTradeSide.Buy ? "bought" : "sold")} {trade.Quantity} {trade.Symbol}: {trade.Reason ?? "ready to post"}").ToArray();
        if (waiting.Length > 0)
            return Check(Keys.Trades, State.Open, waiting.Length == 1 ? "1 trade is not in the books yet." : $"{waiting.Length} trades are not in the books yet.", waiting);
        // A closed period refuses new trades. That is no problem when none is waiting.
        return open && review.Blockers.Count > 0 ? Check(Keys.Trades, State.Open, "Purchases and sales are not settled yet.", review.Blockers)
            : Check(Keys.Trades, State.Done, review.Trades.Count == 0 ? "The accepted statements show no trades." : "Every trade on the accepted statements is in the books or excluded.");
    }

    private async Task<LedgerMonthCloseCheckDto> JournalsAsync(Scope scope, CancellationToken ct)
    {
        var pending = (await drafts.ListAsync(scope.Book.FundProfileId, scope.Book.LedgerBookId, ct, scope.TenantId, scope.CompanyId).ConfigureAwait(false))
            .Where(draft => LedgerBookPeriodRules.IsPending(draft, scope.Period)).DistinctBy(static draft => draft.JournalEntryId)
            .OrderBy(static draft => draft.AccountingDate).Select(static draft => $"{Date(draft.AccountingDate)} {draft.Memo}".TrimEnd()).ToArray();
        return pending.Length == 0 ? Check(Keys.Journals, State.Done, "No prepared journal is waiting.")
            : Check(Keys.Journals, State.Open, pending.Length == 1 ? "1 prepared journal is not posted yet." : $"{pending.Length} prepared journals are not posted yet.", pending);
    }

    private async Task<(LedgerMonthCloseTrialBalanceDto?, LedgerMonthCloseCheckDto)> TrialBalanceAsync(Scope scope, CancellationToken ct)
    {
        // The ledger works out a period's totals only when it closes to posting.
        if (scope.Period.Status == LedgerPeriodStatusDto.Open)
            return (null, Check(Keys.TrialBalance, State.NotChecked, "The trial balance is checked once the month is closed to posting."));
        var summary = await books.GetPeriodSummaryAsync(scope.Period.PeriodId, ct).ConfigureAwait(false);
        if (summary is null || summary.PeriodId != scope.Period.PeriodId || summary.LedgerBookId != scope.Book.LedgerBookId || summary.AccountingBasis != scope.Period.AccountingBasis)
            return (null, Check(Keys.TrialBalance, State.NotChecked, "The month has no trial balance yet."));
        var tied = LedgerBookPeriodRules.Balanced(summary);
        return (new(AccountOpeningReview.Text(summary.TotalDebits), AccountOpeningReview.Text(summary.TotalCredits), tied), tied
            ? Check(Keys.TrialBalance, State.Done, "Debits equal credits, and the account totals add up to them.")
            : Check(Keys.TrialBalance, State.Open, "Debits, credits and the account totals do not agree. Do not lock the month."));
    }

    /// <summary>
    /// Asks the shared close decision, once for each account with a close checklist, and reports whatever the
    /// checks before it do not already show. Nothing that blocks the lock is left out.
    /// </summary>
    private async Task<(bool Ready, IReadOnlyList<LedgerMonthCloseCheckDto>)> DecisionAsync(Scope scope, IReadOnlyList<AccountSummaryDto> members,
        IReadOnlyList<LedgerMonthCloseCheckDto> settled, CancellationToken ct)
    {
        var (book, period) = (scope.Book, scope.Period);
        var started = (await workflows.ListAsync(null, null, null, ct, ledgerBookId: book.LedgerBookId).ConfigureAwait(false))
            .Where(row => Guid.TryParse(row.PeriodId, out var id) ? id == period.PeriodId : string.Equals(row.PeriodId, period.Label, StringComparison.OrdinalIgnoreCase)).ToArray();
        var subjects = started.Length > 0 ? started.Select(static row => (row.FundAccountId, row.PeriodId)).Distinct().ToArray()
            : members.Take(1).Select(row => (FundAccountId: row.AccountId, PeriodId: period.PeriodId.ToString("D"))).ToArray();
        var signOffs = new List<string>();
        var others = new List<string>();
        var ready = started.Length > 0;
        foreach (var (accountId, periodKey) in subjects)
        {
            var account = members.FirstOrDefault(row => row.AccountId == accountId);
            var name = members.Count > 1 && account is not null ? $"{account.DisplayName}: " : string.Empty;
            var center = await closeDecision.GetCommandCenterAsync(book.FundProfileId, book.LedgerBookId, accountId, periodKey,
                account?.EntityId?.ToString("D"), ct, scope.TenantId, scope.CompanyId).ConfigureAwait(false);
            ready &= center.CloseReadiness is { IsReadyToClose: true };
            if (center.CloseReadiness is not { } decision)
            {
                others.Add($"{name}The close decision could not be read.");
                continue;
            }

            var tasks = center.QueueRows.DistinctBy(static row => row.QueueId).ToDictionary(static row => row.QueueId, StringComparer.Ordinal);
            foreach (var blocker in decision.Blockers)
            {
                if (tasks.TryGetValue(blocker.Code, out var task))
                    signOffs.Add($"{name}{task.Title}: {task.ActionLabel}");
                else if (IsWorkflow(blocker.ContributorId))
                {
                    // The checklist's own tasks say more than the fact that some are open.
                    if (started.Length > 0 && (tasks.Count == 0 || blocker.ContributorId is not ("workflow" or "calendar")))
                        signOffs.Add($"{name}{Explain(blocker)}");
                }
                else if (!settled.Any(check => check.Status is State.Open or State.NotChecked && Covers(check.Key, blocker.ContributorId)))
                    others.Add($"{name}{Explain(blocker)}");
            }
        }

        var checks = new List<LedgerMonthCloseCheckDto>();
        var more = others.Distinct(StringComparer.Ordinal).ToArray();
        if (more.Length > 0)
            checks.Add(Check(Keys.Controls, State.Open, "Other close controls still stop the lock.", more));
        checks.Add(started.Length == 0 ? Check(Keys.SignOffs, State.Open, "The close checklist has not been started. It starts when a statement of this month is accepted.")
            : signOffs.Distinct(StringComparer.Ordinal).ToArray() is { Length: > 0 } waiting ? Check(Keys.SignOffs, State.Open, "The close checklist, sign-offs or approval are not finished.", waiting)
            : ready || more.Length > 0 ? Check(Keys.SignOffs, State.Done, "The checklist, sign-offs and approval are complete.")
            : Check(Keys.SignOffs, State.NotChecked, "The sign-offs are read again once the open checks above are settled."));
        return (ready, checks);
    }

    private static bool IsWorkflow(string contributorId)
        => contributorId is "workflow" or "calendar" or "close-plan" or "book-membership" or "workflow-snapshot" or "close-plan-snapshot";

    /// <summary>True when an open check already tells the operator what this blocker says.</summary>
    private static bool Covers(string key, string contributorId) => contributorId switch
    {
        "source-coverage" or "source-coverage-snapshot" or "import-completeness" => key == Keys.Statements,
        "classification" => key is Keys.Entries or Keys.Trades,
        "statement-continuity" => key == Keys.StatementBalances,
        "journal-population" => key is Keys.Journals or Keys.TrialBalance or Keys.SoftClose,
        "subject-scope" => key == Keys.Account,
        _ => false
    };

    private static string Explain(CloseReadinessBlockerDto blocker) => blocker.ContributorId switch
    {
        "workflow" => "The close checklist still has open requirements.",
        "calendar" => "The close calendar still shows open tasks.",
        "close-plan" => "The close plan still needs a sign-off, a late adjustment decided or a problem fixed.",
        "private-capital" => "The lock asks for investor capital records: capital accounts, net asset value and delivered reports. A book without outside investors cannot supply them yet.",
        _ => blocker.Message
    };

    private async Task<LedgerMonthCloseCheckDto> GuardAsync(string key, Func<Task<LedgerMonthCloseCheckDto>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not UnauthorizedAccessException)
        {
            // One unreadable source must not hide the others, and never counts as done.
            logger.LogWarning(ex, "Month close check {Check} could not be read", key);
            return Check(key, State.NotChecked, Unread);
        }
    }

    private static LedgerMonthCloseCheckDto Check(string key, State status, string summary, IReadOnlyList<string>? items = null)
        => Limit(new(key, status, summary, items?.Count ?? 0, items ?? []));

    private static LedgerMonthCloseCheckDto Limit(LedgerMonthCloseCheckDto check)
        => check.Items.Count > MaxItems ? check with { Items = [.. check.Items.Take(MaxItems)] } : check;

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Scope(LedgerBookDto Book, LedgerPeriodDto Period, string TenantId, string CompanyId, string Actor);
}
