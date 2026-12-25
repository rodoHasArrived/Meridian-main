using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services;

/// <summary>
/// Runs, keeps, compares and deletes one kind of holdings study over the routes the browser uses. Every
/// call names the account it is for; null is the whole book. The host decides who may read or change what.
/// </summary>
public abstract class HoldingsStudyClient<TRequest, TResult>(ApiClientService api) where TRequest : class where TResult : class
{
    /// <summary>Lower case, for example <c>scenario</c>.</summary>
    public abstract string Noun { get; }

    /// <summary>Shown when nothing is kept.</summary>
    public abstract string EmptyText { get; }

    /// <summary>What the kept figure in the list measures.</summary>
    public abstract string ChangeLabel { get; }

    /// <summary>What is stored beside a result.</summary>
    public abstract string KeptWithIt { get; }

    protected ApiClientService Api { get; } = api ?? throw new ArgumentNullException(nameof(api));

    protected abstract string RunRoute { get; }
    protected abstract string RecordsRoute { get; }
    protected abstract string RecordRoute { get; }
    protected abstract string SinceRoute { get; }

    public async Task<HoldingsStudyReply<TResult>> RunAsync(TRequest request, string? account, CancellationToken ct) =>
        Reply(await Api.PostWithResponseAsync<TResult>(Route(RunRoute, account), request, ct).ConfigureAwait(false), $"The {Noun} could not run.");

    /// <summary>Keeps the current result of <paramref name="request"/>. It is sent once: a repeat would keep a second copy.</summary>
    public abstract Task<HoldingsStudyReply<KeptHoldingsStudyView>> KeepAsync(TRequest request, string name, string? note, string? account, CancellationToken ct);

    public abstract Task<HoldingsStudyReply<KeptHoldingsStudyList<TRequest>>> ListAsync(string? account, CancellationToken ct);

    public abstract Task<HoldingsStudyReply<KeptHoldingsStudyView>> OpenAsync(string recordId, string? account, CancellationToken ct);

    public abstract Task<HoldingsStudyReply<KeptHoldingsStudyView>> CompareAsync(string recordId, string? account, CancellationToken ct);

    /// <summary>Deletes one for good. Returns why it did not happen, or empty when it is gone.</summary>
    public async Task<string> DeleteAsync(string recordId, string? account, CancellationToken ct)
    {
        var response = await Api.DeleteWithResponseAsync<object>(Route(RecordRoute, account, recordId), ct).ConfigureAwait(false);
        // One that is not there any more is what was asked for, also when a first reply was lost.
        return response.Success || response.StatusCode == 404 ? "" : Failure(response, $"The {Noun} could not be deleted.");
    }

    protected async Task<HoldingsStudyReply<KeptHoldingsStudyView>> KeepAsync<TRecord>(object body, string? account, Func<TRecord, KeptHoldingsStudyView> show, CancellationToken ct) where TRecord : class
    {
        var response = await Api.PostAtEndpointOnceAsync<TRecord>(Api.Configuration, Route(RecordsRoute, account), body, ct).ConfigureAwait(false);
        return response is { Success: false, StatusCode: 0 or 200 }
            ? new(null, $"No complete answer came back, so the {Noun} may have been kept. Look for it in the list before trying again.")
            : Reply(response, $"The {Noun} could not be kept.", show);
    }

    protected async Task<HoldingsStudyReply<TShown>> ReadAsync<T, TShown>(string route, string? account, string? recordId, string failure, Func<T, TShown> show, CancellationToken ct) where T : class where TShown : class =>
        Reply(await Api.GetWithResponseAsync<T>(Route(route, account, recordId), ct).ConfigureAwait(false), failure, show);

    protected async Task<HoldingsStudyReply<KeptHoldingsStudyView>> CompareAsync<TSince>(string recordId, string? account, Func<TSince, KeptHoldingsStudyView> show, CancellationToken ct) where TSince : class =>
        Reply(await Api.PostWithResponseAsync<TSince>(Route(SinceRoute, account, recordId), null, ct).ConfigureAwait(false), $"The {Noun} could not be compared.", show);

    private static HoldingsStudyReply<T> Reply<T>(ApiResponse<T> response, string failure) where T : class => Reply(response, failure, static value => value);

    private static HoldingsStudyReply<TShown> Reply<T, TShown>(ApiResponse<T> response, string failure, Func<T, TShown> show) where T : class where TShown : class =>
        response is { Success: true, Data: { } data } ? new(show(data), "") : new(null, Failure(response, failure));

