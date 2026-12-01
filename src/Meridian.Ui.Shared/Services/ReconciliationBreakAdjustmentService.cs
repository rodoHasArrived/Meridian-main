using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Ui.Shared.Services;

/// <summary>Composition for <see cref="ReconciliationBreakAdjustmentService"/>.</summary>
public static class ReconciliationBreakAdjustmentServiceRegistration
{
    public static IServiceCollection AddReconciliationBreakAdjustment(this IServiceCollection services)
    {
        services.TryAddSingleton(sp => new ReconciliationBreakAdjustmentService(
            sp.GetRequiredService<IReconciliationBreakQueueRepository>(),
            sp.GetRequiredService<IManualJournalEntryWorkbenchService>(),
            sp.GetRequiredService<IManualJournalEntryDraftStore>(),
            sp.GetService<IStatementReconciliationCaseworkHandoffService>()));
        return services;
    }
}

/// <summary>A break or journal state that prevents preparing or relying on an adjustment.</summary>
public sealed class ReconciliationBreakAdjustmentConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// Ties a reconciliation break to the adjusting journal that corrects it, in both directions: the
/// journal draft retains the break id, and the break retains an audited evidence link to the
/// journal. It prepares a draft only; submission, approval and posting stay with the manual
/// journal workbench, and resolving the break stays with casework.
/// </summary>
public sealed class ReconciliationBreakAdjustmentService
{
    /// <summary>Evidence-link scheme a break carries for each adjusting journal prepared from it.</summary>
    public const string JournalLinkScheme = "manual-journal://";

    /// <summary>Evidence-link scheme an adjusting journal carries for its break.</summary>
    public const string BreakLinkScheme = "reconciliation-break://";

    private const string CommandSource = "reconciliation-break-adjustment";

    private readonly IReconciliationBreakQueueRepository _breaks;
    private readonly IManualJournalEntryWorkbenchService _workbench;
    private readonly IManualJournalEntryDraftStore _drafts;
    private readonly IStatementReconciliationCaseworkHandoffService? _casework;

    public ReconciliationBreakAdjustmentService(
        IReconciliationBreakQueueRepository breaks,
        IManualJournalEntryWorkbenchService workbench,
        IManualJournalEntryDraftStore drafts,
        IStatementReconciliationCaseworkHandoffService? casework = null)
    {
        _breaks = breaks ?? throw new ArgumentNullException(nameof(breaks));
        _workbench = workbench ?? throw new ArgumentNullException(nameof(workbench));
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _casework = casework;
    }

    public static string BuildJournalLink(string fundProfileId, Guid journalEntryId)
        => $"{JournalLinkScheme}{Uri.EscapeDataString(fundProfileId.Trim())}/{journalEntryId:D}";

    public static string BuildBreakLink(string breakId)
        => BreakLinkScheme + Uri.EscapeDataString(breakId.Trim());

