using System.Text.Json;
using Meridian.FinancialOperations.Ledger;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Ledger;
using PeriodPostingDecision = Meridian.FSharp.Ledger.PeriodPostingDecision;
using PeriodRules = Meridian.FSharp.Ledger.PeriodRules;
using SecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Builds ledger journal writes for loan events using the applicable accounting policy.
/// </summary>
public sealed class LoanAccountingProjector
{
    private readonly IChartOfAccounts _chartOfAccounts = StandardChartOfAccounts.Instance;
    private readonly ILedgerJournalStore? _journalStore;
    private readonly IAccountingPolicyService _accountingPolicyService;
    private readonly SecurityMasterQueryService? _securityMasterQueryService;
    private readonly DirectLendingOptions _options;
    private readonly IConfiguredLedgerAccountResolver? _accountResolver;
    private readonly IFundProfileTenancyRegistry? _tenancyRegistry;
    private readonly IFundScopeTenantAccessor? _tenantAccessor;

    public LoanAccountingProjector(
        ILedgerJournalStore? journalStore,
        IAccountingPolicyService accountingPolicyService,
        SecurityMasterQueryService? securityMasterQueryService = null,
        DirectLendingOptions? options = null,
        IConfiguredLedgerAccountResolver? accountResolver = null,
        IFundProfileTenancyRegistry? tenancyRegistry = null,
        IFundScopeTenantAccessor? tenantAccessor = null)
    {
        _journalStore = journalStore;
        _accountingPolicyService = accountingPolicyService;
        _securityMasterQueryService = securityMasterQueryService;
        _options = options ?? new DirectLendingOptions();
        _accountResolver = accountResolver;
        _tenancyRegistry = tenancyRegistry;
        _tenantAccessor = tenantAccessor;
    }

    public async Task<IReadOnlyList<LedgerJournalEntryWrite>> ProjectAsync(
        Guid loanId,
        LoanContractDetailDto contract,
        string eventType,
        DateOnly? effectiveDate,
        JsonDocument payload,
        Guid sourceEventId,
        DirectLendingEventWriteMetadata metadata,
        CancellationToken ct,
        LedgerPostingKindDto postingKind = LedgerPostingKindDto.Originating,
        LedgerAdjustmentApprovalMetadataDto? adjustmentApproval = null)
    {
        var accountingDate = effectiveDate ?? contract.EffectiveDate;
        // Identity derives from the source event, so projecting the same event again gives the same
        // journal and line ids.
        var idempotencyKey = $"direct-lending:{loanId:N}:{eventType}:{sourceEventId:N}";
        var journalEntryId = StableId(idempotencyKey);
        var timestamp = new DateTimeOffset(accountingDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var currency = contract.CurrentTerms.BaseCurrency.ToString();
        var lines = new List<LedgerEntry>();
        var description = eventType switch
        {
            "loan.drawdown-booked" => "Loan drawdown funding",
            "loan.daily-accrual-posted" => "Loan daily accrual",
            "loan.daily-accrual-reversed" => "Loan daily accrual reversal",
            "loan.fee-assessed" => "Loan fee assessment",
            "loan.prepayment-penalty-charged" => "Loan prepayment penalty",
            "loan.pik-capitalized" => "Loan PIK capitalization",
            "loan.principal-payment-applied" => "Loan principal receipt",
            "loan.mixed-payment-applied" => "Loan cash receipt",
            "loan.unapplied-cash-applied" => "Loan unapplied cash applied",
            "loan.unapplied-cash-refunded" => "Loan unapplied cash refund",
            "loan.write-off-applied" => "Loan write-off",
            "loan.discount-premium-amortized" or "DiscountPremiumAmortized" => "Loan discount/premium amortization",
            "loan.restructured" or "LoanRestructured" => "Loan restructuring",
            _ => eventType
        };
        var securityReference = contract.CurrentTerms.SecurityMasterReference;
        var instrumentSymbol = NormalizeSymbol(securityReference?.Symbol);

        void Add(LedgerAccountRole accountRole, decimal debit, decimal credit)
        {
            var account = _chartOfAccounts.Resolve(
                accountRole,
                loanId.ToString("D"),
                accountRole == LedgerAccountRole.Cash ? null : instrumentSymbol);
            if (debit < 0m || credit < 0m)
            {
                // Fail closed: a negative amount would otherwise be dropped (or posted inverted)
                // while the loan event itself is still persisted.
                throw new DirectLendingCommandException(
                    new DirectLendingCommandError(
                        DirectLendingErrorCode.Validation,
                        $"Direct-lending ledger event '{eventType}' produced a negative amount for account '{account.Name}'; the journal was not posted."));
            }

            if (debit == 0m && credit == 0m)
            {
                return;
            }

            lines.Add(new LedgerEntry(
                StableId(FormattableString.Invariant($"{idempotencyKey}|line={lines.Count + 1}")),
                journalEntryId,
                timestamp,
                account,
                debit,
                credit,
                description,
                currency: new LedgerEntryCurrency(currency, currency, debit, credit, 1m)));
        }

        foreach (var line in DirectLendingJournalLines.ForEvent(eventType, payload.RootElement, loanId, journalEntryId, sourceEventId))
        {
            Add(DirectLendingJournalLines.RequiredRole(line), line.Debit, line.Credit);
        }

        if (lines.Count == 0)
        {
            return [];
        }

        if (_journalStore is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    "Ledger journal store is required for direct-lending ledger-impacting events."));
        }

