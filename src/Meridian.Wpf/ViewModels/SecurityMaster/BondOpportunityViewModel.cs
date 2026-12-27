using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels.SecurityMaster;

/// <summary>One figure's typed bounds. Rates are typed as percentages.</summary>
public sealed class BondCriterionInput(BondOpportunityMetric metric, string label, bool isPercent, Action changed) : BindableBase
{
    private string _minimum = string.Empty;
    private string _maximum = string.Empty;

    public BondOpportunityMetric Metric { get; } = metric;
    public string Label { get; } = label;
    public bool IsPercent { get; } = isPercent;
    public string MinimumName => "Minimum " + Label;
    public string MaximumName => "Maximum " + Label;
    public string Minimum { get => _minimum; set { if (SetProperty(ref _minimum, value ?? string.Empty)) changed(); } }
    public string Maximum { get => _maximum; set { if (SetProperty(ref _maximum, value ?? string.Empty)) changed(); } }
}

public sealed record BondOpportunityDisplayRow(string Order, string Bond, string Terms, string YieldToWorst, string OverFunding,
    string Spread, string Duration, string Quote, string Standing, string Holdings);

public sealed record BondStudyRunDisplayRow(string AsOf, string Settlement, string Outcome, string Review, string Changes);

public sealed record BondStudyChoice(Guid StudyId, string Label);

public sealed record BondOpportunityMetricChoice(BondOpportunityMetric Metric, string Label);

/// <summary>
/// Desktop Accounting → Bond opportunities. It posts the browser's request and shows the server's
/// answer: which matching bonds meet yield, spread and duration criteria on retained quotes, saved
/// studies with their weekday rechecks, and overlap with an account. It creates no order.
/// </summary>
public sealed class BondOpportunityViewModel : BindableBase, IDisposable
{
    private readonly IWorkstationBondOpportunityApiClient _client;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _operation;
    private BondOpportunityResult? _result;
    private BondHoldingsOverlapResult? _overlap;
    private BondOpportunityStudy? _study;
    private BondOpportunityMonitor? _monitor;
    private bool _resultIsNewScreen;
    private bool _isBusy;
    private DateTime? _asOf;
    private DateTime? _settlement;
    private DateTime? _maturityFrom;
    private DateTime? _maturityTo;
    private DateTime? _recheckAsOf;
    private DateTime? _recheckSettlement;
    private string _issuer = string.Empty;
    private string _currency = string.Empty;
    private string _coupon = AnyCoupon;
    private string _agency = string.Empty;
    private string _ratings = string.Empty;
    private string _maximumAgeDays = "7";
    private string _provider = string.Empty;
    private bool _acceptEvaluated = true;
    private bool _acceptIndicative = true;
    private bool _acceptExecutable = true;
    private bool _acceptTrades;
    private string _fundingRate = string.Empty;
    private string _fundingCurrency = string.Empty;
    private BondOpportunityMetricChoice _rankBy;
    private bool _lowestFirst;
    private bool _keepUnverified;
    private string _excludedIssuers = string.Empty;
    private string _studyName = string.Empty;
    private BondStudyChoice? _selectedStudy;
    private string _accountId = string.Empty;
    private string _bookId = string.Empty;
    private string _issuerLimit = string.Empty;
    private string _status = "Choose the bonds and criteria, then price them on retained quotes. No order is created.";
    private string _coverage = string.Empty;
    private string _limitations = string.Empty;
    private string _changes = string.Empty;
    private string _studyText = string.Empty;
    private string _scheduleText = string.Empty;
    private string _holdingsText = string.Empty;

    private const string AnyCoupon = "Any coupon";

