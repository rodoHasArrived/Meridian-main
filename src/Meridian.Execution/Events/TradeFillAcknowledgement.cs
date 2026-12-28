using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Serialization;
using Meridian.Ledger;

namespace Meridian.Execution.Events;

/// <summary>Identity of a fill's admitted execution attempt. Null on older and unattributed fills.</summary>
public sealed record ExecutionFillOrigin(string ExecutionScope, string OrderId, Guid AttemptId, Guid AccountId,
    string RunId, string StrategyId, string? ArtifactId, string ReportHash, decimal? ReportedCommission, decimal? ReportedFees)
{
    internal bool Matches(TradeExecutedEvent fill) =>
        AttemptId != Guid.Empty && AccountId != Guid.Empty && !string.IsNullOrWhiteSpace(ExecutionScope)
        && !string.IsNullOrWhiteSpace(OrderId) && OrderId == fill.OrderId
        && Guid.TryParse(fill.FinancialAccountId, out var account) && account == AccountId
        && !string.IsNullOrWhiteSpace(RunId) && RunId == fill.AccountingRunId
        && !string.IsNullOrWhiteSpace(StrategyId) && StrategyId == fill.StrategyId
        && Sha256Digest.IsWellFormed(ReportHash);
}

/// <summary>Journal references supplied by the existing posting target after authoritative read-back.</summary>
public sealed record TradeFillConfirmedComponent(Guid JournalId, string? Activity, string? IdempotencyKey)
{
    internal static TradeFillConfirmedComponent From(JournalEntry entry) =>
        new(entry.JournalEntryId, entry.Metadata.ActivityType, entry.Metadata.IdempotencyKey);
}

/// <summary>Positive historical acknowledgement, not a claim about current effective journal balances.</summary>
public sealed record TradeFillAcknowledgement(int Version, TradeFillPostingScopeIdentity Scope,
    Guid FillId, ExecutionFillOrigin Origin, string EventHash, long StoreSequence,
    DateTimeOffset AcceptedAt, DateTimeOffset AcknowledgedAt, IReadOnlyList<TradeFillConfirmedComponent> Components, string ReceiptHash)
{
    internal static TradeFillAcknowledgement Create(TradeFillPostingScopeIdentity scope, PendingTradeFillPosting pending,
        DateTimeOffset at, IReadOnlyList<TradeFillConfirmedComponent> components)
    {
        var fill = pending.TradeEvent;
        var receipt = new TradeFillAcknowledgement(1, scope, fill.FillId, fill.Origin!,
            Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(fill, ExecutionJsonContext.Default.TradeExecutedEvent)),
            pending.StoreSequence, pending.AcceptedAtUtc, at, components.OrderBy(c => c.JournalId).ToArray(), "");
        receipt = receipt with { ReceiptHash = receipt.Hash() };
        receipt.Validate(scope);
        if (!receipt.Origin.Matches(fill))
            throw new InvalidDataException("The completion receipt does not bind the admitted fill.");
        return receipt;
    }

    internal void Validate(TradeFillPostingScopeIdentity scope)
    {
        if (scope.Validate() != scope || Version != 1 || !Sha256Digest.IsWellFormed(ReceiptHash) || ReceiptHash != Hash() || Scope != scope || !scope.IsExact || FillId == Guid.Empty || Origin is null
            || string.IsNullOrWhiteSpace(Origin.ExecutionScope) || string.IsNullOrWhiteSpace(Origin.OrderId)
            || string.IsNullOrWhiteSpace(Origin.RunId) || string.IsNullOrWhiteSpace(Origin.StrategyId)
            || Origin.AccountId == Guid.Empty || Origin.AttemptId == Guid.Empty || !Sha256Digest.IsWellFormed(Origin.ReportHash)
            || !Sha256Digest.IsWellFormed(EventHash) || StoreSequence <= 0 || AcknowledgedAt < AcceptedAt
            || Components is null || Components.Count > 64 || Components.Any(c => c is null || c.JournalId == Guid.Empty)
            || Components.Select(c => c.JournalId).Distinct().Count() != Components.Count)
            throw new InvalidDataException("Invalid scoped completion receipt.");
    }

    private string Hash() => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
        this with { ReceiptHash = "" }, ExecutionJsonContext.Default.TradeFillAcknowledgement));

    internal bool SameOrigin(TradeFillAcknowledgement other) =>
        Scope == other.Scope && FillId == other.FillId && Origin == other.Origin && EventHash == other.EventHash
        && Components.SequenceEqual(other.Components);
}

/// <summary>Passive lookup published by the existing writer, never initializes a WAL or a posting service.</summary>
public sealed class TradeFillAcknowledgementView
{
    private WalTradeFillPostingStore? _owner;
    internal void Publish(WalTradeFillPostingStore owner) => Volatile.Write(ref _owner, owner);
    internal void Unpublish(WalTradeFillPostingStore owner) => Interlocked.CompareExchange(ref _owner, null, owner);

    public Task<TradeFillHandoffEvidence?> ReadAsync(Guid account, Guid book, IReadOnlyCollection<Guid> fills,
        CancellationToken ct = default) => Volatile.Read(ref _owner)?.ReadEvidenceAsync(account, book, fills, ct)
            ?? Task.FromResult<TradeFillHandoffEvidence?>(null);
}

/// <summary>Current retained posting evidence from a single initialized scope. Absence is not positive proof.</summary>
public sealed record TradeFillHandoffEvidence(TradeFillPostingScopeIdentity Scope,
    IReadOnlyList<PendingTradeFillPosting> Pending, IReadOnlyList<TradeFillAcknowledgement> Acknowledged);
