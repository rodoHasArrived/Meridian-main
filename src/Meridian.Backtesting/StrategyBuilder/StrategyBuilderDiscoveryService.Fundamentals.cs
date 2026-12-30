using System.Globalization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Fundamental metrics: values issuers reported to EDGAR before the screen date, and the growth,
/// ratio and earnings yield calculated from them. Each calculated metric is unavailable, with the
/// reason, whenever its inputs are not known to be alike: no period, unit, currency, share class or
/// share basis is assumed.
/// </summary>
public sealed partial class StrategyBuilderDiscoveryService
{
    /// <summary>Most fundamental metrics one comparison may carry.</summary>
    public const int MaxComparedFundamentals = 12;

    private const string PerShare = "/shares";

    /// <summary>Earnings-per-share concepts an earnings yield may read.</summary>
    public static readonly IReadOnlyList<string> EarningsPerShareConcepts =
    [
        "EarningsPerShareDiluted", "EarningsPerShareBasic", "EarningsPerShareBasicAndDiluted",
        "IncomeLossFromContinuingOperationsPerDilutedShare", "IncomeLossFromContinuingOperationsPerBasicShare"
    ];

    private static bool IsFundamentalMetric(StrategyBuilderDiscoveryMetric metric) =>
        metric is StrategyBuilderDiscoveryMetric.ReportedFact or StrategyBuilderDiscoveryMetric.ReportedGrowth
            or StrategyBuilderDiscoveryMetric.ReportedRatio or StrategyBuilderDiscoveryMetric.EarningsYield;

    private static string? FactError(StrategyBuilderDiscoveryMetric metric, StrategyBuilderDiscoveryFact? fact)
    {
        if (fact is null)
            return "a reported fact needs the concept, unit and period it reads.";
        if (FactShapeError(fact) is { } shape)
            return shape;
        if (metric != StrategyBuilderDiscoveryMetric.ReportedRatio)
        {
            if (fact.Denominator is not null)
                return $"{metric} reads one reported concept; remove the denominator.";
        }
        else
        {
            if (fact.Denominator is not { } denominator)
                return "a reported ratio needs the denominator's concept, unit and period.";
            if (FactShapeError(denominator) is { } denominatorShape)
                return $"denominator: {denominatorShape}";
            if (denominator.Denominator is not null || denominator.MaxPeriodAgeDays is not null)
                return "a denominator cannot have its own denominator or maximum age: it is read for the numerator's period.";
            if (!denominator.Unit.Equals(fact.Unit, StringComparison.Ordinal))
                return $"the numerator is in {fact.Unit} and the denominator in {denominator.Unit}; a ratio needs one unit, and nothing is converted.";
            if (denominator.Period != fact.Period && (fact.Period == EdgarReportingPeriod.Instant || denominator.Period != EdgarReportingPeriod.Instant))
                return "the denominator must cover the same kind of period as the numerator, or be a balance at that period's end.";
        }

        if (metric == StrategyBuilderDiscoveryMetric.EarningsYield)
        {
            if (fact.Period != EdgarReportingPeriod.Annual || fact.Taxonomy.Trim() != "us-gaap"
                || !EarningsPerShareConcepts.Contains(fact.Concept, StringComparer.Ordinal))
                return $"an earnings yield reads annual us-gaap earnings per share: one of {string.Join(", ", EarningsPerShareConcepts)}.";
            if (PerShareCurrency(fact.Unit) is null)
                return "an earnings yield needs a per-share unit such as USD/shares.";
        }

        return null;
    }

    private static string? FactShapeError(StrategyBuilderDiscoveryFact fact)
    {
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
                MaxPeriodAgeDays = fact.MaxPeriodAgeDays ?? (fact.Period == EdgarReportingPeriod.Annual ? 456 : 200),
                Denominator = fact.Denominator is { } denominator ? denominator with { Taxonomy = denominator.Taxonomy.Trim() } : null
            };

    /// <summary>The currency of a <c>CCY/shares</c> unit, or null for any other unit.</summary>
    private static string? PerShareCurrency(string unit) =>
        unit.EndsWith(PerShare, StringComparison.Ordinal) && unit.Length == 3 + PerShare.Length && unit[..3].All(char.IsAsciiLetterUpper)
            ? unit[..3]
            : null;

