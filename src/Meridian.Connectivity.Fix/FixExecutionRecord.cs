using Meridian.Execution.Sdk;

namespace Meridian.Connectivity.Fix;

/// <summary>What an admitted FIX 4.4 ExecutionReport (35=8) means for Meridian.</summary>
public enum FixExecutionKind
{
    /// <summary>ExecType F: a new execution.</summary>
    Trade,
    /// <summary>ExecType G: replaces the execution named by ExecRefID (19).</summary>
    TradeCorrect,
    /// <summary>ExecType H: busts the execution named by ExecRefID (19).</summary>
    TradeCancel,
    /// <summary>Any other ExecType: order state only, no economics.</summary>
    OrderStatus
}

/// <summary>
/// A normalized, observed execution report. This is external evidence, never an accounting
/// posting: Meridian's ledger remains the authority.
/// </summary>
public sealed record FixExecutionRecord(
    FixExecutionKind Kind,
    string ExecId,
    string? ExecRefId,
    string OrderId,
    string? ClOrdId,
    string Account,
    string Symbol,
    OrderSide Side,
    bool IsShortSale,
    char ExecType,
    char OrdStatus,
    decimal? LastQty,
    decimal? LastPx,
    string? Currency,
    decimal? CumQty,
    decimal? LeavesQty,
    decimal? OrderQty,
    char? OrdType,
    decimal? Price,
    DateTimeOffset TransactTimeUtc,
    string? Venue,
    decimal? Commission,
    string? CommissionNote,
    string? SecurityId,
    string? SecurityIdSource,
    string SenderCompId,
    ulong MsgSeqNum,
    bool PossDup)
{
    /// <summary>
    /// Fingerprint of the economic content. A repeated ExecID with the same fingerprint is a
    /// harmless duplicate; with a different fingerprint it is a conflict and is quarantined.
    /// Transport fields (sequence number, PossDup) are deliberately excluded.
    /// </summary>
    public string EconomicFingerprint { get; } = string.Join('|',
        Kind, ExecId, ExecRefId, OrderId, Account, Symbol, Side, IsShortSale, ExecType, OrdStatus,
        LastQty, LastPx, Currency, TransactTimeUtc.UtcTicks, Commission);
}

/// <summary>Result of applying FIX admission rules to one inbound message.</summary>
public sealed record FixAdmissionResult(FixExecutionRecord? Record, string? RejectionReason)
{
    public bool IsAdmitted => Record is not null;

    public static FixAdmissionResult Admit(FixExecutionRecord record) => new(record, null);

    public static FixAdmissionResult Reject(string reason) => new(null, reason);
}
