using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Banking;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Contracts.Integrity;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Coordinates manual journal draft editing, validation, evidence, approval submission, and lifecycle actions.
/// </summary>
public sealed partial class ManualJournalEntryWorkbenchService : IManualJournalEntryWorkbenchService, IManualJournalEntryLifecycleService
{
    private const string DefaultFundProfileId = "default-fund";
    private static readonly IReadOnlyDictionary<Guid, string> EmptyJournalEntryCurrencies = new Dictionary<Guid, string>();

    private readonly IManualJournalEntryDraftStore _draftStore;
    private readonly IAccountingConfigurationService _configurationService;
    private readonly IAccountingActionAuditStore _auditStore;
    private readonly ISecurityMasterQueryService? _securityMasterQueryService;
    private readonly ILedgerJournalStore? _journalStore;
    private readonly IGovernedLedgerPostingTarget? _postingTarget;
    private readonly ReportPackWorkflowService? _reportPackWorkflowService;
    private readonly IBankTransactionSource? _bankTransactionSource;
    private readonly IPrivateCapitalStore? _privateCapitalAuthorityStore;
    private readonly IControlledCloseAuthorizationStore? _controlledCloseAuthorizations;
    private readonly Meridian.FinancialOperations.Intercompany.IntercompanyLedgerPostingAuthority? _intercompanyPostingAuthority;
    private readonly IConsolidationFxAuthority? _intercompanyFxAuthority;
    private readonly FundUnitRegisterService? _unitRegister;
    private readonly Meridian.Application.FundStructure.LifecycleLedgerPostingAuthority? _lifecycleCloseAuthority;

