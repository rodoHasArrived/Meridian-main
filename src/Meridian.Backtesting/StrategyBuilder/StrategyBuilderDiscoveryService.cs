using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Investment discovery over the instruments Meridian holds daily bars for: screens them against
/// typed criteria as of a date, ranks the shortlist by user-weighted metrics with each term's
/// contribution shown, and compares candidates side by side.
/// </summary>
/// <remarks>
/// <para>
/// Point in time: no bar after the screen date is read, identity and classification are resolved
/// in the Security Master as of that date, a distribution counts only from its ex-date, and a
/// reported value counts only from a filing made before the screen date.
/// </para>
/// <para>
/// Nothing is substituted: a bar of another price basis or another source is never used in place
/// of the one asked for, a metric without enough history is unavailable rather than computed over
/// less, and a missing value is never zero. Research only: nothing is stored and no authority to
/// trade is granted.
/// </para>
/// </remarks>
public sealed class StrategyBuilderDiscoveryService(
    string dataRoot,
    StrategyBuilderReferenceService? references = null,
    TimeProvider? clock = null,
    StrategyBuilderReportedFactSource? reportedFacts = null)
{
    /// <summary>Most symbols one screen may evaluate.</summary>
    public const int MaxSymbols = 500;

    /// <summary>Most criteria one screen may carry.</summary>
    public const int MaxCriteria = 12;

    /// <summary>Most ranking terms one screen may carry.</summary>
    public const int MaxRankTerms = 6;

    /// <summary>Most symbols one comparison may carry.</summary>
    public const int MaxCompared = 8;

    private const string RankingNotice =
        "The ranking orders the shortlist by the metrics and weights you chose. It is an analytical ordering of past market data, not an investment recommendation.";

    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    private readonly StrategyBuilderReferenceService _references = references ?? new StrategyBuilderReferenceService(null);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly StrategyBuilderReportedFactSource _facts = reportedFacts ?? new StrategyBuilderReportedFactSource(null, null);

    /// <summary>XBRL taxonomies a reported-fact term may name.</summary>
    public static readonly IReadOnlyList<string> ReportedTaxonomies = ["us-gaap", "ifrs-full", "dei"];

    /// <summary>Symbols with stored daily bars between the two dates, sorted.</summary>
    public async Task<IReadOnlyList<string>> StoredSymbolsAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (to < from)
            return [];
        var catalog = new StorageCatalogService(dataRoot, new StorageOptions { RootPath = dataRoot });
        var symbols = await UniverseDiscovery.DiscoverAvailableSymbolsAsync(catalog, dataRoot, from, to, ct).ConfigureAwait(false);
        return [.. symbols.Order(StringComparer.Ordinal)];
    }

    /// <summary>Screens the request's universe and ranks its shortlist.</summary>
    /// <exception cref="OperationCanceledException">The screen was cancelled; no partial result is returned.</exception>
    public async Task<StrategyBuilderDiscoveryResponse> ScreenAsync(StrategyBuilderDiscoveryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var asOf = request.AsOf ?? Today;
        StrategyBuilderDiscoveryResponse Refuse(string error) =>
            new(asOf, request.PriceBasis, request.BarSource, request.MissingData, "", Error: error);

        if (Validate(request) is { } invalid)
            return Refuse(invalid);

        var symbols = Normalise(request.Symbols);
        if (symbols.Count == 0 && request.AllStoredSymbols)
            symbols = await StoredSymbolsAsync(asOf.AddYears(-1), asOf, ct).ConfigureAwait(false);
        if (symbols.Count == 0)
            return Refuse("Nothing to screen: list symbols, or ask for every symbol with stored bars.");
        if (symbols.Count > MaxSymbols)
            return Refuse($"{symbols.Count} symbols exceed the limit of {MaxSymbols}. Screen fewer symbols.");

        var effective = Effective(request, asOf, symbols);
        var criteria = request.Criteria ?? [];
        var ranking = request.Ranking ?? [];
        var needed = criteria.Select(c => Key(c.Metric, c.Window, c.Currency, c.Fact))
            .Concat(ranking.Select(r => Key(r.Metric, r.Window, r.Currency, r.Fact)))
            .Distinct()
            .ToArray();
        var neededFacts = needed.Where(key => key.Fact is not null).ToArray();

        var rows = new StrategyBuilderDiscoveryRow[symbols.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, symbols.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var symbol = symbols[index];
                var card = await ResolveAsync(symbol, asOf, token).ConfigureAwait(false);
                var history = await LoadAsync(symbol, asOf, request.PriceBasis, request.BarSource, request.StaleAfterDays, token).ConfigureAwait(false);
                var reported = neededFacts.Length == 0
                    ? null
                    : await ReportedAsync(card, asOf, neededFacts, token).ConfigureAwait(false);
                rows[index] = Evaluate(symbol, card, history, request, asOf, needed, reported);
            }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var ranked = Rank(rows, ranking);
        var ordered = ranked
            .OrderByDescending(row => row.Shortlisted)
            .ThenBy(row => row.Rank.Position ?? int.MaxValue)
            .ThenBy(row => row.Status)
            .ThenBy(row => row.Symbol, StringComparer.Ordinal)
            .ThenBy(row => row.IdentityKey, StringComparer.Ordinal)
            .ToArray();

        var warnings = new List<string>();
        if (ranking.Count > 0)
            warnings.Add(RankingNotice);
        var unreadable = ordered.Count(row => row.Quality.Findings.Any(f => f.StartsWith("Could not read", StringComparison.Ordinal)));
        if (unreadable > 0)
            warnings.Add($"{unreadable} of {ordered.Length} candidates could not be read, so the result is incomplete; each row gives its reason.");
        var incomplete = ordered.Count(row => row.Status == StrategyBuilderDiscoveryStatus.Incomplete);
        if (incomplete > 0)
        {
            warnings.Add(request.MissingData == StrategyBuilderDiscoveryMissingPolicy.Exclude
                ? $"{incomplete} candidates could not be evaluated on every criterion and were left off the shortlist."
                : $"{incomplete} candidates could not be evaluated on every criterion; they are shortlisted as unverified.");
        }

        var restricted = ordered.Count(row => row.Restrictions.Count > 0);
        if (restricted > 0)
            warnings.Add($"{restricted} candidates break a restriction and were kept off the shortlist. Nothing was traded or changed.");
        if (ordered.Count(row => row.Shortlisted) > 1 && criteria.Concat<object>(ranking).Any(term => term is StrategyBuilderDiscoveryCriterion { Metric: StrategyBuilderDiscoveryMetric.TotalReturn } or StrategyBuilderDiscoveryRankTerm { Metric: StrategyBuilderDiscoveryMetric.TotalReturn }))
            warnings.Add("Candidates selected on past returns are partly selected on chance. Test a shortlist on a period the screen did not look at before relying on it.");

        return new StrategyBuilderDiscoveryResponse(
            asOf, request.PriceBasis, request.BarSource, request.MissingData, Hash(effective),
            ordered,
            [.. ordered.Where(row => row.Shortlisted).Select(row => row.IdentityKey)],
            unreadable == 0,
            warnings,
            Limitations(request, ordered));
    }

    /// <summary>Compares candidates over the dates all of them have a bar for.</summary>
    /// <exception cref="OperationCanceledException">The comparison was cancelled.</exception>
    public async Task<StrategyBuilderDiscoveryCompareResponse> CompareAsync(StrategyBuilderDiscoveryCompareRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var symbols = Normalise(request.Symbols);
        if (symbols.Count is < 2 or > MaxCompared)
            return new StrategyBuilderDiscoveryCompareResponse(Error: $"Compare between 2 and {MaxCompared} distinct symbols.");
        if (request.Window is < 2 or > StrategyBuilderDiscoveryMetrics.MaxWindow)
            return new StrategyBuilderDiscoveryCompareResponse(Error: $"The window must be between 2 and {StrategyBuilderDiscoveryMetrics.MaxWindow} bars.");
        if (!Enum.IsDefined(request.PriceBasis))
            return new StrategyBuilderDiscoveryCompareResponse(Error: "Unknown price basis.");

        var asOf = request.AsOf ?? Today;
        var loaded = new (string Symbol, StrategyBuilderInstrumentCard? Card, History History)[symbols.Count];
        for (var i = 0; i < symbols.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var card = await ResolveAsync(symbols[i], asOf, ct).ConfigureAwait(false);
            var history = await LoadAsync(symbols[i], asOf, request.PriceBasis, request.BarSource, int.MaxValue, ct).ConfigureAwait(false);
            loaded[i] = (symbols[i], card, history);
        }

        var usable = loaded.Where(item => item.History.PriceProblem is null && item.History.Bars.Count > 0).ToArray();
        var common = new List<DateOnly>();
        if (usable.Length >= 2)
        {
            var shared = usable[0].History.Bars.Select(bar => bar.Date).ToHashSet();
            foreach (var item in usable.Skip(1))
                shared.IntersectWith(item.History.Bars.Select(bar => bar.Date));
            common = [.. shared.Order()];
        }

        if (common.Count > request.Window + 1)
            common = common[^(request.Window + 1)..];

        var warnings = new List<string>();
        if (usable.Length >= 2 && common.Count < 2)
            warnings.Add("The candidates share fewer than two dates with bars, so they cannot be compared.");
        else if (usable.Length >= 2 && common.Count < request.Window + 1)
            warnings.Add($"The candidates share only {common.Count} dates with bars, fewer than the {request.Window + 1} asked for; every figure covers the shorter common period.");
        var starts = usable.Select(item => item.History.Bars[0].Date).Distinct().ToArray();
        if (starts.Length > 1)
            warnings.Add($"Stored histories start on different dates ({string.Join(", ", usable.Select(item => $"{item.Symbol} {item.History.Bars[0].Date:yyyy-MM-dd}"))}); only dates every candidate has are compared.");
        var currencies = loaded.Select(item => item.Card?.Currency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (currencies.Length > 1 || currencies.Any(currency => currency is null))
            warnings.Add("Growth is shown in each instrument's own trading currency and is not converted; candidates in different or unknown currencies are not directly comparable.");
        warnings.Add(request.PriceBasis == StrategyBuilderDiscoveryPriceBasis.AsTraded
            ? "Growth uses as-traded closes: dividends are left out and a split shows as a fall."
            : "Growth uses adjusted closes, as adjusted by the provider when they were stored.");

        var commonSet = common.ToHashSet();
        var series = loaded.Select(item =>
        {
            var key = IdentityKey(item.Symbol, item.Card);
            if (item.History.Bars.Count == 0 || item.History.PriceProblem is not null)
                return new StrategyBuilderDiscoveryCompareSeries(item.Symbol, key, item.Card?.Currency, null, [], item.History.Quality,
                    item.History.PriceProblem ?? item.History.Quality.Findings.FirstOrDefault() ?? "No stored bars.");
            if (common.Count < 2)
                return new StrategyBuilderDiscoveryCompareSeries(item.Symbol, key, item.Card?.Currency, null, [], item.History.Quality,
                    "Fewer than two dates are shared with the other candidates.");

            var bars = item.History.Bars.Where(bar => commonSet.Contains(bar.Date)).ToArray();
            var window = bars.Length - 1;
            var unit = "fraction";
            IReadOnlyList<StrategyBuilderDiscoveryMetricValue> metrics =
            [
                .. new[] { StrategyBuilderDiscoveryMetric.TotalReturn, StrategyBuilderDiscoveryMetric.AnnualizedVolatility, StrategyBuilderDiscoveryMetric.MaxDrawdown }
                    .Select(metric =>
                    {
                        var (value, unavailable) = StrategyBuilderDiscoveryMetrics.Calculate(metric, bars, window);
                        return new StrategyBuilderDiscoveryMetricValue(metric, window, value, unit,
                            value is null ? null : $"Calculated over the {bars.Length} common dates from {bars[0].Date:yyyy-MM-dd} to {bars[^1].Date:yyyy-MM-dd}", unavailable);
                    })
            ];
            var first = bars[0].Close;
            return new StrategyBuilderDiscoveryCompareSeries(item.Symbol, key, item.Card?.Currency,
                first > 0d ? [.. bars.Select(bar => 100d * bar.Close / first)] : null, metrics, item.History.Quality,
                first > 0d ? null : "The first common close is not positive.");
        }).ToArray();

        return new StrategyBuilderDiscoveryCompareResponse(common.Count >= 2 ? common : [], series, warnings);
    }

    /// <summary>
    /// The security <paramref name="symbol"/> names as of <paramref name="asOf"/>, or null when the
    /// Security Master is not configured or knows none.
    /// </summary>
    public async Task<StrategyBuilderInstrumentCard?> ResolveAsync(string symbol, DateOnly asOf, CancellationToken ct = default)
    {
        if (!_references.IsAvailable)
            return null;
        var definition = new StrategyDefinition { Name = "Discovery", Instruments = [new() { Alias = "X", Symbol = symbol }] };
        var result = await _references.ResolveAsync(definition, asOf, ct).ConfigureAwait(false);
        return result.Instruments.FirstOrDefault() is { SecurityId: not null } card ? card : null;
    }

    /// <summary>Canonical identity of a symbol: the Security Master id, or the ticker when none resolved.</summary>
    public static string IdentityKey(string symbol, StrategyBuilderInstrumentCard? card) =>
        card?.SecurityId is { } id ? id.ToString("N", CultureInfo.InvariantCulture) : $"ticker:{symbol}";

    /// <summary>Hash of a screen request as serialised by the builder's contract.</summary>
    public static string Hash(StrategyBuilderDiscoveryRequest request) =>
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(request, StrategyBuilderJsonContext.Default.StrategyBuilderDiscoveryRequest));

    /// <summary>The request as run: symbols resolved and sorted, date fixed.</summary>
    public static StrategyBuilderDiscoveryRequest Effective(StrategyBuilderDiscoveryRequest request, DateOnly asOf, IReadOnlyList<string> symbols) =>
        request with { Symbols = [.. symbols.Order(StringComparer.Ordinal)], AllStoredSymbols = false, AsOf = asOf };

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private static string? Validate(StrategyBuilderDiscoveryRequest request)
    {
        if (!Enum.IsDefined(request.PriceBasis) || !Enum.IsDefined(request.MissingData))
            return "Unknown price basis or missing-data policy.";
        if (request.StaleAfterDays is < 0 or > 366)
            return "Stale-after days must be between 0 and 366.";
        var criteria = request.Criteria ?? [];
        var ranking = request.Ranking ?? [];
        if (criteria.Count > MaxCriteria)
            return $"At most {MaxCriteria} criteria.";
        if (ranking.Count > MaxRankTerms)
            return $"At most {MaxRankTerms} ranking terms.";

        for (var i = 0; i < criteria.Count; i++)
        {
            var c = criteria[i];
            var where = $"Criterion {i + 1}";
            if (c is null || !Enum.IsDefined(c.Metric) || !Enum.IsDefined(c.Comparison))
                return $"{where} has an unknown metric or comparison.";
            if (TermError(c.Metric, c.Window, c.Currency, c.Fact) is { } termError)
                return $"{where}: {termError}";
            if (!double.IsFinite(c.Value))
                return $"{where} needs a finite threshold.";
            if (c.Comparison == StrategyBuilderDiscoveryComparison.Between && (c.UpperValue is not { } upper || !double.IsFinite(upper) || upper < c.Value))
                return $"{where} compares between two thresholds and needs an upper threshold no lower than the first.";
        }

        for (var i = 0; i < ranking.Count; i++)
        {
            var r = ranking[i];
            var where = $"Ranking term {i + 1}";
            if (r is null || !Enum.IsDefined(r.Metric) || !Enum.IsDefined(r.Direction))
                return $"{where} has an unknown metric or direction.";
            if (TermError(r.Metric, r.Window, r.Currency, r.Fact) is { } termError)
                return $"{where}: {termError}";
            if (!double.IsFinite(r.Weight) || r.Weight <= 0d)
                return $"{where} needs a positive weight.";
        }

        if (request.PriceBasis == StrategyBuilderDiscoveryPriceBasis.Adjusted
            && criteria.Select(c => c.Metric).Concat(ranking.Select(r => r.Metric)).FirstOrDefault(IsLevelMetric) is var level && IsLevelMetric(level))
        {
            return $"{level} reads a price level, and adjusted bars' levels were set by corporate actions after the screen date. Screen it on as-traded prices.";
        }

        return null;
    }

    private static string? TermError(StrategyBuilderDiscoveryMetric metric, int window, string? currency, StrategyBuilderDiscoveryFact? fact)
    {
        if (metric == StrategyBuilderDiscoveryMetric.ReportedFact)
            return FactError(fact);
        if (fact is not null)
            return $"{metric} is calculated from stored data and does not read a reported fact; remove the fact.";
        if (UsesWindow(metric) && window is < 1 or > StrategyBuilderDiscoveryMetrics.MaxWindow)
            return $"the window must be between 1 and {StrategyBuilderDiscoveryMetrics.MaxWindow} bars.";
        if (metric == StrategyBuilderDiscoveryMetric.AnnualizedVolatility && window < 2)
            return "volatility needs a window of at least 2 bars.";
        if (IsCurrencyMetric(metric) && string.IsNullOrWhiteSpace(currency))
            return $"{metric} is in the instrument's currency, so the threshold needs a currency; other currencies are not converted.";
        return null;
    }

    private static string? FactError(StrategyBuilderDiscoveryFact? fact)
    {
        if (fact is null)
            return "a reported fact needs the concept, unit and period it reads.";
        if (!ReportedTaxonomies.Contains((fact.Taxonomy ?? "").Trim(), StringComparer.Ordinal))
            return $"the taxonomy must be one of {string.Join(", ", ReportedTaxonomies)}.";
        if (!IsToken(fact.Concept, allowSlash: false))
            return "the concept must be an XBRL concept name such as NetIncomeLoss.";
        if (!IsToken(fact.Unit, allowSlash: true))
            return "the unit must be a reported XBRL unit such as USD or USD/shares.";
        if (!Enum.IsDefined(fact.Period))
            return "unknown reporting period.";
        if (fact.MaxPeriodAgeDays is < 1 or > 1100)
            return "the maximum period age must be between 1 and 1100 days.";
        return null;

        static bool IsToken(string? value, bool allowSlash) =>
            value is { Length: > 0 and <= 200 } && value.Trim() == value
            && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.' || (allowSlash && ch == '/'));
    }

    private static StrategyBuilderDiscoveryFact? NormaliseFact(StrategyBuilderDiscoveryFact? fact) =>
        fact is null
            ? null
            : fact with
            {
                Taxonomy = fact.Taxonomy.Trim(),
                MaxPeriodAgeDays = fact.MaxPeriodAgeDays ?? (fact.Period == EdgarReportingPeriod.Annual ? 456 : 200)
            };

    private static bool UsesWindow(StrategyBuilderDiscoveryMetric metric) =>
        metric is not (StrategyBuilderDiscoveryMetric.LastClose or StrategyBuilderDiscoveryMetric.TrailingDividendYield
            or StrategyBuilderDiscoveryMetric.ReportedFact);

    private static bool IsCurrencyMetric(StrategyBuilderDiscoveryMetric metric) =>
        metric is StrategyBuilderDiscoveryMetric.LastClose or StrategyBuilderDiscoveryMetric.MedianDollarVolume;

    private static bool IsLevelMetric(StrategyBuilderDiscoveryMetric metric) =>
        metric is StrategyBuilderDiscoveryMetric.LastClose or StrategyBuilderDiscoveryMetric.TrailingDividendYield;

    private static bool IsLiquidityMetric(StrategyBuilderDiscoveryMetric metric) =>
        metric is StrategyBuilderDiscoveryMetric.MedianDollarVolume or StrategyBuilderDiscoveryMetric.TradedDayShare;

    private readonly record struct MetricKey(StrategyBuilderDiscoveryMetric Metric, int? Window, string? Currency, StrategyBuilderDiscoveryFact? Fact = null);

    private static MetricKey Key(StrategyBuilderDiscoveryMetric metric, int window, string? currency, StrategyBuilderDiscoveryFact? fact = null) =>
        new(metric, UsesWindow(metric) ? window : null, IsCurrencyMetric(metric) ? currency!.Trim().ToUpperInvariant() : null,
            metric == StrategyBuilderDiscoveryMetric.ReportedFact ? NormaliseFact(fact) : null);

    /// <summary>
    /// Each reported-fact term's value for one candidate, read from its issuer's retained EDGAR
    /// research dataset as of the screen date. A missing link, dataset, filing or value leaves the
    /// term unavailable with the reason; nothing is defaulted.
    /// </summary>
    private async Task<IReadOnlyDictionary<MetricKey, StrategyBuilderDiscoveryMetricValue>> ReportedAsync(
        StrategyBuilderInstrumentCard? card, DateOnly asOf, IReadOnlyList<MetricKey> keys, CancellationToken ct)
    {
        var source = await _facts.LoadAsync(card?.SecurityId, asOf, ct).ConfigureAwait(false);
        var values = new Dictionary<MetricKey, StrategyBuilderDiscoveryMetricValue>();
        foreach (var key in keys)
        {
            var fact = key.Fact!;
            StrategyBuilderDiscoveryMetricValue Missing(string reason, StrategyBuilderDiscoveryReportedEvidence? evidence = null) =>
                new(key.Metric, null, null, fact.Unit, Unavailable: reason) { Fact = fact, Reported = evidence };

            if (source.Dataset is not { } dataset)
            {
                values[key] = Missing(source.Problem ?? "No reported facts are available.");
                continue;
            }

            var observation = EdgarFundamentalSelection.SelectLatest(dataset, fact.Taxonomy, fact.Concept, fact.Unit, fact.Period, asOf);
            var evidence = observation.Fact is { EndDate: { } end } read
                ? new StrategyBuilderDiscoveryReportedEvidence(dataset.Filer.Cik, dataset.DatasetId, read.Form, read.AccessionNumber,
                    read.FiledDate, read.StartDate, end, read.FiscalYear, read.FiscalPeriod)
                : null;
            if (observation.Status != EdgarFundamentalStatus.Available || observation.Fact?.NumericValue is not { } number)
            {
                values[key] = Missing($"{Words(observation.Status)}: {observation.Detail}", evidence);
                continue;
            }

            var age = asOf.DayNumber - evidence!.PeriodEnd.DayNumber;
            if (age > fact.MaxPeriodAgeDays)
            {
                values[key] = Missing(
                    $"The latest reported period filed before {asOf:yyyy-MM-dd} ended {evidence.PeriodEnd:yyyy-MM-dd}, {age} days earlier, more than the {fact.MaxPeriodAgeDays} allowed: the value is stale.",
                    evidence);
                continue;
            }

            values[key] = new StrategyBuilderDiscoveryMetricValue(key.Metric, null, (double)number, fact.Unit, ReportedBasis(evidence))
            {
                Fact = fact,
                Reported = evidence
            };
        }

        return values;

        static string Words(EdgarFundamentalStatus status) => status switch
        {
            EdgarFundamentalStatus.IncompleteCoverage => "Filing coverage is incomplete",
            EdgarFundamentalStatus.NoAdmissibleFiling => "Not reported before the screen date",
            EdgarFundamentalStatus.MissingValue => "Reported without a numeric value",
            EdgarFundamentalStatus.ConflictingEvidence => "Conflicting filings",
            _ => "Cannot be read"
        };
    }

    private static string ReportedBasis(StrategyBuilderDiscoveryReportedEvidence evidence)
    {
        var period = evidence.PeriodStart is { } start
            ? $"the period {start:yyyy-MM-dd} to {evidence.PeriodEnd:yyyy-MM-dd}"
            : $"the balance at {evidence.PeriodEnd:yyyy-MM-dd}";
        return $"Reported by CIK {evidence.Cik} in {evidence.Form ?? "a filing"} {evidence.AccessionNumber} filed {evidence.FiledDate:yyyy-MM-dd} for {period} (EDGAR dataset {Short(evidence.DatasetId)})";

        static string Short(string id) => id.Length > 12 ? id[..12] : id;
    }

    private static StrategyBuilderDiscoveryRow Evaluate(
        string symbol, StrategyBuilderInstrumentCard? card, History history, StrategyBuilderDiscoveryRequest request, DateOnly asOf, IReadOnlyList<MetricKey> needed,
        IReadOnlyDictionary<MetricKey, StrategyBuilderDiscoveryMetricValue>? reported = null)
    {
        var metrics = needed.ToDictionary(key => key, key => key.Fact is not null
            ? reported![key]
            : Measure(key, card, history, request.PriceBasis, asOf));
        var criteria = (request.Criteria ?? []).Select((criterion, index) =>
        {
            var value = metrics[Key(criterion.Metric, criterion.Window, criterion.Currency, criterion.Fact)];
            var description = Describe(criterion);
            var evidence = value.Reported is null ? null : value.Basis ?? value.Unavailable;
            if (value.Value is not { } number)
                return new StrategyBuilderDiscoveryCriterionResult(index, description, StrategyBuilderDiscoveryOutcome.Unknown, Reason: value.Unavailable) { Evidence = evidence };
            var met = criterion.Comparison switch
            {
                StrategyBuilderDiscoveryComparison.AtLeast => number >= criterion.Value,
                StrategyBuilderDiscoveryComparison.AtMost => number <= criterion.Value,
                _ => number >= criterion.Value && number <= criterion.UpperValue!.Value
            };
            return new StrategyBuilderDiscoveryCriterionResult(index, description,
                met ? StrategyBuilderDiscoveryOutcome.Met : StrategyBuilderDiscoveryOutcome.NotMet, number)
            { Evidence = evidence };
        }).ToArray();

        var status = history.Bars.Count == 0
            ? StrategyBuilderDiscoveryStatus.NoData
            : criteria.Any(c => c.Outcome == StrategyBuilderDiscoveryOutcome.NotMet)
                ? StrategyBuilderDiscoveryStatus.Fails
                : criteria.Any(c => c.Outcome == StrategyBuilderDiscoveryOutcome.Unknown)
                    ? StrategyBuilderDiscoveryStatus.Incomplete
                    : StrategyBuilderDiscoveryStatus.Qualifies;
        var restrictions = Restrictions(symbol, card, request.Restrictions);
        var shortlisted = restrictions.Count == 0
            && (status == StrategyBuilderDiscoveryStatus.Qualifies
                || (status == StrategyBuilderDiscoveryStatus.Incomplete && request.MissingData == StrategyBuilderDiscoveryMissingPolicy.KeepAsUnverified));

        return new StrategyBuilderDiscoveryRow(
            symbol, IdentityKey(symbol, card),
            card is not null ? StrategyBuilderDiscoveryIdentity.Resolved : history.SecurityMasterAvailable ? StrategyBuilderDiscoveryIdentity.NotFound : StrategyBuilderDiscoveryIdentity.Unavailable,
            status, shortlisted, [.. metrics.Values], criteria, restrictions,
            new StrategyBuilderDiscoveryRank(null, null, [], shortlisted ? null : "Not shortlisted."),
            history.Quality)
        {
            SecurityId = card?.SecurityId,
            Name = card?.DisplayName,
            AssetClass = card?.AssetClass,
            Currency = card?.Currency,
            Issuer = card?.Issuer
        };
    }

    private static StrategyBuilderDiscoveryMetricValue Measure(
        MetricKey key, StrategyBuilderInstrumentCard? card, History history, StrategyBuilderDiscoveryPriceBasis basis, DateOnly asOf)
    {
        var unit = key.Currency ?? "fraction";
        StrategyBuilderDiscoveryMetricValue Missing(string reason) => new(key.Metric, key.Window, null, unit, Unavailable: reason);

        if (history.Bars.Count == 0)
            return Missing(history.Quality.Findings.FirstOrDefault() ?? "No stored bars up to the screen date.");
        if (history.StaleProblem is { } stale)
            return Missing(stale);
        if (!IsLiquidityMetric(key.Metric) && history.PriceProblem is { } priceProblem)
            return Missing(priceProblem);
        if (key.Currency is { } currency)
        {
            if (card?.Currency is not { } traded)
                return Missing($"The trading currency is not known, so the value cannot be compared with a {currency} threshold.");
            if (!traded.Equals(currency, StringComparison.OrdinalIgnoreCase))
                return Missing($"It trades in {traded.ToUpperInvariant()}; the threshold is in {currency} and is not converted.");
        }

        double? value;
        string? unavailable;
        if (key.Metric == StrategyBuilderDiscoveryMetric.TrailingDividendYield)
        {
            if (card is null)
                return Missing("Distributions come from the Security Master, which does not identify this symbol.");
            (value, unavailable) = StrategyBuilderDiscoveryMetrics.TrailingDividendYield(
                [.. card.Distributions.Select(d => (d.ExDate, d.AmountPerShare))], asOf, history.Bars[^1].Close);
        }
        else
        {
            (value, unavailable) = StrategyBuilderDiscoveryMetrics.Calculate(key.Metric, history.Bars, key.Window ?? 1);
        }

        if (value is null)
            return Missing(unavailable ?? "Not available.");

        var basisWord = IsLiquidityMetric(key.Metric) ? "" : basis == StrategyBuilderDiscoveryPriceBasis.AsTraded ? "as-traded " : "adjusted ";
        var source = string.Join(", ", history.Quality.Sources);
        var how = key.Metric == StrategyBuilderDiscoveryMetric.TrailingDividendYield
            ? $"Calculated: confirmed Security Master distributions in the year to {asOf:yyyy-MM-dd} over the {history.Bars[^1].Date:yyyy-MM-dd} as-traded close ({source})"
            : $"Calculated from {basisWord}bars from {source} through {history.Bars[^1].Date:yyyy-MM-dd}";
        return new StrategyBuilderDiscoveryMetricValue(key.Metric, key.Window, value, unit, how);
    }

    private static IReadOnlyList<string> Restrictions(string symbol, StrategyBuilderInstrumentCard? card, StrategyBuilderDiscoveryRestrictions? restrictions)
    {
        if (restrictions is null)
            return [];
        var broken = new List<string>();
        var currencies = Normalise(restrictions.PermittedCurrencies);
        if (currencies.Count > 0)
        {
            if (card?.Currency is not { } currency)
                broken.Add("The trading currency is not known, so the permitted-currency restriction cannot be confirmed.");
            else if (!currencies.Contains(currency.ToUpperInvariant()))
                broken.Add($"Trades in {currency.ToUpperInvariant()}; permitted currencies are {string.Join(", ", currencies)}.");
        }

        var classes = (restrictions.PermittedAssetClasses ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToArray();
        if (classes.Length > 0)
        {
            if (card?.AssetClass is not { } assetClass)
                broken.Add("The asset class is not known, so the permitted-asset-class restriction cannot be confirmed.");
            else if (!classes.Contains(assetClass, StringComparer.OrdinalIgnoreCase))
                broken.Add($"Is {assetClass}; permitted asset classes are {string.Join(", ", classes)}.");
        }

        if (card?.Issuer is { } issuer && (restrictions.ExcludedIssuers ?? []).Any(excluded => issuer.Equals(excluded?.Trim(), StringComparison.OrdinalIgnoreCase)))
            broken.Add($"Issuer {issuer} is excluded.");
        if (Normalise(restrictions.ExcludedSymbols).Contains(symbol))
            broken.Add($"{symbol} is excluded.");
        return broken;
    }

    private static StrategyBuilderDiscoveryRow[] Rank(StrategyBuilderDiscoveryRow[] rows, IReadOnlyList<StrategyBuilderDiscoveryRankTerm> ranking)
    {
        if (ranking.Count == 0)
        {
            var position = 0;
            var byPosition = rows.Where(row => row.Shortlisted)
                .OrderBy(row => row.Symbol, StringComparer.Ordinal).ThenBy(row => row.IdentityKey, StringComparer.Ordinal)
                .ToDictionary(row => row, _ => ++position);
            return [.. rows.Select(row => byPosition.TryGetValue(row, out var p) ? row with { Rank = new StrategyBuilderDiscoveryRank(p, null, []) } : row)];
        }

        var totalWeight = ranking.Sum(term => term.Weight);
        double? ValueOf(StrategyBuilderDiscoveryRow row, StrategyBuilderDiscoveryRankTerm term)
        {
            var key = Key(term.Metric, term.Window, term.Currency, term.Fact);
            return row.Metrics.First(m => m.Metric == key.Metric && m.Window == key.Window && m.Fact == key.Fact
                && (key.Currency is null || m.Unit == key.Currency)).Value;
        }

        var candidates = rows.Where(row => row.Shortlisted).ToArray();
        var rankable = candidates.Where(row => ranking.All(term => ValueOf(row, term) is not null)).ToArray();
        var scored = new Dictionary<StrategyBuilderDiscoveryRow, StrategyBuilderDiscoveryRank>();
        foreach (var row in rankable)
        {
            var contributions = ranking.Select(term =>
            {
                var value = ValueOf(row, term)!.Value;
                var others = rankable.Where(other => !ReferenceEquals(other, row)).Select(other => ValueOf(other, term)!.Value).ToArray();
                var better = term.Direction == StrategyBuilderDiscoveryDirection.HigherIsBetter
                    ? others.Count(other => other < value)
                    : others.Count(other => other > value);
                var ties = others.Count(other => other == value);
                var percentile = others.Length == 0 ? 1d : (better + 0.5d * ties) / others.Length;
                var weight = term.Weight / totalWeight;
                return new StrategyBuilderDiscoveryContribution(Describe(term), value, percentile, weight, weight * percentile);
            }).ToArray();
            scored[row] = new StrategyBuilderDiscoveryRank(null, contributions.Sum(c => c.Points), contributions);
        }

        var order = scored.OrderByDescending(pair => pair.Value.Score)
            .ThenBy(pair => pair.Key.Symbol, StringComparer.Ordinal).ThenBy(pair => pair.Key.IdentityKey, StringComparer.Ordinal)
            .Select((pair, index) => (pair.Key, Rank: pair.Value with { Position = index + 1 }))
            .ToDictionary(item => item.Key, item => item.Rank);

        return
        [
            .. rows.Select(row =>
            {
                if (order.TryGetValue(row, out var rank))
                    return row with { Rank = rank };
                if (!row.Shortlisted)
                    return row;
                var missing = ranking.Where(term => ValueOf(row, term) is null).Select(Describe);
                return row with { Rank = new StrategyBuilderDiscoveryRank(null, null, [], $"Unranked: no value for {string.Join("; ", missing)}.") };
            })
        ];
    }

    private IReadOnlyList<string> Limitations(StrategyBuilderDiscoveryRequest request, IReadOnlyList<StrategyBuilderDiscoveryRow> rows)
    {
        var limitations = new List<string>
        {
            "Price metrics are calculated by Meridian from stored daily bars. Reported facts are read only from retained EDGAR filings; no valuation multiple (such as price to earnings) is calculated, and bonds are screened on their contractual terms in the bond workflow.",
            "Stored bars carry no record of when they became known: a screen as of a past date reads them as stored now, including any later revision.",
            request.PriceBasis == StrategyBuilderDiscoveryPriceBasis.AsTraded
                ? "On as-traded prices, returns are price returns: dividends are left out and a split inside a window shows as a loss."
                : "On adjusted prices, returns carry the provider's adjustment as of when the bars were stored, and price levels are not offered."
        };
        var criteriaAndRanking = (request.Criteria ?? []).Select(c => c.Metric).Concat((request.Ranking ?? []).Select(r => r.Metric));
        if (criteriaAndRanking.Contains(StrategyBuilderDiscoveryMetric.ReportedFact))
        {
            limitations.Add("Reported facts are admitted by filing date: a filing counts only from the day after it was filed, and its exact public release time is not asserted. Values are as reported, in the reported unit, and are not converted.");
            limitations.Add("Reported facts belong to the issuer (by CIK), not to a share class: two classes of one issuer show the same facts, and per-share facts may describe another class.");
            if (!_facts.IsAvailable)
                limitations.Add("No entity master or EDGAR store is configured, so every reported fact is unavailable.");
        }

        if (!_references.IsAvailable)
            limitations.Add("No Security Master is configured: candidates are identified by symbol only, so a reused ticker cannot be told apart, and currency-denominated metrics and restrictions cannot be checked.");
        else if (rows.Any(row => row.Identity == StrategyBuilderDiscoveryIdentity.NotFound))
            limitations.Add("Some symbols are not in the Security Master as of the screen date: they are identified by symbol only, with no currency, asset class or distributions.");
        return limitations;
    }

    private static string Describe(StrategyBuilderDiscoveryCriterion criterion)
    {
        var subject = Subject(criterion.Metric, criterion.Window, criterion.Currency, criterion.Fact);
        return criterion.Comparison switch
        {
            StrategyBuilderDiscoveryComparison.AtLeast => $"{subject} at least {Number(criterion.Value)}",
            StrategyBuilderDiscoveryComparison.AtMost => $"{subject} at most {Number(criterion.Value)}",
            _ => $"{subject} between {Number(criterion.Value)} and {Number(criterion.UpperValue ?? criterion.Value)}"
        };
    }

    private static string Describe(StrategyBuilderDiscoveryRankTerm term) =>
        $"{Subject(term.Metric, term.Window, term.Currency, term.Fact)}, {(term.Direction == StrategyBuilderDiscoveryDirection.HigherIsBetter ? "higher" : "lower")} is better";

    private static string Subject(StrategyBuilderDiscoveryMetric metric, int window, string? currency, StrategyBuilderDiscoveryFact? fact = null)
    {
        if (metric == StrategyBuilderDiscoveryMetric.ReportedFact && fact is not null)
        {
            var shape = fact.Period switch
            {
                EdgarReportingPeriod.Annual => "annual",
                EdgarReportingPeriod.Quarterly => "quarterly",
                _ => "latest balance of"
            };
            return $"Reported {shape} {fact.Taxonomy.Trim()}:{fact.Concept} ({fact.Unit})";
        }

        var name = UsesWindow(metric) ? $"{metric} over {window} bars" : metric.ToString();
        return IsCurrencyMetric(metric) ? $"{name} ({currency?.Trim().ToUpperInvariant()})" : name;
    }

    private static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> Normalise(IReadOnlyList<string>? symbols) =>
        [.. (symbols ?? []).Select(symbol => (symbol ?? "").Trim().ToUpperInvariant()).Where(symbol => symbol.Length > 0).Distinct(StringComparer.Ordinal)];

    // ------------------------------------------------------------------ //
    //  Stored bars                                                         //
    // ------------------------------------------------------------------ //

    internal sealed record History(
        IReadOnlyList<StrategyBuilderDiscoveryBar> Bars,
        StrategyBuilderDiscoveryDataQuality Quality,
        string? PriceProblem,
        string? StaleProblem,
        bool SecurityMasterAvailable,
        int WarmupBarsAvailable = 0);

    internal async Task<History> LoadAsync(
        string symbol, DateOnly asOf, StrategyBuilderDiscoveryPriceBasis basis, string? barSource, int staleAfterDays, CancellationToken ct, DateOnly? replayFrom = null, int warmupBars = 0)
    {
        var available = _references.IsAvailable;
        History Empty(string finding, IReadOnlyList<string>? sources = null) =>
            new([], new StrategyBuilderDiscoveryDataQuality(null, null, 0, null, sources ?? [], [], 0, [finding]), finding, null, available);

        var stored = new List<HistoricalBar>();
        try
        {
            // The same layout the backtest engine replays: a folder per symbol, or the root.
            var root = Path.GetFullPath(dataRoot);
            if (StrategyBuilderDividendStore.IsValidSymbol(symbol))
            {
                var directory = Path.Combine(root, symbol);
                if (Directory.Exists(directory))
                    root = directory;
            }
            var replayer = new JsonlReplayer(root, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [symbol] = 0 });
            await foreach (var evt in replayer.ReadEventsAsync(ct).ConfigureAwait(false))
            {
                if (evt.Payload is HistoricalBar bar && bar.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && bar.SessionDate <= asOf)
                    stored.Add(bar);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return Empty($"Could not read the stored bars: {ex.Message}");
        }

        if (stored.Count == 0)
            return Empty($"No daily bars are stored on or before {asOf:yyyy-MM-dd}.");

        var sources = stored.Select(bar => bar.Source).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!string.IsNullOrWhiteSpace(barSource))
        {
            stored = [.. stored.Where(bar => bar.Source.Equals(barSource.Trim(), StringComparison.OrdinalIgnoreCase))];
            if (stored.Count == 0)
                return Empty($"No bars from {barSource.Trim()} are stored (stored sources: {string.Join(", ", sources)}). Another source's bars were not substituted.", sources);
            sources = [stored[0].Source];
        }
        else if (sources.Length > 1)
        {
            return Empty(
                $"Bars come from {sources.Length} sources ({string.Join(", ", sources)}). Choose one source: Meridian does not pick whichever makes the instrument look better.",
                sources);
        }

        var sessions = stored.GroupBy(bar => bar.SessionDate).OrderBy(group => group.Key).ToArray();
        var revised = sessions.Count(group => group.Count() > 1);
        var chosen = sessions.Select(group => group.OrderBy(bar => bar.SequenceNumber).Last()).ToArray();
        var wanted = basis == StrategyBuilderDiscoveryPriceBasis.AsTraded ? HistoricalPriceBasis.Raw : HistoricalPriceBasis.FullyAdjusted;
        var warmupAvailable = 0;
        var selectedBases = chosen.Select(bar => bar.PriceBasis);
        if (replayFrom is { } first)
        {
            // Replay reads every revision in the window. The optional history check uses
            // only the requested preceding sessions, with one latest revision per session.
            var preceding = chosen.TakeWhile(bar => bar.SessionDate < first).ToArray();
            warmupAvailable = preceding.Reverse().TakeWhile(bar => bar.PriceBasis == wanted).Count();
            selectedBases = preceding.TakeLast(warmupBars)
                .Concat(stored.Where(bar => bar.SessionDate >= first))
                .Select(bar => bar.PriceBasis);
        }
        var bases = selectedBases.Distinct().Order().ToArray();
        var bars = chosen.Select(bar => new StrategyBuilderDiscoveryBar(bar.SessionDate, (double)bar.Close, bar.Volume)).ToArray();

        var findings = new List<string>();
        string? priceProblem = null;
        if (bases.Any(value => value != wanted))
        {
            priceProblem = $"The stored bars are declared {string.Join(" and ", bases)}; the screen reads {(basis == StrategyBuilderDiscoveryPriceBasis.AsTraded ? "as-traded (Raw)" : "fully adjusted")} prices and does not substitute another basis.";
            findings.Add(priceProblem);
        }

        if (revised > 0)
            findings.Add($"{revised} sessions were stored more than once by {sources[0]}; the latest record of each was read.");

        var daysStale = asOf.DayNumber - bars[^1].Date.DayNumber;
        string? staleProblem = null;
        if (daysStale > staleAfterDays)
        {
            staleProblem = $"The latest bar ({bars[^1].Date:yyyy-MM-dd}) is {daysStale} days before the screen date, more than the {staleAfterDays} allowed: its prices are stale.";
            findings.Add(staleProblem);
        }

        return new History(
            bars,
            new StrategyBuilderDiscoveryDataQuality(bars[0].Date, bars[^1].Date, bars.Length, daysStale, sources, bases, revised, findings),
            priceProblem, staleProblem, available, warmupAvailable);
    }
}
