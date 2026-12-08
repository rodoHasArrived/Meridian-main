using System.Data;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Npgsql;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore :
    ITransactionalLedgerJournalStore,
    IAtomicTaxLotJournalStore,
    ILedgerBookControlStore,
    ILedgerEntityControlJournalValidation,
    Meridian.Contracts.Accounting.Lots.IOpenLotBackfillStore,
    ILedgerPostingIdentityCollisionLookup,
    IIntercompanyAgreementJournalValidation,
    IAutomatedPostingGrantStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly LedgerJournalStoreOptions _options;

    // SEC-005 slice 4c-ii: ambient caller-tenant resolver. Optional so existing construction sites
    // (tests, in-memory wiring) keep compiling and stay fail-open; the workstation host injects an
    // IHttpContextAccessor-backed implementation. When it resolves null (no tenant in scope — a
    // background/worker caller, or the single-company runtime) reads are not tenant-scoped.
    private readonly IFundScopeTenantAccessor? _tenantAccessor;

    // W9-GOV-008 criterion 2: how strictly to enforce that scope. Defaults to the deployment-boundary
    // posture so existing construction sites keep their behaviour; the host injects the configured one.
    private readonly TenantScopeEnforcementOptions _tenantScope;
    // Deferred because the asset projection store itself consumes the ledger journal interface.
    private readonly Func<Meridian.Storage.SecurityMaster.ISecurityMasterStore?>? _backfillSecurityMaster;
    private readonly Func<Meridian.Storage.AssetOperations.IInstrumentPositionProjectionStore?>? _backfillPositions;
    private readonly Func<IConsolidationPostingAuthority?>? _consolidationAuthority;
    private readonly Func<Meridian.Contracts.Accounting.Lots.IBondIncomeService?>? _bondIncomeAuthority;
    private readonly Func<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService?>? _couponRecognitionAuthority;
    private readonly Func<IEnumerable<ILedgerPostingAuthority>>? _postingAuthorities;
    private readonly Func<IEnumerable<ILedgerBookControlPreflight>>? _controlPreflights;
    private readonly Func<IIntercompanyAgreementPostingAuthority?>? _intercompanyAgreementAuthority;

    public PostgresLedgerJournalStore(
        LedgerJournalStoreOptions options,
        IFundScopeTenantAccessor? tenantAccessor = null,
        TenantScopeEnforcementOptions? tenantScope = null,
        Func<Meridian.Storage.SecurityMaster.ISecurityMasterStore?>? backfillSecurityMaster = null,
        Func<Meridian.Storage.AssetOperations.IInstrumentPositionProjectionStore?>? backfillPositions = null,
        Func<IConsolidationPostingAuthority?>? consolidationAuthority = null,
        Func<IEnumerable<ILedgerPostingAuthority>>? postingAuthorities = null,
        Func<IEnumerable<ILedgerBookControlPreflight>>? controlPreflights = null,
        Func<IIntercompanyAgreementPostingAuthority?>? intercompanyAgreementAuthority = null,
        Func<Meridian.Contracts.Accounting.Lots.IBondIncomeService?>? bondIncomeAuthority = null,
        Func<Meridian.Contracts.Accounting.Lots.IBondCouponRecognitionService?>? couponRecognitionAuthority = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _tenantAccessor = tenantAccessor;
        _tenantScope = tenantScope ?? TenantScopeEnforcementOptions.DeploymentBoundary;
        _backfillSecurityMaster = backfillSecurityMaster;
        _backfillPositions = backfillPositions;
        _consolidationAuthority = consolidationAuthority;
        _bondIncomeAuthority = bondIncomeAuthority;
        _couponRecognitionAuthority = couponRecognitionAuthority;
        _postingAuthorities = postingAuthorities;
        _controlPreflights = controlPreflights;
        _intercompanyAgreementAuthority = intercompanyAgreementAuthority;
    }

    public async Task AppendAsync(LedgerJournalEntryWrite entry, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.Entry);
        RejectJournalOnlySuccessorPosting(entry);
        entry = AccountingPostingCommandValidator.NormalizeAndValidate(
            entry,
            _options.RequireGovernedPostingCommand,
            _options.RequireExpectedVersion);

        if (entry.AggregateId == Guid.Empty)
        {
            throw new ArgumentException("Aggregate id is required.", nameof(entry));
        }

        if (entry.PeriodId == Guid.Empty)
        {
            throw new ArgumentException("Period id is required.", nameof(entry));
        }

        if (!entry.Entry.IsBalanced)
        {
            throw new LedgerValidationException($"Journal entry '{entry.Entry.JournalEntryId}' is not balanced.");
        }

        LedgerDurableBalanceRule.Ensure(entry.Entry);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        await AcquireAppendEntitlementBookAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        if (await TryRecoverAgreementPostingAsync(connection, transaction, entry, ct).ConfigureAwait(false)
            || await TryResolveCommittedReplayAsync(connection, transaction, entry, ct).ConfigureAwait(false))
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }
        await using var postingAuthority = await AcquirePostingAuthorityAsync(connection, transaction, [entry], ct).ConfigureAwait(false);
        await using var authority = await AcquireConsolidationAuthorityAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await AppendCoreAsync(connection, transaction, entry, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public Task AppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.Entry);
        RejectJournalOnlySuccessorPosting(entry);
        return AppendJournalWithinTransactionAsync(connection, transaction, entry, ct);
    }

    private static void RejectJournalOnlySuccessorPosting(LedgerJournalEntryWrite entry)
    {
        if (entry.PostingCommand?.LotAmortization?.BondIncome is not null)
            throw new LedgerValidationException("Bond income carrying-value journals require the atomic journal/lot posting boundary.");
        if (entry.PostingCommand is
            {
                ActionOrigin: Meridian.Contracts.Workstation.OperationsActionOriginDto.AuthorizedSystem,
                SourceEventType: "execution.trade-fill"
            })
            throw new LedgerValidationException("Automatic fills require the atomic journal/lot posting boundary.");
        if (entry.PostingCommand?.LotCapitalReturn is not null
            || entry.Entry.Metadata.Tags?.ContainsKey(Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturn.JournalFingerprintTag) == true)
            throw new LedgerValidationException("Capital-return journals require the atomic journal/lot posting boundary.");
        if (entry.PostingCommand?.LotFactorPaydown is not null
            || entry.Entry.Metadata.Tags?.ContainsKey(Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydown.JournalFingerprintTag) == true)
            throw new LedgerValidationException("Factor-paydown journals require the atomic journal/lot posting boundary.");
        if (entry.PostingCommand?.LotCorporateAction is not null
            || entry.Entry.Metadata.Tags?.ContainsKey(Meridian.Contracts.Accounting.Lots.OpenLotSuccessors.JournalFingerprintTag) == true)
            throw new LedgerValidationException("Successor journals require the atomic predecessor/successor posting boundary.");
    }

    private async Task AppendJournalWithinTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct,
        bool verifiedAmortizationReversal = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.Entry);
        entry = AccountingPostingCommandValidator.NormalizeAndValidate(entry,
            _options.RequireGovernedPostingCommand, _options.RequireExpectedVersion);
        if (IntercompanyAgreementPostingGuard.HasReferences(entry.Entry) || entry.Entry.Metadata.Tags?.Keys.Any(key =>
                key.EndsWith(".intercompanyAgreementId", StringComparison.OrdinalIgnoreCase) ||
                key.EndsWith(".intercompanyAgreementVersion", StringComparison.OrdinalIgnoreCase)) == true)
        {
            entry = AccountingPostingCommandValidator.NormalizeAndValidate(entry,
                _options.RequireGovernedPostingCommand, _options.RequireExpectedVersion);
            if (IntercompanyAgreementPostingGuard.HasReferences(entry.Entry))
                throw new LedgerValidationException(
                    "Intercompany agreement references require the standalone append transaction so authoritative agreement leases remain held through commit.");
        }
        if (ConsolidationPostingEvidenceGuard.Validate(entry) is not null)
            throw new LedgerValidationException(
                "Consolidation requires the standalone append transaction so authoritative ownership and policy remain locked through commit.");
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (await TryResolveCommittedReplayAsync(connection, transaction, entry, ct).ConfigureAwait(false))
            return;
        await AppendCoreAsync(connection, transaction, entry, ct, verifiedAmortizationReversal).ConfigureAwait(false);
    }

    private async Task AppendCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct,
        bool verifiedAmortizationReversal = false,
        bool verifiedCashDividendAttestation = false)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(entry.Entry);
        entry = AccountingPostingCommandValidator.NormalizeAndValidate(
            entry,
            _options.RequireGovernedPostingCommand || verifiedCashDividendAttestation,
            _options.RequireExpectedVersion || verifiedCashDividendAttestation,
            allowPreparerAttestation: verifiedCashDividendAttestation);

        if (entry.AggregateId == Guid.Empty)
        {
            throw new ArgumentException("Aggregate id is required.", nameof(entry));
        }

        if (entry.PeriodId == Guid.Empty)
        {
            throw new ArgumentException("Period id is required.", nameof(entry));
        }

        if (!entry.Entry.IsBalanced)
        {
            throw new LedgerValidationException($"Journal entry '{entry.Entry.JournalEntryId}' is not balanced.");
        }

        LedgerDurableBalanceRule.Ensure(entry.Entry);
        LedgerChartEnforcement.Apply(_options.ChartEnforcement, entry.Entry);

        var entitlementBookId = await AcquireAppendEntitlementBookAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        if (await TryResolveCommittedReplayAsync(connection, transaction, entry, ct).ConfigureAwait(false))
            return;
        await EnsureTenantRowAsync(connection, transaction, "accounting_periods", "period_id", entry.PeriodId, false, ct).ConfigureAwait(false);
        var period = await LoadPeriodAsync(
                connection,
                transaction,
                entry.PeriodId,
                // Retained period membership must also exclude reassignment when compatibility
                // callers disable the additional period-locking option.
                forUpdate: true,
                callerTenantId: _tenantScope.IsFailClosed ? ResolveCallerTenant() : null,
                ct: ct)
            .ConfigureAwait(false);
        if (period is null)
        {
            throw new LedgerValidationException($"Ledger period '{entry.PeriodId}' was not found.");
        }
        if (period.LedgerBookId != entitlementBookId)
            throw new LedgerValidationException("The accounting period's ledger book changed while acquiring entitlement authority; reload the posting scope.");

        if (entry.PostingCommand?.ExpectedVersion is { } expectedVersion && expectedVersion != period.Version)
        {
            throw new LedgerValidationException(
                $"Accounting period version {period.Version} does not match expected version {expectedVersion}.");
        }

        var verifiedPriorPeriodAdjustment = await VerifyPriorPeriodAdjustmentAsync(
            connection, transaction, entry, period, ct).ConfigureAwait(false);
        await ValidatePortfolioOpeningCorrectionAsync(connection, transaction, entry, period, ct).ConfigureAwait(false);
        if (verifiedPriorPeriodAdjustment)
            LedgerPeriodPostingGuard.ValidateRetainedPriorPeriodAdjustment(entry, period);
        else if (verifiedAmortizationReversal)
            LedgerPeriodPostingGuard.ValidateRetainedAmortizationReversal(entry, period);
        else
            LedgerPeriodPostingGuard.Validate(entry, period);
        await ValidateJournalBasisAsync(connection, transaction, entry, period, ct).ConfigureAwait(false);
        await ValidateAutomatedPostingGrantAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await ValidateThreeWayFeeCorrectionOwnerAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        entry = RetainPostingAuthorityDecision(transaction, entry, period);
        await ValidateAndRecordCouponRecognitionAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        var auditHead = await LockAndVerifyLedgerAuditAsync(connection, transaction, ct).ConfigureAwait(false);
        await ValidatePostingDateNotHardClosedElsewhereAsync(connection, transaction, entry, period, ct).ConfigureAwait(false);
        await ValidateOpeningCutoverAsync(connection, transaction, entry, period, ct).ConfigureAwait(false);
        await ValidateAgreementReversalNotAlreadyPostedAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await ValidateCurrentConsolidationSourcesAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await ValidateAndRecordCapitalPostingAsync(connection, transaction, entry, period, ct).ConfigureAwait(false);
        try
        {
            await InsertJournalEntryAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName == "ux_journal_entries_fee_economic_identity")
        {
            throw new LedgerValidationException("This broker fee already has a posted economic effect in the selected account/book; review the competing handoff or correction.");
        }
        await InsertJournalLegsAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await AppendIntercompanyProposalsAsync(connection, transaction, entry, ct).ConfigureAwait(false);
        await AppendLedgerAuditAsync(connection, transaction, auditHead, "journal", entry.Entry.JournalEntryId, 1,
            entry.PostingCommand?.Intent == AccountingPostingIntentDto.Reversal ? "JournalReversed" : "JournalPosted",
            entry.PostingCommand?.Actor, closeEvent: null, ct).ConfigureAwait(false);
    }

    private async Task<Guid?> AcquireAppendEntitlementBookAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, LedgerJournalEntryWrite entry, CancellationToken ct)
    {
        // The generalized authority reader preserves history -> actual-book entitlement ->
        // period lock order, and rejects a conflicting caller book before any book barrier.
        var mappings = await AcquireCashDividendEntitlementsForWritesAsync(connection, transaction, [entry], ct).ConfigureAwait(false);
        return mappings[entry.PeriodId];
    }

    public async Task<IReadOnlyList<LedgerJournalEntryRecord>> QueryAsync(
        LedgerJournalEntryQuery query,
        CancellationToken ct = default)
    {
        var lineDimensionsJson = ValidateJournalQuery(query);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await QueryAsync(connection, null, query, lineDimensionsJson, ct).ConfigureAwait(false);
    }

    private static string? ValidateJournalQuery(LedgerJournalEntryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var lineDimensionsJson = BuildLineDimensionContainmentJson(query.LineDimensions);
        if (!query.LedgerBookId.HasValue
            && !query.PeriodId.HasValue
            && !query.AggregateId.HasValue
            && !query.JournalEntryId.HasValue
            && !query.SourceEventId.HasValue
            && !query.SourceJournalEntryId.HasValue
            && !query.FillId.HasValue
            && string.IsNullOrWhiteSpace(query.OrderId)
            && string.IsNullOrWhiteSpace(query.AccountName)
            && !query.OccurredFrom.HasValue
            && !query.OccurredTo.HasValue
            && !query.EffectiveFrom.HasValue
            && !query.EffectiveTo.HasValue
            && lineDimensionsJson is null)
        {
            throw new ArgumentException("At least one journal query filter is required.", nameof(query));
        }

        return lineDimensionsJson;
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> QueryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        LedgerJournalEntryQuery query,
        string? lineDimensionsJson,
        CancellationToken ct)
    {
        await using var command = CreateJournalEntryReadCommand(connection);
        command.Transaction = transaction;
        command.CommandText += BuildJournalEntryQueryFilterSql(
            Qualified("journal_entries"),
            Qualified("journal_legs"),
            Qualified("accounting_periods"),
            query);

        if (query.JournalEntryId.HasValue)
        {
            command.Parameters.AddWithValue("journal_entry_id", query.JournalEntryId.Value);
        }

        if (!string.IsNullOrEmpty(query.JournalEntryIdPrefix))
        {
            command.Parameters.AddWithValue("journal_entry_id_prefix", query.JournalEntryIdPrefix.ToLowerInvariant());
        }

        if (query.SourceEventId.HasValue)
        {
            command.Parameters.AddWithValue("source_event_id", query.SourceEventId.Value);
        }

        if (query.SourceJournalEntryId.HasValue)
        {
            command.Parameters.AddWithValue("source_journal_entry_id", query.SourceJournalEntryId.Value);
        }

        if (query.EffectiveFrom.HasValue)
        {
            command.Parameters.AddWithValue(
                "effective_from",
                query.EffectiveFrom.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (query.EffectiveTo.HasValue)
        {
            command.Parameters.AddWithValue(
                "effective_to",
                query.EffectiveTo.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        // SEC-005 slice 4c-ii: scope the entry filter to the caller's tenant via the period's stamped
        // tenant_id (p_filter aliases accounting_periods inside the filter subquery). Fail-open when the
        // caller is tenantless or the period is unbound.
        ApplyTenantReadFilter(command, "p_filter.tenant_id", ResolveCallerTenant());

        if (query.LedgerBookId.HasValue)
        {
            command.CommandText += " and p_filter.ledger_book_id = @ledger_book_id";
            command.Parameters.AddWithValue("ledger_book_id", query.LedgerBookId.Value);
        }

        if (query.PeriodId.HasValue)
        {
            command.CommandText += " and je_filter.period_id = @period_id";
            command.Parameters.AddWithValue("period_id", query.PeriodId.Value);
        }

        if (query.AggregateId.HasValue)
        {
            command.CommandText += " and je_filter.aggregate_id = @aggregate_id";
            command.Parameters.AddWithValue("aggregate_id", query.AggregateId.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.AccountName))
        {
            command.CommandText += " and jl_filter.account_name = @account_name";
            command.Parameters.AddWithValue("account_name", query.AccountName.Trim());
        }

        if (query.OccurredFrom.HasValue)
        {
            command.CommandText += " and je_filter.occurred_at >= @occurred_from";
            command.Parameters.AddWithValue("occurred_from", query.OccurredFrom.Value.UtcDateTime);
        }

        if (query.OccurredTo.HasValue)
        {
            command.CommandText += " and je_filter.occurred_at <= @occurred_to";
            command.Parameters.AddWithValue("occurred_to", query.OccurredTo.Value.UtcDateTime);
        }

        if (lineDimensionsJson is not null)
        {
            command.CommandText += " and jl_filter.dimensions @> cast(@line_dimensions as jsonb)";
            command.Parameters.AddWithValue("line_dimensions", lineDimensionsJson);
        }

        var (executionSql, executionParameters) = BuildExecutionLineageFilter(query);
        command.CommandText += executionSql;
        foreach (var (name, value) in executionParameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.CommandText += ") order by je.occurred_at, je.global_sequence, jl.line_no;";
        return await ReadJournalEntriesAsync(command, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByPeriodAsync(Guid periodId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = CreateJournalEntryReadCommand(connection);
        command.CommandText += " where je.period_id = @period_id";
        command.Parameters.AddWithValue("period_id", periodId);
        // SEC-005 slice 4c-ii: scope by the tenant stamped on the entry's period (the main read has no
        // period join). Fail-open for a tenantless caller or an unbound period.
        ApplyTenantPeriodReadFilter(command, "je.period_id", ResolveCallerTenant());
        command.CommandText += " order by je.occurred_at, je.global_sequence, jl.line_no;";

        return await ReadJournalEntriesAsync(command, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByAggregateAsync(Guid aggregateId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = CreateJournalEntryReadCommand(connection);
        command.CommandText += " where je.aggregate_id = @aggregate_id";
        command.Parameters.AddWithValue("aggregate_id", aggregateId);
        // SEC-005 slice 4c-ii: scope by the tenant stamped on the entry's period; fail-open otherwise.
        ApplyTenantPeriodReadFilter(command, "je.period_id", ResolveCallerTenant());
        command.CommandText += " order by je.occurred_at, je.global_sequence, jl.line_no;";

        return await ReadJournalEntriesAsync(command, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LedgerJournalEntryRecord>> FindPostingIdentityCollisionsAsync(
        LedgerPostingIdentity identity,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.JournalEntryId == Guid.Empty)
            throw new ArgumentException("Journal entry id is required.", nameof(identity));
        if (identity.AggregateId == Guid.Empty)
            throw new ArgumentException("Aggregate id is required.", nameof(identity));

        // Search global write identities so a foreign collision still fails closed; validate
        // every retained period before returning any collision contents to a strict caller.
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await FindPostingIdentityCollisionsAsync(connection, null, identity, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> FindPostingIdentityCollisionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, LedgerPostingIdentity identity, CancellationToken ct)
    {
        await using var command = CreateJournalEntryReadCommand(connection);
        command.Transaction = transaction;
        var predicates = new List<string>
        {
            "je.journal_entry_id = @identity_journal_entry_id"
        };
        command.Parameters.AddWithValue("identity_journal_entry_id", identity.JournalEntryId);

        if (identity.CommandId.HasValue)
        {
            predicates.Add("je.command_id = @identity_command_id");
            command.Parameters.AddWithValue("identity_command_id", identity.CommandId.Value);
        }

        var aggregatePredicates = new List<string>();
        if (identity.SourceEventId.HasValue)
        {
            aggregatePredicates.Add("je.source_event_id = @identity_source_event_id");
            command.Parameters.AddWithValue("identity_source_event_id", identity.SourceEventId.Value);
        }

        if (!string.IsNullOrWhiteSpace(identity.IdempotencyKey))
        {
            aggregatePredicates.Add(
                "lower(btrim(je.metadata ->> 'idempotencyKey')) = lower(@identity_idempotency_key)");
            command.Parameters.AddWithValue("identity_idempotency_key", identity.IdempotencyKey.Trim());
        }

        if (aggregatePredicates.Count > 0)
        {
            predicates.Add(
                $"(je.aggregate_id = @identity_aggregate_id and ({string.Join(" or ", aggregatePredicates)}))");
            command.Parameters.AddWithValue("identity_aggregate_id", identity.AggregateId);
        }

        command.CommandText += $" where ({string.Join(" or ", predicates)})";
        command.CommandText += " order by je.global_sequence, jl.line_no;";
        var collisions = await ReadJournalEntriesAsync(command, ct).ConfigureAwait(false);
        foreach (var periodId in collisions.Select(entry => entry.PeriodId).Distinct())
            await EnsureTenantRowAsync(connection, transaction, "accounting_periods", "period_id", periodId, false, ct).ConfigureAwait(false);
        return collisions;
    }

    public async Task<LedgerAccountingPeriod?> GetPeriodAsync(Guid periodId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        return await LoadPeriodAsync(connection, transaction: null, periodId, forUpdate: false, ResolveCallerTenant(), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LedgerAccountingPeriod>> ListPeriodsAsync(
        Guid? ledgerBookId = null,
        string? status = null,
        string? fundProfileId = null,
        Guid? fundStructureNodeId = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select p.period_id,
                   p.ledger_book_id,
                   p.fiscal_year,
                   p.period_no,
                   p.label,
                   p.start_date,
                   p.end_date,
                   p.status,
                   p.opened_at,
                   p.closed_at,
                   p.optimistic_version
            from {Qualified("accounting_periods")} p
            left join {Qualified("ledger_books")} b on b.ledger_book_id = p.ledger_book_id
            where 1 = 1
            """;

        if (ledgerBookId.HasValue)
        {
            command.CommandText += " and p.ledger_book_id = @ledger_book_id";
            command.Parameters.AddWithValue("ledger_book_id", ledgerBookId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            command.CommandText += " and p.status = @status";
            command.Parameters.AddWithValue("status", status.Trim());
        }

        if (!string.IsNullOrWhiteSpace(fundProfileId))
        {
            command.CommandText += " and b.fund_profile_id = @fund_profile_id";
            command.Parameters.AddWithValue("fund_profile_id", fundProfileId.Trim());
        }

        if (fundStructureNodeId.HasValue)
        {
            command.CommandText += " and b.fund_structure_node_id = @fund_structure_node_id";
            command.Parameters.AddWithValue("fund_structure_node_id", fundStructureNodeId.Value);
        }

        // SEC-005 slice 4c-ii: scope by the period's stamped tenant_id (closes the ledgerBookId /
        // fundStructureNodeId alternate-identifier residual when fundProfileId is omitted). Filter
        // p.tenant_id directly so a legacy book-less period is still scoped by its own stamp.
        ApplyTenantReadFilter(command, "p.tenant_id", ResolveCallerTenant());

        command.CommandText += " order by p.start_date, p.period_no;";

        var periods = new List<LedgerAccountingPeriod>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            periods.Add(ReadPeriod(reader));
        }

        return periods;
    }

    public async Task<LedgerAccountingPeriod> SavePeriodAsync(
        LedgerAccountingPeriod period,
        long expectedVersion,
        PeriodCloseEventRecord? closeEvent = null,
        CancellationToken ct = default)
        => await SavePeriodCoreAsync(
                period,
                expectedVersion,
                closeEvent,
                requireClosedTemporaryAccounts: false,
                ct)
            .ConfigureAwait(false);

    public async Task<LedgerAccountingPeriod> SaveHardClosedPeriodAsync(
        LedgerAccountingPeriod period,
        long expectedVersion,
        PeriodCloseEventRecord closeEvent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(closeEvent);
        if (!string.Equals(period.Status, "HardClosed", StringComparison.Ordinal))
        {
            throw new ArgumentException("Atomic hard-close persistence requires a HardClosed target period.", nameof(period));
        }

        if (!_options.EnablePeriodLocking)
        {
            throw new LedgerValidationException(
                "Atomic hard-close persistence requires ledger period row locking to be enabled.");
        }

        return await SavePeriodCoreAsync(
                period,
                expectedVersion,
                closeEvent,
                requireClosedTemporaryAccounts: true,
                ct)
            .ConfigureAwait(false);
    }

    private async Task<LedgerAccountingPeriod> SavePeriodCoreAsync(
        LedgerAccountingPeriod period,
        long expectedVersion,
        PeriodCloseEventRecord? closeEvent,
        bool requireClosedTemporaryAccounts,
        CancellationToken ct)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(period);

        if (period.PeriodId == Guid.Empty)
        {
            throw new ArgumentException("Period id is required.", nameof(period));
        }

        if (expectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion), expectedVersion, "Expected version cannot be negative.");
        }

        if (closeEvent is not null && closeEvent.PeriodId != period.PeriodId)
        {
            throw new ArgumentException("Close event period id must match the accounting period id.", nameof(closeEvent));
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        // Hard-close relies on the shared period-row lock for exclusion. ReadCommitted gives the
        // balance recheck a fresh snapshot after any earlier append that held the row lock commits;
        // using one transaction-wide snapshot here could otherwise hide that just-completed append.
        var finalizing = string.Equals(period.Status, "HardClosed", StringComparison.Ordinal);
        var isolationLevel = finalizing
            ? IsolationLevel.ReadCommitted
            : IsolationLevel.Serializable;
        await using var transaction = await connection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false);

        await EnsureBookWriteAuthorityAsync(connection, transaction, period.LedgerBookId, ct).ConfigureAwait(false);
        if (finalizing && period.LedgerBookId is { } bookId)
        {
            // The book lock also serializes required-policy changes when no policy row exists yet.
            await using var lockBook = new NpgsqlCommand(
                $"select 1 from {Qualified("ledger_books")} where ledger_book_id = @book for share", connection, transaction);
            lockBook.Parameters.AddWithValue("book", bookId);
            await lockBook.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        await EnsureTenantRowAsync(connection, transaction, "accounting_periods", "period_id", period.PeriodId, true, ct).ConfigureAwait(false);
        var current = await LoadPeriodAsync(
                connection,
                transaction,
                period.PeriodId,
                forUpdate: true,
                callerTenantId: _tenantScope.IsFailClosed ? ResolveCallerTenant() : null,
                ct: ct)
            .ConfigureAwait(false);

        if (requireClosedTemporaryAccounts)
        {
            if (current is not null)
                await LockCloseSnapshotHistoryAsync(connection, transaction, current, ct).ConfigureAwait(false);
        }

        var auditHead = await LockAndVerifyLedgerAuditAsync(connection, transaction, ct).ConfigureAwait(false);
        if (requireClosedTemporaryAccounts)
        {
            if (current is { Status: "HardClosed" } && current.Version == expectedVersion + 1 && closeEvent is not null)
            {
                var retained = await LoadCloseSnapshotAsync(connection, transaction, period.PeriodId, current.Version, ct).ConfigureAwait(false);
                if (retained is not null)
                {
                    var payload = retained.VerifyIntegrity();
                    var replayEvent = closeEvent with { RecordedAt = LedgerPeriodCloseSnapshot.DatabaseTimestamp(closeEvent.RecordedAt) };
                    if (payload.CloseEvent == replayEvent && payload.Period == (period with
                    {
                        Version = current.Version,
                        OpenedAt = LedgerPeriodCloseSnapshot.DatabaseTimestamp(period.OpenedAt),
                        ClosedAt = period.ClosedAt is { } closed ? LedgerPeriodCloseSnapshot.DatabaseTimestamp(closed) : null
                    }))
                        return current;
                }
            }
        }

        LedgerAccountingPeriod saved;
        if (current is null)
        {
            if (requireClosedTemporaryAccounts)
            {
                throw new LedgerBookNotFoundException(
                    $"Ledger period '{period.PeriodId}' was not found for atomic hard-close.");
            }

            if (expectedVersion != 0)
            {
                throw PeriodVersionConflict(period.PeriodId, expectedVersion, actualVersion: 0);
            }

            saved = period with { Version = 1 };
            await InsertPeriodAsync(connection, transaction, saved, ct).ConfigureAwait(false);
        }
        else
        {
            if (current.Version != expectedVersion)
            {
                throw PeriodVersionConflict(period.PeriodId, expectedVersion, current.Version);
            }

            await RejectPopulatedPeriodBookMoveAsync(connection, transaction, current, period, ct)
                .ConfigureAwait(false);

            // A permitted period move has an empty journal population under the period lock.
            if (finalizing && current.LedgerBookId is { } confirmationBook
                && confirmationBook == period.LedgerBookId)
            {
                await RequireExternalGlConfirmationAsync(connection, transaction, confirmationBook, current.PeriodId, ct)
                    .ConfigureAwait(false);
            }

            if (requireClosedTemporaryAccounts)
            {
                await EnsureTemporaryAccountsClosedAsync(
                        connection,
                        transaction,
                        current,
                        ct)
                    .ConfigureAwait(false);
            }

            saved = period with { Version = expectedVersion + 1 };
            var affected = await UpdatePeriodAsync(connection, transaction, saved, expectedVersion, ct).ConfigureAwait(false);
            if (affected != 1)
            {
                var actual = await LoadPeriodAsync(connection, transaction, period.PeriodId, forUpdate: false,
                    callerTenantId: _tenantScope.IsFailClosed ? ResolveCallerTenant() : null, ct: ct).ConfigureAwait(false);
                throw PeriodVersionConflict(period.PeriodId, expectedVersion, actual?.Version ?? 0);
            }
        }

        LedgerBalanceCheckpointContent? checkpoint = null;
        string? checkpointHash = null;
        if (requireClosedTemporaryAccounts && closeEvent is not null
            && saved.LedgerBookId is { } checkpointBookId && checkpointBookId != Guid.Empty)
        {
            checkpoint = await CaptureBalanceCheckpointAsync(connection, transaction, saved, closeEvent, ct)
                .ConfigureAwait(false);
            checkpointHash = BalanceCheckpointHash(checkpoint);
        }
        if (closeEvent is not null)
        {
            await InsertCloseEventAsync(connection, transaction, closeEvent, saved.Version, ct,
                checkpoint?.CheckpointId, checkpointHash).ConfigureAwait(false);
        }
        if (checkpoint is not null)
            await InsertBalanceCheckpointAsync(connection, transaction, checkpoint, checkpointHash!, ct)
                .ConfigureAwait(false);

        if (requireClosedTemporaryAccounts && closeEvent is not null)
            await SaveCloseSnapshotAsync(connection, transaction, saved, closeEvent, ct).ConfigureAwait(false);

        await AppendLedgerAuditAsync(connection, transaction, auditHead, "period", saved.PeriodId, saved.Version,
            current is null ? "PeriodCreated" : saved.Status == "Open" && current.Status != "Open" ? "PeriodReopened"
                : saved.Status != current.Status ? "PeriodClosed" : "PeriodUpdated",
            closeEvent?.ClosedBy ?? period.MutationActor, closeEvent, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<LedgerBookRecord?> GetLedgerBookAsync(Guid ledgerBookId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select ledger_book_id,
                   fund_profile_id,
                   fund_structure_node_id,
                   fund_structure_node_kind,
                   display_name,
                   base_currency,
                   accounting_basis,
                   accounting_policy_id,
                   accounting_policy_version,
                   description,
                   created_at,
                   updated_at
            from {Qualified("ledger_books")}
            where ledger_book_id = @ledger_book_id
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        // SEC-005 slice 4c-ii: scope by the book's stamped tenant_id (closes the ledgerBookId
        // alternate-identifier residual). Fail-open for a tenantless caller or an unbound book.
        ApplyTenantReadFilter(command, "tenant_id", ResolveCallerTenant());

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadLedgerBook(reader)
            : null;
    }

    public async Task<IReadOnlyList<LedgerBookRecord>> ListLedgerBooksAsync(
        string? fundProfileId = null,
        Guid? fundStructureNodeId = null,
        FundStructureNodeKindDto? fundStructureNodeKind = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select ledger_book_id,
                   fund_profile_id,
                   fund_structure_node_id,
                   fund_structure_node_kind,
                   display_name,
                   base_currency,
                   accounting_basis,
                   accounting_policy_id,
                   accounting_policy_version,
                   description,
                   created_at,
                   updated_at
            from {Qualified("ledger_books")}
            where 1 = 1
            """;

        if (!string.IsNullOrWhiteSpace(fundProfileId))
        {
            command.CommandText += " and fund_profile_id = @fund_profile_id";
            command.Parameters.AddWithValue("fund_profile_id", fundProfileId.Trim());
        }

        if (fundStructureNodeId.HasValue)
        {
            command.CommandText += " and fund_structure_node_id = @fund_structure_node_id";
            command.Parameters.AddWithValue("fund_structure_node_id", fundStructureNodeId.Value);
        }

        if (fundStructureNodeKind.HasValue)
        {
            command.CommandText += " and fund_structure_node_kind = @fund_structure_node_kind";
            command.Parameters.AddWithValue("fund_structure_node_kind", fundStructureNodeKind.Value.ToString());
        }

        // SEC-005 slice 4c-ii: scope by the book's stamped tenant_id (closes the fundStructureNodeId
        // alternate-identifier residual when fundProfileId is omitted). Fail-open otherwise.
        ApplyTenantReadFilter(command, "tenant_id", ResolveCallerTenant());

        command.CommandText += " order by fund_profile_id, display_name, ledger_book_id;";

        var books = new List<LedgerBookRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            books.Add(ReadLedgerBook(reader));
        }

        return books;
    }

    public async Task<LedgerBookRecord> SaveLedgerBookAsync(LedgerBookRecord book, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(book);

        if (book.LedgerBookId == Guid.Empty)
        {
            throw new ArgumentException("Ledger book id is required.", nameof(book));
        }

        LedgerBookIdentityRules.EnsureComplete(book);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await CashDividendEntitlementLock.AcquireAsync(connection, transaction, book.LedgerBookId, false, ct).ConfigureAwait(false);
        await EnsureFundWriteAuthorityAsync(connection, transaction, book.FundProfileId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id", book.LedgerBookId, true, ct).ConfigureAwait(false);

        // A book's basis, currency and reporting scope are frozen once it holds a journal; its policy
        // may be revised, and every identity change is retained (append-only) before it is applied.
        var retainedBook = await LoadLedgerBookForUpdateAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var retainedJournalCount = retainedBook is null
            ? 0L
            : await CountLedgerBookJournalsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var identityChange = LedgerBookIdentityRules.Classify(retainedBook, book, retainedJournalCount);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("ledger_books")} (
                ledger_book_id,
                fund_profile_id,
                fund_structure_node_id,
                fund_structure_node_kind,
                display_name,
                base_currency,
                accounting_basis,
                accounting_policy_id,
                accounting_policy_version,
                description,
                created_at,
                updated_at,
                tenant_id)
            values (
                @ledger_book_id,
                @fund_profile_id,
                @fund_structure_node_id,
                @fund_structure_node_kind,
                @display_name,
                @base_currency,
                @accounting_basis,
                @accounting_policy_id,
                @accounting_policy_version,
                @description,
                @created_at,
                @updated_at,
                -- SEC-005 slice 4c-ii: stamp the owning tenant from the authoritative fund_profile_tenancy
                -- registry (joined on the normalized fund key) so new books carry their partition tenant.
                -- An unbound fund resolves null and stays fail-open until it is claimed. tenant_id is left
                -- out of the on-conflict update below, so an already-stamped book keeps its first owner.
                (select t.tenant_id
                 from {Qualified("fund_profile_tenancy")} t
                 where t.fund_profile_id = lower(trim(@fund_profile_id))))
            on conflict (ledger_book_id) do update
            set fund_profile_id = excluded.fund_profile_id,
                fund_structure_node_id = excluded.fund_structure_node_id,
                fund_structure_node_kind = excluded.fund_structure_node_kind,
                display_name = excluded.display_name,
                base_currency = excluded.base_currency,
                accounting_basis = excluded.accounting_basis,
                accounting_policy_id = excluded.accounting_policy_id,
                accounting_policy_version = excluded.accounting_policy_version,
                description = excluded.description,
                updated_at = excluded.updated_at,
                -- SEC-005 slice 4c-ii: preserve an already-stamped owner (first-owner-wins) but FILL a null
                -- tenant from the re-resolved registry value, so a book first saved while its fund was
                -- unbound is stamped on the next save after the fund is claimed (excluded.tenant_id is the
                -- VALUES subquery above), rather than staying fail-open until a backfill.
                tenant_id = coalesce(ledger_books.tenant_id, excluded.tenant_id)
            where not @require_tenant or lower(trim(ledger_books.tenant_id)) = lower(@mutation_tenant)
            returning ledger_book_id,
                      fund_profile_id,
                      fund_structure_node_id,
                      fund_structure_node_kind,
                      display_name,
                      base_currency,
                      accounting_basis,
                      accounting_policy_id,
                      accounting_policy_version,
                      description,
                      created_at,
                      updated_at;
            """;
        command.Parameters.AddWithValue("ledger_book_id", book.LedgerBookId);
        command.Parameters.AddWithValue("fund_profile_id", book.FundProfileId);
        command.Parameters.AddWithValue("fund_structure_node_id", book.FundStructureNodeId);
        command.Parameters.AddWithValue("fund_structure_node_kind", book.FundStructureNodeKind.ToString());
        command.Parameters.AddWithValue("display_name", book.DisplayName);
        command.Parameters.AddWithValue("base_currency", book.BaseCurrency);
        command.Parameters.AddWithValue("accounting_basis", book.AccountingBasis.ToString());
        command.Parameters.AddWithValue("accounting_policy_id", book.AccountingPolicyId);
        command.Parameters.AddWithValue("accounting_policy_version", book.AccountingPolicyVersion);
        command.Parameters.AddWithValue("description", (object?)book.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("created_at", book.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("updated_at", book.UpdatedAt.UtcDateTime);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (_tenantScope.IsFailClosed)
                throw new UnauthorizedAccessException("The retained ledger book does not belong to this tenant.");
            throw new InvalidOperationException($"Ledger book '{book.LedgerBookId}' was not saved.");
        }

        var saved = ReadLedgerBook(reader);
        await reader.DisposeAsync().ConfigureAwait(false);
        if (identityChange is { } change)
        {
            await AppendLedgerBookIdentityRevisionAsync(connection, transaction, saved, retainedBook, change,
                retainedJournalCount, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<LedgerAccountTaxLotPolicyRecord> SaveTaxLotPolicyAsync(
        LedgerAccountTaxLotPolicyRecord policy,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        ValidateTaxLotPolicy(policy);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await EnsureBookWriteAuthorityAsync(connection, transaction, policy.LedgerBookId, ct).ConfigureAwait(false);
        if (_tenantScope.IsFailClosed)
        {
            await using var retained = connection.CreateCommand();
            retained.Transaction = transaction;
            retained.CommandText = $"select ledger_book_id from {Qualified("tax_lot_policies")} where policy_record_id = @id for update";
            retained.Parameters.AddWithValue("id", policy.PolicyRecordId);
            if (await retained.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid existingBook)
                await EnsureBookWriteAuthorityAsync(connection, transaction, existingBook, ct).ConfigureAwait(false);
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("tax_lot_policies")} (
                policy_record_id,
                ledger_book_id,
                account_name,
                account_type,
                symbol,
                financial_account_id,
                relief_method,
                policy_id,
                effective_date,
                rationale,
                created_at,
                updated_at,
                wash_sale_enabled,
                wash_sale_window_days,
                wash_sale_scope,
                wash_sale_effective_date,
                account_security_id)
            values (
                @policy_record_id,
                @ledger_book_id,
                @account_name,
                @account_type,
                @symbol,
                @financial_account_id,
                @relief_method,
                @policy_id,
                @effective_date,
                @rationale,
                @created_at,
                @updated_at,
                @wash_sale_enabled,
                @wash_sale_window_days,
                @wash_sale_scope,
                @wash_sale_effective_date,
                @account_security_id)
            on conflict (policy_record_id) do update
            set ledger_book_id = excluded.ledger_book_id,
                account_name = excluded.account_name,
                account_type = excluded.account_type,
                symbol = excluded.symbol,
                financial_account_id = excluded.financial_account_id,
                relief_method = excluded.relief_method,
                policy_id = excluded.policy_id,
                effective_date = excluded.effective_date,
                rationale = excluded.rationale,
                updated_at = excluded.updated_at,
                wash_sale_enabled = excluded.wash_sale_enabled,
                wash_sale_window_days = excluded.wash_sale_window_days,
                wash_sale_scope = excluded.wash_sale_scope,
                wash_sale_effective_date = excluded.wash_sale_effective_date,
                account_security_id = excluded.account_security_id
            where not @require_tenant or exists (
                select 1 from {Qualified("ledger_books")} retained_book
                join {Qualified("fund_profile_tenancy")} retained_fund
                  on retained_fund.fund_profile_id = lower(trim(retained_book.fund_profile_id))
                where retained_book.ledger_book_id = tax_lot_policies.ledger_book_id
                  and lower(trim(retained_book.tenant_id)) = lower(@mutation_tenant)
                  and lower(trim(retained_fund.tenant_id)) = lower(@mutation_tenant))
            returning policy_record_id,
                      ledger_book_id,
                      account_name,
                      account_type,
                      symbol,
                      financial_account_id,
                      relief_method,
                      policy_id,
                      effective_date,
                      rationale,
                      created_at,
                      updated_at,
                      wash_sale_enabled,
                      wash_sale_window_days,
                      wash_sale_scope,
                      wash_sale_effective_date,
                      account_security_id;
            """;
        command.Parameters.AddWithValue("policy_record_id", policy.PolicyRecordId);
        command.Parameters.AddWithValue("ledger_book_id", policy.LedgerBookId);
        AddAccountParameters(command, policy.Account);
        command.Parameters.AddWithValue("relief_method", policy.ReliefMethod.ToString());
        command.Parameters.AddWithValue("policy_id", RequireLineageText(policy.PolicyId, nameof(policy.PolicyId)));
        command.Parameters.AddWithValue("effective_date", policy.EffectiveDate);
        command.Parameters.AddWithValue("rationale", (object?)NormalizeOptional(policy.Rationale) ?? DBNull.Value);
        command.Parameters.AddWithValue("created_at", policy.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("updated_at", policy.UpdatedAt.UtcDateTime);
        AddWashSalePolicyParameters(command, policy.EffectiveWashSalePolicy);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (_tenantScope.IsFailClosed)
                throw new UnauthorizedAccessException("The retained tax-lot policy does not belong to this tenant.");
            throw new InvalidOperationException($"Ledger tax-lot policy '{policy.PolicyRecordId}' was not saved.");
        }

        var saved = ReadTaxLotPolicy(reader);
        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<IReadOnlyList<LedgerAccountTaxLotPolicyRecord>> ListTaxLotPoliciesAsync(
        Guid ledgerBookId,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        if (ledgerBookId == Guid.Empty)
        {
            throw new ArgumentException("Ledger book id is required.", nameof(ledgerBookId));
        }

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await EnsureBookWriteAuthorityAsync(connection, null, ledgerBookId, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select policy_record_id,
                   ledger_book_id,
                   account_name,
                   account_type,
                   symbol,
                   financial_account_id,
                   relief_method,
                   policy_id,
                   effective_date,
                   rationale,
                   created_at,
                   updated_at,
                   wash_sale_enabled,
                   wash_sale_window_days,
                   wash_sale_scope,
                   wash_sale_effective_date,
                   account_security_id
            from {Qualified("tax_lot_policies")}
            where ledger_book_id = @ledger_book_id
            order by account_name, effective_date desc, policy_id;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);

        var policies = new List<LedgerAccountTaxLotPolicyRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            policies.Add(ReadTaxLotPolicy(reader));
        }

        return policies;
    }

    private async Task InsertJournalEntryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("journal_entries")} (
                journal_entry_id,
                aggregate_id,
                period_id,
                command_id,
                correlation_id,
                accounting_basis,
                accounting_policy_id,
                accounting_policy_version,
                rule_id,
                rule_version,
                source_event_id,
                source_journal_entry_id,
                posting_kind,
                adjustment_approval_metadata,
                occurred_at,
                description,
                metadata)
            values (
                @journal_entry_id,
                @aggregate_id,
                @period_id,
                @command_id,
                @correlation_id,
                @accounting_basis,
                @accounting_policy_id,
                @accounting_policy_version,
                @rule_id,
                @rule_version,
                @source_event_id,
                @source_journal_entry_id,
                @posting_kind,
                cast(@adjustment_approval_metadata as jsonb),
                @occurred_at,
                @description,
                cast(@metadata as jsonb));
            """;
        command.Parameters.AddWithValue("journal_entry_id", entry.Entry.JournalEntryId);
        command.Parameters.AddWithValue("aggregate_id", entry.AggregateId);
        command.Parameters.AddWithValue("period_id", entry.PeriodId);
        command.Parameters.AddWithValue("command_id", (object?)entry.CommandId ?? DBNull.Value);
        command.Parameters.AddWithValue("correlation_id", (object?)entry.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("accounting_basis", entry.AccountingBasis.ToString());
        command.Parameters.AddWithValue("accounting_policy_id", RequireLineageText(entry.AccountingPolicyId, nameof(entry.AccountingPolicyId)));
        command.Parameters.AddWithValue("accounting_policy_version", RequireLineageText(entry.AccountingPolicyVersion, nameof(entry.AccountingPolicyVersion)));
        command.Parameters.AddWithValue("rule_id", (object?)NormalizeOptional(entry.RuleId) ?? DBNull.Value);
        command.Parameters.AddWithValue("rule_version", (object?)NormalizeOptional(entry.RuleVersion) ?? DBNull.Value);
        command.Parameters.AddWithValue("source_event_id", (object?)entry.SourceEventId ?? DBNull.Value);
        command.Parameters.AddWithValue("source_journal_entry_id", (object?)entry.SourceJournalEntryId ?? DBNull.Value);
        command.Parameters.AddWithValue("posting_kind", entry.PostingKind.ToString());
        command.Parameters.AddWithValue("adjustment_approval_metadata", SerializeAdjustmentApproval(entry.AdjustmentApproval));
        command.Parameters.AddWithValue("occurred_at", entry.Entry.Timestamp.UtcDateTime);
        command.Parameters.AddWithValue("description", entry.Entry.Description);
        command.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(entry.Entry.Metadata.Normalize(), JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task ValidateJournalBasisAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        _ = RequireLineageText(entry.AccountingPolicyId, nameof(entry.AccountingPolicyId));
        _ = RequireLineageText(entry.AccountingPolicyVersion, nameof(entry.AccountingPolicyVersion));

        if (period.LedgerBookId is not { } ledgerBookId)
        {
            if (entry.LedgerBookId.HasValue)
            {
                throw new LedgerValidationException(
                    $"Journal entry '{entry.Entry.JournalEntryId}' targets ledger book '{entry.LedgerBookId.Value}' but period '{entry.PeriodId}' is not scoped to a ledger book.");
            }

            if (entry.AccountingBasis != AccountingBasisKindDto.Primary)
            {
                throw new LedgerValidationException(
                    $"Legacy period '{entry.PeriodId}' accepts only Primary basis postings.");
            }

            return;
        }

        if (entry.LedgerBookId.HasValue && entry.LedgerBookId.Value != ledgerBookId)
        {
            throw new LedgerValidationException(
                $"Journal entry '{entry.Entry.JournalEntryId}' ledger book '{entry.LedgerBookId.Value}' does not match period '{entry.PeriodId}' ledger book '{ledgerBookId}'.");
        }

        var book = await LoadLedgerBookAsync(connection, transaction, ledgerBookId, ct).ConfigureAwait(false)
            ?? throw new LedgerValidationException($"Ledger book '{ledgerBookId}' was not found for period '{entry.PeriodId}'.");

        if (book.AccountingBasis != entry.AccountingBasis)
        {
            throw new LedgerValidationException(
                $"Journal entry '{entry.Entry.JournalEntryId}' basis '{entry.AccountingBasis}' does not match ledger book '{book.DisplayName}' basis '{book.AccountingBasis}'.");
        }

        ValidateAuthoritativeBookContext(entry, book);
    }

    private async Task InsertJournalLegsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct)
    {
        for (var i = 0; i < entry.Entry.Lines.Count; i++)
        {
            var leg = entry.Entry.Lines[i];
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"""
                insert into {Qualified("journal_legs")} (
                    entry_id,
                    journal_entry_id,
                    line_no,
                    aggregate_id,
                    period_id,
                    command_id,
                    correlation_id,
                    accounting_basis,
                    accounting_policy_id,
                    accounting_policy_version,
                    rule_id,
                    rule_version,
                    source_event_id,
                    source_journal_entry_id,
                    posting_kind,
                    adjustment_approval_metadata,
                    occurred_at,
                    account_name,
                    account_type,
                    symbol,
                    financial_account_id,
                    debit,
                    credit,
                    description,
                    dimensions,
                    transaction_currency,
                    functional_currency,
                    transaction_debit,
                    transaction_credit,
                    fx_rate_to_functional,
                    memo,
                    chart_account,
                    account_security_id)
                values (
                    @entry_id,
                    @journal_entry_id,
                    @line_no,
                    @aggregate_id,
                    @period_id,
                    @command_id,
                    @correlation_id,
                    @accounting_basis,
                    @accounting_policy_id,
                    @accounting_policy_version,
                    @rule_id,
                    @rule_version,
                    @source_event_id,
                    @source_journal_entry_id,
                    @posting_kind,
                    cast(@adjustment_approval_metadata as jsonb),
                    @occurred_at,
                    @account_name,
                    @account_type,
                    @symbol,
                    @financial_account_id,
                    @debit,
                    @credit,
                    @description,
                    cast(@dimensions as jsonb),
                    @transaction_currency,
                    @functional_currency,
                    @transaction_debit,
                    @transaction_credit,
                    @fx_rate_to_functional,
                    @memo,
                    cast(@chart_account as jsonb),
                    @account_security_id);
                """;
            command.Parameters.AddWithValue("entry_id", leg.EntryId);
            command.Parameters.AddWithValue("journal_entry_id", leg.JournalEntryId);
            command.Parameters.AddWithValue("line_no", i + 1);
            command.Parameters.AddWithValue("aggregate_id", entry.AggregateId);
            command.Parameters.AddWithValue("period_id", entry.PeriodId);
            command.Parameters.AddWithValue("command_id", (object?)entry.CommandId ?? DBNull.Value);
            command.Parameters.AddWithValue("correlation_id", (object?)entry.CorrelationId ?? DBNull.Value);
            command.Parameters.AddWithValue("accounting_basis", entry.AccountingBasis.ToString());
            command.Parameters.AddWithValue("accounting_policy_id", RequireLineageText(entry.AccountingPolicyId, nameof(entry.AccountingPolicyId)));
            command.Parameters.AddWithValue("accounting_policy_version", RequireLineageText(entry.AccountingPolicyVersion, nameof(entry.AccountingPolicyVersion)));
            command.Parameters.AddWithValue("rule_id", (object?)NormalizeOptional(entry.RuleId) ?? DBNull.Value);
            command.Parameters.AddWithValue("rule_version", (object?)NormalizeOptional(entry.RuleVersion) ?? DBNull.Value);
            command.Parameters.AddWithValue("source_event_id", (object?)entry.SourceEventId ?? DBNull.Value);
            command.Parameters.AddWithValue("source_journal_entry_id", (object?)entry.SourceJournalEntryId ?? DBNull.Value);
            command.Parameters.AddWithValue("posting_kind", entry.PostingKind.ToString());
            command.Parameters.AddWithValue("adjustment_approval_metadata", SerializeAdjustmentApproval(entry.AdjustmentApproval));
            command.Parameters.AddWithValue("occurred_at", leg.Timestamp.UtcDateTime);
            command.Parameters.AddWithValue("account_name", leg.Account.Name);
            command.Parameters.AddWithValue("account_type", leg.Account.AccountType.ToString());
            command.Parameters.AddWithValue("symbol", (object?)leg.Account.Symbol ?? DBNull.Value);
            command.Parameters.AddWithValue("financial_account_id", (object?)leg.Account.FinancialAccountId ?? DBNull.Value);
            AddAccountSecurityIdParameter(command, leg.Account);
            command.Parameters.AddWithValue("debit", leg.Debit);
            command.Parameters.AddWithValue("credit", leg.Credit);
            command.Parameters.AddWithValue("description", leg.Description);
            command.Parameters.AddWithValue("dimensions", SerializeLineDimensions(leg.Dimensions));
            command.Parameters.AddWithValue("transaction_currency", (object?)leg.Currency?.TransactionCurrency ?? DBNull.Value);
            command.Parameters.AddWithValue("functional_currency", (object?)leg.Currency?.FunctionalCurrency ?? DBNull.Value);
            command.Parameters.AddWithValue("transaction_debit", (object?)leg.Currency?.TransactionDebit ?? DBNull.Value);
            command.Parameters.AddWithValue("transaction_credit", (object?)leg.Currency?.TransactionCredit ?? DBNull.Value);
            command.Parameters.AddWithValue("fx_rate_to_functional", (object?)leg.Currency?.FxRateToFunctional ?? DBNull.Value);
            command.Parameters.AddWithValue("memo", (object?)leg.Memo ?? DBNull.Value);
            command.Parameters.AddWithValue("chart_account", leg.ChartAccount is { } chartAccount
                ? JsonSerializer.Serialize(chartAccount, JsonOptions)
                : (object)DBNull.Value);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private NpgsqlCommand CreateJournalEntryReadCommand(NpgsqlConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select je.global_sequence,
                   je.journal_entry_id,
                   je.aggregate_id,
                   je.period_id,
                   je.command_id,
                   je.correlation_id,
                   je.accounting_basis,
                   je.accounting_policy_id,
                   je.accounting_policy_version,
                   je.rule_id,
                   je.rule_version,
                   je.source_event_id,
                   je.source_journal_entry_id,
                   je.posting_kind,
                   je.adjustment_approval_metadata::text,
                   je.occurred_at,
                   je.description,
                   je.metadata::text,
                   je.created_at,
                   jl.entry_id,
                   jl.account_name,
                   jl.account_type,
                   jl.symbol,
                   jl.financial_account_id,
                   jl.debit,
                   jl.credit,
                   jl.description,
                   jl.occurred_at,
                   jl.dimensions::text,
                   jl.transaction_currency,
                   jl.functional_currency,
                   jl.transaction_debit,
                   jl.transaction_credit,
                   jl.fx_rate_to_functional,
                   jl.memo,
                   jl.chart_account::text,
                   jl.account_security_id
            from {Qualified("journal_entries")} je
            join {Qualified("journal_legs")} jl on jl.journal_entry_id = je.journal_entry_id
            """ + "\n";
        return command;
    }

    private static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadJournalEntriesAsync(
        NpgsqlCommand command,
        CancellationToken ct)
    {
        var results = new List<LedgerJournalEntryRecord>();
        JournalEntryBuilder? current = null;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var journalEntryId = reader.GetGuid(1);
            if (current is null || current.JournalEntryId != journalEntryId)
            {
                if (current is not null)
                {
                    results.Add(current.Build());
                }

                current = new JournalEntryBuilder(
                    GlobalSequence: reader.GetInt64(0),
                    JournalEntryId: journalEntryId,
                    AggregateId: reader.GetGuid(2),
                    PeriodId: reader.GetGuid(3),
                    CommandId: reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    CorrelationId: reader.IsDBNull(5) ? null : reader.GetGuid(5),
                    AccountingBasis: Enum.Parse<AccountingBasisKindDto>(reader.GetString(6), ignoreCase: true),
                    AccountingPolicyId: reader.GetString(7),
                    AccountingPolicyVersion: reader.GetString(8),
                    RuleId: reader.IsDBNull(9) ? null : reader.GetString(9),
                    RuleVersion: reader.IsDBNull(10) ? null : reader.GetString(10),
                    SourceEventId: reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    SourceJournalEntryId: reader.IsDBNull(12) ? null : reader.GetGuid(12),
                    PostingKind: Enum.Parse<LedgerPostingKindDto>(reader.GetString(13), ignoreCase: true),
                    AdjustmentApproval: reader.IsDBNull(14) ? null : DeserializeAdjustmentApproval(reader.GetString(14)),
                    Timestamp: ReadUtcDateTimeOffset(reader, 15),
                    Description: reader.GetString(16),
                    Metadata: DeserializeMetadata(reader.GetString(17)),
                    CreatedAt: ReadUtcDateTimeOffset(reader, 18));
            }

            var accountType = Enum.Parse<LedgerAccountType>(reader.GetString(21), ignoreCase: true);
            var account = new LedgerAccount(
                reader.GetString(20),
                accountType,
                reader.IsDBNull(22) ? null : reader.GetString(22),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.IsDBNull(36) ? null : reader.GetGuid(36));
            current.Lines.Add(new LedgerEntry(
                reader.GetGuid(19),
                journalEntryId,
                ReadUtcDateTimeOffset(reader, 27),
                account,
                reader.GetDecimal(24),
                reader.GetDecimal(25),
                reader.GetString(26),
                reader.IsDBNull(28) ? null : DeserializeLineDimensions(reader.GetString(28)),
                ReadLegCurrency(reader, 29, 30, 31, 32, 33))
            {
                Memo = reader.IsDBNull(34) ? null : reader.GetString(34),
                ChartAccount = reader.IsDBNull(35) ? null : DeserializeChartAccount(reader.GetString(35))
            });
        }

        if (current is not null)
        {
            results.Add(current.Build());
        }

        return results;
    }

    private async Task<LedgerAccountingPeriod?> LoadPeriodAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid periodId,
        bool forUpdate,
        string? callerTenantId = null,
        CancellationToken ct = default)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // The tenant filter must precede FOR UPDATE. Strict writes supply their retained caller
        // authority too; a null caller never relaxes the strict predicate for an internal call.
        command.CommandText =
            $"""
            select period_id,
                   ledger_book_id,
                   fiscal_year,
                   period_no,
                   label,
                   start_date,
                   end_date,
                   status,
                   opened_at,
                   closed_at,
                   optimistic_version
            from {Qualified("accounting_periods")}
            where period_id = @period_id
            """;
        command.Parameters.AddWithValue("period_id", periodId);
        ApplyTenantReadFilter(command, "tenant_id", callerTenantId);
        command.CommandText += $" {ForUpdateClause(forUpdate)};";

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadPeriod(reader);
    }

    private async Task InsertPeriodAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("accounting_periods")} (
                period_id,
                ledger_book_id,
                fiscal_year,
                period_no,
                label,
                start_date,
                end_date,
                status,
                opened_at,
                closed_at,
                optimistic_version,
                updated_at,
                tenant_id)
            values (
                @period_id,
                @ledger_book_id,
                @fiscal_year,
                @period_no,
                @label,
                @start_date,
                @end_date,
                @status,
                @opened_at,
                @closed_at,
                @optimistic_version,
                now(),
                -- SEC-005 slice 4c-ii: resolve the period's partition tenant from the AUTHORITATIVE
                -- fund_profile_tenancy registry via its ledger book's fund, not the book's cached tenant_id
                -- column. A book saved before its fund was claimed has a null tenant_id (BindAsync does not
                -- backfill books), so copying b.tenant_id would leave a period created after the claim
                -- fail-open; joining the registry through b.fund_profile_id stamps it correctly. Only a
                -- genuinely unbound fund (no registry row) or absent book yields null and stays fail-open.
                (select t.tenant_id
                 from {Qualified("ledger_books")} b
                 join {Qualified("fund_profile_tenancy")} t
                   on t.fund_profile_id = lower(trim(b.fund_profile_id))
                 where b.ledger_book_id = @ledger_book_id));
            """;
        AddPeriodParameters(command, period);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> UpdatePeriodAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod period,
        long expectedVersion,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            update {Qualified("accounting_periods")}
            set fiscal_year = @fiscal_year,
                ledger_book_id = @ledger_book_id,
                period_no = @period_no,
                label = @label,
                start_date = @start_date,
                end_date = @end_date,
                status = @status,
                opened_at = @opened_at,
                closed_at = @closed_at,
                optimistic_version = @optimistic_version,
                updated_at = now(),
                -- SEC-005 slice 4c-ii: the book can change on this update — re-resolve the period's tenant
                -- from the authoritative registry via the (new) book's fund (not the book's cached tenant_id,
                -- which may be a stale null), and FILL a null while preserving an existing tenant when the
                -- fund is genuinely unbound, so a period moved onto a claimed fund stops being fail-open.
                tenant_id = coalesce(
                    (select t.tenant_id
                     from {Qualified("ledger_books")} b
                     join {Qualified("fund_profile_tenancy")} t
                       on t.fund_profile_id = lower(trim(b.fund_profile_id))
                     where b.ledger_book_id = @ledger_book_id),
                    tenant_id)
            where period_id = @period_id
              and optimistic_version = @expected_version;
            """;
        AddPeriodParameters(command, period);
        command.Parameters.AddWithValue("expected_version", expectedVersion);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task InsertCloseEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PeriodCloseEventRecord closeEvent,
        long periodVersion,
        CancellationToken ct,
        Guid? balanceCheckpointId = null,
        string? balanceCheckpointHash = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("period_close_events")} (
                event_id,
                period_id,
                prior_status,
                new_status,
                closed_by,
                notes,
                recorded_at,
                period_version,
                balance_checkpoint_id,
                balance_checkpoint_hash)
            values (
                @event_id,
                @period_id,
                @prior_status,
                @new_status,
                @closed_by,
                @notes,
                @recorded_at,
                @period_version,
                @checkpoint_id,
                @checkpoint_hash);
            """;
        command.Parameters.AddWithValue("event_id", closeEvent.EventId);
        command.Parameters.AddWithValue("period_id", closeEvent.PeriodId);
        command.Parameters.AddWithValue("prior_status", closeEvent.PriorStatus);
        command.Parameters.AddWithValue("new_status", closeEvent.NewStatus);
        command.Parameters.AddWithValue("closed_by", closeEvent.ClosedBy);
        command.Parameters.AddWithValue("notes", closeEvent.Notes);
        command.Parameters.AddWithValue("recorded_at", closeEvent.RecordedAt.UtcDateTime);
        command.Parameters.AddWithValue("period_version", periodVersion);
        command.Parameters.AddWithValue("checkpoint_id", (object?)balanceCheckpointId ?? DBNull.Value);
        command.Parameters.AddWithValue("checkpoint_hash", (object?)balanceCheckpointHash ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task EnsureTemporaryAccountsClosedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select jl.account_name,
                   case
                       when jl.account_type = 'Revenue' then sum(jl.credit) - sum(jl.debit)
                       else sum(jl.debit) - sum(jl.credit)
                   end as balance
            from {Qualified("journal_entries")} je
            join {Qualified("journal_legs")} jl on jl.journal_entry_id = je.journal_entry_id
            where je.period_id = @period_id
              and jl.account_type in ('Revenue', 'Expense')
            group by jl.account_name,
                     jl.account_type,
                     coalesce(jl.account_security_id::text, jl.symbol),
                     jl.financial_account_id,
                     jl.dimensions
            having sum(jl.debit) <> sum(jl.credit)
            order by jl.account_name,
                     jl.financial_account_id,
                     jl.dimensions::text;
            """;
        command.Parameters.AddWithValue("period_id", period.PeriodId);

        var residuals = new List<(string AccountName, decimal Balance)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            residuals.Add((reader.GetString(0), reader.GetDecimal(1)));
        }

        if (residuals.Count == 0)
        {
            return;
        }

        var preview = string.Join(
            "; ",
            residuals.Take(5).Select(static row =>
                FormattableString.Invariant($"{row.AccountName}={row.Balance}")));
        throw new LedgerBookValidationException(
            $"Accounting period '{period.Label}' cannot be hard-closed while {residuals.Count} revenue/expense balance(s) remain non-zero ({preview}). Post and approve the closing-entry draft before period lock.");
    }

    private static void AddPeriodParameters(NpgsqlCommand command, LedgerAccountingPeriod period)
    {
        command.Parameters.AddWithValue("period_id", period.PeriodId);
        command.Parameters.AddWithValue("ledger_book_id", (object?)period.LedgerBookId ?? DBNull.Value);
        command.Parameters.AddWithValue("fiscal_year", period.FiscalYear);
        command.Parameters.AddWithValue("period_no", period.PeriodNo);
        command.Parameters.AddWithValue("label", period.Label);
        command.Parameters.AddWithValue("start_date", period.StartDate);
        command.Parameters.AddWithValue("end_date", period.EndDate);
        command.Parameters.AddWithValue("status", period.Status);
        command.Parameters.AddWithValue("opened_at", period.OpenedAt.UtcDateTime);
        command.Parameters.AddWithValue("closed_at", (object?)period.ClosedAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("optimistic_version", period.Version);
    }

    private static LedgerAccountingPeriod ReadPeriod(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetString(4),
            DateOnly.FromDateTime(reader.GetDateTime(5)),
            DateOnly.FromDateTime(reader.GetDateTime(6)),
            reader.GetString(7),
            ReadUtcDateTimeOffset(reader, 8),
            reader.IsDBNull(9) ? null : ReadUtcDateTimeOffset(reader, 9),
            reader.GetInt64(10));

    private static LedgerBookRecord ReadLedgerBook(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            Enum.Parse<FundStructureNodeKindDto>(reader.GetString(3), ignoreCase: true),
            reader.GetString(4),
            reader.GetString(5),
            ReadUtcDateTimeOffset(reader, 10),
            ReadUtcDateTimeOffset(reader, 11),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            Enum.Parse<AccountingBasisKindDto>(reader.GetString(6), ignoreCase: true),
            reader.GetString(7),
            reader.GetString(8));

    private async Task<LedgerBookRecord?> LoadLedgerBookAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid ledgerBookId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select ledger_book_id,
                   fund_profile_id,
                   fund_structure_node_id,
                   fund_structure_node_kind,
                   display_name,
                   base_currency,
                   accounting_basis,
                   accounting_policy_id,
                   accounting_policy_version,
                   description,
                   created_at,
                   updated_at
            from {Qualified("ledger_books")}
            where ledger_book_id = @ledger_book_id for share;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadLedgerBook(reader)
            : null;
    }

    private static void ValidateTaxLotPolicy(LedgerAccountTaxLotPolicyRecord policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(policy.Account);

        if (policy.PolicyRecordId == Guid.Empty)
        {
            throw new ArgumentException("Tax-lot policy record id is required.", nameof(policy));
        }

        if (policy.LedgerBookId == Guid.Empty)
        {
            throw new ArgumentException("Ledger book id is required.", nameof(policy));
        }

        _ = RequireLineageText(policy.PolicyId, nameof(policy.PolicyId));
    }

    private static void AddAccountParameters(NpgsqlCommand command, LedgerAccount account)
    {
        command.Parameters.AddWithValue("account_name", RequireLineageText(account.Name, nameof(account.Name)));
        command.Parameters.AddWithValue("account_type", account.AccountType.ToString());
        command.Parameters.AddWithValue("symbol", (object?)NormalizeOptional(account.Symbol) ?? DBNull.Value);
        command.Parameters.AddWithValue("financial_account_id", (object?)NormalizeOptional(account.FinancialAccountId) ?? DBNull.Value);
        AddAccountSecurityIdParameter(command, account);
    }

    /// <summary>
    /// Binds the account key column (<c>account_security_id</c>). Typed so SQL may test it for null:
    /// a SecurityId-keyed account matches on SecurityId alone, a legacy account on its ticker
    /// (see <see cref="AccountInstrumentMatch"/>).
    /// </summary>
    private static void AddAccountSecurityIdParameter(NpgsqlCommand command, LedgerAccount account, string name = "account_security_id")
        => command.Parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = account.SecurityId is { } securityId ? securityId : DBNull.Value
        });

    /// <summary>
    /// SQL predicate matching LedgerAccount instrument identity against <c>@account_security_id</c>
    /// and <c>@symbol</c>: SecurityId-keyed accounts match on SecurityId whatever their display
    /// ticker; legacy accounts (no SecurityId) keep matching on ticker. The two never match each other.
    /// </summary>
    private static string AccountInstrumentMatch(string alias = "", string securityIdParameter = "account_security_id", string symbolParameter = "symbol")
    {
        var prefix = string.IsNullOrEmpty(alias) ? string.Empty : alias + ".";
        return $"{prefix}account_security_id is not distinct from @{securityIdParameter} "
            + $"and (@{securityIdParameter} is not null or coalesce({prefix}symbol, '') = coalesce(@{symbolParameter}, ''))";
    }

    private static void AddWashSalePolicyParameters(NpgsqlCommand command, WashSalePolicy policy)
    {
        policy.EnsureValid();
        command.Parameters.AddWithValue("wash_sale_enabled", policy.Enabled);
        command.Parameters.AddWithValue("wash_sale_window_days", policy.WindowDays);
        command.Parameters.AddWithValue("wash_sale_scope", policy.Scope.ToString());
        command.Parameters.AddWithValue(
            "wash_sale_effective_date",
            policy.EffectiveDate is { } effectiveDate ? effectiveDate : (object)DBNull.Value);
    }

    /// <summary>
    /// Reads the four contiguous account columns at <paramref name="nameOrdinal"/> plus the account
    /// key selected under <paramref name="securityIdColumn"/>. Account-key columns are appended at
    /// the end of select lists (aliased when a row carries more than one account) so existing
    /// ordinals keep their meaning; the column is required, so a query that omits it fails loudly
    /// instead of silently reading a SecurityId-keyed account as a legacy ticker account.
    /// </summary>
    private static LedgerAccount ReadLedgerAccount(NpgsqlDataReader reader, int nameOrdinal, string securityIdColumn)
    {
        var securityIdOrdinal = reader.GetOrdinal(securityIdColumn);
        return new(
            reader.GetString(nameOrdinal),
            Enum.Parse<LedgerAccountType>(reader.GetString(nameOrdinal + 1), ignoreCase: true),
            reader.IsDBNull(nameOrdinal + 2) ? null : reader.GetString(nameOrdinal + 2),
            reader.IsDBNull(nameOrdinal + 3) ? null : reader.GetString(nameOrdinal + 3),
            reader.IsDBNull(securityIdOrdinal) ? null : reader.GetGuid(securityIdOrdinal));
    }

    // Wash-sale columns are appended after the original twelve so every existing ordinal keeps its
    // meaning; callers that do not select them pass a reader with only 12 fields, which
    // TryReadWashSalePolicy detects and treats as an unconfigured (disabled) policy.
    private static LedgerAccountTaxLotPolicyRecord ReadTaxLotPolicy(NpgsqlDataReader reader)
        => new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            ReadLedgerAccount(reader, 2, "account_security_id"),
            Enum.Parse<LedgerTaxLotReliefMethod>(reader.GetString(6), ignoreCase: true),
            reader.GetString(7),
            DateOnly.FromDateTime(reader.GetDateTime(8)),
            ReadUtcDateTimeOffset(reader, 10),
            ReadUtcDateTimeOffset(reader, 11),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            TryReadWashSalePolicy(reader));

    private static WashSalePolicy? TryReadWashSalePolicy(NpgsqlDataReader reader)
    {
        const int enabledOrdinal = 12;
        if (reader.FieldCount <= enabledOrdinal || reader.IsDBNull(enabledOrdinal))
        {
            return null;
        }

        return new WashSalePolicy(
            reader.GetBoolean(enabledOrdinal),
            reader.GetInt32(enabledOrdinal + 1),
            Enum.Parse<WashSaleReplacementScope>(reader.GetString(enabledOrdinal + 2), ignoreCase: true),
            reader.IsDBNull(enabledOrdinal + 3)
                ? null
                : DateOnly.FromDateTime(reader.GetDateTime(enabledOrdinal + 3)))
            .EnsureValid();
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
        {
            throw new InvalidOperationException("LedgerJournalStoreOptions.ConnectionString is not configured.");
        }

        var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private string Qualified(string table) => $"{ValidateIdentifier(_options.SchemaName, nameof(_options.SchemaName))}.{ValidateIdentifier(table, nameof(table))}";

    private static string ForUpdateClause(bool enabled) => enabled ? "for update" : string.Empty;

    private static InvalidOperationException PeriodVersionConflict(Guid periodId, long expectedVersion, long actualVersion)
        => new($"Ledger period version conflict for {periodId}. Expected {expectedVersion}, actual {actualVersion}.");

    private static string ValidateIdentifier(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{parameterName} is required.");
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                throw new InvalidOperationException($"{parameterName} contains an invalid identifier character.");
            }
        }

        return value;
    }

}
