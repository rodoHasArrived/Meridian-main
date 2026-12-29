using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Npgsql;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Appends and queries ledger journal entries and persists ledger books and periods.
/// </summary>
public interface ILedgerJournalStore
{
    /// <summary>
    /// True when the store itself stamps <see cref="LedgerJournalEntryRecord.CreatedAt"/> as each journal
    /// is recorded and never changes it. A transaction may still be uncommitted at that time.
    /// </summary>
    bool StampsRecordingTime => false;

    /// <summary>
    /// True only when every returned <see cref="LedgerJournalEntryRecord.CreatedAt"/> proves when the
    /// journal became visible at commit and the fund's books are read in a single consistent snapshot.
    /// A transaction start or insertion timestamp alone cannot establish historical visibility.
    /// </summary>
    bool ProvesCommitVisibility => false;

    Task AppendAsync(LedgerJournalEntryWrite entry, CancellationToken ct = default);

    // SEC-005 slice 4c-ii: fund-scoped reads are scoped to the caller's tenant via the stamped
    // tenant_id column inside the Postgres store, resolved from the ambient IFundScopeTenantAccessor
    // (fail-open when no tenant is in scope). The store interface is intentionally unchanged so the
    // ~50 internal/worker/service call sites and other implementations are unaffected.
    Task<IReadOnlyList<LedgerJournalEntryRecord>> QueryAsync(
        LedgerJournalEntryQuery query,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerJournalEntryRecord>>(
            new NotSupportedException("This ledger journal store does not support scoped journal queries."));

    Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByPeriodAsync(Guid periodId, CancellationToken ct = default);

    Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByAggregateAsync(Guid aggregateId, CancellationToken ct = default);

    Task<LedgerAccountingPeriod?> GetPeriodAsync(Guid periodId, CancellationToken ct = default);

    Task<IReadOnlyList<LedgerAccountingPeriod>> ListPeriodsAsync(
        Guid? ledgerBookId = null,
        string? status = null,
        string? fundProfileId = null,
        Guid? fundStructureNodeId = null,
        CancellationToken ct = default);

    Task<LedgerAccountingPeriod> SavePeriodAsync(
        LedgerAccountingPeriod period,
        long expectedVersion,
        PeriodCloseEventRecord? closeEvent = null,
        CancellationToken ct = default);

    Task<LedgerBookRecord?> GetLedgerBookAsync(Guid ledgerBookId, CancellationToken ct = default);

    Task<IReadOnlyList<LedgerBookRecord>> ListLedgerBooksAsync(
        string? fundProfileId = null,
        Guid? fundStructureNodeId = null,
        FundStructureNodeKindDto? fundStructureNodeKind = null,
        CancellationToken ct = default);

    Task<LedgerBookRecord> SaveLedgerBookAsync(LedgerBookRecord book, CancellationToken ct = default);

    /// <summary>
    /// The ledger books that have ever held a tax lot of <paramref name="securityId"/> (open or
    /// closed). Restatement routing for a Security Master revision with no fund scope uses this to
    /// find every book a correction could affect (review P4, owner decision 2026-11-25).
    /// </summary>
    Task<IReadOnlyList<Guid>> ListLedgerBookIdsHoldingSecurityAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<Guid>>(
            new NotSupportedException("This ledger journal store does not support security-scoped book discovery."));

    /// <summary>
    /// Which of <paramref name="ledgerBookIds"/> hold lots with no Security Master identity, and the
    /// account ticker those lots carry. Security-scoped reads cannot see such lots. A lot is included when it was
    /// acquired on or before <paramref name="acquiredOnOrBefore"/> and is open, or was last changed on
    /// or after <paramref name="openOnOrAfter"/>, because it may have been open on that date.
    /// </summary>
    Task<IReadOnlyList<LedgerUnidentifiedLotGroup>> ListUnidentifiedTaxLotGroupsAsync(
        IReadOnlyList<Guid> ledgerBookIds, DateOnly openOnOrAfter, DateOnly acquiredOnOrBefore, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerUnidentifiedLotGroup>>(
            new NotSupportedException("This ledger journal store does not support unidentified tax-lot discovery."));

    /// <summary>
    /// The retained state, basis included, that each lot had at the end of <paramref name="effectiveDate"/>.
    /// <see cref="ListOpenTaxLotsByAssetScopeAsync"/> restates quantity only and keeps today's basis. A lot
    /// is absent when its retained history cannot prove that state. The result is evidence, never a writable lot.
    /// </summary>
    Task<IReadOnlyList<LedgerTaxLotRecord>> ListTaxLotStatesAsOfAsync(
        Guid ledgerBookId, IReadOnlyList<Guid> taxLotRecordIds, DateOnly effectiveDate, CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerTaxLotRecord>>(
            new NotSupportedException("This ledger journal store does not support historical tax-lot state reads."));

    Task<LedgerAccountTaxLotPolicyRecord> SaveTaxLotPolicyAsync(
        LedgerAccountTaxLotPolicyRecord policy,
        CancellationToken ct = default)
        => Task.FromException<LedgerAccountTaxLotPolicyRecord>(
            new NotSupportedException("This ledger journal store does not support tax-lot policy persistence."));

    Task<IReadOnlyList<LedgerAccountTaxLotPolicyRecord>> ListTaxLotPoliciesAsync(
        Guid ledgerBookId,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerAccountTaxLotPolicyRecord>>(
            new NotSupportedException("This ledger journal store does not support tax-lot policy persistence."));

    /// <summary>
    /// Saves a non-atomic compatibility lot. Governed production stores reject this operation;
    /// use <see cref="IAtomicTaxLotJournalStore"/> for journal-backed lot mutations and the
    /// reviewed backfill workflow for retained legacy acquisition facts.
    /// </summary>
    Task<LedgerTaxLotRecord> SaveTaxLotAsync(
        LedgerTaxLotRecord lot,
        CancellationToken ct = default)
        => Task.FromException<LedgerTaxLotRecord>(
            new NotSupportedException("This ledger journal store does not support tax-lot persistence."));

    Task<IReadOnlyList<LedgerTaxLotRecord>> ListOpenTaxLotsAsync(
        Guid ledgerBookId,
        LedgerAccount account,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerTaxLotRecord>>(
            new NotSupportedException("This ledger journal store does not support tax-lot persistence."));

    Task<IReadOnlyList<LedgerTaxLotRecord>> GetTaxLotsByIdsAsync(
        Guid ledgerBookId,
        IReadOnlyList<Guid> taxLotRecordIds,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerTaxLotRecord>>(
            new NotSupportedException("This ledger journal store does not support authoritative tax-lot identity reads."));

    /// <summary>Finds retained labels across open and closed lots in the exact ledger book and account key.</summary>
    Task<IReadOnlyList<LedgerTaxLotRecord>> GetTaxLotsByLotIdsAsync(
        Guid ledgerBookId,
        LedgerAccount account,
        IReadOnlyList<string> lotIds,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerTaxLotRecord>>(
            new NotSupportedException("This ledger journal store does not support authoritative retained lot-label reads."));

    /// <summary>
    /// Lists the lots of record open under one (security, book position) scope and acquired on or
    /// before <paramref name="effectiveDate"/>. Face-denominated economics -- principal paydown
    /// above all -- must be derived from the lots that actually held the position on the event's
    /// date rather than from a caller-supplied quantity, and the account a lot sits under is not
    /// known at that point; this read is the asset-scoped seam that makes the lot of record
    /// reachable from the projection path. The acquisition bound matters because factors publish
    /// after the fact: a paydown is always posted with a lag, and a lot bought between the effective
    /// date and the posting would otherwise be paid down for a period it did not hold.
    /// Reconstructs open quantity at the end of that effective date from retained journal-backed
    /// mutations, including lots fully disposed since then. Missing or inconsistent historical
    /// quantity evidence fails closed; returned versions remain current concurrency tokens.
    /// </summary>
    Task<IReadOnlyList<LedgerTaxLotRecord>> ListOpenTaxLotsByAssetScopeAsync(
        Guid ledgerBookId,
        Guid securityId,
        Guid bookPositionId,
        DateOnly effectiveDate,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<LedgerTaxLotRecord>>(
            new NotSupportedException("This ledger journal store does not support asset-scoped tax-lot reads."));

    /// <summary>
    /// Reconstructs daily face-value accrual entitlements from retained mutation evidence in one
    /// scoped read. Closing acquisitions/disposals retain their existing timing; a same-day factor
    /// paydown follows interest, including the final day of a full paydown that closes the lot.
    /// Missing face terms or incomplete history refuses the whole read. Returned acquisition facts
    /// and current version tokens are evidence, not writable historical lot records.
    /// </summary>
    Task<IReadOnlyList<Meridian.Contracts.SecurityMaster.FaceValueAccrualHolding>> ListTaxLotAccrualSnapshotsAsync(
        Guid ledgerBookId,
        Guid securityId,
        Guid bookPositionId,
        DateOnly from,
        DateOnly through,
        CancellationToken ct = default)
        => Task.FromException<IReadOnlyList<Meridian.Contracts.SecurityMaster.FaceValueAccrualHolding>>(
            new NotSupportedException("This ledger journal store does not support retained accrual-history reads."));

    /// <summary>
    /// Resolves one immutable atomic tax-lot posting batch together with its journal and mutation
    /// evidence. Public Posted projections use this read to prove that a supplied mutation-batch
    /// identity is durable authority rather than caller-provided lifecycle metadata.
    /// </summary>
    Task<AtomicTaxLotJournalResult?> GetAtomicTaxLotPostingAsync(
        Guid mutationBatchId,
        CancellationToken ct = default)
        => Task.FromException<AtomicTaxLotJournalResult?>(
            new NotSupportedException("This ledger journal store does not support atomic tax-lot authority reads."));
}

/// <summary>
/// Hard-closes accounting periods while atomically validating balances and retaining the close event.
/// </summary>
public interface IAtomicLedgerPeriodCloseStore
{
    /// <summary>Returns the immutable latest or selected close version, scoped like period reads.</summary>
    Task<LedgerPeriodCloseSnapshot?> GetCloseSnapshotAsync(
        Guid periodId,
        long? periodVersion = null,
        CancellationToken ct = default)
        => Task.FromException<LedgerPeriodCloseSnapshot?>(
            new NotSupportedException("This ledger store does not retain close snapshots."));

    /// <summary>
    /// Hard-closes a retained period only after rechecking revenue and expense balances while
    /// holding the same exclusion boundary used by journal appends. The balance guard, period
    /// CAS, and close-event insert must commit or roll back together.
    /// </summary>
    Task<LedgerAccountingPeriod> SaveHardClosedPeriodAsync(
        LedgerAccountingPeriod period,
        long expectedVersion,
        PeriodCloseEventRecord closeEvent,
        CancellationToken ct = default);
}

/// <summary>
/// Appends ledger journal entries within a caller-owned PostgreSQL transaction.
/// </summary>
public interface ITransactionalLedgerJournalStore :
    ILedgerJournalStore,
    IAtomicLedgerPeriodCloseStore
{
    /// <summary>Retain this scope through commit/rollback of the caller-owned transaction.</summary>
    Task<IAsyncDisposable> AcquirePostingAuthorityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<LedgerJournalEntryWrite> entries,
        CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance);

    Task AppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerJournalEntryWrite entry,
        CancellationToken ct = default);
}

/// <summary>
/// Persists an immutable journal and its governed tax-lot consequences in one
/// serializable database transaction. Implementations must treat an identical batch fingerprint
/// as an exact replay and reject every partial-identity collision.
/// </summary>
public interface IAtomicTaxLotJournalStore
{
    Task<AtomicTaxLotJournalResult> AppendAssetPostingAsync(
        AtomicTaxLotJournalCommand command,
        CancellationToken ct = default);
}

/// <summary>
/// Optional optimized lookup for every retained journal that collides with a proposed posting
/// identity. Journal-entry and command identifiers are global identities; source-event and
/// idempotency identities are scoped to the accounting aggregate.
/// </summary>
public interface ILedgerPostingIdentityCollisionLookup
{
    Task<IReadOnlyList<LedgerJournalEntryRecord>> FindPostingIdentityCollisionsAsync(
        LedgerPostingIdentity identity,
        CancellationToken ct = default);
}

public sealed record LedgerPostingIdentity(
    Guid JournalEntryId,
    Guid AggregateId,
    Guid? CommandId,
    Guid? SourceEventId,
    string? IdempotencyKey)
{
    public static LedgerPostingIdentity FromWrite(LedgerJournalEntryWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(write.Entry);

        return new LedgerPostingIdentity(
            write.Entry.JournalEntryId,
            write.AggregateId,
            write.CommandId,
            write.SourceEventId,
            NormalizeOptional(write.Entry.Metadata.IdempotencyKey));
    }
}

/// <summary>
/// Compatibility lookup for journal stores that predate the optimized collision contract.
/// Aggregate reads still enforce all aggregate-scoped identities and any global identity retained
/// by that aggregate. Durable stores should implement <see cref="ILedgerPostingIdentityCollisionLookup"/>
/// so journal-entry and command identities are checked across every aggregate efficiently.
/// </summary>
public static class LedgerPostingIdentityCollisionLookupExtensions
{
    public static async Task<IReadOnlyList<LedgerJournalEntryRecord>> FindPostingIdentityCollisionsAsync(
        this ILedgerJournalStore store,
        LedgerPostingIdentity identity,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.JournalEntryId == Guid.Empty)
            throw new ArgumentException("Journal entry id is required.", nameof(identity));
        if (identity.AggregateId == Guid.Empty)
            throw new ArgumentException("Aggregate id is required.", nameof(identity));

        if (store is ILedgerPostingIdentityCollisionLookup optimized)
        {
            return await optimized
                .FindPostingIdentityCollisionsAsync(identity, ct)
                .ConfigureAwait(false);
        }

        var retained = await store
            .GetByAggregateAsync(identity.AggregateId, ct)
            .ConfigureAwait(false);
        return retained
            .Where(record => IsCollision(record, identity))
            .ToArray();
    }

    internal static bool IsCollision(
        LedgerJournalEntryRecord record,
        LedgerPostingIdentity identity)
    {
        if (record.Entry.JournalEntryId == identity.JournalEntryId)
            return true;

        if (identity.CommandId.HasValue && record.CommandId == identity.CommandId)
            return true;

        if (record.AggregateId != identity.AggregateId)
            return false;

        if (identity.SourceEventId.HasValue && record.SourceEventId == identity.SourceEventId)
            return true;

        return identity.IdempotencyKey is not null
            && string.Equals(
                record.Entry.Metadata.IdempotencyKey?.Trim(),
                identity.IdempotencyKey,
                StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record LedgerJournalEntryWrite(
    JournalEntry Entry,
    Guid AggregateId,
    Guid PeriodId,
    Guid? CommandId = null,
    Guid? CorrelationId = null,
    AccountingBasisKindDto AccountingBasis = AccountingBasisKindDto.Primary,
    string AccountingPolicyId = "legacy-v1",
    string AccountingPolicyVersion = "legacy-v1",
    string? RuleId = null,
    string? RuleVersion = null,
    Guid? SourceEventId = null,
    Guid? SourceJournalEntryId = null,
    LedgerPostingKindDto PostingKind = LedgerPostingKindDto.Originating,
    LedgerAdjustmentApprovalMetadataDto? AdjustmentApproval = null,
    AccountingPostingCommandDto? PostingCommand = null,
    Guid? LedgerBookId = null);

/// <summary>Conjunctive journal filters; an exact journal identity remains subject to every supplied scope filter.</summary>
public sealed record LedgerJournalEntryQuery(
    Guid? LedgerBookId = null,
    Guid? PeriodId = null,
    Guid? AggregateId = null,
    LedgerLineDimensionSet? LineDimensions = null,
    string? AccountName = null,
    DateTimeOffset? OccurredFrom = null,
    DateTimeOffset? OccurredTo = null,
    Guid? SourceEventId = null,
    DateOnly? EffectiveFrom = null,
    DateOnly? EffectiveTo = null,
    Guid? JournalEntryId = null,
    // Execution lineage: the fill and order a posting recorded in its metadata. OrderId is the
    // execution journal's own identifier (the retained source.orderId tag), or its GUID form.
    Guid? FillId = null,
    string? OrderId = null,
    Guid? SourceJournalEntryId = null)
{
    // One book-scoped, parameterized union for execution investigations.
    internal string[]? ExecutionOrders { get; init; }
    internal Guid[]? ExecutionFills { get; init; }
    internal Guid[]? CorrectionParents { get; init; }

    public string? JournalEntryIdPrefix { get; init; }

    /// <summary>Journals with a line on one of these financial accounts. With an account name, the same line must match both.</summary>
    public IReadOnlyCollection<string>? FinancialAccountIds { get; init; }

    /// <summary>Journals posted under one of these rules.</summary>
    public IReadOnlyCollection<string>? RuleIds { get; init; }
}

public sealed record LedgerJournalEntryRecord(
    JournalEntry Entry,
    Guid AggregateId,
    Guid PeriodId,
    Guid? CommandId,
    Guid? CorrelationId,
    long GlobalSequence,
    DateTimeOffset CreatedAt,
    AccountingBasisKindDto AccountingBasis = AccountingBasisKindDto.Primary,
    string AccountingPolicyId = "legacy-v1",
    string AccountingPolicyVersion = "legacy-v1",
    string? RuleId = null,
    string? RuleVersion = null,
    Guid? SourceEventId = null,
    Guid? SourceJournalEntryId = null,
    LedgerPostingKindDto PostingKind = LedgerPostingKindDto.Originating,
    LedgerAdjustmentApprovalMetadataDto? AdjustmentApproval = null);

public sealed record LedgerAccountingPeriod(
    Guid PeriodId,
    Guid? LedgerBookId,
    int FiscalYear,
    int PeriodNo,
    string Label,
    DateOnly StartDate,
    DateOnly EndDate,
    string Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    long Version)
{
    /// <summary>Actual command actor for this mutation; absent legacy attribution remains explicit.</summary>
    public string? MutationActor { get; init; }
}

public sealed record LedgerBookRecord(
    Guid LedgerBookId,
    string FundProfileId,
    Guid FundStructureNodeId,
    FundStructureNodeKindDto FundStructureNodeKind,
    string DisplayName,
    string BaseCurrency,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Description = null,
    AccountingBasisKindDto AccountingBasis = AccountingBasisKindDto.Primary,
    string AccountingPolicyId = "legacy-v1",
    string AccountingPolicyVersion = "legacy-v1");

public sealed record PeriodCloseEventRecord(
    Guid EventId,
    Guid PeriodId,
    string PriorStatus,
    string NewStatus,
    string ClosedBy,
    string Notes,
    DateTimeOffset RecordedAt);

/// <param name="WashSalePolicy">
/// Wash-sale deferral policy for this account, effective from the same date as the relief method.
/// Defaults to <see cref="Meridian.Ledger.WashSalePolicy.Disabled"/> so an account that has never
/// been configured keeps recognizing losses in full, exactly as before.
/// </param>
public sealed record LedgerAccountTaxLotPolicyRecord(
    Guid PolicyRecordId,
    Guid LedgerBookId,
    LedgerAccount Account,
    LedgerTaxLotReliefMethod ReliefMethod,
    string PolicyId,
    DateOnly EffectiveDate,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Rationale = null,
    WashSalePolicy? WashSalePolicy = null)
{
    /// <summary>The configured wash-sale policy with its governing tax-lot revision, or the disabled default.</summary>
    public WashSalePolicy EffectiveWashSalePolicy
        => (WashSalePolicy ?? global::Meridian.Ledger.WashSalePolicy.Disabled) with { PolicyId = PolicyId };
}

public sealed record LedgerTaxLotRecord(
    Guid TaxLotRecordId,
    Guid LedgerBookId,
    LedgerAccount Account,
    string LotId,
    DateOnly AcquiredDate,
    decimal OriginalQuantity,
    decimal OpenQuantity,
    decimal UnitCost,
    string Currency,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? SourceJournalEntryId = null,
    string? EvidenceRef = null,
    long Version = 0,
    Guid? OriginatingMutationBatchId = null,
    Guid? LastMutationBatchId = null,
    Guid SecurityId = default,
    Guid BookPositionId = default,
    // Omitted from serialization when absent. LedgerTaxLotRecord is serialized whole into the
    // canonical atomic fingerprint and into the retained lot_snapshot_* evidence, so writing these
    // as explicit nulls would change the digest of every acquisition batch already posted and turn
    // an idempotent replay into an idempotency collision. Absent means absent; a lot that actually
    // states its par conventions participates in the digest, as two acquisitions differing only in
    // the factor their face was booked at must not share an identity.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? OriginalFace = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? BookedFactor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? ParBasis = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotAcquisitionDto? Acquisition = null,
    // The latest governed open-basis restatement; absent on every lot that was never restated.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotBasisAdjustmentDto? BasisAdjustment = null,
    // The paydown factor the lot currently holds; absent while the lot is still at its booked
    // factor, which is every lot that has absorbed no governed paydown. Never stamped at
    // acquisition, even when it would equal the booked factor, so retained digests stay stable.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? CurrentFactor = null)
{
    /// <summary>
    /// True when the lot recorded the acquisition-time par conventions
    /// (<see cref="OriginalFace"/>, <see cref="BookedFactor"/>, <see cref="ParBasis"/>). They are
    /// persisted all-three-or-none, so a lot either states its face terms or states nothing and
    /// consumers fail closed rather than inheriting a price-per-100, factor-1 default.
    /// </summary>
    public bool HasFaceValueTerms
        => OriginalFace.HasValue && BookedFactor.HasValue && ParBasis.HasValue;
}

/// <summary>One ticker, or none, carried by lots in a book that have no Security Master identity.</summary>
public sealed record LedgerUnidentifiedLotGroup(Guid LedgerBookId, string? Symbol, Guid? AccountSecurityId);

public enum AtomicTaxLotMutationKind
{
    Acquisition = 0,
    Disposal = 1,
    // Mutation rows only: a surviving pool lot restated within a disposal batch.
    BasisRedistribution = 2,
    Amortization = 3,
    CorporateAction = 4,
    CapitalReturn = 5,
    // Every open face lot of one (security, position) scope restated to a lower paydown factor,
    // its basis relieved pro rata; a new factor of zero closes the lots.
    FactorPaydown = 6,
    // Security Master review F2: every open lot of one legacy ticker-keyed per-security account moved
    // in place onto its SecurityId-keyed account, together with the governed balance reclass.
    AccountRekey = 7
}

/// <summary>One open lot moved by an <see cref="AtomicTaxLotMutationKind.AccountRekey"/> batch, with its reviewed state.</summary>
public sealed record LedgerAccountRekeyLot(
    Guid TaxLotRecordId,
    string LotId,
    long ExpectedVersion,
    decimal ExpectedOpenQuantity,
    decimal ExpectedCostBasis,
    Guid BookPositionId,
    // Set only when LotId is already taken on the SecurityId-keyed account: the reviewed label the
    // lot moves to (see LedgerAccountRekeyRules.RelabelCandidate). Null keeps the label.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? TargetLotId = null);

/// <summary>
/// The reviewed re-key of a legacy ticker-keyed per-security account onto its SecurityId-keyed
/// account (Security Master review F2). <see cref="LegacyBalance"/> is the legacy account's whole
/// balance at review, which the reclass journal moves and the listed lots' open basis must equal.
/// </summary>
public sealed record LedgerAccountRekeyInstruction(
    LedgerAccount LegacyAccount,
    LedgerAccount TargetAccount,
    decimal LegacyBalance,
    IReadOnlyList<LedgerAccountRekeyLot> Lots);

public sealed record LedgerTaxLotDisposalSelection(
    Guid TaxLotRecordId,
    string LotId,
    long ExpectedVersion,
    decimal ExpectedOpenQuantity,
    decimal Quantity,
    int SelectionOrdinal,
    string SelectionEvidenceId,
    decimal ExpectedUnitCost = 0m,
    decimal ExpectedCostBasis = 0m);

/// <summary>Approved reference versions bound to a new acquisition or disposal command.</summary>
public sealed record AtomicLotReferenceVersions(long SecurityMasterVersion, long BookPositionVersion);

public sealed record AtomicTaxLotJournalCommand(
    Guid MutationBatchId,
    Guid LedgerBookId,
    LedgerJournalEntryWrite Journal,
    Guid SourceEventId,
    string IdempotencyKey,
    string CanonicalFingerprint,
    long ExpectedPeriodVersion,
    AtomicTaxLotMutationKind MutationKind,
    IReadOnlyList<RetainedEvidenceIdentityDto> RetainedEvidence,
    LedgerTaxLotRecord? AcquisitionLot = null,
    IReadOnlyList<LedgerTaxLotDisposalSelection>? DisposalSelections = null,
    Guid? CorrectsMutationBatchId = null,
    string? ReliefMethod = null,
    string? PolicyRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? DisposalSalePrice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotAmortizationInstructionDto? Amortization = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotSuccessorInstructionDto? CorporateAction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturnInstructionDto? CapitalReturn = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    OpenLotDirection Direction = OpenLotDirection.Long,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    AtomicLotReferenceVersions? ReferenceVersions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? FactorPaydown = null,
    // Joins the fingerprint only when present, so every retained batch of another kind keeps its digest.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    LedgerAccountRekeyInstruction? AccountRekey = null)
{
    public static AtomicTaxLotJournalCommand Create(
        Guid mutationBatchId,
        Guid ledgerBookId,
        LedgerJournalEntryWrite journal,
        Guid sourceEventId,
        string idempotencyKey,
        long expectedPeriodVersion,
        AtomicTaxLotMutationKind mutationKind,
        IReadOnlyList<RetainedEvidenceIdentityDto> retainedEvidence,
        LedgerTaxLotRecord? acquisitionLot = null,
        IReadOnlyList<LedgerTaxLotDisposalSelection>? disposalSelections = null,
        Guid? correctsMutationBatchId = null,
        string? reliefMethod = null,
        string? policyRevision = null,
        decimal? disposalSalePrice = null,
        Meridian.Contracts.Accounting.Lots.OpenLotAmortizationInstructionDto? amortization = null,
        Meridian.Contracts.Accounting.Lots.OpenLotSuccessorInstructionDto? corporateAction = null,
        Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturnInstructionDto? capitalReturn = null,
        OpenLotDirection direction = OpenLotDirection.Long,
        AtomicLotReferenceVersions? referenceVersions = null,
        Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? factorPaydown = null,
        LedgerAccountRekeyInstruction? accountRekey = null)
    {
        var command = new AtomicTaxLotJournalCommand(
            mutationBatchId,
            ledgerBookId,
            journal,
            sourceEventId,
            idempotencyKey,
            CanonicalFingerprint: string.Empty,
            expectedPeriodVersion,
            mutationKind,
            retainedEvidence,
            acquisitionLot,
            disposalSelections,
            correctsMutationBatchId,
            reliefMethod,
            policyRevision,
            disposalSalePrice,
            amortization,
            corporateAction,
            capitalReturn,
            direction,
            referenceVersions,
            factorPaydown,
            accountRekey);
        return command.WithComputedFingerprint();
    }

    public AtomicTaxLotJournalCommand WithComputedFingerprint()
        => this with { CanonicalFingerprint = AtomicTaxLotJournalFingerprint.Compute(this) };
}

public sealed record LedgerTaxLotMutationRecord(
    Guid MutationRecordId,
    Guid MutationBatchId,
    AtomicTaxLotMutationKind MutationKind,
    Guid TaxLotRecordId,
    string LotId,
    int SelectionOrdinal,
    decimal QuantityBefore,
    decimal QuantityDelta,
    decimal QuantityAfter,
    decimal UnitCost,
    decimal CostBasis,
    long ExpectedVersion,
    long ResultVersion,
    string SelectionEvidenceId,
    Guid JournalEntryId,
    Guid SourceEventId,
    IReadOnlyList<RetainedEvidenceIdentityDto> RetainedEvidence,
    DateTimeOffset RecordedAt,
    LedgerTaxLotRecord? LotBefore,
    LedgerTaxLotRecord LotAfter,
    Guid? CorrectsMutationBatchId = null,
    string? ReliefMethod = null,
    string? PolicyRevision = null,
    Guid SecurityId = default,
    Guid BookPositionId = default);

public sealed record AtomicTaxLotJournalResult(
    Guid MutationBatchId,
    AtomicTaxLotMutationKind MutationKind,
    string CanonicalFingerprint,
    bool IsExactReplay,
    LedgerJournalEntryRecord Journal,
    IReadOnlyList<LedgerTaxLotRecord> MutatedLots,
    IReadOnlyList<LedgerTaxLotMutationRecord> Mutations,
    IReadOnlyList<RetainedEvidenceIdentityDto> RetainedEvidence,
    Guid? CorrectsMutationBatchId = null,
    string? ReliefMethod = null,
    string? PolicyRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotSuccessorInstructionDto? CorporateAction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotCapitalReturnInstructionDto? CapitalReturn = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Meridian.Contracts.Accounting.Lots.OpenLotFactorPaydownInstructionDto? FactorPaydown = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    LedgerAccountRekeyInstruction? AccountRekey = null);