    private static string FundamentalSubject(StrategyBuilderDiscoveryMetric metric, StrategyBuilderDiscoveryFact fact)
    {
        var shape = fact.Period switch
        {
            EdgarReportingPeriod.Annual => "annual",
            EdgarReportingPeriod.Quarterly => "quarterly",
            _ => "latest balance of"
        };
        var name = $"{shape} {ConceptName(fact)}";
        return metric switch
        {
            StrategyBuilderDiscoveryMetric.ReportedGrowth => $"Growth on a year earlier in reported {name} ({fact.Unit})",
            StrategyBuilderDiscoveryMetric.ReportedRatio =>
                $"Reported {name} over {(fact.Period != EdgarReportingPeriod.Instant && fact.Denominator!.Period == EdgarReportingPeriod.Instant ? "period-end " : "")}{ConceptName(fact.Denominator!)} ({fact.Unit})",
            StrategyBuilderDiscoveryMetric.EarningsYield => $"Earnings yield: reported {name} ({fact.Unit}) over the latest as-traded close",
            _ => $"Reported {name} ({fact.Unit})"
        };
    }

    private static string ConceptName(StrategyBuilderDiscoveryFact fact) => $"{fact.Taxonomy.Trim()}:{fact.Concept}";

    private static IEnumerable<string> FundamentalLimitations(IReadOnlySet<StrategyBuilderDiscoveryMetric> used)
    {
        if (used.Contains(StrategyBuilderDiscoveryMetric.ReportedGrowth))
        {
            yield return "Reported growth compares the latest period with the one that ended a year earlier, as most recently filed before the screen date, so a restated prior year is read as restated; each value says so. It has no value from a zero or negative base, and is not adjusted for acquisitions or disposals.";
        }

        if (used.Contains(StrategyBuilderDiscoveryMetric.ReportedRatio))
        {
            yield return "Reported ratios divide two concepts exactly as named. Filers may tag the same line with different concepts, so an issuer without the named concept is unavailable rather than read from another one. A quarterly flow over a balance is not annualised.";
        }

        if (used.Contains(StrategyBuilderDiscoveryMetric.EarningsYield))
        {
            yield return "The earnings yield is last fiscal year's reported earnings per share over the latest close, not a forecast. It is given only for one listed common share class of a 10-K filer, in one currency, with no recorded share-changing corporate action since the fiscal year ended. A split missing from the Security Master would go undetected, and a security wrongly recorded as common stock would be read as such.";
        }
    }

    /// <summary>
    /// Each fundamental term's value for one candidate, read from its issuer's retained EDGAR
    /// research dataset as of the screen date. A missing link, dataset, filing or value leaves the
    /// term unavailable with the reason; nothing is defaulted.
    /// </summary>
    private async Task<IReadOnlyDictionary<MetricKey, StrategyBuilderDiscoveryMetricValue>> ReportedAsync(
        StrategyBuilderInstrumentCard? card, History history, DateOnly asOf, int staleAfterDays, IReadOnlyList<MetricKey> keys, CancellationToken ct)
    {
        var source = await _facts.LoadAsync(card?.SecurityId, asOf, ct).ConfigureAwait(false);
        var values = new Dictionary<MetricKey, StrategyBuilderDiscoveryMetricValue>();
        foreach (var key in keys)
        {
            var fact = key.Fact!;
            if (source.Dataset is not { } dataset)
            {
                values[key] = MissingFundamental(key, source.Problem ?? "No reported facts are available.");
                continue;
            }

            var latest = EdgarFundamentalSelection.SelectLatest(dataset, fact.Taxonomy, fact.Concept, fact.Unit, fact.Period, asOf);
            if (Read(dataset, latest, out var amount, out var evidence) is { } problem)
            {
                values[key] = MissingFundamental(key, problem, evidence);
                continue;
            }

            var age = asOf.DayNumber - evidence!.PeriodEnd.DayNumber;
            if (age > fact.MaxPeriodAgeDays)
            {
                values[key] = MissingFundamental(key,
                    $"The latest reported period filed before {asOf:yyyy-MM-dd} ended {evidence.PeriodEnd:yyyy-MM-dd}, {age} days earlier, more than the {fact.MaxPeriodAgeDays} allowed: the value is stale.",
                    evidence);
                continue;
            }

            values[key] = key.Metric switch
            {
                StrategyBuilderDiscoveryMetric.ReportedGrowth => Growth(key, dataset, latest, amount, evidence),
                StrategyBuilderDiscoveryMetric.ReportedRatio => Ratio(key, dataset, amount, evidence, asOf),
                StrategyBuilderDiscoveryMetric.EarningsYield =>
                    await EarningsYieldAsync(key, dataset, amount, evidence, card!, history, asOf, staleAfterDays, ct).ConfigureAwait(false),
                _ => new StrategyBuilderDiscoveryMetricValue(key.Metric, null, (double)amount, fact.Unit, ReportedBasis(evidence)) { Fact = fact, Reported = evidence }
            };
        }

        if (source.IssuerLink is { } link)
            foreach (var key in keys)
                values[key] = values[key] with { IssuerLink = link };
        return values;
    }

