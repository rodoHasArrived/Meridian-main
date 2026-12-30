using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Meridian.Core.Logging;
using Meridian.Core.Serialization;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Serilog;

namespace Meridian.Application.Pipeline;

/// <summary>
/// Persistent deduplication ledger that survives restarts.
/// Uses a JSONL-backed rolling log with in-memory bloom-filter-like cache.
/// Keyed by (provider, symbol, eventIdentity) with configurable TTL.
/// </summary>
/// <remarks>
/// Persisted entries are versioned. Legacy lines without a <c>"v"</c> field are version 1:
/// recorded before sink durability was confirmed, valid for live-ingress suppression only and
/// untrusted during WAL recovery. Lines with <c>"v":2</c> are written exclusively by
/// <see cref="CommitDurableAsync"/> after the caller's primary sink flushed, so they may
/// suppress WAL replay. Pending reservations are memory-only and are never persisted;
/// compaction rewrites committed entries preserving their version and never upgrades
/// legacy trust implicitly.
/// </remarks>
public sealed class PersistentDedupLedger : IDedupStore, IAsyncDisposable
{
    /// <summary>Entry recorded without sink-durability confirmation (legacy live-ingress trust).</summary>
    internal const byte EntryVersionLegacy = 1;

    /// <summary>Entry recorded after the primary sink flushed (trusted during WAL recovery).</summary>
    internal const byte EntryVersionSinkDurable = 2;

    private readonly ILogger _log = LoggingSetup.ForContext<PersistentDedupLedger>();
    private readonly string _ledgerDirectory;
    private readonly string _ledgerPath;
    private readonly string? _legacyLedgerDirectory;
    private readonly TimeSpan _entryTtl;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxInMemoryEntries;

    // Committed identities: 128 bits of the composite key's SHA-256 → (last-seen timestamp, persisted
    // entry version). One is kept for every event of the last TTL, so the readable key stays in the file.
    private readonly ConcurrentDictionary<UInt128, DedupCacheEntry> _cache = new();

    // Pending reservations: composite key → process-local claim token. Never persisted —
    // a crash discards all pending claims so their WAL records replay at-least-once.
    private readonly ConcurrentDictionary<string, long> _pendingReservations = new(StringComparer.Ordinal);
    private long _reservationTokenSequence;

    // Cache for key prefixes keyed by (source, symbol, type) — computed once per unique combination
    // to avoid repeated string interpolation on the hot path.
    private readonly Lock _prefixCacheLock = new();
    private readonly Dictionary<(string?, string?, MarketEventType), string> _prefixCache = new(capacity: 64);
    private readonly ConditionalWeakTable<MarketEvent, CachedKeyBox> _eventKeyCache = new();
    private readonly Lock _benchmarkKeyLock = new();
    private readonly Dictionary<MarketEvent, UInt128> _benchmarkEventKeyCache = new(ReferenceEqualityComparer.Instance);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private StreamWriter? _writer;

    // Whether this process has fsynced the ledger directory since it last could have changed the
    // ledger's directory entry (first creation or a compaction rename). Written under _writeLock.
    private bool _ledgerDirectoryEntrySynced;

    /// <summary>
    /// Forces flushed ledger bytes to stable storage. Commits of durability-confirmed entries are
    /// only published after this returns. Replaceable by tests to inject failures or record ordering.
    /// </summary>
    internal Action<FileStream> FlushToDisk { get; set; } = static stream => stream.Flush(flushToDisk: true);

    /// <summary>
    /// Fsyncs the ledger directory so a newly created or renamed ledger file survives power loss.
    /// Replaceable by tests to inject failures or record ordering.
    /// </summary>
    internal Func<string, CancellationToken, Task> SyncLedgerDirectory { get; set; } = AtomicFileWriter.SyncDirectoryOrThrowAsync;

    // Automatic compaction. Every admitted identity appends a line, so without compaction the
    // file grows for the life of the deployment and each startup re-reads all of it. The fields
    // below are only written while holding _writeLock (or before the ledger is shared).
    private readonly int _compactionMinLines;
    private long _diskLineCount;
    private long _compactionDueAtLineCount;
    private bool _autoCompactionEnabled;

    // One rewrite at a time. It reads the file without _writeLock and holds that lock only to note where
    // the file ends and to put the rewritten file in place, so commits do not wait for it.
    private readonly SemaphoreSlim _compactionGate = new(1, 1);
    private readonly CancellationTokenSource _disposing = new();
    private Task _automaticCompaction = Task.CompletedTask;
    private const int MaxCatchUpPasses = 8;
    private const int CaughtUpBytes = 64 * 1024;

    private long _totalChecked;
    private long _totalDuplicates;
    private static int _hashPathWarmed;

    // Background eviction timer — avoids scanning the full cache on the hot path.
    private readonly ITimer _evictionTimer;

    /// <summary>Default number of ledger lines below which the file is never compacted.</summary>
    internal const int DefaultCompactionMinLines = 100_000;

    /// <summary>Full path of the ledger file this instance reads and appends.</summary>
    internal string LedgerPath => _ledgerPath;

    /// <summary>Lines currently in the ledger file, as far as this instance has read or written it.</summary>
    internal long DiskLineCount => Interlocked.Read(ref _diskLineCount);

    /// <summary>
    /// Total events checked for duplicates.
    /// </summary>
    public long TotalChecked => Interlocked.Read(ref _totalChecked);

    /// <summary>
    /// Total deliveries suppressed by a committed ledger entry. Unresolved pending claims are
    /// deferrals, not detections, and are never counted here.
    /// </summary>
    public long TotalDuplicates => Interlocked.Read(ref _totalDuplicates);

    public PersistentDedupLedger(
        string ledgerDirectory,
        TimeSpan? entryTtl = null,
        int maxInMemoryEntries = 500_000,
        int compactionMinLines = DefaultCompactionMinLines,
        TimeProvider? timeProvider = null,
        string? legacyLedgerDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(compactionMinLines);
        _ledgerDirectory = ledgerDirectory;
        _ledgerPath = Path.Combine(ledgerDirectory, "dedup_ledger.jsonl");
        _entryTtl = entryTtl ?? TimeSpan.FromHours(24);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxInMemoryEntries = maxInMemoryEntries;
        _compactionMinLines = compactionMinLines;
        _legacyLedgerDirectory = legacyLedgerDirectory;
        Directory.CreateDirectory(ledgerDirectory);
        WarmHashPath();
        WarmPrefixCache();

        // Run eviction every 30 seconds in the background to avoid blocking the hot path.
        _evictionTimer = _timeProvider.CreateTimer(_ => EvictExpiredBackground(), null,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private static void WarmHashPath()
    {
        // Each constructor thread primes its own provider before the once-per-process warmup.
        Span<byte> hash = stackalloc byte[32];
        Sha256Digest.ComputeBytes(ReadOnlySpan<byte>.Empty, hash);

        if (Interlocked.Exchange(ref _hashPathWarmed, 1) != 0)
        {
            return;
        }

        _ = Convert.ToHexStringLower(hash[..16]);
        _ = CreateTradeKey(
            "warm:AAPL:Trade:",
            new Meridian.Contracts.Domain.Models.Trade(
                DateTimeOffset.UnixEpoch,
                "AAPL",
                1m,
                1,
                AggressorSide.Buy,
                1,
                "WARM",
                "XNAS"));
        _ = CreatePrefix("WARM", "AAPL", MarketEventType.Trade);
    }

    private void WarmPrefixCache()
    {
        lock (_prefixCacheLock)
        {
            _prefixCache[(string.Empty, string.Empty, MarketEventType.Trade)] = "::Trade:";
        }
    }

    /// <summary>
    /// Loads persisted dedup state from disk on startup.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var cutoff = _timeProvider.GetUtcNow().Ticks - _entryTtl.Ticks;
        var loadedCleanly = true;
        _diskLineCount = 0;
        AdoptLegacyLedger();

        if (File.Exists(_ledgerPath))
        {
            var loaded = 0;
            var expired = 0;
            try
            {
                using var reader = new StreamReader(_ledgerPath);
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    LoadLedgerLine(line, cutoff, ref loaded, ref expired);
                }
            }
            catch (Exception ex)
            {
                loadedCleanly = false;
                _log.Warning(ex, "Error loading dedup ledger from {Path}, starting fresh", _ledgerPath);
            }

            _log.Information("Loaded {LoadedCount} dedup entries from disk ({ExpiredCount} expired)", loaded, expired);
        }

        EnableAutoCompactionAfterLoad(loadedCleanly);

        // Defer opening the append writer until the first real write. This lets
        // read-only runtime graphs initialize against the same ledger file
        // without taking an exclusive write handle during startup.
    }

