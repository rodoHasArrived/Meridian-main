using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>ReservedRecordId is private until the evidence store confirms publication.</summary>
internal sealed record ResearchJob(
    ResearchScope Scope, ResearchAttempt Attempt, string ConfigurationHash, string? ReservedRecordId = null);

internal sealed record ResearchCompletion(ResearchJob Job, ResearchHistoricalResult? Result = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ResearchJob))]
[JsonSerializable(typeof(ResearchCompletion))]
internal sealed partial class ResearchStoreJsonContext : JsonSerializerContext;

internal sealed partial class ResearchProjectStore
{
    private static readonly ResearchStoreJsonContext Records = ResearchStoreJsonContext.Default;

    // The immutable submission key is company-wide. Reusing it in another experiment conflicts
    // even though the request URL differs. The client never chooses an attempt or result ID.
    internal static string AttemptId(ResearchScope scope, Guid submissionId) =>
        Sha256Digest.ComputeUtf8($"research-attempt/v1|{scope.Key}|{submissionId:N}")[..32];

    internal async Task<ResearchJob?> FindJobAsync(ResearchScope scope, string attemptId, CancellationToken ct)
    {
        if (await ReceiptAsync(finished: true).ConfigureAwait(false) is { } finished)
            return finished;

        var active = await ReceiptAsync(finished: false).ConfigureAwait(false);
        // The embedded receipt is authoritative as soon as the result commits. This covers
        // both a partial handoff and a lost compact receipt without re-running the backtest.
        var committed = await ReadCommittedAsync(scope, attemptId, ct).ConfigureAwait(false);
        if (committed is not null)
        {
            if (active is not null && !SameJob(active, committed.Job))
                throw ResearchException.Damaged();
            return committed.Job;
        }
        // Completion can publish and remove the active receipt between the first two reads.
        return active ?? await ReceiptAsync(finished: true).ConfigureAwait(false);

        async Task<ResearchJob?> ReceiptAsync(bool finished)
        {
            var job = await ReadAsync(JobPath(scope, attemptId, finished), Records.ResearchJob, ct).ConfigureAwait(false);
            if (job is not null && (!Matches(job, scope.Key, attemptId) || job.Scope != scope
                || finished != IsTerminal(job.Attempt.Status)))
                throw ResearchException.Damaged();
            return job;
        }
    }

    internal async Task<ResearchJob> RequireJobAsync(ResearchScope scope, string projectId, string experimentId,
        string attemptId, CancellationToken ct)
    {
        var job = await FindJobAsync(scope, attemptId, ct).ConfigureAwait(false);
        return job is not null && job.Attempt.ProjectId == projectId && job.Attempt.ExperimentId == experimentId
            ? job : throw ResearchException.Missing();
    }

    internal async Task<ResearchPage<ResearchAttempt>> ListAttemptsAsync(ResearchScope scope, string projectId,
        string experimentId, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        // The chronological index spans all states. Even a damaged active receipt in
        // another experiment must not keep this experiment's history from opening.
        ct.ThrowIfCancellationRequested();
        var history = History(scope, projectId, experimentId);
        var keys = Directory.Exists(history)
            ? Directory.EnumerateFiles(history, "*.ref").Select(path => Path.GetFileNameWithoutExtension(path))
            : [];
        var page = new List<ResearchAttempt>(limit);
        foreach (var key in keys.OrderDescending(StringComparer.Ordinal).Skip(offset))
        {
            ct.ThrowIfCancellationRequested();
            if (page.Count == limit)
                return new(page, offset, checked(offset + limit));
            if (key.Length != 52 || !StrategyBuilderStudyRunStore.IsRunId(key[20..]))
                throw ResearchException.Damaged();
            var job = await FindJobAsync(scope, key[20..], ct).ConfigureAwait(false);
            if (job is null || job.Attempt.ProjectId != projectId || job.Attempt.ExperimentId != experimentId
                || IndexKey(job.Attempt) != key)
                throw ResearchException.Damaged();
            page.Add(job.Attempt);
        }
        return new(page, offset, null);
    }

    private static string IndexKey(ResearchAttempt attempt) =>
        attempt.SubmittedAt.UtcTicks.ToString("D19", CultureInfo.InvariantCulture) + "-" + attempt.AttemptId;

    private string History(ResearchScope scope, string projectId, string experimentId) =>
        PathFor(scope, "history", Id(projectId), Id(experimentId));