    /// <summary>Words a failed request. The host's own reason is kept where it sends one meant for the operator.</summary>
    private static string Failure<T>(ApiResponse<T> response, string failure) where T : class => response.StatusCode switch
    {
        _ when response.IsConnectionError => "The workstation service could not be reached. Check that it is running and try again.",
        401 => "Sign in again to read your holdings.",
        403 => "You do not have permission to read these holdings.",
        400 or 404 or 409 or 422 or 503 when HoldingsLossStudyPresentation.ReadReason(response.ErrorMessage) is { } reason => reason,
        429 => "Too many requests were sent. Wait a minute and try again.",
        _ => $"{failure} Check the workstation service and try again."
    };

    private static string Route(string route, string? account, string? recordId = null)
    {
        if (recordId is not null)
            route = route.Replace("{recordId}", Uri.EscapeDataString(recordId), StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(account) ? route : $"{route}?fundAccountId={Uri.EscapeDataString(account)}";
    }
}

/// <summary>The holdings scenario: what if prices, volatility, rates or time changed.</summary>
public sealed class HoldingsScenarioClient(ApiClientService api) : HoldingsStudyClient<HoldingsScenarioRequest, HoldingsScenarioDto>(api)
{
    public override string Noun => "scenario";
    public override string EmptyText => "None kept for this account yet. Reprice holdings, then keep the result to see later what changed.";
    public override string ChangeLabel => "Change in value";
    public override string KeptWithIt => "The holdings and prices used are kept with it.";
    protected override string RunRoute => UiApiRoutes.PortfolioScenario;
    protected override string RecordsRoute => UiApiRoutes.PortfolioScenarioRecords;
    protected override string RecordRoute => UiApiRoutes.PortfolioScenarioRecordById;
    protected override string SinceRoute => UiApiRoutes.PortfolioScenarioRecordSince;

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> KeepAsync(HoldingsScenarioRequest request, string name, string? note, string? account, CancellationToken ct) =>
        KeepAsync<HoldingsScenarioRecordDto>(new HoldingsScenarioKeepRequest(request, name, note), account, Show, ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyList<HoldingsScenarioRequest>>> ListAsync(string? account, CancellationToken ct) =>
        ReadAsync<HoldingsScenarioRecordListDto, KeptHoldingsStudyList<HoldingsScenarioRequest>>(RecordsRoute, account, null, "Kept scenarios could not be listed.", static list => new(
            [
                .. list.Records.Select(static row => new KeptHoldingsStudyRow<HoldingsScenarioRequest>(
                    row.RecordId, row.Name, KeptHoldingsStudyPresentation.KeptText(row.KeptAt, row.Source), HoldingsScenarioPresentation.Describe(row.Assumptions),
                    KeptHoldingsStudyPresentation.ChangeText(row.Change, row.Currency, row.LeftOut), row.Note ?? "", row.Assumptions))
            ], KeptHoldingsStudyPresentation.ListNote(list.Unreadable, list.NotShown)), ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> OpenAsync(string recordId, string? account, CancellationToken ct) =>
        ReadAsync<HoldingsScenarioRecordDto, KeptHoldingsStudyView>(RecordRoute, account, recordId, "The scenario could not be opened.", Show, ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> CompareAsync(string recordId, string? account, CancellationToken ct) =>
        CompareAsync<HoldingsScenarioSinceDto>(recordId, account, Show, ct);

    private static KeptHoldingsStudyView Show(HoldingsScenarioRecordDto record) => new(record.RecordId, $"{record.Name}, as kept",
        KeptHoldingsStudyPresentation.RecordDetail(record.KeptAt, record.KeptBy, record.Source, record.Note), HoldingsScenarioPresentation.Build(record.Result, kept: true));

    private static KeptHoldingsStudyView Show(HoldingsScenarioSinceDto since)
    {
        List<HoldingsStudyRow> measures =
        [
            new(["Change in value", HoldingsStudyText.Money(since.Then?.Change, since.CurrencyThen), HoldingsStudyText.Money(since.Now?.Change, since.Currency)]),
            .. KeptHoldingsStudyPresentation.Share("As a share of portfolio value", since.Then?.OfPortfolio, since.Now?.OfPortfolio)
        ];
        if (since.LossPercent is { } loss)
            measures.Add(new([$"Fall that loses {HoldingsStudyText.Typed(loss)}%", HoldingsScenarioPresentation.Fall(since.FallThen), HoldingsScenarioPresentation.Fall(since.FallNow)]));
        return new(since.RecordId, $"{since.Name}, against today", "", KeptHoldingsStudyPresentation.Build(
            new(since.Summary, HoldingsScenarioPresentation.Describe(since.Assumptions), since.AsOf, since.Reproduced, since.CurrencyThen, since.Currency,
                since.Difference, since.Rows, since.Checks, since.Methodology, since.KeptModelVersion, since.ModelVersion),
            measures, "Why it changed by"));
    }
}

/// <summary>The period replay: what if a past period happened again.</summary>
public sealed class HoldingsPeriodReplayClient(ApiClientService api) : HoldingsStudyClient<HoldingsPeriodReplayRequest, HoldingsPeriodReplayDto>(api)
{
    public override string Noun => "replay";
    public override string EmptyText => "None kept for this account yet. Replay a period, then keep the result to see later what changed.";
    public override string ChangeLabel => "Change by the end";
    public override string KeptWithIt => "The holdings, prices and the period's stored closes are kept with it.";
    protected override string RunRoute => UiApiRoutes.PortfolioPeriodReplay;
    protected override string RecordsRoute => UiApiRoutes.PortfolioReplayRecords;
    protected override string RecordRoute => UiApiRoutes.PortfolioReplayRecordById;
    protected override string SinceRoute => UiApiRoutes.PortfolioReplayRecordSince;

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> KeepAsync(HoldingsPeriodReplayRequest request, string name, string? note, string? account, CancellationToken ct) =>
        KeepAsync<HoldingsReplayRecordDto>(new HoldingsReplayKeepRequest(request, name, note), account, Show, ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyList<HoldingsPeriodReplayRequest>>> ListAsync(string? account, CancellationToken ct) =>
        ReadAsync<HoldingsReplayRecordListDto, KeptHoldingsStudyList<HoldingsPeriodReplayRequest>>(RecordsRoute, account, null, "Kept replays could not be listed.", static list => new(
            [
                .. list.Records.Select(static row => new KeptHoldingsStudyRow<HoldingsPeriodReplayRequest>(
                    row.RecordId, row.Name, KeptHoldingsStudyPresentation.KeptText(row.KeptAt, row.Source), HoldingsPeriodReplayPresentation.Describe(row.Assumptions, row.From, row.To),
                    KeptHoldingsStudyPresentation.ChangeText(row.EndChange, row.Currency, row.LeftOut), row.Note ?? "", row.Assumptions))
            ], KeptHoldingsStudyPresentation.ListNote(list.Unreadable, list.NotShown)), ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> OpenAsync(string recordId, string? account, CancellationToken ct) =>
        ReadAsync<HoldingsReplayRecordDto, KeptHoldingsStudyView>(RecordRoute, account, recordId, "The replay could not be opened.", Show, ct);

    public override Task<HoldingsStudyReply<KeptHoldingsStudyView>> CompareAsync(string recordId, string? account, CancellationToken ct) =>
        CompareAsync<HoldingsReplaySinceDto>(recordId, account, Show, ct);

    private static KeptHoldingsStudyView Show(HoldingsReplayRecordDto record) => new(record.RecordId, $"{record.Name}, as kept",
        KeptHoldingsStudyPresentation.RecordDetail(record.KeptAt, record.KeptBy, record.Source, record.Note), HoldingsPeriodReplayPresentation.Build(record.Result, kept: true));

    private static KeptHoldingsStudyView Show(HoldingsReplaySinceDto since)
    {
        static string LowestDay(HoldingsReplayMeasureDto? measure) => measure is null ? "Not measured" : measure.WorstDate is { } day ? HoldingsPeriodReplayPresentation.Text(day) : "Never below the start";
        return new(since.RecordId, $"{since.Name}, against today", "", KeptHoldingsStudyPresentation.Build(
            new(since.Summary, HoldingsPeriodReplayPresentation.Describe(since.Assumptions, since.From, since.To), since.AsOf, since.Reproduced, since.CurrencyThen, since.Currency,
                since.Difference, since.Rows, since.Checks, since.Methodology, since.KeptModelVersion, since.ModelVersion),
            [
                new(["Change by the end", HoldingsStudyText.Money(since.Then?.EndChange, since.CurrencyThen), HoldingsStudyText.Money(since.Now?.EndChange, since.Currency)]),
                .. KeptHoldingsStudyPresentation.Share("As a share of portfolio value", since.Then?.EndOfPortfolio, since.Now?.EndOfPortfolio),
                new(["Lowest point against the start", HoldingsStudyText.Money(since.Then?.WorstChange, since.CurrencyThen), HoldingsStudyText.Money(since.Now?.WorstChange, since.Currency)]),
                new(["Day of the lowest point", LowestDay(since.Then), LowestDay(since.Now)])
            ], "Why the change by the end differs by"));
    }
}
