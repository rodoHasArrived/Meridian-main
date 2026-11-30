using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting;
using Meridian.Backtesting.Sdk;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

public sealed partial class BatchBacktestViewModel
{
    // Bump when the fixed strategy's behavior changes. This panel does not select Designer strategies.
    private static readonly string StrategyIdentity = $"native-batch:NoOp:v1:{typeof(NoOpBatchSweepStrategy).Assembly.ManifestModule.ModuleVersionId:N}";
    private IBatchSensitivityStore _sensitivityStore = null!;
    private string _setupName = string.Empty;
    private string _reviewMessage = "Review the draft before starting. Slippage is a simulation assumption; Auto selects the available fill model.";
    private bool _reviewRequired = true;
    private string? _reviewedDraft;
    private string? _reviewedDataset;
    private bool _isReviewing;
    private bool _hasDraftInputErrors;
    private BatchSensitivitySetup? _selectedSavedSetup;
    private BatchRunResultItem? _selectedResult;

    public ObservableCollection<BatchSensitivitySetup> SavedSetups { get; } = [];
    public IAsyncRelayCommand SaveSetupCommand { get; private set; } = null!;
    public IAsyncRelayCommand RestoreSetupCommand { get; private set; } = null!;
    public IAsyncRelayCommand ReviewDraftCommand { get; private set; } = null!;
    public IRelayCommand LoadRetainedResultsCommand { get; private set; } = null!;

    public string SetupName
    {
        get => _setupName;
        set => SetProperty(ref _setupName, value);
    }

    public BatchSensitivitySetup? SelectedSavedSetup
    {
        get => _selectedSavedSetup;
        set => SetProperty(ref _selectedSavedSetup, value);
    }

    public BatchRunResultItem? SelectedResult
    {
        get => _selectedResult;
        set => SetProperty(ref _selectedResult, value);
    }

    public string ReviewMessage
    {
        get => _reviewMessage;
        private set => SetProperty(ref _reviewMessage, value);
    }

    public bool ReviewRequired
    {
        get => _reviewRequired;
        private set
        {
            SetProperty(ref _reviewRequired, value);
            RaisePropertyChanged(nameof(CanStartBatch));
        }
    }

    public string ParameterUnits => SelectedSweepParameter?.Key switch
    {
        nameof(BacktestRequest.InitialCash) => "USD",
        nameof(BacktestRequest.SlippageBasisPoints) => "basis points (bps)",
        nameof(BacktestRequest.CommissionRate) => "USD per share (PerShare)",
        nameof(BacktestRequest.RiskFreeRate) or nameof(BacktestRequest.MaxParticipationRate) => "fraction (0.01 = 1%)",
        _ => "unsupported parameter"
    };

    public bool HasDraftInputErrors
    {
        get => _hasDraftInputErrors;
        set
        {
            if (SetProperty(ref _hasDraftInputErrors, value))
            {
                if (value)
                {
                    ReviewRequired = true;
                    ReviewMessage = "Correct the invalid field input, then review again.";
                }
                RaisePropertyChanged(nameof(CanStartBatch));
            }
        }
    }

    private void InitializeSensitivity(IBatchSensitivityStore? store)
    {
        _sensitivityStore = store ?? new BatchSensitivityStore();
        SaveSetupCommand = new AsyncRelayCommand(SaveSetupAsync);
        RestoreSetupCommand = new AsyncRelayCommand(RestoreSetupAsync);
        ReviewDraftCommand = new AsyncRelayCommand(ReviewDraftAsync);
        LoadRetainedResultsCommand = new RelayCommand(LoadRetainedResults);
        try
        {
            foreach (var setup in _sensitivityStore.LoadSetups())
                SavedSetups.Add(setup);
        }
        catch (Exception ex)
        {
            ReviewMessage = $"Could not read saved setups: {ex.Message}. Existing files were preserved.";
        }
    }

    private string DraftToken() => JsonSerializer.Serialize(new
    {
        StrategyIdentity, Parameter = SelectedSweepParameter?.Key,
        SweepStart, SweepStop, SweepStep, MaxConcurrency,
        FromDate, ToDate, SymbolsText, InitialCash,
        AnnualMarginRate = AnnualMarginRate.ToString("R", CultureInfo.InvariantCulture), DataRoot
    });

    internal static SensitivityBaseAssumptions Snapshot(BacktestRequest request) => new(
        request.From.ToDateTime(TimeOnly.MinValue), request.To.ToDateTime(TimeOnly.MinValue),
        string.Join(",", request.Symbols ?? []), request.InitialCash, request.AnnualMarginRate,
        Path.GetFullPath(request.DataRoot), JsonSerializer.Serialize(request.ToRealismDescriptor()),
        JsonSerializer.Serialize(new
        {
            request.EngineMode, request.FailOnUnknownSymbols, request.FailOnLedgerIntegrityBreak,
            request.PopulateAssetEventsFromSecurityMaster, request.ApplyStoredCorporateActions,
            request.CorporateActionMode
        }));