    private static StrategyBuilderDiscoveryMetricValue Growth(
        MetricKey key, EdgarResearchDataset dataset, EdgarFundamentalObservation latest, decimal amount, StrategyBuilderDiscoveryReportedEvidence evidence)
    {
        var fact = key.Fact!;
        var earlier = EdgarFundamentalSelection.SelectYearEarlier(dataset, latest, fact.Period);
        if (Read(dataset, earlier, out var before, out var beforeEvidence) is { } problem)
            return MissingFundamental(key, $"The year-earlier value cannot be read. {problem}", evidence);

        var sameFiling = beforeEvidence!.AccessionNumber == evidence.AccessionNumber;
        if (!sameFiling && fact.Unit.Contains("shares", StringComparison.OrdinalIgnoreCase))
        {
            return MissingFundamental(key,
                $"The latest value was read from filing {evidence.AccessionNumber} and the year-earlier one from {beforeEvidence.AccessionNumber}. A split between them would put {fact.Unit} amounts on different share bases, so they are not compared.",
                evidence);
        }

        if (before <= 0m)
            return MissingFundamental(key, $"The year-earlier value is {Amount(before)} {fact.Unit}; growth from a zero or negative base has no meaning.", evidence);

        var original = dataset.Facts
            .Where(f => f.Taxonomy == fact.Taxonomy && f.Concept == fact.Concept && f.Unit == fact.Unit
                && f.StartDate == beforeEvidence.PeriodStart && f.EndDate == beforeEvidence.PeriodEnd
                && f.FiledDate < beforeEvidence.FiledDate && f.NumericValue is not null)
            .MinBy(f => (f.FiledDate, f.AccessionNumber));
        var restated = original is { NumericValue: { } first } && first != before
            ? $"; restated from {Amount(first)} first filed {original.FiledDate:yyyy-MM-dd}"
            : "";
        var basis = $"Calculated: {Amount(amount)} against {Amount(before)} {fact.Unit} a year earlier{restated}. Latest: {ReportedBasis(evidence)}. Year earlier: "
            + (sameFiling ? $"the period to {beforeEvidence.PeriodEnd:yyyy-MM-dd} in the same filing" : $"{ReportedBasis(beforeEvidence)}; the two filings may present the line differently");
        return Calculated(key, Quotient(amount, before, less: 1m), basis, evidence,
            new("Latest", ConceptName(fact), (double)amount, fact.Unit, evidence.PeriodEnd, evidence),
            new("Year earlier", ConceptName(fact), (double)before, fact.Unit, beforeEvidence.PeriodEnd, beforeEvidence));
    }

