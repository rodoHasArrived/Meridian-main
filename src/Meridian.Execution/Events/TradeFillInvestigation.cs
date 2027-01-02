using System.Text.Json;
using Meridian.Execution.Serialization;
using Meridian.Storage.Ledger;

namespace Meridian.Execution.Events;

/// <summary>Passive handle. Resolving this service never resolves a publisher, store or grant.</summary>
public sealed class TradeFillInvestigation
{
    private WalTradeFillPostingStore? _store;

    private AtomicTradeFillHandoffFailureStore? _failures;

    internal void Attach(WalTradeFillPostingStore store) => Volatile.Write(ref _store, store);

    internal void Attach(AtomicTradeFillHandoffFailureStore failures) => Volatile.Write(ref _failures, failures);

    public async Task<TradeFillSnapshot?> CaptureAsync(Guid book, Guid account, string strategy, string run,
        IReadOnlyCollection<Guid> fills, CancellationToken ct)
    {
        if (Volatile.Read(ref _store) is not { } store)
            return null;
        var snapshot = await store.CaptureAsync(book, account, strategy, run, fills, ct).ConfigureAwait(false);
        if (snapshot is not null)
        {
            // A legacy WAL "posted" marker is not positive journal-component acknowledgement.
            var acknowledgedIds = snapshot.Rows.Where(pair => pair.Value.Stage == "Acknowledged"
                    && pair.Value.Fill.Origin is not null).Select(pair => pair.Key).ToArray();
            if (acknowledgedIds.Length > 0)
            {
                var evidence = await store.ReadEvidenceAsync(account, book, acknowledgedIds, ct, nonBlocking: true).ConfigureAwait(false);
                if (evidence?.Scope == snapshot.Scope)
                    snapshot.Acknowledgements = evidence.Acknowledged.ToDictionary(receipt => receipt.FillId);
            }
            if (Volatile.Read(ref _failures) is { } failures && failures.ScopeIdentity == snapshot.Scope)
                snapshot.PublisherHolds = await failures.ReadHoldIdsAsync(snapshot.Rows, ct).ConfigureAwait(false);
        }
        return snapshot;
    }
}

internal sealed record RetainedHandoff(TradeExecutedEvent Fill, string Stage, DateTimeOffset? LastAttempt);

public sealed class TradeFillSnapshot
{
    private readonly string _directory;
    internal TradeFillSnapshot(string directory, TradeFillPostingScopeIdentity scope,
        IReadOnlyDictionary<Guid, RetainedHandoff> rows, IReadOnlySet<Guid> conflicts)
        => (_directory, Scope, Rows, Conflicts) = (directory, scope, rows, conflicts);

    internal IReadOnlySet<Guid>? PublisherHolds { get; set; }
    internal IReadOnlyDictionary<Guid, TradeFillAcknowledgement> Acknowledgements { get; set; }
        = new Dictionary<Guid, TradeFillAcknowledgement>();
    public TradeFillPostingScopeIdentity Scope { get; }
    internal IReadOnlyDictionary<Guid, RetainedHandoff> Rows { get; }
    internal IReadOnlySet<Guid> Conflicts { get; }

    public bool SameEvidence(TradeFillSnapshot? other) => other != null && Scope == other.Scope
        && (PublisherHolds is null ? other.PublisherHolds is null :
            other.PublisherHolds != null && PublisherHolds.SetEquals(other.PublisherHolds))
        && Acknowledgements.Count == other.Acknowledgements.Count
        && Acknowledgements.All(p => other.Acknowledgements.TryGetValue(p.Key, out var receipt)
            && p.Value.ReceiptHash == receipt.ReceiptHash)
        && Conflicts.SetEquals(other.Conflicts) && Rows.Count == other.Rows.Count
        && Rows.All(p => other.Rows.TryGetValue(p.Key, out var row) && p.Value == row);

    internal async Task<PreparedFillAccountingIntent?> ReadIntentAsync(Guid fillId, CancellationToken ct)
    {
        if (Conflicts.Contains(fillId))
            return null;
        var path = Path.Combine(_directory, $"{fillId:N}.json");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        if (stream.Length is <= 0 or > 524288)
            return null;
        var intent = await JsonSerializer.DeserializeAsync(stream,
            FillAccountingJsonContext.Default.PreparedFillAccountingIntent, ct).ConfigureAwait(false);
        return intent is not null && TradeFillPostingScopeIdentity.FromContext(intent.Scope) == Scope
            && AutomatedTradeFillAccountingService.MatchesRetainedEvidence(intent, Rows.GetValueOrDefault(fillId)?.Fill)
            ? intent : null;
    }
}

