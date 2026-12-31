using System.Text.Json;
using Meridian.Core.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Runs walk-forward studies and research project attempts, one at a time in submission order, so a
/// researcher can leave the page and return to the progress or the result.
/// </summary>
/// <remarks>
/// Records survive a restart; running work does not. A study that was running when the host stopped
/// becomes <see cref="StrategyBuilderStudyRunStatus.Interrupted"/> at the next start and is not run
/// again by itself. One process at a time does this work for a data root: it holds a lock file for
/// as long as it runs, and any other host can read the studies but not start or cancel them.
/// Each study reads retained inputs as the tenant and company it was submitted for, never as
/// whichever ran before it. Research only: a stored result is not evidence and grants no authority
/// to trade.
/// </remarks>
public sealed partial class StrategyBuilderStudyRunService(
    StrategyBuilderStudyRunStore store,
    StrategyBuilderResearchService research,
    StrategyBuilderBacktestService backtests,
    ILogger<StrategyBuilderStudyRunService> logger,
    TimeProvider? timeProvider = null,
    ResearchProjectService? projects = null) : BackgroundService
{
    /// <summary>Most studies one tenant and company may have waiting or running.</summary>
    public const int MaxOutstanding = 5;

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often start-up tries to read every record before it leaves out the ones it cannot read, so
    /// one locked file does not stop everyone's studies.
    /// </summary>
    private const int RecoveryReadAttempts = 10;

    /// <summary>How often a queue that cannot start is looked at again, for a desktop host whose signed-in company changes.</summary>
    private static readonly TimeSpan IdleRecheck = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Held for every change of a record, the pending list, the active study and <see cref="_accepting"/>.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly List<RunKey> _pending = [];
    private volatile ActiveRun? _active;
    private volatile bool _accepting;
    private int _recoveryAttempts;

    /// <summary>True while this host holds the worker lock and can start and cancel studies.</summary>
    public bool AcceptingRuns => _accepting;

    /// <summary>The company's studies, newest first. Reads records only.</summary>
    public async Task<StrategyBuilderStudyRunList> ListAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var (records, unreadable) = await store.ListAsync(tenantId, companyId, ct).ConfigureAwait(false);
        var outstandingSeen = false;
        var runs = new List<StrategyBuilderStudyRunSummary>(records.Count);
        foreach (var record in records)
        {
            runs.Add(Summarize(record, outstandingSeen));
            outstandingSeen |= !record.IsFinished;
        }

        runs.Reverse();
        return new StrategyBuilderStudyRunList(runs, unreadable, AcceptingRuns);
    }

    /// <summary>One study with its request, or whether its record cannot be read.</summary>
    public async Task<(StrategyBuilderStudyRunDetail? Detail, bool Unreadable)> GetAsync(
        string tenantId, string companyId, string runId, CancellationToken ct = default)
    {
        var (record, unreadable) = await store.ReadAsync(tenantId, companyId, runId, ct).ConfigureAwait(false);
        return (record is null ? null : new StrategyBuilderStudyRunDetail(await SummarizeAsync(record, ct).ConfigureAwait(false), record.Request), unreadable);
    }

    /// <summary>
    /// The stored result of a completed study. No result with a completed run means the file is
    /// missing or is not the one that was stored.
    /// </summary>
    public async Task<(StrategyBuilderStudyRunStatus? Status, byte[]? Result, bool Unreadable)> ReadResultAsync(
        string tenantId, string companyId, string runId, CancellationToken ct = default)
    {
        var (record, unreadable) = await store.ReadAsync(tenantId, companyId, runId, ct).ConfigureAwait(false);
        return record is null
            ? (null, null, unreadable)
            : (record.Status,
                record.Status == StrategyBuilderStudyRunStatus.Completed ? await store.ReadResultAsync(record, ct).ConfigureAwait(false) : null,
                false);
    }

    /// <summary>
    /// Stores a study to be run. The same identifier with the same request returns the study
    /// already stored. A study that could not run is refused here, before anything is stored.
    /// </summary>
    public async Task<StrategyBuilderStudyRunSubmission> SubmitAsync(
        string tenantId, string companyId, string actor, Guid submissionId, StrategyBuilderWalkForwardRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        if (submissionId == Guid.Empty)
            throw new ArgumentException("A submission identifier is required.", nameof(submissionId));

        var runId = submissionId.ToString("N");
        if (await FindSubmittedAsync(tenantId, companyId, runId, request, ct).ConfigureAwait(false) is { } earlier)
            return earlier;
        if (!AcceptingRuns)
            return new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.NotAccepting);

        var plan = await research.PlanWalkForwardAsync(request, ct).ConfigureAwait(false);
        if (plan.Refusal is not null)
            return new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.Refused, Refusal: plan.Refusal);
        if (Bytes(request).Length > StrategyBuilderStudyRunStore.MaxRequestBytes)
        {
            return new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.Refused, Refusal: new StrategyBuilderWalkForwardResponse(
                plan.Validation, request.Objective,
                Error: $"The study's settings are larger than {StrategyBuilderStudyRunStore.MaxRequestBytes / 1024} KB, which is too large to keep for a background run. Run it on the page instead."));
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await FindSubmittedAsync(tenantId, companyId, runId, request, ct).ConfigureAwait(false) is { } raced)
                return raced;
            if (!_accepting)
                return new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.NotAccepting);
            var (records, _) = await store.ListAsync(tenantId, companyId, ct).ConfigureAwait(false);
            if (Outstanding(records, tenantId, companyId) >= MaxOutstanding)
                return new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.QueueFull);

            var record = new StrategyBuilderStudyRunRecord(
                StrategyBuilderStudyRunStore.RecordVersion, runId, tenantId, companyId, StrategyBuilderStudyRunStatus.Queued,
                string.IsNullOrWhiteSpace(actor) ? "unknown" : actor, _clock.GetUtcNow(), request, plan.Windows.Count, plan.BacktestsPlanned);
            await store.WriteAsync(record, ct).ConfigureAwait(false);
            _pending.Add(RunKey.Of(record));
            _wake.Release();
            return new StrategyBuilderStudyRunSubmission(
                StrategyBuilderStudyRunSubmitStatus.Accepted, Summarize(record, records.Any(static existing => !existing.IsFinished)));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Cancels a waiting study at once, or asks a running one to stop. A finished study is
    /// returned as it is.
    /// </summary>
    public async Task<(bool Accepting, StrategyBuilderStudyRunSummary? Run)> CancelAsync(
        string tenantId, string companyId, string actor, string runId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (record, _) = await store.ReadAsync(tenantId, companyId, runId, ct).ConfigureAwait(false);
            if (record is null || record.IsFinished)
                return (true, record is null ? null : Summarize(record, false));
            if (!_accepting)
                return (false, null);

            var key = RunKey.Of(record);
            if (record.CancelRequestedAt is null)
            {
                var now = _clock.GetUtcNow();
                var waiting = record.Status == StrategyBuilderStudyRunStatus.Queued;
                record = record with
                {
                    Status = waiting ? StrategyBuilderStudyRunStatus.Cancelled : record.Status,
                    CancelRequestedAt = now,
                    CancelRequestedBy = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                    FinishedAt = waiting ? now : null
                };
                await store.WriteAsync(record, ct).ConfigureAwait(false);
                if (waiting)
                {
                    _pending.Remove(key);
                    await PruneAsync(record).ConfigureAwait(false);
                }
            }

            if (_active is { } active && active.Key == key)
                await active.Stop.CancelAsync().ConfigureAwait(false);
            return (true, Summarize(record, false));
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        FileStream? workerLock = null;
        try
        {
            workerLock = await TakeWorkerLockAsync(stoppingToken).ConfigureAwait(false);
            await RetryAsync(RecoverAsync, "recover stored background studies", stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!await RunNextAsync(stoppingToken).ConfigureAwait(false))
                        await _wake.WaitAsync(IdleRecheck, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // One study's trouble must not stop the ones after it, or the host.
                    logger.LogError(ex, "The background study worker met an error and will try again");
                    await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown. A study that was running stays Running on disk until the next start names it.
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _accepting = false;
            workerLock?.Dispose();
            _gate.Release();
        }
    }

    private async Task<FileStream> TakeWorkerLockAsync(CancellationToken ct)
    {
        var reported = false;
        while (true)
        {
            try
            {
                return await ExclusiveFileLock.AcquireAsync(store.WorkerLockPath, LockWait, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (!reported)
                    logger.LogWarning(ex, "Background studies are not running on this host because it does not hold the worker lock; it will keep trying");
                reported = true;
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Names the studies the last host left running and queues the ones that never started. When
    /// the host stopped is unknown, so an interrupted study gets no finish time.
    /// </summary>
    private async Task RecoverAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _pending.Clear();
            var interrupted = 0;
            var lastAttempt = ++_recoveryAttempts >= RecoveryReadAttempts;
            foreach (var record in await store.ListAllAsync(throwOnReadFailure: !lastAttempt, ct).ConfigureAwait(false))
            {
                if (record.Status == StrategyBuilderStudyRunStatus.Queued)
                {
                    _pending.Add(RunKey.Of(record));
                }
                else if (record.Status == StrategyBuilderStudyRunStatus.Running)
                {
                    await store.WriteAsync(record with
                    {
                        Status = record.CancelRequestedAt is null ? StrategyBuilderStudyRunStatus.Interrupted : StrategyBuilderStudyRunStatus.Cancelled,
                        InterruptionNoticedAt = _clock.GetUtcNow()
                    }, ct).ConfigureAwait(false);
                    store.DeleteResult(record);
                    interrupted++;
                }
            }

            if (projects is not null)
            {
                await RecoverResearchAsync(projects, lastAttempt, ct).ConfigureAwait(false);
                _pending.Sort(static (left, right) =>
                {
                    var order = left.SubmittedAt.CompareTo(right.SubmittedAt);
                    return order != 0 ? order : string.CompareOrdinal(left.RunId, right.RunId);
                });
            }

            try
            {
                store.DeleteOrphanResults();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Results with no study record could not be removed; they are not served");
            }

            if (interrupted > 0)
                logger.LogWarning("{Interrupted} background studies were running when the host last stopped and were not restarted", interrupted);
            _accepting = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs the oldest study this host may run. False when there is none.</summary>
    private async Task<bool> RunNextAsync(CancellationToken stoppingToken)
    {
        Func<ActiveRun, CancellationToken, Task> execute;
        ActiveRun active;
        await _gate.WaitAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            // A desktop host signed in to one company leaves another company's studies waiting.
            var index = _pending.FindIndex(key => backtests.CanUseScope(key.TenantId, key.CompanyId));
            if (index < 0)
                return false;
            var key = _pending[index];
            try
            {
                var work = key.IsResearch
                    ? await StartResearchAsync(key, stoppingToken).ConfigureAwait(false)
                    : await StartStudyAsync(key, stoppingToken).ConfigureAwait(false);
                if (work is null)
                {
                    _pending.RemoveAt(index);
                    return true;
                }
                execute = work;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not readable right now. It keeps its place in the queue, behind the studies that can run.
                _pending.RemoveAt(index);
                _pending.Add(key);
                throw;
            }

            _pending.RemoveAt(index);
            _active = active = new ActiveRun(key, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await execute(active, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _active = null;
            active.Stop.Dispose();
            _gate.Release();
        }

        return true;
    }

    private async Task<Func<ActiveRun, CancellationToken, Task>?> StartStudyAsync(RunKey key, CancellationToken ct)
    {
        var (stored, damaged) = await store.ReadForWorkerAsync(key.TenantId, key.CompanyId, key.RunId, ct).ConfigureAwait(false);
        if (stored is not { Status: StrategyBuilderStudyRunStatus.Queued })
        {
            if (damaged)
                logger.LogError("The record of background study {RunId} is damaged, so the study was not run", key.RunId);
            return null;
        }

        // Stored as running before the first backtest, so a crash can never leave it looking unstarted.
        var record = stored with { Status = StrategyBuilderStudyRunStatus.Running, StartedAt = _clock.GetUtcNow() };
        await store.WriteAsync(record, ct).ConfigureAwait(false);
        return async (active, stoppingToken) =>
        {
            if (await RunAsync(record, active, stoppingToken).ConfigureAwait(false) is { } outcome)
                await FinishAsync(outcome, stoppingToken).ConfigureAwait(false);
        };
    }

    /// <summary>Runs one study as its own tenant and company. Null when the host is stopping.</summary>
    private async Task<RunOutcome?> RunAsync(StrategyBuilderStudyRunRecord record, ActiveRun active, CancellationToken stoppingToken)
    {
        RunOutcome Failed(string message) => new(record, StrategyBuilderStudyRunStatus.Failed, message);
        try
        {
            StrategyBuilderWalkForwardResponse response;
            using (backtests.UseScope(record.TenantId, record.CompanyId))
                response = await research.WalkForwardAsync(record.Request, active, active.Stop.Token).ConfigureAwait(false);

            if (response.Windows is not { } windows)
                return Failed(response.Error ?? "The study produced no result.");

            // Every window failing is a failed study, not a result with nothing in it.
            if (windows.All(static window => window.Test?.Summary is null))
                return Failed($"No window produced a test result. {windows.FirstOrDefault(static window => window.Error is not null)?.Error}".TrimEnd());

            var result = JsonSerializer.SerializeToUtf8Bytes(response, StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardResponse);
            return result.Length > StrategyBuilderStudyRunStore.MaxResultBytes
                ? Failed($"The study finished, but its result is larger than {StrategyBuilderStudyRunStore.MaxResultBytes / (1024 * 1024)} MB and was not kept. Use fewer windows.")
                : new RunOutcome(record, StrategyBuilderStudyRunStatus.Completed, Result: result);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException) when (active.Stop.IsCancellationRequested)
        {
            return new RunOutcome(record, StrategyBuilderStudyRunStatus.Cancelled);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Background study {RunId} could not be completed", record.RunId);
            return Failed("The study could not be completed.");
        }
    }

    /// <summary>Stores the outcome, trying again until it is stored or the host stops. Until then the study still reads as running.</summary>
    private Task FinishAsync(RunOutcome outcome, CancellationToken stoppingToken) =>
        RetryAsync(
            async ct =>
            {
                var hash = outcome.Result is { } result ? await store.WriteResultAsync(outcome.Record, result, ct).ConfigureAwait(false) : null;
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Read again: a cancel request may have been stored while the study ran.
                    var (stored, damaged) = await store.ReadForWorkerAsync(
                        outcome.Record.TenantId, outcome.Record.CompanyId, outcome.Record.RunId, ct).ConfigureAwait(false);
                    if (damaged)
                    {
                        logger.LogError("The record of background study {RunId} is damaged and was left as it is; its outcome was not stored", outcome.Record.RunId);
                        return;
                    }

                    var finished = (stored ?? outcome.Record) with
                    {
                        Status = outcome.Status,
                        FinishedAt = _clock.GetUtcNow(),
                        Message = outcome.Message,
                        ResultSha256 = hash
                    };
                    await store.WriteAsync(finished, ct).ConfigureAwait(false);
                    await PruneAsync(finished).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            },
            "store the outcome of a background study",
            stoppingToken);

    private async Task PruneAsync(StrategyBuilderStudyRunRecord record)
    {
        try
        {
            await store.PruneAsync(record.TenantId, record.CompanyId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Old background studies could not be removed; the next finished study will try again");
        }
    }

    private async Task RetryAsync(Func<CancellationToken, Task> work, string purpose, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await work(stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not {Purpose}; trying again", purpose);
                await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<StrategyBuilderStudyRunSubmission?> FindSubmittedAsync(
        string tenantId, string companyId, string runId, StrategyBuilderWalkForwardRequest request, CancellationToken ct)
    {
        var (record, unreadable) = await store.ReadAsync(tenantId, companyId, runId, ct).ConfigureAwait(false);
        if (record is null)
            return unreadable ? new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.Conflict) : null;
        return Bytes(record.Request).AsSpan().SequenceEqual(Bytes(request))
            ? new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.Accepted, await SummarizeAsync(record, ct).ConfigureAwait(false))
            : new StrategyBuilderStudyRunSubmission(StrategyBuilderStudyRunSubmitStatus.Conflict);
    }

    private static byte[] Bytes(StrategyBuilderWalkForwardRequest request) =>
        JsonSerializer.SerializeToUtf8Bytes(request, StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardRequest);

    private async Task<StrategyBuilderStudyRunSummary> SummarizeAsync(StrategyBuilderStudyRunRecord record, CancellationToken ct)
    {
        if (record.Status != StrategyBuilderStudyRunStatus.Queued)
            return Summarize(record, false);
        var (records, _) = await store.ListAsync(record.TenantId, record.CompanyId, ct).ConfigureAwait(false);
        return Summarize(record, records.TakeWhile(other => other.RunId != record.RunId).Any(static other => !other.IsFinished));
    }

    private StrategyBuilderStudyRunSummary Summarize(StrategyBuilderStudyRunRecord record, bool behindOwnStudy)
    {
        var backtest = record.Request.Backtest!;
        return new StrategyBuilderStudyRunSummary(
            record.RunId, record.Status, backtest.Definition!.Name, backtest.From, backtest.To, record.Request.Objective,
            record.SubmittedBy, record.SubmittedAt, record.Windows, record.BacktestsPlanned, record.StartedAt, record.FinishedAt,
            record.InterruptionNoticedAt, record.CancelRequestedAt, record.CancelRequestedBy, record.Message,
            record.Status == StrategyBuilderStudyRunStatus.Running && _active is { } active && active.Key == RunKey.Of(record) ? active.Latest : null,
            record.Status == StrategyBuilderStudyRunStatus.Queued && behindOwnStudy);
    }

    /// <summary>Which study: the identifier is only unique within its tenant and company.</summary>
    private sealed record RunKey(string TenantId, string CompanyId, string RunId, DateTimeOffset SubmittedAt, bool IsResearch = false)
    {
        public static RunKey Of(StrategyBuilderStudyRunRecord record) =>
            new(record.TenantId, record.CompanyId, record.RunId, record.SubmittedAt);
        public static RunKey Of(ResearchJob job) =>
            new(job.Scope.TenantId, job.Scope.CompanyId, job.Attempt.AttemptId, job.Attempt.SubmittedAt, true);
    }

    private sealed record RunOutcome(
        StrategyBuilderStudyRunRecord Record, StrategyBuilderStudyRunStatus Status, string? Message = null, byte[]? Result = null);

    /// <summary>The running study. Reports arrive from several threads, so the furthest seen is kept.</summary>
    private sealed class ActiveRun(RunKey key, CancellationTokenSource stop) : IProgress<StrategyBuilderStudyProgress>
    {
        private readonly Lock _sync = new();
        private StrategyBuilderStudyProgress? _latest;

        public RunKey Key { get; } = key;

        public CancellationTokenSource Stop { get; } = stop;

        public ResearchProgress? ResearchStage
        {
            get { lock (_sync) return _stage; }
            set { lock (_sync) _stage = value; }
        }
        private ResearchProgress? _stage;

        public StrategyBuilderStudyProgress? Latest
        {
            get { lock (_sync) return _latest; }
        }

        public void Report(StrategyBuilderStudyProgress value)
        {
            lock (_sync)
            {
                _latest = value with
                {
                    WindowsCompleted = Math.Max(value.WindowsCompleted, _latest?.WindowsCompleted ?? 0),
                    BacktestsFinished = Math.Max(value.BacktestsFinished, _latest?.BacktestsFinished ?? 0)
                };
            }
        }
    }
}