    private static StrategyBuilderDiscoveryMetricValue Ratio(
        MetricKey key, EdgarResearchDataset dataset, decimal amount, StrategyBuilderDiscoveryReportedEvidence evidence, DateOnly asOf)
    {
        var fact = key.Fact!;
        var below = fact.Denominator!;
        if (below.Period == fact.Period)
        {
            // When the denominator already has a later period, the numerator for it is missing: the
            // ratio of the older period must not stand in for the latest one.
            var newest = EdgarFundamentalSelection.SelectLatest(dataset, below.Taxonomy, below.Concept, below.Unit, below.Period, asOf);
            if (newest.Status != EdgarFundamentalStatus.NoAdmissibleFiling && newest.Request.EndDate > evidence.PeriodEnd && newest.Request.EndDate < asOf)
            {
                return MissingFundamental(key,
                    $"{ConceptName(below)} was reported to {newest.Request.EndDate:yyyy-MM-dd}, but {ConceptName(fact)} only to {evidence.PeriodEnd:yyyy-MM-dd}; the older period's ratio is not used for the latest one.",
                    evidence);
            }
        }

        var start = below.Period == EdgarReportingPeriod.Instant ? null : evidence.PeriodStart;
        var observation = EdgarFundamentalSelection.Select(dataset, new EdgarFundamentalRequest(below.Taxonomy, below.Concept, below.Unit, start, evidence.PeriodEnd, asOf));
        if (Read(dataset, observation, out var divisor, out var divisorEvidence) is { } problem)
            return MissingFundamental(key, $"{ConceptName(below)} for the same period cannot be read. {problem}", evidence);
        if (divisor <= 0m)
            return MissingFundamental(key, $"{ConceptName(below)} is {Amount(divisor)} {below.Unit}; a ratio to a zero or negative amount has no meaning.", evidence);

        var basis = $"Calculated: {Amount(amount)} over {Amount(divisor)} {fact.Unit}. Numerator: {ReportedBasis(evidence)}. Denominator: "
            + (divisorEvidence!.AccessionNumber == evidence.AccessionNumber ? "the same filing" : ReportedBasis(divisorEvidence));
        return Calculated(key, Quotient(amount, divisor, less: 0m), basis, evidence,
            new("Numerator", ConceptName(fact), (double)amount, fact.Unit, evidence.PeriodEnd, evidence),
            new("Denominator", ConceptName(below), (double)divisor, below.Unit, divisorEvidence.PeriodEnd, divisorEvidence));
    }

    private async Task<StrategyBuilderDiscoveryMetricValue> EarningsYieldAsync(
        MetricKey key, EdgarResearchDataset dataset, decimal perShare, StrategyBuilderDiscoveryReportedEvidence evidence,
        StrategyBuilderInstrumentCard card, History history, DateOnly asOf, int staleAfterDays, CancellationToken ct)
    {
        var fact = key.Fact!;
        StrategyBuilderDiscoveryMetricValue Missing(string reason) => MissingFundamental(key, reason, evidence);

        if (history.Bars.Count == 0)
            return Missing(history.Quality.Findings.FirstOrDefault() ?? "No stored bars up to the screen date.");
        if (history.PriceProblem is { } priceProblem)
            return Missing(priceProblem);
        var last = history.Bars[^1];
        var days = asOf.DayNumber - last.Date.DayNumber;
        if (days > staleAfterDays)
            return Missing($"The latest bar ({last.Date:yyyy-MM-dd}) is {days} days before {asOf:yyyy-MM-dd}, more than the {staleAfterDays} allowed: its price is stale.");
        if (last.Close <= 0d)
            return Missing("The latest close is not positive.");

        var currency = PerShareCurrency(fact.Unit)!;
        if (card.Currency is not { } traded)
            return Missing($"The trading currency is not known, so earnings in {currency} cannot be set against the price.");
        if (!traded.Equals(currency, StringComparison.OrdinalIgnoreCase))
            return Missing($"It trades in {traded.ToUpperInvariant()} and earnings are reported in {currency}; nothing is converted.");
        if (evidence.Form is not { } form || !form.StartsWith("10-K", StringComparison.Ordinal))
            return Missing($"Earnings were read from {evidence.Form ?? "an unnamed form"}, not a 10-K: a foreign issuer's listed security may be a depositary receipt for a different number of shares.");
        if (await ShareClassProblemAsync(dataset, card, asOf, ct).ConfigureAwait(false) is { } classProblem)
            return Missing(classProblem);

        // A 10-K filed after a split should already restate earnings per share, but the filing does not
        // say so in a form that can be checked, so any such action since the year end blocks the yield.
        var changed = card.ShareBasisActions.Where(action => action.ExDate > evidence.PeriodEnd && action.ExDate <= asOf).ToArray();
        if (changed.Length > 0)
        {
            return Missing(
                $"{string.Join(", ", changed.Select(action => $"{action.Type} on {action.ExDate:yyyy-MM-dd}"))} is recorded after the fiscal year ended {evidence.PeriodEnd:yyyy-MM-dd}, so reported earnings per share may not be on the share basis of the latest price.");
        }

        var source = string.Join(", ", history.Quality.Sources);
        var close = last.Close.ToString("0.####", CultureInfo.InvariantCulture);
        var basis = $"Calculated: {Amount(perShare)} {fact.Unit} over the {last.Date:yyyy-MM-dd} as-traded close of {close} {currency} ({source}). Earnings: {ReportedBasis(evidence)}";
        return Calculated(key, (double)perShare / last.Close, basis, evidence,
            new("Earnings per share", ConceptName(fact), (double)perShare, fact.Unit, evidence.PeriodEnd, evidence),
            new("Price", $"As-traded close ({source})", last.Close, currency, last.Date));
    }

