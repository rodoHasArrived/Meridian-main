using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation.PanelWorkspaces;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

public sealed record PanelFact(string Label, string Value);

public sealed record PanelColumn(string Label, bool Numeric = false);

/// <summary>What choosing a row, or an option, publishes.</summary>
public sealed record PanelSelection(string Dimension, PanelContextValue Value);

/// <param name="Selection">Null when the row names no record that other panels can follow.</param>
public sealed record PanelRow(IReadOnlyList<string> Cells, PanelSelection? Selection = null);

public sealed record PanelTable(string Label, IReadOnlyList<PanelColumn> Columns, IReadOnlyList<PanelRow> Rows, string Empty);

public sealed record PanelSeries(string Label, IReadOnlyList<(DateOnly Date, double Value)> Points);

/// <param name="Basis">Which moment and scope the content describes, printed on the panel.</param>
/// <param name="Notes">Limits on completeness the reader needs to know.</param>
/// <param name="Evidence">Where the content came from.</param>
public sealed record PanelContent(
    string Basis,
    IReadOnlyList<PanelFact> Facts,
    PanelTable? Table,
    PanelSeries? Series,
    IReadOnlyList<string> Notes,
    IReadOnlyList<PanelFact> Evidence);

public enum PanelLoadFailure
{
    None,
    NotAuthorized,
    Offline,
    Failed,

    /// <summary>The record the context names no longer exists for this user.</summary>
    StaleIdentity
}

/// <param name="StaleKey">Set with <see cref="PanelLoadFailure.StaleIdentity"/>.</param>
public sealed record PanelLoadResult(PanelContent? Content, PanelLoadFailure Failure = PanelLoadFailure.None, string? Message = null, string? StaleKey = null);

/// <summary>
/// Loads what each panel shows on the desktop, over the same endpoints the browser reads.
/// </summary>
/// <remarks>
/// A loader takes only the context in force for its panel. No value is guessed, defaulted to another
/// record, or swapped for a current one when an as-of date is set.
/// </remarks>
public sealed partial class PanelContentLoader
{
    private const string None = "Unavailable";
    private const string HouseholdRoute = "/api/portfolio/household";
    private const string RiskRulesRoute = "/api/risk/rules";
    private const int RecentRuns = 200;
    /// <summary>The most the host returns. It keeps the oldest bars, so a range is never asked for that could exceed it.</summary>
    private const int MaxDailyBars = 5_000;
    private const int MaxSecurityChanges = 500;
    private const int SearchLimit = 25;

    private readonly Func<string, CancellationToken, Task<ApiResponse<JsonNode>>> _get;
    private readonly Dictionary<string, Func<Request, Task<PanelContent>>> _loaders;

    public PanelContentLoader(ApiClientService apiClient)
        : this((route, ct) => apiClient.GetWithResponseAsync<JsonNode>(route, ct))
        => ArgumentNullException.ThrowIfNull(apiClient);

    internal PanelContentLoader(Func<string, CancellationToken, Task<ApiResponse<JsonNode>>> get)
    {
        _get = get;
        _loaders = new(StringComparer.Ordinal)
        {
            ["instrument-finder"] = LoadInstrumentsAsync,
            ["price-history"] = LoadPricesAsync,
            ["contract-terms"] = request => LoadTermsAsync(request, issuerOnly: false),
            ["issuer-profile"] = request => LoadTermsAsync(request, issuerOnly: true),
            ["financial-events"] = LoadEventsAsync,
            ["source-evidence"] = LoadEvidenceAsync,
            ["strategy-runs"] = LoadRunsAsync,
            ["run-performance"] = LoadRunPerformanceAsync,
            ["research-datasets"] = LoadDatasetsAsync,
            ["dataset-evidence"] = LoadDatasetEvidenceAsync,
            ["account-positions"] = LoadPositionsAsync,
            ["account-balances"] = LoadBalancesAsync,
            ["nav-trend"] = LoadNavTrendAsync,
            ["risk-controls"] = LoadRiskAsync,
            ["reconciliation-breaks"] = LoadBreaksAsync,
            ["obligations"] = LoadObligationsAsync
        };
    }

    public IReadOnlyCollection<string> PanelTypes => _loaders.Keys;

    /// <summary>Panels that find records, and so need text from the user.</summary>
    public static bool Searches(string panelType) => panelType == "instrument-finder";

    public async Task<PanelLoadResult> LoadAsync(
        string panelType, IReadOnlyDictionary<string, PanelContextValue> values, string? query, DateOnly today, CancellationToken ct = default)
    {
        if (!_loaders.TryGetValue(panelType, out var loader))
            return new(null, PanelLoadFailure.Failed, "This panel is not available on the desktop.");
        try
        {
            return new(await loader(new(values, query?.Trim() ?? string.Empty, today, ct)).ConfigureAwait(false));
        }
        catch (PanelReadException ex)
        {
            return new(null, ex.Failure, ex.Message, ex.StaleKey);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            // A response this build does not recognise is reported, never shown in part.
            return new(null, PanelLoadFailure.Failed, "The host's answer could not be read.");
        }
    }

