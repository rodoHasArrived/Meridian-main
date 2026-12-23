using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Strategies.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Reviews one Backtest -> Paper promotion inside the Strategy shell: what the server's evaluation found,
/// what blocks approval, and the reviewer's own rationale, item-by-item confirmations and
/// acknowledgements. The server decides eligibility and records the decision; nothing here answers for
/// the reviewer.
/// </summary>
public sealed class StrategyPromotionReviewViewModel : BindableBase
{
    private readonly IStrategyPromotionApiClient _client;
    private CancellationTokenSource? _evaluation;
    private PromotionEvaluationResult? _result;
    private string? _runId;
    private string _title = string.Empty;
    private string _statusText = string.Empty;
    private string _errorText = string.Empty;
    private string _metricsText = string.Empty;
    private string _rationale = string.Empty;
    private string _reviewNotes = string.Empty;
    private bool _isOpen;
    private bool _isEvaluating;
    private bool _isApproving;

    public StrategyPromotionReviewViewModel(IStrategyPromotionApiClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        EvaluateCommand = new AsyncRelayCommand(EvaluateAsync, () => _runId is not null && !IsBusy);
        ApproveCommand = new AsyncRelayCommand(ApproveAsync, () => ApproveDisabledReason.Length == 0);
        CloseCommand = new RelayCommand(Close, () => !IsApproving);
        OpenEvidenceCommand = new RelayCommand(() => EvidenceRequested?.Invoke(this, _runId!), () => _runId is not null);
    }

    /// <summary>Raised with the new paper run id once the server has recorded the approval.</summary>
    public event EventHandler<string>? Approved;

    /// <summary>Raised with the run id whose evidence should be opened.</summary>
    public event EventHandler<string>? EvidenceRequested;

    public IAsyncRelayCommand EvaluateCommand { get; }
    public IAsyncRelayCommand ApproveCommand { get; }
    public IRelayCommand CloseCommand { get; }
    public IRelayCommand OpenEvidenceCommand { get; }

    /// <summary>Policy failures and approval blockers, in the server's words.</summary>
    public ObservableCollection<string> Blockers { get; } = [];
    public ObservableCollection<PromotionDisclosureReviewItem> Disclosures { get; } = [];
    public ObservableCollection<PromotionChecklistReviewItem> Items { get; } = [];

    public string? RunId => _runId;
    public bool IsBusy => IsEvaluating || IsApproving;
    public bool HasBlockers => Blockers.Count > 0;
    public bool HasError => ErrorText.Length > 0;
    public bool NeedsEvidence { get; private set; }

    /// <summary>The form is offered only when nothing the reviewer enters could still be refused outright.</summary>
    public bool ShowForm => _result is { IsEligible: true } && Blockers.Count == 0;

    public bool CanEdit => !IsApproving;

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string MetricsText
    {
        get => _metricsText;
        private set => SetProperty(ref _metricsText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
                RaisePropertyChanged(nameof(HasError));
        }
    }

    public string Rationale
    {
        get => _rationale;
        set
        {
            if (SetProperty(ref _rationale, value ?? string.Empty))
                RefreshApproval();
        }
    }

    public string ReviewNotes
    {
        get => _reviewNotes;
        set => SetProperty(ref _reviewNotes, value ?? string.Empty);
    }

    public bool IsEvaluating
    {
        get => _isEvaluating;
        private set
        {
            if (SetProperty(ref _isEvaluating, value))
                RefreshApproval();
        }
    }

    public bool IsApproving
    {
        get => _isApproving;
        private set
        {
            if (!SetProperty(ref _isApproving, value))
                return;
            RaisePropertyChanged(nameof(CanEdit));
            CloseCommand.NotifyCanExecuteChanged();
            RefreshApproval();
        }
    }

    /// <summary>The first thing still missing from the review; empty when it can be approved.</summary>
    public string ApproveDisabledReason
    {
        get
        {
            if (IsApproving)
                return "The approval is being recorded.";
            if (!ShowForm || IsEvaluating)
                return "Evaluate an eligible run first.";
            if (Disclosures.FirstOrDefault(static item => item.RequiresAcknowledgement && !item.IsAcknowledged) is { } unread)
                return $"Acknowledge \"{unread.Title}\" before approving.";
            foreach (var item in Items)
            {
                if (!item.IsConfirmed)
                    return $"Confirm \"{item.Label}\" before approving.";
                if (string.IsNullOrWhiteSpace(item.EvidenceReference))
                    return $"Choose the evidence you relied on for \"{item.Label}\".";
            }

            return string.IsNullOrWhiteSpace(Rationale) ? "Write why this strategy should start paper trading." : string.Empty;
        }
    }