    public ManualJournalEntryWorkbenchService(
        IManualJournalEntryDraftStore draftStore,
        IAccountingConfigurationService configurationService,
        IAccountingActionAuditStore auditStore,
        ISecurityMasterQueryService? securityMasterQueryService = null,
        ILedgerJournalStore? journalStore = null,
        ReportPackWorkflowService? reportPackWorkflowService = null,
        IBankTransactionSource? bankTransactionSource = null,
        IGovernedLedgerPostingTarget? postingTarget = null,
        IManualJournalMutationRecoveryStore? mutationRecovery = null,
        IRecurringJournalStore? recurringStore = null,
        IConsolidationDraftGuard? consolidationGuard = null,
        Meridian.Ui.Shared.Evidence.IEvidenceArtifactStore? evidenceArtifacts = null,
        Meridian.FinancialOperations.Ledger.IAccountingPostingCandidatePostService? assetCandidatePosting = null,
        Meridian.FinancialOperations.Ledger.IAssetAccountingEventSpineService? assetAccountingSource = null,
        Func<Meridian.FinancialOperations.Ledger.IAccountingPostingCandidatePostService?>? assetCandidatePostingFactory = null,
        Func<Meridian.FinancialOperations.Ledger.IAssetAccountingEventSpineService?>? assetAccountingSourceFactory = null,
        IPrivateCapitalStore? privateCapitalStore = null,
        IControlledCloseAuthorizationStore? controlledCloseAuthorizations = null,
        Meridian.Application.FundStructure.LifecycleLedgerPostingAuthority? lifecycleCloseAuthority = null,
        Meridian.FinancialOperations.Intercompany.IntercompanyLedgerPostingAuthority? intercompanyPostingAuthority = null,
        IConsolidationFxAuthority? intercompanyFxAuthority = null,
        FundUnitRegisterService? unitRegister = null,
        IAccountQueryService? accountQueries = null,
        Func<IAccountQueryService?>? accountQueriesFactory = null,
        Func<IStatementClassificationDraftGuard?>? classificationGuard = null)
    {
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));
        _configurationService = configurationService ?? throw new ArgumentNullException(nameof(configurationService));
        _auditStore = auditStore ?? throw new ArgumentNullException(nameof(auditStore));
        _securityMasterQueryService = securityMasterQueryService;
        _journalStore = journalStore;
        _postingTarget = postingTarget;
        _reportPackWorkflowService = reportPackWorkflowService;
        _bankTransactionSource = bankTransactionSource;
        _privateCapitalAuthorityStore = privateCapitalStore;
        _controlledCloseAuthorizations = controlledCloseAuthorizations;
        _lifecycleCloseAuthority = lifecycleCloseAuthority;
        _intercompanyPostingAuthority = intercompanyPostingAuthority;
        _intercompanyFxAuthority = intercompanyFxAuthority;
        _unitRegister = unitRegister;
        _mutationRecovery = mutationRecovery ?? DefaultMutationRecoveryFor(draftStore);
        _recurringStore = recurringStore;
        _consolidationGuard = consolidationGuard;
        _assetEvidenceArtifacts = evidenceArtifacts;
        _classificationGuard = classificationGuard;
        _accountQueries = new(() => accountQueries ?? accountQueriesFactory?.Invoke());
        _assetCandidatePosting = new(() => assetCandidatePosting ?? assetCandidatePostingFactory?.Invoke());
        _assetAccountingSource = new(() => assetAccountingSource ?? assetAccountingSourceFactory?.Invoke());
    }

    public async Task<IReadOnlyList<string>> ListFundProfileIdsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fundProfileIds = new List<string>();
        fundProfileIds.AddRange(await _draftStore.ListFundProfileIdsAsync(ct).ConfigureAwait(false));

        if (_journalStore is not null)
        {
            var ledgerBooks = await _journalStore
                .ListLedgerBooksAsync(fundProfileId: null, fundStructureNodeId: null, fundStructureNodeKind: null, ct)
                .ConfigureAwait(false);
            fundProfileIds.AddRange(ledgerBooks.Select(static book => NormalizeFundProfileId(book.FundProfileId)));
        }

        return fundProfileIds
            .Where(static fundProfileId => !string.IsNullOrWhiteSpace(fundProfileId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static fundProfileId => fundProfileId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<BankTransactionDto>> ListBankTransactionsAsync(CancellationToken ct)
    {
        if (_bankTransactionSource is null)
        {
            return [];
        }

        return await _bankTransactionSource
            .GetBankTransactionsAsync(entityId: null, ct)
            .ConfigureAwait(false);
    }

    public async Task<ManualJournalEntryWorkbenchDto> GetWorkbenchAsync(
        string? fundProfileId = null,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedFundProfileId = NormalizeFundProfileId(fundProfileId);
        var normalizedTenantId = NormalizeOptional(tenantId);
        var normalizedCompanyId = NormalizeOptional(companyId);
        var configuration = await _configurationService.GetWorkspaceAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var drafts = await _draftStore.ListAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var audit = await _auditStore.ListAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var bankTransactions = await ListBankTransactionsAsync(ct).ConfigureAwait(false);
        var posted = await BuildPostedPrivateCapitalActivityProjectionAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var reportPackWorkflowRecords = ListFundReportPacks(normalizedFundProfileId, normalizedTenantId, normalizedCompanyId);
        var privateCapitalActivity = PrivateCapitalActivityProjectionBuilder.Build(
            new PrivateCapitalActivityProjectionInput(
                normalizedFundProfileId,
                ledgerBookId,
                drafts,
                audit,
                bankTransactions,
                posted,
                reportPackWorkflowRecords));

        return new ManualJournalEntryWorkbenchDto(
            normalizedFundProfileId,
            ledgerBookId,
            DateTimeOffset.UtcNow,
            configuration.LedgerBooks,
            configuration.ChartOfAccounts,
            drafts,
            audit,
            privateCapitalActivity);
    }

    public async Task<PrivateCapitalActivityProjectionDto> GetPrivateCapitalActivityAsync(
        string? fundProfileId = null,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedFundProfileId = NormalizeFundProfileId(fundProfileId);
        var normalizedTenantId = NormalizeOptional(tenantId);
        var normalizedCompanyId = NormalizeOptional(companyId);
        var drafts = await _draftStore.ListAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var audit = await _auditStore.ListAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var bankTransactions = await ListBankTransactionsAsync(ct).ConfigureAwait(false);
        var posted = await BuildPostedPrivateCapitalActivityProjectionAsync(normalizedFundProfileId, ledgerBookId, ct, normalizedTenantId, normalizedCompanyId).ConfigureAwait(false);
        var reportPackWorkflowRecords = ListFundReportPacks(normalizedFundProfileId, normalizedTenantId, normalizedCompanyId);
        return PrivateCapitalActivityProjectionBuilder.Build(
            new PrivateCapitalActivityProjectionInput(
                normalizedFundProfileId,
                ledgerBookId,
                drafts,
                audit,
                bankTransactions,
                posted,
                reportPackWorkflowRecords));
    }

    /// <summary>
    /// Every report pack for the fund, limited to the tenant and company when the caller supplies them.
    /// Fund ids are not unique across tenants, and a cap across funds could drop the fund's own packs.
    /// </summary>
    private IReadOnlyList<ReportPackWorkflowRecordDto> ListFundReportPacks(
        string fundProfileId,
        string? tenantId,
        string? companyId) =>
        (_reportPackWorkflowService?.ListRecordsForFundProfile(fundProfileId) ?? [])
            .Where(record => (tenantId is null || string.Equals(record.TenantId, tenantId, StringComparison.Ordinal))
                && (companyId is null || string.Equals(record.CompanyId, companyId, StringComparison.Ordinal)))
            .ToArray();

    private async Task<PostedPrivateCapitalActivityProjection?> BuildPostedPrivateCapitalActivityProjectionAsync(
        string fundProfileId,
        Guid? ledgerBookId,
        CancellationToken ct,
        string? tenantId,
        string? companyId)
    {
        if (_journalStore is null)
        {
            return null;
        }

        var periods = await _journalStore
            .ListPeriodsAsync(ledgerBookId, status: null, fundProfileId, fundStructureNodeId: null, ct)
            .ConfigureAwait(false);
        if (periods.Count == 0)
        {
            return new PostedPrivateCapitalActivityProjection(new PrivateCapitalFundEventLedgerProjection([]), EmptyJournalEntryCurrencies);
        }

        var ledger = new Meridian.Ledger.Ledger();
        var journalEntryIds = new HashSet<Guid>();
        var journalEntryCurrencies = new Dictionary<Guid, string>();
        var ledgerBookCurrencies = new Dictionary<Guid, string>();
        foreach (var period in periods.OrderBy(static item => item.StartDate).ThenBy(static item => item.PeriodNo))
        {
            ct.ThrowIfCancellationRequested();
            var bookCurrency = await ResolveLedgerBookCurrencyAsync(period.LedgerBookId, ledgerBookCurrencies, ct).ConfigureAwait(false);
            var records = await _journalStore.GetByPeriodAsync(period.PeriodId, ct).ConfigureAwait(false);
            foreach (var record in records.OrderBy(static item => item.GlobalSequence).ThenBy(static item => item.Entry.Timestamp))
            {
                if (!MatchesPostedTenantScope(record.Entry.Metadata, tenantId, companyId))
                {
                    continue;
                }

                if (journalEntryIds.Add(record.Entry.JournalEntryId))
                {
                    ledger.Post(record.Entry);
                    journalEntryCurrencies[record.Entry.JournalEntryId] = bookCurrency;
                }
            }
        }

        return new PostedPrivateCapitalActivityProjection(
            PrivateCapitalFundEventLedgerProjector.Project(ledger),
            journalEntryCurrencies);
    }


    private static bool MatchesPostedTenantScope(JournalEntryMetadata? metadata, string? tenantId, string? companyId)
    {
        var normalizedTenantId = NormalizeOptional(tenantId);
        var normalizedCompanyId = NormalizeOptional(companyId);
        if (normalizedTenantId is null && normalizedCompanyId is null)
        {
            return true;
        }

        var tags = metadata?.Tags;
        return MatchesPostedScopeTag(tags, "tenantId", normalizedTenantId) &&
               MatchesPostedScopeTag(tags, "companyId", normalizedCompanyId);
    }

    private static bool MatchesPostedScopeTag(
        IReadOnlyDictionary<string, string>? tags,
        string tagName,
        string? expected)
    {
        if (expected is null)
        {
            return true;
        }

        return tags is not null &&
               tags.TryGetValue(tagName, out var actual) &&
               string.Equals(NormalizeOptional(actual), expected, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> ResolveLedgerBookCurrencyAsync(
        Guid? ledgerBookId,
        Dictionary<Guid, string> cache,
        CancellationToken ct)
    {
        if (ledgerBookId is not { } resolvedLedgerBookId)
        {
            return "USD";
        }

        if (cache.TryGetValue(resolvedLedgerBookId, out var cached))
        {
            return cached;
        }

        var book = _journalStore is null
            ? null
            : await _journalStore.GetLedgerBookAsync(resolvedLedgerBookId, ct).ConfigureAwait(false);
        var currency = NormalizeCurrency(book?.BaseCurrency);
        cache[resolvedLedgerBookId] = currency;
        return currency;
    }

    public Task<ManualJournalEntryDraftDto> SaveDraftAsync(
        SaveManualJournalEntryDraftRequest request, CancellationToken ct = default)
        => ExecuteSaveMutationAsync(request, trustedAutomatedIntake: false, ct);

    internal Task<ManualJournalEntryDraftDto> SaveAutomatedDraftAsync(
        SaveManualJournalEntryDraftRequest request, CancellationToken ct)
        => ExecuteSaveMutationAsync(request, trustedAutomatedIntake: true, ct);

    private Task<ManualJournalEntryDraftDto> ExecuteSaveMutationAsync(
        SaveManualJournalEntryDraftRequest request, bool trustedAutomatedIntake, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Draft);
        EnsureConsistentMutationScope(request.TenantId, request.Draft.TenantId, "tenant");
        EnsureConsistentMutationScope(request.CompanyId, request.Draft.CompanyId, "company");
        return ExecuteMutationAsync(trustedAutomatedIntake ? "automated-save" : "save", request,
            request.Draft.FundProfileId, request.Draft.JournalEntryId, request.Draft.Version,
            NormalizeOptional(request.TenantId) ?? request.Draft.TenantId,
            NormalizeOptional(request.CompanyId) ?? request.Draft.CompanyId, request.CorrelationId,
            (tenant, company) => SaveDraftCoreAsync(request with { TenantId = tenant, CompanyId = company }, trustedAutomatedIntake, ct), ct);
    }

    private async Task<ManualJournalEntryDraftDto> SaveDraftCoreAsync(
        SaveManualJournalEntryDraftRequest request, bool trustedAutomatedIntake, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsurePeriodUnlocked(request.PeriodIsLocked, "save manual journal entry drafts");
        var requestedTenantId = NormalizeOptional(request.TenantId) ?? NormalizeOptional(request.Draft.TenantId);
        var requestedCompanyId = NormalizeOptional(request.CompanyId) ?? NormalizeOptional(request.Draft.CompanyId);
        var existing = await _draftStore.GetAsync(
            request.Draft.FundProfileId,
            request.Draft.JournalEntryId,
            ct,
            requestedTenantId,
            requestedCompanyId).ConfigureAwait(false);
        if (!trustedAutomatedIntake && IsConsolidationDraft(request.Draft) &&
            (existing is null || !IsConsolidationDraft(existing)))
        {
            throw new InvalidOperationException("Consolidation drafts require authoritative consolidation intake; rerun consolidation to prepare an elimination.");
        }
        if (!trustedAutomatedIntake && request.Draft.ThreeWayFeeCorrection is not null
            && existing?.ThreeWayFeeCorrection is null)
            throw new InvalidOperationException("Reconciliation fee evidence requires server-authorized preparation from retained source observations.");
        EnsureAssetAccountingSaveAuthority(request.Draft, existing, trustedAutomatedIntake);
        EnsureOpeningBalanceSaveAuthority(request.Draft, existing, trustedAutomatedIntake);
        EnsureClassificationSaveAuthority(request, existing, trustedAutomatedIntake);
        // The case may link its rejected journal to another open item. The server then states the source facts again.
        var relinked = trustedAutomatedIntake && existing is { Status: ManualJournalEntryStatusDto.Rejected, BankMovement: { SettlementId: not null } rejected } &&
            request.Draft.BankMovement is { SettlementId: not null } movement && movement.FinancialAccountId == rejected.FinancialAccountId &&
            string.Equals(movement.ExternalTransactionId, rejected.ExternalTransactionId, StringComparison.OrdinalIgnoreCase) &&
            request.Draft.ReconciliationBreakId == existing.ReconciliationBreakId;
        var normalizedDraft = await NormalizeAndValidateAsync(request.Draft with
        {
            TenantId = requestedTenantId,
            CompanyId = requestedCompanyId,
            PriorPeriodAdjustmentSource = existing is null
                ? (trustedAutomatedIntake ? request.Draft.PriorPeriodAdjustmentSource : null)
                : existing.PriorPeriodAdjustmentSource,
            DataProvenanceToken = existing?.DataProvenanceToken is { } retainedToken &&
                Meridian.Contracts.Operations.DataProvenanceExtensions.ParseTokenOrSimulated(retainedToken).IsNonReal()
                    ? retainedToken : request.Draft.DataProvenanceToken,
            IsAdjustingEntry = existing?.IsAdjustingEntry == true || request.Draft.IsAdjustingEntry,
            CurrencyEvidenceVersion = existing?.CurrencyEvidenceVersion
                ?? (trustedAutomatedIntake && request.Draft.ThreeWayFeeCorrection is not null ? 1 : 0),
            ThreeWayFeeCorrection = existing is null
                ? (trustedAutomatedIntake ? request.Draft.ThreeWayFeeCorrection : null)
                : existing.ThreeWayFeeCorrection,
            // Automated evidence grades are server-produced accounting-control facts. A browser or
            // WPF resave may edit the draft, but cannot clear, replace, or upgrade the retained grade.
            AutomationEvidenceAssessment = existing is null
                ? request.Draft.AutomationEvidenceAssessment
                : existing.AutomationEvidenceAssessment,
            IntercompanyRefreshRequestId = trustedAutomatedIntake ? request.Draft.IntercompanyRefreshRequestId : existing?.IntercompanyRefreshRequestId,
            IntercompanyRefreshRequestDigest = trustedAutomatedIntake ? request.Draft.IntercompanyRefreshRequestDigest : existing?.IntercompanyRefreshRequestDigest,
            IntercompanyProposalId = existing?.IntercompanyProposalId ?? (trustedAutomatedIntake ? request.Draft.IntercompanyProposalId : null),
            IntercompanyProposalSourceDigest = existing?.IntercompanyProposalSourceDigest ?? (trustedAutomatedIntake ? request.Draft.IntercompanyProposalSourceDigest : null),
            IntercompanyFx = trustedAutomatedIntake && existing?.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.NeedsFix or ManualJournalEntryStatusDto.Rejected
                ? request.Draft.IntercompanyFx : existing?.IntercompanyFx ?? (trustedAutomatedIntake ? request.Draft.IntercompanyFx : null),
            // Only the accrual service may state or recompute provenance, and only before human review begins.
            IntercompanyAccrualEvidenceJson = trustedAutomatedIntake && CanReplaceAccrualEvidence(existing)
                ? request.Draft.IntercompanyAccrualEvidenceJson : existing?.IntercompanyAccrualEvidenceJson,
            IntercompanyAccrualEvidenceDigest = trustedAutomatedIntake && CanReplaceAccrualEvidence(existing)
                ? request.Draft.IntercompanyAccrualEvidenceDigest : existing?.IntercompanyAccrualEvidenceDigest,
            PrivateCapitalAuthorityJson = existing is null || relinked
                ? (trustedAutomatedIntake ? request.Draft.PrivateCapitalAuthorityJson : null)
                : existing.PrivateCapitalAuthorityJson,
            DistributionDeclarationJson = existing is null
                ? (trustedAutomatedIntake ? request.Draft.DistributionDeclarationJson : null)
                : existing.DistributionDeclarationJson,
            // The break link is a control fact: only governed preparation states it, once.
            ReconciliationBreakId = existing is null
                ? (trustedAutomatedIntake ? NormalizeOptional(request.Draft.ReconciliationBreakId) : null)
                : existing.ReconciliationBreakId,
            // What the first reviewer saw and attached stays with the journal.
            EvidenceAttachments = relinked ? existing!.EvidenceAttachments : request.Draft.EvidenceAttachments,
            LifecycleTransitions = relinked ? existing!.LifecycleTransitions : request.Draft.LifecycleTransitions,
            BankMovement = existing is null || relinked
                ? (trustedAutomatedIntake ? request.Draft.BankMovement : null)
                : existing.BankMovement,
            TreasuryContext = existing is not null && !relinked &&
                (existing.PrivateCapitalAuthorityJson is not null ||
                 DistributionDeclarationDraftProducer.IsDeclarationDraft(existing) ||
                 FundUnitCapitalJournals.IsRegisterKey(existing.TreasuryContext?.IdempotencyKey) ||
                 existing.RequiresRecurringJournalEvidence || existing.RecurringJournalEvidenceJson is not null ||
                 RecurringJournalEvidenceGuard.IsRecurring(existing.TreasuryContext?.IdempotencyKey) ||
                 existing.RequiresValuationMarkEvidence || existing.ValuationMarkEvidenceJson is not null ||
                 ValuationMarkEvidenceGuard.IsValuation(existing.TreasuryContext?.IdempotencyKey) ||
                 IsConsolidationDraft(existing) || existing.PriorPeriodAdjustmentSource is not null || IsOpeningCorrectionDraft(existing) ||
                 // A file-imported draft answers for its source journal; a resave cannot re-key it.
                 Meridian.FinancialOperations.Ledger.Exchange.JournalFileStaging.IsImportIdentity(existing.TreasuryContext?.IdempotencyKey))
                ? (request.Draft.TreasuryContext ?? existing.TreasuryContext) is { } valuationContext
                    ? valuationContext with { IdempotencyKey = existing.TreasuryContext?.IdempotencyKey }
                    : existing.TreasuryContext
                : request.Draft.TreasuryContext,
            RecurringJournalEvidenceJson = existing is null
                ? (trustedAutomatedIntake ? request.Draft.RecurringJournalEvidenceJson : null)
                : existing.RecurringJournalEvidenceJson,
            RecurringJournalEvidenceDigest = existing is null
                ? (trustedAutomatedIntake ? request.Draft.RecurringJournalEvidenceDigest : null)
                : existing.RecurringJournalEvidenceDigest,
            ReversalOfJournalEntryId = existing is not null && (existing.RecurringJournalEvidenceJson is not null || IsConsolidationDraft(existing) || existing.PriorPeriodAdjustmentSource is not null || IsOpeningCorrectionDraft(existing)) ? existing.ReversalOfJournalEntryId : request.Draft.ReversalOfJournalEntryId,
            RebookedFromJournalEntryId = existing is not null && (existing.RecurringJournalEvidenceJson is not null || IsConsolidationDraft(existing) || existing.PriorPeriodAdjustmentSource is not null || IsOpeningCorrectionDraft(existing)) ? existing.RebookedFromJournalEntryId : request.Draft.RebookedFromJournalEntryId,
            Reversal = existing is not null && (existing.RecurringJournalEvidenceJson is not null || IsConsolidationDraft(existing) || existing.PriorPeriodAdjustmentSource is not null || IsOpeningCorrectionDraft(existing)) ? existing.Reversal : request.Draft.Reversal,
            Rebook = existing is not null && (existing.RecurringJournalEvidenceJson is not null || IsConsolidationDraft(existing) || existing.PriorPeriodAdjustmentSource is not null || IsOpeningCorrectionDraft(existing)) ? existing.Rebook : request.Draft.Rebook,
            RequiresRecurringJournalEvidence = existing?.RequiresRecurringJournalEvidence == true ||
                existing?.RecurringJournalEvidenceJson is not null || request.Draft.RequiresRecurringJournalEvidence ||
                RecurringJournalEvidenceGuard.IsRecurring(existing?.TreasuryContext?.IdempotencyKey) ||
                RecurringJournalEvidenceGuard.IsRecurring(request.Draft.TreasuryContext?.IdempotencyKey) ||
                request.Draft.RecurringJournalEvidenceJson is not null,
            ValuationMarkEvidenceJson = existing is null
                ? (trustedAutomatedIntake ? request.Draft.ValuationMarkEvidenceJson : null)
                : existing.ValuationMarkEvidenceJson,
            ValuationMarkEvidenceDigest = existing is null
                ? (trustedAutomatedIntake ? request.Draft.ValuationMarkEvidenceDigest : null)
                : existing.ValuationMarkEvidenceDigest,
            RequiresValuationMarkEvidence = existing?.RequiresValuationMarkEvidence == true ||
                ValuationMarkEvidenceGuard.IsValuation(existing?.TreasuryContext?.IdempotencyKey) ||
                existing?.ValuationMarkEvidenceJson is not null || request.Draft.RequiresValuationMarkEvidence ||
                ValuationMarkEvidenceGuard.IsValuation(request.Draft.TreasuryContext?.IdempotencyKey) ||
                request.Draft.ValuationMarkEvidenceJson is not null,
            ConsolidationEvidenceJson = existing is null
                ? (trustedAutomatedIntake ? request.Draft.ConsolidationEvidenceJson : null)
                : existing.ConsolidationEvidenceJson,
            ConsolidationEvidenceDigest = existing is null
                ? (trustedAutomatedIntake ? request.Draft.ConsolidationEvidenceDigest : null)
                : existing.ConsolidationEvidenceDigest,
            RequiresConsolidationEvidence = (existing is not null && IsConsolidationDraft(existing)) ||
                IsConsolidationDraft(request.Draft)
        }, allowIncomplete: true, ct).ConfigureAwait(false);
        await ValidateStatementAccountingAsync(normalizedDraft, ct).ConfigureAwait(false);
        normalizedDraft = await RetainIntercompanyFxForSaveAsync(normalizedDraft, ct).ConfigureAwait(false);
        EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, normalizedDraft);
        if (existing is not null)
        {
            EnsureRequestedLedgerBookMatchesDraft(
                request.LedgerBookId,
                existing,
                requireScopeForBookScopedDraft: true);
        }
        if (existing is not null && existing.Version != request.Draft.Version)
        {
            throw new InvalidOperationException("Manual journal entry draft version is stale.");
        }

        if (existing is not null && !CanSaveManualJournalDraft(existing.Status))
        {
            throw new InvalidOperationException(
                $"Manual journal entry '{existing.JournalEntryId:D}' is {existing.Status} and cannot be edited through draft save; use the governed lifecycle or correction workflow.");
        }

        if (existing is not null && DistributionDeclarationDraftProducer.IsDeclarationDraft(existing) &&
            (existing.EntryType != normalizedDraft.EntryType || existing.AccountingDate != normalizedDraft.AccountingDate ||
             existing.AccountingBasis != normalizedDraft.AccountingBasis || existing.PeriodId != normalizedDraft.PeriodId ||
             existing.EntityId != normalizedDraft.EntityId || existing.FundNodeId != normalizedDraft.FundNodeId ||
             existing.Currency != normalizedDraft.Currency || existing.TreasuryContext != normalizedDraft.TreasuryContext ||
             !SamePostingDimensions(existing.Dimensions, normalizedDraft.Dimensions) ||
             !SamePostingLines(existing.Lines, normalizedDraft.Lines)))
        {
            throw new InvalidOperationException("The posting terms of a retained distribution draft are fixed. Reject the draft and use a new declaration to change them.");
        }

        var now = DateTimeOffset.UtcNow;
        if (existing is null && trustedAutomatedIntake && normalizedDraft.PriorPeriodAdjustmentSource is { } priorPeriodSource)
            normalizedDraft = normalizedDraft with { PriorPeriodAdjustmentSource = priorPeriodSource with { ExpectedLines = normalizedDraft.Lines } };
        var saved = normalizedDraft with
        {
            Status = normalizedDraft.ValidationIssues.Any(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical)
                ? ManualJournalEntryStatusDto.NeedsFix
                : ManualJournalEntryStatusDto.Draft,
            CreatedAtUtc = existing?.CreatedAtUtc ?? (normalizedDraft.CreatedAtUtc == default ? now : normalizedDraft.CreatedAtUtc),
            UpdatedAtUtc = now,
            Version = (existing?.Version ?? 0) + 1,
            PreparedBy = RequireText(request.Actor, nameof(request.Actor)),
            EvidenceLinks = MergeEvidenceLinks(normalizedDraft.EvidenceLinks, request.EvidenceLinks)
        };
        if (relinked)
            saved = saved with
            {
                EvidenceLinks = MergeEvidenceLinks(existing!.EvidenceLinks, saved.EvidenceLinks),
                LifecycleTransitions = [.. existing.LifecycleTransitions, new($"manual-je-transition-{Guid.NewGuid():N}", existing.Status, saved.Status,
                    JournalEntryLifecycleActionDto.Relink, saved.PreparedBy, now,
                    $"Now settles {saved.BankMovement!.SettlementId}. The rejected version settled {existing.BankMovement!.SettlementId}.",
                    NormalizeOptional(request.CorrelationId))]
            };
        saved = ClearManualJournalReviewMetadataForEditableDraft(saved);

        await PersistMutationAsync([saved], ["manual-je.save-draft"], request.Actor, request.CorrelationId,
            request.ReportGroupPrincipalIds, saved, ct).ConfigureAwait(false);
        return saved;
    }

    private static ManualJournalEntryDraftDto ClearManualJournalReviewMetadataForEditableDraft(
        ManualJournalEntryDraftDto draft)
        => draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.NeedsFix
            ? draft with
            {
                ApprovalId = null,
                SubmittedAtUtc = null,
                SubmittedBy = null,
                ApprovedAtUtc = null,
                ApprovedBy = null,
                PostedAtUtc = null,
                PostedBy = null,
                ClosedLockedAtUtc = null,
                CloseLockedBy = null
            }
            : draft;

    private static bool CanSaveManualJournalDraft(ManualJournalEntryStatusDto status)
        => status is ManualJournalEntryStatusDto.Draft
            or ManualJournalEntryStatusDto.NeedsFix
            or ManualJournalEntryStatusDto.Rejected;

    public async Task<ManualJournalEntryDraftDto> ValidateDraftAsync(
        ValidateManualJournalEntryDraftRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, request.Draft);
        var tenantId = NormalizeOptional(request.TenantId) ?? NormalizeOptional(request.Draft.TenantId);
        var companyId = NormalizeOptional(request.CompanyId) ?? NormalizeOptional(request.Draft.CompanyId);
        var existing = await _draftStore.GetAsync(request.Draft.FundProfileId, request.Draft.JournalEntryId,
            ct, tenantId, companyId).ConfigureAwait(false);
        if (existing?.AssetAccountingDraft is not null)
        {
            EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, existing, requireScopeForBookScopedDraft: true);
            EnsureNoPendingAssetPost(existing);
            if (request.Draft.Version != existing.Version)
                throw new InvalidOperationException("Asset accounting review draft version is stale.");
            return await NormalizeAndValidateAsync(existing, allowIncomplete: false, ct,
                periodIsLocked: request.PeriodIsLocked).ConfigureAwait(false);
        }
        if (request.Draft.AssetAccountingDraft is not null)
            throw new InvalidOperationException("Asset accounting authority must resolve from a retained workbench draft.");
        return await NormalizeAndValidateAsync(request.Draft with
        {
            TenantId = tenantId,
            CompanyId = companyId,
            // A read-only validation request is not authority to invent a policy or source receipt.
            PrivateCapitalAuthorityJson = existing?.PrivateCapitalAuthorityJson,
            PriorPeriodAdjustmentSource = existing?.PriorPeriodAdjustmentSource,
            BankMovement = existing?.BankMovement,
            DistributionDeclarationJson = existing?.DistributionDeclarationJson,
            RecurringJournalEvidenceJson = existing?.RecurringJournalEvidenceJson,
            RecurringJournalEvidenceDigest = existing?.RecurringJournalEvidenceDigest,
            RequiresRecurringJournalEvidence = existing?.RequiresRecurringJournalEvidence == true ||
                existing?.RecurringJournalEvidenceJson is not null || request.Draft.RequiresRecurringJournalEvidence ||
                RecurringJournalEvidenceGuard.IsRecurring(existing?.TreasuryContext?.IdempotencyKey) ||
                RecurringJournalEvidenceGuard.IsRecurring(request.Draft.TreasuryContext?.IdempotencyKey),
            ValuationMarkEvidenceJson = existing?.ValuationMarkEvidenceJson,
            ValuationMarkEvidenceDigest = existing?.ValuationMarkEvidenceDigest,
            RequiresValuationMarkEvidence = existing?.RequiresValuationMarkEvidence == true ||
                ValuationMarkEvidenceGuard.IsValuation(existing?.TreasuryContext?.IdempotencyKey) ||
                existing?.ValuationMarkEvidenceJson is not null || request.Draft.RequiresValuationMarkEvidence ||
                ValuationMarkEvidenceGuard.IsValuation(request.Draft.TreasuryContext?.IdempotencyKey) ||
                request.Draft.ValuationMarkEvidenceJson is not null,
            ConsolidationEvidenceJson = existing?.ConsolidationEvidenceJson,
            ConsolidationEvidenceDigest = existing?.ConsolidationEvidenceDigest,
            RequiresConsolidationEvidence = (existing is not null && IsConsolidationDraft(existing)) ||
                IsConsolidationDraft(request.Draft)
        }, allowIncomplete: false, ct, periodIsLocked: request.PeriodIsLocked).ConfigureAwait(false);
    }

    public Task<ManualJournalEntryDraftDto> SubmitApprovalAsync(
        SubmitManualJournalEntryApprovalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithRecurringRegistryLeaseAsync(request.FundProfileId, request.JournalEntryId, request.TenantId, request.CompanyId,
            session => ExecuteMutationAsync("submit", request, request.FundProfileId, request.JournalEntryId, request.Version,
                request.TenantId, request.CompanyId, request.CorrelationId, (tenant, company) => SubmitApprovalCoreAsync(request with { TenantId = tenant, CompanyId = company }, ct), ct,
                validateBeforeRecovery: (tenant, company, pending) => ValidateRecurringBeforeRecoveryAsync(session,
                    request.FundProfileId, request.JournalEntryId, tenant, company, pending, ct)), ct);
    }

    private async Task<ManualJournalEntryDraftDto> SubmitApprovalCoreAsync(
        SubmitManualJournalEntryApprovalRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, "submit manual journal entries for approval");
        EnsurePeriodUnlocked(request.PeriodIsLocked, "submit manual journal entries for approval");
        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var draft = await _draftStore.GetAsync(fundProfileId, request.JournalEntryId, ct, request.TenantId, request.CompanyId).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Manual journal entry '{request.JournalEntryId:D}' was not found.");
        EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, draft);
        if (FindIdempotentLifecycleTransition(
                draft,
                JournalEntryLifecycleActionDto.Submit,
                request.Actor,
                request.CorrelationId) is not null)
        {
            return draft;
        }

        if (draft.Version != request.Version)
        {
            throw new InvalidOperationException("Manual journal entry draft version is stale.");
        }

        if (!CanSubmitManualJournalEntry(draft.Status))
        {
            throw new InvalidOperationException(
                $"Manual journal entry '{draft.JournalEntryId:D}' is {draft.Status} and cannot be submitted for approval.");
        }

        var validated = await NormalizeAndValidateAsync(
            draft,
            allowIncomplete: false,
            ct,
            periodIsLocked: request.PeriodIsLocked).ConfigureAwait(false);
        if (validated.ValidationIssues.Any(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical))
        {
            throw new InvalidOperationException("Manual journal entry cannot be submitted while critical validation issues remain.");
        }

        var now = DateTimeOffset.UtcNow;
        var transition = BuildSubmitTransition(validated.Status, request, now);
        var submitted = validated with
        {
            Status = ManualJournalEntryStatusDto.Submitted,
            ApprovalId = validated.ApprovalId ?? $"manual-je-approval-{validated.JournalEntryId:N}",
            SubmittedAtUtc = now,
            SubmittedBy = RequireText(request.Actor, nameof(request.Actor)),
            UpdatedAtUtc = now,
            Version = validated.Version + 1,
            EvidenceLinks = MergeEvidenceLinks(validated.EvidenceLinks, request.EvidenceLinks),
            LifecycleTransitions = validated.LifecycleTransitions.Append(transition).ToArray()
        };

        // Lifecycle Submit shares this core under its outer command lease and retains that
        // endpoint's result shape for recovery.
        object result = _mutationCommand?.OperationIsLifecycle == true
            ? new JournalEntryLifecycleActionResultDto(submitted, transition)
            : submitted;
        await PersistMutationAsync([submitted], ["manual-je.submit-approval"], request.Actor, request.CorrelationId,
            request.ReportGroupPrincipalIds, result, ct).ConfigureAwait(false);
        return submitted;
    }

    public Task<ManualJournalEntryDraftDto> AttachEvidenceAsync(
        AttachManualJournalEntryEvidenceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteMutationAsync("attach", request, request.FundProfileId, request.JournalEntryId, request.Version,
            request.TenantId, request.CompanyId, request.CorrelationId, (tenant, company) => AttachEvidenceCoreAsync(request with { TenantId = tenant, CompanyId = company }, ct), ct);
    }

    private async Task<ManualJournalEntryDraftDto> AttachEvidenceCoreAsync(
        AttachManualJournalEntryEvidenceRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Attachment);
        EnsureHumanOrigin(request.ActionOrigin, "attach evidence to manual journal entries");
        EnsurePeriodUnlocked(request.PeriodIsLocked, "attach evidence to manual journal entries");

        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var draft = await _draftStore.GetAsync(fundProfileId, request.JournalEntryId, ct, request.TenantId, request.CompanyId).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Manual journal entry '{request.JournalEntryId:D}' was not found.");
        EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, draft);
        if (draft.Version != request.Version)
        {
            throw new InvalidOperationException("Manual journal entry draft version is stale.");
        }

        if (draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked or ManualJournalEntryStatusDto.CloseLocked)
        {
            throw new InvalidOperationException("Posted, reversed, rebooked, and close-locked journal entries are immutable; attach evidence before posting or create a correction draft.");
        }

        var normalizedAttachments = NormalizeAttachments([request.Attachment], request.Actor);
        if (normalizedAttachments.Count == 0)
        {
            throw new ArgumentException("Manual journal evidence attachment requires a display name and URI.", nameof(request));
        }

        var normalizedAttachment = normalizedAttachments[0];
        if (string.IsNullOrWhiteSpace(normalizedAttachment.DisplayName) || string.IsNullOrWhiteSpace(normalizedAttachment.Uri))
        {
            throw new ArgumentException("Manual journal evidence attachment requires a display name and URI.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(normalizedAttachment.LineId) &&
            !draft.Lines.Any(line => string.Equals(line.LineId, normalizedAttachment.LineId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Manual journal evidence attachment references missing line '{normalizedAttachment.LineId}'.");
        }

        EnsureNoPendingAssetPost(draft);
        var attachments = (draft.EvidenceAttachments ?? [])
            .Where(item => !string.Equals(item.AttachmentId, normalizedAttachment.AttachmentId, StringComparison.OrdinalIgnoreCase))
            .Append(normalizedAttachment)
            .OrderBy(item => item.AddedAtUtc)
            .ThenBy(item => item.AttachmentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var evidenceLinks = MergeEvidenceLinks(
            MergeEvidenceLinks(draft.EvidenceLinks, request.EvidenceLinks),
            [normalizedAttachment.Uri]);
        var next = draft with
        {
            EvidenceAttachments = attachments,
            EvidenceLinks = evidenceLinks,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Version = draft.Version + 1
        };

        await PersistMutationAsync([next], ["manual-je.attach-evidence"], request.Actor, request.CorrelationId,
            request.ReportGroupPrincipalIds, next, ct).ConfigureAwait(false);
        return next;
    }

    public Task<JournalEntryLifecycleActionResultDto> ApplyLifecycleActionAsync(
        JournalEntryLifecycleActionRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WithRecurringRegistryLeaseAsync(request.FundProfileId, request.JournalEntryId, request.TenantId, request.CompanyId,
            session => ExecuteMutationAsync("lifecycle-" + request.Action, request, request.FundProfileId, request.JournalEntryId,
                request.Version, request.TenantId, request.CompanyId, request.CorrelationId,
                (tenant, company) => ApplyLifecycleActionCoreAsync(request with { TenantId = tenant, CompanyId = company }, ct), ct,
                replayThroughValidation: request.Action == JournalEntryLifecycleActionDto.LockAfterClose,
                validateBeforeRecovery: (tenant, company, pending) => ValidateRecurringBeforeRecoveryAsync(session,
                    request.FundProfileId, request.JournalEntryId, tenant, company, pending, ct)), ct);
    }

    private async Task<JournalEntryLifecycleActionResultDto> ApplyLifecycleActionCoreAsync(
        JournalEntryLifecycleActionRequestDto request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        EnsureHumanOrigin(request.ActionOrigin, $"apply journal entry lifecycle action '{request.Action}'");
        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var draft = await _draftStore.GetAsync(fundProfileId, request.JournalEntryId, ct, request.TenantId, request.CompanyId).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Manual journal entry '{request.JournalEntryId:D}' was not found.");
        EnsureRequestedLedgerBookMatchesDraft(request.LedgerBookId, draft);
        if (draft.AssetAccountingDraft is not null && request.Action is (JournalEntryLifecycleActionDto.Approve or JournalEntryLifecycleActionDto.Post) &&
            request.AuthenticatedActorAssertion is not null &&
            !string.Equals(request.AuthenticatedActorAssertion, request.Actor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The authenticated operator changed; reload asset capabilities before approving or posting.");
        if (draft.AssetAccountingDraft is not null && request.RebookLines.Count != 0)
            throw new InvalidOperationException("Asset accounting lifecycle commands cannot supply or replace financial lines.");
        if (HasPendingAssetPost(draft))
        {
            if (request.Action != JournalEntryLifecycleActionDto.Post)
                throw new InvalidOperationException("A retained canonical asset posting must finish before any other lifecycle action.");
            return await PostAssetAccountingDraftAsync(draft, request, ct).ConfigureAwait(false);
        }
        var serverPeriodIsHardClosed = await ResolveAuthoritativeHardClosedPeriodAsync(draft, ct)
            .ConfigureAwait(false);
        var idempotent = await TryBuildIdempotentLifecycleResultAsync(fundProfileId, draft, request, ct).ConfigureAwait(false);
        if (idempotent is not null)
        {
            if (idempotent.Transition.Action == JournalEntryLifecycleActionDto.LockAfterClose)
            {
                RequireAuthoritativeHardClosedPeriod(request, serverPeriodIsHardClosed);
            }

            return idempotent;
        }

        if (draft.Version != request.Version)
        {
            throw new InvalidOperationException("Manual journal entry draft version is stale.");
        }

        // The caller flag is deny-side only. It can conservatively block mutations, but the
        // server-owned ledger period is the sole authority that can grant LockAfterClose.
        var periodIsLocked = request.PeriodIsLocked || serverPeriodIsHardClosed;
        if (periodIsLocked &&
            request.Action is not (JournalEntryLifecycleActionDto.Validate or JournalEntryLifecycleActionDto.LockAfterClose))
        {
            throw new InvalidOperationException("Manual journal entry lifecycle action is blocked because the accounting period is locked after close.");
        }

        EnsureAssetAccountingLifecycleAuthority(draft, request.Action);
        var validated = await NormalizeAndValidateAsync(
            draft,
            allowIncomplete: false,
            ct,
            periodIsLocked: periodIsLocked && request.Action != JournalEntryLifecycleActionDto.LockAfterClose,
            allowHardClosedCloseLock: request.Action == JournalEntryLifecycleActionDto.LockAfterClose &&
                                      serverPeriodIsHardClosed).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (validated.AssetAccountingDraft is not null && request.Action == JournalEntryLifecycleActionDto.Approve)
            return await ApproveAssetAccountingDraftAsync(RequireStatus(validated, ManualJournalEntryStatusDto.Submitted, request.Action),
                RequireLifecycleDecisionNotes(request), now, ct).ConfigureAwait(false);
        if (validated.AssetAccountingDraft is not null && request.Action == JournalEntryLifecycleActionDto.Post)
            return await PostAssetAccountingDraftAsync(RequireStatus(validated, ManualJournalEntryStatusDto.Approved, request.Action), request, ct).ConfigureAwait(false);
        return request.Action switch
        {
            JournalEntryLifecycleActionDto.Validate => await ApplyStatusTransitionAsync(
                validated,
                request,
                validated.ValidationIssues.Any(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical)
                    ? ManualJournalEntryStatusDto.NeedsFix
                    : validated.Status,
                "manual-je.validate",
                now,
                ct).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Submit => await ApplySubmitLifecycleActionAsync(
                request,
                ct).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Approve => await ApplyStatusTransitionAsync(
                RequireStatus(validated, ManualJournalEntryStatusDto.Submitted, request.Action),
                RequireApprovalLifecycleEvidence(RequireLifecycleDecisionNotes(request), validated),
                ManualJournalEntryStatusDto.Approved,
                "manual-je.approve",
                now,
                ct,
                item => item with { ApprovedAtUtc = now, ApprovedBy = RequireText(request.Actor, nameof(request.Actor)) }).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Reject => await ApplyStatusTransitionAsync(
                RequireRejectable(validated),
                RequireApprovalLifecycleEvidence(RequireLifecycleDecisionNotes(request), validated),
                ManualJournalEntryStatusDto.Rejected,
                "manual-je.reject",
                now,
                ct).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Post => await PostApprovedManualJournalEntryAsync(
                RequireStatus(validated, ManualJournalEntryStatusDto.Approved, request.Action),
                RequirePostingLifecycleEvidence(
                    RequirePostingLifecycleNotes(request),
                    validated),
                now,
                ct).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.LockAfterClose => await ApplyStatusTransitionAsync(
                RequireStatus(validated, ManualJournalEntryStatusDto.Posted, request.Action),
                RequireAuthoritativeHardClosedPeriod(
                    RequireCloseLockLifecycleEvidence(RequirePostingLifecycleNotes(request), validated),
                    serverPeriodIsHardClosed),
                ManualJournalEntryStatusDto.CloseLocked,
                "manual-je.lock-after-close",
                now,
                ct,
                item => item with { ClosedLockedAtUtc = now, CloseLockedBy = RequireText(request.Actor, nameof(request.Actor)) }).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Reverse => await CreateCorrectionDraftAsync(
                RequirePostedForCorrection(validated, request.Action),
                request,
                reverseSides: true,
                "manual-je.reverse-draft",
                now,
                ct).ConfigureAwait(false),
            JournalEntryLifecycleActionDto.Rebook => await CreateCorrectionDraftAsync(
                RequirePostedForCorrection(validated, request.Action),
                request,
                reverseSides: false,
                "manual-je.rebook-draft",
                now,
                ct).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(request), "Unsupported journal entry lifecycle action.")
        };
    }

    private async Task<bool> ResolveAuthoritativeHardClosedPeriodAsync(
        ManualJournalEntryDraftDto draft,
        CancellationToken ct)
    {
        if (_journalStore is null ||
            draft.LedgerBookId is not { } ledgerBookId ||
            string.IsNullOrWhiteSpace(draft.PeriodId) ||
            !Guid.TryParse(draft.PeriodId, out var periodId))
        {
            return false;
        }

        var period = await _journalStore.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
        return period is not null &&
               period.PeriodId == periodId &&
               period.LedgerBookId == ledgerBookId &&
               string.Equals(period.Status, "HardClosed", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<JournalEntryLifecycleActionResultDto> ApplySubmitLifecycleActionAsync(
        JournalEntryLifecycleActionRequestDto request,
        CancellationToken ct)
    {
        var submitted = await SubmitApprovalCoreAsync(new SubmitManualJournalEntryApprovalRequest(
            request.JournalEntryId,
            request.FundProfileId,
            request.Actor,
            request.Version,
            request.Notes,
            request.CorrelationId,
            request.EvidenceLinks,
            request.ActionOrigin,
            request.PeriodIsLocked,
            request.LedgerBookId,
            request.TenantId,
            request.CompanyId,
            request.ReportGroupPrincipalIds), ct).ConfigureAwait(false);
        var transition = submitted.LifecycleTransitions.Last(static item =>
            item.Action == JournalEntryLifecycleActionDto.Submit &&
            item.ToStatus == ManualJournalEntryStatusDto.Submitted);
        return new JournalEntryLifecycleActionResultDto(submitted, transition);
    }

    private async Task<JournalEntryLifecycleActionResultDto> ApplyStatusTransitionAsync(
        ManualJournalEntryDraftDto draft,
        JournalEntryLifecycleActionRequestDto request,
        ManualJournalEntryStatusDto toStatus,
        string auditAction,
        DateTimeOffset recordedAtUtc,
        CancellationToken ct,
        Func<ManualJournalEntryDraftDto, ManualJournalEntryDraftDto>? mutate = null)
    {
        if (draft.ValidationIssues.Any(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical) &&
            toStatus is ManualJournalEntryStatusDto.Approved or ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked)
        {
            throw new InvalidOperationException("Manual journal entry lifecycle action is blocked while critical validation issues remain.");
        }

        var selfAttested = await RequireIndependentActorOrSelfAttestAsync(draft, request, ct).ConfigureAwait(false);

        var transition = BuildTransition(draft.Status, toStatus, request, recordedAtUtc, selfAttested);
        var next = draft with
        {
            Status = toStatus,
            UpdatedAtUtc = recordedAtUtc,
            Version = draft.Version + 1,
            EvidenceLinks = MergeEvidenceLinks(draft.EvidenceLinks, request.EvidenceLinks),
            LifecycleTransitions = draft.LifecycleTransitions.Append(transition).ToArray()
        };
        if (mutate is not null)
        {
            next = mutate(next);
        }

        var result = new JournalEntryLifecycleActionResultDto(next, transition);
        await PersistMutationAsync([next], [auditAction], request.Actor, request.CorrelationId,
            request.ReportGroupPrincipalIds, result, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<JournalEntryLifecycleActionResultDto> PostApprovedManualJournalEntryAsync(
        ManualJournalEntryDraftDto draft,
        JournalEntryLifecycleActionRequestDto request,
        DateTimeOffset recordedAtUtc,
        CancellationToken ct)
    {
        var journalStore = _journalStore
            ?? throw new InvalidOperationException("Manual journal entries cannot be posted because no ledger journal store is configured.");
        if (draft.ValidationIssues.Any(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical))
        {
            throw new InvalidOperationException("Manual journal entry lifecycle action is blocked while critical validation issues remain.");
        }

        var selfAttested = await RequireIndependentActorOrSelfAttestAsync(draft, request, ct).ConfigureAwait(false);
        var ledgerBookId = draft.LedgerBookId
            ?? throw new InvalidOperationException("Manual journal entry posting requires a ledger book id.");
        if (string.IsNullOrWhiteSpace(draft.PeriodId) ||
            !Guid.TryParse(draft.PeriodId, out var periodId) ||
            periodId == Guid.Empty)
        {
            throw new InvalidOperationException("Manual journal entry posting requires a durable ledger period id.");
        }

        var ledgerBook = await journalStore.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Ledger book '{ledgerBookId:D}' was not found.");
        var period = await journalStore.GetPeriodAsync(periodId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Ledger period '{periodId:D}' was not found.");
        if (period.LedgerBookId != ledgerBookId)
        {
            throw new InvalidOperationException(
                $"Ledger period '{periodId:D}' does not belong to ledger book '{ledgerBookId:D}'.");
        }
        if (ledgerBook.AccountingBasis != draft.AccountingBasis)
        {
            throw new InvalidOperationException(
                $"Manual journal entry basis '{draft.AccountingBasis}' does not match ledger book '{ledgerBook.LedgerBookId:D}' basis '{ledgerBook.AccountingBasis}'.");
        }

        var mergedEvidence = MergeEvidenceLinks(draft.EvidenceLinks, request.EvidenceLinks);
        var postingCommand = BuildManualPostingCommand(
            draft,
            request,
            ledgerBookId,
            periodId,
            period.Version,
            mergedEvidence,
            recordedAtUtc);
        if (_controlledCloseAuthorizations is not null)
        {
            var closeAuthorization = await _controlledCloseAuthorizations.FindCloseAuthorizationAsync(
                ledgerBookId, draft.JournalEntryId, draft.Version, ct).ConfigureAwait(false);
            if (closeAuthorization is not null)
                postingCommand = postingCommand with { ControlledCloseAuthorizationId = closeAuthorization.AuthorizationId };
        }
        var write = await BuildManualJournalEntryWriteAsync(
                draft,
                ledgerBook,
                periodId,
                postingCommand,
                mergedEvidence,
                recordedAtUtc,
                ct)
            .ConfigureAwait(false);

        var transition = BuildTransition(draft.Status, ManualJournalEntryStatusDto.Posted, request, recordedAtUtc, selfAttested);
        var next = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            UpdatedAtUtc = recordedAtUtc,
            Version = draft.Version + 1,
            EvidenceLinks = mergedEvidence,
            LifecycleTransitions = draft.LifecycleTransitions.Append(transition).ToArray(),
            PostedAtUtc = recordedAtUtc,
            PostedBy = RequireText(request.Actor, nameof(request.Actor))
        };

        var result = new JournalEntryLifecycleActionResultDto(
            next,
            transition,
            PostedJournal: new PostedLedgerJournalEntryResultDto(
                write.Entry.JournalEntryId,
                ledgerBookId,
                write.AccountingBasis,
                periodId,
                write.AggregateId,
                write.CommandId,
                write.SourceEventId,
                write.CorrelationId,
                PostedAtUtc: recordedAtUtc,
                IdempotencyKey: postingCommand.IdempotencyKey));
        await PersistMutationAsync([next], ["manual-je.post"], request.Actor, request.CorrelationId,
            request.ReportGroupPrincipalIds, result, ct, write).ConfigureAwait(false);
        return result;
    }

    private async Task<LedgerJournalEntryWrite> BuildManualJournalEntryWriteAsync(
        ManualJournalEntryDraftDto draft,
        LedgerBookRecord ledgerBook,
        Guid periodId,
        AccountingPostingCommandDto postingCommand,
        IReadOnlyList<string> evidenceLinks,
        DateTimeOffset recordedAtUtc,
        CancellationToken ct,
        bool retainPostingApproval = true)
    {
        // Stamp the policy in force on the journal's accounting date (the UTC date storage validates),
        // so an approved journal dated before a governed policy revision posts under the prior policy.
        if (_journalStore is ILedgerBookIdentityHistory history)
        {
            var revisions = await history.ListLedgerBookIdentityRevisionsAsync(ledgerBook.LedgerBookId, ct).ConfigureAwait(false);
            ledgerBook = LedgerBookPolicyRevisionRules.InForceBook(ledgerBook, revisions, draft.AccountingDate);
        }

        if (IsConsolidationDraft(draft))
        {
            postingCommand = postingCommand with
            {
                BookContext = new AccountingBookContextDto(ledgerBook.LedgerBookId, ledgerBook.FundProfileId,
                    ledgerBook.FundStructureNodeId, ledgerBook.FundStructureNodeKind, ledgerBook.DisplayName,
                    ledgerBook.BaseCurrency, ledgerBook.AccountingBasis, ledgerBook.AccountingPolicyId,
                    ledgerBook.AccountingPolicyVersion, periodId),
                RulePackReference = Meridian.FinancialOperations.Consolidation.ConsolidationService.ReadEvidence(draft.ConsolidationEvidenceJson)?.RulePackReference
            };
        }
        var configuration = await _configurationService
            .GetWorkspaceAsync(draft.FundProfileId, draft.LedgerBookId, ct, draft.TenantId, draft.CompanyId)
            .ConfigureAwait(false);
        var chartByPath = BuildChartByPath(configuration.ChartOfAccounts);
        var timestamp = ToAccountingTimestamp(draft.AccountingDate);
        var description = NormalizeOptional(draft.Memo) ?? $"Manual journal entry {draft.JournalEntryId:D}";
        var securityLineage = await ResolveSecurityMasterPostingLineageAsync(draft, chartByPath, ct)
            .ConfigureAwait(false);
        var lines = new List<LedgerEntry>(draft.Lines.Count);

        foreach (var line in draft.Lines)
        {
            if (!chartByPath.TryGetValue(line.AccountPath, out var account) || account.IsArchived)
            {
                throw new InvalidOperationException($"Manual journal entry line '{line.LineId}' references unavailable GL account '{line.AccountPath}'.");
            }

            if (!TryMapLedgerAccountType(account.AccountType, out var accountType))
            {
                throw new InvalidOperationException(
                    $"Manual journal entry line '{line.LineId}' references GL account '{account.Path}' with unsupported account type '{account.AccountType}'.");
            }

            var amount = Math.Abs(line.Amount);
            if (draft.ThreeWayFeeCorrection is not null &&
                (!string.Equals(line.Currency, ledgerBook.BaseCurrency, StringComparison.OrdinalIgnoreCase)
                    || line.TransactionCurrency is not null))
                throw new InvalidOperationException("Manual journal currency differs from its functional book; explicit FX authority is required.");
            // Preserve the structured ledger-account identity (symbol / financial account) supplied by
            // automated drafts so scoped postings (for example period-close entries on broker-scoped
            // revenue) land on the scoped account and zero the scoped trial-balance row rather than an
            // unscoped aggregate. Client-entered lines leave these null, matching prior behavior.
            lines.Add(new LedgerEntry(
                CreateDeterministicGuid("manual-je-line", draft.JournalEntryId.ToString("D"), line.LineId, line.Side.ToString()),
                draft.JournalEntryId,
                timestamp,
                new LedgerAccount(
                    account.AccountName,
                    accountType,
                    NormalizeOptional(line.LedgerAccountSymbol),
                    NormalizeOptional(line.LedgerAccountFinancialAccountId),
                    line.LedgerAccountSecurityId),
                line.Side == AccountingTemplateLineSideDto.Debit ? amount : 0m,
                line.Side == AccountingTemplateLineSideDto.Credit ? amount : 0m,
                description,
                ToLedgerLineDimensions(line.Dimensions),
                line.TransactionCurrency is { } original
                    ? new LedgerEntryCurrency(original.Currency, draft.Currency,
                        line.Side == AccountingTemplateLineSideDto.Debit ? original.Amount : 0m,
                        line.Side == AccountingTemplateLineSideDto.Credit ? original.Amount : 0m,
                        original.FxRateToFunctional)
                    : string.Equals(line.Currency, ledgerBook.BaseCurrency, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(draft.Currency, ledgerBook.BaseCurrency, StringComparison.OrdinalIgnoreCase)
                        ? new LedgerEntryCurrency(ledgerBook.BaseCurrency, ledgerBook.BaseCurrency,
                            line.Side == AccountingTemplateLineSideDto.Debit ? amount : 0m,
                            line.Side == AccountingTemplateLineSideDto.Credit ? amount : 0m, 1m)
                        : null)
            {
                Memo = NormalizeOptional(line.Description),
                ChartAccount = account.AccountCode is { } code && configuration.Status == AccountingConfigurationStatusDto.Active
                    ? new LedgerAccountChartReference(account.NodeId, configuration.ConfigurationVersion, code)
                    : null
            });
        }

        var postingLines = await MaterializeAgreementReversalCurrenciesAsync(draft, ledgerBook, lines, ct).ConfigureAwait(false);
        // Compare the final materialized accounts as well: the chart can change between
        // draft validation and this independently loaded posting configuration.
        await EnsureMaterializedPriorPeriodInverseAsync(draft, postingLines, ct).ConfigureAwait(false);
        await EnsureMaterializedOpeningInverseAsync(draft, postingLines, ct).ConfigureAwait(false);
        var entry = new JournalEntry(
            draft.JournalEntryId,
            timestamp,
            description,
            postingLines,
            BuildManualJournalEntryMetadata(draft, postingCommand, evidenceLinks, recordedAtUtc, securityLineage));

        // A governed rebook contains two independently balanced activities. Preserve the reviewed
        // inverse/replacement roles on the posted line IDs so cash-flow replay can distinguish them.
        if (draft.Rebook is { } rebook && rebook.OriginalJournalEntryId != Guid.Empty &&
            rebook.OriginalJournalEntryId == draft.RebookedFromJournalEntryId &&
            rebook.OriginalJournalEntryId != entry.JournalEntryId && rebook.RebookJournalEntryId == entry.JournalEntryId &&
            draft.ReversalOfJournalEntryId is null &&
            postingLines.Any(l => LedgerCashAccounts.IsCash(l.Account)))
        {
            var roles = draft.Lines.ToDictionary(
                line => CreateDeterministicGuid("manual-je-line", draft.JournalEntryId.ToString("D"), line.LineId, line.Side.ToString()),
                line => line.LineId.StartsWith(RebookInverseLinePrefix, StringComparison.Ordinal) ? "Inverse" : "Replacement");
            var activities = postingLines.GroupBy(l => roles[l.EntryId]).ToArray();
            // Do not imply a cash treatment for a compound activity that itself needs attribution.
            if (activities.Length == 2 && activities.All(group =>
                !group.Any(l => LedgerCashAccounts.IsCash(l.Account)) ||
                !group.Any(l => !LedgerCashAccounts.IsCash(l.Account) && l.Debit > 0m) ||
                !group.Any(l => !LedgerCashAccounts.IsCash(l.Account) && l.Credit > 0m)))
                entry = LedgerCashFlowAttribution.WithGroups(entry, postingLines.Select(l => roles[l.EntryId]).ToArray());
        }

        return new LedgerJournalEntryWrite(
            entry,
            postingCommand.AggregateId,
            periodId,
            postingCommand.CommandId,
            postingCommand.CorrelationId,
            draft.AccountingBasis,
            ledgerBook.AccountingPolicyId,
            ledgerBook.AccountingPolicyVersion,
            IsConsolidationDraft(draft) ? Meridian.FinancialOperations.Consolidation.ConsolidationService.RuleId : "manual-journal-entry",
            IsConsolidationDraft(draft) ? (Meridian.FinancialOperations.Consolidation.ConsolidationService.ReadEvidence(draft.ConsolidationEvidenceJson)?.RuleVersion
                ?? throw new InvalidOperationException("Consolidation rule evidence is unavailable.")) : "v1",
            postingCommand.SourceEventId,
            postingCommand.SourceJournalEntryId,
            BuildManualPostingKind(draft),
            AdjustmentApproval: retainPostingApproval
                ? BuildManualAdjustmentApproval(draft, postingCommand, evidenceLinks, recordedAtUtc) : null,
            PostingCommand: postingCommand,
            LedgerBookId: ledgerBook.LedgerBookId);
    }

    private static AccountingPostingCommandDto BuildManualPostingCommand(
        ManualJournalEntryDraftDto draft,
        JournalEntryLifecycleActionRequestDto request,
        Guid ledgerBookId,
        Guid periodId,
        long expectedPeriodVersion,
        IReadOnlyList<string> evidenceLinks,
        DateTimeOffset recordedAtUtc)
    {
        var treasuryContext = NormalizeTreasuryContext(draft.TreasuryContext, draft.AccountingDate);
        var treasuryFundEventType = NormalizeOptional(treasuryContext?.FundEventType);
        // The mirror label still classifies the posting source below, but it is not written as a treasury fund
        // event: the ledger requires a fund event identity and capital account with one, and a counterpart has neither.
        if (IsIntercompanyMirrorLabelOnly(draft.IntercompanyProposalId is not null, treasuryContext))
            treasuryContext = treasuryContext! with { FundEventType = null };
        var sourceJournalEntryId = draft.ReversalOfJournalEntryId ?? draft.RebookedFromJournalEntryId;
        var idempotencyKey = NormalizeOptional(treasuryContext?.IdempotencyKey)
                             ?? $"manual-je:{ledgerBookId:N}:{draft.JournalEntryId:N}";
        if (draft.ThreeWayFeeCorrection is { } feeCorrection)
            idempotencyKey = "three-way-correction:" + ThreeWayFeeCorrectionIdentity.Compute(feeCorrection);
        var commandId = CreateDeterministicGuid(
            "manual-je-posting-command",
            ledgerBookId.ToString("D"),
            periodId.ToString("D"),
            draft.JournalEntryId.ToString("D"),
            idempotencyKey);

        var sourceEventType = treasuryFundEventType is not null
            ? $"ManualJournalEntry:{treasuryFundEventType}"
            : null;
        if (draft.ThreeWayFeeCorrection is not null)
            sourceEventType = "reconciliation.missing-broker-fee";

        return new AccountingPostingCommandDto(
            commandId,
            ledgerBookId,
            periodId,
            draft.AccountingDate,
            recordedAtUtc,
            idempotencyKey,
            BuildManualPostingIntent(draft),
            SourceEventId: draft.ThreeWayFeeCorrection is { } fee
                ? ThreeWayFeeCorrectionIdentity.SourceEventId(fee) : draft.JournalEntryId,
            CorrelationId: TryParseGuid(request.CorrelationId),
            CausationId: draft.JournalEntryId,
            SourceJournalEntryId: sourceJournalEntryId,
            ExpectedVersion: expectedPeriodVersion,
            SourceEventType: sourceEventType,
            TreasuryContext: treasuryContext,
            ApprovalState: AccountingPostingApprovalStateDto.Approved,
            ApprovalId: NormalizeOptional(draft.ApprovalId),
            OperatorRationale: NormalizeOptional(request.Notes),
            Evidence: evidenceLinks.Select(link => new AccountingPostingEvidenceReferenceDto(
                EvidenceId: link,
                Uri: link,
                Kind: ClassifyManualPostingEvidence(link),
                SourceSystem: "ManualJournalEntryWorkbench",
                RetainedAtUtc: recordedAtUtc,
                RetainedBy: RequireText(request.Actor, nameof(request.Actor)),
                SubjectId: draft.JournalEntryId.ToString("D"))).ToArray(),
            ActionOrigin: request.ActionOrigin,
            LedgerBookId: ledgerBookId)
        {
            Actor = RequireText(request.Actor, nameof(request.Actor)),
            // Lets the store hold approver != preparer itself, not only this service.
            PreparedBy = string.IsNullOrWhiteSpace(draft.PreparedBy) ? null : draft.PreparedBy.Trim(),
            IntercompanyFx = draft.IntercompanyFx,
            ThreeWayFeeCorrection = draft.ThreeWayFeeCorrection,
            Provenance = string.IsNullOrWhiteSpace(draft.DataProvenanceToken) ? Meridian.Contracts.Operations.DataProvenance.Real
                : Meridian.Contracts.Operations.DataProvenanceExtensions.ParseTokenOrSimulated(draft.DataProvenanceToken)
        };
    }

    private static JournalEntryMetadata BuildManualJournalEntryMetadata(
        ManualJournalEntryDraftDto draft,
        AccountingPostingCommandDto postingCommand,
        IReadOnlyList<string> evidenceLinks,
        DateTimeOffset recordedAtUtc,
        ManualJournalSecurityMasterLineage? securityLineage)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddMetadataTag(tags, "private-capital.authority", draft.PrivateCapitalAuthorityJson);
        AddMetadataTag(tags, RecurringJournalEvidenceGuard.EvidenceTag, draft.RecurringJournalEvidenceJson);
        AddMetadataTag(tags, RecurringJournalEvidenceGuard.DigestTag, draft.RecurringJournalEvidenceDigest);
        AddMetadataTag(tags, ValuationMarkEvidenceGuard.EvidenceTag, draft.ValuationMarkEvidenceJson);
        AddMetadataTag(tags, ValuationMarkEvidenceGuard.DigestTag, draft.ValuationMarkEvidenceDigest);
        AddMetadataTag(tags, "consolidation.evidence", draft.ConsolidationEvidenceJson);
        AddMetadataTag(tags, "consolidation.digest", draft.ConsolidationEvidenceDigest);
        AddMetadataTag(tags, "manualJournalEntryId", draft.JournalEntryId.ToString("D"));
        AddMetadataTag(tags, SelfAttestedStep.JournalTag, SelfAttestationTag(draft, postingCommand));
        AddMetadataTag(tags, "manualJournalEntryStatus", draft.Status.ToString());
        AddMetadataTag(tags, "manualJournalEntryType", draft.EntryType.ToString());
        AddMetadataTag(tags, "intercompany.proposalId", draft.IntercompanyProposalId?.ToString("D"));
        AddMetadataTag(tags, "intercompany.sourceDigest", draft.IntercompanyProposalSourceDigest);
        AddMetadataTag(tags, IntercompanyAccrualEvidenceGuard.EvidenceTag, draft.IntercompanyAccrualEvidenceJson);
        AddMetadataTag(tags, IntercompanyAccrualEvidenceGuard.DigestTag, draft.IntercompanyAccrualEvidenceDigest);
        AddMetadataTag(tags, "accountingBasis", draft.AccountingBasis.ToString());
        AddMetadataTag(tags, "ledgerBookId", draft.LedgerBookId?.ToString("D"));
        AddMetadataTag(tags, "periodId", draft.PeriodId);
        if (draft.PriorPeriodAdjustmentSource is { } priorPeriod)
        {
            AddMetadataTag(tags, "prior-period.sourceJournalEntryId", priorPeriod.SourceJournalEntryId.ToString("D"));
            AddMetadataTag(tags, "prior-period.sourcePeriodId", priorPeriod.SourcePeriodId.ToString("D"));
            AddMetadataTag(tags, "prior-period.originalEffectiveDate", priorPeriod.OriginalEffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            AddMetadataTag(tags, "prior-period.intentId", priorPeriod.IntentId);
            AddMetadataTag(tags, "prior-period.reason", priorPeriod.Reason);
            AddMetadataTag(tags, "prior-period.reversalPolicy", priorPeriod.ReversePeriodEndMark ? "reverse-period-end-mark" : "reviewed-prior-period-correction");
            if (priorPeriod.Correction is { } priorCorrection)
            {
                AddMetadataTag(tags, "prior-period.correctionJournalEntryId", priorCorrection.JournalEntryId.ToString("D"));
                AddMetadataTag(tags, "prior-period.correctionAction", priorCorrection.ReverseSides ? "Reverse" : "Rebook");
                AddMetadataTag(tags, "prior-period.correctionReason", priorCorrection.Reason);
            }
        }
        AddMetadataTag(tags, "tenantId", draft.TenantId);
        AddMetadataTag(tags, "companyId", draft.CompanyId);
        AddMetadataTag(tags, "sourceEventId", postingCommand.SourceEventId?.ToString("D"));
        AddMetadataTag(tags, "sourceJournalEntryId", postingCommand.SourceJournalEntryId?.ToString("D"));
        if (draft.ThreeWayFeeCorrection is { } correction)
        {
            AddMetadataTag(tags, "externalTransactionId", correction.FeeTransactionId);
            AddMetadataTag(tags, "threeWayFeeEconomicKey", correction.EconomicKey);
        }
        AddBankMovementTags(tags, draft);
        AddMetadataTag(tags, "securityMasterProvenance", securityLineage?.Provenance);
        AddMetadataTag(tags, "securityMasterLineage", securityLineage?.Lineage);
        if (securityLineage?.PerLine is { } perLine)
        {
            tags["securityMaster.lineageMode"] = "per-line";
            foreach (var line in draft.Lines)
            {
                if (!perLine.TryGetValue(line.LineId, out var resolved))
                    continue;
                var entryId = CreateDeterministicGuid("manual-je-line", draft.JournalEntryId.ToString("D"), line.LineId, line.Side.ToString());
                var prefix = $"securityMaster.line.{entryId:D}.";
                tags[prefix + "securityId"] = resolved.SecurityId!.Value.ToString("D");
                tags[prefix + "provenance"] = resolved.Provenance;
                tags[prefix + "lineage"] = resolved.Lineage;
            }
        }
        if (evidenceLinks.Count > 0)
        {
            tags["evidenceLinks"] = string.Join("|", evidenceLinks);
        }

        IReadOnlyList<JournalEvidenceReference> recurringSources = draft.RecurringJournalEvidenceJson is null ? []
            : RecurringJournalEvidenceGuard.Deserialize(draft.RecurringJournalEvidenceJson)?.SourceEvidence
                ?? throw new InvalidOperationException("Recurring source provenance is unavailable at posting.");
        return new JournalEntryMetadata(
            ActivityType: "ManualJournalEntry",
            Symbol: securityLineage?.Symbol,
            SecurityId: securityLineage?.SecurityId,
            ProjectId: NormalizeOptional(draft.FundProfileId),
            LedgerBook: draft.LedgerBookId?.ToString("D"),
            FinancialAccountId: securityLineage?.FinancialAccountId,
            EffectiveDate: postingCommand.TreasuryContext?.EffectiveDate ?? draft.AccountingDate,
            IdempotencyKey: postingCommand.IdempotencyKey,
            FundEventId: NormalizeOptional(postingCommand.TreasuryContext?.FundEventId),
            FundEventType: NormalizeOptional(postingCommand.TreasuryContext?.FundEventType),
            CapitalAccountId: NormalizeOptional(postingCommand.TreasuryContext?.CapitalAccountId),
            InvestorId: NormalizeOptional(postingCommand.TreasuryContext?.InvestorId),
            PaymentIntentId: NormalizeOptional(postingCommand.TreasuryContext?.PaymentIntentId),
            SettlementReference: NormalizeOptional(postingCommand.TreasuryContext?.SettlementReference),
            Tags: tags,
            EvidenceReferences: recurringSources.Concat(evidenceLinks.Where(link => !recurringSources.Any(source => source.Uri == link))
                .Select(link => ClassificationEvidence.IsLink(link)
                    ? ClassificationEvidence.Reference(link, recordedAtUtc, draft.PostedBy ?? "manual-journal-entry-workbench")
                    : new JournalEvidenceReference(
                EvidenceId: link,
                Uri: link,
                Kind: ClassifyManualPostingEvidence(link).ToString(),
                SourceSystem: "ManualJournalEntryWorkbench",
                RetainedAtUtc: recordedAtUtc,
                RetainedBy: NormalizeOptional(draft.PostedBy) ?? "manual-journal-entry-workbench",
                SubjectId: draft.JournalEntryId.ToString("D")))).ToArray());
    }

    private async Task<ManualJournalSecurityMasterLineage?> ResolveSecurityMasterPostingLineageAsync(
        ManualJournalEntryDraftDto draft,
        IReadOnlyDictionary<string, ChartOfAccountsNodeDto> chartByPath,
        CancellationToken ct)
    {
        var instrumentLines = draft.Lines
            .Select(line => (Line: line, Account: chartByPath.GetValueOrDefault(line.AccountPath)))
            .Where(static item =>
                item.Line.SecurityId.HasValue ||
                item.Line.Dimensions?.InstrumentId.HasValue == true ||
                !string.IsNullOrWhiteSpace(item.Line.LedgerAccountSymbol) ||
                item.Line.LedgerAccountSecurityId.HasValue ||
                !string.IsNullOrWhiteSpace(item.Account?.Symbol))
            .ToArray();
        if (instrumentLines.Length == 0)
            return null;

        if (FindLedgerAccountSecurityMismatch(draft) is { } mismatch)
            throw new InvalidOperationException(mismatch);

        if (instrumentLines.Any(item => (item.Line.SecurityId ?? item.Line.Dimensions?.InstrumentId).GetValueOrDefault() == Guid.Empty))
            throw new InvalidOperationException("Every instrument-bearing opening line requires its own resolved Security Master identity before posting.");

        var securityIds = instrumentLines
            .Select(static item => item.Line.SecurityId ?? item.Line.Dimensions?.InstrumentId)
            .Where(static value => value.HasValue && value.Value != Guid.Empty)
            .Select(static value => value!.Value)
            .Distinct()
            .ToArray();
        // A prior-period inverse retains server-owned source authority. A client-supplied
        // idempotency prefix alone cannot authorize a mixed-security manual journal.
        var verifiedPriorPeriodAdjustment = securityIds.Length > 1
            && draft.PriorPeriodAdjustmentSource is not null
            && await ValidatePriorPeriodAdjustmentAsync(draft, ct).ConfigureAwait(false) is null;
        var verifiedOpeningCorrection = securityIds.Length > 1 && IsOpeningCorrectionDraft(draft)
            && await ValidateOpeningCorrectionAsync(draft, chartByPath, ct).ConfigureAwait(false) is null;
        if (securityIds.Length > 1 && (IsOpeningBalanceDraft(draft) || verifiedPriorPeriodAdjustment || verifiedOpeningCorrection))
        {
            var perLine = new Dictionary<string, ManualJournalSecurityMasterLineage>(StringComparer.Ordinal);
            foreach (var group in instrumentLines.GroupBy(item => item.Line.SecurityId ?? item.Line.Dimensions?.InstrumentId))
            {
                var resolved = await ResolveSecurityMasterPostingLineageAsync(draft with { Lines = group.Select(item => item.Line).ToArray() }, chartByPath, ct)
                    ?? throw new InvalidOperationException("Opening line Security Master provenance is unavailable.");
                foreach (var item in group)
                    perLine.Add(item.Line.LineId, resolved);
            }
            return new ManualJournalSecurityMasterLineage(null, null,
                instrumentLines.Select(item => item.Line.LedgerAccountFinancialAccountId).Distinct(StringComparer.OrdinalIgnoreCase).SingleOrDefault(),
                string.Join('|', perLine.Values.Select(value => value.Provenance).Distinct(StringComparer.Ordinal)),
                string.Join('|', perLine.Values.Select(value => value.Lineage).Distinct(StringComparer.Ordinal)), perLine);
        }
        if (securityIds.Length != 1)
        {
            throw new InvalidOperationException(
                securityIds.Length == 0
                    ? "Instrument-bearing manual journal lines require a resolved Security Master security id before posting."
                    : "Manual journal entries must be split by Security Master security id before posting.");
        }

        if (_securityMasterQueryService is null)
        {
            throw new InvalidOperationException(
                "Instrument-bearing manual journal posting requires an authoritative Security Master query service.");
        }

        var securityId = securityIds[0];
        var asOfUtc = new DateTimeOffset(draft.AccountingDate.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var security = await _securityMasterQueryService.GetByIdAsOfAsync(securityId, asOfUtc, ct).ConfigureAwait(false)
                       ?? await _securityMasterQueryService.GetByIdAsync(securityId, ct).ConfigureAwait(false)
                       ?? throw new InvalidOperationException(
                           $"Security Master security '{securityId:D}' was not found at posting time.");
        if (security.Status != SecurityStatusDto.Active)
        {
            throw new InvalidOperationException(
                $"Security Master security '{securityId:D}' is {security.Status}; only active securities can be posted.");
        }

        if (!string.Equals(security.Currency?.Trim(), draft.Currency?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Security Master security '{securityId:D}' currency '{security.Currency}' does not match journal base currency '{draft.Currency}'; governed FX translation is required.");
        }

        var symbols = instrumentLines
            .Select(static item => NormalizeOptional(item.Line.LedgerAccountSymbol) ?? NormalizeOptional(item.Account?.Symbol))
            .Where(static value => value is not null)
            .Select(static value => value!.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (symbols.Length != 1)
        {
            throw new InvalidOperationException(
                symbols.Length == 0
                    ? $"Security Master security '{securityId:D}' requires one instrument symbol before posting."
                    : "Manual journal entries with multiple instrument symbols must be split before posting.");
        }

        var symbol = symbols[0];
        if (!SecurityMasterRecordContainsSymbol(security, symbol))
        {
            throw new InvalidOperationException(
                $"Instrument symbol '{symbol}' does not match authoritative Security Master record '{securityId:D}'.");
        }

        var securityIdToken = securityId.ToString("N");
        var provenance = $"security-master:{securityIdToken};server-resolved:true;approved:true;status:{security.Status};version:{security.Version};currency:{security.Currency.Trim().ToUpperInvariant()}";
        var lineage = string.Join(
            '|',
            instrumentLines.Select(item =>
                $"{symbol}:{securityIdToken}:ledger-map:manual-journal:{symbol}:{securityIdToken}:{Uri.EscapeDataString(item.Line.AccountPath)}:sm-approval:security-master-active:{securityIdToken}:security-status:{security.Status}:{provenance}"));
        var financialAccounts = instrumentLines
            .Select(static item => NormalizeOptional(item.Line.LedgerAccountFinancialAccountId))
            .Where(static value => value is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ManualJournalSecurityMasterLineage(
            securityId,
            symbol,
            financialAccounts.Length == 1 ? financialAccounts[0] : null,
            provenance,
            lineage);
    }

    /// <summary>
    /// Security Master review F2: a line's ledger account key (<c>LedgerAccountSecurityId</c>, carried
    /// from the posted line through reversal, rebook and correction drafts) must name the same security
    /// as the line's instrument. Otherwise an edited correction line would post to one security's
    /// account while claiming another's instrument.
    /// </summary>
    internal static string? FindLedgerAccountSecurityMismatch(ManualJournalEntryDraftDto draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        foreach (var line in draft.Lines)
        {
            if (line.LedgerAccountSecurityId is not { } accountSecurityId)
                continue;
            if (accountSecurityId == Guid.Empty)
                return $"Manual journal entry line '{line.LineId}' carries an empty ledger account Security Master identity.";
            var instrument = line.SecurityId ?? line.Dimensions?.InstrumentId;
            if (instrument is null)
                return $"Manual journal entry line '{line.LineId}' is keyed to Security Master identity {accountSecurityId:D} but names no instrument; restore the line's security.";
            if (instrument.Value != accountSecurityId)
                return $"Manual journal entry line '{line.LineId}' is keyed to Security Master identity {accountSecurityId:D} but names instrument {instrument.Value:D}; corrections keep the posted line's account identity.";
        }

        return null;
    }

    private static bool SecurityMasterRecordContainsSymbol(SecurityDetailDto security, string symbol)
        => string.Equals(security.DisplayName?.Trim(), symbol, StringComparison.OrdinalIgnoreCase) ||
           security.Identifiers.Any(identifier =>
               string.Equals(identifier.Value?.Trim(), symbol, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(identifier.NormalizedValue?.Trim(), symbol, StringComparison.OrdinalIgnoreCase)) ||
           security.Aliases.Any(alias =>
               alias.IsEnabled && string.Equals(alias.AliasValue?.Trim(), symbol, StringComparison.OrdinalIgnoreCase));

    private sealed record ManualJournalSecurityMasterLineage(
        Guid? SecurityId,
        string? Symbol,
        string? FinancialAccountId,
        string Provenance,
        string Lineage,
        IReadOnlyDictionary<string, ManualJournalSecurityMasterLineage>? PerLine = null);

    private static AccountingPostingIntentDto BuildManualPostingIntent(ManualJournalEntryDraftDto draft)
    {
        if (draft.ReversalOfJournalEntryId.HasValue)
        {
            return AccountingPostingIntentDto.Reversal;
        }

        if (draft.RebookedFromJournalEntryId.HasValue)
        {
            return AccountingPostingIntentDto.Rebook;
        }

        return draft.IsAdjustingEntry ? AccountingPostingIntentDto.Adjustment : AccountingPostingIntentDto.Originating;
    }

    private static LedgerPostingKindDto BuildManualPostingKind(ManualJournalEntryDraftDto draft)
        => draft.EntryType == ManualJournalEntryTypeDto.ClosingEntry
            ? LedgerPostingKindDto.ClosingEntry
            : draft.IsAdjustingEntry || draft.ReversalOfJournalEntryId.HasValue || draft.RebookedFromJournalEntryId.HasValue
                ? LedgerPostingKindDto.Adjustment
                : LedgerPostingKindDto.Originating;

    private static LedgerAdjustmentApprovalMetadataDto? BuildManualAdjustmentApproval(
        ManualJournalEntryDraftDto draft,
        AccountingPostingCommandDto postingCommand,
        IReadOnlyList<string> evidenceLinks,
        DateTimeOffset recordedAtUtc)
    {
        if (!draft.IsAdjustingEntry && !draft.ReversalOfJournalEntryId.HasValue && !draft.RebookedFromJournalEntryId.HasValue)
        {
            return null;
        }

        var approvalId = NormalizeOptional(draft.ApprovalId)
            ?? throw new InvalidOperationException("Correction posting requires a retained approval id.");
        var approvedBy = NormalizeOptional(draft.ApprovedBy)
            ?? throw new InvalidOperationException("Correction posting requires a retained approving actor.");
        var approvedAt = draft.ApprovedAtUtc
            ?? throw new InvalidOperationException("Correction posting requires a retained approval timestamp.");
        if (draft.IsAdjustingEntry && !draft.ReversalOfJournalEntryId.HasValue && !draft.RebookedFromJournalEntryId.HasValue)
            return new LedgerAdjustmentApprovalMetadataDto(approvalId, LedgerAdjustmentApprovalStatusDto.Approved,
                approvedBy, approvedAt, "reviewed-adjusting-entry",
                GovernanceCaseId: draft.ThreeWayFeeCorrection is { } correction
                    ? "three-way-fee:" + correction.EconomicKey : "manual-adjustment:" + draft.JournalEntryId.ToString("D"),
                EvidenceLink: evidenceLinks.FirstOrDefault(), Notes: "Journal approval retained before adjusting entry posting.");
        var sourceJournalEntryId = postingCommand.SourceJournalEntryId
            ?? throw new InvalidOperationException("Correction posting requires source journal-entry lineage.");
        var evidenceLink = evidenceLinks.FirstOrDefault();

        return new LedgerAdjustmentApprovalMetadataDto(
            approvalId,
            LedgerAdjustmentApprovalStatusDto.Approved,
            approvedBy,
            approvedAt,
            draft.ReversalOfJournalEntryId.HasValue ? "period-close-reversal" : "governed-rebook",
            GovernanceCaseId: $"journal-correction:{sourceJournalEntryId:D}",
            EvidenceLink: evidenceLink,
            Notes: $"Governed correction approved before posting at {recordedAtUtc:O}.");
    }

    private static AccountingPostingEvidenceKindDto ClassifyManualPostingEvidence(string evidenceLink)
    {
        if (evidenceLink.Contains("approval", StringComparison.OrdinalIgnoreCase))
        {
            return AccountingPostingEvidenceKindDto.Approval;
        }

        if (evidenceLink.Contains("reconciliation", StringComparison.OrdinalIgnoreCase) ||
            evidenceLink.Contains("reconcile", StringComparison.OrdinalIgnoreCase))
        {
            return AccountingPostingEvidenceKindDto.Reconciliation;
        }

        if (evidenceLink.Contains("posting", StringComparison.OrdinalIgnoreCase) ||
            evidenceLink.Contains("audit", StringComparison.OrdinalIgnoreCase))
        {
            return AccountingPostingEvidenceKindDto.AuditSupport;
        }

        if (evidenceLink.Contains("correction", StringComparison.OrdinalIgnoreCase) ||
            evidenceLink.Contains("reversal", StringComparison.OrdinalIgnoreCase) ||
            evidenceLink.Contains("rebook", StringComparison.OrdinalIgnoreCase))
        {
            return AccountingPostingEvidenceKindDto.Correction;
        }

        return AccountingPostingEvidenceKindDto.Source;
    }

    private static LedgerLineDimensionSet? ToLedgerLineDimensions(LedgerDimensionSetDto? dimensions)
    {
        if (dimensions is null)
        {
            return null;
        }

        return new LedgerLineDimensionSet(
            FundId: NormalizeOptional(dimensions.FundId),
            EntityId: NormalizeOptional(dimensions.EntityId),
            SleeveId: NormalizeOptional(dimensions.SleeveId),
            StrategyId: NormalizeOptional(dimensions.StrategyId),
            InvestorId: NormalizeOptional(dimensions.InvestorId),
            CapitalAccountId: NormalizeOptional(dimensions.CapitalAccountId),
            InstrumentId: dimensions.InstrumentId,
            TaxLotId: NormalizeOptional(dimensions.TaxLotId),
            CostCenterId: NormalizeOptional(dimensions.CostCenterId),
            CounterpartyId: NormalizeOptional(dimensions.CounterpartyId),
            ExternalGlDimensions: dimensions.ExternalGlDimensions
                .Where(static item => !string.IsNullOrWhiteSpace(item.Key) && !string.IsNullOrWhiteSpace(item.Value))
                .OrderBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static item => item.Key.Trim(), static item => item.Value.Trim(), StringComparer.OrdinalIgnoreCase),
            OrganizationId: NormalizeOptional(dimensions.OrganizationId),
            PortfolioId: NormalizeOptional(dimensions.PortfolioId),
            BookId: NormalizeOptional(dimensions.BookId),
            AccountId: NormalizeOptional(dimensions.AccountId),
            CustomerId: NormalizeOptional(dimensions.CustomerId),
            VendorId: NormalizeOptional(dimensions.VendorId),
            ProjectId: NormalizeOptional(dimensions.ProjectId))
        {
            PositionId = dimensions.PositionId,
            AccountingArrangementId = NormalizeOptional(dimensions.AccountingArrangementId),
            AccountingArrangementRevisionId = NormalizeOptional(dimensions.AccountingArrangementRevisionId),
            ChartAccountNodeId = NormalizeOptional(dimensions.ChartAccountNodeId),
            AccountBindingRevisionId = NormalizeOptional(dimensions.AccountBindingRevisionId),
            IntercompanyTransactionId = NormalizeOptional(dimensions.IntercompanyTransactionId),
            IntercompanyAgreementId = dimensions.IntercompanyAgreementId,
            IntercompanyAgreementVersion = dimensions.IntercompanyAgreementVersion
        };
    }

    internal static bool TryMapLedgerAccountType(string? value, out LedgerAccountType accountType)
    {
        switch (value?.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant())
        {
            case "ASSET":
            case "CONTRAASSET":
                accountType = LedgerAccountType.Asset;
                return true;
            case "LIABILITY":
            case "CONTRALIABILITY":
                accountType = LedgerAccountType.Liability;
                return true;
            case "EQUITY":
                accountType = LedgerAccountType.Equity;
                return true;
            case "REVENUE":
            case "INCOME":
                accountType = LedgerAccountType.Revenue;
                return true;
            case "EXPENSE":
                accountType = LedgerAccountType.Expense;
                return true;
            default:
                accountType = default;
                return false;
        }
    }

    private static DateTimeOffset ToAccountingTimestamp(DateOnly accountingDate)
        => new(accountingDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static Guid? TryParseGuid(string? value)
        => Guid.TryParse(value, out var parsed) && parsed != Guid.Empty ? parsed : null;

    private static Guid CreateDeterministicGuid(params string?[] parts)
    {
        var input = string.Join("|", parts.Select(NormalizeOptional));
        var hash = Sha256Digest.ComputeBytesUtf8(input);
        return new Guid(hash[..16]);
    }

    private static void AddMetadataTag(Dictionary<string, string> tags, string key, string? value)
    {
        var normalized = NormalizeOptional(value);
        if (normalized is not null)
        {
            tags[key] = normalized;
        }
    }

    private async Task<JournalEntryLifecycleActionResultDto> CreateCorrectionDraftAsync(
        ManualJournalEntryDraftDto posted,
        JournalEntryLifecycleActionRequestDto request,
        bool reverseSides,
        string auditAction,
        DateTimeOffset recordedAtUtc,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Notes))
        {
            throw new InvalidOperationException("Manual journal reversal and rebook actions require a correction reason.");
        }

        if (request.EvidenceLinks.Count == 0)
        {
            throw new InvalidOperationException("Manual journal reversal and rebook actions require retained correction evidence.");
        }

        if (!HasManualJournalCorrectionEvidence(request.EvidenceLinks))
        {
            throw new InvalidOperationException("Manual journal reversal and rebook actions require retained reversal, rebook, correction, approval, or review evidence.");
        }

        if (!HasManualJournalCorrectionEvidenceWithProvenance(posted, request.EvidenceLinks))
        {
            throw new InvalidOperationException("Manual journal reversal and rebook evidence must reference correction intent, the posted journal entry or accounting period, the scoped ledger book, and any retained tenant/company scope on the same evidence artifact.");
        }

        var selfAttested = await RequireIndependentActorOrSelfAttestAsync(posted, request, ct).ConfigureAwait(false);

        var accrualCorrection = IntercompanyAccrualEvidenceGuard.IsAccrualDraft(posted);
        if (accrualCorrection && !reverseSides && request.RebookLines.Count > 0)
        {
            throw new InvalidOperationException(
                "A posted intercompany accrual cannot be rebooked with replacement lines; reverse it and recompute from the source facts instead.");
        }

        var correctionId = Guid.NewGuid();
        var correctionLines = request.RebookLines.Count > 0 && !reverseSides
            ? request.RebookLines
            : posted.Lines
                .Select(line => line with
                {
                    LineId = $"{(reverseSides ? "reversal" : "rebook")}-{line.LineId}",
                    Side = reverseSides ? ReverseSide(line.Side) : line.Side,
                    EvidenceLink = line.EvidenceLink ?? request.EvidenceLinks.FirstOrDefault()
                })
                .ToArray();
        var openingCorrection = IsOpeningBalanceDraft(posted) || IsOpeningCorrectionDraft(posted);
        if (!reverseSides)
        {
            // A rebook replaces the already posted journal, which stays posted and cannot be reversed
            // afterwards (its status becomes Rebooked). Retain its exact inverse and the reviewed
            // replacement in one balanced draft; appending the replacement alone would count the
            // original economics twice. Unchanged terms net to zero.
            var inverse = posted.Lines.Select((line, index) => line with
            {
                LineId = $"rebook-inverse-{index + 1}",
                Side = ReverseSide(line.Side),
                EvidenceLink = line.EvidenceLink ?? request.EvidenceLinks.FirstOrDefault()
            });
            correctionLines = inverse.Concat(correctionLines.Select((line, index) => line with
            { LineId = $"rebook-replacement-{index + 1}" })).ToArray();
        }
        var toStatus = reverseSides
            ? ManualJournalEntryStatusDto.Reversed
            : ManualJournalEntryStatusDto.Rebooked;
        var transition = BuildTransition(posted.Status, toStatus, request, recordedAtUtc, selfAttested);
        var actor = RequireText(request.Actor, nameof(request.Actor));
        var reason = request.Notes.Trim();
        var reversal = reverseSides
            ? new JournalEntryReversalDto(posted.JournalEntryId, correctionId, reason, recordedAtUtc, actor)
            : null;
        var rebook = reverseSides
            ? null
            : new JournalEntryRebookDto(posted.JournalEntryId, correctionId, reason, recordedAtUtc, actor);
        var correctionTransition = BuildTransition(posted.Status, ManualJournalEntryStatusDto.Draft, request, recordedAtUtc);
        var corrected = posted with
        {
            Status = toStatus,
            UpdatedAtUtc = recordedAtUtc,
            Version = posted.Version + 1,
            EvidenceLinks = MergeEvidenceLinks(posted.EvidenceLinks, request.EvidenceLinks),
            LifecycleTransitions = posted.LifecycleTransitions.Append(transition).ToArray(),
            Reversal = reversal,
            Rebook = rebook
        };
        var correction = posted with
        {
            JournalEntryId = correctionId,
            ThreeWayFeeCorrection = null,
            BankMovement = null,
            Status = ManualJournalEntryStatusDto.Draft,
            Memo = string.IsNullOrWhiteSpace(request.Notes)
                ? $"{(reverseSides ? "Reversal" : "Rebook")} for journal entry {posted.JournalEntryId:D}"
                : request.Notes.Trim(),
            CreatedAtUtc = recordedAtUtc,
            UpdatedAtUtc = recordedAtUtc,
            Version = 1,
            PreparedBy = RequireText(request.Actor, nameof(request.Actor)),
            Lines = correctionLines,
            EvidenceLinks = MergeEvidenceLinks(posted.EvidenceLinks, request.EvidenceLinks),
            EvidenceAttachments = NormalizeAttachments(posted.EvidenceAttachments, request.Actor),
            ValidationIssues = [],
            ApprovalId = null,
            SubmittedAtUtc = null,
            SubmittedBy = null,
            EntryType = reverseSides ? ManualJournalEntryTypeDto.Reversal : posted.EntryType,
            LifecycleTransitions = [correctionTransition],
            ReversalOfJournalEntryId = reverseSides ? posted.JournalEntryId : null,
            RebookedFromJournalEntryId = reverseSides ? null : posted.JournalEntryId,
            ApprovedAtUtc = null,
            ApprovedBy = null,
            PostedAtUtc = null,
            PostedBy = null,
            ClosedLockedAtUtc = null,
            CloseLockedBy = null,
            Reversal = reversal,
            Rebook = rebook
        };
        if (posted.PriorPeriodAdjustmentSource is { } priorPeriodSource)
        {
            correction = correction with
            {
                PriorPeriodAdjustmentSource = priorPeriodSource with
                {
                    ExpectedLines = correctionLines,
                    Correction = new PriorPeriodAdjustmentCorrectionDto(posted.JournalEntryId, reverseSides, reason)
                },
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = $"prior-period|book={posted.LedgerBookId:N}|source={priorPeriodSource.SourceJournalEntryId:N}|intent={Uri.EscapeDataString(priorPeriodSource.IntentId)}|correction={correctionId:N}" }
            };
        }
        if (openingCorrection)
        {
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = $"portfolio-opening-correction:{posted.JournalEntryId:D}:{correctionId:D}" }
            };
        }
        if (Meridian.FinancialOperations.Ledger.Exchange.JournalFileStaging.IsImportIdentity(posted.TreasuryContext?.IdempotencyKey))
        {
            // The imported key is the posted original's ledger idempotency key; a correction reusing it would collide.
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = Meridian.FinancialOperations.Ledger.Exchange.JournalFileStaging.CorrectionIdentity(posted.JournalEntryId, correctionId) }
            };
        }
        if (FundUnitCapitalJournals.IsRegisterKey(posted.TreasuryContext?.IdempotencyKey))
        {
            // The clone would otherwise reuse the posted journal's identity for different content.
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = FundUnitCapitalJournals.CorrectionKey(posted.JournalEntryId, correctionId) }
            };
        }
        if (posted.ReconciliationBreakId is not null)
            correction = WithBreakCorrectionIdentity(correction);
        if (posted.ThreeWayFeeCorrection is not null)
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = "three-way-fee-linked-correction:" + correctionId.ToString("D") }
            };
        if (IntercompanyAccrualEvidenceGuard.IsAccrualDraft(posted))
        {
            // The clone would otherwise reuse the posted accrual's posting identity for different content.
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = IntercompanyAccrualEvidenceGuard.CorrectionKey(posted.JournalEntryId, correctionId) }
            };
        }
        if (Meridian.FinancialOperations.Intercompany.IntercompanySettlementDraftService.IsSettlementKey(posted.TreasuryContext?.IdempotencyKey))
        {
            // The clone would otherwise reuse the posted settlement's posting identity for different content.
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = Meridian.FinancialOperations.Intercompany.IntercompanySettlementDraftService.CorrectionKey(posted.JournalEntryId, correctionId) }
            };
        }
        if (posted.RecurringJournalEvidenceJson is { } recurringJson)
        {
            var evidence = RecurringJournalEvidenceGuard.Deserialize(recurringJson)
                ?? throw new InvalidOperationException("Recurring correction requires its retained source provenance.");
            correction = correction with
            {
                TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
                { IdempotencyKey = RecurringJournalEvidenceGuard.CorrectionKey(evidence.OccurrenceKey, correctionId) }
            };
        }
        if (ClassificationEvidence.IsProtected(posted))
            correction = CorrectStatementDraft(posted, correction);
        correction = await NormalizeAndValidateAsync(correction, allowIncomplete: false, ct,
            prospectiveOpeningCorrectionParent: openingCorrection ? corrected : null).ConfigureAwait(false);
        if (correction.ValidationIssues.Any(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical))
        {
            throw new InvalidOperationException("Manual journal reversal and rebook actions cannot transition the posted entry while the generated correction draft has critical validation issues.");
        }
        if (correction.PriorPeriodAdjustmentSource is { } normalizedPriorPeriod)
            correction = correction with { PriorPeriodAdjustmentSource = normalizedPriorPeriod with { ExpectedLines = correction.Lines } };

        // The source transition and its source-linked correction are one accounting mutation.
        // Retaining either draft without the other creates an unrecoverable workbench state, so
        // stores must publish both together or leave the prior source unchanged.
        var result = new JournalEntryLifecycleActionResultDto(corrected, transition, [correction]);
        await PersistMutationAsync([corrected, correction], [reverseSides ? "manual-je.reverse" : "manual-je.rebook", auditAction],
            request.Actor, request.CorrelationId, request.ReportGroupPrincipalIds, result, ct).ConfigureAwait(false);
        return result;
    }

    // Record equality compares the external GL dictionary by reference, and normalization
    // allocates a new one on every save, so posting terms are compared by value.
    private static bool SamePostingDimensions(LedgerDimensionSetDto? left, LedgerDimensionSetDto? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        var shared = left.ExternalGlDimensions;
        return left == right with { ExternalGlDimensions = shared } &&
               left.ExternalGlDimensions.Count == right.ExternalGlDimensions.Count &&
               left.ExternalGlDimensions.All(item => right.ExternalGlDimensions.TryGetValue(item.Key, out var value) &&
                   string.Equals(item.Value, value, StringComparison.Ordinal));
    }

    private static bool SamePostingLines(IReadOnlyList<ManualJournalEntryLineDto> left, IReadOnlyList<ManualJournalEntryLineDto> right)
        => left.Count == right.Count &&
           left.Zip(right).All(static pair =>
               pair.First with { Dimensions = null } == pair.Second with { Dimensions = null } &&
               SamePostingDimensions(pair.First.Dimensions, pair.Second.Dimensions));
}
