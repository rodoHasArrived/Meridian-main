using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Ledger;
using Meridian.ProviderSdk.AccountingSystem;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class AccountingSystemIntegrationService
{
    internal bool HasJournalCoverage(ExternalGlReviewScope scope, AccountingSystemImportDetailDto import, string currency)
    {
        var summary = import.Summary;
        var provider = _providers.FirstOrDefault(p => SameId(p.ProviderId, scope.ProviderId));
        if (provider is not IAccountingSystemConnectionMetadataProvider ||
            provider.Capabilities is not
            {
                SupportsChartOfAccounts: true, SupportsJournalEntries: true,
                SupportsTrialBalance: true, JournalPopulationSource: { Length: > 0 } source
            } ||
            summary.JournalCoverage is not { } receipt || receipt.Source != source || receipt.Currency != currency ||
            summary.SourceConnectionId is null || summary.SourceConnectionId == LocalSourceId(scope.ProviderId) ||
            !SameId(summary.ProviderId, scope.ProviderId) || summary.State != AccountingSystemImportStateDto.Imported ||
            summary.ChartAccountCount != import.ChartAccounts.Count || summary.TrialBalanceLineCount != import.TrialBalance.Count ||
            summary.JournalEntryCount != import.JournalEntries.Count || receipt.TotalDebits != receipt.TotalCredits)
            return false;

        return receipt == AccountingSystemJournalCoverageDto.FromRead(source, summary.PeriodStart, summary.PeriodEnd,
                currency, import.JournalEntries) && summary.ContentHash == ComputeImportContentHash(
                summary, import.ChartAccounts, import.JournalEntries, import.TrialBalance);
    }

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
