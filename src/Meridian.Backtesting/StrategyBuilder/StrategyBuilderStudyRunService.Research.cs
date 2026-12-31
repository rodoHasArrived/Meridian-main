using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>The original study data-root lease, FIFO, gate, cancellation source and queue budget serve both job kinds.</summary>
public sealed partial class StrategyBuilderStudyRunService
{
    public async Task<ResearchAttempt> SubmitResearchAsync(ResearchScope scope, string actor, string projectId, string experimentId,
        ResearchSubmission submission, CancellationToken ct = default)
    {
        var service = projects ?? throw WorkerOffline();
        var job = await service.PrepareAsync(scope, actor, projectId, experimentId, submission, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await service.Store.FindJobAsync(scope, job.Attempt.AttemptId, ct).ConfigureAwait(false) is { } prior)
                return WithProgress(ResearchProjectService.SameSubmission(prior, job.Attempt.RequestFingerprint));
            if (!_accepting)
                throw WorkerOffline();
            var (studies, _) = await store.ListAsync(scope.TenantId, scope.CompanyId, ct).ConfigureAwait(false);
            if (Outstanding(studies, scope.TenantId, scope.CompanyId) >= MaxOutstanding)
                throw new ResearchException(ResearchErrorCode.QueueFull, $"Your company has {MaxOutstanding} outstanding studies or research attempts.");

            await service.EnqueueAsync(job, ct).ConfigureAwait(false);
            _pending.Add(RunKey.Of(job));
            _wake.Release();
            // Once the durable queue write succeeds, even a disconnected client must not
            // strand the job. Startup and completion both repair a missing index entry.
            await service.Store.IndexAttemptAsync(job, ct).ConfigureAwait(false);
            return job.Attempt;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ResearchAttempt> GetResearchAttemptAsync(ResearchScope scope, string projectId, string experimentId,
        string attemptId, CancellationToken ct = default)
    {
        var job = await (projects ?? throw WorkerOffline()).Store.RequireJobAsync(scope, projectId, experimentId, attemptId, ct)
            .ConfigureAwait(false);
        return WithProgress(job);
    }

    public async Task<ResearchAttempt> CancelResearchAsync(ResearchScope scope, string actor, string projectId,
        string experimentId, string attemptId, CancellationToken ct = default)
    {
        var service = projects ?? throw WorkerOffline();
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var job = await service.Store.RequireJobAsync(scope, projectId, experimentId, attemptId, ct).ConfigureAwait(false);
            var attempt = job.Attempt;
            if (attempt.Status is not (StrategyBuilderStudyRunStatus.Queued or StrategyBuilderStudyRunStatus.Running))
                return attempt;
            if (!_accepting)
                throw WorkerOffline();
            var key = RunKey.Of(job);
            if (attempt.CancelRequestedAt is null)
            {
                var now = _clock.GetUtcNow();
                attempt = attempt with { CancelRequestedAt = now, CancelRequestedBy = actor };
                if (attempt.Status == StrategyBuilderStudyRunStatus.Queued)
                {
                    attempt = attempt with { Status = StrategyBuilderStudyRunStatus.Cancelled, CompletedAt = now };
                    await service.Store.FinishAsync(new(job with { Attempt = attempt }), ct).ConfigureAwait(false);
                    _pending.Remove(key);
                    return attempt;
                }
                await service.Store.WriteActiveAsync(job with { Attempt = attempt }, replace: true, ct).ConfigureAwait(false);
            }
            if (_active is { } active && active.Key == key)
                await active.Stop.CancelAsync().ConfigureAwait(false);
            return attempt;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int Outstanding(IReadOnlyList<StrategyBuilderStudyRunRecord> studies, string tenantId, string companyId)
    {
        bool Here(RunKey key) => key.IsResearch && key.TenantId == tenantId && key.CompanyId == companyId;
        return studies.Count(static item => !item.IsFinished) + _pending.Count(Here) + (_active is { } current && Here(current.Key) ? 1 : 0);
    }

    private ResearchAttempt WithProgress(ResearchJob job) =>
        job.Attempt.Status == StrategyBuilderStudyRunStatus.Running && _active is { } active && active.Key == RunKey.Of(job)
            ? job.Attempt with { Progress = active.ResearchStage } : job.Attempt;

    private static ResearchException WorkerOffline() =>
        new(ResearchErrorCode.WorkerUnavailable, "This host does not currently hold the background study worker lease.");

    private async Task RecoverResearchAsync(ResearchProjectService service, bool lastTry, CancellationToken ct)
    {
        await foreach (var job in service.Store.ActiveJobsAsync(logger, lastTry, ct).ConfigureAwait(false))
        {
            if (job.Attempt.Status == StrategyBuilderStudyRunStatus.Queued)
            {
                _pending.Add(RunKey.Of(job));
                continue;
            }
            try
            {
                var outcome = await service.RecoverAsync(job, ct).ConfigureAwait(false);
                await service.Store.FinishAsync(outcome, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ResearchProjectStore.SkipOnRecovery(ex, lastTry))
            {
                logger.LogError(ex, "Research attempt {AttemptId} could not be verified during recovery and was left untouched", job.Attempt.AttemptId);
            }
        }
    }

    private async Task<Func<ActiveRun, CancellationToken, Task>?> StartResearchAsync(RunKey key, CancellationToken ct)
    {
        var service = projects ?? throw WorkerOffline();
        try
        {
            var job = await service.Store.FindJobAsync(new(key.TenantId, key.CompanyId), key.RunId, ct).ConfigureAwait(false);
            if (job?.Attempt.Status != StrategyBuilderStudyRunStatus.Queued || RunKey.Of(job) != key)
                return null;
            var now = _clock.GetUtcNow();
            var reservesRecord = job.Attempt.Kind == ResearchAttemptKind.RecordBacktest || job.Attempt.SourceEvidenceId is not null;
            var started = job with
            {
                Attempt = job.Attempt with { Status = StrategyBuilderStudyRunStatus.Running, StartedAt = now },
                ReservedRecordId = reservesRecord ? StrategyBuilderEvidenceStore.NewId(now) : null
            };
            await service.Store.WriteActiveAsync(started, replace: true, ct).ConfigureAwait(false);
            return (active, stoppingToken) => RunResearchAsync(service, started, active, stoppingToken);
        }
        catch (ResearchException)
        {
            logger.LogError("Research attempt {AttemptId} failed verification and was not started", key.RunId);
            return null;
        }
    }

    private async Task RunResearchAsync(ResearchProjectService service, ResearchJob job, ActiveRun active, CancellationToken stoppingToken)
    {
        ResearchCompletion outcome;
        try
        {
            using var scope = backtests.UseScope(job.Scope.TenantId, job.Scope.CompanyId);
            outcome = await service.RunAsync(job, stage => active.ResearchStage = stage, active.Stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException) when (active.Stop.IsCancellationRequested)
        {
            outcome = new(job with
            {
                Attempt = job.Attempt with
                {
                    Status = StrategyBuilderStudyRunStatus.Cancelled,
                    CompletedAt = _clock.GetUtcNow()
                }
            });
        }
        catch (ResearchException ex)
        {
            outcome = service.Failed(job, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Research attempt {AttemptId} could not be completed", job.Attempt.AttemptId);
            outcome = service.Failed(job, "The backtest could not be completed.");
        }

        active.ResearchStage = ResearchProgress.Saving;
        await RetryAsync(async ct =>
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = await service.Store.FindJobAsync(job.Scope, job.Attempt.AttemptId, ct).ConfigureAwait(false);
                if (current?.Attempt.Status == StrategyBuilderStudyRunStatus.Completed)
                {
                    // The large write won. A late cancellation or retry cannot change its receipt.
                    var committed = await service.Store.ResultAsync(job, ct).ConfigureAwait(false) ?? throw ResearchException.Damaged();
                    await service.Store.FinishAsync(committed, ct).ConfigureAwait(false);
                    return;
                }
                if (current?.Attempt.Status != StrategyBuilderStudyRunStatus.Running
                    || current.Attempt.RequestFingerprint != job.Attempt.RequestFingerprint)
                    return;

                // A recorded result or check can win a late cancellation. Keep the request and
                // the actual outcome. A client cannot withdraw an already appended record.
                var receipt = outcome.Job.Attempt with
                {
                    CancelRequestedAt = current.Attempt.CancelRequestedAt,
                    CancelRequestedBy = current.Attempt.CancelRequestedBy
                };
                var final = outcome with { Job = outcome.Job with { Attempt = receipt } };
                try
                {
                    await service.Store.FinishAsync(final, ct).ConfigureAwait(false);
                }
                catch (ResearchException ex) when (ex.Error.Code == ResearchErrorCode.InvalidRequest)
                {
                    var failed = service.Failed(final.Job with { Attempt = receipt with { ResultId = null } }, ex.Message, receipt.ReproductionCheckId);
                    await service.Store.FinishAsync(failed, ct).ConfigureAwait(false);
                }
            }
            catch (ResearchException)
            {
                logger.LogError("Research attempt {AttemptId} failed verification while storing its outcome and was left untouched", job.Attempt.AttemptId);
            }
            finally
            {
                _gate.Release();
            }
        }, "store the outcome of a research attempt", stoppingToken).ConfigureAwait(false);
    }
}
