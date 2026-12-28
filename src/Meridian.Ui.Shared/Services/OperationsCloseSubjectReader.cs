using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Verified navigation choices for an Operations detail read. Never an approval or lock authority.</summary>
public sealed class OperationsCloseSubjectReader(ILedgerBookService? books = null,
    IAccountQueryService? accounts = null, IFundProfileTenancyRegistry? ownership = null,
    IAccountingReportPackageService? packages = null)
{
    public async Task<OperationsCloseSubjectDto?> ReadAsync(Guid bookId, Guid accountId, string periodKey,
        Guid workflowId, string? reportId, string? tenant, string? company, CancellationToken ct)
    {
        if (books is null || accounts is null || ownership is null || string.IsNullOrWhiteSpace(tenant)
            || string.IsNullOrWhiteSpace(company) || bookId == Guid.Empty || accountId == Guid.Empty || workflowId == Guid.Empty)
            return null;
        try
        {
            var book = await books.GetBookAsync(bookId, ct).ConfigureAwait(false);
            if (book?.LedgerBookId != bookId || string.IsNullOrWhiteSpace(book.FundProfileId))
                return null;
            var owner = await ownership.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
            if (owner is null || !owner.IsHeldBy(tenant) || !string.Equals(owner.CompanyId, company, StringComparison.OrdinalIgnoreCase) || owner.FundProfileId != book.FundProfileId)
                return null;
            var account = await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (account?.EntityId is not { } entity || entity == Guid.Empty || account.AccountId != accountId
                || !account.IsActive || account.EffectiveFrom > now || account.EffectiveTo <= now
                || !CloseReadinessSubjectSource.BelongsToBook(book, account))
                return null;
            var periods = await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: bookId), ct).ConfigureAwait(false);
            var selected = LedgerPeriodCloseControl.ResolvePeriod(periods, bookId, periodKey);
            if (selected is null)
                return null;
            AccountingCertificationStateDto? state = null;
            if (packages is not null && !string.IsNullOrWhiteSpace(reportId))
            {
                var retained = await packages.ListPackagesAsync(book.FundProfileId, null, bookId,
                    tenantId: tenant, companyId: company, ct: ct).ConfigureAwait(false);
                var matches = retained.Where(p => p.TenantId == tenant && p.CompanyId == company
                    && p.CloseWorkflowId == workflowId && p.FinancialStatements.PackageId == reportId
                    && p.FinancialStatements.LedgerBookId == bookId
                    && LedgerPeriodCloseControl.ResolvePeriod(periods, bookId, p.FinancialStatements.PeriodId)?.PeriodId == selected.PeriodId
                    && OperationsReportPackAuthority.CoversWholeBook(book, p.FinancialStatements.Dimensions)
                    && p.FinancialStatements.FundProfileId == book.FundProfileId
                    && p.FinancialStatements.CertificationState == p.Certification.State).Take(2).ToArray();
                if (matches.Length == 1)
                    state = matches[0].Certification.State;
            }
            return new(new(book.FundProfileId, bookId, accountId, entity.ToString("D"), periodKey),
                account.DisplayName, book.DisplayName, selected.Label, selected.EndDate, selected.Status, state, selected.PeriodId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Keep legacy casework available when close evidence cannot be verified.
            return null;
        }
    }
}
