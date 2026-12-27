using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Execution.Serialization;
using Meridian.Storage.Archival;

namespace Meridian.Execution.Services;

/// <remarks>
/// <para>
/// A snapshot names the journal generation that continues it: the retained state is the snapshot
/// plus every entry of <c>{path}.journal-{generation}</c>. Each mutation is one line, fsynced
/// before the call returns. Compaction writes the whole state to a new generation:
/// </para>
/// <list type="number">
/// <item>create the next journal, holding only its header;</item>
/// <item>atomically replace the snapshot with one naming that journal (the commit point);</item>
/// <item>delete the journals of other generations.</item>
/// </list>
/// <para>
/// A crash before step 2 leaves the old snapshot with its complete journal, and an empty journal no
/// snapshot names. A crash after it leaves a superseded journal that load never replays. So no entry
/// is ever applied twice, and the current journal is never the one being removed.
/// </para>
/// <para>
/// A process never appends to a journal it did not create: the first mutation after opening, and the
/// first after any failed or unconfirmed write, compacts. A torn tail is therefore never extended.
/// </para>
/// </remarks>
public sealed partial class FileBrokerageOrderRecoveryStore
{
    // Snapshot version 3 adds the journal generation. Hosts that read only versions 1 and 2 refuse
    // it, rather than starting without the dispatches retained in the journal.
    private const int JournaledSnapshotVersion = 3;
    private const int JournalVersion = 1;
    private const int DefaultJournalEntryLimit = 1024;
    private const int LoadAttempts = 5;

    private readonly int _journalEntryLimit;
    private long _generation;
    private int _journalEntries;

    // Length of the journal this instance may append to; zero when the next mutation must compact.
    private long _journalLength;

    private string JournalPrefix => _path + ".journal-";

    private string JournalPath(long generation) =>
        JournalPrefix + generation.ToString(CultureInfo.InvariantCulture);