    private string ParameterContract() => JsonSerializer.Serialize(new
    {
        Version = 1, Option = SelectedSweepParameter, Units = ParameterUnits,
        SdkBuild = typeof(BacktestRequest).Assembly.ManifestModule.ModuleVersionId
    });

    private async Task SaveSetupAsync()
    {
        if (IsRunning || _isReviewing)
            return;
        UpdateValidationSummary();
        if (HasDraftInputErrors || string.IsNullOrWhiteSpace(SetupName) || SetupName.Trim().Length > 100 ||
            !string.IsNullOrWhiteSpace(ValidationSummary))
        {
            ReviewMessage = "Enter a setup name of 1-100 characters and resolve validation errors before saving.";
            return;
        }
        try
        {
            SetReviewBusy(true);
            var token = DraftToken();
            var request = BuildBatchRequest().BaseRequest;
            var fingerprint = await Task.Run(() => _sensitivityStore.FingerprintDataset(request.DataRoot));
            if (HasDraftInputErrors || token != DraftToken())
                throw new InvalidOperationException("The draft changed while saving; save again.");
            var setup = new BatchSensitivitySetup(Guid.NewGuid(), SetupName.Trim(), StrategyIdentity,
                SelectedSweepParameter!.Key, ParameterContract(), SweepStart, SweepStop, SweepStep,
                MaxConcurrency, Snapshot(request), fingerprint);
            _sensitivityStore.SaveSetup(setup);
            SavedSetups.Add(setup);
            SelectedSavedSetup = setup;
            ReviewMessage = $"Saved '{setup.Name}' as a personal draft. Reopening never starts a run.";
        }
        catch (Exception ex)
        {
            ReviewMessage = $"Setup was not saved: {ex.Message}. Your draft is still available.";
        }
        finally { SetReviewBusy(false); }
    }

    private async Task RestoreSetupAsync()
    {
        if (IsRunning || _isReviewing || SelectedSavedSetup is not { } setup)
            return;
        if (setup.SchemaVersion != 1 || setup.Base is null)
        {
            ReviewRequired = true;
            ReviewMessage = "Unsupported saved setup version. The current draft was preserved.";
            return;
        }

        SetupName = setup.Name;
        FromDate = setup.Base.From;
        ToDate = setup.Base.To;
        SymbolsText = setup.Base.Symbols;
        InitialCash = setup.Base.InitialCash;
        AnnualMarginRate = setup.Base.AnnualMarginRate;
        DataRoot = setup.Base.DataRoot;
        SelectedSweepParameter = SweepParameters.FirstOrDefault(p => p.Key == setup.ParameterKey);
        SweepStart = setup.Start;
        SweepStop = setup.Stop;
        SweepStep = setup.Increment;
        MaxConcurrency = setup.MaxConcurrency;
        ReviewRequired = true;
        _reviewedDraft = null;
        _reviewedDataset = null;
        var mismatches = new List<string>();
        if (setup.StrategyIdentity != StrategyIdentity) mismatches.Add("strategy changed");
        if (SelectedSweepParameter is null) mismatches.Add($"parameter '{setup.ParameterKey}' is no longer supported; select a supported parameter");
        else if (setup.ParameterContract != ParameterContract()) mismatches.Add("supported parameter contract changed");
        try
        {
            SetReviewBusy(true);
            var currentBase = Snapshot(BuildBatchRequest().BaseRequest);
            if (setup.Base.RealismJson != currentBase.RealismJson || setup.Base.RequestPolicyJson != currentBase.RequestPolicyJson)
                mismatches.Add("base-run defaults changed; the current defaults are shown in review");
            var root = DataRoot;
            var dataset = await Task.Run(() => _sensitivityStore.FingerprintDataset(root));
            if (dataset != setup.DatasetFingerprint) mismatches.Add("dataset changed");
        }
        catch (Exception ex) { mismatches.Add($"dataset unverified: {ex.Message}"); }
        finally { SetReviewBusy(false); }
        UpdateValidationSummary();
        ReviewMessage = mismatches.Count == 0
            ? "Restored as an editable draft. Review the run count, units and base assumptions before starting."
            : $"Mismatch: {string.Join("; ", mismatches)}. Fresh review is required.";
    }

