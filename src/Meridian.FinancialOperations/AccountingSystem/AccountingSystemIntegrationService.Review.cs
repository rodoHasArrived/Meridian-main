using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class AccountingSystemIntegrationService
{
    internal async Task ValidateReviewedTransferAsync(ExternalGlReviewExportDto transfer,
        AccountingSystemImportDetailDto source, CancellationToken ct)
    {
        var scope = transfer.Scope;
        var accounts = source.ChartAccounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
        var lines = transfer.Documents.SelectMany(d => d.Lines.Select(line =>
            new ExternalGlExportLineDto(line.LineId.ToString("D"), d.JournalId.ToString("D"),
                AccountingSystemReconciliationStatusDto.MissingExternal, line.MeridianAccount,
                line.ExternalAccountId!, accounts[line.ExternalAccountId!].DisplayName, transfer.Currency,
                line.Debit, line.Credit, line.Debit - line.Credit,
                ExternalDimensions: new(ExternalGlDimensions: line.Dimensions), EvidenceLinks: transfer.EvidenceLinks))).ToArray();
        var issues = await ValidateProviderExportAsync(scope.ProviderId, scope.FundProfileId, scope.LedgerBookId,
            source.Summary.PeriodStart, source.Summary.PeriodEnd, lines, transfer.EvidenceLinks, scope.TenantId,
            scope.CompanyId, ct, source).ConfigureAwait(false);
        if (issues.Any(i => i.Severity == AccountingConfigurationValidationSeverityDto.Critical))
            throw new InvalidOperationException("Resolve the provider-specific export controls and retain the required evidence.");
    }
}