public sealed partial class AutomatedTradeFillAccountingService
{
    internal static bool MatchesRetainedEvidence(PreparedFillAccountingIntent intent, TradeExecutedEvent? fill)
    {
        if (intent.Version != 2 || intent.Scope.AccountingProtocolVersion != 2 || !HasBoundFillEvidence(intent)
            || intent.ContentHash != IntentHash(intent with { ContentHash = "" }))
            return false;
        // Compaction removes completed events. The immutable intent still identifies a run journal,
        // but without the original event there is no acknowledgement or order-attempt proof.
        if (fill is null)
            return true;
        fill = fill.FreezeFees() with { OccurredAt = fill.OccurredAt.ToUniversalTime() };
        ValidateFill(fill, intent.Scope);
        return intent.FillHash == Hash(JsonSerializer.Serialize(fill, ExecutionJsonContext.Default.TradeExecutedEvent));
    }
}

public sealed partial class WalTradeFillPostingStore
{
    internal async Task<TradeFillSnapshot?> CaptureAsync(Guid book, Guid account, string strategy, string run,
        IReadOnlyCollection<Guid> fills, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (fills.Count is < 1 or > 50 || !ScopeIdentity.IsExact || ScopeIdentity.AccountingProtocolVersion != 2
            || ScopeIdentity.LedgerBookId != book || account == Guid.Empty || string.IsNullOrWhiteSpace(run)
            || string.IsNullOrWhiteSpace(strategy) || Volatile.Read(ref _disposeStarted) != 0)
            return null;
        lock (_initializationSync)
            if (_initializationTask?.IsCompletedSuccessfully != true)
                return null;

        if (!await _operationGate.WaitAsync(0, ct).ConfigureAwait(false))
            return null;
        try
        {
            if (Volatile.Read(ref _disposeStarted) != 0)
                return null;
            Dictionary<Guid, RetainedHandoff> rows = [];
            HashSet<Guid> conflicts = [];
            foreach (var id in fills)
            {
                var pending = _pending.GetValueOrDefault(id);
                var fill = pending?.TradeEvent ?? _posted.GetValueOrDefault(id);
                if (fill is null)
                    continue;
                if (fill.FillId != id || !Guid.TryParse(fill.FinancialAccountId, out var owner) || owner != account
                    || fill.StrategyId != strategy || fill.AccountingRunId != run || fill.RunId != run
                    || fill.SourceMode != "Synthetic" || pending != null && pending.PostingScope != PostingScope)
                {
                    conflicts.Add(id);
                    continue;
                }
                rows[id] = new(fill, pending is null ? "Acknowledged" :
                    pending.FailureCount > 0 ? "Failed" : "Pending", pending?.LastAttemptAtUtc);
            }
            return new(Path.Combine(_options.RootDirectory, "accounting-intents", _options.ScopeStorageKey),
                ScopeIdentity, rows, conflicts);
        }
        finally
        {
            _operationGate.Release();
        }
    }
}

public sealed partial class AtomicTradeFillHandoffFailureStore
{
    // The publisher atomically replaces this file. Never take its create-on-open scope lock.
    internal async Task<IReadOnlySet<Guid>?> ReadHoldIdsAsync(IReadOnlyDictionary<Guid, RetainedHandoff> rows, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(_options.SnapshotPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, true);
            if (stream.Length is <= 0 or > 1048576)
                return null;
            var snapshot = await JsonSerializer.DeserializeAsync(stream,
                ExecutionJsonContext.Default.TradeFillHandoffFailureSnapshot, ct).ConfigureAwait(false);
            if (snapshot?.Version != SnapshotVersion || snapshot.ScopeIdentity != ScopeIdentity
                || snapshot.PostingScope != PostingScope || snapshot.Pending is null)
                return null;
            HashSet<Guid> seen = [];
            foreach (var failure in snapshot.Pending)
                if (failure?.TradeEvent is not { } fill || fill.FillId == Guid.Empty || !seen.Add(fill.FillId))
                    return null;
            seen.IntersectWith(rows.Keys);
            return seen;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