    private async Task ReviewDraftAsync()
    {
        if (IsRunning || _isReviewing)
            return;
        ReviewRequired = true;
        UpdateValidationSummary();
        if (HasDraftInputErrors || !string.IsNullOrWhiteSpace(ValidationSummary))
        {
            ReviewMessage = "Resolve validation errors, then review again.";
            return;
        }
        try
        {
            SetReviewBusy(true);
            var token = DraftToken();
            var request = BuildBatchRequest().BaseRequest;
            var fingerprint = await Task.Run(() => _sensitivityStore.FingerprintDataset(request.DataRoot));
            if (HasDraftInputErrors || token != DraftToken())
                throw new InvalidOperationException("Draft changed during review. Review again.");
            _reviewedDraft = token;
            _reviewedDataset = fingerprint;
            ReviewRequired = false;
            ReviewMessage = $"Reviewed: {ParameterPreviewText}; {ParameterUnits}. Strategy: {StrategyIdentity}. " +
                "Slippage is a simulation assumption, applied by supporting fill models; Auto selects the available model. " +
                "Observed dataset fingerprint is checked again before submission; this is not an immutable dataset snapshot. Base assumptions: " +
                JsonSerializer.Serialize(Snapshot(request));
        }
        catch (Exception ex) { ReviewMessage = $"Review failed: {ex.Message}. The draft was preserved."; }
        finally { SetReviewBusy(false); }
    }

    private void SetReviewBusy(bool value)
    {
        _isReviewing = value;
        RaisePropertyChanged(nameof(CanStartBatch));
        RaisePropertyChanged(nameof(CanEditDraft));
    }

    private void InvalidateSensitivityReview()
    {
        RaisePropertyChanged(nameof(ParameterUnits));
        if (_reviewedDraft is not null && _reviewedDraft != DraftToken())
        {
            ReviewRequired = true;
            ReviewMessage = "Draft inputs changed. Review the revised run count, units and base assumptions.";
        }
    }

    private Func<BatchBacktestRun, Task> CreateEvidenceSink(BacktestRequest baseRequest)
    {
        var batchId = Guid.NewGuid();
        var setupName = SetupName.Trim();
        var key = SelectedSweepParameter!.Key;
        var fingerprint = _reviewedDataset!;
        var assumptions = Snapshot(baseRequest);
        return run =>
        {
            var effective = run.EffectiveRequest ?? run.Result?.Request;
            var evidence = new BatchSensitivityRunEvidence(Guid.NewGuid(), batchId, DateTimeOffset.UtcNow,
                setupName, StrategyIdentity, key, Convert.ToDecimal(run.Parameters[key], CultureInfo.InvariantCulture),
                EffectiveValue(effective, key), assumptions, effective is null ? null : Snapshot(effective),
                fingerprint, run.Result is null ? "Failed" : "Complete", run.ErrorMessage, run.DurationMs);
            _sensitivityStore.SaveRun(evidence);
            return Task.CompletedTask;
        };
    }

    internal static decimal? EffectiveValue(BacktestRequest? request, string key) => request is null ? null : key switch
    {
        nameof(BacktestRequest.InitialCash) => request.InitialCash,
        nameof(BacktestRequest.SlippageBasisPoints) => request.SlippageBasisPoints,
        nameof(BacktestRequest.CommissionRate) => request.CommissionRate,
        nameof(BacktestRequest.RiskFreeRate) => (decimal)request.RiskFreeRate,
        nameof(BacktestRequest.MaxParticipationRate) => request.MaxParticipationRate,
        _ => null
    };

    private void LoadRetainedResults()
    {
        if (IsRunning || _isReviewing)
            return;
        try
        {
            var rows = _sensitivityStore.LoadRuns().Select(BatchRunResultItem.FromEvidence).ToArray();
            Results.Clear();
            foreach (var row in rows) Results.Add(row);
            SelectedResult = Results.FirstOrDefault();
            TotalRuns = CompletedRuns = rows.Length;
            FailedRuns = rows.Count(r => r.Status != "Complete");
            SucceededRuns = rows.Length - FailedRuns;
            ProgressPercent = rows.Length == 0 ? 0 : 100;
            TotalDurationText = "-";
            CurrentLabel = "Retained evidence";
            SummaryText = $"{SucceededRuns:N0} completed, {FailedRuns:N0} failed retained records. Metrics are available only in the current batch summary.";
            RaiseResultsStateChanged();
            ClearResultsCommand.NotifyCanExecuteChanged();
            StatusText = $"Opened {rows.Length:N0} retained run records. No run was launched.";
        }
        catch (Exception ex) { StatusText = $"Could not read retained evidence: {ex.Message}. Existing results were preserved."; }
    }
}
