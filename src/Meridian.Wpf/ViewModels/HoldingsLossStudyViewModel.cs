using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.QuantScript.Plotting;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Losses the current holdings would have had on past market days, from the shared loss-study endpoint.
/// It reads only: nothing is ordered or saved. Figures for one account, service or operator are cleared
/// before another's can be shown.
/// </summary>
public sealed class HoldingsLossStudyViewModel : BindableBase, IDisposable
{
    private readonly ApiClientService _api;
    private string? _fundAccountId;
    private HoldingsLossStudyForm _form = HoldingsLossStudyForm.Default;
    private HoldingsLossStudyForm? _studiedForm;
    private HoldingsLossStudyView? _view;
    private IReadOnlyList<string> _problems = [];
    private IReadOnlyList<string> _sources = [""];
    private string _error = string.Empty;
    private bool _isRetired;

    public HoldingsLossStudyViewModel(ApiClientService api, string? fundAccountId = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _fundAccountId = fundAccountId;
        StudyCommand = new AsyncRelayCommand(StudyAsync, () => !_isRetired);
        StudyCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                RaisePropertyChanged(nameof(StudyButtonText));
        };
        _api.ServiceUrlChanged += OnServiceUrlChanged;
    }

    public IAsyncRelayCommand StudyCommand { get; }

    public IReadOnlyList<HoldingsLossOption> SessionChoices => HoldingsLossStudyPresentation.SessionChoices;

    public IReadOnlyList<HoldingsLossOption> ConfidenceChoices => HoldingsLossStudyPresentation.ConfidenceChoices;

    public IReadOnlyList<HoldingsLossOption> PriceBasisChoices => HoldingsLossStudyPresentation.PriceBasisChoices;

    /// <summary>The account to study, or null for the whole book. Changing it cancels a read and clears the figures.</summary>
    public string? FundAccountId
    {
        get => _fundAccountId;
        set
        {
            if (!SetProperty(ref _fundAccountId, value))
                return;
            Clear();
            RaisePropertyChanged(nameof(ScopeText));
        }
    }

    public string ScopeText => string.IsNullOrWhiteSpace(FundAccountId)
        ? "Studies every position you can read."
        : "Studies the account selected in the operating context.";

    public string Sessions { get => _form.Sessions; set => Edit(_form with { Sessions = value }, nameof(Sessions)); }

    public string Confidence { get => _form.Confidence; set => Edit(_form with { Confidence = value }, nameof(Confidence)); }

    public string PriceBasis { get => _form.PriceBasis; set => Edit(_form with { PriceBasis = value }, nameof(PriceBasis)); }

    public string BarSource { get => _form.BarSource; set => Edit(_form with { BarSource = value ?? string.Empty }, nameof(BarSource)); }

    public string Trades { get => _form.Trades; set => Edit(_form with { Trades = value ?? string.Empty }, nameof(Trades)); }

    /// <summary>Stored providers to choose between; the blank first entry chooses none.</summary>
    public IReadOnlyList<string> Sources
    {
        get => _sources;
        private set
        {
            if (SetProperty(ref _sources, value))
                RaisePropertyChanged(nameof(HasSourceChoice));
        }
    }

    public bool HasSourceChoice => Sources.Count > 1;

    public string StudyButtonText => StudyCommand.IsRunning ? "Reading price history…" : "Study holdings";

    public IReadOnlyList<string> Problems
    {
        get => _problems;
        private set
        {
            if (SetProperty(ref _problems, value))
                RaisePropertyChanged(nameof(HasProblems));
        }
    }

    public bool HasProblems => Problems.Count > 0;

    /// <summary>Why the study did not run; never shown beside figures.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
                RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => Error.Length > 0;

    public HoldingsLossStudyView? View
    {
        get => _view;
        private set
        {
            if (!SetProperty(ref _view, value))
                return;
            foreach (var name in new[]
            {
                nameof(HasView), nameof(HasFigures), nameof(HasProposalProblem), nameof(HasChecks), nameof(HasProviders),
                nameof(HasProviderNote), nameof(IsEdited), nameof(MeasuresTable), nameof(HoldingsTable), nameof(WorstDaysTable),
                nameof(ProvidersTable), nameof(DailyChangePlot), nameof(DistributionTable), nameof(HasDistribution)
            })
            {
                RaisePropertyChanged(name);
            }
        }
    }

    public bool HasView => View is not null;

    public bool HasFigures => View is { HasFigures: true };

    public bool HasProposalProblem => View is { ProposalProblem.Length: > 0 };

    public bool HasChecks => View is { Checks.Count: > 0 };

    public bool HasProviders => View is { Providers.Count: > 0 };

    public bool HasProviderNote => View is { ProviderNote.Length: > 0 };

    /// <summary>True when the inputs changed after the figures on screen were calculated.</summary>
    public bool IsEdited => View is not null && _studiedForm != _form;

    public WorkstationTableModel MeasuresTable => new WorkstationTableModel<HoldingsLossMeasureRow>(
        View?.Measures ?? [],
        Columns(
            new("Measure", nameof(HoldingsLossMeasureRow.Label), 400),
            new("Holdings now", nameof(HoldingsLossMeasureRow.Now), 260),
            [new("After the trades", nameof(HoldingsLossMeasureRow.After), 160), new("Change in loss", nameof(HoldingsLossMeasureRow.Change), 160)]),
        "Loss figures");

    public bool HasDistribution => View is { HasFigures: true, DistributionRows.Count: > 0 };

    public WorkstationTableModel DistributionTable => new WorkstationTableModel<HoldingsLossMeasureRow>(
        View?.DistributionRows ?? [],
        Columns(
            new("Measure", nameof(HoldingsLossMeasureRow.Label), 180),
            new("Holdings now", nameof(HoldingsLossMeasureRow.Now), 160),
            [new("After the trades", nameof(HoldingsLossMeasureRow.After), 160), new("Proposed minus current", nameof(HoldingsLossMeasureRow.Change), 200)]),
        "Daily loss distribution");

    public WorkstationTableModel HoldingsTable => new WorkstationTableModel<HoldingsLossHoldingRow>(
        View?.Holdings ?? [],
        View is { HasProposal: true }
            ?
            [
                new("Symbol", nameof(HoldingsLossHoldingRow.Symbol), 90),
                new("Value now", nameof(HoldingsLossHoldingRow.Value), 220),
                new("Value after", nameof(HoldingsLossHoldingRow.ValueAfter), 150),
                new("Part of the loss", nameof(HoldingsLossHoldingRow.Part), 150),
                new("Part after", nameof(HoldingsLossHoldingRow.PartAfter), 150),
                new("Price history", nameof(HoldingsLossHoldingRow.PriceHistory), 360)
            ]
            :
            [
                new("Symbol", nameof(HoldingsLossHoldingRow.Symbol), 90),
                new("Value now", nameof(HoldingsLossHoldingRow.Value), 220),
                new("Part of the loss", nameof(HoldingsLossHoldingRow.Part), 150),
                new("Price history", nameof(HoldingsLossHoldingRow.PriceHistory), 360)
            ],
        "What drives the average bad day",
        "No holdings",
        "There are no holdings to study.");

    public WorkstationTableModel WorstDaysTable => new WorkstationTableModel<HoldingsLossDayRow>(
        View?.WorstDays ?? [],
        View is { HasProposal: true }
            ?
            [
                new("Past day", nameof(HoldingsLossDayRow.Date), 110),
                new("Holdings now", nameof(HoldingsLossDayRow.Change), 150),
                new("After the trades", nameof(HoldingsLossDayRow.After), 150),
                new("What moved", nameof(HoldingsLossDayRow.Moves), 640)
            ]
            :
            [
                new("Past day", nameof(HoldingsLossDayRow.Date), 110),
                new("Holdings now", nameof(HoldingsLossDayRow.Change), 150),
                new("What moved", nameof(HoldingsLossDayRow.Moves), 640)
            ],
        "Worst past days",
        "No losing days",
        "No past day in the window would have lost money on these holdings.");

    public WorkstationTableModel ProvidersTable => new WorkstationTableModel<HoldingsLossProviderRow>(
        View?.Providers ?? [],
        [
            new("Provider", nameof(HoldingsLossProviderRow.Provider), 130),
            new("Prices", nameof(HoldingsLossProviderRow.Prices), 190),
            new("Average bad day", nameof(HoldingsLossProviderRow.AverageBadDay), 160),
            new("Value at risk", nameof(HoldingsLossProviderRow.ValueAtRisk), 160),
            new("Largest loss", nameof(HoldingsLossProviderRow.LargestLoss), 230),
            new("Read", nameof(HoldingsLossProviderRow.InUse), 80)
        ],
        "Loss figures by data provider");

    public PlotRequest? DailyChangePlot
    {
        get
        {
            if (View is not { HasFigures: true, Series.Count: > 1 } view)
                return null;
            var now = view.Series.Select(static point => (point.Date, point.Change)).ToArray();
            const string Title = "Change in value on each past day";
            return view.HasProposal
                ? new PlotRequest(Title, PlotType.MultiLine, MultiSeries:
                [
                    ("Holdings now", now),
                    ("After the trades", view.Series.Where(static point => point.ProposedChange is not null)
                        .Select(static point => (point.Date, point.ProposedChange!.Value)).ToArray())
                ])
                : new PlotRequest(Title, PlotType.Line, Series: now);
        }
    }

    /// <summary>Clears the figures and refuses further studies, for sign-out.</summary>
    public void Retire()
    {
        _isRetired = true;
        Clear();
        StudyCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _api.ServiceUrlChanged -= OnServiceUrlChanged;
        Retire();
    }

    private WorkstationTableColumnModel[] Columns(
        WorkstationTableColumnModel first, WorkstationTableColumnModel second, WorkstationTableColumnModel[] proposal) =>
        View is { HasProposal: true } ? [first, second, .. proposal] : [first, second];

    private void Edit(HoldingsLossStudyForm next, string property)
    {
        if (_form == next)
            return;
        _form = next;
        RaisePropertyChanged(property);
        RaisePropertyChanged(nameof(IsEdited));
    }

    private void OnServiceUrlChanged(object? sender, EventArgs e)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.InvokeAsync(Clear);
        else
            Clear();
    }

    private void Clear()
    {
        StudyCommand.Cancel();
        View = null;
        Problems = [];
        Error = string.Empty;
        BarSource = string.Empty;
        Sources = [""];
    }

    private async Task StudyAsync(CancellationToken ct)
    {
        var form = _form;
        var account = FundAccountId;
        var revision = _api.Configuration.Revision;
        Error = string.Empty;
        var parsed = HoldingsLossStudyPresentation.Parse(form);
        Problems = parsed.Problems;
        if (parsed.Request is not { } request)
        {
            View = null;
            return;
        }

        try
        {
            var route = string.IsNullOrWhiteSpace(account)
                ? UiApiRoutes.PortfolioLossStudy
                : $"{UiApiRoutes.PortfolioLossStudy}?fundAccountId={Uri.EscapeDataString(account)}";
            var response = await _api.PostWithResponseAsync<HoldingsLossStudyDto>(route, request, ct);
            if (ct.IsCancellationRequested || _isRetired || account != FundAccountId || revision != _api.Configuration.Revision)
                return;

            if (response.Success && response.Data is { } study)
            {
                var view = HoldingsLossStudyPresentation.Build(study, form.BarSource);
                _studiedForm = form;
                Sources = ["", .. view.SelectableSources];
                View = view;
                RaisePropertyChanged(nameof(IsEdited));
                return;
            }

            View = null;
            Error = HoldingsLossStudyPresentation.DescribeFailure(response.StatusCode, response.IsConnectionError, response.ErrorMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