    /// <summary>Records a user may choose as context: only what the host lets this user read.</summary>
    public async Task<(IReadOnlyList<PanelContextOption> Options, string? Problem)> LoadOptionsAsync(string dimension, string? query, CancellationToken ct = default)
    {
        try
        {
            return (await ReadOptionsAsync(dimension, query?.Trim() ?? string.Empty, ct).ConfigureAwait(false), null);
        }
        catch (PanelReadException ex)
        {
            return ([], ex.Message);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        {
            return ([], "The host's answer could not be read.");
        }
    }

    private async Task<IReadOnlyList<PanelContextOption>> ReadOptionsAsync(string dimension, string query, CancellationToken ct)
    {
        switch (dimension)
        {
            case PanelContextDimensions.Instrument:
                return query.Length < 2 ? [] : [.. (await SearchAsync(query, ct).ConfigureAwait(false)).Select(static entry =>
                    new PanelContextOption(entry.Identifier is null ? entry.Value.Label! : $"{entry.Value.Label} ({entry.Identifier})", entry.Value))];
            case PanelContextDimensions.Account:
                var scope = await GetAsync(UiApiRoutes.WorkstationScopeOptions, ct).ConfigureAwait(false);
                return
                [
                    .. Items(scope, "accounts").Where(static account => Text(account, "accountId") is not null).Select(static account =>
                    {
                        var id = Text(account, "accountId")!.ToLowerInvariant();
                        var label = Text(account, "displayName") ?? id;
                        return new PanelContextOption(label, new() { Id = id, Label = label });
                    }).DistinctBy(static option => option.Value.Id)
                ];
            case PanelContextDimensions.Portfolio:
                var books = await GetAsync(UiApiRoutes.LedgerBooks, ct).ConfigureAwait(false);
                return
                [
                    .. Items(books).Where(static book => Text(book, "fundProfileId") is not null).DistinctBy(static book => Text(book, "fundProfileId")).Select(static book =>
                    {
                        var id = Text(book, "fundProfileId")!;
                        return new PanelContextOption($"{id} ({Text(book, "displayName")})", new() { Id = id, Label = id });
                    })
                ];
            case PanelContextDimensions.Strategy:
                var runs = await GetAsync(Query(UiApiRoutes.RunHistory, ("limit", "100")), ct).ConfigureAwait(false);
                return [.. Items(runs).Select(RunSelection).Select(static value => new PanelContextOption(value.Label!, value))];
            case PanelContextDimensions.Dataset:
                var sets = await GetAsync(UiApiRoutes.StorageWorkingSets, ct).ConfigureAwait(false);
                return [.. Items(sets, "workingSets").Select(DatasetSelection).Select(static value => new PanelContextOption(value.Label!, value))];
            default:
                return [];
        }
    }

    // --- Research ------------------------------------------------------------------------------

    private async Task<PanelContent> LoadInstrumentsAsync(Request request)
    {
        if (request.Query.Length < 2)
            return Content("Current records", notes: ["Type at least two characters of a name, ticker, CUSIP or ISIN."]);
        var results = await SearchAsync(request.Query, request.Ct).ConfigureAwait(false);
        return Content(
            "Current records",
            table: new("Matching instruments", [new("Name"), new("Identifier"), new("Asset class"), new("Currency")],
                [.. results.Select(static entry => new PanelRow(
                    [entry.Value.Label!, entry.Identifier ?? None, entry.AssetClass, entry.Currency], new(PanelContextDimensions.Instrument, entry.Value)))],
                $"No active instrument matches \"{request.Query}\"."),
            notes: results.Count == SearchLimit ? [$"Only the first {SearchLimit} matches are listed. Add more of the name to narrow them."] : [],
            evidence: [new("Source", "Security Master")]);
    }

    /// <summary>
    /// The ticker in use on a day. A ticker can pass to another instrument, so one recorded for other
    /// dates is used only when it is the only ticker this instrument has had.
    /// </summary>
    private static (string Value, DateOnly? Since)? TickerOn(JsonNode? definition, DateOnly day)
    {
        var tickers = Items(definition, "identifiers")
            .Where(static entry => string.Equals(Text(entry, "kind"), "ticker", StringComparison.OrdinalIgnoreCase)).ToList();
        var found = tickers
            .Where(entry => (Text(entry, "validFrom") is not { } start || DateOf(start) <= day) && (Text(entry, "validTo") is not { } end || DateOf(end) > day))
            .OrderByDescending(static entry => Flag(entry, "isPrimary")).FirstOrDefault()
            ?? (tickers.Select(static entry => Text(entry, "value")).Distinct().Count() == 1 ? tickers[0] : null);
        return found is not null && Text(found, "value") is { } value
            ? (value, Text(found, "validFrom") is { } from ? DateOf(from) : null)
            : null;
    }

    private async Task<PanelContent> LoadPricesAsync(Request request)
    {
        // The ticker is read from the record each time. A saved label can be out of date.
        var definition = await GetForAsync(PanelContextDimensions.Instrument, request, UiApiRoutes.WorkstationSecurityMasterEconomicDefinition).ConfigureAwait(false);
        var last = request.AsOf ?? request.Today;
        var to = request.Range?.To < last ? request.Range.To!.Value : last;
        var asked = request.Range?.From ?? to.AddDays(-365);
        var earliest = to.AddDays(1 - MaxDailyBars);
        var from = asked < earliest ? earliest : asked;
        if (TickerOn(definition, to) is not { } listing)
            return Content("No price series", notes: [$"This instrument has no single ticker recorded for {Iso(to)}, so stored prices cannot be looked up."]);
        var (ticker, since) = listing;
        var response = await GetAsync(Query(
            $"{UiApiRoutes.HistoricalData}/{Uri.EscapeDataString(ticker)}/bars",
            ("intervalMinutes", "1440"), ("from", Iso(from)), ("to", Iso(to)), ("maxBars", MaxDailyBars.ToString(CultureInfo.InvariantCulture))), request.Ct).ConfigureAwait(false);
        // Figures outside the stated range are never shown, whatever the host returns.
        var bars = Items(response, "bars").Where(bar => Day(Text(bar, "start")) is var day
            && string.CompareOrdinal(day, Iso(from)) >= 0 && string.CompareOrdinal(day, Iso(to)) <= 0).ToList();
        var notes = new List<string>();
        if (bars.Count == 0)
            notes.Add(Text(response, "message") ?? $"No stored prices for {ticker} in this range.");
        if (Flag(response, "isPartial"))
            notes.Add("Some stored files could not be read, so bars may be missing.");
        if (from > asked)
            notes.Add($"Prices before {Iso(from)} are left out. Choose a range that ends earlier to see them.");
        if (since > from)
            notes.Add($"{ticker} is recorded for this instrument from {Iso(since.Value)}. Earlier prices are whatever was stored under that ticker.");
        return Content(
            $"{ticker}, {Iso(from)} to {Iso(to)}",
            facts: bars.Count == 0 ? [] :
            [
                new("Last close", Price(Number(bars[^1], "close"))),
                new("Last bar", Day(Text(bars[^1], "start"))),
                new("High", Price(bars.Max(static bar => Number(bar, "high")))),
                new("Low", Price(bars.Min(static bar => Number(bar, "low"))))
            ],
            series: Series($"{ticker} daily close", bars, "start", "close"),
            notes: notes,
            evidence:
            [
                new("Bars", Text(response, "totalBars") ?? None),
                new("Stored files read", $"{Text(response, "filesProcessed")} of {Text(response, "totalFiles")}"),
                new("Sources", Join(response, "sources"))
            ]);
    }

    private async Task<PanelContent> LoadTermsAsync(Request request, bool issuerOnly)
    {
        var instrument = request.Values[PanelContextDimensions.Instrument];
        JsonNode definition;
        string basis;
        IReadOnlyList<PanelFact> evidence;
        if (request.AsOf is not { } asOf)
        {
            definition = await GetForAsync(PanelContextDimensions.Instrument, request, UiApiRoutes.WorkstationSecurityMasterEconomicDefinition).ConfigureAwait(false);
            basis = "Current terms";
            evidence = [new("Record version", Text(definition, "version") ?? None), new("Effective from", Day(Text(definition, "effectiveFrom")))];
        }
        else
        {
            var instant = EndOfDay(asOf);
            var response = await _get(Query(ForSecurity(UiApiRoutes.SecurityMasterTermsAsOf, instrument.Id!), ("validAt", instant), ("knownAt", instant)), request.Ct).ConfigureAwait(false);
            // Missing at that date is an answer about the date, not proof that the record is gone.
            if (response.StatusCode == 404)
                return Content($"End of {Iso(asOf)} (UTC)", notes: [$"No {(issuerOnly ? "issuer details" : "terms")} had been recorded for this instrument by then."]);
            if (response.StatusCode == 501)
                throw new PanelReadException(PanelLoadFailure.Failed, "This host keeps no term history, so an as-of date cannot be applied. Clear it to see current terms.");
            var terms = Unwrap(response);
            definition = terms["definition"] ?? throw new FormatException("The terms response has no definition.");
            basis = $"In force and known at the end of {Iso(asOf)} (UTC)";
            evidence =
            [
                new("Recorded", $"{Utc(Text(terms, "recordedAt"))} UTC"), new("Valid from", Day(Text(terms, "assertedValidFrom"))),
                new("Change number", Text(terms, "streamVersion") ?? None)
            ];
        }

        if (!issuerOnly)
        {
            return Content(basis, facts:
            [
                new("Name", Text(definition, "displayName") ?? None),
                new("Type", Text(definition, "typeName") ?? Text(definition, "assetClass") ?? None),
                new("Currency", Text(definition, "currency") ?? None),
                new("Status", Text(definition, "status") ?? None),
                .. Items(definition, "identifiers").Where(static entry => Text(entry, "validTo") is null).Take(6).Select(static entry => new PanelFact(Text(entry, "kind") ?? None, Text(entry, "value") ?? None)),
                .. FlattenTerms(definition["economicTerms"])
            ], evidence: evidence);
        }

        var issuer = new[] { definition["commonTerms"], definition["economicTerms"] }
            .SelectMany(static source => new[] { Text(source, "issuerName"), Text(source, "institutionName"), Text(source, "borrower") })
            .FirstOrDefault(static name => name is not null);
        return Content(basis, facts:
        [
            new("Issuer", issuer ?? None),
            new("Issuer type", Text(definition, "issuerType") ?? None),
            new("Country of risk", Text(definition, "riskCountry") ?? None),
            .. FlattenTerms(definition["classification"]),
            .. FlattenTerms(definition["commonTerms"]).Where(static fact => fact.Label != "Issuer name")
        ], notes: issuer is null ? ["The record does not name an issuer."] : [], evidence: evidence);
    }

    private async Task<PanelContent> LoadEventsAsync(Request request)
    {
        var events = Items(await GetForAsync(PanelContextDimensions.Instrument, request, UiApiRoutes.SecurityMasterCorporateActions).ConfigureAwait(false)).ToList();
        var shown = events.Where(entry => request.InRange(Text(entry, "exDate"))).OrderByDescending(static entry => Text(entry, "exDate"), StringComparer.Ordinal);
        return Content(
            request.Range is { } range ? $"Ex-dates {PanelContextResolver.FormatValue(range)}, as recorded now" : "All recorded events, as recorded now",
            table: new("Financial events", [new("Event"), new("Ex-date"), new("Pay date"), new("Detail"), new("State")],
                [.. shown.Select(static entry => new PanelRow(
                    [Humanize(Text(entry, "eventType")), Day(Text(entry, "exDate")), Day(Text(entry, "payDate")), DescribeEvent(entry), Humanize(Text(entry, "lifecycleState"))]))],
                request.Range is null ? "No events are recorded for this instrument." : "No events with an ex-date in this range."),
            evidence: [new("Source", "Security Master corporate actions"), new("Recorded events", Count(events.Count))]);
    }

    private async Task<PanelContent> LoadEvidenceAsync(Request request)
    {
        var id = request.Values[PanelContextDimensions.Instrument].Id!;
        var changes = Items(await GetForAsync(PanelContextDimensions.Instrument, request, Query(UiApiRoutes.WorkstationSecurityMasterHistory, ("take", Count(MaxSecurityChanges)))).ConfigureAwait(false)).ToList();
        var cutoff = request.AsOf is { } asOf ? DateTimeOffset.Parse(EndOfDay(asOf), CultureInfo.InvariantCulture) : (DateTimeOffset?)null;
        var known = changes.Where(change => cutoff is null || Instant(Text(change, "eventTimestamp")) <= cutoff).Reverse();

        // Field sources describe the record now, so they are not read for an earlier date.
        IReadOnlyList<JsonNode> sources = [];
        var notes = new List<string>();
        if (cutoff is null)
        {
            var response = await _get(ForSecurity(UiApiRoutes.SecurityMasterFieldProvenance, id), request.Ct).ConfigureAwait(false);
            if (response.Success)
                sources = [.. Items(response.Data)];
            else
                notes.Add("Field sources could not be read.");
        }

        if (sources.Count > 12)
            notes.Add($"12 of {sources.Count} field sources are listed. Open the instrument record for the rest.");
        if (changes.Count >= MaxSecurityChanges)
            notes.Add($"Only the first {MaxSecurityChanges} changes are available here, so later ones may be missing.");
        return Content(
            request.AsOf is { } day ? $"Changes recorded by the end of {Iso(day)} (UTC)" : "Every recorded change",
            facts: [.. sources.Take(12).Select(static source => new PanelFact(
                Humanize(Text(source, "fieldPath")?.Split('.')[^1]), $"{Text(source, "sourceSystem")}, recorded {Day(Text(source, "recordedAt"))}"))],
            table: new("Recorded changes", [new("Change"), new("Recorded (UTC)"), new("By"), new("Version", true)],
                [.. known.Select(static change => new PanelRow(
                    [Humanize(Text(change, "eventType")), Utc(Text(change, "eventTimestamp")), Text(change, "actor") ?? None, Text(change, "streamVersion") ?? None]))],
                "Nothing had been recorded for this instrument by then."),
            notes: notes,
            evidence: [new("Source", "Security Master change history")]);
    }

    // --- Strategy --------------------------------------------------------------------------------

    private async Task<PanelContent> LoadRunsAsync(Request request)
    {
        var runs = Items(await GetAsync(Query(UiApiRoutes.RunHistory, ("limit", Count(RecentRuns))), request.Ct).ConfigureAwait(false)).ToList();
        var account = request.Values.GetValueOrDefault(PanelContextDimensions.Account);
        return Content(
            account is null ? "Runs in every account you may read" : $"Runs booked to {account.Label}",
            table: new("Strategy runs", [new("Strategy"), new("Mode"), new("Status"), new("Started (UTC)"), new("Total return", true)],
                [.. runs.Where(run => account is null || string.Equals(Text(run, "fundAccountId"), account.Id, StringComparison.OrdinalIgnoreCase)).Select(static run => new PanelRow(
                    [Text(run, "strategyName") ?? None, Humanize(Text(run, "mode")), Humanize(Text(run, "status")), Utc(Text(run, "startedAt")), Percent(OptionalNumber(run, "totalReturn"))],
                    new(PanelContextDimensions.Strategy, RunSelection(run))))],
                account is null ? "No retained runs." : "No retained runs for this account."),
            notes: runs.Count >= RecentRuns ? [$"Only the {RecentRuns} most recent runs were checked."] : [],
            evidence: [new("Source", "Retained run history")]);
    }

    private async Task<PanelContent> LoadRunPerformanceAsync(Request request)
    {
        var strategy = request.Values[PanelContextDimensions.Strategy];
        if (strategy.RunId is null)
            return Content(strategy.Label!, notes: ["Choose one run of this strategy to see its performance."]);
        var curve = await GetForAsync(PanelContextDimensions.Strategy, request, UiApiRoutes.RunsEquityCurve.Replace("{runId}", Uri.EscapeDataString(strategy.RunId), StringComparison.Ordinal)).ConfigureAwait(false);
        var points = Items(curve, "points").ToList();
        var shown = points.Where(point => request.InRange(Text(point, "date"))).ToList();
        var notes = new List<string>();
        if (shown.Count < 2)
            notes.Add("There are not enough points in this range to draw a curve.");
        if (Text(curve, "sharpeMethodology") is { } methodology)
            notes.Add(methodology);
        return Content(
            request.Range is { } range ? $"Curve {PanelContextResolver.FormatValue(range)}; statistics cover the whole run" : "Whole run",
            facts:
            [
                new("Final equity", Plain(OptionalNumber(curve, "finalEquity"))), new("Initial equity", Plain(OptionalNumber(curve, "initialEquity"))),
                new("Largest drawdown", Percent(OptionalNumber(curve, "maxDrawdownPercent"))), new("Sharpe ratio", Plain(OptionalNumber(curve, "sharpeRatio"))),
                new("Sortino ratio", Plain(OptionalNumber(curve, "sortinoRatio")))
            ],
            series: Series("Run equity", shown, "date", "totalEquity"),
            notes: notes,
            evidence: [new("Run", strategy.RunId), new("Points", Count(points.Count))]);
    }

    private async Task<PanelContent> LoadDatasetsAsync(Request request)
    {
        var listing = await GetAsync(UiApiRoutes.StorageWorkingSets, request.Ct).ConfigureAwait(false);
        return Content(
            "Sealed working sets on this host",
            table: new("Research datasets", [new("Name"), new("Range"), new("Symbols", true), new("Weekdays covered", true), new("State")],
                [.. Items(listing, "workingSets").Select(static set => new PanelRow(
                    [Text(set, "name") ?? None, $"{Text(set, "from")} to {Text(set, "to")}", Count(Items(set, "symbols").Count()), $"{Text(set, "coveredWeekdays")} of {Text(set, "expectedWeekdays")}", Flag(set, "isActive") ? "Active" : "Retired"],
                    new(PanelContextDimensions.Dataset, DatasetSelection(set))))],
                "No datasets have been sealed on this host."),
            notes: Flag(listing, "complete") ? [] : ["Some working-set files could not be read, so this list is incomplete."],
            evidence: [new("Source", "Research working sets")]);
    }

    private async Task<PanelContent> LoadDatasetEvidenceAsync(Request request)
    {
        var dataset = request.Values[PanelContextDimensions.Dataset];
        var listing = await GetAsync(UiApiRoutes.StorageWorkingSets, request.Ct).ConfigureAwait(false);
        if (Items(listing, "workingSets").FirstOrDefault(entry => Text(entry, "workingSetId") == dataset.Id) is not { } set)
        {
            throw Flag(listing, "complete")
                ? Stale(PanelContextDimensions.Dataset, dataset)
                : new PanelReadException(PanelLoadFailure.Failed, "Some working-set files could not be read, so this dataset cannot be confirmed.");
        }

        var notes = new List<string>();
        if (dataset.Identity is not null && dataset.Identity != Text(set, "datasetIdentity"))
            notes.Add("The contents changed since this workspace was saved.");
        if (OptionalNumber(set, "coveredWeekdays") < OptionalNumber(set, "expectedWeekdays"))
            notes.Add("Some weekdays in the range have no stored data.");
        var retired = Text(set, "retireReason") is { } reason ? $"Retired: {reason}" : "Retired";
        return Content(
            $"Sealed {Utc(Text(set, "sealedAtUtc"))} UTC",
            facts:
            [
                new("Name", Text(set, "name") ?? None), new("Purpose", Text(set, "purpose") ?? None), new("Range", $"{Text(set, "from")} to {Text(set, "to")}"),
                new("Symbols", Join(set, "symbols")), new("Event types", Join(set, "eventTypes")),
                new("Weekdays covered", $"{Text(set, "coveredWeekdays")} of {Text(set, "expectedWeekdays")}"), new("State", Flag(set, "isActive") ? "Active" : retired)
            ],
            notes: notes,
            evidence:
            [
                new("Dataset identity", Text(set, "datasetIdentity") ?? None), new("Stored files", Text(set, "partitionCount") ?? None),
                new("Sources", Join(set, "sources")), new("Sealed by", Text(set, "sealedBy") ?? None)
            ]);
    }

    // --- Portfolio, trading and accounting ----------------------------------------------------------

    private async Task<PanelContent> LoadPositionsAsync(Request request)
    {
        var account = request.Values[PanelContextDimensions.Account];
        var portfolio = await GetAsync(Query(HouseholdRoute, ("fundAccountId", account.Id)), request.Ct).ConfigureAwait(false);
        var positions = Items(portfolio, "positions").Where(position => string.Equals(Text(position, "fundAccountId"), account.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var links = Items(portfolio, "accounts").Where(entry => string.Equals(Text(entry, "fundAccountId"), account.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var notes = links.Where(static entry => Text(entry, "health") != "Healthy")
            .Select(static entry => $"The {Humanize(Text(entry, "providerId"))} sync is {Humanize(Text(entry, "health")).ToLowerInvariant()}. These positions may be out of date.").ToList();
        if (links.Count > 0)
            notes.AddRange(Items(portfolio, "warnings").Select(static warning => warning.ToString()));
        notes.AddRange(links.SelectMany(static entry => Items(entry, "warnings")).Select(static warning => warning.ToString()));
        if (positions.Any(static position => position["security"] is null))
            notes.Add("Positions without a Security Master match cannot be opened in linked panels.");
        return Content(
            // The response's own time is when it was read, not when the broker was. The oldest sync is the honest date.
            links.Count > 0 ? $"Broker sync of {Utc(links.Select(static entry => Text(entry, "syncedAt")).MinBy(Instant))} UTC" : "No broker sync",
            table: new($"Positions in {account.Label}", [new("Symbol"), new("Quantity", true), new("Price", true), new("Market value", true), new("Unrealized P&L", true)],
                [.. positions.Select(static position => new PanelRow(
                    [
                        Text(position, "symbol") ?? None, Plain(OptionalNumber(position, "quantity"), 8), Money(position, "marketPrice", "currency"),
                        Money(position, "marketValue", "currency"), Money(position, "unrealizedPnl", "currency")
                    ],
                    // Only a position matched to a Security Master record can be linked. A ticker is not an identity.
                    position["security"] is { } security && Text(security, "securityId") is { } id
                        ? new(PanelContextDimensions.Instrument, new() { Id = id.ToLowerInvariant(), Label = Text(security, "displayName") ?? id, Symbol = Text(position, "symbol") })
                        : null))],
                links.Count > 0 ? "The account holds no positions." : "No broker sync is available for this account."),
            notes: notes,
            evidence: [.. links.Select(static entry => new PanelFact($"{Humanize(Text(entry, "providerId"))} synced", $"{Utc(Text(entry, "syncedAt"))} UTC"))]);
    }

    private async Task<PanelContent> LoadBalancesAsync(Request request)
    {
        var account = request.Values[PanelContextDimensions.Account];
        var history = await GetForAsync(PanelContextDimensions.Account, request, UiApiRoutes.WorkstationAccountBalanceHistory.Replace("{accountId}", Uri.EscapeDataString(account.Id!), StringComparison.Ordinal)).ConfigureAwait(false);
        var points = Items(history, "points").ToList();
        if (!string.Equals(Text(history, "accountId"), account.Id, StringComparison.OrdinalIgnoreCase)
            || points.Any(point => !string.Equals(Text(point, "accountId"), account.Id, StringComparison.OrdinalIgnoreCase)))
            throw new FormatException("The balances do not belong to the chosen account.");

        // With an as-of date, both the balance date and the moment it was recorded must have passed.
        var shown = points.Where(point => request.InRange(Text(point, "asOfDate"))
            && (request.AsOf is not { } asOf || (DateOf(Text(point, "asOfDate")) <= asOf
                && Instant(Text(point, "recordedAtUtc")) <= DateTimeOffset.Parse(EndOfDay(asOf), CultureInfo.InvariantCulture))));
        return Content(
            request.AsOf is { } day ? $"Balances recorded by the end of {Iso(day)} (UTC)" : "Recorded balances",
            table: new($"Balances for {account.Label}", [new("Balance date"), new("Cash", true), new("Securities", true), new("Source"), new("Recorded (UTC)")],
                [.. shown.OrderByDescending(static point => Text(point, "asOfDate"), StringComparer.Ordinal).ThenByDescending(static point => Instant(Text(point, "recordedAtUtc"))).Select(static point => new PanelRow(
                    [Day(Text(point, "asOfDate")), Money(point, "cashBalance", "currency"), Money(point, "securitiesMarketValue", "currency"), Text(point, "source") ?? None, Utc(Text(point, "recordedAtUtc"))]))],
                "No balances were recorded in this scope."),
            notes: Flag(history, "isTruncated") ? ["Older balances exist but are not included."] : [],
            evidence: [new("Source", "Retained account balances"), new("Read", $"{Utc(Text(history, "asOfUtc"))} UTC")]);
    }

    private async Task<PanelContent> LoadNavTrendAsync(Request request)
    {
        var portfolio = request.Values[PanelContextDimensions.Portfolio];
        var trend = await GetAsync(Query(UiApiRoutes.FundStructureNavTrend, ("fundProfileId", portfolio.Id), ("months", "12"),
            ("asOf", request.AsOf is { } asOf ? EndOfDay(asOf) : null)), request.Ct).ConfigureAwait(false);
        var currency = Text(trend, "currency");
        var points = Items(trend, "points").ToList();
        return Content(
            request.AsOf is { } day ? $"Month-ends up to {Iso(day)}, as posted now" : "Month-ends up to now",
            facts: points.Count == 0 ? [] : [new($"NAV on {Day(Text(points[^1], "asOf"))}", Amount(Number(points[^1], "totalNav"), currency))],
            table: new($"NAV for {portfolio.Label}", [new("As of"), new("NAV", true)],
                [.. points.AsEnumerable().Reverse().Select(point => new PanelRow([Day(Text(point, "asOf")), Amount(Number(point, "totalNav"), currency)]))],
                "The ledger has no NAV for this fund in the period."),
            series: Series($"NAV, {currency}", points, "asOf", "totalNav"),
            notes: [.. Items(trend, "notes").Select(static note => note.ToString())],
            evidence: [new("Source", "Posted ledger"), new("Generated", $"{Utc(Text(trend, "generatedAt"))} UTC")]);
    }

    private async Task<PanelContent> LoadRiskAsync(Request request)
    {
        var rules = Items(await GetAsync(RiskRulesRoute, request.Ct).ConfigureAwait(false)).OrderByDescending(static rule => Flag(rule, "isBreached")).ToList();
        return Content(
            "Every rule on this installation, now",
            table: new("Risk controls", [new("Rule"), new("State"), new("Current"), new("Limit"), new("Used", true)],
                [.. rules.Select(static rule => new PanelRow(
                    [
                        Humanize(Text(rule, "ruleName")), Flag(rule, "isBreached") ? "Breached" : Text(rule, "state") ?? None, Text(rule, "currentValue") ?? None,
                        Text(rule, "threshold") ?? None, OptionalNumber(rule, "utilizationPercent") is { } used ? $"{Plain(used)}%" : None
                    ]))],
                "No risk rules are reporting."),
            notes: [.. rules.Where(static rule => Flag(rule, "isBreached")).Select(static rule => $"{Humanize(Text(rule, "ruleName"))}: {Text(rule, "summary")}")],
            evidence: [new("Source", "Risk rule runtime"), new("Observed", rules.Count > 0 ? $"{Utc(Text(rules[0], "asOf"))} UTC" : None)]);
    }

    private async Task<PanelContent> LoadBreaksAsync(Request request)
    {
        var account = request.Values.GetValueOrDefault(PanelContextDimensions.Account);
        var breaks = Items(await GetAsync(Query(UiApiRoutes.ReconciliationBreakQueue, ("fundAccountId", account?.Id)), request.Ct).ConfigureAwait(false)).ToList();
        var open = breaks.Where(static entry => Text(entry, "status") is "Open" or "InReview").ToList();
        return Content(
            account is null ? "Unresolved breaks in every account you may read" : $"Unresolved breaks for {account.Label}",
            table: new("Reconciliation breaks", [new("Reason"), new("Category"), new("Variance", true), new("Status"), new("Detected (UTC)")],
                [.. open.Select(static entry => new PanelRow(
                    [
                        Text(entry, "reason") ?? None, Humanize(Text(entry, "category")), Text(entry, "varianceExact") ?? Plain(OptionalNumber(entry, "variance")),
                        Humanize(Text(entry, "status")), Utc(Text(entry, "detectedAt"))
                    ],
                    Text(entry, "instrumentId") is { Length: >= 8 } id ? new(PanelContextDimensions.Instrument, new() { Id = id.ToLowerInvariant(), Label = $"Instrument {id[..8]}" }) : null))],
                "No unresolved breaks."),
            notes: open.Any(static entry => Text(entry, "instrumentId") is null) ? ["Breaks without an instrument identity cannot be opened in linked panels."] : [],
            evidence: [new("Source", "Reconciliation break queue"), new("All statuses", Count(breaks.Count))]);
    }

    private async Task<PanelContent> LoadObligationsAsync(Request request)
    {
        var agenda = await GetAsync(Query(UiApiRoutes.WorkstationObligationAgenda, ("asOf", request.AsOf is { } asOf ? Iso(asOf) : null)), request.Ct).ConfigureAwait(false);
        var unread = Items(agenda, "sources").Count(static source => Text(source, "status") != "Included");
        return Content(
            $"As of {Text(agenda, "asOf")}, next {Text(agenda, "horizonDays")} days",
            table: new("Obligations", [new("Due"), new("Subject"), new("Kind"), new("Outstanding", true), new("Attention")],
                [.. Items(agenda, "items").Select(static item => new PanelRow(
                    [Text(item, "dueDate") ?? None, Text(item, "subject") ?? None, Humanize(Text(item, "eventKind")), Money(item, "outstandingAmount", "currency"), Humanize(Text(item, "attention"))]))],
                "Nothing is due in this window from the sources that could be read."),
            notes:
            [
                .. unread > 0 ? [$"{unread} {(unread == 1 ? "source" : "sources")} could not be fully read, so items may be missing."] : Array.Empty<string>(),
                .. Items(agenda, "warnings").Select(static warning => warning.ToString())
            ],
            evidence: [new("Status", Text(agenda, "statusDetail") ?? Text(agenda, "status") ?? None), new("Generated", $"{Utc(Text(agenda, "generatedAt"))} UTC")]);
    }

    // --- Reads ------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<FoundInstrument>> SearchAsync(string query, CancellationToken ct)
    {
        var results = await GetAsync(Query(UiApiRoutes.WorkstationSecurityMasterSearch, ("query", query), ("take", Count(SearchLimit)), ("activeOnly", "true")), ct).ConfigureAwait(false);
        return
        [
            .. Items(results).Select(static entry =>
            {
                var classification = entry["classification"];
                var identifier = Text(classification, "primaryIdentifierValue");
                var ticker = string.Equals(Text(classification, "primaryIdentifierKind"), "ticker", StringComparison.OrdinalIgnoreCase);
                var id = Text(entry, "securityId") ?? throw new FormatException("An instrument has no identity.");
                return new FoundInstrument(
                    new() { Id = id.ToLowerInvariant(), Label = Text(entry, "displayName") ?? id, Symbol = ticker ? identifier : null },
                    identifier, Text(classification, "assetClass") ?? None, Text(entry["economicDefinition"], "currency") ?? None);
            })
        ];
    }

    private async Task<JsonNode> GetAsync(string route, CancellationToken ct) => Unwrap(await _get(route, ct).ConfigureAwait(false));

    /// <summary>Reads something that belongs to the record the context names. "Not found" means that record is gone.</summary>
    private async Task<JsonNode> GetForAsync(string dimension, Request request, string route)
    {
        var value = request.Values[dimension];
        var response = await _get(ForSecurity(route, value.Id!), request.Ct).ConfigureAwait(false);
        return response.StatusCode == 404 ? throw Stale(dimension, value) : Unwrap(response);
    }

    private static PanelReadException Stale(string dimension, PanelContextValue value) => new(
        PanelLoadFailure.StaleIdentity, "The saved record no longer exists or is no longer available to you.", PanelContextResolver.IdentityKey(dimension, value));

    private static JsonNode Unwrap(ApiResponse<JsonNode> response)
    {
        if (response is { Success: true, Data: { } data })
            return data;
        throw response.StatusCode switch
        {
            401 or 403 => new PanelReadException(PanelLoadFailure.NotAuthorized, "Your account cannot read this."),
            0 => new PanelReadException(PanelLoadFailure.Offline, "The host could not be reached."),
            _ => new PanelReadException(PanelLoadFailure.Failed, response.IsConnectionError ? "The host could not be reached." : $"The host could not answer (HTTP {response.StatusCode}).")
        };
    }

    private static string ForSecurity(string route, string id) => route.Replace("{securityId:guid}", Uri.EscapeDataString(id), StringComparison.Ordinal);

    private static string Query(string route, params (string Name, string? Value)[] parameters)
    {
        var text = string.Join('&', parameters.Where(static entry => entry.Value is not null).Select(static entry => $"{entry.Name}={Uri.EscapeDataString(entry.Value!)}"));
        return text.Length == 0 ? route : $"{route}?{text}";
    }

    // --- Projection ---------------------------------------------------------------------------------

    private static PanelContent Content(
        string basis, IReadOnlyList<PanelFact>? facts = null, PanelTable? table = null, PanelSeries? series = null,
        IReadOnlyList<string>? notes = null, IReadOnlyList<PanelFact>? evidence = null)
        => new(basis, facts ?? [], table, series, notes ?? [], evidence ?? []);

    private static PanelContextValue RunSelection(JsonNode run)
        => new() { Id = Text(run, "strategyId"), Label = $"{Text(run, "strategyName")}, started {Day(Text(run, "startedAt"))}", RunId = Text(run, "runId") };

    private static PanelContextValue DatasetSelection(JsonNode set)
        => new() { Id = Text(set, "workingSetId"), Label = Text(set, "name"), Identity = Text(set, "datasetIdentity") };

    private static PanelSeries? Series(string label, IReadOnlyList<JsonNode> points, string date, string value)
        => points.Count < 2 ? null : new(label, [.. points.Select(point => (DateOf(Text(point, date)), (double)Number(point, value)))]);

    /// <summary>Every recorded scalar term, labelled by its path. Lists of records are counted, never dropped silently.</summary>
    internal static IEnumerable<PanelFact> FlattenTerms(JsonNode? terms, string prefix = "")
    {
        if (terms is not JsonObject members)
            yield break;
        foreach (var (key, value) in members)
        {
            var label = prefix.Length > 0 ? $"{prefix}: {Humanize(key).ToLowerInvariant()}" : Humanize(key);
            if (key.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase))
                continue;
            switch (value)
            {
                case JsonObject nested:
                    foreach (var fact in FlattenTerms(nested, label))
                        yield return fact;
                    break;
                case JsonArray { Count: > 0 } list:
                    yield return new(label, list.Any(static entry => entry is JsonObject or JsonArray)
                        ? $"{list.Count} {(list.Count == 1 ? "entry" : "entries")}"
                        : string.Join(", ", list.Select(static entry => entry?.ToString())));
                    break;
                case JsonValue when value.ToString() is { Length: > 0 } text:
                    yield return new(label, text switch { "true" => "Yes", "false" => "No", _ => text });
                    break;
            }
        }
    }

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|[_-]+")]
    private static partial Regex WordBreaks();

    /// <summary>"TermsAmended" and "couponRate" become "Terms amended" and "Coupon rate".</summary>
    internal static string Humanize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return None;
        var words = WordBreaks().Replace(value, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(static word => word.Length > 1 && word.All(char.IsAsciiLetterUpper) ? word : word.ToLowerInvariant());
        var text = string.Join(' ', words);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string DescribeEvent(JsonNode entry)
    {
        if (Text(entry, "dividendPerShare") is { } dividend)
            return $"{dividend} {Text(entry, "currency")}".TrimEnd() + " per share";
        if (Text(entry, "splitRatio") is { } split)
            return $"Ratio {split}";
        if (Text(entry, "redemptionPricePercentOfPar") is { } par)
            return $"{par}% of par";
        if (Text(entry, "exchangeRatio") is { } exchange)
            return $"Exchange ratio {exchange}";
        return Text(entry, "distributionRatio") is { } distribution ? $"Distribution ratio {distribution}" : None;
    }

    private static IEnumerable<JsonNode> Items(JsonNode? owner, string? name = null)
        => (name is null ? owner : owner?[name]) switch
        {
            JsonArray list => list.OfType<JsonNode>(),
            null when name is not null => [],
            _ => throw new FormatException("A list was expected.")
        };

    private static string? Text(JsonNode? owner, string name)
        => owner is JsonObject members && members[name] is JsonValue value && value.ToString() is { Length: > 0 } text ? text : null;

    private static bool Flag(JsonNode? owner, string name) => Text(owner, name) is "true";

    private static decimal? OptionalNumber(JsonNode? owner, string name)
        => Text(owner, name) is { } text ? decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    private static decimal Number(JsonNode? owner, string name) => OptionalNumber(owner, name) ?? throw new FormatException("A number was expected.");

    private static string Join(JsonNode? owner, string name)
        => string.Join(", ", Items(owner, name).Select(static entry => entry.ToString())) is { Length: > 0 } text ? text : None;

    private static string Money(JsonNode owner, string amount, string currency) => Amount(OptionalNumber(owner, amount), Text(owner, currency));

    private static string Amount(decimal? value, string? currency)
        => value is { } amount ? $"{amount.ToString("N2", CultureInfo.InvariantCulture)} {currency}".TrimEnd() : None;

    private static string Plain(decimal? value, int decimals = 2)
        => value is { } number ? number.ToString("#,##0." + new string('#', decimals), CultureInfo.InvariantCulture) : None;

    private static string Price(decimal value) => value.ToString("#,##0.00##", CultureInfo.InvariantCulture);

    private static string Percent(decimal? ratio) => ratio is { } value ? $"{(value * 100).ToString("0.00", CultureInfo.InvariantCulture)}%" : None;

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Iso(DateOnly date) => PanelWorkspaceCodec.FormatDate(date);

    private static string EndOfDay(DateOnly date) => $"{Iso(date)}T23:59:59.999Z";

    private static DateOnly DateOf(string? text)
        => text is { Length: >= 10 } && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new FormatException("A date was expected.");

    private static string Day(string? text) => text is null ? None : Iso(DateOf(text));

    private static DateTimeOffset Instant(string? text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? instant : throw new FormatException("A time was expected.");

    private static string Utc(string? text) => text is null ? None : Instant(text).UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private sealed record FoundInstrument(PanelContextValue Value, string? Identifier, string AssetClass, string Currency);

    private sealed record Request(IReadOnlyDictionary<string, PanelContextValue> Values, string Query, DateOnly Today, CancellationToken Ct)
    {
        public DateOnly? AsOf => Values.GetValueOrDefault(PanelContextDimensions.AsOf)?.Date;

        public PanelContextValue? Range => Values.GetValueOrDefault(PanelContextDimensions.DateRange);

        public bool InRange(string? date) => Range is not { } range || (DateOf(date) is var day && day >= range.From && day <= range.To);
    }

    private sealed class PanelReadException(PanelLoadFailure failure, string message, string? staleKey = null) : Exception(message)
    {
        public PanelLoadFailure Failure { get; } = failure;
        public string? StaleKey { get; } = staleKey;
    }
}

/// <summary>A record the user may choose as context.</summary>
public sealed record PanelContextOption(string Label, PanelContextValue Value);
