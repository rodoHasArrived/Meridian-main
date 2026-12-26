using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Archival;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;

namespace Meridian.Ui.Shared.Services;

/// <summary>Runs the hosted Designer's bounded daily-equity replay against retained, exact inputs.</summary>
public sealed class DesignerBacktestService(
    string dataRoot,
    Func<BacktestRequest, BacktestEngine> engineFactory,
    IStrategyRepository runs,
    IEvidenceArtifactStore evidence,
    StrategyDesignService designs,
    IOperationalTradingCalendar calendar,
    ISecurityIdentityQueryService? securities,
    ISecurityCorporateActionsQueryService? corporateActions,
    StrategyArtifactRegistry artifacts,
    CostAndFillPresetStore? costPresets = null,
    IStrategyDecisionTraceStore? decisionTraces = null)
{
    private const string DailyEquityDataset = "provider-bars/equities/daily";
    private const int MaxReplayDays = 366;
    private readonly SemaphoreSlim _replayAdmission = new(1, 1);

    public async Task<StrategyRunEntry> RunAsync(
        StrategyDesignDocument document,
        StrategyRunReadScope scope,
        string actor,
        Guid accountId,
        DateOnly from,
        DateOnly to,
        StrategyRunEvidenceLoop evidenceLoop,
        CancellationToken ct,
        string? costPresetId = null)
    {
        if (!string.Equals(document.DatasetReference, DailyEquityDataset, StringComparison.Ordinal))
            throw new DesignerBacktestBlockedException("Choose the daily equity bars dataset.");

        if (from > to || to.DayNumber - from.DayNumber >= MaxReplayDays ||
            to >= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new DesignerBacktestBlockedException("Choose a completed historical window of up to 366 calendar days.");

        if (!await _replayAdmission.WaitAsync(0, ct).ConfigureAwait(false))
            throw new DesignerBacktestBlockedException("Another Designer backtest is running. Try again when it completes.");

        try
        {
            return await ExecuteAsync(document, scope, actor, accountId, from, to, evidenceLoop, costPresetId, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _replayAdmission.Release();
        }
    }

    private async Task<StrategyRunEntry> ExecuteAsync(
        StrategyDesignDocument document,
        StrategyRunReadScope scope,
        string actor,
        Guid accountId,
        DateOnly from,
        DateOnly to,
        StrategyRunEvidenceLoop evidenceLoop,
        string? costPresetId,
        CancellationToken ct)
    {
        var validation = designs.Validate(document);
        if (!DesignerDocumentLiveSource.TryCreatePaperStrategy(document, validation, out var strategy, out var reason))
            throw new DesignerBacktestBlockedException(reason ?? "The design has no executable paper strategy.");

        var manifests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in evidenceLoop.RetainedEvidenceReferences)
        {
            if (!EvidenceVaultReference.TryParseCanonical(reference, out var vaultId))
                throw new DesignerBacktestBlockedException("Choose a retained Evidence Vault manifest.");

            var manifest = await evidence.TryOpenManifestByVaultIdAsync(vaultId, scope.TenantId!, scope.CompanyId!, ct)
                .ConfigureAwait(false);
            if (manifest is null)
                throw new DesignerBacktestBlockedException("The selected Evidence Vault manifest is unavailable in this scope.");
            using (manifest.Content)
                manifests[reference] = await Sha256Digest.ComputeAsync(manifest.Content, ct).ConfigureAwait(false);
        }

        if (manifests.Count == 0)
            throw new DesignerBacktestBlockedException("Select at least one retained Evidence Vault manifest.");

        // Costs come from the design itself when it authors them, otherwise from the chosen (or
        // default) host preset, so Designer runs no longer differ silently from other launch
        // routes. The fill model stays Designer's bar-midpoint replay.
        var (costSettings, costPreset) = await ResolveCostsAsync(document, costPresetId, ct).ConfigureAwait(false);

        var symbol = document.Universe.Single();
        // Capture reads the configured host dataset before the running reference exists.
        using var readLease = await MarketDataEvidenceLock.AcquireReadLeaseAsync(dataRoot, ct).ConfigureAwait(false);
        var snapshot = await CaptureReplayAsync(scope, symbol, from, to, ct).ConfigureAwait(false);
        using var replayDirectory = new ReplayDirectory(snapshot, symbol);
        await replayDirectory.StageAsync(ct).ConfigureAwait(false);
        var request = new BacktestRequest(
            from, to,
            Symbols: [symbol],
            DataRoot: replayDirectory.Root,
            DefaultExecutionModel: ExecutionModel.BarMidpoint,
            AdjustForCorporateActions: false,
            FailOnUnknownSymbols: true);
        request = costSettings.ApplyTo(request);
        var realism = request.ToRealismDescriptor();
        var realismHash = DesignerStrategyVersion.ComputeRealismHash(realism);
        var provenance = DataProvenance.Simulated.Token();

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DesignerStrategyVersion.TenantKey] = scope.TenantId!,
            [DesignerStrategyVersion.CompanyKey] = scope.CompanyId!,
            [DesignerDocumentLiveSource.DesignerDocumentParameterKey] = document.DocumentId,
            [DesignerStrategyVersion.DraftRevisionKey] = document.Revision!,
            [DesignerStrategyVersion.VersionKey] = DesignerStrategyVersion.Compute(document, realismHash),
            [DesignerStrategyVersion.RealismKey] = realismHash,
            [DesignerStrategyVersion.DataSnapshotKey] = snapshot.Hash,
            [DesignerStrategyVersion.DataProvenanceKey] = provenance,
            ["symbols"] = symbol,
            ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["manifestHashes"] = JsonSerializer.Serialize(manifests.OrderBy(static pair => pair.Key, StringComparer.Ordinal)),
            ["engineVersion"] = typeof(BacktestEngine).Module.ModuleVersionId.ToString("D")
        };
        if (DesignerAuthoredInputs.HasCostAssumptions(document))
        {
            // Recorded only for authored costs, so runs without them keep their input hash.
            parameters[DesignerAuthoredInputs.CostSourceParameterKey] = DesignerAuthoredInputs.AuthoredCostSource;
        }
        else if (costPreset is not null)
        {
            parameters[CostAndFillPresetParameterKeys.PresetId] = costPreset.PresetId;
            parameters[CostAndFillPresetParameterKeys.PresetName] = costPreset.Name;
            parameters[CostAndFillPresetParameterKeys.PresetVersion] =
                costPreset.Version.ToString(CultureInfo.InvariantCulture);
        }

        // A stored bar's provider text alone cannot attest its origin. This bounded replay lane
        // carries simulation provenance until the dataset has independently verified authority.
        var scopedStrategyId = DesignerStrategyVersion.ComputeStrategyId(scope, document.DocumentId);
        var entry = StrategyRunEntry.StartForFundAccount(
            scopedStrategyId, document.Name, RunType.Backtest, accountId,
            datasetReference: document.DatasetReference,
            feedReference: "designer-daily-equity:v1",
            parameterSet: parameters,
            operatorAcceptanceCriteria: evidenceLoop.OperatorAcceptanceCriteria,
            retainedEvidenceReferences: evidenceLoop.RetainedEvidenceReferences,
            accountingRecordReferences: evidenceLoop.AccountingRecordReferences,
            approvalReferences: evidenceLoop.ApprovalReferences,
            paperValidationReferences: evidenceLoop.PaperValidationReferences,
            governedReportReferences: evidenceLoop.GovernedReportReferences,
            executionRealism: realism) with
        {
            ActorId = actor,
            DataProvenanceToken = provenance
        };

        // Publish immutable executable inputs before the run can reference them. Replay dates,
        // captured data, evidence and the saved draft revision remain bound by the v6 run hash.
        var artifactId = await artifacts.RetainAsync(
            StrategyArtifact.FromScopedDesigner(document, scope, realism), ct).ConfigureAwait(false);
        entry = entry.WithStrategyArtifact(artifactId);

        await runs.RecordRunAsync(entry, ct).ConfigureAwait(false);
        try
        {
            var result = await engineFactory(request).RunAsync(request, strategy!, ct: ct).ConfigureAwait(false);
            if (result.TotalEventsProcessed != snapshot.EventCount || !result.Universe.SetEquals([symbol]))
                throw new InvalidDataException("The native replay did not consume the exact retained dataset.");

            ct.ThrowIfCancellationRequested();
            // Retained before the run is recorded complete: a completed Designer run whose trace
            // could not be written fails closed with the replay, rather than claiming decisions
            // it cannot explain.
            await RetainDecisionTracesAsync(entry.RunId, strategy!, CancellationToken.None).ConfigureAwait(false);
            var completed = entry.Complete(result with { Request = result.Request with { DataRoot = snapshot.RetainedPath } });
            await runs.RecordRunAsync(completed, CancellationToken.None).ConfigureAwait(false);
            return completed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryRetainDecisionTracesAsync(entry.RunId, strategy!).ConfigureAwait(false);
            await runs.RecordRunAsync(entry.Cancel(reason: "Designer replay was cancelled."), CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException)
        {
            await TryRetainDecisionTracesAsync(entry.RunId, strategy!).ConfigureAwait(false);
            await runs.RecordRunAsync(entry.Fail(reason: "The native replay did not complete."), CancellationToken.None)
                .ConfigureAwait(false);
            throw new DesignerBacktestBlockedException("The native replay could not complete. Check the retained run and input data.", ex);
        }
    }

    /// <summary>
    /// Retains the decisions the replay recorded under the run. The replay never reaches an OMS,
    /// so its order ids are the simulator's and carry no client order or intent id.
    /// </summary>
    /// <remarks>
    /// A failure other than storage (a record that cannot be serialized, a trace source that
    /// throws) is reported as <see cref="InvalidDataException"/>, so the caller's fail-closed path
    /// records the run as failed instead of leaving it running.
    /// </remarks>
    private async Task RetainDecisionTracesAsync(string runId, IBacktestStrategy strategy, CancellationToken ct)
    {
        if (decisionTraces is null)
            return;

        try
        {
            await StrategyDecisionTraceCapture.RetainCompletedAsync(decisionTraces, runId, strategy, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or IOException or InvalidDataException))
        {
            throw new InvalidDataException("The replay's decision trace could not be retained.", ex);
        }
    }

    /// <summary>
    /// A replay that stopped early still keeps the decisions it took. Best effort: the run is
    /// already being recorded as cancelled or failed, and that record must not be lost to a
    /// second failure.
    /// </summary>
    private async Task TryRetainDecisionTracesAsync(string runId, IBacktestStrategy strategy)
    {
        try
        {
            await RetainDecisionTracesAsync(runId, strategy, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberately swallowed, whatever the failure; see the summary.
        }
    }

    private async Task<(CostAndFillSettings Settings, CostAndFillPresetReferenceDto? Reference)> ResolveCostsAsync(
        StrategyDesignDocument document, string? costPresetId, CancellationToken ct)
    {
        if (DesignerAuthoredInputs.ResolveCostSettings(document) is { } authored)
        {
            // Two sources of truth for one run would leave the operator unsure which one priced it.
            if (!string.IsNullOrWhiteSpace(costPresetId))
                throw new DesignerBacktestBlockedException(
                    "This design authors its own cost assumptions. Clear the cost and fill preset, or remove the design's costs to use a preset.");
            if (CostAndFillPresetEndpoints.BrokerFeeScheduleProblem(document.CostAssumptions) is { } problem)
                throw new DesignerBacktestBlockedException(problem.Error);
            return (authored, null);
        }

        return await ResolveCostPresetAsync(costPresetId, ct).ConfigureAwait(false);
    }

    private async Task<(CostAndFillSettings Settings, CostAndFillPresetReferenceDto? Reference)> ResolveCostPresetAsync(
        string? costPresetId, CancellationToken ct)
    {
        if (costPresets is null)
        {
            if (!string.IsNullOrWhiteSpace(costPresetId))
                throw new DesignerBacktestBlockedException("Cost and fill presets are unavailable on this host.");
            return (CostAndFillSettings.RequestDefaults, null);
        }

        try
        {
            var (settings, reference) = await costPresets.ResolveAsync(costPresetId, ct).ConfigureAwait(false);
            return (settings, reference);
        }
        catch (CostAndFillPresetException failure)
        {
            throw new DesignerBacktestBlockedException(failure.Message);
        }
    }

    private async Task<ReplaySnapshot> CaptureReplayAsync(
        StrategyRunReadScope scope, string symbol, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var end = new DateTimeOffset(to.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        var instrument = securities is null ? null : await securities.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker, symbol, null, ct, end).ConfigureAwait(false);
        if (instrument is null || instrument.Status != SecurityStatusDto.Active ||
            !string.Equals(instrument.AssetClass, "equity", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(instrument.Currency, "USD", StringComparison.OrdinalIgnoreCase) ||
            corporateActions is null)
            throw new DesignerBacktestBlockedException("An active USD equity and corporate-action coverage are required in Security Master.");

        var actions = await corporateActions.GetEffectiveCorporateActionsAsync(instrument.SecurityId, end, ct).ConfigureAwait(false);
        if (actions.Any(action => (action.ExDate >= from && action.ExDate <= to) ||
                (action.PayDate >= from && action.PayDate <= to)))
            throw new DesignerBacktestBlockedException("Choose a window without corporate actions for this Designer replay.");

        var symbolRoot = Path.Combine(dataRoot, symbol);
        var source = new JsonlReplayer(symbolRoot,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [symbol] = 0 });
        var bars = new SortedDictionary<DateOnly, MarketEvent>();
        await foreach (var item in HistoricalBarVersions.SelectAsync(source.ReadEventsAsync(ct), ct).ConfigureAwait(false))
        {
            if (item.Payload is not HistoricalBar bar || bar.SessionDate < from || bar.SessionDate > to)
                continue;
            if (bar.PriceBasis != HistoricalPriceBasis.Raw || !calendar.IsTradingDay(bar.SessionDate) ||
                !bars.TryAdd(bar.SessionDate, item))
                throw new DesignerBacktestBlockedException("The replay needs one unadjusted daily bar per trading session.");
        }

        if (bars.Count < 2 || Enumerable.Range(0, to.DayNumber - from.DayNumber + 1)
                .Select(from.AddDays)
                .Any(day => calendar.IsTradingDay(day) && !bars.ContainsKey(day)))
            throw new DesignerBacktestBlockedException("Historical daily bars are missing for the requested trading sessions.");

        var lines = string.Join('\n', bars.Values.Select(item => JsonSerializer.Serialize(item, MarketDataJsonContext.HighPerformanceOptions))) + "\n";
        var hash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            instrument.SecurityId,
            instrument.Version,
            CorporateActionCount = 0,
            BarsSha256 = Sha256Digest.ComputeUtf8(lines)
        }));
        var scopeHash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new[] { scope.TenantId, scope.CompanyId }));
        var root = Path.Combine(dataRoot, "workstation", "designer-replay", scopeHash);
        var path = Path.Combine(root, $"{hash}.snapshot");

        Directory.CreateDirectory(root);
        await AtomicFileWriter.WriteAsync(path, lines, ct).ConfigureAwait(false);
        return new ReplaySnapshot(path, hash, bars.Count, bars.Keys.First(), lines);
    }

    private sealed record ReplaySnapshot(string RetainedPath, string Hash, int EventCount, DateOnly FirstBar, string Lines);

    private sealed class ReplayDirectory(ReplaySnapshot snapshot, string symbol) : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("meridian-designer-replay-").FullName;

        public async Task StageAsync(CancellationToken ct)
        {
            var symbolRoot = Path.Combine(Root, symbol);
            Directory.CreateDirectory(symbolRoot);
            await AtomicFileWriter.WriteAsync(
                Path.Combine(symbolRoot, $"{symbol}_bars_{snapshot.FirstBar:yyyy-MM-dd}.jsonl"), snapshot.Lines, ct)
                .ConfigureAwait(false);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

public sealed class DesignerBacktestBlockedException(string message, Exception? cause = null) : Exception(message, cause);