    /// <summary>
    /// Synchronous counterpart of <see cref="InitializeAsync"/> for composition code that cannot
    /// await, such as a dependency-injection factory. It reads the ledger with synchronous file
    /// I/O instead of blocking on the asynchronous load. Loads exactly the same state.
    /// </summary>
    public void Initialize()
    {
        var cutoff = _timeProvider.GetUtcNow().Ticks - _entryTtl.Ticks;
        var loadedCleanly = true;
        _diskLineCount = 0;
        AdoptLegacyLedger();

        if (File.Exists(_ledgerPath))
        {
            var loaded = 0;
            var expired = 0;
            try
            {
                using var reader = new StreamReader(_ledgerPath);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    LoadLedgerLine(line, cutoff, ref loaded, ref expired);
                }
            }
            catch (Exception ex)
            {
                loadedCleanly = false;
                _log.Warning(ex, "Error loading dedup ledger from {Path}, starting fresh", _ledgerPath);
            }

            _log.Information("Loaded {LoadedCount} dedup entries from disk ({ExpiredCount} expired)", loaded, expired);
        }

        EnableAutoCompactionAfterLoad(loadedCleanly);
    }

    /// <summary>
    /// Moves a ledger left in the shared pre-workload directory into this ledger's directory, once,
    /// before the first load. Skipped when this directory already has a ledger. The rename is
    /// atomic, so two adopters racing cannot both take it or tear it.
    /// </summary>
    private void AdoptLegacyLedger()
    {
        if (string.IsNullOrWhiteSpace(_legacyLedgerDirectory) || File.Exists(_ledgerPath))
            return;

        var legacyPath = Path.Combine(_legacyLedgerDirectory, Path.GetFileName(_ledgerPath));
        if (string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(_ledgerPath), StringComparison.Ordinal) ||
            !File.Exists(legacyPath))
        {
            return;
        }

        try
        {
            File.Move(legacyPath, _ledgerPath, overwrite: false);
        }
        catch (IOException ex) when (File.Exists(_ledgerPath) || !File.Exists(legacyPath))
        {
            // Another adopter won the rename; load whatever it moved.
            _log.Debug(ex, "Legacy dedup ledger {LegacyPath} was adopted concurrently", legacyPath);
            return;
        }

        // The SyncDirectoryAsync helper completes synchronously; this load path cannot await.
        AtomicFileWriter.SyncDirectoryOrThrowAsync(_ledgerDirectory).GetAwaiter().GetResult();
        AtomicFileWriter.SyncDirectoryOrThrowAsync(_legacyLedgerDirectory).GetAwaiter().GetResult();
        _log.Information("Adopted legacy dedup ledger {LegacyPath} into {LedgerPath}", legacyPath, _ledgerPath);
    }

    /// <summary>
    /// Arms automatic compaction once the ledger file has been read in full. Compaction rewrites
    /// the file from the in-memory cache, so it is only safe when the cache holds everything the
    /// file does: an instance that never loaded, or whose load failed part-way, never compacts.
    /// </summary>
    private void EnableAutoCompactionAfterLoad(bool loadedCleanly)
    {
        _autoCompactionEnabled = loadedCleanly;
        _compactionDueAtLineCount = NextCompactionDueAt(liveLineCount: _cache.Count);
    }

    // Compact again once the file holds twice the lines the last rewrite kept, so the rewrite
    // cost stays proportional to the lines appended since, and never below the minimum.
    private long NextCompactionDueAt(long liveLineCount)
        => Math.Max(_compactionMinLines, 2 * liveLineCount);

    /// <summary>Applies one persisted ledger line to the cache; malformed lines are skipped.</summary>
    private void LoadLedgerLine(string line, long cutoff, ref int loaded, ref int expired)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        _diskLineCount++;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var key = root.GetProperty("k").GetString();
            var ticks = root.GetProperty("t").GetInt64();
            // Legacy lines carry no "v" field and load as version 1 (untrusted for
            // WAL recovery). Versions are clamped into the byte range defensively.
            var version = EntryVersionLegacy;
            if (root.TryGetProperty("v", out var versionElement) &&
                versionElement.TryGetInt32(out var parsedVersion) &&
                parsedVersion > EntryVersionLegacy)
            {
                version = parsedVersion >= byte.MaxValue ? byte.MaxValue : (byte)parsedVersion;
            }

            if (key != null && ticks > cutoff)
            {
                // Later lines refresh the timestamp, but a durability confirmation is
                // never retracted by a later legacy sighting of the same identity.
                var hash = HashKey(key);
                if (_cache.TryGetValue(hash, out var existing) && existing.Version > version)
                {
                    version = existing.Version;
                }

                _cache[hash] = new DedupCacheEntry(ticks, version);
                loaded++;
            }
            else
            {
                expired++;
            }
        }
        catch
        {
            // Skip malformed lines
        }
    }

    /// <summary>
    /// Checks whether an event is a duplicate and records it if new.
    /// Returns true if the event is a DUPLICATE (should be skipped).
    /// </summary>
    /// <remarks>
    /// Legacy admission check: a miss eagerly records a version-1 entry, i.e. without
    /// sink-durability confirmation, so it must not be used as a durability signal.
    /// A miss is admitted through the same per-key pending claim the reservation path uses, so
    /// the committed-state check and the legacy record are atomic with respect to concurrent
    /// <see cref="TryReserveAsync"/> callers. An identity held by an in-flight reservation is
    /// awaited (honouring <paramref name="ct"/>) until the claim commits or releases, never
    /// reported as a duplicate while only a memory-resident claim exists.
    /// Durable persistence paths use <see cref="TryReserveAsync"/> + <see cref="CommitDurableAsync"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public async ValueTask<bool> IsDuplicateAsync(MarketEvent evt, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _totalChecked);

        var (key, hash) = GetCachedOrComputeEventKey(evt);

        // Check cache first
        if (_cache.TryGetValue(hash, out var existing) &&
            _timeProvider.GetUtcNow().Ticks - existing.Ticks < _entryTtl.Ticks)
        {
            Interlocked.Increment(ref _totalDuplicates);
            return true;
        }

        // A miss is admitted through the same per-key pending slot the reservation path uses,
        // so the committed-state check and the legacy record are atomic with respect to
        // concurrent TryReserveAsync callers — two callers can never both admit one identity.
        // While the slot is held elsewhere its claim proves nothing durable (the holder may
        // still fail and release), so wait for it to resolve: a commit surfaces here as a
        // durable duplicate, a release lets this caller claim the slot and record the identity.
        var token = Interlocked.Increment(ref _reservationTokenSequence);
        while (!_pendingReservations.TryAdd(key, token))
        {
            await Task.Delay(10, ct).ConfigureAwait(false);

            if (_cache.TryGetValue(hash, out existing) &&
                _timeProvider.GetUtcNow().Ticks - existing.Ticks < _entryTtl.Ticks)
            {
                Interlocked.Increment(ref _totalDuplicates);
                return true;
            }
        }

        try
        {
            // Double-check after acquiring the slot: a concurrent commit may have published the
            // identity between the cache read above and the TryAdd (commits publish the cache
            // entry before releasing their pending token, so it is guaranteed visible here).
            var nowTicks = _timeProvider.GetUtcNow().Ticks;
            if (_cache.TryGetValue(hash, out existing) && nowTicks - existing.Ticks < _entryTtl.Ticks)
            {
                Interlocked.Increment(ref _totalDuplicates);
                return true;
            }

            // Not a duplicate — record it as a legacy (durability-unconfirmed) identity. Any
            // entry already cached here is necessarily expired: a fresh entry of either
            // version returned above, and no commit can publish while this caller holds the
            // pending slot. An expired durability confirmation must not survive the refresh —
            // past the TTL the key may describe a different logical occurrence, and the old
            // sink write proves nothing about this newly admitted one, so trust resets to
            // version 1 and WAL recovery replays it until a sink flush re-confirms it.
            var hadPrevious = _cache.TryGetValue(hash, out var previous);
            _cache[hash] = new DedupCacheEntry(nowTicks, EntryVersionLegacy);
            var ledgerLine = CreateLedgerLine(key, nowTicks, EntryVersionLegacy);

            // Persist to disk (serialized). If the ledger write is cancelled or fails, the cache
            // entry is rolled back: leaving it would make every retry of this event look like a
            // duplicate and drop it, although nothing durable recorded it. The pending slot is
            // still held, so no concurrent commit can have replaced the entry meanwhile.
            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await EnsureWriterInitializedAsync(ct).ConfigureAwait(false);
                    await _writer!.WriteLineAsync(ledgerLine.AsMemory(), ct).ConfigureAwait(false);
                    _diskLineCount++;
                    StartCompactionIfDue();
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                // A rewrite copies only lines that are in the file, so it cannot record this admission.
                if (hadPrevious)
                    _cache[hash] = previous;
                else
                    _cache.TryRemove(hash, out _);

                throw;
            }

            return false;
        }
        finally
        {
            ReleaseCore(key, token);
        }
    }

    /// <inheritdoc />
    public ValueTask<DedupReservationResult> TryReserveAsync(
        MarketEvent evt,
        DedupLookupScope scope,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _totalChecked);

        var (key, hash) = GetCachedOrComputeEventKey(evt);
        var nowTicks = _timeProvider.GetUtcNow().Ticks;

        if (_cache.TryGetValue(hash, out var existing) && nowTicks - existing.Ticks < _entryTtl.Ticks)
        {
            // Committed entries suppress live ingress at any version. WAL recovery trusts only
            // an exact durability confirmation: legacy identities — and unknown future
            // versions — are replayed rather than trusted.
            if (scope == DedupLookupScope.LiveIngress || existing.Version == EntryVersionSinkDurable)
            {
                Interlocked.Increment(ref _totalDuplicates);
                return ValueTask.FromResult(
                    new DedupReservationResult(DedupReservationStatus.Duplicate, default));
            }
        }

        var token = Interlocked.Increment(ref _reservationTokenSequence);
        if (!_pendingReservations.TryAdd(key, token))
        {
            // Not counted as a duplicate: a pending claim is an unresolved deferral, and a
            // caller waiting on it re-polls this path many times for one delivery. Only a
            // committed-entry suppression is a detection; callers that suppress on their own
            // batch-local claims track that in their own counters.
            // Carry the identity key (with no token) so callers such as WAL recovery can tell
            // whether the in-flight claim is one they hold themselves or an external one.
            return ValueTask.FromResult(new DedupReservationResult(
                DedupReservationStatus.PendingElsewhere,
                new DedupReservation(key, 0)));
        }

        // Double-check after acquiring the pending slot: a concurrent commit may have published
        // this identity between the cache read above and the TryAdd. Commits publish the cache
        // entry BEFORE releasing their pending token, so once the slot was free the confirmation
        // is guaranteed visible here — a reservation can never be granted for an identity that
        // is already durability-confirmed in the requested scope.
        if (_cache.TryGetValue(hash, out existing) && nowTicks - existing.Ticks < _entryTtl.Ticks &&
            (scope == DedupLookupScope.LiveIngress || existing.Version == EntryVersionSinkDurable))
        {
            ReleaseCore(key, token);
            Interlocked.Increment(ref _totalDuplicates);
            return ValueTask.FromResult(
                new DedupReservationResult(DedupReservationStatus.Duplicate, default));
        }

        return ValueTask.FromResult(new DedupReservationResult(
            DedupReservationStatus.Reserved,
            new DedupReservation(key, token)));
    }

    /// <inheritdoc />
    public async Task CommitDurableAsync(
        IReadOnlyList<DedupReservation> reservations,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        if (reservations.Count == 0)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureWriterInitializedAsync(ct).ConfigureAwait(false);
            var nowTicks = _timeProvider.GetUtcNow().Ticks;

            // Stage 1: append a durability-confirmed line for every reservation that is still
            // held by its token, remembering which ones qualified. Nothing in memory changes
            // yet, so a failure here (or in the flush below) leaves the pending claims intact
            // and the commit can simply be retried; a repeated line is harmless because loads
            // are last-write-wins.
            var validatedIndexes = new List<int>(reservations.Count);
            for (var i = 0; i < reservations.Count; i++)
            {
                var reservation = reservations[i];
                if (!IsReservationHeld(reservation))
                {
                    _log.Error(
                        "Dedup commit skipped reservation for key {Key}: its token is no longer held. The identity stays uncommitted and the event remains replayable",
                        reservation.Key);
                    continue;
                }

                var line = CreateLedgerLine(reservation.Key, nowTicks, EntryVersionSinkDurable);
                await _writer!.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
                _diskLineCount++;
                validatedIndexes.Add(i);
            }

            // Stage 2: make the committed identities durable before publishing them. The
            // StreamWriter flush only reaches the OS page cache, which a power loss discards;
            // WAL recovery trusts these version-2 lines to suppress replay, so they must be
            // fsynced (and the file's directory entry made durable) before stage 3 runs.
            await _writer!.FlushAsync(ct).ConfigureAwait(false);
            FlushToDisk((FileStream)_writer.BaseStream);
            if (!_ledgerDirectoryEntrySynced)
            {
                await SyncLedgerDirectory(_ledgerDirectory, ct).ConfigureAwait(false);
                _ledgerDirectoryEntrySynced = true;
            }

            // Stage 3: post-durability bookkeeping. Publish each committed entry BEFORE dropping
            // its pending claim: a concurrent TryReserveAsync that wins the freed slot re-checks
            // the cache after its TryAdd, so this ordering guarantees it observes the
            // durability confirmation instead of re-claiming an already-committed identity.
            // The cache write is unconditional for validated entries — their line is durably
            // flushed — while the release stays token-checked.
            foreach (var index in validatedIndexes)
            {
                var reservation = reservations[index];
                _cache[HashKey(reservation.Key)] = new DedupCacheEntry(nowTicks, EntryVersionSinkDurable);
                ReleaseCore(reservation.Key, reservation.Token);
            }

            // The commit is complete; compaction neither delays nor fails it.
            StartCompactionIfDue();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public bool Release(in DedupReservation reservation)
    {
        return reservation.IsHeld && ReleaseCore(reservation.Key, reservation.Token);
    }

    private bool IsReservationHeld(in DedupReservation reservation)
    {
        return reservation.IsHeld &&
               _pendingReservations.TryGetValue(reservation.Key, out var heldToken) &&
               heldToken == reservation.Token;
    }

    private bool ReleaseCore(string key, long token)
    {
        // Atomic compare-and-remove: only the exact (key, token) pair is removed, so a stale
        // token can never release a newer holder's claim.
        return _pendingReservations.TryRemove(new KeyValuePair<string, long>(key, token));
    }

    private Task EnsureWriterInitializedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_writer != null)
        {
            return Task.CompletedTask;
        }

        var fs = new FileStream(_ledgerPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        _writer = new StreamWriter(fs, Encoding.UTF8, 4096, leaveOpen: false) { AutoFlush = false };
        return Task.CompletedTask;
    }

    /// <summary>
    /// Computes a deterministic identity key for an event based on its type.
    /// Uses provider-specific trade IDs when available, otherwise hashes
    /// the semantic identity fields per event type.
    /// </summary>
    /// <remarks>
    /// Trade, quote, book snapshot, integrity and bar payloads have explicit identities. Other payloads
    /// use sequence identity, which suppresses replays that retain the original sequence, or,
    /// when the event carries no sequence, timestamp identity.
    /// </remarks>
    private string ComputeEventKey(MarketEvent evt)
    {
        // Key structure: {Source}:{EffectiveSymbol}:{Type}:{identity}
        // Uses EffectiveSymbol (CanonicalSymbol ?? Symbol) for consistent dedup across symbol mappings.
        // Prefix is cached per (source, symbol, type) to avoid re-allocating on every event.
        var cacheKey = (evt.Source, evt.EffectiveSymbol, evt.Type);
        string? prefix;
        lock (_prefixCacheLock)
        {
            if (!_prefixCache.TryGetValue(cacheKey, out prefix))
            {
                prefix = CreatePrefix(cacheKey.Item1, cacheKey.Item2, cacheKey.Item3);
                _prefixCache[cacheKey] = prefix;
            }
        }

        var resolvedPrefix = prefix!;

        // Each versioned backfill batch retains its own exact stored row population. A
        // provider sequence, daily date or aggregate window alone cannot prove those bytes.
        if (evt.BackfillRevisionId is { } revision && Sha256Digest.IsCanonical(revision)
            && evt.Payload is Contracts.Domain.Models.HistoricalBar or Contracts.Domain.Models.AggregateBarPayload)
            return $"{resolvedPrefix}backfill:{revision}:{BackfillBatchRevision.HashRow(evt)}";

        return evt.Payload switch
        {
            Contracts.Domain.Models.TradeAmendment amendment => resolvedPrefix + amendment.Identity(),
            Contracts.Domain.Models.EquityPriceReport report => resolvedPrefix + "price-report:" + report.Identity(),

            Contracts.Domain.Models.OrderFlowStatistics { CauseId: { } cause } when Sha256Digest.IsCanonical(cause) =>
                resolvedPrefix + "flow:v1:" + cause,

            Contracts.Domain.Models.HistoricalTrade print when print.Origin is not null || HistoricalTickIdentity.IsAlpaca(print.Source) =>
                resolvedPrefix + HistoricalTickIdentity.Trade(print),
            Contracts.Domain.Models.HistoricalQuote snapshot when snapshot.Feed is not null || HistoricalTickIdentity.IsAlpaca(snapshot.Source) =>
                resolvedPrefix + HistoricalTickIdentity.Quote(snapshot),

            Contracts.Domain.Models.Trade trade => CreateTradeKey(resolvedPrefix, trade),

            Contracts.Domain.Models.BboQuotePayload quote => CreateQuoteKey(resolvedPrefix, quote),

            // Option snapshots carry independent quote, trade and underlying
            // clocks. The quote can stay fixed across different valuations or
            // chain expirations. Replay of a receipt preserves the full payload.
            Contracts.Domain.Models.OptionQuote { Observation: not null } option =>
                resolvedPrefix + "option-observation:v1:" + Sha256Digest.Compute(
                    JsonSerializer.SerializeToUtf8Bytes(option, MarketDataJsonContext.Default.OptionQuote)),
            Contracts.Domain.Models.OptionChainSnapshot { Observation: not null } chain =>
                resolvedPrefix + "option-chain:v1:" + Sha256Digest.Compute(
                    JsonSerializer.SerializeToUtf8Bytes(chain, MarketDataJsonContext.Default.OptionChainSnapshot)),

            Contracts.Domain.Models.LOBSnapshot snap => CreateBookKey(resolvedPrefix, snap),

            Contracts.Domain.Models.IntegrityEvent integrity => CreateIntegrityKey(resolvedPrefix, FormattableString.Invariant(
                $"{integrity.Timestamp.UtcTicks}|{integrity.SequenceNumber}|{integrity.ErrorCode}|{integrity.StreamId?.Length}:{integrity.StreamId}|{integrity.Venue?.Length}:{integrity.Venue}|{integrity.Description}")),

            Contracts.Domain.Models.DepthIntegrityEvent depth => CreateIntegrityKey(resolvedPrefix, FormattableString.Invariant(
                $"depth|{depth.Timestamp.UtcTicks}|{depth.SequenceNumber}|{(int)depth.Kind}|{depth.Position}|{(int)depth.Operation}|{(int)depth.Side}|{depth.StreamId?.Length}:{depth.StreamId}|{depth.Venue?.Length}:{depth.Venue}|{depth.Description}")),

            Contracts.Domain.Models.HistoricalBar historical when evt.Sequence <= 0 ||
                historical.MeasurementIdentitySuffix().Length > 0 =>
                resolvedPrefix + $"daily:{BackfillBatchRevision.HashRow(evt)}",

            Contracts.Domain.Models.AggregateBarPayload bar when !AggregateRevision.IsStreaming(evt) =>
                resolvedPrefix + "unverified:" + bar.ContentHash(),

            Contracts.Domain.Models.AggregateBarPayload =>
                // Old window-only lines prove neither the content nor its durability.
                // Reservations, WAL recovery and compaction use the same revision identity.
                resolvedPrefix + "agg:v2:" + AggregateRevision.From(evt).RevisionId,

            _ when evt.Sequence > 0 =>
                // Fallback: sequence-number identity (see the scope remarks above) — only
                // dedups replays that preserve the original sequence numbering.
                resolvedPrefix + $"seq:{evt.Sequence}",

            _ =>
                // Unsequenced fallback: a constant "seq:0" collapsed every such event for a
                // (source, symbol, type) into one per TTL window (data-pipeline-006). The event
                // timestamp keeps distinct events apart while a replay of the same event, which
                // keeps its timestamp, is still suppressed.
                resolvedPrefix + $"unseq:{evt.Timestamp.UtcTicks}"
        };
    }

    private (string Key, UInt128 Hash) GetCachedOrComputeEventKey(MarketEvent evt)
    {
        if (_eventKeyCache.TryGetValue(evt, out var cached))
        {
            return (cached.Key, cached.Hash);
        }

        // TryAdd: concurrent callers may race to cache the same event instance (the store is
        // shared and thread-safe); the computed key is deterministic, so the loser's value is
        // identical and the lost race is safely ignored.
        var key = ComputeEventKey(evt);
        var hash = HashKey(key);
        _eventKeyCache.TryAdd(evt, new CachedKeyBox(key, hash));
        return (key, hash);
    }

    // The value is only compared within this process, so its byte order does not matter.
    private static UInt128 HashKey(string key)
    {
        Span<byte> digest = stackalloc byte[32];
        Sha256Digest.ComputeBytes(MemoryMarshal.AsBytes(key.AsSpan()), digest);
        return MemoryMarshal.Read<UInt128>(digest);
    }

    /// <summary>
    /// The ledger already scopes keys by source, symbol and event type. A row number
    /// assigned during a historical request has no meaning in a different request.
    /// </summary>
    private static class HistoricalTickIdentity
    {
        public static bool IsAlpaca(string source) =>
            string.Equals(source, Contracts.Domain.MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase);

        public static string Trade(Contracts.Domain.Models.HistoricalTrade print)
        {
            // Preserve the stored key for feeds with a provider sequence (Polygon).
            if (print.Origin is { } native && !IsAlpaca(print.Source))
                return Sha256Digest.ComputeUtf8(FormattableString.Invariant(
                    $"tick:v1|{native.Feed}|{native.TradingDate:yyyyMMdd}|{native.Exchange?.Id}|{native.ReportingFacilityId}|{print.TradeId.Length}:{print.TradeId}|{native.SipNanoseconds}|{print.SequenceNumber}|{print.Price:G29}|{print.Size}|{print.ExactSize:G29}"));

            // Unstamped historical payloads stay in a separate namespace. Their
            // local placeholders describe retained content, never provider IDs.
            var id = print.TradeId;
            var feed = print.Origin?.Feed;
            var facility = print.Origin?.ReportingFacilityCode;
            var key = new StringBuilder();
            key.Append(System.Globalization.CultureInfo.InvariantCulture, $"tick:v2|{feed?.Length}:{feed}|{print.Origin?.TradingDate:yyyyMMdd}|{print.Timestamp.UtcTicks}|{print.NanosecondRemainder}");
            key.Append(System.Globalization.CultureInfo.InvariantCulture, $"|{print.TradeIdSource}|{id.Length}:{id}|{print.Exchange?.Length}:{print.Exchange}|{print.Tape?.Length}:{print.Tape}");
            key.Append(System.Globalization.CultureInfo.InvariantCulture, $"|{print.ArrivalId?.Length}:{print.ArrivalId}|{facility?.Length}:{facility}|{print.ProviderUpdate?.Length}:{print.ProviderUpdate}");
            key.Append(System.Globalization.CultureInfo.InvariantCulture, $"|{print.Price:G29}|{print.Size}|{print.ExactSize:G29}|{print.Conditions?.Length}");
            if (print.Conditions is { } codes)
            {
                foreach (var code in codes)
                    key.Append(System.Globalization.CultureInfo.InvariantCulture, $":{code?.Length}:{code}");
            }
            return Sha256Digest.ComputeUtf8(key.ToString());
        }

        // Use the same clock, venue, condition and size rules as the streaming book.
        public static string Quote(Contracts.Domain.Models.HistoricalQuote quote) =>
            new Contracts.Domain.Models.BboQuotePayload(quote.Timestamp, quote.Symbol, quote.BidPrice, quote.BidSize,
                quote.AskPrice, quote.AskSize, MidPrice: null, Spread: null, SequenceNumber: 0)
            {
                Origin = new Contracts.Domain.Models.QuoteOrigin(quote.Feed ?? "", quote.SizeUnit, null, null, null, null, null, null)
                {
                    BidExchangeCode = quote.BidExchange,
                    AskExchangeCode = quote.AskExchange,
                    RawConditions = quote.Conditions,
                    TapeCode = quote.Tape,
                    NanosecondRemainder = quote.NanosecondRemainder
                }
            }.NativeIdentity()!;
    }

    private static string CreateTradeKey(string prefix, Contracts.Domain.Models.Trade trade)
    {
        if (trade.Origin is not null || trade.ExactSize.HasValue || trade.ArrivalId is not null)
            return prefix + "native:" + trade.NativeIdentity();
        Span<byte> hashBuf = stackalloc byte[32];
        HashTradeIdentityCore(trade, hashBuf);
        return CreateHashedKey(prefix, hashBuf[..16]);
    }

    private static void HashTradeIdentityCore(Contracts.Domain.Models.Trade trade, Span<byte> destination)
    {
        var maxBytes = 128 + Encoding.UTF8.GetMaxByteCount(trade.Venue?.Length ?? 0);
        var rented = maxBytes > 256 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        var buffer = rented is null ? stackalloc byte[256] : rented.AsSpan(0, maxBytes);
        try
        {
            var written = WriteTradeIdentity(trade, buffer);
            Sha256Digest.ComputeBytes(buffer[..written], destination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static string CreateQuoteKey(string prefix, Contracts.Domain.Models.BboQuotePayload quote)
    {
        if (quote.NativeIdentity() is { } identity)
            return prefix + "native:" + identity;
        Span<byte> hashBuf = stackalloc byte[32];
        HashQuoteIdentityCore(quote, hashBuf);
        return CreateHashedKey(prefix, hashBuf[..16]);
    }

    private static void HashQuoteIdentityCore(Contracts.Domain.Models.BboQuotePayload quote, Span<byte> destination)
    {
        const int maxBytes = 160;
        Span<byte> buffer = stackalloc byte[maxBytes];
        var written = WriteQuoteIdentity(quote, buffer);
        Sha256Digest.ComputeBytes(buffer[..written], destination);
    }

    // Several integrity events can describe one update: the depth collector publishes the failure and
    // then the resync request with the same instant and sequence. What each one says is therefore
    // part of its identity, or the second is suppressed as a duplicate of the first.
    private static string CreateIntegrityKey(string prefix, string identity)
        => prefix + "integrity:v2:" + Sha256Digest.ComputeUtf8(identity);

    // Book identity v2. The depth collector numbers the snapshots of an unsequenced feed itself, and
    // starts again at 1 after a restart or a book reset. A key made of that number alone matched the
    // previous run's entries for the whole TTL and suppressed new snapshots (DL-01). The instant and
    // the book content separate them, while a replay of one stored snapshot keeps all of its parts.
    private static string CreateBookKey(string prefix, Contracts.Domain.Models.LOBSnapshot snapshot)
    {
        var maxBytes = 64 + MaxStringBytes(snapshot.StreamId) + MaxStringBytes(snapshot.Venue)
            + MaxLevelBytes(snapshot.Bids) + MaxLevelBytes(snapshot.Asks);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var buffer = rented.AsSpan();
            var pos = 0;
            WriteInt64(snapshot.Timestamp.UtcTicks, buffer, ref pos);
            WriteInt64(snapshot.SequenceNumber, buffer, ref pos);
            WriteInt64((long)snapshot.MarketState, buffer, ref pos);
            WritePrefixedString(snapshot.StreamId, buffer, ref pos);
            WritePrefixedString(snapshot.Venue, buffer, ref pos);
            WriteLevels(snapshot.Bids, buffer, ref pos);
            WriteLevels(snapshot.Asks, buffer, ref pos);

            Span<byte> hash = stackalloc byte[32];
            Sha256Digest.ComputeBytes(buffer[..pos], hash);
            return CreateHashedKey(prefix + "book:v2:", hash[..16]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        static int MaxStringBytes(string? value) => sizeof(int) + Encoding.UTF8.GetMaxByteCount(value?.Length ?? 0);

        static int MaxLevelBytes(IReadOnlyList<Contracts.Domain.Models.OrderBookLevel>? levels)
        {
            var total = sizeof(int);
            for (var i = 0; i < (levels?.Count ?? 0); i++)
                total += 40 + MaxStringBytes(levels![i].MarketMaker);
            return total;
        }

        static void WriteLevels(IReadOnlyList<Contracts.Domain.Models.OrderBookLevel>? levels, Span<byte> buffer, ref int pos)
        {
            var count = levels?.Count ?? 0;
            WriteInt32(count, buffer, ref pos);
            for (var i = 0; i < count; i++)
            {
                var level = levels![i];
                WriteInt32(level.Level, buffer, ref pos);
                WriteInt32((int)level.Side, buffer, ref pos);
                WriteDecimal(level.Price, buffer, ref pos);
                WriteDecimal(level.Size, buffer, ref pos);
                WritePrefixedString(level.MarketMaker, buffer, ref pos);
            }
        }

        static void WriteDecimal(decimal value, Span<byte> buffer, ref int pos)
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(NormalizeScale(value), bits);
            foreach (var part in bits)
                WriteInt32(part, buffer, ref pos);
        }

        static void WritePrefixedString(string? value, Span<byte> buffer, ref int pos)
        {
            // -1 keeps an absent value apart from an empty one.
            var written = value is null ? -1 : Encoding.UTF8.GetBytes(value, buffer[(pos + sizeof(int))..]);
            WriteInt32(written, buffer, ref pos);
            pos += Math.Max(written, 0);
        }

        static void WriteInt32(int value, Span<byte> buffer, ref int pos)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer[pos..], value);
            pos += sizeof(int);
        }

        static void WriteInt64(long value, Span<byte> buffer, ref int pos)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer[pos..], value);
            pos += sizeof(long);
        }
    }

    private static string CreatePrefix(string? source, string? symbol, MarketEventType type)
    {
        source ??= string.Empty;
        symbol ??= string.Empty;
        var typeName = GetMarketEventTypeName(type);
        return string.Create(
            source.Length + symbol.Length + typeName.Length + 3,
            (Source: source, Symbol: symbol, TypeName: typeName),
            static (destination, state) =>
            {
                var offset = 0;
                state.Source.AsSpan().CopyTo(destination[offset..]);
                offset += state.Source.Length;
                destination[offset++] = ':';
                state.Symbol.AsSpan().CopyTo(destination[offset..]);
                offset += state.Symbol.Length;
                destination[offset++] = ':';
                state.TypeName.AsSpan().CopyTo(destination[offset..]);
                offset += state.TypeName.Length;
                destination[offset] = ':';
            });
    }

    private static string GetMarketEventTypeName(MarketEventType type)
        => type switch
        {
            MarketEventType.Trade => "Trade",
            MarketEventType.BboQuote => "BboQuote",
            MarketEventType.L2Snapshot => "L2Snapshot",
            MarketEventType.OrderFlow => "OrderFlow",
            MarketEventType.Integrity => "Integrity",
            MarketEventType.Heartbeat => "Heartbeat",
            MarketEventType.HistoricalBar => "HistoricalBar",
            MarketEventType.AggregateBar => "AggregateBar",
            MarketEventType.OptionQuote => "OptionQuote",
            MarketEventType.OptionTrade => "OptionTrade",
            MarketEventType.OptionGreeks => "OptionGreeks",
            MarketEventType.OptionChain => "OptionChain",
            MarketEventType.OpenInterest => "OpenInterest",
            MarketEventType.OrderAdd => "OrderAdd",
            MarketEventType.OrderModify => "OrderModify",
            MarketEventType.OrderCancel => "OrderCancel",
            MarketEventType.OrderExecute => "OrderExecute",
            MarketEventType.OrderReplace => "OrderReplace",
            _ => type.ToString()
        };

    // data-pipeline-008: identity v2. The instant is keyed in UTC ticks, so one print reported with
    // two offsets is one identity; the price drops trailing-zero scale, so 100.5 and 100.50 are one
    // identity; and the provider sequence is part of the key, so two genuine prints that share a
    // timestamp, price, size, side and venue are not suppressed as duplicates of each other.
    private static ReadOnlySpan<byte> TradeIdentityVersion => "v2|"u8;

    private static int WriteTradeIdentity(Contracts.Domain.Models.Trade trade, Span<byte> buffer)
    {
        var pos = 0;
        TradeIdentityVersion.CopyTo(buffer);
        pos += TradeIdentityVersion.Length;
        pos += WriteInt64Utf8(trade.Timestamp.UtcTicks, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteDecimalUtf8(NormalizeScale(trade.Price), buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteInt64Utf8(trade.Size, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteAggressorUtf8(trade.Aggressor, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteStringUtf8(trade.Venue, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteInt64Utf8(trade.SequenceNumber, buffer[pos..]);
        return pos;
    }

    // Dividing by one at the maximum decimal scale yields the value at its smallest exact scale.
    private static decimal NormalizeScale(decimal value) => value / 1.0000000000000000000000000000m;

    private static int WriteQuoteIdentity(Contracts.Domain.Models.BboQuotePayload quote, Span<byte> buffer)
    {
        var pos = 0;
        pos += WriteInt64Utf8(quote.Timestamp.Ticks, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteDecimalUtf8(quote.BidPrice, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteDecimalUtf8(quote.AskPrice, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteInt64Utf8(quote.BidSize, buffer[pos..]);
        buffer[pos++] = (byte)'|';
        pos += WriteInt64Utf8(quote.AskSize, buffer[pos..]);
        return pos;
    }

    private static int WriteInt64Utf8(long value, Span<byte> destination)
    {
        Utf8Formatter.TryFormat(value, destination, out var written);
        return written;
    }

    private static int WriteDecimalUtf8(decimal value, Span<byte> destination)
    {
        Utf8Formatter.TryFormat(value, destination, out var written);
        return written;
    }

    private static int WriteAggressorUtf8(AggressorSide aggressor, Span<byte> destination)
    {
        ReadOnlySpan<byte> utf8 = aggressor switch
        {
            AggressorSide.Buy => "Buy"u8,
            AggressorSide.Sell => "Sell"u8,
            _ => "Unknown"u8
        };

        utf8.CopyTo(destination);
        return utf8.Length;
    }

    private static int WriteStringUtf8(string? value, Span<byte> destination)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        return Encoding.UTF8.GetBytes(value, destination);
    }

    private static string EscapeJson(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string CreateLedgerLine(string key, long ticks, byte version)
    {
        var escapedKey = EscapeJson(key);
        // Version-1 lines keep the exact legacy shape (no "v" field) so files written by this
        // build remain readable by earlier builds; higher versions are additive.
        return version <= EntryVersionLegacy
            ? $"{{\"k\":\"{escapedKey}\",\"t\":{ticks}}}"
            : $"{{\"k\":\"{escapedKey}\",\"t\":{ticks},\"v\":{version}}}";
    }

    private static string CreateHashedKey(string prefix, ReadOnlySpan<byte> truncatedHash)
    {
        return string.Create(
            prefix.Length + 32,
            new HashedKeyState(prefix, truncatedHash),
            static (destination, state) =>
            {
                state.Prefix.AsSpan().CopyTo(destination);
                if (!Convert.TryToHexStringLower(state.TruncatedHash, destination[state.Prefix.Length..], out _))
                {
                    throw new InvalidOperationException("Failed to format deduplication hash.");
                }
            });
    }

    // -----------------------------------------------------------------------
    // Internal shims for benchmarks and tests.
    // Tagged [EditorBrowsable(Never)] to suppress IDE completion.
    // Do NOT remove without updating DeduplicationKeyBenchmarks and
    // AllocationBudgetIntegrationTests in tests/Meridian.Tests/Performance/.
    // -----------------------------------------------------------------------

    /// <summary>
    /// Synchronous cache-check shim used by benchmarks and allocation tests.
    /// Returns <c>true</c> if the event key is present in the in-memory cache
    /// and has not expired. Does NOT write to disk or update the cache.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal bool IsDuplicateCacheCheck(MarketEvent evt)
    {
        UInt128 hash;
        lock (_benchmarkKeyLock)
        {
            if (!_benchmarkEventKeyCache.TryGetValue(evt, out hash))
            {
                hash = GetCachedOrComputeEventKey(evt).Hash;
                _benchmarkEventKeyCache[evt] = hash;
            }
        }

        var nowTicks = _timeProvider.GetUtcNow().Ticks;
        return _cache.TryGetValue(hash, out var existing) && (nowTicks - existing.Ticks < _entryTtl.Ticks);
    }

    /// <summary>
    /// Synchronous key-computation shim: warms the prefix cache and computes
    /// the full event key without any I/O. Used to seed the cache before
    /// measuring a cache-hit in benchmarks.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal void SeedCacheEntry(MarketEvent evt)
    {
        var hash = GetCachedOrComputeEventKey(evt).Hash;
        lock (_benchmarkKeyLock)
        {
            _benchmarkEventKeyCache[evt] = hash;
        }
        _cache[hash] = new DedupCacheEntry(_timeProvider.GetUtcNow().Ticks, EntryVersionLegacy);
    }

    /// <inheritdoc />
    public string? GetIdentity(MarketEvent evt) => GetCachedOrComputeEventKey(evt).Key;

    /// <summary>
    /// Returns the computed event key for <paramref name="evt"/> without performing
    /// any cache lookup or I/O. Used to measure key-computation cost in isolation.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    internal string ComputeKeyForBenchmark(MarketEvent evt)
    {
        return ComputeEventKey(evt);
    }

    private readonly ref struct HashedKeyState
    {
        public HashedKeyState(string prefix, ReadOnlySpan<byte> truncatedHash)
        {
            Prefix = prefix;
            TruncatedHash = truncatedHash;
        }

        public string Prefix { get; }
        public ReadOnlySpan<byte> TruncatedHash { get; }
    }

    private sealed class CachedKeyBox
    {
        public CachedKeyBox(string key, UInt128 hash)
        {
            Key = key;
            Hash = hash;
        }

        public string Key { get; }
        public UInt128 Hash { get; }
    }

    /// <summary>
    /// A committed cache entry: when the identity was last seen and the persisted entry version
    /// (see <see cref="EntryVersionLegacy"/> / <see cref="EntryVersionSinkDurable"/>).
    /// </summary>
    private readonly record struct DedupCacheEntry(long Ticks, byte Version);

    /// <summary>
    /// Background eviction of expired entries, called by the eviction timer.
    /// Runs off the hot path to avoid blocking event processing.
    /// </summary>
    private void EvictExpiredBackground()
    {
        if (_cache.Count <= _maxInMemoryEntries)
            return;
        EvictExpired(_timeProvider.GetUtcNow().Ticks);
    }

    private void EvictExpired(long nowTicks)
    {
        var cutoff = nowTicks - _entryTtl.Ticks;
        var evicted = 0;
        foreach (var kvp in _cache)
        {
            if (kvp.Value.Ticks < cutoff)
            {
                _cache.TryRemove(kvp.Key, out _);
                evicted++;
            }
        }

        if (evicted > 0)
        {
            _log.Debug("Evicted {EvictedCount} expired dedup entries, {RemainingCount} remaining", evicted, _cache.Count);
        }
    }

    /// <summary>
    /// Flushes the ledger to disk.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_writer == null)
            return;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Read the writer again under the lock: a compaction that ran while this call waited
            // has already flushed and closed it, and the next append reopens it.
            if (_writer is { } writer)
                await writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Compacts the ledger file by rewriting only non-expired entries. Commits and lookups carry on
    /// meanwhile. The ledger also does this itself as the file grows; see <see cref="StartCompactionIfDue"/>.
    /// </summary>
    public async Task CompactAsync(CancellationToken ct = default)
    {
        await _compactionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RewriteAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _compactionGate.Release();
        }
    }

    /// <summary>The latest compaction this ledger started itself. It never faults.</summary>
    internal Task AutomaticCompaction => _automaticCompaction;

    /// <summary>
    /// Starts a compaction when the file has grown to twice the lines the last rewrite kept (and past the
    /// configured minimum). The append paths call it while they hold <see cref="_writeLock"/>.
    /// </summary>
    private void StartCompactionIfDue()
    {
        if (!_autoCompactionEnabled || _diskLineCount < _compactionDueAtLineCount ||
            !_automaticCompaction.IsCompleted || _disposing.IsCancellationRequested)
            return;

        _automaticCompaction = Task.Run(CompactAutomaticallyAsync, CancellationToken.None);
    }

    private async Task CompactAutomaticallyAsync()
    {
        var compacted = false;
        try
        {
            await _compactionGate.WaitAsync(_disposing.Token).ConfigureAwait(false);
            try
            {
                compacted = await RewriteAsync(_disposing.Token).ConfigureAwait(false);
            }
            finally
            {
                _compactionGate.Release();
            }

            if (!compacted)
            {
                // Back off rather than retrying on every append while the cause persists.
                await _writeLock.WaitAsync(_disposing.Token).ConfigureAwait(false);
                _compactionDueAtLineCount = _diskLineCount + _compactionMinLines;
                _writeLock.Release();
            }
        }
        catch (OperationCanceledException) when (_disposing.IsCancellationRequested)
        {
            // The ledger is closing. Its file is unchanged and is compacted after the next start.
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Automatic dedup ledger compaction failed; the existing ledger is unchanged");
        }
    }

    /// <summary>
    /// Rewrites the ledger with the current line of every live identity. The caller holds
    /// <see cref="_compactionGate"/>. Lines appended during the rewrite are copied over at the end, and a
    /// failure or crash before the rename leaves the existing file as it was.
    /// </summary>
    private async Task<bool> RewriteAsync(CancellationToken ct)
    {
        var tempPath = _ledgerPath + ".tmp";
        try
        {
            long copiedBytes;
            long copiedLines;
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_writer is not null)
                    await _writer.FlushAsync(ct).ConfigureAwait(false);
                var ledger = new FileInfo(_ledgerPath);
                copiedBytes = ledger.Exists ? ledger.Length : 0;
                copiedLines = _diskLineCount;
            }
            finally
            {
                _writeLock.Release();
            }

            if (copiedBytes == 0)
                return true;

            long kept;
            await using (var source = new FileStream(
                _ledgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous))
            await using (var target = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                kept = await CopyLiveLinesAsync(source, copiedBytes, target, ct).ConfigureAwait(false);

                // Lines appended meanwhile follow as they are. Copying and flushing them here, in passes
                // that shrink, leaves little to do under the lock. A pass may end inside a line; the next
                // one continues from the same byte.
                source.Position = copiedBytes;
                for (var pass = 0; pass < MaxCatchUpPasses; pass++)
                {
                    var from = source.Position;
                    await source.CopyToAsync(target, ct).ConfigureAwait(false);
                    await target.FlushAsync(ct).ConfigureAwait(false);
                    target.Flush(flushToDisk: true);
                    if (source.Position - from < CaughtUpBytes)
                        break;
                }

                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Not cancellable from here: the rewrite either completes or is discarded whole.
                    if (_writer is not null)
                        await _writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    await source.CopyToAsync(target, CancellationToken.None).ConfigureAwait(false);

                    // Durable before the rename replaces the ledger; otherwise a crash after the move
                    // can leave an empty or torn ledger.
                    await target.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    target.Flush(flushToDisk: true);
                    await target.DisposeAsync().ConfigureAwait(false);
                    await source.DisposeAsync().ConfigureAwait(false);
                    if (_writer is { } writer)
                    {
                        // Reopened by the next write, so read-only consumers do not reclaim an
                        // exclusive file handle after compaction.
                        _writer = null;
                        await writer.DisposeAsync().ConfigureAwait(false);
                    }

                    File.Move(tempPath, _ledgerPath, overwrite: true);
                    _diskLineCount = kept + (_diskLineCount - copiedLines);
                    _compactionDueAtLineCount = NextCompactionDueAt(_diskLineCount);
                    await SyncDirectoryAfterRenameAsync().ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }

            _log.Information("Compacted dedup ledger: {KeptCount} entries retained", kept);
            return true;
        }
        catch (Exception ex)
        {
            try
            { File.Delete(tempPath); }
            catch { /* best effort */ }
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            _log.Warning(ex, "Dedup ledger compaction failed; the existing ledger is unchanged");
            return false;
        }
    }

    /// <summary>
    /// Makes the rename durable so a power loss cannot bring back the file from before it. Not
    /// cancellable, and a failure only means the next durable commit must sync the directory again.
    /// </summary>
    private async Task SyncDirectoryAfterRenameAsync()
    {
        _ledgerDirectoryEntrySynced = false;
        try
        {
            await SyncLedgerDirectory(_ledgerDirectory, CancellationToken.None).ConfigureAwait(false);
            _ledgerDirectoryEntrySynced = true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dedup ledger directory fsync after compaction failed; the next durable commit retries it");
        }
    }

    /// <summary>
    /// Copies the lines that the cache still stands behind from the first <paramref name="length"/> bytes.
    /// An earlier line of a refreshed identity, an expired one, and one whose commit failed are left out.
    /// </summary>
    private async Task<long> CopyLiveLinesAsync(FileStream source, long length, FileStream target, CancellationToken ct)
    {
        var cutoff = _timeProvider.GetUtcNow().Ticks - _entryTtl.Ticks;
        var buffer = new byte[256 * 1024];
        var filled = 0;
        var kept = 0L;
        var ended = false;
        // A confirmation can outlive its own line: loading keeps it when a later legacy sighting refreshed
        // the time. Such an identity has no line that states both, so one is written after the others.
        var restated = new Dictionary<UInt128, string>();
        while (!ended)
        {
            var wanted = (int)Math.Min(buffer.Length - filled, length);
            var read = wanted == 0 ? 0 : await source.ReadAsync(buffer.AsMemory(filled, wanted), ct).ConfigureAwait(false);
            length -= read;
            filled += read;
            // A crash can leave the last line without its newline.
            ended = read == 0;

            var consumed = 0;
            while (consumed < filled)
            {
                var newline = buffer.AsSpan(consumed, filled - consumed).IndexOf((byte)'\n');
                if (newline < 0 && !ended)
                    break;
                var line = buffer.AsMemory(consumed, newline < 0 ? filled - consumed : newline);
                consumed += line.Length + (newline < 0 ? 0 : 1);
                if (ToLiveLine(line, cutoff, restated) is not { } live)
                    continue;
                await target.WriteAsync(live, ct).ConfigureAwait(false);
                target.WriteByte((byte)'\n');
                kept++;
            }

            buffer.AsSpan(consumed, filled - consumed).CopyTo(buffer);
            filled -= consumed;
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
        }

        foreach (var (hash, key) in restated)
        {
            if (!_cache.TryGetValue(hash, out var entry))
                continue;
            await target.WriteAsync(Encoding.UTF8.GetBytes(CreateLedgerLine(key, entry.Ticks, entry.Version) + "\n"), ct).ConfigureAwait(false);
            kept++;
        }

        return kept;
    }

    private ReadOnlyMemory<byte>? ToLiveLine(ReadOnlyMemory<byte> line, long cutoff, Dictionary<UInt128, string> restated)
    {
        try
        {
            // The first line of a file written by this class starts with a byte order mark.
            if (line.Span.StartsWith(Encoding.UTF8.Preamble))
                line = line[Encoding.UTF8.Preamble.Length..];
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var ticks = root.GetProperty("t").GetInt64();
            if (root.GetProperty("k").GetString() is not { } key || ticks <= cutoff)
                return null;
            var hash = HashKey(key);
            if (!_cache.TryGetValue(hash, out var entry) || entry.Ticks != ticks)
                return null;

            var version = root.TryGetProperty("v", out var stored) && stored.TryGetInt32(out var parsed) ? parsed : EntryVersionLegacy;
            if (version == entry.Version)
            {
                restated.Remove(hash);
                return line;
            }

            restated[hash] = key;
            return null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null; // Malformed lines are not loaded either
        }
    }


    public async ValueTask DisposeAsync()
    {
        await _evictionTimer.DisposeAsync().ConfigureAwait(false);
        await _disposing.CancelAsync().ConfigureAwait(false);
        await _automaticCompaction.ConfigureAwait(false);

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_writer != null)
            {
                await _writer.FlushAsync().ConfigureAwait(false);
                await _writer.DisposeAsync().ConfigureAwait(false);
                _writer = null;
            }
        }
        finally
        {
            _writeLock.Release();
            _writeLock.Dispose();
        }
    }
}
