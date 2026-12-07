using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Wpf.Services;

using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels.CashFlows;

/// <summary>One eligible exercise entry with the operator's hypothetical selection.</summary>
public sealed class CashFlowExerciseChoiceViewModel : BindableBase
{
    private bool _include;
    private string _exerciseDate;
    private string _amount = string.Empty;
    private string _noticeEvidenceId = string.Empty;
    private string _noticeDate = string.Empty;

    public CashFlowExerciseChoiceViewModel(CashFlowExerciseEligibility entry, Action onChanged)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        OnChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        Dates = entry.Dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        _exerciseDate = Dates.FirstOrDefault() ?? string.Empty;
    }

    public CashFlowExerciseEligibility Entry { get; }
    private Action OnChanged { get; }
    public IReadOnlyList<string> Dates { get; }
    public string Label => $"{Entry.Side} · {Entry.StreamId} · {Entry.Style} until {Entry.WindowEnd:yyyy-MM-dd}";
    public string CalendarText => Entry.BusinessDayCalendarId is null ? "No notice calendar declared" : $"Notice calendar {Entry.BusinessDayCalendarId}";
    public bool Include { get => _include; set { if (SetProperty(ref _include, value)) OnChanged(); } }
    public string ExerciseDate { get => _exerciseDate; set { if (SetProperty(ref _exerciseDate, value ?? string.Empty)) OnChanged(); } }
    public string Amount { get => _amount; set { if (SetProperty(ref _amount, value ?? string.Empty)) OnChanged(); } }
    /// <summary>Date the notice was (or would be) given, yyyy-MM-dd; blank means the exercise date itself.</summary>
    public string NoticeDate { get => _noticeDate; set { if (SetProperty(ref _noticeDate, value ?? string.Empty)) OnChanged(); } }
    /// <summary>Identity of an approved exercise notice; when set the exercise is retained rather than hypothetical.</summary>
    public string NoticeEvidenceId { get => _noticeEvidenceId; set { if (SetProperty(ref _noticeEvidenceId, value ?? string.Empty)) OnChanged(); } }
}

