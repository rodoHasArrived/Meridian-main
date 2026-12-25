using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Banking;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>Read through the existing statement and accounting authorities on every review.
/// A case is a pointer to a comparison, never a source of client-editable journal amounts.</summary>
internal sealed partial class BankJournalReviewAdapter(
    IStatementRunWorkflowService? runs,
    IStatementReconciliationIntakeAuthority? authority,
    IAccountingConfigurationService? configuration,
    IReconciliationBreakQueueRepository? cases = null,
    IAccountQueryService? accounts = null,
    IPrivateCapitalStore? capital = null,
    IBankingStore? banking = null,
    TimeProvider? timeProvider = null,
    ILedgerJournalStore? journals = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private const string Unavailable = "Bank evidence or the current accounting setup is unavailable. Refresh the case before preparing an adjustment.";

    /// <summary>The same review in the shape the adjustment service uses to confirm a proposal at save time.</summary>
    internal async Task<(BankJournalProposal? Proposal, string? BlockedReason, string? ExternalAccountId)> ReviewProposalAsync(
        ReconciliationBreakQueueItem item, CancellationToken ct)
    {
        var review = await ReviewAsync(item, ct).ConfigureAwait(false);
        return (review.Proposal, review.BlockedReason, review.ExternalAccountId);
    }

    internal async Task<BankJournalReview> ReviewAsync(ReconciliationBreakQueueItem item, CancellationToken ct)
    {
        if (runs is null || authority is null || configuration is null)
            return BankJournalReview.Block(Unavailable);
        if (item.StatementEvidence is not { Match.BankActivity: not null } evidence ||
            string.IsNullOrWhiteSpace(item.TenantId) || string.IsNullOrWhiteSpace(item.CompanyId) ||
            string.IsNullOrWhiteSpace(evidence.RunId) || item.SourceImportId != evidence.RunId ||
            ReconciliationBreakAdjustmentService.HasJournalLink(item))
            return BankJournalReview.Block("Select an unlinked case with retained bank evidence.");
        try
        {
            var (run, blocked) = await ReadRunAsync(item, evidence, ct).ConfigureAwait(false);
            if (run is null)
                return BankJournalReview.Block(blocked!);

            var chart = await configuration.GetWorkspaceAsync(item.FundProfileId!, item.LedgerBookId!.Value, ct,
                item.TenantId, item.CompanyId).ConfigureAwait(false);
            if (BankJournalProposalPolicy.IsDeposit(item))
                return await WithLoanCashAsync(await ReviewDepositAsync(item, run, chart, ct).ConfigureAwait(false), item, run, chart, ct).ConfigureAwait(false);
            if (BankJournalProposalPolicy.IsPayment(item))
                return await WithLoanCashAsync(await ReviewPaymentAsync(item, run, chart, ct).ConfigureAwait(false), item, run, chart, ct).ConfigureAwait(false);
            return BankJournalProposalPolicy.IsTransfer(item)
                ? await ReviewTransferAsync(item, run, chart, ct).ConfigureAwait(false)
                : BankJournalProposalPolicy.Evaluate(item, run, chart);
        }
        catch (StatementReconciliationIntakeAuthorityException)
        {
            return BankJournalReview.Block("Check the account, primary ledger book and open accounting period before preparing a journal.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
            or NotSupportedException or System.Data.Common.DbException or UnauthorizedAccessException or JsonException)
        {
            return BankJournalReview.Block(Unavailable);
        }
    }

    private async Task<(StatementRunWorkflowResult? Run, string? BlockedReason)> ReadRunAsync(
        ReconciliationBreakQueueItem item, RetainedStatementCaseEvidence evidence, CancellationToken ct)
    {
        const string stale = "Resume the bank statement report and review its latest cases.";
        var result = await runs!.GetAsync(evidence.RunId, ct).ConfigureAwait(false);
        if (result?.Import.AccountingScope is not { } scope || result.BankReview?.Current != true ||
            scope.LedgerBookId != item.LedgerBookId || scope.FundProfileId != item.FundProfileId ||
            result.Import.ImportId != evidence.RunId)
            return (null, stale);

        var import = result.Import;
        var verified = await authority!.ResolveAccountingScopeAsync(new(item.TenantId!, item.CompanyId!,
            import.FundAccountId, import.ExternalAccountId, import.SourceInstitution,
            import.StatementPeriodStart, import.StatementPeriodEnd, scope), ct).ConfigureAwait(false);
        return verified == scope ? (result, null) : (null, stale);
    }

    // The tracer picks the opposite movement; each side must then pass the same evidence checks on its own.
    private async Task<BankJournalReview> ReviewTransferAsync(ReconciliationBreakQueueItem item, StatementRunWorkflowResult run,
        AccountingConfigurationWorkspaceDto chart, CancellationToken ct)
    {
        if (cases is null || accounts is null)
            return BankJournalReview.Block(Unavailable);
        var population = await cases.GetAllAsync(new ReconciliationBreakQueueScope(item.TenantId!, item.CompanyId!), ct: ct).ConfigureAwait(false);
        var (counterparts, blocked) = BankJournalProposalPolicy.FindTransferCounterparts(item, population);
        if (blocked is not null)
            return BankJournalReview.Block(blocked);
        if (await SideAsync(item, run).ConfigureAwait(false) is not { } own)
            return BankJournalReview.Block(Unavailable);

        var reviews = new List<BankJournalReview>();
        foreach (var candidate in counterparts)
        {
            // A save that stopped halfway leaves one case linked to the shared journal. Only that link may remain.
            var sends = item.StatementEvidence!.Match.BankActivity!.Classifications![0].Amount.StartsWith('-');
            var shared = ReconciliationBreakAdjustmentService.BuildPreparedJournalLink(sends ? item : candidate);
            if ((candidate.EvidenceLinks ?? []).Any(link => link.StartsWith(ReconciliationBreakAdjustmentService.JournalLinkScheme, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(link, shared, StringComparison.OrdinalIgnoreCase)))
            {
                reviews.Add(BankJournalReview.Block("The other side of this transfer already has its own journal. Review that journal first."));
                continue;
            }
            var (otherRun, otherBlocked) = await ReadRunAsync(candidate, candidate.StatementEvidence!, ct).ConfigureAwait(false);
            reviews.Add(otherRun is null || await SideAsync(candidate, otherRun).ConfigureAwait(false) is not { } other
                ? BankJournalReview.Block($"The other side of this transfer cannot be used yet. {otherBlocked ?? Unavailable}")
                : BankJournalProposalPolicy.EvaluateTransfer(own, other, chart));
        }
        return reviews.Where(review => review.Proposal is not null).ToArray() switch
        {
            [var only] => only,
            [] => reviews.FirstOrDefault() ?? BankJournalReview.Block(Unavailable),
            _ => BankJournalReview.Block("More than one current case holds the other side of this transfer. Resolve the duplicate case first.")
        };

        async Task<BankTransferSide?> SideAsync(ReconciliationBreakQueueItem @case, StatementRunWorkflowResult result)
        {
            var accountId = @case.StatementEvidence!.Match.BankActivity!.AccountId;
            return await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false) is { } account
                ? new(@case, result, account.DisplayName, account.EntityId) : null;
        }
    }
}
