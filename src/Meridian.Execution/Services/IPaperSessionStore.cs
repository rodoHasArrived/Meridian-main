using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;
using Meridian.Execution.Serialization;
using Meridian.Execution.Events;
using Meridian.Ledger;

namespace Meridian.Execution.Services;

/// <summary>
/// Serialisable snapshot of a paper session's metadata.
/// Written atomically to <c>session.json</c> on every lifecycle change.
/// <see cref="MatchingModelVersion"/> and <see cref="CostModelVersion"/> record which
/// paper matching and cost policies produced the session's fills; sessions persisted
/// before those policies existed load with <c>null</c> (unknown).
/// </summary>
public sealed record PersistedSessionRecord(
    string SessionId,
    string StrategyId,
    string? StrategyName,
    decimal InitialCash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ClosedAt,
    bool IsActive,
    List<string> Symbols,
    string? MatchingModelVersion = null,
    string? CostModelVersion = null,
    TradeFillLedgerPostingContext? AccountingContext = null,
    string? FinancialAccountId = null)
{
    /// <summary>Zero denotes a legacy session with a replaceable journal snapshot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int JournalSchemaVersion { get; init; }

    /// <summary>Currency of the simulated book, retained at creation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JournalCurrency { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAccountDefault { get; init; }

    /// <summary>
    /// Cost rates in effect when the session was created. Sessions persisted before rates were
    /// recorded load with <c>null</c> (unknown), never with today's configuration.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaperMatching.PaperCostRates? CostRates { get; init; }
}