/// <summary>Exact server decimals for one projected event; nothing is recomputed on the desktop.</summary>
public sealed record CashFlowEventRow(string Date, string StreamId, string OpeningBalance, string CashInterest, string ScheduledPrincipal,
    string ForecastPrepayment, string RedeemedPrincipal, string PremiumAndPenalty, string ClosingBalance, string Direction)
{
    public static CashFlowEventRow From(ContractualCashFlowEvent e) => new(
        e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), e.StreamId, Exact(e.OpeningBalance), Exact(e.CashInterest), Exact(e.ScheduledPrincipal),
        Exact(e.ForecastPrepayment), Exact(e.RedeemedPrincipal), $"{Exact(e.RedemptionPremium)} / {Exact(e.PrepaymentPenalty)}", Exact(e.ClosingBalance), e.Direction.ToString());

    public static string Exact(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One retained run as listed from its packet; an unverifiable packet shows only its identity and failure.</summary>
public sealed record CashFlowRetainedRunRow(Guid RunId, bool Verified, string Retained, string Request, string Events, string NetCash, string OutputHash)
{
    public static CashFlowRetainedRunRow From(ContractualCashFlowRunSummary s)
    {
        if (!s.Verified)
            return new(s.RunId, false, s.RunId.ToString("D"), $"Unverifiable: {s.VerificationFailure ?? "the retained packet could not be verified."}", string.Empty, string.Empty, string.Empty);
        var inputs = new List<string> { s.CalculationProfile is { Length: > 0 } profile ? $"profile {profile}" : "retained terms" };
        if (s.HypotheticalContract == true)
            inputs.Add("hypothetical contract");
        if (s.ExerciseCount is > 0)
            inputs.Add($"{s.ExerciseCount} exercise(s)");
        if (s.PrepaymentCount is > 0)
            inputs.Add($"{s.PrepaymentCount} prepayment(s)");
        if (s.CurvePinCount is > 0)
            inputs.Add($"{s.CurvePinCount} curve pin(s)");
        if (s.Horizon is { } horizon)
            inputs.Add($"horizon {horizon:yyyy-MM-dd}");
        return new(s.RunId, true,
            $"{s.RecordedAt:O} by {(string.IsNullOrWhiteSpace(s.Actor) ? "unknown actor" : s.Actor)}",
            $"valuation {s.ValuationDate:yyyy-MM-dd} · known by {s.KnowledgeCutoff:O} · {s.RateScenario ?? StructuredCashFlowScenario.Base} · {string.Join(" · ", inputs)}",
            (s.EventCount ?? 0).ToString(CultureInfo.InvariantCulture),
            s.TotalNetCash is { } net ? $"{CashFlowEventRow.Exact(net)} {s.Currency}".Trim() : "Unavailable",
            s.OutputHash ?? string.Empty);
    }
}

/// <summary>
/// Desktop parity for the browser cash-flow scenario workbench over the shared contractual cash-flow
/// routes: hypothetical valuation date, knowledge cutoff, horizon, rate shock, exercise selections and one
/// prepayment assumption; the result ladder with blockers; retained runs under a client-generated identity;
/// and replay verification of a retained run by output hash. Nothing here changes terms or posts.
/// </summary>
public sealed class ContractualCashFlowScenarioViewModel : BindableBase
{
    private readonly IWorkstationContractualCashFlowApiClient _client;
    private CancellationTokenSource? _operation;
    private bool _busy;
    private string _status = "Preview a scenario to see projected cash flows and exercise eligibility.";
    private DateTime _valuationDate = DateTime.UtcNow.Date;
    private string _knowledgeCutoff = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private DateTime? _horizon;
    private string _rateScenario = nameof(StructuredCashFlowScenario.Base);
    private bool _prepaymentEnabled;
    private string _prepaymentStreamId = string.Empty;
    private DateTime? _prepaymentStart;
    private DateTime? _prepaymentEnd;
    private string _prepaymentMethod = nameof(CashFlowPrepaymentMethod.Cpr);
    private string _prepaymentValue = string.Empty;
    private string _prepaymentPolicy = nameof(CashFlowRecastPolicy.PreservePayments);
    private ContractualCashFlowResult? _result;
    private ContractualCashFlowRun? _run;
    private Guid _runId = Guid.NewGuid();
    private string _runIdText = string.Empty;
    private ContractualCashFlowRun? _loadedRun;
    private string _replayStatus = string.Empty;
    private string _compareRunIdText = string.Empty;
    private ContractualCashFlowRunComparison? _comparison;
    private CashFlowRetainedRunRow? _selectedRetainedRun;
    private string _retainedRunsStatus = "Retained runs have not been listed yet.";
    private CancellationTokenSource? _listing;

    public ContractualCashFlowScenarioViewModel(IWorkstationContractualCashFlowApiClient client, string subjectKind, Guid subjectId, string subjectLabel)
    {
        CashDeltasTable = new WorkstationTableModel<CashFlowDateDelta>(
            CashDeltas,
            [
                new("Date", nameof(CashFlowDateDelta.Date), 95, "{0:yyyy-MM-dd}"),
                new("Stream", nameof(CashFlowDateDelta.StreamId), 110),
                new("First run", nameof(CashFlowDateDelta.LeftNetCash), 120),
                new("Second run", nameof(CashFlowDateDelta.RightNetCash), 120),
                new("Delta", nameof(CashFlowDateDelta.Delta), 120)
            ],
            "Net cash deltas by date",
            "No net cash differences",
            "Compare two retained runs of this subject to list dated net cash differences.");
        RetainedRunsTable = new WorkstationTableModel<CashFlowRetainedRunRow>(
            RetainedRuns,
            [
                new("Retained", nameof(CashFlowRetainedRunRow.Retained), 210),
                new("Request", nameof(CashFlowRetainedRunRow.Request), 320),
                new("Events", nameof(CashFlowRetainedRunRow.Events), 70),
                new("Net cash", nameof(CashFlowRetainedRunRow.NetCash), 130),
                new("Output hash", nameof(CashFlowRetainedRunRow.OutputHash), 160)
            ],
            "Retained cash-flow runs",
            "No retained runs",
            "Retain a calculated preview to keep a replayable packet; retained runs of this record are listed here.");
        EventsTable = new WorkstationTableModel<CashFlowEventRow>(
            Events,
            [
                new("Date", nameof(CashFlowEventRow.Date), 95),
                new("Stream", nameof(CashFlowEventRow.StreamId), 110),
                new("Opening balance", nameof(CashFlowEventRow.OpeningBalance), 120),
                new("Cash interest", nameof(CashFlowEventRow.CashInterest), 110),
                new("Scheduled principal", nameof(CashFlowEventRow.ScheduledPrincipal), 130),
                new("Forecast prepayment", nameof(CashFlowEventRow.ForecastPrepayment), 130),
                new("Redeemed principal", nameof(CashFlowEventRow.RedeemedPrincipal), 130),
                new("Premium / penalty", nameof(CashFlowEventRow.PremiumAndPenalty), 120),
                new("Closing balance", nameof(CashFlowEventRow.ClosingBalance), 120),
                new("Direction", nameof(CashFlowEventRow.Direction), 90)
            ],
            "Projected cash flows",
            "No projected events",
            "Preview a scenario to list the projected contractual events.");
        _client = client ?? throw new ArgumentNullException(nameof(client));
        DraftCheck = new PreparerDraftCheckViewModel(client);
        if (!ContractualCashFlowSubjectKinds.IsSupported(subjectKind))
            throw new ArgumentException("Unsupported contractual cash-flow subject kind.", nameof(subjectKind));
        if (subjectId == Guid.Empty)
            throw new ArgumentException("A subject identity is required.", nameof(subjectId));
        SubjectKind = subjectKind;
        SubjectId = subjectId;
        SubjectLabel = subjectLabel ?? string.Empty;
        PreviewCommand = new AsyncRelayCommand(PreviewAsync, () => !IsBusy);
        RetainRunCommand = new AsyncRelayCommand(RetainRunAsync, () => CanRetain);
        LoadRunCommand = new AsyncRelayCommand(LoadRunAsync, () => !IsBusy && Guid.TryParse(RunIdText, out _));
        VerifyReplayCommand = new AsyncRelayCommand(VerifyReplayAsync, () => !IsBusy && _loadedRun is not null);
        CompareRunsCommand = new AsyncRelayCommand(CompareRunsAsync, () => !IsBusy && _loadedRun is not null && Guid.TryParse(CompareRunIdText, out _));
        RefreshRunsCommand = new AsyncRelayCommand(RefreshRunsAsync);
        OpenSelectedRunCommand = new AsyncRelayCommand(OpenSelectedRunAsync, () => !IsBusy && SelectedRetainedRun is { Verified: true } row && row.RunId != _loadedRun?.RunId);
        CompareSelectedRunCommand = new AsyncRelayCommand(CompareSelectedRunAsync, () => !IsBusy && _loadedRun is not null && SelectedRetainedRun is { Verified: true } row && row.RunId != _loadedRun.RunId);
    }

    public string SubjectKind { get; }
    public PreparerDraftCheckViewModel DraftCheck { get; }
    public Guid SubjectId { get; }
    public string SubjectLabel { get; }
    public IReadOnlyList<string> RateScenarios { get; } = Enum.GetNames<StructuredCashFlowScenario>();
    public IReadOnlyList<string> PrepaymentMethods { get; } = Enum.GetNames<CashFlowPrepaymentMethod>();
    public IReadOnlyList<string> PrepaymentPolicies { get; } = Enum.GetNames<CashFlowRecastPolicy>();
    public ObservableCollection<CashFlowExerciseChoiceViewModel> Exercises { get; } = new();
    public ObservableCollection<CashFlowEventRow> Events { get; } = new();
    /// <summary>Dense-table projection of <see cref="Events"/> for the workstation grid control; rows track the collection.</summary>
    public WorkstationTableModel<CashFlowEventRow> EventsTable { get; }
    public ObservableCollection<string> Blockers { get; } = new();
    public ObservableCollection<string> ExerciseCalculations { get; } = new();
    public IAsyncRelayCommand PreviewCommand { get; }
    public IAsyncRelayCommand RetainRunCommand { get; }
    public IAsyncRelayCommand LoadRunCommand { get; }
    public IAsyncRelayCommand VerifyReplayCommand { get; }
    public IAsyncRelayCommand CompareRunsCommand { get; }
    /// <summary>Lists this subject's retained runs so one can be reopened without its identity in hand.</summary>
    public IAsyncRelayCommand RefreshRunsCommand { get; }
    public IAsyncRelayCommand OpenSelectedRunCommand { get; }
    public IAsyncRelayCommand CompareSelectedRunCommand { get; }
    public ObservableCollection<CashFlowRetainedRunRow> RetainedRuns { get; } = new();
    /// <summary>Dense-table projection of <see cref="RetainedRuns"/> for the workstation grid control.</summary>
    public WorkstationTableModel<CashFlowRetainedRunRow> RetainedRunsTable { get; }
    public CashFlowRetainedRunRow? SelectedRetainedRun
    {
        get => _selectedRetainedRun;
        set { if (SetProperty(ref _selectedRetainedRun, value)) NotifyCommands(); }
    }
    public string RetainedRunsStatusText { get => _retainedRunsStatus; private set => SetProperty(ref _retainedRunsStatus, value); }
    public ObservableCollection<CashFlowDateDelta> CashDeltas { get; } = new();
    /// <summary>Dense-table projection of <see cref="CashDeltas"/> for the workstation grid control.</summary>
    public WorkstationTableModel<CashFlowDateDelta> CashDeltasTable { get; }
    public ObservableCollection<string> BlockerDeltas { get; } = new();

    public DateTime ValuationDate { get => _valuationDate; set => Edit(ref _valuationDate, value); }
    public string KnowledgeCutoff { get => _knowledgeCutoff; set => Edit(ref _knowledgeCutoff, value ?? string.Empty); }
    public DateTime? Horizon { get => _horizon; set => Edit(ref _horizon, value); }
    public string RateScenario { get => _rateScenario; set => Edit(ref _rateScenario, value ?? nameof(StructuredCashFlowScenario.Base)); }
    public bool PrepaymentEnabled { get => _prepaymentEnabled; set => Edit(ref _prepaymentEnabled, value); }
    public string PrepaymentStreamId { get => _prepaymentStreamId; set => Edit(ref _prepaymentStreamId, value ?? string.Empty); }
    public DateTime? PrepaymentStart { get => _prepaymentStart; set => Edit(ref _prepaymentStart, value); }
    public DateTime? PrepaymentEnd { get => _prepaymentEnd; set => Edit(ref _prepaymentEnd, value); }
    public string PrepaymentMethod { get => _prepaymentMethod; set => Edit(ref _prepaymentMethod, value ?? nameof(CashFlowPrepaymentMethod.Cpr)); }
    public string PrepaymentValue { get => _prepaymentValue; set => Edit(ref _prepaymentValue, value ?? string.Empty); }
    public string PrepaymentPolicy { get => _prepaymentPolicy; set => Edit(ref _prepaymentPolicy, value ?? nameof(CashFlowRecastPolicy.PreservePayments)); }
    public string RunIdText { get => _runIdText; set { if (SetProperty(ref _runIdText, value ?? string.Empty)) LoadRunCommand.NotifyCanExecuteChanged(); } }

    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) NotifyCommands(); } }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public bool HasResult => _result is not null;
    public bool IsBlocked => _result is { IsCalculated: false };
    public bool CanRetain => _result is { IsCalculated: true } && _run is null && !IsBusy;
    public ContractualCashFlowResult? Result => _result;
    public ContractualCashFlowRun? Run => _run;
    public ContractualCashFlowRun? LoadedRun => _loadedRun;
    public Guid PendingRunId => _runId;
    public string ReplayStatusText { get => _replayStatus; private set => SetProperty(ref _replayStatus, value); }
    public string CompareRunIdText { get => _compareRunIdText; set { if (SetProperty(ref _compareRunIdText, value ?? string.Empty)) CompareRunsCommand.NotifyCanExecuteChanged(); } }
    public ContractualCashFlowRunComparison? Comparison => _comparison;
    public string ComparisonText => _comparison is { } c
        ? $"{c.LeftRunId:D} ({(c.LeftReplayVerified ? "replay verified" : "REPLAY FAILED")}) vs {c.RightRunId:D} ({(c.RightReplayVerified ? "replay verified" : "REPLAY FAILED")}) · {(c.SameRequest ? "same request" : "different requests")} · total net cash delta {CashFlowEventRow.Exact(c.TotalDelta)}"
        : string.Empty;

    public string EvidenceText => _result?.Evidence is { } e
        ? $"{e.EngineVersion} · input {e.InputHash} · output {e.OutputHash} · source terms {e.SourceTermsHash} (v{e.SourceVersion})" + (e.Warnings.Count > 0 ? $" · warnings: {string.Join("; ", e.Warnings)}" : string.Empty)
        : string.Empty;
    public string RunText => _run is { } run ? $"Run {run.RunId:D} retained {run.RecordedAt:O} by {run.Actor}. Replay needs no live terms, calendars or curves." : string.Empty;
    public string LoadedRunText => _loadedRun is { } run
        ? $"Run {run.RunId:D} · {run.SubjectKind} · recorded {run.RecordedAt:O} by {run.Actor} · valuation {run.Request.ValuationDate:yyyy-MM-dd} · {run.Request.RateScenario}{(run.Request.CalculationProfile is { Length: > 0 } profile ? $" · profile {profile}" : string.Empty)} · {run.Result.Events.Count} events · output {run.Result.Evidence.OutputHash}"
        : string.Empty;

    /// <summary>Builds the hypothetical request, or returns the reason it cannot be built.</summary>
    public ContractualCashFlowRequest? TryBuildRequest(out string? refusal)
    {
        refusal = null;
        if (!DateTimeOffset.TryParse(KnowledgeCutoff, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var cutoff))
        { refusal = "Enter the knowledge cutoff as an ISO-8601 instant."; return null; }
        if (!Enum.TryParse<StructuredCashFlowScenario>(RateScenario, out var scenario))
        { refusal = "Choose a supported rate scenario."; return null; }
        var exercises = new List<SelectedCashFlowExercise>();
        foreach (var choice in Exercises.Where(c => c.Include))
        {
            if (!DateOnly.TryParseExact(choice.ExerciseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exerciseDate)
                || !decimal.TryParse(choice.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
            { refusal = $"Choose an exercise date and a decimal amount for the {choice.Entry.Side} on {choice.Entry.StreamId}."; return null; }
            var noticeDate = exerciseDate;
            if (!string.IsNullOrWhiteSpace(choice.NoticeDate)
                && !DateOnly.TryParseExact(choice.NoticeDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out noticeDate))
            { refusal = $"Enter the notice date for the {choice.Entry.Side} on {choice.Entry.StreamId} as yyyy-MM-dd, or leave it blank to notice on the exercise date."; return null; }
            if (noticeDate > exerciseDate)
            { refusal = $"The notice date for the {choice.Entry.Side} on {choice.Entry.StreamId} cannot follow its exercise date."; return null; }
            var notice = string.IsNullOrWhiteSpace(choice.NoticeEvidenceId) ? null : choice.NoticeEvidenceId.Trim();
            exercises.Add(new SelectedCashFlowExercise(choice.Entry.Side, choice.Entry.EntryStartDate, choice.Entry.StreamId, exerciseDate, noticeDate, amount, notice is null, notice));
        }
        IReadOnlyList<CashFlowPrepaymentAssumption>? prepayments = null;
        if (PrepaymentEnabled)
        {
            if (string.IsNullOrWhiteSpace(PrepaymentStreamId) || PrepaymentStart is null || PrepaymentEnd is null
                || !decimal.TryParse(PrepaymentValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
                || !Enum.TryParse<CashFlowPrepaymentMethod>(PrepaymentMethod, out var method) || !Enum.TryParse<CashFlowRecastPolicy>(PrepaymentPolicy, out var policy))
            { refusal = "A prepayment assumption needs a stream, a [start, end) interval and a decimal value."; return null; }
            prepayments = [new CashFlowPrepaymentAssumption(PrepaymentStreamId.Trim(), DateOnly.FromDateTime(PrepaymentStart.Value), DateOnly.FromDateTime(PrepaymentEnd.Value), method, value, null, policy)];
        }
        return new ContractualCashFlowRequest(DateOnly.FromDateTime(ValuationDate), cutoff, Horizon is { } h ? DateOnly.FromDateTime(h) : null, scenario,
            exercises.Count > 0 ? exercises : null, prepayments);
    }

    private async Task PreviewAsync()
    {
        DraftCheck.SetRetainedTarget(null, null);
        var request = TryBuildRequest(out var refusal);
        if (request is null)
        { StatusText = refusal!; return; }
        var token = Begin("Previewing scenario…");
        try
        {
            var response = await _client.PreviewAsync(SubjectKind, SubjectId, request, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("Cash-flow scenario could not be previewed", response.StatusCode, response.ErrorMessage); return; }
            _run = null;
            Apply(response.Data, rebuildExercises: true);
            StatusText = response.Data.IsCalculated
                ? $"{response.Data.Events.Count} projected events. Retain the run to keep a replayable packet; nothing is posted."
                : $"Blocked by {response.Data.Blockers.Count} condition(s); resolve them before retaining.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusText = $"Cash-flow scenario could not be previewed: {ex.Message}"; }
        finally { End(token); }
    }

    private async Task RetainRunAsync()
    {
        DraftCheck.SetRetainedTarget(null, null);
        var request = TryBuildRequest(out var refusal);
        if (request is null)
        { StatusText = refusal!; return; }
        var token = Begin("Retaining run…");
        try
        {
            var response = await _client.RetainRunAsync(SubjectKind, SubjectId, new CreateContractualCashFlowRunRequest(_runId, request), token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("Cash-flow run could not be retained", response.StatusCode, response.ErrorMessage); return; }
            if (response.Data.RunId == Guid.Empty || response.Data.Result is null)
            { StatusText = "The projection became blocked before it could be retained; preview again and review the blockers."; return; }
            if (response.Data.SubjectId != SubjectId || response.Data.SubjectKind != SubjectKind || response.Data.RunId != _runId)
                throw new InvalidOperationException("The retained run does not match the exact requested subject and run identity. Refresh the selected record.");
            _run = response.Data;
            DraftCheck.SetRetainedTarget(SubjectKind == ContractualCashFlowSubjectKinds.Security ? SubjectId : null,
                SubjectKind == ContractualCashFlowSubjectKinds.Security ? response.Data.RunId : null);
            Apply(response.Data.Result, rebuildExercises: false);
            RaisePropertyChanged(nameof(Run));
            RaisePropertyChanged(nameof(RunText));
            StatusText = $"Run {response.Data.RunId:D} retained by {response.Data.Actor}.";
            _ = RefreshRunsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusText = $"Cash-flow run could not be retained: {ex.Message}"; }
        finally { End(token); }
    }

    private async Task LoadRunAsync()
    {
        DraftCheck.SetRetainedTarget(null, null);
        if (!Guid.TryParse(RunIdText, out var runId))
        { StatusText = "Enter a retained run identity."; return; }
        ClearComparison();
        var token = Begin("Loading retained run…");
        try
        {
            var response = await _client.GetRunAsync(SubjectKind, SubjectId, runId, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("Retained cash-flow run could not be loaded", response.StatusCode, response.ErrorMessage); return; }
            if (response.Data.SubjectId != SubjectId || response.Data.SubjectKind != SubjectKind || response.Data.RunId != runId)
                throw new InvalidOperationException("The retained run does not match the exact selected subject and run identity.");
            _loadedRun = response.Data;
            DraftCheck.SetRetainedTarget(SubjectKind == ContractualCashFlowSubjectKinds.Security ? SubjectId : null,
                SubjectKind == ContractualCashFlowSubjectKinds.Security ? response.Data.RunId : null);
            ReplayStatusText = string.Empty;
            RaisePropertyChanged(nameof(LoadedRun));
            RaisePropertyChanged(nameof(LoadedRunText));
            StatusText = "Retained run loaded. Verify replay to compare its output hash with a fresh preview of its request.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusText = $"Retained cash-flow run could not be loaded: {ex.Message}"; }
        finally { End(token); }
    }

    /// <summary>
    /// Reads the retained-run list independently of the scenario operation, so listing never cancels a preview
    /// and a preview never hides the list. Nothing is recalculated; rows come from the retained packets.
    /// </summary>
    private async Task RefreshRunsAsync()
    {
        _listing?.Cancel();
        var listing = new CancellationTokenSource();
        _listing = listing;
        RetainedRunsStatusText = "Listing retained runs…";
        try
        {
            var response = await _client.ListRunsAsync(SubjectKind, SubjectId, listing.Token).ConfigureAwait(true);
            if (listing.IsCancellationRequested)
                return;
            if (response is not { Success: true, Data: { } runs })
            {
                RetainedRunsStatusText = response?.StatusCode is 401 or 403
                    ? "Retained runs unavailable: this session lacks the view permission for the subject."
                    : Refused("Retained runs could not be listed", response?.StatusCode ?? 0, response?.ErrorMessage);
                return;
            }
            var selected = SelectedRetainedRun?.RunId;
            RetainedRuns.Clear();
            foreach (var run in runs)
                RetainedRuns.Add(CashFlowRetainedRunRow.From(run));
            SelectedRetainedRun = RetainedRuns.FirstOrDefault(r => r.RunId == selected);
            RetainedRunsStatusText = RetainedRuns.Count == 0
                ? "No runs retained for this record yet. Retain a calculated preview to keep a replayable packet."
                : $"{RetainedRuns.Count} retained run(s), newest first. Select one to open it, or to compare it with the open run.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!listing.IsCancellationRequested) RetainedRunsStatusText = $"Retained runs could not be listed: {ex.Message}"; }
        finally { if (ReferenceEquals(_listing, listing)) _listing = null; }
    }

    private Task OpenSelectedRunAsync()
    {
        if (SelectedRetainedRun is not { Verified: true } row)
            return Task.CompletedTask;
        RunIdText = row.RunId.ToString("D");
        return LoadRunAsync();
    }

    private Task CompareSelectedRunAsync()
    {
        if (SelectedRetainedRun is not { Verified: true } row || _loadedRun is null)
            return Task.CompletedTask;
        CompareRunIdText = row.RunId.ToString("D");
        return CompareRunsAsync();
    }

    private async Task VerifyReplayAsync()
    {
        if (_loadedRun is not { } run)
            return;
        var token = Begin("Verifying replay…");
        try
        {
            var response = await _client.PreviewAsync(SubjectKind, SubjectId, run.Request, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("Replay verification could not run", response.StatusCode, response.ErrorMessage); return; }
            var fresh = response.Data;
            var retained = run.Result.Evidence;
            ReplayStatusText = !fresh.IsCalculated
                ? $"Replay is blocked now ({string.Join(", ", fresh.Blockers.Select(b => b.Code))}); the retained packet stands on its own evidence."
                : string.Equals(fresh.Evidence.OutputHash, retained.OutputHash, StringComparison.Ordinal)
                    ? $"Replay matches: output hash {retained.OutputHash} reproduced from current terms, calendars and curves."
                    : $"Replay differs: retained output {retained.OutputHash}, current {fresh.Evidence.OutputHash}. Source terms {(string.Equals(retained.SourceTermsHash, fresh.Evidence.SourceTermsHash, StringComparison.Ordinal) ? "unchanged" : "changed")}.";
            StatusText = "Replay verification complete.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusText = $"Replay verification could not run: {ex.Message}"; }
        finally { End(token); }
    }

    /// <summary>A comparison belongs to the pair it was computed for; loading another run or starting a new comparison drops it first.</summary>
    private void ClearComparison()
    {
        _comparison = null;
        CashDeltas.Clear();
        BlockerDeltas.Clear();
        RaisePropertyChanged(nameof(Comparison));
        RaisePropertyChanged(nameof(ComparisonText));
    }

    private async Task CompareRunsAsync()
    {
        if (_loadedRun is not { } run || !Guid.TryParse(CompareRunIdText, out var other))
            return;
        if (other == run.RunId)
        { StatusText = "Choose two different retained runs to compare."; return; }
        ClearComparison();
        var token = Begin("Comparing retained runs…");
        try
        {
            var response = await _client.CompareRunsAsync(SubjectKind, SubjectId, run.RunId, other, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is null)
            { StatusText = Refused("Retained runs could not be compared", response.StatusCode, response.ErrorMessage); return; }
            _comparison = response.Data;
            CashDeltas.Clear();
            foreach (var delta in response.Data.CashDeltas)
                CashDeltas.Add(delta);
            BlockerDeltas.Clear();
            foreach (var delta in response.Data.BlockerDeltas)
                BlockerDeltas.Add($"{(delta.Side == "LeftOnly" ? "Only in first" : "Only in second")}: {delta.Code}{(delta.StreamId is null ? string.Empty : $" ({delta.StreamId})")}: {delta.Message}");
            RaisePropertyChanged(nameof(Comparison));
            RaisePropertyChanged(nameof(ComparisonText));
            StatusText = response.Data.CashDeltas.Count == 0 ? "No net cash differences between the two retained runs." : $"{response.Data.CashDeltas.Count} dated net cash difference(s).";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusText = $"Retained runs could not be compared: {ex.Message}"; }
        finally { End(token); }
    }

    private void Apply(ContractualCashFlowResult result, bool rebuildExercises)
    {
        _result = result;
        Events.Clear();
        foreach (var e in result.Events)
            Events.Add(CashFlowEventRow.From(e));
        Blockers.Clear();
        foreach (var b in result.Blockers)
            Blockers.Add($"{b.Code}{(b.StreamId is null ? string.Empty : $" ({b.StreamId})")}: {b.Message}");
        ExerciseCalculations.Clear();
        foreach (var c in result.ExerciseCalculations)
            ExerciseCalculations.Add($"{c.Selection.Side} {c.Selection.StreamId} on {c.Selection.ExerciseDate:yyyy-MM-dd}: dirty consideration {CashFlowEventRow.Exact(c.DirtyConsideration)} · premium {CashFlowEventRow.Exact(c.Premium)} · accrued {CashFlowEventRow.Exact(c.AccruedInterest)} · clean floor {CashFlowEventRow.Exact(c.CleanFloor)}");
        if (rebuildExercises)
        {
            var previous = Exercises.ToDictionary(c => Key(c.Entry), c => c);
            Exercises.Clear();
            foreach (var entry in result.ExerciseEligibility)
            {
                var choice = new CashFlowExerciseChoiceViewModel(entry, OnExerciseEdited);
                if (previous.TryGetValue(Key(entry), out var old))
                { choice.Include = old.Include; choice.ExerciseDate = old.ExerciseDate; choice.NoticeDate = old.NoticeDate; choice.Amount = old.Amount; choice.NoticeEvidenceId = old.NoticeEvidenceId; }
                Exercises.Add(choice);
            }
        }
        RaisePropertyChanged(nameof(HasResult));
        RaisePropertyChanged(nameof(IsBlocked));
        RaisePropertyChanged(nameof(Result));
        RaisePropertyChanged(nameof(EvidenceText));
        NotifyCommands();
    }

    private static string Key(CashFlowExerciseEligibility entry) => $"{entry.Side}:{entry.StreamId}:{entry.EntryStartDate:yyyy-MM-dd}";

    /// <summary>Any edit invalidates the previewed result and the run identity bound to the previous request.</summary>
    private void Edit<T>(ref T field, T value)
    {
        if (!SetProperty(ref field, value))
            return;
        Invalidate();
    }

    private void OnExerciseEdited() => Invalidate();

    private void Invalidate()
    {
        DraftCheck.SetRetainedTarget(null, null);
        _operation?.Cancel();
        _operation = null;
        _busy = false;
        RaisePropertyChanged(nameof(IsBusy));
        _result = null;
        _run = null;
        _runId = Guid.NewGuid();
        Events.Clear();
        Blockers.Clear();
        ExerciseCalculations.Clear();
        RaisePropertyChanged(nameof(HasResult));
        RaisePropertyChanged(nameof(IsBlocked));
        RaisePropertyChanged(nameof(Result));
        RaisePropertyChanged(nameof(Run));
        RaisePropertyChanged(nameof(RunText));
        RaisePropertyChanged(nameof(EvidenceText));
        RaisePropertyChanged(nameof(PendingRunId));
        NotifyCommands();
    }

    private static string Refused(string prefix, int statusCode, string? error) => statusCode switch
    {
        403 => $"{prefix}: this session lacks the view or modify permission for the subject.",
        404 => $"{prefix}: the subject or retained run was not found.",
        409 => $"{prefix}: {error ?? "the run identity conflicts with retained data"}.",
        _ => $"{prefix}: {error ?? "no response"}."
    };

    private CancellationToken Begin(string status)
    {
        _operation?.Cancel();
        _operation = new CancellationTokenSource();
        StatusText = status;
        IsBusy = true;
        return _operation.Token;
    }

    private void End(CancellationToken token)
    {
        if (_operation is null || token != _operation.Token)
            return;
        _operation = null;
        IsBusy = false;
    }

    private void NotifyCommands()
    {
        PreviewCommand.NotifyCanExecuteChanged();
        RetainRunCommand.NotifyCanExecuteChanged();
        LoadRunCommand.NotifyCanExecuteChanged();
        VerifyReplayCommand.NotifyCanExecuteChanged();
        CompareRunsCommand.NotifyCanExecuteChanged();
        OpenSelectedRunCommand.NotifyCanExecuteChanged();
        CompareSelectedRunCommand.NotifyCanExecuteChanged();
        RaisePropertyChanged(nameof(CanRetain));
    }
}
