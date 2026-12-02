using System.Collections.ObjectModel;
using System.Threading;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>One row of the desktop preset list.</summary>
public sealed record CostAndFillPresetRow(
    string PresetId,
    string Name,
    int Version,
    bool IsDefault,
    bool IsBuiltIn,
    string Commission,
    string Slippage,
    string Fills,
    string LastChange)
{
    public string Badges => string.Join(" · ", new[] { IsDefault ? "Host default" : null, IsBuiltIn ? "Built in" : null }
        .Where(badge => badge is not null));
}

/// <summary>One entry of the selected preset's version history.</summary>
public sealed record CostAndFillPresetHistoryRow(int Version, string Change, string Summary);

/// <summary>
/// Desktop editor for host cost and fill presets (<c>/api/strategies/cost-and-fill-presets</c>), matching
/// the browser's Settings → Backtest Costs tab. Every change adds a version with a reason, sent against
/// the version the operator saw; labels, parsing and error text come from
/// <see cref="CostAndFillPresetPresentation"/>, which the browser mirrors.
/// </summary>
public sealed class CostAndFillPresetsViewModel : BindableBase
{
    public const string LoadingText = "Loading presets…";
    public const string UnavailableText = "Cost and fill presets could not be loaded.";
    public const string DeniedText = "Viewing cost and fill presets requires strategy access (ViewStrategies, ManageStrategies or ModifyConfig).";
    public const string ReasonRequiredText = "Give a reason; it is kept with the version.";
    public const string NameRequiredText = "Name the preset.";
    public const string NoChangeText = "Change at least one setting; a new version must differ from the current one.";
    public const string DefaultReasonRequiredText = "Give a reason for changing the host default.";

    private enum EditorMode { None, Create, Revise }

    private readonly Func<CancellationToken, Task<ApiResponse<CostAndFillPresetCatalogDto>>> _load;
    private readonly Func<CreateCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> _create;
    private readonly Func<string, UpdateCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> _update;
    private readonly Func<SetDefaultCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> _setDefault;

    private CostAndFillPresetCatalogDto? _catalog;
    private EditorMode _mode;
    private string? _revisingPresetId;
    private string? _selectAfterLoad;
    private int _loadVersion;
    private CostAndFillPresetRow? _selectedPreset;
    private string _statusText = "Presets not loaded.";
    private string _message = string.Empty;
    private string _errorText = string.Empty;
    private bool _isBusy;
    private string _editorTitle = string.Empty;
    private string _name = string.Empty;
    private string _reason = string.Empty;
    private string _defaultReason = string.Empty;
    private string _commissionKind = "PerShare";
    private string _commissionRate = string.Empty;
    private string _commissionMinimum = string.Empty;
    private string _commissionMaximum = string.Empty;
    private string _slippageBasisPoints = string.Empty;
    private string _marketImpactCoefficient = string.Empty;
    private string _volumeCapPercent = string.Empty;
    private string _fillTiming = "NextBar";
    private string _fillConservatism = "Conservative";
    private string _detailTitle = string.Empty;
    private string _detailCommission = string.Empty;
    private string _detailSlippage = string.Empty;
    private string _detailMarketImpact = string.Empty;
    private string _detailVolumeCap = string.Empty;
    private string _detailFills = string.Empty;