    /// <summary>
    /// Prepares (or returns the already-prepared) adjusting journal draft for an open break and
    /// links the break to it. Idempotent per break: a repeat call returns the same draft.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The break is not visible in the caller's scope.</exception>
    /// <exception cref="ReconciliationBreakAdjustmentConflictException">The break cannot take an adjustment in its current state.</exception>
    public async Task<ReconciliationBreakAdjustmentResult> PrepareAsync(
        ReconciliationBreakQueueScope scope,
        PrepareReconciliationBreakAdjustmentRequest request,
        string actor,
        OperationsActionOriginDto actionOrigin = OperationsActionOriginDto.HumanOperator,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BreakId, nameof(request));
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("A reason is required for an adjusting journal.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.PeriodId) || string.IsNullOrWhiteSpace(request.Currency))
            throw new ArgumentException("Accounting period and currency are required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.DebitAccountPath) || string.IsNullOrWhiteSpace(request.CreditAccountPath))
            throw new ArgumentException("Debit and credit account paths are required.", nameof(request));
        if (string.Equals(request.DebitAccountPath.Trim(), request.CreditAccountPath.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Debit and credit accounts must differ.", nameof(request));

        var item = await _breaks.GetByIdAsync(scope, request.BreakId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Reconciliation break '{request.BreakId}' was not found.");
        if (item.Status is not (ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview))
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Break '{item.BreakId}' is {item.Status}; only an open or in-review break can take an adjusting journal.");
        if (string.IsNullOrWhiteSpace(item.FundProfileId) || item.LedgerBookId is not { } ledgerBookId)
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Break '{item.BreakId}' does not retain a fund profile and ledger book, so no journal can be bound to it.");

        var amount = request.Amount ?? Math.Abs(item.Variance);
        if (amount <= 0m)
            throw new ArgumentException("The adjustment amount must be positive; this break has no variance to default to.", nameof(request));

        var fundProfileId = item.FundProfileId.Trim();
        var tenantId = item.TenantId ?? scope.TenantId;
        var companyId = item.CompanyId ?? scope.CompanyId;
        var draftId = BuildDraftId(tenantId, companyId, item.BreakId);
        var idempotencyKey = "recon-break-adjustment|" + item.BreakId;
        var breakLink = BuildBreakLink(item.BreakId);

        var draft = await _drafts.GetAsync(fundProfileId, draftId, ct, tenantId, companyId).ConfigureAwait(false);
        var alreadyExisted = draft is not null;
        if (draft is not null)
        {
            if (!string.Equals(draft.ReconciliationBreakId, item.BreakId, StringComparison.Ordinal) ||
                draft.LedgerBookId != ledgerBookId)
                throw new ReconciliationBreakAdjustmentConflictException(
                    "The retained adjusting journal identity belongs to another break or ledger book.");
        }
        else
        {
            if (item.Version != request.ExpectedVersion)
                throw new ReconciliationBreakAdjustmentConflictException(
                    $"Break '{item.BreakId}' changed (version {item.Version}, expected {request.ExpectedVersion}); review it again before preparing an adjustment.");

            var currency = request.Currency.Trim().ToUpperInvariant();
            var memo = $"Adjustment for reconciliation break {item.BreakId}: {request.Reason.Trim()}";
            var entityId = string.IsNullOrWhiteSpace(request.EntityId) ? null : request.EntityId.Trim();
            var prepared = new ManualJournalEntryDraftDto(
                JournalEntryId: draftId,
                Status: ManualJournalEntryStatusDto.Draft,
                FundProfileId: fundProfileId,
                LedgerBookId: ledgerBookId,
                AccountingBasis: AccountingBasisKindDto.Primary,
                AccountingDate: request.AccountingDate,
                PeriodId: request.PeriodId.Trim(),
                EntityId: entityId,
                FundNodeId: null,
                Currency: currency,
                Memo: memo,
                PreparedBy: actor,
                CreatedAtUtc: default,
                UpdatedAtUtc: default,
                Version: 0,
                Lines:
                [
                    new ManualJournalEntryLineDto(
                        "adjustment-debit", AccountingTemplateLineSideDto.Debit, amount, currency,
                        request.DebitAccountPath.Trim(), EntityId: entityId, Description: memo, EvidenceLink: breakLink),
                    new ManualJournalEntryLineDto(
                        "adjustment-credit", AccountingTemplateLineSideDto.Credit, amount, currency,
                        request.CreditAccountPath.Trim(), EntityId: entityId, Description: memo, EvidenceLink: breakLink)
                ],
                EvidenceLinks: [breakLink],
                ValidationIssues: [],
                EntryType: ManualJournalEntryTypeDto.General,
                TreasuryContext: new TreasuryLedgerContextDto(
                    EffectiveDate: request.AccountingDate,
                    IdempotencyKey: idempotencyKey,
                    SettlementReference: "reconciliation-break:" + item.BreakId),
                TenantId: tenantId,
                CompanyId: companyId)
            {
                IsAdjustingEntry = true,
                ReconciliationBreakId = item.BreakId,
                DataProvenanceToken = item.DataProvenanceToken
            };
            var save = new SaveManualJournalEntryDraftRequest(
                prepared, actor, CorrelationId: idempotencyKey, EvidenceLinks: [breakLink],
                LedgerBookId: ledgerBookId, TenantId: tenantId, CompanyId: companyId);
            // Only the trusted path may state the server-retained break link.
            draft = _workbench is ManualJournalEntryWorkbenchService trusted
                ? await trusted.SaveAutomatedDraftAsync(save, ct).ConfigureAwait(false)
                : await _workbench.SaveDraftAsync(save, ct).ConfigureAwait(false);
        }

        // Link second: a failure here leaves a draft that names its break, and a repeat call
        // completes the link without creating another journal.
        var journalLink = BuildJournalLink(fundProfileId, draft.JournalEntryId);
        if (!(item.EvidenceLinks ?? []).Contains(journalLink, StringComparer.OrdinalIgnoreCase))
        {
            var command = new ReconciliationCaseworkCommand(
                item.BreakId,
                ReconciliationCaseworkAction.LinkEvidence,
                actor,
                CommandId: "break-adjustment-link:" + draft.JournalEntryId.ToString("N"),
                CorrelationId: idempotencyKey,
                Source: CommandSource,
                ExpectedVersion: item.Version,
                Reason: request.Reason.Trim(),
                Note: $"Adjusting journal {draft.JournalEntryId:D} prepared for this break.",
                EvidenceLinks: [journalLink],
                ActionOrigin: actionOrigin);
            var transition = _casework is not null
                ? await _casework.ApplyAsync(scope, command, ct).ConfigureAwait(false)
                : await _breaks.ApplyCaseworkCommandAsync(scope, command, ct).ConfigureAwait(false);
            if (transition.Status != ReconciliationBreakQueueTransitionStatus.Success || transition.Item is null)
                throw new ReconciliationBreakAdjustmentConflictException(
                    $"Adjusting journal {draft.JournalEntryId:D} was prepared, but linking it to break '{item.BreakId}' failed: " +
                    $"{transition.Error ?? transition.Status.ToString()}. Retry to complete the link.");
            item = transition.Item;
        }

        return new ReconciliationBreakAdjustmentResult(draft, item, alreadyExisted);
    }

    /// <summary>
    /// Returns why a break cannot be resolved or signed off yet: it has a linked adjusting journal
    /// that is still on its way to the ledger. Null when nothing blocks. A rejected, reversed or
    /// rebooked adjustment does not block; the break is then resolved on its own merits.
    /// </summary>
    public async Task<string?> GetResolutionBlockerAsync(ReconciliationBreakQueueItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        foreach (var link in (item.EvidenceLinks ?? [])
                     .Where(static value => value.StartsWith(JournalLinkScheme, StringComparison.OrdinalIgnoreCase)))
        {
            var parts = link[JournalLinkScheme.Length..].Split('/', 2);
            if (parts.Length != 2 || !Guid.TryParse(parts[1], out var journalEntryId))
                return $"Break '{item.BreakId}' retains an unreadable adjusting-journal link '{link}'.";

            var fundProfileId = Uri.UnescapeDataString(parts[0]);
            var draft = await _drafts.GetAsync(fundProfileId, journalEntryId, ct, item.TenantId, item.CompanyId).ConfigureAwait(false);
            if (draft is null)
                return $"Adjusting journal {journalEntryId:D} linked to break '{item.BreakId}' could not be found.";
            if (draft.Status is ManualJournalEntryStatusDto.Draft
                or ManualJournalEntryStatusDto.NeedsFix
                or ManualJournalEntryStatusDto.Submitted
                or ManualJournalEntryStatusDto.Approved)
            {
                return $"Adjusting journal {journalEntryId:D} for break '{item.BreakId}' is {draft.Status}; " +
                       "post it or reject it before resolving the break.";
            }
        }

        return null;
    }

    private static Guid BuildDraftId(string tenantId, string companyId, string breakId)
    {
        var seed = $"reconciliation-break-adjustment|tenant={tenantId.Trim().ToLowerInvariant()}|company={companyId.Trim().ToLowerInvariant()}|break={breakId.Trim()}";
        return new Guid(Sha256Digest.ComputeBytesUtf8(seed).AsSpan(0, 16));
    }
}