    private void LoadRetained()
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = ReadSnapshotText();
            try
            {
                RestoreSnapshot(snapshot);
                if (_generation > 0)
                    ReplayJournal();
                RefuseUnnamedEvidence();
                return;
            }
            catch (InvalidDataException) when (attempt < LoadAttempts
                && !string.Equals(snapshot, ReadSnapshotText(), StringComparison.Ordinal))
            {
                // The writing host compacted between reading the snapshot and its journal.
                _orders.Clear();
                _tombstones.Clear();
                _generation = 0;
                ScopeIdentity = null;
            }
        }
    }

    private string? ReadSnapshotText() => File.Exists(_path) ? File.ReadAllText(_path) : null;

    private void ReplayJournal()
    {
        var lines = ReadCommittedLines(JournalPath(_generation))
            ?? throw new InvalidDataException("The brokerage order recovery journal named by the snapshot is missing.");
        if (lines.Length == 0)
            throw new InvalidDataException("The brokerage order recovery journal has no header.");

        var header = Deserialize(lines[0], ExecutionJsonContext.Default.BrokerageOrderRecoveryJournalHeader);
        if (header.Version != JournalVersion || header.Generation != _generation
            || !string.Equals(header.GatewayId, GatewayId, StringComparison.Ordinal))
            throw new InvalidDataException("The brokerage order recovery journal belongs to a different gateway, generation or unsupported version.");

        for (var index = 1; index < lines.Length; index++)
        {
            var entry = Deserialize(lines[index], ExecutionJsonContext.Default.BrokerageOrderRecoveryJournalEntry);
            if (entry.Sequence != index || (entry.Order is null) == (entry.Tombstone is null))
                throw new InvalidDataException("The brokerage order recovery journal has a missing, repeated or empty entry.");

            if (entry.Order is { } order)
            {
                ValidateOrder(order);
                if (_tombstones.ContainsKey(order.State.OrderId))
                    throw new InvalidDataException("The brokerage order recovery journal reopens a compacted order identity.");
                _orders[order.State.OrderId] = order;
            }
            else
            {
                var tombstone = entry.Tombstone!;
                ValidateTombstone(tombstone);
                if (!_orders.Remove(tombstone.OrderId) || !_tombstones.TryAdd(tombstone.OrderId, tombstone))
                    throw new InvalidDataException("The brokerage order recovery journal compacts an order it does not retain.");
            }
        }
    }

    /// <summary>
    /// Entries are only ever added to a journal after the snapshot naming it is durable. A later
    /// journal holding any means the snapshot was lost or replaced by an older one.
    /// </summary>
    private void RefuseUnnamedEvidence()
    {
        foreach (var generation in JournalGenerations())
        {
            if (generation > _generation && ReadCommittedLines(JournalPath(generation)) is { Length: > 1 })
                throw new InvalidDataException("A brokerage order recovery journal holds order evidence that its snapshot does not include.");
        }
    }

    /// <summary>
    /// Terminated lines of a journal, or null when it does not exist. An unterminated final line is
    /// a mutation that never returned to its caller.
    /// </summary>
    private static string[]? ReadCommittedLines(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            var committed = content.GetBuffer().AsSpan(0, (int)content.Length);
            committed = committed[..(committed.LastIndexOf((byte)'\n') + 1)];
            return committed.IsEmpty ? [] : Encoding.UTF8.GetString(committed[..^1]).Split('\n');
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static T Deserialize<T>(string line, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(line, typeInfo)
                ?? throw new InvalidDataException("The brokerage order recovery journal contains an empty record.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The brokerage order recovery journal contains an unreadable record.", exception);
        }
    }

    /// <summary>Makes one mutation durable before the caller applies it in memory.</summary>
    private void Persist(RetainedBrokerageOrder? order, BrokerageOrderTombstone? tombstone)
    {
        if (TryAppendToJournal(new BrokerageOrderRecoveryJournalEntry(_journalEntries + 1, order, tombstone)))
            return;

        var orders = new Dictionary<string, RetainedBrokerageOrder>(_orders, StringComparer.Ordinal);
        var tombstones = new Dictionary<string, BrokerageOrderTombstone>(_tombstones, StringComparer.Ordinal);
        if (order is not null)
        {
            orders[order.State.OrderId] = order;
        }
        else if (tombstone is not null)
        {
            orders.Remove(tombstone.OrderId);
            tombstones[tombstone.OrderId] = tombstone;
        }

        Compact(orders.Values.ToArray(), tombstones.Values.ToArray());
    }

    /// <summary>
    /// False when the journal cannot take this entry and the state must be compacted instead. Throws
    /// when the append itself failed, so the mutation is not acknowledged.
    /// </summary>
    private bool TryAppendToJournal(BrokerageOrderRecoveryJournalEntry entry)
    {
        // Compacting once per max(limit, retained identities) entries keeps the amortized cost of a
        // mutation constant however many tombstones have accumulated.
        if (_journalLength == 0 || !File.Exists(_path)
            || _journalEntries >= Math.Max(_journalEntryLimit, _orders.Count + _tombstones.Count))
            return false;

        FileStream stream;
        try
        {
            stream = new FileStream(JournalPath(_generation), FileMode.Open, FileAccess.Write,
                FileShare.Read | FileShare.Delete, bufferSize: 1);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        using (stream)
        {
            if (stream.Length != _journalLength)
                return false;

            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                entry, ExecutionJsonContext.Default.BrokerageOrderRecoveryJournalEntry) + '\n');
            var committed = _journalLength;
            _journalLength = 0;
            try
            {
                stream.Position = committed;
                stream.Write(line);
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                try
                {
                    stream.SetLength(committed);
                }
                catch (Exception)
                {
                    // Report the original failure. The next mutation abandons this journal.
                }

                throw;
            }

            _journalLength = committed + line.Length;
            _journalEntries++;
            return true;
        }
    }

    private void Compact(RetainedBrokerageOrder[] orders, BrokerageOrderTombstone[] tombstones)
    {
        _journalLength = 0;
        // Never reuse a generation present on disk, whichever attempt left it there.
        var generation = JournalGenerations().Append(_generation).Max() + 1;
        var header = JsonSerializer.Serialize(new BrokerageOrderRecoveryJournalHeader(JournalVersion, GatewayId, generation),
            ExecutionJsonContext.Default.BrokerageOrderRecoveryJournalHeader) + '\n';
        AtomicFileWriter.Write(JournalPath(generation), header);
        AtomicFileWriter.Write(_path, JsonSerializer.Serialize(
            new BrokerageOrderRecoverySnapshot(JournaledSnapshotVersion, GatewayId, orders, ScopeIdentity, tombstones, generation),
            ExecutionJsonContext.Default.BrokerageOrderRecoverySnapshot));
        _generation = generation;

        // AtomicFileWriter does not report a directory it could not fsync. Until both renames are
        // confirmed, later mutations must not depend on them: keep compacting, and delete nothing.
        if (AtomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetDirectoryName(_path)!).Exception is not null)
            return;

        _journalEntries = 0;
        _journalLength = Encoding.UTF8.GetByteCount(header);
        foreach (var other in JournalGenerations().Where(other => other != generation))
        {
            try
            {
                File.Delete(JournalPath(other));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Superseded journals are never replayed; the next compaction retries.
            }
        }
    }

    private long[] JournalGenerations()
    {
        var directory = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(directory))
            return [];

        var prefix = Path.GetFileName(JournalPrefix);
        return Directory.EnumerateFiles(directory)
            .Select(file => Path.GetFileName(file))
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => long.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
                ? generation : 0)
            .Where(static generation => generation > 0)
            .ToArray();
    }
}

internal sealed record BrokerageOrderRecoveryJournalHeader(int Version, string GatewayId, long Generation);

/// <summary>One retained mutation: the full state of an order, or the tombstone replacing it.</summary>
internal sealed record BrokerageOrderRecoveryJournalEntry(
    int Sequence, RetainedBrokerageOrder? Order, BrokerageOrderTombstone? Tombstone);