    private static bool IsTerminal(StrategyBuilderStudyRunStatus status) =>
        status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running);

    internal Task WriteActiveAsync(ResearchJob job, bool replace, CancellationToken ct) =>
        WriteAsync(JobPath(job.Scope, job.Attempt.AttemptId, finished: false), job, Records.ResearchJob, ct, replace);

    internal async Task<ResearchCompletion?> ResultAsync(ResearchJob job, CancellationToken ct)
    {
        var completion = await ReadCommittedAsync(job.Scope, job.Attempt.AttemptId, ct).ConfigureAwait(false);
        if (completion is not null && (!SameJob(job, completion.Job)
            || (IsTerminal(job.Attempt.Status) && job != completion.Job)))
            throw ResearchException.Damaged();
        return completion;
    }

    private static bool SameJob(ResearchJob original, ResearchJob finished) =>
        original.Scope == finished.Scope && original.ConfigurationHash == finished.ConfigurationHash
        && original.Attempt.AttemptId == finished.Attempt.AttemptId
        && original.Attempt.RequestFingerprint == finished.Attempt.RequestFingerprint
        && original.Attempt.ExperimentId == finished.Attempt.ExperimentId && original.Attempt.ProjectId == finished.Attempt.ProjectId
        && original.Attempt.SubmittedAt == finished.Attempt.SubmittedAt && original.Attempt.SubmittedBy == finished.Attempt.SubmittedBy
        && original.ReservedRecordId == finished.ReservedRecordId;

    private async Task<ResearchCompletion?> ReadCommittedAsync(ResearchScope scope, string id, CancellationToken ct)
    {
        var completion = await ReadAsync(ResultPath(scope, id), Records.ResearchCompletion, ct,
            StrategyBuilderStudyRunStore.MaxResultBytes).ConfigureAwait(false);
        if (completion is null)
            return null;
        if (completion.Job is not { Attempt: { Status: StrategyBuilderStudyRunStatus.Completed } receipt }
            || completion.Job.Scope != scope || !Matches(completion.Job, scope.Key, id)
            || completion.Result is not { Backtest.Summary: not null } result
            || result.AttemptId != receipt.AttemptId || result.ExperimentId != receipt.ExperimentId
            || result.ResultId != receipt.ResultId || !StrategyBuilderStudyRunStore.IsRunId(result.ResultId))
            throw ResearchException.Damaged();
        return completion;
    }

    /// <summary>
    /// Commit order matters. If the host stops after the large write, recovery can publish its
    /// embedded receipt. After the compact write, that receipt always wins over the active copy.
    /// </summary>
    internal async Task FinishAsync(ResearchCompletion completion, CancellationToken ct)
    {
        var job = completion.Job;
        var path = JobPath(job.Scope, job.Attempt.AttemptId, finished: true);
        if (!Matches(job, job.Scope.Key, job.Attempt.AttemptId) || !IsTerminal(job.Attempt.Status))
            throw ResearchException.Damaged();
        var resultPath = ResultPath(job.Scope, job.Attempt.AttemptId);
        if (completion.Result is not null)
        {
            if (!File.Exists(resultPath))
                await WriteAsync(resultPath, completion, Records.ResearchCompletion, ct,
                    maximum: StrategyBuilderStudyRunStore.MaxResultBytes).ConfigureAwait(false);
            else if ((await ResultAsync(job, ct).ConfigureAwait(false))?.Job != job)
                throw ResearchException.Damaged();
        }
        else if (job.Attempt.Status == StrategyBuilderStudyRunStatus.Completed || File.Exists(resultPath))
            throw ResearchException.Damaged();

        await IndexAttemptAsync(job, ct).ConfigureAwait(false);
        if (!File.Exists(path))
            await WriteAsync(path, job, Records.ResearchJob, ct).ConfigureAwait(false);
        else if (await ReadAsync(path, Records.ResearchJob, ct).ConfigureAwait(false) != job)
            throw ResearchException.Damaged();

        File.Delete(JobPath(job.Scope, job.Attempt.AttemptId, finished: false));
    }

    /// <summary>Index a durable receipt, without storing mutable job fields a second time.</summary>
    internal async Task IndexAttemptAsync(ResearchJob job, CancellationToken ct)
    {
        var history = History(job.Scope, job.Attempt.ProjectId, job.Attempt.ExperimentId);
        Directory.CreateDirectory(history);
        var marker = Path.Combine(history, IndexKey(job.Attempt) + ".ref");
        EnsurePath(marker);
        if (!File.Exists(marker))
            await AtomicFileWriter.WriteAsync(marker, Array.Empty<byte>(), UnixFileMode.UserRead | UnixFileMode.UserWrite, ct)
                .ConfigureAwait(false);
    }

    /// <summary>Startup is proportional to outstanding jobs. Never resubmit a damaged or finished job.</summary>
    internal async IAsyncEnumerable<ResearchJob> ActiveJobsAsync(ILogger logger, bool lastTry,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var directory in RecoveryPaths(_root, scopes: true, logger, lastTry))
        {
            foreach (var path in RecoveryPaths(Path.Combine(directory, "active"), scopes: false, logger, lastTry))
            {
                ct.ThrowIfCancellationRequested();
                ResearchJob? job;
                try
                {
                    job = await ReadAsync(path, Records.ResearchJob, ct).ConfigureAwait(false);
                    if (job is null || !Matches(job, Path.GetFileName(directory), Path.GetFileNameWithoutExtension(path))
                        || job.Attempt.Status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running))
                        throw ResearchException.Damaged();
                    // The host may have stopped after persisting the queue entry and before indexing it.
                    await IndexAttemptAsync(job, ct).ConfigureAwait(false);
                    var completed = await ReadAsync(JobPath(job.Scope, job.Attempt.AttemptId, finished: true),
                        Records.ResearchJob, ct).ConfigureAwait(false);
                    if (completed is not null)
                    {
                        if (!Matches(completed, job.Scope.Key, job.Attempt.AttemptId)
                            || !IsTerminal(completed.Attempt.Status) || !SameJob(job, completed))
                            throw ResearchException.Damaged();
                        File.Delete(path);
                        continue;
                    }
                }
                catch (Exception ex) when (SkipOnRecovery(ex, lastTry))
                {
                    logger.LogError("An unreadable research attempt was left in storage and will not run");
                    continue;
                }
                yield return job;
            }
        }
    }

    private string[] RecoveryPaths(string path, bool scopes, ILogger logger, bool lastTry)
    {
        try
        {
            EnsurePath(path);
            if (!Directory.Exists(path))
                return [];
            // Check each scope inside its own guard, so a single invalid path cannot disable
            // this host's walk-forward studies or the other companies' worker queues.
            return scopes ? Directory.GetDirectories(path) : Directory.GetFiles(path, "*.json");
        }
        catch (Exception ex) when (SkipOnRecovery(ex, lastTry))
        {
            logger.LogError(ex, "An unreadable research queue was left in storage");
            return [];
        }
    }

    internal static bool SkipOnRecovery(Exception ex, bool lastTry) =>
        ex is ResearchException or InvalidOperationException or InvalidDataException
        || (lastTry && ex is IOException or UnauthorizedAccessException or TimeoutException);

    private static bool Matches(ResearchJob job, string directory, string id) =>
        job is { Scope: not null, Attempt: { } attempt }
        && !string.IsNullOrWhiteSpace(job.Scope.TenantId) && !string.IsNullOrWhiteSpace(job.Scope.CompanyId)
        && job.Scope.Key == directory && id == attempt.AttemptId && id == AttemptId(job.Scope, attempt.SubmissionId)
        && StrategyBuilderStudyRunStore.IsRunId(attempt.ProjectId) && StrategyBuilderStudyRunStore.IsRunId(attempt.ExperimentId)
        && attempt.SubmissionId != Guid.Empty && !string.IsNullOrWhiteSpace(attempt.SubmittedBy)
        && Enum.IsDefined(attempt.Status) && Enum.IsDefined(attempt.Kind)
        && (attempt.Status == StrategyBuilderStudyRunStatus.Completed
            ? StrategyBuilderStudyRunStore.IsRunId(attempt.ResultId) && attempt.CompletedAt is not null
            : attempt.ResultId is null)
        && Sha256Digest.IsCanonical(job.ConfigurationHash)
        && attempt.RequestFingerprint == ResearchProjectService.Fingerprint(job.ConfigurationHash,
            attempt.Kind, attempt.SourceAttemptId, attempt.RetryOfAttemptId);

    private string JobPath(ResearchScope scope, string id, bool finished) =>
        PathFor(scope, finished ? "attempts" : "active", Id(id) + ".json");

    private string ResultPath(ResearchScope scope, string attemptId) => PathFor(scope, "results", Id(attemptId) + ".json");
}
