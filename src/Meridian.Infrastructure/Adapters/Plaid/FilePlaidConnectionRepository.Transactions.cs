using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Plaid;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class FilePlaidConnectionRepository
{
    // The previous digest links completed updates without growing connections.json or rewriting history.
    private sealed record RetainedWindow(string ItemId, string? PreviousCompletedDigest, PlaidTransactionSyncWindow Window);
    private sealed record WindowPointer(string Digest, string NextCursor);

    public async Task<PlaidTransactionSyncWindow?> GetPendingTransactionsAsync(string itemId, CancellationToken ct = default)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        var item = RequireItem(state, itemId);
        if (!state.PendingTransactions.TryGetValue(itemId, out var pending))
            return null;

        if (!Sha256Digest.IsCanonical(pending.Digest))
            throw new InvalidDataException("The retained Plaid update reference is malformed.");
        var content = await File.ReadAllBytesAsync(GetWindowPath(pending.Digest), ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(Sha256Digest.Compute(content), pending.Digest))
            throw new InvalidDataException("Retained Plaid update failed digest verification.");

        var retained = JsonSerializer.Deserialize<RetainedWindow>(content, JsonOptions);
        if (retained?.Window is null || retained.ItemId != item.ItemId ||
            retained.Window.StartCursor != item.TransactionsCursor || retained.Window.NextCursor != pending.NextCursor)
            throw new InvalidDataException("Retained Plaid update does not match the item checkpoint.");
        return retained.Window;
    }

    public async Task StageTransactionsAsync(string itemId, string? expectedCursor, PlaidTransactionSyncWindow window, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.StartCursor != expectedCursor || string.IsNullOrWhiteSpace(window.NextCursor) ||
            window.Pages.Count == 0 || window.Pages[^1].HasMore || window.Pages[^1].NextCursor != window.NextCursor)
            throw new InvalidOperationException("Only a complete Plaid update matching the starting checkpoint can be staged.");

        // The item lease is held by the calling workflow. Write immutable evidence first. A crash
        // before the atomic pointer publication leaves an unreferenced file and no financial writes.
        var snapshot = await ReadStateAsync(ct).ConfigureAwait(false);
        var item = RequireCursor(snapshot, itemId, expectedCursor);
        snapshot.CompletedTransactions.TryGetValue(itemId, out var previous);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new RetainedWindow(item.ItemId, previous, window), JsonOptions);
        var digest = Sha256Digest.Compute(bytes);
        var path = GetWindowPath(digest);
        const UnixFileMode ownerAccess = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (!OperatingSystem.IsWindows())
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory, ownerAccess | UnixFileMode.UserExecute);
            File.SetUnixFileMode(directory, ownerAccess | UnixFileMode.UserExecute);
        }
        if (File.Exists(path))
        {
            var existing = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (!bytes.AsSpan().SequenceEqual(existing))
                throw new InvalidDataException("An existing Plaid update has different evidence under the same digest.");
        }
        else
        {
            await _atomicFileWriter.WriteAsync(path, bytes, ct).ConfigureAwait(false);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, ownerAccess);

        await MutateStateAsync(state =>
        {
            var current = RequireCursor(state, itemId, expectedCursor);
            if (state.CompletedTransactions.GetValueOrDefault(itemId) != previous ||
                state.PendingTransactions.TryGetValue(itemId, out var pending) && pending.Digest != digest)
                throw new InvalidOperationException("A different Plaid update has already been retained. Reload the item.");
            state.PendingTransactions[itemId] = new WindowPointer(digest, window.NextCursor);
            state.Items[itemId] = current with { TransactionsSyncIncomplete = true };
        }, ct).ConfigureAwait(false);
    }

    public Task CommitTransactionSyncAsync(string itemId, string? expectedCursor, string? nextCursor, DateTimeOffset syncedAt, CancellationToken ct = default)
        => MutateStateAsync(state =>
        {
            var item = RequireCursor(state, itemId, expectedCursor);
            if (state.PendingTransactions.TryGetValue(itemId, out var pending))
            {
                if (pending.NextCursor != nextCursor)
                    throw new InvalidOperationException("The supplied Plaid cursor does not identify the staged update.");
                state.CompletedTransactions[itemId] = pending.Digest;
                state.PendingTransactions.Remove(itemId);
            }
            else if (string.IsNullOrWhiteSpace(nextCursor) || expectedCursor != nextCursor)
            {
                throw new InvalidOperationException("Only an unchanged nonempty Plaid cursor can complete without staged evidence.");
            }
            state.Items[itemId] = item with
            {
                TransactionsCursor = nextCursor,
                LastSyncedAt = syncedAt,
                TransactionsSyncIncomplete = false
            };
        }, ct);

    /// <summary>Read the full, digest-verified chain backwards while the caller holds the item lease.</summary>
    public async Task<IReadOnlyList<PlaidTransactionSyncWindow>> ReadCompletedWindowsAsync(string itemId, CancellationToken ct)
    {
        var state = await ReadStateAsync(ct).ConfigureAwait(false);
        var item = RequireItem(state, itemId);
        var cursor = item.TransactionsCursor;
        var result = new List<PlaidTransactionSyncWindow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var digest = state.CompletedTransactions.GetValueOrDefault(itemId);
        while (digest is not null)
        {
            if (!Sha256Digest.IsCanonical(digest) || !seen.Add(digest))
                throw new InvalidDataException("Invalid legacy transaction history.");
            var content = await File.ReadAllBytesAsync(GetWindowPath(digest), ct).ConfigureAwait(false);
            if (!Sha256Digest.FixedEquals(Sha256Digest.Compute(content), digest))
                throw new InvalidDataException("Legacy transaction evidence failed verification.");
            var retained = JsonSerializer.Deserialize<RetainedWindow>(content, JsonOptions);
            if (retained?.ItemId != itemId || retained.Window is not { } window || window.NextCursor != cursor ||
                string.IsNullOrWhiteSpace(cursor) || window.Pages.Count == 0 || window.Pages[^1].NextCursor != cursor ||
                window.Pages.Where((p, index) => p.HasMore != (index < window.Pages.Count - 1) ||
                    string.IsNullOrWhiteSpace(p.NextCursor) || p.InvalidRecords.Count > 0).Any())
                throw new InvalidDataException("Legacy transaction evidence is incomplete.");
            result.Add(window);
            cursor = window.StartCursor;
            digest = retained.PreviousCompletedDigest;
        }
        result.Reverse();
        return result;
    }

    private string GetWindowPath(string digest) => Path.Combine(_directory, "transaction-windows", digest + ".json");
}