    public BondOpportunityViewModel(IWorkstationBondOpportunityApiClient client, TimeProvider? clock = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _clock = clock ?? TimeProvider.System;
        var today = _clock.GetUtcNow().UtcDateTime.Date;
        (_asOf, _settlement, _maturityFrom, _maturityTo, _recheckAsOf, _recheckSettlement) = (today, today, today, today.AddYears(30), today, today);
        Criteria =
        [
            new(BondOpportunityMetric.YieldToWorst, "yield to worst (%)", true, InputChanged),
            new(BondOpportunityMetric.Yield, "yield to maturity (%)", true, InputChanged),
            new(BondOpportunityMetric.YieldOverFunding, "yield over funding (%)", true, InputChanged),
            new(BondOpportunityMetric.SpreadToCurve, "spread to curve (%)", true, InputChanged),
            new(BondOpportunityMetric.Duration, "duration (years)", false, InputChanged),
            new(BondOpportunityMetric.QuotedCleanPrice, "quoted clean price (per 100)", false, InputChanged)
        ];
        RankChoices =
        [
            new(BondOpportunityMetric.YieldToWorst, "Yield to worst"), new(BondOpportunityMetric.Yield, "Yield to maturity"),
            new(BondOpportunityMetric.YieldOverFunding, "Yield over funding"), new(BondOpportunityMetric.SpreadToCurve, "Spread to curve"),
            new(BondOpportunityMetric.Duration, "Duration"), new(BondOpportunityMetric.QuotedCleanPrice, "Quoted clean price")
        ];
        _rankBy = RankChoices[0];
        ScreenCommand = new AsyncRelayCommand(ScreenAsync, () => !IsBusy);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy && _result is not null && _resultIsNewScreen && StudyName.Trim().Length > 0);
        LoadStudiesCommand = new AsyncRelayCommand(LoadStudiesAsync, () => !IsBusy);
        OpenStudyCommand = new AsyncRelayCommand(OpenStudyAsync, () => !IsBusy && SelectedStudy is not null);
        RecheckCommand = new AsyncRelayCommand(RecheckAsync, () => !IsBusy && _study is not null);
        ToggleScheduleCommand = new AsyncRelayCommand(ToggleScheduleAsync, () => !IsBusy && _study is not null);
        MarkReviewedCommand = new AsyncRelayCommand(MarkReviewedAsync, () => !IsBusy && _monitor is { RunsAwaitingReview: > 0 });
        CompareHoldingsCommand = new AsyncRelayCommand(CompareHoldingsAsync, () => !IsBusy && _result is { Rows.Count: > 0 });
    }

    public IReadOnlyList<BondCriterionInput> Criteria { get; }
    public IReadOnlyList<BondOpportunityMetricChoice> RankChoices { get; }
    public IReadOnlyList<string> CouponChoices { get; } = [AnyCoupon, "Fixed", "ZeroCoupon", "Floating", "InflationLinked"];
    public ObservableCollection<BondOpportunityDisplayRow> Rows { get; } = [];
    public ObservableCollection<BondStudyRunDisplayRow> Runs { get; } = [];
    public ObservableCollection<BondStudyChoice> Studies { get; } = [];

    public IAsyncRelayCommand ScreenCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand LoadStudiesCommand { get; }
    public IAsyncRelayCommand OpenStudyCommand { get; }
    public IAsyncRelayCommand RecheckCommand { get; }
    public IAsyncRelayCommand ToggleScheduleCommand { get; }
    public IAsyncRelayCommand MarkReviewedCommand { get; }
    public IAsyncRelayCommand CompareHoldingsCommand { get; }

    public WorkstationTableModel<BondOpportunityDisplayRow> Table => field ??= new(Rows,
        [
            new("Order", nameof(BondOpportunityDisplayRow.Order), 150),
            new("Bond", nameof(BondOpportunityDisplayRow.Bond), 240),
            new("Terms", nameof(BondOpportunityDisplayRow.Terms), 150),
            new("Yield to worst", nameof(BondOpportunityDisplayRow.YieldToWorst), 110),
            new("Over funding", nameof(BondOpportunityDisplayRow.OverFunding), 110),
            new("Spread", nameof(BondOpportunityDisplayRow.Spread), 110),
            new("Duration", nameof(BondOpportunityDisplayRow.Duration), 110),
            new("Retained quote", nameof(BondOpportunityDisplayRow.Quote), 230),
            new("Standing", nameof(BondOpportunityDisplayRow.Standing), 280),
            new("Account holdings", nameof(BondOpportunityDisplayRow.Holdings), 300)
        ],
        "Priced bonds", "No bonds to show", "Price a screen or open a saved study.");

    public WorkstationTableModel<BondStudyRunDisplayRow> RunTable => field ??= new(Runs,
        [
            new("As of", nameof(BondStudyRunDisplayRow.AsOf), 100),
            new("Settlement", nameof(BondStudyRunDisplayRow.Settlement), 100),
            new("Outcome", nameof(BondStudyRunDisplayRow.Outcome), 260),
            new("Review", nameof(BondStudyRunDisplayRow.Review), 110),
            new("Changes", nameof(BondStudyRunDisplayRow.Changes), 700)
        ],
        "Weekday rechecks", "No rechecks to show", "Turn on the weekday recheck for an open study.");

    public DateTime? AsOf { get => _asOf; set => SetInput(ref _asOf, value); }
    public DateTime? Settlement { get => _settlement; set => SetInput(ref _settlement, value); }
    public DateTime? MaturityFrom { get => _maturityFrom; set => SetInput(ref _maturityFrom, value); }
    public DateTime? MaturityTo { get => _maturityTo; set => SetInput(ref _maturityTo, value); }
    public string Issuer { get => _issuer; set => SetInput(ref _issuer, value ?? string.Empty); }
    public string Currency { get => _currency; set => SetInput(ref _currency, value ?? string.Empty); }
    public string Coupon { get => _coupon; set => SetInput(ref _coupon, value ?? AnyCoupon); }
    public string Agency { get => _agency; set => SetInput(ref _agency, value ?? string.Empty); }
    public string Ratings { get => _ratings; set => SetInput(ref _ratings, value ?? string.Empty); }
    public string MaximumAgeDays { get => _maximumAgeDays; set => SetInput(ref _maximumAgeDays, value ?? string.Empty); }
    public string Provider { get => _provider; set => SetInput(ref _provider, value ?? string.Empty); }
    public bool AcceptEvaluated { get => _acceptEvaluated; set => SetInput(ref _acceptEvaluated, value); }
    public bool AcceptIndicative { get => _acceptIndicative; set => SetInput(ref _acceptIndicative, value); }
    public bool AcceptExecutable { get => _acceptExecutable; set => SetInput(ref _acceptExecutable, value); }
    public bool AcceptTrades { get => _acceptTrades; set => SetInput(ref _acceptTrades, value); }
    public string FundingRate { get => _fundingRate; set => SetInput(ref _fundingRate, value ?? string.Empty); }
    public string FundingCurrency { get => _fundingCurrency; set => SetInput(ref _fundingCurrency, value ?? string.Empty); }
    public BondOpportunityMetricChoice RankBy { get => _rankBy; set => SetInput(ref _rankBy, value ?? RankChoices[0]); }
    public bool LowestFirst { get => _lowestFirst; set => SetInput(ref _lowestFirst, value); }
    public bool KeepUnverified { get => _keepUnverified; set => SetInput(ref _keepUnverified, value); }
    public string ExcludedIssuers { get => _excludedIssuers; set => SetInput(ref _excludedIssuers, value ?? string.Empty); }

    public DateTime? RecheckAsOf { get => _recheckAsOf; set => SetProperty(ref _recheckAsOf, value); }
    public DateTime? RecheckSettlement { get => _recheckSettlement; set => SetProperty(ref _recheckSettlement, value); }
    public string StudyName { get => _studyName; set { if (SetProperty(ref _studyName, value ?? string.Empty)) NotifyCommands(); } }
    public BondStudyChoice? SelectedStudy { get => _selectedStudy; set { if (SetProperty(ref _selectedStudy, value)) NotifyCommands(); } }
    public string AccountId { get => _accountId; set => SetAccount(ref _accountId, value); }
    public string LedgerBookId { get => _bookId; set => SetAccount(ref _bookId, value); }
    public string IssuerLimit { get => _issuerLimit; set => SetAccount(ref _issuerLimit, value); }

    public bool IsBusy { get => _isBusy; private set { if (SetProperty(ref _isBusy, value)) NotifyCommands(); } }
    public bool HasStudy => _study is not null;
    public string ScheduleAction => _monitor is { Enabled: true } ? "Stop rechecking" : "Recheck every weekday";
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public string CoverageText { get => _coverage; private set => SetProperty(ref _coverage, value); }
    public string LimitationsText { get => _limitations; private set => SetProperty(ref _limitations, value); }
    public string ChangesText { get => _changes; private set => SetProperty(ref _changes, value); }
    public string StudyText { get => _studyText; private set => SetProperty(ref _studyText, value); }
    public string ScheduleText { get => _scheduleText; private set => SetProperty(ref _scheduleText, value); }
    public string HoldingsText { get => _holdingsText; private set => SetProperty(ref _holdingsText, value); }

    public void Dispose()
    {
        _operation?.Cancel();
        _operation = null;
    }

    internal bool TryBuildRequest(out BondOpportunityRequest request, out IReadOnlyList<string> problems)
    {
        var issues = new List<string>();
        var criteria = new List<BondOpportunityCriterion>();
        foreach (var input in Criteria)
        {
            var minimum = Bound(input.Minimum, input.MinimumName, input.IsPercent, issues);
            var maximum = Bound(input.Maximum, input.MaximumName, input.IsPercent, issues);
            if (minimum is not null || maximum is not null)
                criteria.Add(new(input.Metric, minimum, maximum));
        }
        BondQuoteCategory[] categories = [.. new[]
        {
            (AcceptEvaluated, BondQuoteCategory.EvaluatedValuation), (AcceptIndicative, BondQuoteCategory.IndicativeQuote),
            (AcceptExecutable, BondQuoteCategory.ExecutableQuote), (AcceptTrades, BondQuoteCategory.ReportedTrade)
        }.Where(row => row.Item1).Select(row => row.Item2)];
        if (categories.Length == 0)
            issues.Add("Accept at least one kind of quote.");
        if (AsOf is null || Settlement is null || MaturityFrom is null || MaturityTo is null)
            issues.Add("Enter the economic, settlement and maturity dates.");
        if (!int.TryParse(MaximumAgeDays.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var age))
            issues.Add("The oldest quote to accept must be a whole number of days.");
        BondOpportunityFunding? funding = null;
        if (Bound(FundingRate, "Your funding rate", true, issues) is { } rate)
        {
            if (FundingCurrency.Trim().Length == 3)
                funding = new(rate, FundingCurrency.Trim().ToUpperInvariant());
            else
                issues.Add("Enter the funding rate's three-letter currency.");
        }
        else if (RankBy.Metric == BondOpportunityMetric.YieldOverFunding || criteria.Any(row => row.Metric == BondOpportunityMetric.YieldOverFunding))
            issues.Add("Yield over funding needs your funding rate.");
        var ratings = Ratings.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (ratings.Length > 0 && Agency.Trim().Length == 0)
            issues.Add("Accepted ratings need a rating agency.");
        problems = issues;
        request = null!;
        if (issues.Count > 0)
            return false;
        request = new(new(DateOnly.FromDateTime(AsOf!.Value), _clock.GetUtcNow(), DateOnly.FromDateTime(MaturityFrom!.Value), DateOnly.FromDateTime(MaturityTo!.Value),
                Optional(Issuer), Optional(Currency), Coupon == AnyCoupon ? null : Coupon, null, Optional(Agency), ratings.Length > 0 ? ratings : null),
            DateOnly.FromDateTime(Settlement!.Value), new(categories, age, Optional(Provider)), criteria, RankBy.Metric,
            LowestFirst ? BondOpportunityOrder.LowestFirst : BondOpportunityOrder.HighestFirst,
            KeepUnverified ? BondOpportunityMissingData.KeepAsUnverified : BondOpportunityMissingData.Exclude, funding,
            ExcludedIssuers.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return true;
    }

    private async Task ScreenAsync()
    {
        CloseStudy();
        ClearResult();
        if (!TryBuildRequest(out var request, out var problems))
        {
            StatusText = string.Join(Environment.NewLine, problems);
            return;
        }
        await RunAsync("Pricing bonds…", "The bonds could not be priced", ct => _client.ScreenAsync(request, ct),
            result => ShowResult(result, isNewScreen: true)).ConfigureAwait(true);
    }

    private async Task SaveAsync()
    {
        if (_result is not { } result)
            return;
        await RunAsync("Saving study…", "The study was not saved",
            ct => _client.SaveStudyAsync(new(StudyName.Trim(), result.Request, result.ContentSha256), ct), study =>
            {
                ShowStudy(study);
                StatusText = $"Saved “{study.Name}”. Its bonds, quotes and figures will not change.";
            }).ConfigureAwait(true);
        if (_study is not null)
            await LoadStudiesAsync(quiet: true).ConfigureAwait(true);
    }

    private Task LoadStudiesAsync() => LoadStudiesAsync(quiet: false);

    private Task LoadStudiesAsync(bool quiet) => RunAsync(quiet ? null : "Loading saved studies…", "Saved studies could not be loaded",
        _client.ListStudiesAsync, list =>
        {
            var selected = _study?.StudyId ?? SelectedStudy?.StudyId;
            Studies.Clear();
            foreach (var study in list.Studies)
                Studies.Add(new(study.StudyId, $"{study.Name} · as of {Date(study.AsOf)} · {study.Shortlisted} of {study.Bonds}"
                    + (study.RunsAwaitingReview > 0 ? $" · {study.RunsAwaitingReview} to review" : study.Monitored ? " · rechecked weekdays" : string.Empty)));
            SelectedStudy = Studies.FirstOrDefault(row => row.StudyId == selected) ?? Studies.FirstOrDefault();
            if (!quiet)
                StatusText = (list.Studies.Count == 0 ? "No study is saved yet." : $"{list.Studies.Count} saved studies.")
                    + (list.UnreadableStudies > 0 ? $" {list.UnreadableStudies} saved studies or schedules failed verification." : string.Empty);
        });

    private async Task OpenStudyAsync()
    {
        if (SelectedStudy is not { } choice)
            return;
        ClearResult();
        CloseStudy();
        await RunAsync("Opening study…", "The study could not be opened", ct => _client.GetStudyAsync(choice.StudyId, ct), ShowStudy).ConfigureAwait(true);
        if (_study?.StudyId != choice.StudyId)
            return;
        // A study that was never scheduled has no schedule to read; that is not a failure.
        await RunAsync(null, "The recheck schedule could not be read", ct => _client.GetMonitorAsync(choice.StudyId, ct), ShowMonitor,
            notFound: () => ShowMonitor(null)).ConfigureAwait(true);
    }

    private async Task RecheckAsync()
    {
        if (_study is not { } study)
            return;
        if (RecheckAsOf is not { } asOf || RecheckSettlement is not { } settlement)
        {
            StatusText = "Enter the recheck date and settlement.";
            return;
        }
        await RunAsync("Rechecking study…", "The study could not be rechecked", ct => _client.RecheckAsync(study.StudyId,
            new(DateOnly.FromDateTime(asOf), _clock.GetUtcNow(), DateOnly.FromDateTime(settlement)), ct), recheck =>
            {
                ShowResult(recheck.Result, isNewScreen: false);
                ChangesText = Changes(recheck.Joined, recheck.Left, recheck.Unresolved);
                StatusText = $"Rechecked as of {Date(recheck.Result.Request.Terms.AsOf)}. The saved study is unchanged.";
            }).ConfigureAwait(true);
    }

    private async Task ToggleScheduleAsync()
    {
        if (_study is not { } study)
            return;
        var enable = _monitor is not { Enabled: true };
        if (await RunAsync(enable ? "Turning on the weekday recheck…" : "Turning off the weekday recheck…", "The schedule was not changed",
                ct => _client.SetMonitorAsync(study.StudyId, enable, ct), monitor =>
                {
                    ShowMonitor(monitor);
                    StatusText = monitor.Enabled ? "The server will recheck this study every weekday and report changes in the operator inbox." : "The weekday recheck is off.";
                }).ConfigureAwait(true))
            await LoadStudiesAsync(quiet: true).ConfigureAwait(true);
    }

    private async Task MarkReviewedAsync()
    {
        if (_study is not { } study || _monitor?.Runs.FirstOrDefault() is not { } newest)
            return;
        if (await RunAsync("Marking reviewed…", "The rechecks were not marked reviewed",
                ct => _client.MarkReviewedAsync(study.StudyId, newest.RanAtUtc, ct), monitor =>
                {
                    ShowMonitor(monitor);
                    StatusText = "Marked reviewed.";
                }).ConfigureAwait(true))
            await LoadStudiesAsync(quiet: true).ConfigureAwait(true);
    }

    private async Task CompareHoldingsAsync()
    {
        if (_result is not { } result)
            return;
        var issues = new List<string>();
        var limit = Bound(IssuerLimit, "The issuer limit", true, issues);
        if (!Guid.TryParse(AccountId.Trim(), out var account) || !Guid.TryParse(LedgerBookId.Trim(), out var book))
            issues.Add("Enter the account ID and its ledger book ID.");
        else if (issues.Count == 0)
        {
            await RunAsync("Reading holdings…", "The account's holdings could not be compared", ct => _client.CompareHoldingsAsync(book, account,
                new(result.Request.Terms.AsOf, result.Request.Terms.KnownAtUtc, [.. result.Rows.Select(row => row.SecurityId)], limit), ct), overlap =>
                {
                    _overlap = overlap;
                    ShowRows();
                    HoldingsText = string.Join(Environment.NewLine, overlap.Notes.Prepend(overlap.HoldingsAsOf is { } date
                        ? $"Accepted holdings from {Date(date)}." : "No accepted holdings were found."));
                    StatusText = "Compared with the account's holdings.";
                }).ConfigureAwait(true);
            return;
        }
        StatusText = string.Join(Environment.NewLine, issues);
    }

    /// <summary>Runs one server call at a time. An edit, a newer call or closing the page discards its answer.</summary>
    private async Task<bool> RunAsync<T>(string? progress, string failure, Func<CancellationToken, Task<ApiResponse<T>>> call,
        Action<T> apply, Action? notFound = null) where T : class
    {
        _operation?.Cancel();
        var operation = _operation = new CancellationTokenSource();
        if (progress is not null)
            StatusText = progress;
        IsBusy = true;
        try
        {
            var response = await call(operation.Token).ConfigureAwait(true);
            if (operation != _operation)
                return false;
            if (response is { Success: true, Data: { } data })
            {
                apply(data);
                return true;
            }
            if (response.StatusCode == 404 && notFound is not null)
                notFound();
            else
                StatusText = response.StatusCode == 403 ? $"{failure}: your role does not allow it."
                    : $"{failure}: {(response.ErrorMessage ?? "the host did not answer").TrimEnd('.')}.";
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (operation == _operation)
            {
                _operation = null;
                IsBusy = false;
            }
        }
        return false;
    }

    private void ShowResult(BondOpportunityResult result, bool isNewScreen)
    {
        _result = result;
        _resultIsNewScreen = isNewScreen;
        _overlap = null;
        HoldingsText = string.Empty;
        ChangesText = string.Empty;
        ShowRows();
        CoverageText = string.Join(Environment.NewLine, result.Coverage.Select(row => $"{row.Bonds} · {Standing(row.Status)}: {row.Cause}")
            .Concat(result.TermsGaps.Count == 0 ? [] : [$"{result.TermsGaps.Count} left out because their reference evidence is missing"]));
        LimitationsText = string.Join(Environment.NewLine, result.Limitations);
        StatusText = $"{result.Rows.Count(row => row.Shortlisted)} of {result.Rows.Count} matching bonds shortlisted, settling {Date(result.Request.SettlementDate)}. Order stays within each currency and cash-flow basis.";
        NotifyCommands();
    }

    private void ShowRows()
    {
        Rows.Clear();
        foreach (var row in _result?.Rows ?? [])
            Rows.Add(new(
                row.Rank.Position is { } position ? $"{position} of {row.Rank.OutOf}\n{row.Rank.Group}" : row.Rank.Reason ?? "Not ordered",
                $"{row.DisplayName}\n{row.IssuerName ?? "Issuer not recorded"}\n{row.SecurityId:D}",
                $"{row.Currency} · {(row.MaturityDate is { } maturity ? Date(maturity) : "no maturity")}\n{row.CouponKind ?? "Coupon unknown"}{(row.IsCallable == true ? ", callable" : string.Empty)}",
                Figure(row, BondOpportunityMetric.YieldToWorst), Figure(row, BondOpportunityMetric.YieldOverFunding),
                Figure(row, BondOpportunityMetric.SpreadToCurve), Figure(row, BondOpportunityMetric.Duration),
                row.Readings.Count == 0 ? "None" : string.Join("\n", row.Readings.Select(reading =>
                    $"{Number(reading.Quote.Input.Value)} · {reading.Quote.Input.SourceName} · {Date(reading.Quote.Input.EconomicDate)}")),
                string.Join("\n", new[] { Standing(row.Status), row.Shortlisted && row.Status != BondOpportunityStatus.Qualifies ? "Shortlisted as unverified" : null, row.StatusReason }
                    .Concat(row.Restrictions).Where(text => !string.IsNullOrEmpty(text))),
                Holdings(_overlap?.Rows.FirstOrDefault(item => item.SecurityId == row.SecurityId))));
    }

    private void ShowStudy(BondOpportunityStudy study)
    {
        _study = study;
        ShowResult(study.Result, isNewScreen: false);
        StudyText = $"{study.Name}, saved {study.SavedAtUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC by {study.SavedBy}";
        RaisePropertyChanged(nameof(HasStudy));
        ShowMonitor(null);
    }

    private void ShowMonitor(BondOpportunityMonitor? monitor)
    {
        _monitor = monitor;
        Runs.Clear();
        foreach (var run in monitor?.Runs ?? [])
            Runs.Add(new(Date(run.AsOf), Date(run.SettlementDate),
                run.Error is not null ? "Could not run" : run.Joined.Count + run.Left.Count + run.Unresolved.Count == 0 ? "No change"
                    : $"{run.Joined.Count} joined, {run.Left.Count} left, {run.Unresolved.Count} not judged",
                !run.NeedsReview ? "—" : monitor!.ReviewedThroughUtc >= run.RanAtUtc ? "Reviewed" : "To review",
                run.Error ?? Changes(run.Joined, run.Left, run.Unresolved, omitEmpty: true)));
        ScheduleText = monitor is null ? "This study is not rechecked on a schedule."
            : (monitor.Enabled ? "Rechecked every weekday by the server." : "The weekday recheck is off.")
                + (monitor.RunsAwaitingReview > 0 ? $" {monitor.RunsAwaitingReview} to review." : string.Empty);
        RaisePropertyChanged(nameof(ScheduleAction));
        NotifyCommands();
    }

    private void CloseStudy()
    {
        _study = null;
        StudyText = string.Empty;
        ShowMonitor(null);
        ScheduleText = string.Empty;
        RaisePropertyChanged(nameof(HasStudy));
    }

    private void ClearResult()
    {
        _result = null;
        _overlap = null;
        Rows.Clear();
        CoverageText = LimitationsText = ChangesText = HoldingsText = string.Empty;
        NotifyCommands();
    }

    /// <summary>An answer belongs to the inputs it came from, so any edit removes it.</summary>
    private void SetInput<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (SetProperty(ref field, value, name))
            InputChanged();
    }

    private void InputChanged()
    {
        _operation?.Cancel();
        _operation = null;
        IsBusy = false;
        CloseStudy();
        ClearResult();
        StatusText = "Inputs changed. Price the bonds again.";
    }

    private void SetAccount(ref string field, string? value, [CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value ?? string.Empty, name) || _overlap is null)
            return;
        _overlap = null;
        HoldingsText = string.Empty;
        ShowRows();
    }

    private void NotifyCommands()
    {
        foreach (var command in new[] { ScreenCommand, SaveCommand, LoadStudiesCommand, OpenStudyCommand, RecheckCommand, ToggleScheduleCommand, MarkReviewedCommand, CompareHoldingsCommand })
            command?.NotifyCanExecuteChanged();
    }

    private static decimal? Bound(string text, string label, bool isPercent, List<string> issues)
    {
        if (text.Trim().Length == 0)
            return null;
        // No thousands separator is accepted, so a decimal comma is refused rather than read as a larger number.
        if (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            return isPercent ? value / 100m : value;
        issues.Add($"{label} must be a plain number such as 5.25.");
        return null;
    }

    private static string Changes(IReadOnlyList<BondOpportunityChange> joined, IReadOnlyList<BondOpportunityChange> left,
        IReadOnlyList<BondOpportunityChange> unresolved, bool omitEmpty = false)
        => string.Join(Environment.NewLine, new[] { ("Now qualify", joined), ("No longer qualify", left), ("Can no longer be judged", unresolved) }
            .Where(group => !omitEmpty || group.Item2.Count > 0)
            .SelectMany(group => group.Item2.Select(change => $"  {change.DisplayName}: {string.Join(" ", change.Reasons)}").Prepend($"{group.Item1} ({group.Item2.Count})")));

    private static string Holdings(BondHoldingsOverlapRow? row)
    {
        if (row is null)
            return string.Empty;
        var lines = new List<string>();
        if (row.ReachesIssuerLimit)
            lines.Add("At issuer limit");
        if (row.Held is { } held)
            lines.Add($"Holds {Number(held.CurrentFace)} {held.Currency} face");
        lines.AddRange(row.SameIssuer.Select(bond => $"Same issuer: {bond.DisplayName}, {Number(bond.CurrentFace)} {bond.Currency}"));
        lines.Add(row.IssuerShare is { } share ? $"Issuer is {(share * 100m).ToString("0.#", CultureInfo.InvariantCulture)}% of {row.Currency} bond face"
            : $"Issuer share not available: {row.IssuerShareReason}");
        return string.Join("\n", lines);
    }

    private static string Figure(BondOpportunityRow row, BondOpportunityMetric metric)
        => row.Readings.Count == 0 ? "Not available" : string.Join("\n", row.Readings.Select(reading =>
            reading.Metrics.FirstOrDefault(value => value.Metric == metric)?.Value is not { } value ? "Not available"
                : metric == BondOpportunityMetric.Duration ? value.ToString("0.00", CultureInfo.InvariantCulture) + " years"
                : (value * 100m).ToString("0.000", CultureInfo.InvariantCulture) + "%"));

    private static string Standing(BondOpportunityStatus status) => status switch
    {
        BondOpportunityStatus.Qualifies => "Qualifies",
        BondOpportunityStatus.DoesNotQualify => "Does not qualify",
        BondOpportunityStatus.DependsOnQuote => "Depends on the quote",
        BondOpportunityStatus.Incomplete => "Not enough data",
        _ => "No usable quote"
    };

    private static string? Optional(string text) => text.Trim().Length == 0 ? null : text.Trim();
    private static string Number(decimal? value) => value?.ToString("#,##0.######", CultureInfo.InvariantCulture) ?? "Not available";
    private static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
