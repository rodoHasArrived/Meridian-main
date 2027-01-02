using System.Text.Json;
using Meridian.Execution.Serialization;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution.Events;

public sealed partial class WalTradeFillPostingStore
{
    private const int ReceiptSnapshotVersion = 3;
    private const int MaximumStagedAcknowledgements = 512;
    private const int MaximumReceiptBytes = 64 * 1024;
    private readonly Dictionary<Guid, TradeFillAcknowledgement> _stagedAcknowledgements = [];
    private bool _receiptFormat;
    public TradeFillAcknowledgementView? InvestigationView { private get; init; }

    // Use the existing, already durable scope directory. No per-fill directory creation or scan.
    private string ReceiptPath(Guid fill) => Path.Combine(_options.ScopeDirectory, $"ack-{fill:N}.json");

    private void StageAcknowledgement(TradeFillAcknowledgement receipt)
    {
        receipt.Validate(ScopeIdentity);
        if (_stagedAcknowledgements.TryGetValue(receipt.FillId, out var previous))
        {
            if (!previous.SameOrigin(receipt))
                throw new InvalidDataException("Conflicting acknowledgement receipts.");
            return;
        }
        if (_stagedAcknowledgements.Count >= MaximumStagedAcknowledgements)
            throw new InvalidDataException("Completion receipt staging limit exceeded.");
        _stagedAcknowledgements.Add(receipt.FillId, receipt);
    }

    // Called only by the initialized posting writer, after a positive WAL or snapshot commit.
    // The staged receipt in that authority remains until the immutable file and directory are synced.
    private async Task PublishAcknowledgementsAsync()
    {
        foreach (var receipt in _stagedAcknowledgements.Values.ToArray())
        {
            try
            {
                var path = ReceiptPath(receipt.FillId);
                var existing = await ReadReceiptAsync(receipt.FillId, CancellationToken.None).ConfigureAwait(false);
                if (existing is null)
                {
                    var json = JsonSerializer.Serialize(receipt, ExecutionJsonContext.Default.TradeFillAcknowledgement);
                    if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumReceiptBytes)
                        throw new InvalidDataException("Completion receipt exceeds size limit.");
                    await AtomicFileWriter.WriteAsync(path, json, CancellationToken.None).ConfigureAwait(false);
                }
                else if (!existing.SameOrigin(receipt))
                    throw new InvalidDataException("Completion receipt conflicts with earlier exact origin.");

                await AtomicFileWriter.SyncDirectoryOrThrowAsync(_options.ScopeDirectory, CancellationToken.None).ConfigureAwait(false);
                _stagedAcknowledgements.Remove(receipt.FillId);
            }
            catch (Exception ex)
            {
                // Keep the WAL/snapshot proof. Never clear it based on file existence alone.
                _logger.LogError(ex, "Could not publish scoped completion receipt for fill {FillId}", receipt.FillId);
            }
        }
    }

    private async Task<TradeFillAcknowledgement?> ReadReceiptAsync(Guid fill, CancellationToken ct)
    {
        var path = ReceiptPath(fill);
        if (!File.Exists(path))
            return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length > MaximumReceiptBytes)
            throw new InvalidDataException("Completion receipt exceeds size limit.");
        var receipt = await JsonSerializer.DeserializeAsync(stream, ExecutionJsonContext.Default.TradeFillAcknowledgement, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Empty completion receipt.");
        receipt.Validate(ScopeIdentity);
        if (receipt.FillId != fill)
            throw new InvalidDataException("Mismatched completion receipt identity.");
        return receipt;
    }

    internal async Task<TradeFillHandoffEvidence?> ReadEvidenceAsync(Guid account, Guid book, IReadOnlyCollection<Guid> fills,
        CancellationToken ct, bool nonBlocking = false)
    {
        if (account == Guid.Empty || book == Guid.Empty || ScopeIdentity.LedgerBookId != book
            || !ScopeIdentity.IsExact || fills.Count > 500 || Volatile.Read(ref _initializationTask)?.IsCompletedSuccessfully != true
            || Volatile.Read(ref _disposeStarted) != 0)
            return null;
        try
        {
            var keys = fills.Distinct().ToArray();
            Dictionary<Guid, PendingTradeFillPosting?> before;
            Dictionary<Guid, TradeFillAcknowledgement?> staged;
            long sequence;
            if (nonBlocking)
            {
                if (!await _operationGate.WaitAsync(0, ct).ConfigureAwait(false))
                    return null;
            }
            else
                await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposeStarted) != 0)
                    return null;
                sequence = _nextStoreSequence;
                before = keys.ToDictionary(fill => fill, fill => _pending.GetValueOrDefault(fill));
                staged = keys.ToDictionary(fill => fill, fill => _stagedAcknowledgements.GetValueOrDefault(fill));
            }
            finally { _operationGate.Release(); }

            var pending = new List<PendingTradeFillPosting>();
            var acknowledged = new List<TradeFillAcknowledgement>();
            foreach (var fill in keys)
            {
                ct.ThrowIfCancellationRequested();
                if (before[fill] is { } held)
                {
                    if (held.TradeEvent.Origin?.AccountId == account)
                        pending.Add(held);
                    continue;
                }
                var receipt = await ReadReceiptAsync(fill, ct).ConfigureAwait(false) ?? staged[fill];
                if (receipt?.Origin.AccountId == account)
                    acknowledged.Add(receipt);
            }

            // Do not hold the posting gate over filesystem I/O. A changed acceptance or pending
            // record during the read invalidates the observation rather than producing a mixed cut.
            if (nonBlocking)
            {
                if (!await _operationGate.WaitAsync(0, ct).ConfigureAwait(false))
                    return null;
            }
            else
                await _operationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (sequence != _nextStoreSequence || Volatile.Read(ref _disposeStarted) != 0
                    || keys.Any(fill => before[fill] != _pending.GetValueOrDefault(fill)))
                    return null;
                return new(ScopeIdentity, pending, acknowledged);
            }
            finally { _operationGate.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