    /// <summary>
    /// Why reported per-share earnings cannot be taken to belong to this security, or null. The filer's
    /// own list of listed tickers must name it and no other common share: undimensioned per-share facts
    /// do not say which class they describe.
    /// </summary>
    private async Task<string?> ShareClassProblemAsync(EdgarResearchDataset dataset, StrategyBuilderInstrumentCard card, DateOnly asOf, CancellationToken ct)
    {
        if (!IsCommonShare(card))
            return $"The Security Master records it as {card.Classification ?? "unclassified"} {card.AssetClass}, not common stock, so issuer earnings per share are not its own.";

        var tickers = dataset.Filer.Tickers;
        if (tickers.Count == 0)
            return "The issuer's EDGAR record lists no tickers, so its share classes cannot be confirmed.";

        // The list is current when retrieved, so its tickers are resolved on that date, not the screen date.
        var retrieved = DateOnly.FromDateTime(dataset.Filer.RetrievedAtUtc.UtcDateTime);
        var listed = false;
        foreach (var ticker in tickers)
        {
            // EDGAR writes a share class with a dash (BRK-B); the Security Master may use a dot.
            var other = await ResolveAsync(ticker, retrieved, ct).ConfigureAwait(false)
                ?? (ticker.Contains('-') ? await ResolveAsync(ticker.Replace('-', '.'), retrieved, ct).ConfigureAwait(false) : null);
            if (other?.SecurityId == card.SecurityId)
                listed = true;
            else if (other is null)
                return $"The issuer also lists {ticker}, which the Security Master does not identify; it may be another common share class.";
            else if (IsCommonShare(other))
                return $"The issuer also lists {ticker}, another common share: reported earnings per share do not say which class they describe.";
        }

        return listed ? null : $"The issuer's EDGAR record lists {string.Join(", ", tickers)}, none of which is this security.";
    }

    private static bool IsCommonShare(StrategyBuilderInstrumentCard card) =>
        "Equity".Equals(card.AssetClass, StringComparison.OrdinalIgnoreCase) && "Common".Equals(card.Classification, StringComparison.OrdinalIgnoreCase);

    private static StrategyBuilderDiscoveryMetricValue Calculated(
        MetricKey key, double value, string basis, StrategyBuilderDiscoveryReportedEvidence evidence, params StrategyBuilderDiscoveryInput[] inputs) =>
        new(key.Metric, null, value, "fraction", basis) { Fact = key.Fact, Reported = evidence, Inputs = inputs };

    private static StrategyBuilderDiscoveryMetricValue MissingFundamental(
        MetricKey key, string reason, StrategyBuilderDiscoveryReportedEvidence? evidence = null) =>
        new(key.Metric, null, null, key.Metric == StrategyBuilderDiscoveryMetric.ReportedFact ? key.Fact!.Unit : "fraction", Unavailable: reason)
        {
            Fact = key.Fact,
            Reported = evidence
        };

    /// <summary>The amount and filing of an available observation; otherwise why there is none.</summary>
    private static string? Read(
        EdgarResearchDataset dataset, EdgarFundamentalObservation observation, out decimal amount, out StrategyBuilderDiscoveryReportedEvidence? evidence)
    {
        amount = 0m;
        evidence = observation.Fact is { EndDate: { } end } read
            ? new StrategyBuilderDiscoveryReportedEvidence(dataset.Filer.Cik, dataset.DatasetId, read.Form, read.AccessionNumber,
                read.FiledDate, read.StartDate, end, read.FiscalYear, read.FiscalPeriod)
            : null;
        if (observation.Status == EdgarFundamentalStatus.Available && evidence is not null && observation.Fact?.NumericValue is { } number)
        {
            amount = number;
            return null;
        }

        var words = observation.Status switch
        {
            EdgarFundamentalStatus.IncompleteCoverage => "Filing coverage is incomplete",
            EdgarFundamentalStatus.NoAdmissibleFiling => "Not reported before the screen date",
            EdgarFundamentalStatus.MissingValue => "Reported without a numeric value",
            EdgarFundamentalStatus.ConflictingEvidence => "Conflicting filings",
            _ => "Cannot be read"
        };
        return $"{words}: {observation.Detail}";
    }

