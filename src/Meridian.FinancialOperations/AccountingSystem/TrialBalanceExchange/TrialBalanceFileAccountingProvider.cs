using Meridian.Contracts.AccountingSystem;
using Meridian.ProviderSdk.AccountingSystem;

namespace Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;

/// <summary>
/// Registers the file-based trial-balance source with the external-GL integration so retained file
/// imports reconcile through the same path as API connectors. It fetches nothing: content arrives only
/// through the governed preview/accept flow, so an unprompted import returns an explicitly empty result.
/// </summary>
public sealed class TrialBalanceFileAccountingProvider : IAccountingSystemProvider
{
    public string ProviderId => TrialBalanceFileSchema.ProviderId;

    public string DisplayName => TrialBalanceFileSchema.ProviderDisplayName;

    public AccountingSystemProviderCapabilities Capabilities { get; } = new(
        SupportsChartOfAccounts: true,
        SupportsJournalEntries: false,
        SupportsTrialBalance: true,
        SupportsPosting: false,
        EvidenceKinds: ["TrialBalanceFile", "TrialBalanceFileReceipt"]);

    public Task<AccountingSystemImportDetailDto> ImportAsync(
        AccountingSystemImportRequestDto request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        request ??= new AccountingSystemImportRequestDto();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var periodEnd = request.PeriodEnd ?? today;
        var periodStart = request.PeriodStart ?? periodEnd;
        var summary = new AccountingSystemImportSummaryDto(
            ImportId: $"{ProviderId}-none",
            ProviderId: ProviderId,
            ProviderDisplayName: DisplayName,
            FundProfileId: string.IsNullOrWhiteSpace(request.FundProfileId) ? "default-fund" : request.FundProfileId.Trim(),
            LedgerBookId: request.LedgerBookId,
            State: AccountingSystemImportStateDto.Previewed,
            PeriodStart: periodStart,
            PeriodEnd: periodEnd,
            ImportedAtUtc: DateTimeOffset.UtcNow,
            ChartAccountCount: 0,
            JournalEntryCount: 0,
            TrialBalanceLineCount: 0,
            EvidenceReferences: [],
            Warnings: ["No trial-balance file has been accepted for this scope. Preview and accept a meridian.trial-balance v1 file first."],
            TenantId: request.TenantId,
            CompanyId: request.CompanyId);
        return Task.FromResult(new AccountingSystemImportDetailDto(summary, [], [], []));
    }
}