    /// <summary>
    /// Opens the review of a run and evaluates it. A review already open for the same run keeps what the
    /// reviewer has entered, and one being approved is never replaced.
    /// </summary>
    public Task OpenAsync(string runId, string strategyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (IsApproving || (IsOpen && string.Equals(_runId, runId, StringComparison.Ordinal) && (_result is not null || IsEvaluating)))
            return Task.CompletedTask;

        _runId = runId;
        RaisePropertyChanged(nameof(RunId));
        Title = $"Promote {strategyName} to paper trading";
        Rationale = string.Empty;
        ReviewNotes = string.Empty;
        IsOpen = true;
        return EvaluateAsync();
    }

    public void Close()
    {
        if (IsApproving)
            return;
        _evaluation?.Cancel();
        _evaluation = null;
        IsEvaluating = false;
        _runId = null;
        RaisePropertyChanged(nameof(RunId));
        IsOpen = false;
        Apply(null);
        ErrorText = string.Empty;
    }

    private async Task EvaluateAsync()
    {
        if (_runId is not { } runId || IsApproving)
            return;

        _evaluation?.Cancel();
        var current = new CancellationTokenSource();
        _evaluation = current;
        Apply(null);
        ErrorText = string.Empty;
        StatusText = "Evaluating this run...";
        IsEvaluating = true;
        try
        {
            var response = await _client.EvaluateAsync(runId, current.Token).ConfigureAwait(true);
            // A later evaluation, or closing the panel, owns the screen now.
            if (!ReferenceEquals(_evaluation, current))
                return;
            Apply(response.Evaluation);
            ErrorText = response.Failure ?? string.Empty;
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_evaluation, current))
            {
                _evaluation = null;
                IsEvaluating = false;
            }

            current.Dispose();
        }
    }

    private async Task ApproveAsync()
    {
        if (ApproveDisabledReason.Length > 0 || _runId is not { } runId)
            return;

        ErrorText = string.Empty;
        IsApproving = true;
        StrategyPromotionDecisionResponse response;
        try
        {
            // Not cancellable: once sent, only the server's answer says whether it was recorded.
            response = await _client.ApproveAsync(BuildRequest(runId)).ConfigureAwait(true);
        }
        finally
        {
            IsApproving = false;
        }

        if (response.Decision is { Success: true, NewRunId: { Length: > 0 } newRunId })
        {
            Close();
            Approved?.Invoke(this, newRunId);
            return;
        }

        ErrorText = response.Failure ?? response.Decision?.Reason ?? "The server refused the approval and gave no reason.";
        if (response.Unconfirmed)
            Apply(null);
    }

    internal PromotionApprovalRequest BuildRequest(string runId) =>
        new(
            RunId: runId,
            ReviewNotes: string.IsNullOrWhiteSpace(ReviewNotes) ? null : ReviewNotes.Trim(),
            ApprovalReason: Rationale.Trim(),
            ApprovalChecklist: [.. Items.Select(static item => item.Item)],
            EvidenceReferences: [.. Items.Select(static item => $"{item.Item}:{item.EvidenceReference}")])
        {
            ChecklistReviews =
            [
                .. Items.Select(static item => new PromotionChecklistReview(
                    item.Item, item.EvidenceReference, string.IsNullOrWhiteSpace(item.Note) ? null : item.Note.Trim()))
            ],
            AcknowledgedDisclosures =
            [
                .. Disclosures.Where(static item => item.IsAcknowledged).Select(static item => item.Id)
            ]
        };

    private void Apply(PromotionEvaluationResult? result)
    {
        foreach (var item in Items)
            item.PropertyChanged -= OnReviewChanged;
        foreach (var item in Disclosures)
            item.PropertyChanged -= OnReviewChanged;
        Items.Clear();
        Disclosures.Clear();
        Blockers.Clear();
        NeedsEvidence = false;
        _result = result;

        if (result is null)
        {
            StatusText = string.Empty;
            MetricsText = string.Empty;
        }
        else
        {
            StatusText = result.Reason;
            MetricsText = DescribeMetrics(result);
            foreach (var reason in result.BlockingReasons ?? [])
                Blockers.Add(reason);
            foreach (var blocker in result.ApprovalBlockers)
                Blockers.Add(blocker.Message);
            NeedsEvidence = result.ApprovalBlockers.Any(static blocker =>
                blocker.Code == PromotionApprovalBlockerCodes.EvidenceReferenceMissing);
            if (result.IsEligible && result.ChecklistItems.Count == 0)
                Blockers.Add("The evaluation did not include what to review. Evaluate the run again.");

            foreach (var disclosure in result.Disclosures)
                Disclosures.Add(new PromotionDisclosureReviewItem(disclosure));
            foreach (var item in result.ChecklistItems)
                Items.Add(new PromotionChecklistReviewItem(item, result.CitableEvidenceReferences));
            foreach (var item in Items)
                item.PropertyChanged += OnReviewChanged;
            foreach (var item in Disclosures)
                item.PropertyChanged += OnReviewChanged;
        }

        RaisePropertyChanged(nameof(HasBlockers));
        RaisePropertyChanged(nameof(NeedsEvidence));
        RefreshApproval();
    }

    private void OnReviewChanged(object? sender, PropertyChangedEventArgs e) => RefreshApproval();

    private void RefreshApproval()
    {
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(ShowForm));
        RaisePropertyChanged(nameof(ApproveDisabledReason));
        ApproveCommand.NotifyCanExecuteChanged();
        EvaluateCommand.NotifyCanExecuteChanged();
        OpenEvidenceCommand.NotifyCanExecuteChanged();
    }

    private static string DescribeMetrics(PromotionEvaluationResult result)
    {
        var text = $"Sharpe {result.SharpeRatio:F2}, maximum drawdown {result.MaxDrawdownPercent:P1}, return {result.TotalReturn:P1}";
        if (result.Selection is not { TrialCount: > 1 } selection)
            return text;
        return selection.DeflatedSharpeProbability is { } probability
            ? $"{text}, {selection.TrialCount} variants tried, deflated Sharpe {probability:P0}"
            : $"{text}, {selection.TrialCount} variants tried, deflated Sharpe unavailable";
    }
}