        var period = await ResolvePostingPeriodAsync(accountingDate, postingKind, ct).ConfigureAwait(false);
        if (period is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"No ledger accounting period accepts {postingKind} posting date '{accountingDate:yyyy-MM-dd}'."));
        }

        var configuredBook = _options.LedgerBookId is { } configuredBookId
            ? await _journalStore.GetLedgerBookAsync(configuredBookId, ct).ConfigureAwait(false)
                ?? throw new LedgerValidationException("Configured loan ledger book is unavailable.")
            : null;
        var policyQuery = configuredBook is null
            ? new AccountingPolicyQuery(AccountingBasisKindDto.Primary, accountingDate)
            : new AccountingPolicyQuery(configuredBook.AccountingBasis, accountingDate,
                PolicyId: configuredBook.AccountingPolicyId, PolicyVersion: configuredBook.AccountingPolicyVersion,
                FundProfileId: configuredBook.FundProfileId, FundStructureNodeId: configuredBook.FundStructureNodeId);
        var policy = await _accountingPolicyService
            .ResolvePolicyAsync(policyQuery, ct)
            .ConfigureAwait(false);
        if (configuredBook is not null && (policy.AccountingBasis != configuredBook.AccountingBasis
            || !string.Equals(policy.PolicyId, configuredBook.AccountingPolicyId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(policy.Version, configuredBook.AccountingPolicyVersion, StringComparison.Ordinal)))
            throw new LedgerValidationException("Configured loan policy must match the retained book basis and exact policy version.");

        var securityLineage = await ResolveSecurityMasterPostingLineageAsync(securityReference, contract.CurrentTerms.BaseCurrency, eventType, ct).ConfigureAwait(false);
        instrumentSymbol = securityLineage.Symbol;
        lines = ApplyLedgerScope(lines, contract, loanId, instrumentSymbol, securityLineage.SecurityId, period.LedgerBookId);
        if (configuredBook is not null)
        {
            lines = await ResolveConfiguredAccountsAsync(lines, period, configuredBook, currency, ct).ConfigureAwait(false);
        }
        var postingCommandId = metadata.CommandId.GetValueOrDefault(sourceEventId);
        var sourceEvidence = new JournalEvidenceReference(
            $"direct-lending-event-{sourceEventId:N}",
            $"direct-lending://events/{sourceEventId:D}",
            AccountingPostingEvidenceKindDto.Source.ToString(),
            "DirectLending",
            timestamp,
            "meridian.direct-lending",
            SubjectId: loanId.ToString("D"),
            Description: eventType);

        var entry = new JournalEntry(
            journalEntryId,
            timestamp,
            description,
            lines,
            new JournalEntryMetadata(
                ActivityType: eventType,
                Symbol: instrumentSymbol,
                SecurityId: securityLineage.SecurityId,
                FinancialAccountId: loanId.ToString("D"),
                Institution: "DirectLending",
                EffectiveDate: accountingDate,
                IdempotencyKey: idempotencyKey,
                Tags: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["loanId"] = loanId.ToString("D"),
                    ["currency"] = currency,
                    ["sourceEventId"] = sourceEventId.ToString("D"),
                    ["sourceEventType"] = eventType,
                    ["securityMasterProvenance"] = securityLineage.Provenance,
                    ["securityMasterLineage"] = securityLineage.Lineage
                },
                EvidenceReferences: [sourceEvidence]));

        if (!entry.IsBalanced)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' produced an unbalanced journal; the journal was not posted. (journal entry '{journalEntryId:D}', loan '{loanId:D}', source event '{sourceEventId:D}')"));
        }

        return
        [
            new LedgerJournalEntryWrite(
                entry,
                AggregateId: loanId,
                PeriodId: period.PeriodId,
                CommandId: metadata.CommandId,
                CorrelationId: metadata.CorrelationId,
                AccountingBasis: policy.AccountingBasis,
                AccountingPolicyId: policy.PolicyId,
                AccountingPolicyVersion: policy.Version,
                RuleId: eventType,
                RuleVersion: policy.Version,
                SourceEventId: sourceEventId,
                PostingKind: postingKind,
                AdjustmentApproval: adjustmentApproval,
                LedgerBookId: period.LedgerBookId,
                PostingCommand: new AccountingPostingCommandDto(
                    postingCommandId,
                    loanId,
                    period.PeriodId,
                    accountingDate,
                    timestamp,
                    idempotencyKey,
                    postingKind == LedgerPostingKindDto.Adjustment
                        ? AccountingPostingIntentDto.Adjustment
                        : AccountingPostingIntentDto.Originating,
                    SourceEventId: sourceEventId,
                    CorrelationId: metadata.CorrelationId,
                    CausationId: postingCommandId,
                    ExpectedVersion: period.Version,
                    SourceEventType: eventType,
                    ApprovalState: adjustmentApproval?.Status == LedgerAdjustmentApprovalStatusDto.Approved
                        ? AccountingPostingApprovalStateDto.Approved
                        : AccountingPostingApprovalStateDto.NotRequired,
                    ApprovalId: adjustmentApproval?.ApprovalId,
                    LedgerBookId: period.LedgerBookId,
                    Evidence:
                    [
                        new AccountingPostingEvidenceReferenceDto(
                            sourceEvidence.EvidenceId,
                            sourceEvidence.Uri,
                            AccountingPostingEvidenceKindDto.Source,
                            sourceEvidence.SourceSystem,
                            sourceEvidence.RetainedAtUtc,
                            sourceEvidence.RetainedBy,
                            sourceEvidence.SubjectId,
                            sourceEvidence.ContentHash,
                            sourceEvidence.Description)
                    ]))
        ];
    }

    /// <summary>
    /// Reports whether a retained loan event requires a journal, using exactly the same amount
    /// validation and line projection as posting. Zero-value and non-accounting events have no
    /// required journal; unknown event types and malformed or negative accounting amounts fail closed.
    /// </summary>
    public static bool HasAccountingImpact(string eventType, JsonElement payload)
        => DirectLendingJournalLines.ForEvent(eventType, payload, Guid.Empty.ToString("D")).Count > 0;

    private async Task<LedgerAccountingPeriod?> ResolvePostingPeriodAsync(
        DateOnly accountingDate,
        LedgerPostingKindDto postingKind,
        CancellationToken ct)
    {
        var periods = (await _journalStore!.ListPeriodsAsync(ledgerBookId: _options.LedgerBookId, ct: ct).ConfigureAwait(false))
            .Where(period =>
                (!_options.LedgerBookId.HasValue || period.LedgerBookId == _options.LedgerBookId) &&
                period.StartDate <= accountingDate &&
                period.EndDate >= accountingDate &&
                IsPostableForKind(period.Status, postingKind))
            .OrderBy(period => period.StartDate)
            .Take(2)
            .ToArray();

        if (periods.Length > 1)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Multiple open accounting periods contain posting date '{accountingDate:yyyy-MM-dd}'."));
        }

        return periods.SingleOrDefault();
    }

    private static bool IsPostableForKind(string status, LedgerPostingKindDto postingKind)
    {
        // Loan accounting has always matched status names in any case, and leaves approval evidence to
        // LedgerPeriodPostingGuard when the entry is stored.
        return PeriodRules.DecidePosting(
            PeriodRules.NormalizeStatus(status),
            isAdjustment: postingKind == LedgerPostingKindDto.Adjustment,
            isClosingEntry: false,
            isApproved: true) == PeriodPostingDecision.Allowed;
    }

    private List<LedgerEntry> ApplyLedgerScope(
        IReadOnlyList<LedgerEntry> lines,
        LoanContractDetailDto contract,
        Guid loanId,
        string instrumentSymbol,
        Guid securityId,
        Guid? ledgerBookId)
    {
        var dimensions = new LedgerLineDimensionSet(
            EntityId: contract.Borrower.LegalEntityId?.ToString("D"),
            InstrumentId: securityId,
            CounterpartyId: contract.Borrower.BorrowerId.ToString("D"),
            BookId: ledgerBookId?.ToString("D"),
            AccountId: loanId.ToString("D"));

        return lines.Select(line =>
        {
            var account = line.Account with
            {
                Symbol = IsDirectLendingInstrumentAccount(line.Account.Name) ? instrumentSymbol : null
            };
            return new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp, account,
                line.Debit, line.Credit, line.Description, dimensions, line.Currency)
            {
                Memo = line.Memo,
                ChartAccount = _chartOfAccounts.GetPostingReference(account)
            };
        }).ToList();
    }

    private async Task<List<LedgerEntry>> ResolveConfiguredAccountsAsync(
        IReadOnlyList<LedgerEntry> lines,
        LedgerAccountingPeriod period,
        LedgerBookRecord book,
        string currency,
        CancellationToken ct)
    {
        var mappingRevision = _options.LedgerChartMappingRevision;
        if (_accountResolver is null || _tenancyRegistry is null || string.IsNullOrWhiteSpace(mappingRevision))
            throw new LedgerValidationException("Configured loan posting requires a chart resolver, retained ownership and pinned mapping revision.");

        if (period.LedgerBookId != book.LedgerBookId || currency != "USD" || book.BaseCurrency != "USD")
            throw new LedgerValidationException("Configured loan posting supports one USD book without currency conversion.");
        var owner = await _tenancyRegistry.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false)
            ?? throw new LedgerValidationException("Configured loan book has no retained tenant ownership.");
        var callerTenant = _tenantAccessor?.ResolveCallerTenant();
        if (!string.IsNullOrWhiteSpace(callerTenant) && !owner.IsHeldBy(callerTenant))
            throw new LedgerValidationException("Configured loan book is outside the caller's tenant.");

        var resolved = new List<LedgerEntry>(lines.Count);
        foreach (var line in lines)
        {
            if (!_options.LedgerAccountPaths.TryGetValue(line.Account.Name, out var path) || string.IsNullOrWhiteSpace(path))
                throw new LedgerValidationException($"No configured chart mapping exists for loan account role '{line.Account.Name}'.");
            var node = await _accountResolver.ResolveAsync(new ConfiguredLedgerAccountRequestDto(
                owner.TenantId, owner.CompanyId, book.FundProfileId, book.LedgerBookId,
                path, line.Account.AccountType.ToString(), mappingRevision,
                line.Account.Symbol, line.Account.FinancialAccountId), ct).ConfigureAwait(false);
            if (line.Account.Name == "Cash" && !node.AccountName.StartsWith("Cash", StringComparison.OrdinalIgnoreCase))
                throw new LedgerValidationException("Configured loan cash account must retain the supported Cash account classification.");
            resolved.Add(new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp,
                line.Account with { Name = node.AccountName }, line.Debit, line.Credit,
                line.Description, line.Dimensions, line.Currency)
            {
                Memo = line.Memo,
                ChartAccount = new LedgerAccountChartReference(node.NodeId, mappingRevision, node.AccountCode)
            });
        }
        return resolved;
    }

    private async Task<(Guid SecurityId, string Symbol, string Provenance, string Lineage)> ResolveSecurityMasterPostingLineageAsync(
        DirectLendingSecurityMasterReferenceDto? reference,
        CurrencyCode loanCurrency,
        string eventType,
        CancellationToken ct)
    {
        if (reference is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' requires a Security Master reference before posting."));
        }

        if (reference.SecurityId == Guid.Empty)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' requires a resolved Security Master security id before posting."));
        }

        var requestedSymbol = NormalizeSymbol(reference.Symbol);
        if (requestedSymbol is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' requires a Security Master symbol before posting."));
        }

        if (_securityMasterQueryService is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' requires an authoritative Security Master lookup before posting."));
        }

        var security = await _securityMasterQueryService.GetByIdAsync(reference.SecurityId, ct).ConfigureAwait(false);
        if (security is null)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' references Security Master security '{reference.SecurityId}' but no authoritative record exists."));
        }

        if (security.Status != SecurityStatusDto.Active)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' requires an active authoritative Security Master record before posting."));
        }

        if (!SecurityMasterRecordContainsSymbol(security, requestedSymbol))
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.Validation,
                    $"Direct-lending ledger event '{eventType}' Security Master symbol '{requestedSymbol}' does not match the authoritative Security Master record for '{reference.SecurityId}'."));
        }

        if (LoanSecurityDriftReader.ConflictingCurrency(loanCurrency, security.Currency) is { } securityCurrency)
        {
            throw new DirectLendingCommandException(
                new DirectLendingCommandError(
                    DirectLendingErrorCode.SecurityCurrencyMismatch,
                    $"Direct-lending ledger event '{eventType}' was not posted: the loan is in {loanCurrency} but its linked security '{security.DisplayName}' ({reference.SecurityId}) is in {securityCurrency}. Correct the loan's security link or the record that is wrong."));
        }

        var securityId = security.SecurityId.ToString("N");
        var provenance = $"security-master:{securityId};server-resolved:true;status:{security.Status};version:{security.Version}";
        var lineage = string.Join(
            ':',
            requestedSymbol,
            securityId,
            $"ledger-map:direct-lending:{requestedSymbol}:{securityId}",
            $"sm-approval:security-master-active:{securityId}",
            $"security-status:{security.Status}",
            provenance);
        return (security.SecurityId, requestedSymbol, provenance, lineage);
    }

    private static bool SecurityMasterRecordContainsSymbol(SecurityDetailDto security, string symbol)
    {
        if (TokenMatches(security.DisplayName, symbol))
        {
            return true;
        }

        foreach (var identifier in security.Identifiers)
        {
            if (TokenMatches(identifier.Value, symbol) || TokenMatches(identifier.NormalizedValue, symbol))
            {
                return true;
            }
        }

        foreach (var alias in security.Aliases)
        {
            if (alias.IsEnabled && TokenMatches(alias.AliasValue, symbol))
            {
                return true;
            }
        }

        return false;
    }

    private static Guid StableId(string seed) =>
        new(Meridian.Contracts.Integrity.Sha256Digest.ComputeBytesUtf8($"direct-lending-ledger-journal|{seed}").AsSpan(0, 16));

    private static bool TokenMatches(string? value, string symbol) =>
        string.Equals(NormalizeSymbol(value), symbol, StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectLendingInstrumentAccount(string account) =>
        !string.Equals(account, "Cash", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeSymbol(string? symbol) =>
        string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim().ToUpperInvariant();

}