/// <summary>
/// Lightweight serialisation DTO for a <see cref="Meridian.Ledger.LedgerAccount"/>.
/// </summary>
public sealed record PersistedLedgerAccountDto(
    string Name,
    string AccountType,
    string? Symbol,
    string? FinancialAccountId,
    // Security Master key of a per-security account (Security Master review F2); omitted when null
    // so sessions persisted before SecurityId keying round-trip unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? SecurityId = null);

/// <summary>
/// Lightweight serialisation DTO for a single debit/credit line in a journal entry.
/// </summary>
public sealed record PersistedLedgerLineDto(
    Guid EntryId,
    Guid JournalEntryId,
    DateTimeOffset Timestamp,
    PersistedLedgerAccountDto Account,
    decimal Debit,
    decimal Credit,
    string Description)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LedgerEntryCurrency? Currency { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LedgerLineDimensionSet? Dimensions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Memo { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LedgerAccountChartReference? ChartAccount { get; init; }
}

/// <summary>
/// Lightweight serialisation DTO for a complete journal entry plus its optional audit metadata.
/// Written one per line to <c>ledger.jsonl</c>.
/// </summary>
public sealed record PersistedJournalEntryDto(
    Guid JournalEntryId,
    DateTimeOffset Timestamp,
    string Description,
    IReadOnlyList<PersistedLedgerLineDto> Lines,
    string? ActivityType = null,
    string? Symbol = null,
    Guid? SecurityId = null,
    Guid? OrderId = null,
    string? LedgerView = null,
    string? StrategyId = null)
{
    /// <summary>
    /// Complete posting provenance, including cash-flow groups bound to the original persisted
    /// line identities. Legacy records omit this property and retain their scalar metadata.
    /// </summary>
    public Meridian.Ledger.JournalEntryMetadata? Metadata { get; init; }
}

/// <summary>
/// Versioned durable envelope for one paper-session fill.  <see cref="FillId"/> is the
/// idempotency key and <see cref="CanonicalHash"/> detects a conflicting reuse of that key.
/// <see cref="IsApplied"/> is reconstructed from the store's durable apply acknowledgements;
/// it is not part of the immutable fill claim itself.
/// </summary>
public sealed record PaperSessionFillRecord(
    int SchemaVersion,
    Guid FillId,
    string CanonicalHash,
    ExecutionReport Fill,
    DateTimeOffset RecordedAt,
    bool IsApplied = false)
{
    /// <summary>Current on-disk envelope schema.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Version of exact accounting evidence retained when this fill was captured. Zero means
    /// opening authority is unknown, including historical records and unverified current fills.
    /// This is independent of the live event schema and does not change its canonical report hash.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AccountingEvidenceVersion { get; init; }

    /// <summary>Accounting owner retained with captured evidence; absent in historical records.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinancialAccountId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StrategyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunId { get; init; }

    internal bool HasSameAccountingProvenance(PaperSessionFillRecord other)
        => AccountingEvidenceVersion == other.AccountingEvidenceVersion
           && string.Equals(FinancialAccountId, other.FinancialAccountId, StringComparison.OrdinalIgnoreCase)
           && string.Equals(StrategyId, other.StrategyId, StringComparison.Ordinal)
           && string.Equals(RunId, other.RunId, StringComparison.Ordinal);

    /// <summary>Creates a validated current-version envelope for <paramref name="fill"/>.</summary>
    public static PaperSessionFillRecord Create(
        Guid fillId,
        ExecutionReport fill,
        DateTimeOffset? recordedAt = null,
        bool isApplied = false)
    {
        if (fillId == Guid.Empty)
            throw new ArgumentException("A paper-session fill requires a non-empty FillId.", nameof(fillId));

        ArgumentNullException.ThrowIfNull(fill);
        var expectedFillId = ComputeCanonicalFillId(fill);
        if (fillId != expectedFillId)
        {
            throw new ArgumentException(
                $"FillId '{fillId:D}' does not match canonical FillId '{expectedFillId:D}'.",
                nameof(fillId));
        }

        return new PaperSessionFillRecord(
            CurrentSchemaVersion,
            fillId,
            ComputeCanonicalHash(fill),
            fill,
            recordedAt ?? DateTimeOffset.UtcNow,
            isApplied);
    }

    /// <summary>
    /// Creates an envelope whose FillId is derived only from stable execution-report content.
    /// Account scope and cumulative portfolio state are deliberately excluded so every producer
    /// uses the same paper-session idempotency key for the same fill.
    /// </summary>
    public static PaperSessionFillRecord CreateCanonical(
        ExecutionReport fill,
        DateTimeOffset? recordedAt = null,
        bool isApplied = false)
    {
        ArgumentNullException.ThrowIfNull(fill);
        return Create(ComputeCanonicalFillId(fill), fill, recordedAt, isApplied);
    }

    /// <summary>
    /// Computes the canonical, account-independent identity of an execution fill.
    /// The full payload hash remains a separate conflict detector so changed non-identity
    /// content cannot silently reuse this id.
    /// </summary>
    /// <remarks>
    /// A fill that carries the broker's own <see cref="ExecutionReport.ExecutionId"/> is identified
    /// by it alone: Meridian order ids, symbol mapping and timestamps can differ for the same
    /// execution (for example across a restart), while two executions with identical economics are
    /// still different fills. Reusing the id with different content fails closed through the content
    /// hash. Fills without an execution id keep the original content-derived identity unchanged, so
    /// every retained record still validates.
    /// </remarks>
    public static Guid ComputeCanonicalFillId(ExecutionReport fill)
    {
        ArgumentNullException.ThrowIfNull(fill);

        if (!string.IsNullOrWhiteSpace(fill.ExecutionId))
        {
            var executionIdentity = BrokerExecutionIdentityPrefix + EncodeIdentityPart(fill.ExecutionId.Trim());
            return new Guid(Sha256Digest.ComputeBytesUtf8(executionIdentity).AsSpan(0, 16));
        }

        var canonicalIdentity = string.Join(
            "|",
            EncodeIdentityPart(fill.OrderId),
            EncodeIdentityPart(fill.ClientOrderId),
            EncodeIdentityPart(fill.GatewayOrderId),
            EncodeIdentityPart(fill.Symbol),
            ((int)fill.Side).ToString(CultureInfo.InvariantCulture),
            FormatDecimal(fill.FilledQuantity),
            fill.FillPrice is { } fillPrice ? FormatDecimal(fillPrice) : "-",
            FormatDecimal(fill.Commission ?? 0m),
            fill.Timestamp.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        var hash = Sha256Digest.ComputeBytesUtf8(canonicalIdentity);
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>Computes the stable content hash used to distinguish retry from conflict.</summary>
    public static string ComputeCanonicalHash(ExecutionReport fill)
    {
        ArgumentNullException.ThrowIfNull(fill);
        var json = JsonSerializer.SerializeToUtf8Bytes(fill, ExecutionJsonContext.Default.ExecutionReport);
        return Sha256Digest.Compute(json);
    }

    /// <summary>Validates the envelope version, identity, and canonical content hash.</summary>
    public PaperSessionFillRecord Validate()
    {
        if (AccountingEvidenceVersion is not (0 or 1))
            throw new InvalidDataException($"Unsupported retained accounting evidence version {AccountingEvidenceVersion}.");
        if (FinancialAccountId is not null && (string.IsNullOrWhiteSpace(FinancialAccountId)
                || !string.Equals(FinancialAccountId, FinancialAccountId.Trim(), StringComparison.Ordinal)))
            throw new InvalidDataException("A retained financial account must be non-empty and normalized.");
        if (SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported paper-session fill schema version {SchemaVersion}; expected {CurrentSchemaVersion}.");
        }

        if (FillId == Guid.Empty)
            throw new InvalidDataException("A persisted paper-session fill has an empty FillId.");
        if (string.IsNullOrWhiteSpace(CanonicalHash))
            throw new InvalidDataException($"Persisted paper-session fill '{FillId:D}' has no canonical hash.");

        var expectedHash = ComputeCanonicalHash(Fill);
        if (!string.Equals(CanonicalHash, expectedHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Persisted paper-session fill '{FillId:D}' failed canonical hash validation.");
        }

        var expectedFillId = ComputeCanonicalFillId(Fill);
        if (FillId != expectedFillId)
        {
            throw new InvalidDataException(
                $"Persisted paper-session fill '{FillId:D}' does not match canonical FillId '{expectedFillId:D}'.");
        }

        return this;
    }

    private const string BrokerExecutionIdentityPrefix = "broker-execution-v1|";

    private static string EncodeIdentityPart(string? value)
        => value is null
            ? "-"
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string FormatDecimal(decimal value)
        => value.ToString("G29", CultureInfo.InvariantCulture);
}

/// <summary>Outcome of attempting to durably claim a paper-session FillId.</summary>
public enum PaperSessionFillAppendStatus : byte
{
    Added = 0,
    ExistingSame = 1,
    Conflict = 2
}

/// <summary>Idempotent durable-fill append result.</summary>
public sealed record PaperSessionFillAppendResult(
    PaperSessionFillAppendStatus Status,
    string? ExistingCanonicalHash = null);

/// <summary>
/// One durable daily variation-margin settlement of a paper futures position. Its identity is the
/// account, symbol and trading date, so a position settles at most once per trading day; replay
/// applies it at <see cref="SettledAt"/> among the session's fills.
/// </summary>
/// <param name="SchemaVersion">Record schema version.</param>
/// <param name="AccountId">The portfolio account holding the position.</param>
/// <param name="Symbol">The futures symbol.</param>
/// <param name="TradingDate">The trading day being settled.</param>
/// <param name="SettlementPrice">The per-unit price the position is settled to.</param>
/// <param name="SettledAt">When the settlement takes effect, ordered against fill timestamps.</param>
public sealed record PaperSessionSettlementRecord(
    int SchemaVersion,
    string AccountId,
    string Symbol,
    DateOnly TradingDate,
    decimal SettlementPrice,
    DateTimeOffset SettledAt)
{
    /// <summary>The schema version written by this build.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Creates a current-schema settlement record.</summary>
    public static PaperSessionSettlementRecord Create(
        string accountId,
        string symbol,
        DateOnly tradingDate,
        decimal settlementPrice,
        DateTimeOffset settledAt)
    {
        var record = new PaperSessionSettlementRecord(
            CurrentSchemaVersion, accountId, symbol, tradingDate, settlementPrice, settledAt);
        record.Validate();
        return record;
    }

    /// <summary>The once-per-trading-day identity: account, normalized symbol and date.</summary>
    public string Key => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{AccountId}|{Symbol.Trim().ToUpperInvariant()}|{TradingDate:yyyy-MM-dd}");

    /// <summary>Throws <see cref="InvalidDataException"/> when the record cannot be applied.</summary>
    public void Validate()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported paper-session settlement schema version {SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(AccountId))
            throw new InvalidDataException("A paper-session settlement requires an account.");
        if (string.IsNullOrWhiteSpace(Symbol))
            throw new InvalidDataException("A paper-session settlement requires a symbol.");
        if (SettlementPrice <= 0m)
            throw new InvalidDataException($"Paper-session settlement for '{Symbol}' has a non-positive price {SettlementPrice}.");
    }
}

/// <summary>
/// One durable stock split (or reverse split) applied to a paper position. Its identity is the
/// account, symbol and corporate action, so a split applies at most once; replay applies it at
/// <see cref="EffectiveAt"/> among the session's fills, so fills after the ex-date keep their
/// post-split quantities. A split changes quantity and per-unit cost, never total cost or cash.
/// </summary>
/// <param name="SchemaVersion">Record schema version.</param>
/// <param name="AccountId">The portfolio account holding the position.</param>
/// <param name="Symbol">The split security's symbol.</param>
/// <param name="CorporateActionId">The Security Master corporate action applied.</param>
/// <param name="Ratio">New units per old unit: 2 for a 2-for-1 split, 0.1 for a 1-for-10 reverse split.</param>
/// <param name="ExDate">The split's ex-date.</param>
/// <param name="EffectiveAt">When the split takes effect, ordered against fill timestamps.</param>
public sealed record PaperSessionSplitRecord(
    int SchemaVersion,
    string AccountId,
    string Symbol,
    Guid CorporateActionId,
    decimal Ratio,
    DateOnly ExDate,
    DateTimeOffset EffectiveAt)
{
    /// <summary>The schema version written by this build.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Creates a current-schema split record.</summary>
    public static PaperSessionSplitRecord Create(
        string accountId, string symbol, Guid corporateActionId, decimal ratio, DateOnly exDate, DateTimeOffset effectiveAt)
    {
        var record = new PaperSessionSplitRecord(
            CurrentSchemaVersion, accountId, symbol, corporateActionId, ratio, exDate, effectiveAt);
        record.Validate();
        return record;
    }

    /// <summary>The apply-once identity: account, normalized symbol and corporate action.</summary>
    public string Key => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{AccountId}|{Symbol.Trim().ToUpperInvariant()}|{CorporateActionId:N}");

    /// <summary>Throws <see cref="InvalidDataException"/> when the record cannot be applied.</summary>
    public void Validate()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported paper-session split schema version {SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(AccountId) || string.IsNullOrWhiteSpace(Symbol))
            throw new InvalidDataException("A paper-session split requires an account and a symbol.");
        if (CorporateActionId == Guid.Empty)
            throw new InvalidDataException("A paper-session split requires its corporate action id.");
        if (Ratio <= 0m || Ratio == 1m)
            throw new InvalidDataException($"Paper-session split for '{Symbol}' has an invalid ratio {Ratio}.");
    }
}

/// <summary>Outcome of an idempotent durable settlement append.</summary>
public enum PaperSessionSettlementAppendStatus
{
    /// <summary>The settlement was appended.</summary>
    Added = 0,

    /// <summary>The same settlement (key and price) was already recorded.</summary>
    ExistingSame = 1,

    /// <summary>The key was already settled at a different price.</summary>
    Conflict = 2
}

/// <summary>
/// Storage abstraction for paper trading session persistence.
/// Implementations may store session data in-memory, on the local file system,
/// or in any other durable backend.
/// </summary>
public interface IPaperSessionStore
{
    /// <summary>Whether newly created sessions can use append-only effect journals.</summary>
    bool SupportsJournalBatches => false;

    /// <summary>Appends one immutable batch or recovers an identical receipt.</summary>
    Task<PaperSessionJournalReceipt> AppendJournalBatchAsync(
        PaperSessionJournalBatch batch, CancellationToken ct = default)
        => throw new NotSupportedException("This paper-session store does not support durable journal batches.");

    /// <summary>Loads all verified journal receipts for a session.</summary>
    Task<IReadOnlyList<PaperSessionJournalReceipt>> LoadJournalBatchesAsync(
        string sessionId, CancellationToken ct = default)
        => throw new NotSupportedException("This paper-session store does not support durable journal batches.");

    /// <summary>Creates or replaces the session metadata record.</summary>
    Task SaveSessionMetadataAsync(PersistedSessionRecord record, CancellationToken ct = default);

    /// <summary>Appends a single fill event to the session's immutable fill log.</summary>
    Task AppendFillAsync(string sessionId, ExecutionReport fill, CancellationToken ct = default);

    /// <summary>
    /// Durably and atomically claims <paramref name="record"/> before the caller applies it to
    /// portfolio state. Implementations must serialize concurrent claims for one FillId and must
    /// not complete until the claim is crash-durable. The default fails closed so a legacy store
    /// cannot silently substitute a read-then-append sequence.
    /// </summary>
    Task<PaperSessionFillAppendResult> TryAppendFillAsync(
        string sessionId,
        PaperSessionFillRecord record,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            $"Paper-session store '{GetType().FullName}' does not implement the required atomic durable fill-claim contract.");

    /// <summary>
    /// Durably and idempotently marks a claimed fill as applied. Implementations must reject an
    /// unknown FillId or a canonical-hash mismatch and must not complete until the acknowledgement
    /// is crash-durable. The default fails closed instead of silently acknowledging nothing.
    /// </summary>
    Task MarkFillAppliedAsync(
        string sessionId,
        Guid fillId,
        string canonicalHash,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            $"Paper-session store '{GetType().FullName}' does not implement the required durable fill-acknowledgement contract.");

    /// <summary>Appends an order-state snapshot to the session's order history log.</summary>
    Task AppendOrderUpdateAsync(string sessionId, OrderState order, CancellationToken ct = default);

    /// <summary>
    /// Writes the complete ledger journal for <paramref name="sessionId"/> to a JSONL sidecar
    /// file (<c>ledger.jsonl</c>).  Replaces any previously-written ledger for the same session.
    /// </summary>
    Task SaveLedgerJournalAsync(
        string sessionId,
        IReadOnlyList<PersistedJournalEntryDto> entries,
        CancellationToken ct = default);

    /// <summary>Returns metadata records for every persisted session.</summary>
    Task<IReadOnlyList<PersistedSessionRecord>> LoadAllSessionsAsync(CancellationToken ct = default);

    /// <summary>Returns all recorded fill events for <paramref name="sessionId"/>, in order.</summary>
    Task<IReadOnlyList<ExecutionReport>> LoadFillsAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Returns versioned fill records including durable apply state.  The default adapter treats
    /// legacy raw fills as already acknowledged while deriving their account-independent canonical
    /// identity from the retained report content. New writes still require explicit atomic claim
    /// and acknowledgement implementations above.
    /// </summary>
    async Task<IReadOnlyList<PaperSessionFillRecord>> LoadFillRecordsAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        var fills = await LoadFillsAsync(sessionId, ct).ConfigureAwait(false);
        return fills
            .Select(fill => PaperSessionFillRecord.CreateCanonical(
                fill,
                fill.Timestamp,
                isApplied: true))
            .ToArray();
    }

    /// <summary>Returns the order-state history for <paramref name="sessionId"/>, in order.</summary>
    Task<IReadOnlyList<OrderState>> LoadOrderHistoryAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Durably appends a daily variation-margin settlement unless its key (account, symbol,
    /// trading date) is already recorded. Implementations must serialize concurrent appends and
    /// must not complete until the record is crash-durable. The default fails closed, so a store
    /// that cannot persist settlements never lets one reach the portfolio.
    /// </summary>
    Task<PaperSessionSettlementAppendStatus> TryAppendSettlementAsync(
        string sessionId,
        PaperSessionSettlementRecord record,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            $"Paper-session store '{GetType().FullName}' does not persist variation-margin settlements.");

    /// <summary>
    /// Returns the recorded variation-margin settlements for <paramref name="sessionId"/>, in
    /// append order. The default returns none, which is exact for stores that cannot append them.
    /// </summary>
    Task<IReadOnlyList<PaperSessionSettlementRecord>> LoadSettlementsAsync(
        string sessionId,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PaperSessionSettlementRecord>>([]);

    /// <summary>
    /// Durably appends a stock split unless its key (account, symbol, corporate action) is
    /// already recorded. Returns <see cref="PaperSessionSettlementAppendStatus.Conflict"/> when the
    /// key is recorded with a different ratio. The default fails closed, so a store that cannot
    /// persist splits never lets one reach the portfolio.
    /// </summary>
    Task<PaperSessionSettlementAppendStatus> TryAppendSplitAsync(
        string sessionId,
        PaperSessionSplitRecord record,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            $"Paper-session store '{GetType().FullName}' does not persist stock splits.");

    /// <summary>Returns the recorded stock splits for <paramref name="sessionId"/>, in append order.</summary>
    Task<IReadOnlyList<PaperSessionSplitRecord>> LoadSplitsAsync(
        string sessionId,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PaperSessionSplitRecord>>([]);

    /// <summary>
    /// Returns the persisted ledger journal entries for <paramref name="sessionId"/>.
    /// Returns an empty list when no ledger has been saved for this session.
    /// </summary>
    Task<IReadOnlyList<PersistedJournalEntryDto>> LoadLedgerJournalAsync(
        string sessionId,
        CancellationToken ct = default);
}
