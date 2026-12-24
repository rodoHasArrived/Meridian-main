using System.Collections.Concurrent;
using System.Text.Json;
using Meridian.Contracts.CashFlows;
using Meridian.Storage;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>
/// Governed exercise-notice evidence: one write-once JSON record per notice under the security, a single
/// decision by a different actor, and verification that a selected scenario exercise restates exactly
/// what an approved notice says. Nothing here posts a redemption. Writers hold an in-process gate and a
/// per-notice lock file, so two hosts sharing the storage root cannot both record under one identity or
/// decide the same notice twice.
/// </summary>
public sealed class FileBondExerciseNoticeStore(StorageOptions options, TimeProvider? timeProvider = null) : IBondExerciseNoticeStore, IExerciseNoticeVerifier
{
    private readonly string _root = Path.Combine(options.RootPath, "exercise-notices");
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Files seen decided. A decision is immutable, so the pending read never opens them again.</summary>
    private readonly ConcurrentDictionary<string, byte> _decidedPaths = new(StringComparer.Ordinal);

    public async Task<BondExerciseNoticeDto> RecordAsync(BondExerciseNoticeDto notice, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notice);
        var issues = notice.Validate();
        if (issues.Count > 0 || notice.ApprovalState != ExerciseNoticeApprovalState.Recorded || notice.DecidedBy is not null)
            throw new ArgumentException("Exercise notice is incomplete or not in the Recorded state: " + string.Join(" ", issues));
        // Checked when recording only, so records retained before this rule stay readable. The extra day allows
        // for a recorder whose local date is ahead of UTC.
        if (notice.ReceivedDate > DateOnly.FromDateTime(notice.RecordedAtUtc.UtcDateTime).AddDays(1))
            throw new ArgumentException("A notice cannot be recorded before it is received. The received date is in the future.");
        var path = FilePath(notice.SecurityId, notice.NoticeId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var _ = await AcquireFileLockAsync(path, ct).ConfigureAwait(false);
            if (File.Exists(path))
            {
                // A retry restates the same evidence with a later clock; the first retained record (and its
                // recording instant) wins, so the recorded-at instant is deliberately not part of the identity.
                var retained = await ReadAsync(path, ct).ConfigureAwait(false);
                if (retained.SecurityId != notice.SecurityId || Identity(retained) != Identity(notice))
                    throw new InvalidOperationException("Notice identity is already bound to different evidence.");
                return retained;
            }
            await WriteAsync(path, notice, createNew: true, ct).ConfigureAwait(false);
            return notice;
        }
        finally { _gate.Release(); }
    }

    public async Task<BondExerciseNoticeDto?> GetAsync(Guid securityId, Guid noticeId, CancellationToken ct = default)
    {
        var path = FilePath(securityId, noticeId);
        if (!File.Exists(path))
            return null;
        var notice = await ReadAsync(path, ct).ConfigureAwait(false);
        return notice.SecurityId == securityId && notice.NoticeId == noticeId ? notice : throw new InvalidDataException("Exercise notice identity does not match its path.");
    }

    public async Task<IReadOnlyList<BondExerciseNoticeDto>> ListAsync(Guid securityId, CancellationToken ct = default)
    {
        if (securityId == Guid.Empty)
            throw new ArgumentException("A security identity is required.");
        var directory = Path.Combine(_root, securityId.ToString("N"));
        if (!Directory.Exists(directory))
            return [];
        var notices = new List<BondExerciseNoticeDto>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(static f => f, StringComparer.Ordinal))
            notices.Add(await ReadAsync(file, ct).ConfigureAwait(false));
        return notices.OrderBy(n => n.ExerciseDate).ThenBy(n => n.RecordedAtUtc).ToArray();
    }

    public async Task<PendingExerciseNotices> ListAwaitingDecisionAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_root))
            return new([], 0);
        var pending = new List<BondExerciseNoticeDto>();
        var unreadable = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (_decidedPaths.ContainsKey(file))
                continue;
            // Held per file, so an inbox read never has a notice open while this host replaces it with its decision.
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var notice = await ReadAsync(file, ct).ConfigureAwait(false);
                if (!string.Equals(FilePath(notice.SecurityId, notice.NoticeId), file, StringComparison.Ordinal))
                    throw new InvalidDataException("Exercise notice identity does not match its path.");
                if (notice.ApprovalState == ExerciseNoticeApprovalState.Recorded)
                    pending.Add(notice);
                else
                    _decidedPaths.TryAdd(file, 0);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // One damaged record must not hide the others, and must not be mistaken for a decided one.
                unreadable++;
            }
            finally { _gate.Release(); }
        }
        return new(pending.OrderBy(static n => n.RecordedAtUtc).ThenBy(static n => n.NoticeId).ToArray(), unreadable);
    }

    public async Task<BondExerciseNoticeDto> DecideAsync(Guid securityId, Guid noticeId, bool approve, string actor, string? reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var path = FilePath(securityId, noticeId);
        // Checked before the lock: a lock file cannot be opened in a folder that was never created, and the
        // lock's retry would otherwise spend seconds on an unknown notice and then fail as a storage fault.
        if (!File.Exists(path))
            throw new InvalidOperationException("The exercise notice does not exist.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var _ = await AcquireFileLockAsync(path, ct).ConfigureAwait(false);
            var notice = await GetAsync(securityId, noticeId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The exercise notice does not exist.");
            if (notice.ApprovalState != ExerciseNoticeApprovalState.Recorded)
                throw new InvalidOperationException("The exercise notice has already been decided; decisions are immutable.");
            if (string.Equals(notice.RecordedBy, actor.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The recording actor cannot approve or reject their own notice.");
            if (!approve && string.IsNullOrWhiteSpace(reason))
                throw new ArgumentException("A rejection needs a reason.");
            var decided = notice with
            {
                ApprovalState = approve ? ExerciseNoticeApprovalState.Approved : ExerciseNoticeApprovalState.Rejected,
                DecidedBy = actor.Trim(),
                DecidedAtUtc = _timeProvider.GetUtcNow(),
                DecisionReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
            };
            await WriteAsync(path, decided, createNew: false, ct).ConfigureAwait(false);
            return decided;
        }
        finally { _gate.Release(); }
    }

    public async Task<ExerciseNoticeVerification> VerifyAsync(Guid securityId, SelectedCashFlowExercise selection, DateTimeOffset knowledgeCutoff,
        ContractualExerciseEntry? entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.HypotheticalNotice)
            return new(false, "A hypothetical notice needs no verification and never counts as retained.");
        if (!Guid.TryParse(selection.NoticeEvidenceId, out var noticeId))
            return new(false, "The retained notice reference is not a notice identity.");
        var notice = await GetAsync(securityId, noticeId, ct).ConfigureAwait(false);
        if (notice is null)
            return new(false, "No exercise notice with that identity is retained for this security.");
        if (notice.ApprovalState != ExerciseNoticeApprovalState.Approved)
            return new(false, $"The exercise notice is {notice.ApprovalState}; only an approved notice supports a retained scenario exercise.", notice);
        // Evidence that did not exist, or was not yet approved, at the knowledge cutoff cannot inform a scenario
        // frozen at that cutoff; otherwise a replay at an earlier cutoff would see a later approval.
        if (notice.RecordedAtUtc > knowledgeCutoff)
            return new(false, "The exercise notice was recorded after the scenario's knowledge cutoff and cannot inform it.", notice);
        if (notice.DecidedAtUtc is null || notice.DecidedAtUtc > knowledgeCutoff)
            return new(false, "The exercise notice was approved after the scenario's knowledge cutoff and cannot inform it.", notice);
        if (notice.Side != selection.Side || !string.Equals(notice.StreamId, selection.StreamId, StringComparison.Ordinal)
            || notice.ExerciseDate != selection.ExerciseDate || notice.NoticeDate != selection.NoticeDate
            || (notice.Amount is { } amount && amount != selection.Amount))
            return new(false, "The selected exercise does not restate the approved notice's side, stream, dates and amount.", notice);
        if (entry is null)
            return new(false, "The contract has no exercise entry for the selected side and start date, so the noticed price cannot be checked.", notice);
        if (entry.MakeWhole is not null)
            return new(false, "The exercise entry is priced by a make-whole formula; a noticed fixed price cannot be verified against a calculated price, so the notice stays hypothetical until make-whole notice verification exists.", notice);
        if (entry.CleanPrice is not { } cleanPrice)
            return new(false, "The exercise entry declares no fixed price to verify the noticed price against.", notice);
        if (notice.Price != cleanPrice)
            return new(false, $"The approved notice states price {notice.Price} but the contract's exercise entry declares {cleanPrice}; the scenario would redeem at a price the notice does not support.", notice);
        return new(true, "Approved notice evidence matches the selected exercise and the contract's exercise price.", notice);
    }

    /// <summary>
    /// Takes the cross-process lock for one notice file. The lock file is opened exclusively and kept until
    /// disposal; a competing host retries briefly rather than failing outright.
    /// </summary>
    private static async Task<FileStream> AcquireFileLockAsync(string path, CancellationToken ct)
    {
        var lockPath = path + ".lock";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
            }
            catch (IOException) when (attempt < 200)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Evidence identity for write-once retries: the stated economics, source and recorder, never the clock.</summary>
    private static string Identity(BondExerciseNoticeDto n)
        => string.Join("|", n.StreamId, n.Side, n.NoticeDate, n.ExerciseDate, n.Price, n.Amount, n.SourceDocumentSha256, n.ReceivedDate, n.SourceReference, n.RecordedBy);

    private string FilePath(Guid securityId, Guid noticeId)
    {
        if (securityId == Guid.Empty || noticeId == Guid.Empty)
            throw new ArgumentException("Non-empty security and notice identities are required.");
        return Path.Combine(_root, securityId.ToString("N"), noticeId.ToString("N") + ".json");
    }

    private static async Task<BondExerciseNoticeDto> ReadAsync(string path, CancellationToken ct)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous);
        var notice = await JsonSerializer.DeserializeAsync(input, BondExerciseNoticeJsonContext.Default.BondExerciseNoticeDto, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Empty exercise notice.");
        if (notice.Validate().Count > 0)
            throw new InvalidDataException("Retained exercise notice is invalid.");
        return notice;
    }

    private static async Task WriteAsync(string path, BondExerciseNoticeDto notice, bool createNew, CancellationToken ct)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(file, notice, BondExerciseNoticeJsonContext.Default.BondExerciseNoticeDto, ct).ConfigureAwait(false);
                await file.FlushAsync(ct).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: !createNew);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