    public CostAndFillPresetsViewModel(
        Func<CancellationToken, Task<ApiResponse<CostAndFillPresetCatalogDto>>> load,
        Func<CreateCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> create,
        Func<string, UpdateCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> update,
        Func<SetDefaultCostAndFillPresetRequest, CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> setDefault)
    {
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _update = update ?? throw new ArgumentNullException(nameof(update));
        _setDefault = setDefault ?? throw new ArgumentNullException(nameof(setDefault));
        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => !IsBusy);
        StartCreateCommand = new RelayCommand(StartCreate, () => !IsBusy && _catalog is not null && !IsEditing);
        StartReviseCommand = new RelayCommand(StartRevise, () => !IsBusy && SelectedPreset is not null && !IsEditing);
        SaveCommand = new AsyncRelayCommand(() => SaveAsync(), () => !IsBusy && IsEditing);
        CancelEditCommand = new RelayCommand(CancelEdit, () => !IsBusy && IsEditing);
        MakeDefaultCommand = new AsyncRelayCommand(() => MakeDefaultAsync(), () => !IsBusy && CanMakeDefault);
    }

    public IReadOnlyList<CostAndFillPresetOption> CommissionKinds => CostAndFillPresetPresentation.CommissionKinds;
    public IReadOnlyList<CostAndFillPresetOption> FillTimings => CostAndFillPresetPresentation.FillTimings;
    public IReadOnlyList<CostAndFillPresetOption> FillConservatisms => CostAndFillPresetPresentation.FillConservatisms;

    public ObservableCollection<CostAndFillPresetRow> Presets { get; } = [];
    public ObservableCollection<CostAndFillPresetHistoryRow> History { get; } = [];
    public ObservableCollection<string> Problems { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }
    public IRelayCommand StartCreateCommand { get; }
    public IRelayCommand StartReviseCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IRelayCommand CancelEditCommand { get; }
    public IAsyncRelayCommand MakeDefaultCommand { get; }

    public CostAndFillPresetRow? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!SetProperty(ref _selectedPreset, value))
                return;
            ShowSelected();
            Problems.Clear();
            RaiseCommandStates();
        }
    }

    /// <summary>Loading or failure message; empty once presets are shown.</summary>
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    /// <summary>The outcome of the last change.</summary>
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public string ErrorText { get => _errorText; private set => SetProperty(ref _errorText, value); }
    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) RaiseCommandStates(); } }

    public bool IsEditing => _mode != EditorMode.None;
    public bool IsCreating => _mode == EditorMode.Create;
    public bool HasSelection => SelectedPreset is not null && !IsEditing;
    public bool CanMakeDefault => SelectedPreset is { IsDefault: false } && !IsEditing;
    public bool IsSelectedDefault => SelectedPreset is { IsDefault: true };
    public string EditorTitle { get => _editorTitle; private set => SetProperty(ref _editorTitle, value); }
    public string SaveLabel => IsCreating ? "Create preset" : "Save new version";

    public string Name { get => _name; set => SetProperty(ref _name, value ?? string.Empty); }
    public string Reason { get => _reason; set => SetProperty(ref _reason, value ?? string.Empty); }
    public string DefaultReason { get => _defaultReason; set => SetProperty(ref _defaultReason, value ?? string.Empty); }

    public string CommissionKind
    {
        get => _commissionKind;
        set
        {
            if (SetProperty(ref _commissionKind, value ?? string.Empty))
                RaisePropertyChanged(nameof(CommissionRateLabel));
        }
    }

    public string CommissionRateLabel => CommissionKind switch
    {
        "Percentage" => "Commission rate (bps of notional)",
        "Free" => "Commission rate (unused)",
        _ => "Commission rate ($ per share)",
    };

    public string CommissionRate { get => _commissionRate; set => SetProperty(ref _commissionRate, value ?? string.Empty); }
    public string CommissionMinimum { get => _commissionMinimum; set => SetProperty(ref _commissionMinimum, value ?? string.Empty); }
    public string CommissionMaximum { get => _commissionMaximum; set => SetProperty(ref _commissionMaximum, value ?? string.Empty); }
    public string SlippageBasisPoints { get => _slippageBasisPoints; set => SetProperty(ref _slippageBasisPoints, value ?? string.Empty); }
    public string MarketImpactCoefficient { get => _marketImpactCoefficient; set => SetProperty(ref _marketImpactCoefficient, value ?? string.Empty); }
    public string VolumeCapPercent { get => _volumeCapPercent; set => SetProperty(ref _volumeCapPercent, value ?? string.Empty); }
    public string FillTiming { get => _fillTiming; set => SetProperty(ref _fillTiming, value ?? string.Empty); }
    public string FillConservatism { get => _fillConservatism; set => SetProperty(ref _fillConservatism, value ?? string.Empty); }

    public string DetailTitle { get => _detailTitle; private set => SetProperty(ref _detailTitle, value); }
    public string DetailCommission { get => _detailCommission; private set => SetProperty(ref _detailCommission, value); }
    public string DetailSlippage { get => _detailSlippage; private set => SetProperty(ref _detailSlippage, value); }
    public string DetailMarketImpact { get => _detailMarketImpact; private set => SetProperty(ref _detailMarketImpact, value); }
    public string DetailVolumeCap { get => _detailVolumeCap; private set => SetProperty(ref _detailVolumeCap, value); }
    public string DetailFills { get => _detailFills; private set => SetProperty(ref _detailFills, value); }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        if (_catalog is null)
            StatusText = LoadingText;
        try
        {
            var response = await _load(ct);
            ct.ThrowIfCancellationRequested();
            if (version != _loadVersion)
                return;
            if (response.Success && response.Data is not null)
            {
                ApplyCatalog(response.Data);
                return;
            }

            _catalog = null;
            Presets.Clear();
            History.Clear();
            StatusText = response.StatusCode is 401 or 403
                ? DeniedText
                : CostAndFillPresetPresentation.DescribeFailure(response.StatusCode, response.ErrorMessage, UnavailableText);
            RaiseCommandStates();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (version == _loadVersion)
                StatusText = UnavailableText;
        }
    }

    public void CancelPending() => Interlocked.Increment(ref _loadVersion);

    private void ApplyCatalog(CostAndFillPresetCatalogDto catalog)
    {
        var keep = _selectAfterLoad ?? SelectedPreset?.PresetId ?? catalog.DefaultPresetId;
        _selectAfterLoad = null;
        _catalog = catalog;
        Presets.Clear();
        foreach (var preset in catalog.Presets)
        {
            var settings = preset.Current.Settings;
            Presets.Add(new CostAndFillPresetRow(
                preset.PresetId,
                preset.Name,
                preset.Current.Version,
                preset.IsDefault,
                preset.IsBuiltIn,
                CostAndFillPresetPresentation.FormatCommission(settings),
                CostAndFillPresetPresentation.FormatSlippage(settings),
                CostAndFillPresetPresentation.FormatFills(settings),
                CostAndFillPresetPresentation.FormatChange(preset.Current)));
        }

        StatusText = string.Empty;
        _selectedPreset = null;
        SelectedPreset = Presets.FirstOrDefault(row => row.PresetId == keep)
            ?? Presets.FirstOrDefault(row => row.PresetId == catalog.DefaultPresetId);
    }

    private CostAndFillPresetDto? Find(string? presetId) =>
        presetId is null ? null : _catalog?.Presets.FirstOrDefault(preset => preset.PresetId == presetId);

    private void ShowSelected()
    {
        History.Clear();
        var preset = Find(SelectedPreset?.PresetId);
        if (preset is null)
        {
            DetailTitle = string.Empty;
            RaiseSelectionState();
            return;
        }

        var settings = preset.Current.Settings;
        DetailTitle = $"{preset.Name}, version {preset.Current.Version}";
        DetailCommission = CostAndFillPresetPresentation.FormatCommission(settings);
        DetailSlippage = CostAndFillPresetPresentation.FormatSlippage(settings);
        DetailMarketImpact = settings.MarketImpactCoefficient.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);
        DetailVolumeCap = CostAndFillPresetPresentation.FormatVolumeCap(settings.MaxParticipationRate);
        DetailFills = CostAndFillPresetPresentation.FormatFills(settings);
        foreach (var version in preset.History)
        {
            History.Add(new CostAndFillPresetHistoryRow(
                version.Version,
                $"Version {version.Version}: {CostAndFillPresetPresentation.FormatChange(version)}",
                $"{CostAndFillPresetPresentation.FormatCommission(version.Settings)}, {CostAndFillPresetPresentation.FormatSlippage(version.Settings)} slippage"));
        }
        RaiseSelectionState();
    }

    private void StartCreate()
    {
        var source = Find(SelectedPreset?.PresetId) ?? _catalog?.Presets.FirstOrDefault();
        BeginEdit(EditorMode.Create, null, "New preset", source?.Current.Settings);
        Name = string.Empty;
    }

    private void StartRevise()
    {
        var preset = Find(SelectedPreset?.PresetId);
        if (preset is null)
            return;
        BeginEdit(EditorMode.Revise, preset.PresetId, $"Revise {preset.Name}", preset.Current.Settings);
    }

    private void BeginEdit(EditorMode mode, string? presetId, string title, CostAndFillSettingsDto? settings)
    {
        Message = string.Empty;
        ErrorText = string.Empty;
        Problems.Clear();
        _mode = mode;
        _revisingPresetId = presetId;
        EditorTitle = title;
        Reason = string.Empty;
        LoadForm(CostAndFillPresetPresentation.ToForm(settings
            ?? new CostAndFillSettingsDto("PerShare", 0m, 0m, null, 0m, 0m, 0m, "NextBar", "Conservative")));
        RaiseEditorState();
    }

    private void CancelEdit()
    {
        _mode = EditorMode.None;
        _revisingPresetId = null;
        Problems.Clear();
        RaiseEditorState();
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (!IsEditing)
            return;
        var parsed = CostAndFillPresetPresentation.Parse(ReadForm());
        var problems = parsed.Problems.ToList();
        if (string.IsNullOrWhiteSpace(Reason))
            problems.Add(ReasonRequiredText);
        if (IsCreating && string.IsNullOrWhiteSpace(Name))
            problems.Add(NameRequiredText);
        var revised = Find(_revisingPresetId);
        if (parsed.Settings is not null && revised is not null && parsed.Settings == revised.Current.Settings)
            problems.Add(NoChangeText);
        ShowProblems(problems);
        if (problems.Count > 0 || parsed.Settings is null)
            return;

        if (IsCreating)
        {
            await RunAsync(
                token => _create(new CreateCostAndFillPresetRequest(Name.Trim(), parsed.Settings, Reason.Trim()), token),
                created => $"Created {created.Name} at version 1.",
                ct);
        }
        else if (revised is not null)
        {
            await RunAsync(
                token => _update(revised.PresetId,
                    new UpdateCostAndFillPresetRequest(revised.Current.Version, parsed.Settings, Reason.Trim()), token),
                updated => $"Saved {updated.Name} version {updated.Current.Version}. Earlier runs keep the version they used.",
                ct);
        }
    }

    public async Task MakeDefaultAsync(CancellationToken ct = default)
    {
        var preset = Find(SelectedPreset?.PresetId);
        if (preset is null || preset.IsDefault)
            return;
        if (string.IsNullOrWhiteSpace(DefaultReason))
        {
            ShowProblems([DefaultReasonRequiredText]);
            return;
        }

        ShowProblems([]);
        await RunAsync(
            token => _setDefault(new SetDefaultCostAndFillPresetRequest(preset.PresetId, DefaultReason.Trim()), token),
            changed =>
            {
                DefaultReason = string.Empty;
                return $"{changed.Name} is now the host default. Runs that do not choose a preset use it.";
            },
            ct);
    }

    private async Task RunAsync(
        Func<CancellationToken, Task<ApiResponse<CostAndFillPresetDto>>> send,
        Func<CostAndFillPresetDto, string> describe,
        CancellationToken ct)
    {
        IsBusy = true;
        Message = string.Empty;
        ErrorText = string.Empty;
        try
        {
            var response = await send(ct);
            if (response.Success && response.Data is not null)
            {
                Message = describe(response.Data);
                _selectAfterLoad = response.Data.PresetId;
                _mode = EditorMode.None;
                _revisingPresetId = null;
            }
            else
            {
                ErrorText = CostAndFillPresetPresentation.DescribeFailure(
                    response.StatusCode, response.ErrorMessage, "The preset change was not saved.");
                if (CostAndFillPresetPresentation.ReadError(response.ErrorMessage).Code == "stale_version")
                {
                    _mode = EditorMode.None;
                    _revisingPresetId = null;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            ErrorText = "The preset change was not saved. Check the connection to the host and try again.";
        }
        finally
        {
            IsBusy = false;
            RaiseEditorState();
        }

        await RefreshAsync(ct);
    }

    private void ShowProblems(IEnumerable<string> problems)
    {
        Problems.Clear();
        foreach (var problem in problems)
            Problems.Add(problem);
    }

    private CostAndFillPresetForm ReadForm() => new(
        CommissionKind, CommissionRate, CommissionMinimum, CommissionMaximum, SlippageBasisPoints,
        MarketImpactCoefficient, VolumeCapPercent, FillTiming, FillConservatism);

    private void LoadForm(CostAndFillPresetForm form)
    {
        CommissionKind = form.CommissionKind;
        CommissionRate = form.CommissionRate;
        CommissionMinimum = form.CommissionMinimum;
        CommissionMaximum = form.CommissionMaximum;
        SlippageBasisPoints = form.SlippageBasisPoints;
        MarketImpactCoefficient = form.MarketImpactCoefficient;
        VolumeCapPercent = form.VolumeCapPercent;
        FillTiming = form.FillTiming;
        FillConservatism = form.FillConservatism;
    }

    private void RaiseEditorState()
    {
        RaisePropertyChanged(nameof(IsEditing));
        RaisePropertyChanged(nameof(IsCreating));
        RaisePropertyChanged(nameof(SaveLabel));
        RaiseSelectionState();
    }

    private void RaiseSelectionState()
    {
        RaisePropertyChanged(nameof(HasSelection));
        RaisePropertyChanged(nameof(CanMakeDefault));
        RaisePropertyChanged(nameof(IsSelectedDefault));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        RefreshCommand?.NotifyCanExecuteChanged();
        StartCreateCommand?.NotifyCanExecuteChanged();
        StartReviseCommand?.NotifyCanExecuteChanged();
        SaveCommand?.NotifyCanExecuteChanged();
        CancelEditCommand?.NotifyCanExecuteChanged();
        MakeDefaultCommand?.NotifyCanExecuteChanged();
    }
}
