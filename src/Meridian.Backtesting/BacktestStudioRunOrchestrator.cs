using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Backtesting;

/// <summary>
/// Coordinates Backtest Studio runs across multiple engines while persisting them through the shared strategy-run model.
/// </summary>
public sealed class BacktestStudioRunOrchestrator : IAsyncDisposable
{
    private readonly IStrategyRepository _repository;
    private readonly ILogger<BacktestStudioRunOrchestrator> _logger;
    private readonly IReadOnlyDictionary<StrategyRunEngine, IBacktestStudioEngine> _engines;
    private readonly StrategyArtifactRegistry? _artifacts;
    private readonly string? _hostRoot;
    private readonly IStrategyDecisionTraceStore? _decisionTraces;
    private readonly ConcurrentDictionary<string, BacktestStudioRunHandle> _runHandles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _monitorTasks = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();

    public BacktestStudioRunOrchestrator(
        IStrategyRepository repository,
        IEnumerable<IBacktestStudioEngine> engines,
        ILogger<BacktestStudioRunOrchestrator> logger,
        StrategyArtifactRegistry? artifacts = null,
        StorageOptions? storage = null,
        IStrategyDecisionTraceStore? decisionTraces = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(engines);

        _engines = engines.ToDictionary(static engine => engine.Engine);
        _artifacts = artifacts;
        _hostRoot = storage is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(storage.RootPath));
        _decisionTraces = decisionTraces;
    }

    /// <summary>
    /// Starts a Backtest Studio run, records the initial shared run entry, and monitors completion in the background.
    /// </summary>
    public async Task<BacktestStudioRunHandle> StartAsync(BacktestStudioRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);

        if (!request.TryCreateRequiredEvidenceLoop(out var evidenceLoop, out var validationError))
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        var computedSweepHash = ComputeSweepDefinitionHash(request);
        if (!string.IsNullOrWhiteSpace(request.SweepDefinitionHash) &&
            !string.Equals(request.SweepDefinitionHash, computedSweepHash, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Backtest Studio run request {StrategyId} supplied a sweep definition hash that did not match the canonical value. Persisting canonical hash.",
                request.StrategyId);
        }

        var engine = ResolveEngine(request.Engine);
        var datasetIdentity = await ResolveSealedDatasetAsync(request.NativeRequest, ct).ConfigureAwait(false);
        string? artifactId = null;
        if (_artifacts is not null && request.Strategy is { } strategy)
        {
            var artifact = StrategyArtifact.FromCode(request.StrategyId, strategy,
                request.Parameters ?? new Dictionary<string, string>(), request.NativeRequest, request.DatasetReference);
            artifactId = await _artifacts.RetainAsync(artifact, ct).ConfigureAwait(false);
        }

        // A native engine can begin reading before StartAsync returns the ID needed to record
        // its running dependency. External engines and isolated callers have no host lease.
        using var readLease = engine is MeridianNativeBacktestStudioEngine && _hostRoot is not null
            && string.Equals(_hostRoot, Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.NativeRequest.DataRoot)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? await MarketDataEvidenceLock.AcquireReadLeaseAsync(_hostRoot, ct).ConfigureAwait(false)
            : null;
        var handle = await engine.StartAsync(request, ct).ConfigureAwait(false);

        var entry = StrategyRunEntry.StartWithEvidence(
            request.StrategyId,
            request.StrategyName,
            RunType.Backtest,
            runId: handle.RunId,
            datasetReference: request.DatasetReference,
            feedReference: request.FeedReference,
            engine: handle.Engine.ToString(),
            parameterSet: request.Parameters,
            operatorAcceptanceCriteria: evidenceLoop.OperatorAcceptanceCriteria,
            retainedEvidenceReferences: evidenceLoop.RetainedEvidenceReferences,
            accountingRecordReferences: evidenceLoop.AccountingRecordReferences,
            approvalReferences: evidenceLoop.ApprovalReferences,
            paperValidationReferences: evidenceLoop.PaperValidationReferences,
            governedReportReferences: evidenceLoop.GovernedReportReferences) with
        {
            SweepId = request.SweepId,
            SweepDefinitionHash = computedSweepHash,
            SweepObjective = request.SweepObjective
        };

        if (datasetIdentity is not null)
            entry = entry.WithDatasetIdentity(datasetIdentity);
        if (artifactId is not null)
            entry = entry.WithStrategyArtifact(artifactId);
        await _repository.RecordRunAsync(entry, ct).ConfigureAwait(false);
        _runHandles[handle.RunId] = handle;

        var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var monitorTask = MonitorRunCompletionAsync(entry, handle, engine, request.Strategy, monitorCts);
        if (!_monitorTasks.TryAdd(handle.RunId, monitorTask))
        {
            monitorCts.Cancel();
            monitorCts.Dispose();
            throw new InvalidOperationException($"Backtest Studio run '{handle.RunId}' is already being monitored.");
        }

        _logger.LogInformation(
            "Backtest Studio run started: {RunId} ({StrategyId}, engine {Engine})",
            handle.RunId,
            request.StrategyId,
            handle.Engine);

        return handle;
    }

    /// <summary>
    /// Returns the current status for a previously started Backtest Studio run.
    /// </summary>
    public Task<BacktestStudioRunStatus> GetStatusAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var handle = ResolveHandle(runId);
        var engine = ResolveEngine(handle.Engine);
        return engine.GetStatusAsync(handle.EngineRunHandle, ct);
    }

    /// <summary>
    /// Returns the canonical result for a previously started Backtest Studio run.
    /// </summary>
    public Task<BacktestResult> GetCanonicalResultAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var handle = ResolveHandle(runId);
        var engine = ResolveEngine(handle.Engine);
        return engine.GetCanonicalResultAsync(handle.EngineRunHandle, ct);
    }

    /// <summary>
    /// Requests cancellation for a previously started Backtest Studio run.
    /// </summary>
    public Task CancelAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        var handle = ResolveHandle(runId);
        var engine = ResolveEngine(handle.Engine);
        return engine.CancelAsync(handle.EngineRunHandle, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_shutdown.IsCancellationRequested)
        {
            return;
        }

        _shutdown.Cancel();

        var monitors = _monitorTasks.Values.ToArray();
        try
        {
            await Task.WhenAll(monitors).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            _shutdown.Dispose();
        }
    }

    private async Task MonitorRunCompletionAsync(
        StrategyRunEntry initialEntry,
        BacktestStudioRunHandle handle,
        IBacktestStudioEngine engine,
        IBacktestStrategy? strategy,
        CancellationTokenSource monitorCts)
    {
        var waitToken = monitorCts.Token;
        var persistenceToken = _shutdown.Token;

        try
        {
            var result = await engine.GetCanonicalResultAsync(handle.EngineRunHandle, waitToken).ConfigureAwait(false);
            if (initialEntry.DatasetIdentity is { } expected &&
                !string.Equals(expected, result.ResearchWorkingSet?.DatasetIdentity, StringComparison.Ordinal))
            {
                // The admitted input hash names a dataset this result does not attest to.
                _logger.LogWarning(
                    "Backtest Studio run {RunId} was started on sealed dataset {ExpectedDataset} but its result reports {ReportedDataset}",
                    handle.RunId, expected, result.ResearchWorkingSet?.DatasetIdentity);
                await TryPersistTerminalStateAsync(
                    initialEntry.Fail(reason: "The engine did not confirm the sealed dataset this run was started on."),
                    handle.RunId,
                    terminalState: "failed",
                    persistenceToken).ConfigureAwait(false);
                return;
            }

            await TryRetainDecisionTracesAsync(handle.RunId, strategy).ConfigureAwait(false);
            await TryPersistTerminalStateAsync(
                initialEntry.Complete(result),
                handle.RunId,
                terminalState: "completed",
                persistenceToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TryRetainDecisionTracesAsync(handle.RunId, strategy).ConfigureAwait(false);
            await TryPersistTerminalStateAsync(
                initialEntry.Cancel(),
                handle.RunId,
                terminalState: "cancelled",
                persistenceToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backtest Studio run {RunId} failed while awaiting engine completion.", handle.RunId);
            await TryRetainDecisionTracesAsync(handle.RunId, strategy).ConfigureAwait(false);
            await TryPersistTerminalStateAsync(
                initialEntry.Fail(),
                handle.RunId,
                terminalState: "failed",
                persistenceToken).ConfigureAwait(false);
        }
        finally
        {
            _monitorTasks.TryRemove(handle.RunId, out _);
            monitorCts.Dispose();
        }
    }

    /// <summary>
    /// Retains the decisions a strategy implementing <see cref="IStrategyDecisionTraceSource"/>
    /// recorded during the run, before its terminal state. Best effort: the trace explains the
    /// run and must not cost it its terminal record, so a failure is logged and the run is still
    /// recorded. Only the in-process instance is read; an engine that ran the strategy elsewhere
    /// leaves the instance without decisions, and nothing is retained.
    /// </summary>
    private async Task TryRetainDecisionTracesAsync(string runId, IBacktestStrategy? strategy)
    {
        if (_decisionTraces is null || strategy is not IStrategyDecisionTraceSource)
        {
            return;
        }

        try
        {
            await StrategyDecisionTraceCapture.RetainCompletedAsync(_decisionTraces, runId, strategy, ct: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backtest Studio run {RunId} could not retain its decision trace.", runId);
        }
    }

    private async Task TryPersistTerminalStateAsync(
        StrategyRunEntry entry,
        string runId,
        string terminalState,
        CancellationToken ct)
    {
        try
        {
            await _repository.RecordRunAsync(entry, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Backtest Studio run {RunId} reached terminal state '{TerminalState}', but persistence stopped during shutdown.",
                runId,
                terminalState);
        }
    }

    private IBacktestStudioEngine ResolveEngine(StrategyRunEngine engine)
    {
        if (_engines.TryGetValue(engine, out var resolved))
            return resolved;

        throw new InvalidOperationException($"Backtest Studio engine '{engine}' is not registered.");
    }

    private BacktestStudioRunHandle ResolveHandle(string runId)
    {
        if (_runHandles.TryGetValue(runId, out var handle))
            return handle;

        throw new InvalidOperationException($"Backtest Studio run '{runId}' is not being tracked by the orchestrator.");
    }

    /// <summary>
    /// Reads the identity of the working set a request names, so it can be hashed before the run
    /// starts. The engine re-hashes the sealed files itself, and completion requires it to report
    /// this same identity.
    /// </summary>
    private static async Task<string?> ResolveSealedDatasetAsync(BacktestRequest request, CancellationToken ct)
    {
        if (request.ResearchWorkingSetId is not { } workingSetId)
            return null;

        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = request.DataRoot });
        var manifest = await store.GetAsync(workingSetId, ct).ConfigureAwait(false);
        return manifest?.DatasetIdentity ?? throw new InvalidOperationException(
            $"Research working set check failed: '{workingSetId}' was not found under the run's data root.");
    }

    private static string? ComputeSweepDefinitionHash(BacktestStudioRunRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SweepId))
        {
            return null;
        }

        var builder = new StringBuilder();
        // A sweep definition binds invariant assumptions. Point values belong to ParameterSet
        // and its retained input hash, not the experiment key: including them split every grid.
        void Append(string? value) => builder.Append(value?.Length ?? 0).Append(':').Append(value).Append(';');
        Append(request.StrategyId);
        Append(request.Engine.ToString());
        Append(request.SweepObjective?.Trim());
        Append(request.DatasetReference);
        Append(request.FeedReference);
        Append(request.BenchmarkSymbol);
        Append(JsonSerializer.Serialize(request.NativeRequest, BacktestSweepFingerprintJsonContext.Default.BacktestRequest));
        Append("external-options");
        Append((request.ExternalEngineOptions?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (request.ExternalEngineOptions is not null)
        {
            foreach (var pair in request.ExternalEngineOptions.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                Append(pair.Key);
                Append(pair.Value);
            }
        }
        Append("parameter-dimensions");
        Append((request.Parameters?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (request.Parameters is not null)
        {
            foreach (var key in request.Parameters.Keys.OrderBy(static key => key, StringComparer.Ordinal))
            {
                Append(key);
            }
        }

        // Versioned deliberately: legacy point hashes remain inspectable but never gain a
        // claim of comparable window/cost assumptions retroactively.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return "sweep-v2:" + Convert.ToHexString(bytes);
    }

}
