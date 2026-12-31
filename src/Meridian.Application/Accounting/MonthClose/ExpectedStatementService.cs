using System.Collections.Frozen;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Application.Accounting.MonthClose;

/// <summary>The expected statements were not listed. The message is safe to show.</summary>
public sealed class ExpectedStatementException(string message) : InvalidOperationException(message);

/// <summary>
/// Lists the statements one account needs for a whole month. It names the account and institution the way its
/// imports do, so nobody has to type an account number, and leaves every check to <see cref="StatementCoverageService"/>.
/// </summary>
public sealed class ExpectedStatementService(
    StatementCoverageService coverage, IStatementRunWorkflowService imports, IAccountQueryService accounts, ILedgerBookService books, TimeProvider? timeProvider = null)
{
    /// <summary>Days a statement may arrive after the month ends, or after it is first listed, before it counts as late.</summary>
    public const int DaysAllowed = 30;
    private static readonly FrozenSet<string> Known = FrozenSet.ToFrozenSet(["Activity", "Positions", "Cash"], StringComparer.Ordinal);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Returns false when the account or the period is not in the book. Statements already listed stay as they are.</summary>
    public async Task<bool> ExpectAsync(LedgerBookDto book, ExpectLedgerMonthStatementsRequest request, string tenantId, string companyId, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var wanted = (request.Datasets ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0 || !wanted.All(Known.Contains))
            throw new ExpectedStatementException("Choose activity, holdings or cash.");
        var period = (await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: book.LedgerBookId), ct).ConfigureAwait(false))
            .SingleOrDefault(row => row.PeriodId == request.PeriodId && row.LedgerBookId == book.LedgerBookId);
        var account = await accounts.GetAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        if (period is null || account is null || account.AccountId != request.AccountId || !LedgerBookPeriodRules.IsMember(book, period, account))
            return false;
        if (period.Status != LedgerPeriodStatusDto.Open)
            throw new ExpectedStatementException("The month is not open. Reopen it before changing what it needs.");

        var retained = (await imports.ListImportsAsync(ct).ConfigureAwait(false))
            .Where(row => Guid.TryParse(row.FundAccountId, out var id) && id == account.AccountId).MaxBy(static row => row.ImportedAtUtc);
        var (institution, external) = retained is null ? Identity(account) : (retained.SourceInstitution, retained.ExternalAccountId);
        if (string.IsNullOrWhiteSpace(institution) || string.IsNullOrWhiteSpace(external))
            throw new ExpectedStatementException("The account names no institution or account number. Set both on the account, or import its first statement.");

        var window = new CoveragePeriod(tenantId, companyId, new StatementAccountingScope(book.FundProfileId, book.LedgerBookId, period.PeriodId, period.EndDate), period.StartDate);
        var listed = (await coverage.ReadAsync(new(book.FundProfileId, book.LedgerBookId, account.AccountId, account.EntityId?.ToString("D"), period.PeriodId.ToString("D")), tenantId, companyId, ct).ConfigureAwait(false))?
            .Rows.Where(row => row.Expectation.Source.AccountId == account.AccountId).Select(static row => row.Expectation.Source.Dataset).ToHashSet(StringComparer.Ordinal) ?? [];
        var monthEnd = new DateTimeOffset(period.EndDate.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var now = _time.GetUtcNow();
        foreach (var dataset in wanted.Where(dataset => !listed.Contains(dataset)))
        {
            try
            {
                await coverage.DeclareAsync(window, new(account.AccountId, institution, external, dataset, period.StartDate, period.EndDate,
                    (monthEnd > now ? monthEnd : now).AddDays(DaysAllowed)), actor, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                throw new ExpectedStatementException("The account is not ready for statements of this book. Check its owner, institution and account number.");
            }
        }
        return true;
    }

    /// <summary>How the first import of an account will most likely name it. Intake accepts each of these.</summary>
    internal static (string? Institution, string? External) Identity(AccountSummaryDto account)
        => (First(account.Institution, account.BankDetails?.BankName),
            First(account.CustodianDetails?.SubAccountNumber, account.BankDetails?.AccountNumber, account.BankDetails?.Iban, account.AccountCode));

    private static string? First(params string?[] values) => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