/// <summary>One thing the evaluation disclosed, and whether the reviewer has taken it into account.</summary>
public sealed class PromotionDisclosureReviewItem(PromotionDisclosure disclosure) : BindableBase
{
    private bool _isAcknowledged;

    public string Id => disclosure.Id;
    public string Title => disclosure.Title;
    public string Detail => disclosure.Detail;
    public bool RequiresAcknowledgement => disclosure.RequiresAcknowledgement;
    public string AcknowledgeName => $"I have taken this into account: {disclosure.Title}";

    public bool IsAcknowledged
    {
        get => _isAcknowledged;
        set => SetProperty(ref _isAcknowledged, value);
    }
}

/// <summary>One checklist item: confirmed on its own, with the evidence relied on and an optional note.</summary>
public sealed class PromotionChecklistReviewItem : BindableBase
{
    private bool _isConfirmed;
    private string? _evidenceReference;
    private string _note = string.Empty;

    public PromotionChecklistReviewItem(string item, IReadOnlyList<string> evidenceOptions)
    {
        Item = item;
        EvidenceOptions = evidenceOptions;
        // Preselected only when there is nothing to choose between.
        _evidenceReference = evidenceOptions.Count == 1 ? evidenceOptions[0] : null;
    }

    public string Item { get; }
    public IReadOnlyList<string> EvidenceOptions { get; }
    public string Label => Describe(Item).Label;
    public string Question => Describe(Item).Question;
    public string EvidenceName => $"Evidence for {Label}";
    public string NoteName => $"Note on {Label}";

    public bool IsConfirmed
    {
        get => _isConfirmed;
        set => SetProperty(ref _isConfirmed, value);
    }

    public string? EvidenceReference
    {
        get => _evidenceReference;
        set => SetProperty(ref _evidenceReference, value);
    }

    public string Note
    {
        get => _note;
        set => SetProperty(ref _note, value ?? string.Empty);
    }

    // An item this build does not know is still shown, by its own code.
    private static (string Label, string Question) Describe(string item) => item switch
    {
        "DK1_TRUST_PACKET_REVIEWED" => ("DK1 data trust", "The market data behind this run is trustworthy enough to paper trade."),
        "RUN_LINEAGE_REVIEWED" => ("Run lineage", "This run's strategy version, parameters and dataset are the ones I mean to promote."),
        "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED" => ("Portfolio/Ledger continuity", "The run's portfolio and ledger agree with each other."),
        "RISK_CONTROLS_REVIEWED" => ("Risk controls", "The risk limits that will apply in paper trading are in place."),
        _ => (item, item)
    };
}