    private static string ReportedBasis(StrategyBuilderDiscoveryReportedEvidence evidence)
    {
        var period = evidence.PeriodStart is { } start
            ? $"the period {start:yyyy-MM-dd} to {evidence.PeriodEnd:yyyy-MM-dd}"
            : $"the balance at {evidence.PeriodEnd:yyyy-MM-dd}";
        return $"Reported by CIK {evidence.Cik} in {evidence.Form ?? "a filing"} {evidence.AccessionNumber} filed {evidence.FiledDate:yyyy-MM-dd} for {period} (EDGAR dataset {Short(evidence.DatasetId)})";

        static string Short(string id) => id.Length > 12 ? id[..12] : id;
    }

    /// <summary>Exact decimal division, so a threshold is compared with the true quotient; in floating point only when it would overflow.</summary>
    private static double Quotient(decimal amount, decimal divisor, decimal less)
    {
        try
        {
            return (double)(amount / divisor - less);
        }
        catch (OverflowException)
        {
            return (double)amount / (double)divisor - (double)less;
        }
    }

    private static string Amount(decimal value) => value.ToString("#,0.######", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ //
    //  Comparison                                                          //
    // ------------------------------------------------------------------ //

    private static string? CompareFundamentalsError(StrategyBuilderDiscoveryCompareRequest request)
    {
        var terms = request.Fundamentals ?? [];
        if (terms.Count > MaxComparedFundamentals)
            return $"At most {MaxComparedFundamentals} fundamental metrics.";
        if (request.StaleAfterDays is < 0 or > 366)
            return "Stale-after days must be between 0 and 366.";
        for (var i = 0; i < terms.Count; i++)
        {
            var where = $"Fundamental metric {i + 1}";
            if (terms[i] is not { } term || !Enum.IsDefined(term.Metric) || !IsFundamentalMetric(term.Metric))
                return $"{where} must be a reported fact, or growth, a ratio or an earnings yield calculated from reported facts.";
            if (FactError(term.Metric, term.Fact) is { } error)
                return $"{where}: {error}";
            if (request.PriceBasis == StrategyBuilderDiscoveryPriceBasis.Adjusted && IsLevelMetric(term.Metric))
                return $"{where}: {term.Metric} reads a price level; compare it on as-traded prices.";
        }

        return null;
    }

    /// <summary>Each candidate's requested fundamental metrics, in request order; null when none were asked for.</summary>
    private async Task<IReadOnlyList<StrategyBuilderDiscoveryMetricValue>[]?> CompareFundamentalsAsync(
        StrategyBuilderDiscoveryCompareRequest request, IReadOnlyList<(string Symbol, StrategyBuilderInstrumentCard? Card, History History)> loaded, DateOnly asOf, CancellationToken ct)
    {
        if (request.Fundamentals is not { Count: > 0 } terms)
            return null;
        var keys = terms.Select(term => Key(term.Metric, 1, null, term.Fact)).Distinct().ToArray();
        var values = new IReadOnlyList<StrategyBuilderDiscoveryMetricValue>[loaded.Count];
        for (var i = 0; i < loaded.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await ReportedAsync(loaded[i].Card, loaded[i].History, asOf, request.StaleAfterDays, keys, ct).ConfigureAwait(false);
            values[i] = [.. keys.Select(key => read[key])];
        }

        return values;
    }

    /// <summary>Says which metrics compare fiscal periods that ended on different dates.</summary>
    private static IEnumerable<string> FundamentalPeriodWarnings(IReadOnlyList<string> symbols, IReadOnlyList<StrategyBuilderDiscoveryMetricValue>[]? fundamentals)
    {
        if (fundamentals is null)
            yield break;
        for (var term = 0; term < fundamentals[0].Count; term++)
        {
            var read = symbols.Select((symbol, i) => (symbol, Value: fundamentals[i][term])).Where(item => item.Value is { Value: not null, Reported: not null }).ToArray();
            if (read.Select(item => item.Value.Reported!.PeriodEnd).Distinct().Count() > 1)
            {
                yield return $"{FundamentalSubject(read[0].Value.Metric, read[0].Value.Fact!)}: the candidates' latest periods end on different dates ({string.Join(", ", read.Select(item => $"{item.symbol} {item.Value.Reported!.PeriodEnd:yyyy-MM-dd}"))}).";
            }
        }
    }
}
