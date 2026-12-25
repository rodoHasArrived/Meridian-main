using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>What the current holdings would do if a past market period happened again.</summary>
public sealed class HoldingsPeriodReplayViewModel : HoldingsStudyViewModel<HoldingsPeriodReplayForm, HoldingsPeriodReplayRequest, HoldingsPeriodReplayDto>
{
    private IReadOnlyList<string> _sources = [""];
    private IReadOnlyList<HoldingsReplayStretchChoice> _otherStretches = [];

    public HoldingsPeriodReplayViewModel(ApiClientService api, string? fundAccountId = null)
        : base(api, new HoldingsPeriodReplayClient(api), HoldingsPeriodReplayForm.Default, fundAccountId)
    {
        ReplayStretchCommand = new AsyncRelayCommand<HoldingsReplayStretchChoice>(ReplayStretchAsync);
    }

    /// <summary>Replays one of the stretches found, with the inputs that found it.</summary>
    public IAsyncRelayCommand<HoldingsReplayStretchChoice> ReplayStretchCommand { get; }

    public IReadOnlyList<HoldingsLossOption> PeriodChoices => HoldingsPeriodReplayPresentation.PeriodChoices;
    public IReadOnlyList<HoldingsLossOption> StretchChoices => HoldingsPeriodReplayPresentation.StretchChoices;
    public IReadOnlyList<HoldingsLossOption> SearchChoices => HoldingsPeriodReplayPresentation.SearchChoices;
    public IReadOnlyList<HoldingsLossOption> PriceBasisChoices => HoldingsLossStudyPresentation.PriceBasisChoices;

    public string Period
    {
        get => Form.Period;
        set
        {
            // A list being rebuilt reports no selection; that is not a choice.
            if (value is not null && value != Form.Period)
                Edit(HoldingsPeriodReplayPresentation.WithPeriod(Form, value));
        }
    }

    public bool IsSearching => Form.Period == HoldingsPeriodReplayPresentation.Costliest;
    public bool HasDates => !IsSearching;

    /// <summary>A named period's dates come from an index and not from these holdings.</summary>
    public bool IsKnownPeriod => HasDates && Form.Period != HoldingsPeriodReplayPresentation.ChosenDates;

    public string From { get => Form.From; set => Edit(HoldingsPeriodReplayPresentation.WithDates(Form, value ?? string.Empty, Form.To)); }
    public string To { get => Form.To; set => Edit(HoldingsPeriodReplayPresentation.WithDates(Form, Form.From, value ?? string.Empty)); }
    public string Stretch { get => Form.Stretch; set => Edit(Form with { Stretch = value ?? Form.Stretch }); }
    public string Search { get => Form.Search; set => Edit(Form with { Search = value ?? Form.Search }); }
    public string PriceBasis { get => Form.PriceBasis; set => Edit(Form with { PriceBasis = value ?? Form.PriceBasis }); }
    public string BarSource { get => Form.BarSource; set => Edit(Form with { BarSource = value ?? string.Empty }); }
    public string Volatility { get => Form.Volatility; set => Edit(Form with { Volatility = value ?? string.Empty }); }
    public string OptionRate { get => Form.OptionRate; set => Edit(Form with { OptionRate = value ?? string.Empty }); }
    public string DividendYield { get => Form.DividendYield; set => Edit(Form with { DividendYield = value ?? string.Empty }); }
    public string StandIns { get => Form.StandIns; set => Edit(Form with { StandIns = value ?? string.Empty }); }
    public string Trades { get => Form.Trades; set => Edit(Form with { Trades = value ?? string.Empty }); }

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

    /// <summary>Stretches the search found besides the one shown.</summary>
    public IReadOnlyList<HoldingsReplayStretchChoice> OtherStretches
    {
        get => _otherStretches;
        private set
        {
            if (SetProperty(ref _otherStretches, value))
                RaisePropertyChanged(nameof(HasOtherStretches));
        }
    }

    public bool HasOtherStretches => OtherStretches.Count > 0;

    protected override string RunText => "Replay holdings";
    protected override string RunningText => "Replaying price history…";
    protected override string IdPrefix => "HoldingsReplay";
    protected override HoldingsStudyParse<HoldingsPeriodReplayRequest> Parse(HoldingsPeriodReplayForm form) => HoldingsPeriodReplayPresentation.Parse(form);
    protected override HoldingsPeriodReplayForm FormFor(HoldingsPeriodReplayRequest request) => HoldingsPeriodReplayPresentation.FormFor(request);
    protected override HoldingsStudyView Build(HoldingsPeriodReplayDto result) => HoldingsPeriodReplayPresentation.Build(result);
    protected override HoldingsPeriodReplayRequest? Keepable(HoldingsPeriodReplayDto result) => result.Current is null ? null : result.Assumptions;

    protected override void OnEdited(HoldingsPeriodReplayForm form)
    {
        // A provider in force must be visible, also before a run has listed the stored ones.
        if (form.BarSource.Length > 0 && !Sources.Contains(form.BarSource, StringComparer.OrdinalIgnoreCase))
            Sources = [.. Sources, form.BarSource];
    }

    protected override void OnResult(HoldingsPeriodReplayDto? result)
    {
        OtherStretches = result is null ? [] : HoldingsPeriodReplayPresentation.OtherStretches(result);
        if (result is null)
            return;
        // Rebuilding the list makes the box report no selection, so the choice is put back.
        var chosen = Form.BarSource;
        Sources = ["", .. HoldingsPeriodReplayPresentation.SelectableSources(result, chosen)];
        BarSource = chosen;
    }

    private Task ReplayStretchAsync(HoldingsReplayStretchChoice? stretch) => stretch is null || RanForm is not { } ran ? Task.CompletedTask
        : RunWithAsync(HoldingsPeriodReplayPresentation.WithDates(ran, HoldingsPeriodReplayPresentation.Text(stretch.From), HoldingsPeriodReplayPresentation.Text(stretch.To)));
}
