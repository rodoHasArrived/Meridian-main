using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// A screening metric. Every metric is calculated by Meridian from stored daily bars, except
/// <see cref="TrailingDividendYield"/>, which divides confirmed Security Master distributions by
/// the stored close, and the fundamental metrics, which read an issuer's reported XBRL values from
/// retained EDGAR filings: <see cref="ReportedFact"/> as reported, and <see cref="ReportedGrowth"/>,
/// <see cref="ReportedRatio"/> and <see cref="EarningsYield"/> calculated from them.
/// </summary>
public enum StrategyBuilderDiscoveryMetric
{
    /// <summary>Close-to-close price return over the window, as a fraction. Not a total return on as-traded prices.</summary>
    TotalReturn,

    /// <summary>Sample standard deviation of daily simple returns over the window, times √252, as a fraction.</summary>
    AnnualizedVolatility,

    /// <summary>Worst peak-to-trough fall of the close within the window, as a fraction (0 or negative).</summary>
    MaxDrawdown,

    /// <summary>Latest close against the highest close in the window, as a fraction (0 or negative).</summary>
    DistanceFromHigh,

    /// <summary>Median of close times volume over the window, in the instrument's trading currency.</summary>
    MedianDollarVolume,

    /// <summary>Share of the window's stored bars that printed volume.</summary>
    TradedDayShare,

    /// <summary>Latest close, in the instrument's trading currency.</summary>
    LastClose,

    /// <summary>
    /// Confirmed cash distributions with an ex-date in the year to the as-of date, over the latest
    /// as-traded close, as a fraction.
    /// </summary>
    TrailingDividendYield,

    /// <summary>
    /// A value the issuer reported in an EDGAR filing made before the screen date, in the unit it
    /// was reported in: the latest period of the requested shape, named by the criterion's
    /// <see cref="StrategyBuilderDiscoveryCriterion.Fact"/>. Reported, not calculated.
    /// </summary>
    ReportedFact,

    /// <summary>
    /// The latest reported value over the value for the period that ended a year earlier, less one,
    /// as a fraction. Unavailable when the year-earlier value is zero or negative.
    /// </summary>
    ReportedGrowth,

    /// <summary>
    /// One reported value over another in the same unit for the same period (or, for a flow over a
    /// balance, the balance at the period's end), as a fraction: a net margin, for example.
    /// Unavailable when the denominator is zero or negative.
    /// </summary>
    ReportedRatio,

    /// <summary>
    /// Annual earnings per share reported in a 10-K over the latest as-traded close, as a fraction.
    /// Unavailable unless the share class, currency and share basis of the two can be matched.
    /// </summary>
    EarningsYield
}

/// <summary>
/// Which reported value a fundamental term (<see cref="StrategyBuilderDiscoveryMetric.ReportedFact"/>,
/// growth, ratio or earnings yield) reads. No
/// concept, unit or period shape is substituted for another, and no currency is converted.
/// </summary>
/// <param name="Concept">XBRL concept, for example <c>NetIncomeLoss</c>.</param>
/// <param name="Unit">Reported unit, for example <c>USD</c> or <c>USD/shares</c>. The threshold is in this unit.</param>
/// <param name="Period">Fiscal year, fiscal quarter, or a balance at one date.</param>
/// <param name="Taxonomy">XBRL taxonomy: <c>us-gaap</c>, <c>ifrs-full</c> or <c>dei</c>.</param>
/// <param name="MaxPeriodAgeDays">
/// Calendar days the latest admissible period may have ended before the screen date; older values
/// are treated as unavailable. 456 for annual periods and 200 otherwise when omitted.
/// </param>
/// <param name="Denominator">
/// The value divided by, required for <see cref="StrategyBuilderDiscoveryMetric.ReportedRatio"/> and
/// not allowed otherwise. It has the same unit, and the same period shape or a period-end balance.
/// </param>
public sealed record StrategyBuilderDiscoveryFact(
    string Concept,
    string Unit,
    Meridian.Contracts.SecurityMaster.EdgarReportingPeriod Period = Meridian.Contracts.SecurityMaster.EdgarReportingPeriod.Annual,
    string Taxonomy = "us-gaap",
    int? MaxPeriodAgeDays = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StrategyBuilderDiscoveryFact? Denominator = null);

/// <summary>One amount a calculated fundamental metric was worked out from.</summary>
/// <param name="Role">Its place in the calculation, for example <c>Year earlier</c> or <c>Denominator</c>.</param>
/// <param name="Name">The reported concept, or the price read.</param>
/// <param name="Value">The amount.</param>
/// <param name="Unit">Its unit.</param>
/// <param name="Date">Period end, balance date or price date.</param>
/// <param name="Reported">The filing it was read from; null for a price.</param>
public sealed record StrategyBuilderDiscoveryInput(
    string Role,
    string Name,
    double Value,
    string Unit,
    DateOnly Date,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StrategyBuilderDiscoveryReportedEvidence? Reported = null);

/// <summary>The filing a reported value was read from.</summary>
/// <param name="Cik">The issuer's SEC Central Index Key.</param>
/// <param name="DatasetId">The content-addressed EDGAR research dataset read.</param>
/// <param name="Form">Filing form, for example <c>10-K</c> or <c>10-K/A</c>.</param>
/// <param name="AccessionNumber">Filing accession number.</param>
/// <param name="FiledDate">Date the filing was made; always before the screen date.</param>
/// <param name="PeriodStart">First day of the reported period; null for a balance at one date.</param>
/// <param name="PeriodEnd">Last day of the reported period, or the balance date.</param>
/// <param name="FiscalYear">Fiscal year the filer assigned.</param>
/// <param name="FiscalPeriod">Fiscal period the filer assigned, for example <c>FY</c> or <c>Q2</c>.</param>
public sealed record StrategyBuilderDiscoveryReportedEvidence(
    string Cik,
    string DatasetId,
    string? Form,
    string? AccessionNumber,
    DateOnly? FiledDate,
    DateOnly? PeriodStart,
    DateOnly PeriodEnd,
    int? FiscalYear,
    string? FiscalPeriod);

/// <summary>Which prices a screen reads.</summary>
public enum StrategyBuilderDiscoveryPriceBasis
{
    /// <summary>Bars declared raw (as traded). Price levels are what traded on the day; returns ignore splits and dividends.</summary>
    AsTraded,

    /// <summary>
    /// Bars declared fully adjusted for splits and dividends. Returns are comparable across corporate
    /// actions, but price levels were set by later actions, so level and yield metrics are not offered.
    /// </summary>
    Adjusted
}

/// <summary>How a criterion compares a metric with its threshold.</summary>
public enum StrategyBuilderDiscoveryComparison
{
    /// <summary>The value is at least the threshold.</summary>
    AtLeast,

    /// <summary>The value is at most the threshold.</summary>
    AtMost,

    /// <summary>The value is between the threshold and the upper threshold, inclusive.</summary>
    Between
}

/// <summary>What a screen does with a candidate whose criterion could not be evaluated.</summary>
public enum StrategyBuilderDiscoveryMissingPolicy
{
    /// <summary>The candidate is listed as incomplete and left out of the shortlist.</summary>
    Exclude,

    /// <summary>The candidate joins the shortlist, marked unverified for each criterion that could not be evaluated.</summary>
    KeepAsUnverified
}

/// <summary>Which end of a ranking metric is preferred.</summary>
public enum StrategyBuilderDiscoveryDirection
{
    /// <summary>Larger values rank higher.</summary>
    HigherIsBetter,

    /// <summary>Smaller values rank higher.</summary>
    LowerIsBetter
}

/// <summary>Where a candidate stands against the criteria.</summary>
public enum StrategyBuilderDiscoveryStatus
{
    /// <summary>Every criterion was evaluated and met.</summary>
    Qualifies,

    /// <summary>No criterion failed, but at least one could not be evaluated.</summary>
    Incomplete,

    /// <summary>At least one criterion was evaluated and not met.</summary>
    Fails,

    /// <summary>No usable stored bars: nothing could be evaluated.</summary>
    NoData
}

/// <summary>Outcome of one criterion for one candidate.</summary>
public enum StrategyBuilderDiscoveryOutcome
{
    /// <summary>Evaluated and met.</summary>
    Met,

    /// <summary>Evaluated and not met.</summary>
    NotMet,

    /// <summary>The metric is unavailable, so the criterion could not be evaluated.</summary>
    Unknown
}

/// <summary>How an instrument's symbol resolved to a canonical security.</summary>
public enum StrategyBuilderDiscoveryIdentity
{
    /// <summary>Resolved to one Security Master security as of the screen date.</summary>
    Resolved,

    /// <summary>The Security Master knows no security carrying the symbol on that date.</summary>
    NotFound,

    /// <summary>No Security Master is configured: the candidate is identified by its symbol only.</summary>
    Unavailable
}

/// <summary>One screening criterion.</summary>
/// <param name="Metric">The metric compared.</param>
/// <param name="Comparison">How it is compared.</param>
/// <param name="Value">The threshold, or the lower threshold for <see cref="StrategyBuilderDiscoveryComparison.Between"/>.</param>
/// <param name="UpperValue">The upper threshold for <see cref="StrategyBuilderDiscoveryComparison.Between"/>.</param>
/// <param name="Window">Stored bars the metric looks back over; ignored by metrics that read one day.</param>
/// <param name="Currency">Currency of the threshold, required for currency-denominated metrics; other currencies are not converted.</param>
/// <param name="Fact">The reported value read, required for fundamental metrics and not allowed otherwise.</param>
public sealed record StrategyBuilderDiscoveryCriterion(
    StrategyBuilderDiscoveryMetric Metric,
    StrategyBuilderDiscoveryComparison Comparison,
    double Value,
    double? UpperValue = null,
    int Window = 252,
    string? Currency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StrategyBuilderDiscoveryFact? Fact = null);

/// <summary>One term of a user-configured ranking.</summary>
/// <param name="Metric">The metric ranked on.</param>
/// <param name="Direction">Which end is preferred.</param>
/// <param name="Weight">Relative weight; the weights are normalised to sum to one.</param>
/// <param name="Window">Stored bars the metric looks back over.</param>
/// <param name="Currency">Currency, required for currency-denominated metrics.</param>
/// <param name="Fact">The reported value read, required for fundamental metrics and not allowed otherwise.</param>
public sealed record StrategyBuilderDiscoveryRankTerm(
    StrategyBuilderDiscoveryMetric Metric,
    StrategyBuilderDiscoveryDirection Direction = StrategyBuilderDiscoveryDirection.HigherIsBetter,
    double Weight = 1d,
    int Window = 252,
    string? Currency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StrategyBuilderDiscoveryFact? Fact = null);

/// <summary>
/// Investment restrictions to check candidates against. A candidate that breaks one is flagged and
/// kept off the shortlist; nothing is traded, ordered or changed in any portfolio.
/// </summary>
/// <param name="PermittedCurrencies">Trading currencies allowed; empty allows any.</param>
/// <param name="PermittedAssetClasses">Security Master asset classes allowed; empty allows any.</param>
/// <param name="ExcludedIssuers">Issuer names not allowed, for example because exposure is already at its limit.</param>
/// <param name="ExcludedSymbols">Symbols not allowed, for example because they are already held.</param>
public sealed record StrategyBuilderDiscoveryRestrictions(
    IReadOnlyList<string>? PermittedCurrencies = null,
    IReadOnlyList<string>? PermittedAssetClasses = null,
    IReadOnlyList<string>? ExcludedIssuers = null,
    IReadOnlyList<string>? ExcludedSymbols = null);

/// <summary>Asks which stored instruments meet a set of criteria as of a date, and how they rank.</summary>
/// <param name="Symbols">Symbols to screen.</param>
/// <param name="AllStoredSymbols">Screen every symbol with stored daily bars in the year to the as-of date, when no symbols are listed.</param>
/// <param name="AsOf">Date to screen as of; no bar after it is read. Today when omitted.</param>
/// <param name="PriceBasis">Which declared price basis to read. Bars of another or an undeclared basis are never substituted.</param>
/// <param name="BarSource">The one source to read bars from; required when an instrument's bars come from more than one.</param>
/// <param name="Criteria">Criteria every shortlisted candidate meets.</param>
/// <param name="Ranking">How shortlisted candidates are ordered; by symbol when empty.</param>
/// <param name="MissingData">What an unevaluable criterion does to a candidate.</param>
/// <param name="Restrictions">Investment restrictions to flag.</param>
/// <param name="StaleAfterDays">Calendar days the latest bar may precede the as-of date before the instrument's prices are treated as stale.</param>
public sealed record StrategyBuilderDiscoveryRequest(
    IReadOnlyList<string>? Symbols = null,
    bool AllStoredSymbols = false,
    DateOnly? AsOf = null,
    StrategyBuilderDiscoveryPriceBasis PriceBasis = StrategyBuilderDiscoveryPriceBasis.AsTraded,
    string? BarSource = null,
    IReadOnlyList<StrategyBuilderDiscoveryCriterion>? Criteria = null,
    IReadOnlyList<StrategyBuilderDiscoveryRankTerm>? Ranking = null,
    StrategyBuilderDiscoveryMissingPolicy MissingData = StrategyBuilderDiscoveryMissingPolicy.Exclude,
    StrategyBuilderDiscoveryRestrictions? Restrictions = null,
    int StaleAfterDays = 5);

/// <summary>One metric's value for one candidate.</summary>
/// <param name="Metric">The metric.</param>
/// <param name="Window">Bars it looked back over; null for single-day metrics.</param>
/// <param name="Value">The value; null when unavailable.</param>
/// <param name="Unit">What the value is in: <c>fraction</c>, or a currency code.</param>
/// <param name="Basis">How it was obtained, e.g. "Calculated from 253 raw closes from csv-import through 2016-04-08".</param>
/// <param name="Unavailable">Why there is no value.</param>
public sealed record StrategyBuilderDiscoveryMetricValue(
    StrategyBuilderDiscoveryMetric Metric,
    int? Window,
    double? Value,
    string Unit,
    string? Basis = null,
    string? Unavailable = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.EntityMaster.SecurityIssuerLinkDto? IssuerLink { get; init; }

    /// <summary>The reported value read, for fundamental metrics.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderDiscoveryFact? Fact { get; init; }

    /// <summary>The filing the value was read from, when one was admitted; for a calculated fundamental metric, the filing of its latest period.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrategyBuilderDiscoveryReportedEvidence? Reported { get; init; }

    /// <summary>The amounts a calculated fundamental metric was worked out from.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderDiscoveryInput>? Inputs { get; init; }
}

/// <summary>One criterion's outcome for one candidate.</summary>
/// <param name="Criterion">Position of the criterion in the request.</param>
/// <param name="Description">The criterion in words.</param>
/// <param name="Outcome">Met, not met, or unknown.</param>
/// <param name="Value">The value compared; null when unknown.</param>
/// <param name="Reason">Why it is unknown.</param>
public sealed record StrategyBuilderDiscoveryCriterionResult(
    int Criterion,
    string Description,
    StrategyBuilderDiscoveryOutcome Outcome,
    double? Value = null,
    string? Reason = null)
{
    /// <summary>Where the compared value came from, for reported values: the filing read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Evidence { get; init; }
}

/// <summary>What one ranking term contributed to a candidate's score.</summary>
/// <param name="Description">The term in words.</param>
/// <param name="Value">The candidate's value.</param>
/// <param name="Percentile">Where the value falls among the ranked candidates, 0 (worst) to 1 (best).</param>
/// <param name="Weight">The term's normalised weight.</param>
/// <param name="Points">Weight times percentile: the term's share of the score.</param>
public sealed record StrategyBuilderDiscoveryContribution(
    string Description,
    double Value,
    double Percentile,
    double Weight,
    double Points);

/// <summary>A candidate's place in the user-configured ranking.</summary>
/// <param name="Position">1 for the highest score; null when unranked.</param>
/// <param name="Score">Sum of the contributions, 0 to 1; null when unranked.</param>
/// <param name="Contributions">What each term contributed.</param>
/// <param name="Unranked">Why the candidate has no place.</param>
public sealed record StrategyBuilderDiscoveryRank(
    int? Position,
    double? Score,
    IReadOnlyList<StrategyBuilderDiscoveryContribution> Contributions,
    string? Unranked = null);

/// <summary>The stored history behind a candidate's metrics.</summary>
/// <param name="FirstBar">Earliest bar read.</param>
/// <param name="LastBar">Latest bar read, on or before the as-of date.</param>
/// <param name="Bars">Bars read.</param>
/// <param name="DaysStale">Calendar days from the latest bar to the as-of date.</param>
/// <param name="Sources">Sources of the bars stored up to the as-of date.</param>
/// <param name="PriceBases">Declared price bases of those bars.</param>
/// <param name="RevisedSessions">Sessions stored more than once by the same source; the latest record was read.</param>
/// <param name="Findings">Conditions that made some or all metrics unavailable, or that limit them.</param>
public sealed record StrategyBuilderDiscoveryDataQuality(
    DateOnly? FirstBar,
    DateOnly? LastBar,
    int Bars,
    int? DaysStale,
    IReadOnlyList<string> Sources,
    IReadOnlyList<HistoricalPriceBasis> PriceBases,
    int RevisedSessions,
    IReadOnlyList<string> Findings);

/// <summary>One screened instrument.</summary>
/// <param name="Symbol">Symbol screened.</param>
/// <param name="IdentityKey">Canonical identity: the Security Master id, or <c>ticker:SYMBOL</c> when none resolved.</param>
/// <param name="Identity">How the symbol resolved.</param>
/// <param name="Status">Where it stands against the criteria.</param>
/// <param name="Shortlisted">True when it is in the shortlist.</param>
/// <param name="Metrics">Every metric the criteria and ranking use.</param>
/// <param name="Criteria">Each criterion's outcome, in request order.</param>
/// <param name="Restrictions">Restrictions the candidate breaks; informational only.</param>
/// <param name="Rank">Its place in the ranking.</param>
/// <param name="Quality">The stored history behind the metrics.</param>
public sealed record StrategyBuilderDiscoveryRow(
    string Symbol,
    string IdentityKey,
    StrategyBuilderDiscoveryIdentity Identity,
    StrategyBuilderDiscoveryStatus Status,
    bool Shortlisted,
    IReadOnlyList<StrategyBuilderDiscoveryMetricValue> Metrics,
    IReadOnlyList<StrategyBuilderDiscoveryCriterionResult> Criteria,
    IReadOnlyList<string> Restrictions,
    StrategyBuilderDiscoveryRank Rank,
    StrategyBuilderDiscoveryDataQuality Quality)
{
    /// <summary>Security Master identifier.</summary>
    public Guid? SecurityId { get; init; }

    /// <summary>Recorded name.</summary>
    public string? Name { get; init; }

    /// <summary>Asset class.</summary>
    public string? AssetClass { get; init; }

    /// <summary>Trading currency.</summary>
    public string? Currency { get; init; }

    /// <summary>Issuer name.</summary>
    public string? Issuer { get; init; }
}

/// <summary>Result of a screen.</summary>
/// <param name="AsOf">Date screened as of.</param>
/// <param name="PriceBasis">Price basis read.</param>
/// <param name="BarSource">Source read, when one was chosen.</param>
/// <param name="MissingData">Policy applied to unevaluable criteria.</param>
/// <param name="CriteriaHash">Hash of the effective request, as-of date included, so a population can name exactly what selected it.</param>
/// <param name="Rows">Candidates: shortlisted by rank, then incomplete, failing, and without data.</param>
/// <param name="Shortlist">Identity keys of the shortlisted candidates, in rank order.</param>
/// <param name="Complete">False when some candidate could not be read; the rows say which.</param>
/// <param name="Warnings">Things to know when reading the result.</param>
/// <param name="Limitations">What the metrics cannot say.</param>
/// <param name="Error">Why the screen could not run.</param>
public sealed record StrategyBuilderDiscoveryResponse(
    DateOnly AsOf,
    StrategyBuilderDiscoveryPriceBasis PriceBasis,
    string? BarSource,
    StrategyBuilderDiscoveryMissingPolicy MissingData,
    string CriteriaHash,
    IReadOnlyList<StrategyBuilderDiscoveryRow>? Rows = null,
    IReadOnlyList<string>? Shortlist = null,
    bool Complete = false,
    IReadOnlyList<string>? Warnings = null,
    IReadOnlyList<string>? Limitations = null,
    string? Error = null);

/// <summary>Asks for a screen to be kept so it can be rerun.</summary>
/// <param name="Name">What to call it.</param>
/// <param name="Screen">The screen. Its date is not kept: each run chooses its own.</param>
public sealed record StrategyBuilderDiscoverySaveRequest(string? Name, StrategyBuilderDiscoveryRequest? Screen);

/// <summary>One candidate as a saved screen's run left it.</summary>
/// <param name="IdentityKey">Canonical identity.</param>
/// <param name="Symbol">Symbol screened.</param>
/// <param name="Status">Where it stood.</param>
/// <param name="Shortlisted">Whether it was shortlisted.</param>
/// <param name="Criteria">Each criterion's outcome.</param>
/// <param name="Restrictions">Restrictions it broke.</param>
public sealed record StrategyBuilderDiscoveryMemberState(
    string IdentityKey,
    string Symbol,
    StrategyBuilderDiscoveryStatus Status,
    bool Shortlisted,
    IReadOnlyList<StrategyBuilderDiscoveryCriterionResult> Criteria,
    IReadOnlyList<string>? Restrictions = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderDiscoveryMetricValue>? ReportedInputs { get; init; }
}

public sealed record StrategyBuilderDiscoveryInputChange(string IdentityKey, string Symbol,
    IReadOnlyList<StrategyBuilderDiscoveryMetricValue> Before, IReadOnlyList<StrategyBuilderDiscoveryMetricValue> After);

/// <summary>What a saved screen found the last time it ran.</summary>
public sealed record StrategyBuilderDiscoveryRunRecord(
    DateTimeOffset RanAt,
    DateOnly AsOf,
    string CriteriaHash,
    IReadOnlyList<StrategyBuilderDiscoveryMemberState> Members);

/// <summary>How a saved screen's run was started.</summary>
public enum StrategyBuilderDiscoveryRunTrigger
{
    /// <summary>A person reran it.</summary>
    Manual,

    /// <summary>The daily monitor reran it.</summary>
    Scheduled
}

/// <summary>
/// A saved screen's daily monitoring: who turned it on, and the tenant and company the scheduled
/// reruns record under. The monitor only reruns the screen and records what changed; it never
/// places, stages or authorises an order.
/// </summary>
public sealed record StrategyBuilderDiscoveryMonitor(
    string TenantId,
    string CompanyId,
    string EnabledBy,
    DateTimeOffset EnabledAt);

/// <summary>One run, or failed attempt, in a saved screen's history.</summary>
/// <param name="RanAt">When it ran.</param>
/// <param name="AsOf">Date it screened as of.</param>
/// <param name="Trigger">Who started it.</param>
/// <param name="CriteriaHash">Hash of the effective screen; null when it could not run.</param>
/// <param name="Shortlisted">How many candidates it shortlisted.</param>
/// <param name="Complete">False when some candidate could not be read, or the run failed.</param>
/// <param name="FirstRun">True for the first run, when there was nothing to compare with.</param>
/// <param name="Entered">Candidates that joined the shortlist, with why.</param>
/// <param name="Left">Candidates that left the shortlist, with why.</param>
/// <param name="Unresolved">Previously shortlisted candidates that could not be read: neither in nor out.</param>
/// <param name="Error">Why the run could not produce a result.</param>
public sealed record StrategyBuilderDiscoveryRunHistoryEntry(
    DateTimeOffset RanAt,
    DateOnly AsOf,
    StrategyBuilderDiscoveryRunTrigger Trigger,
    string? CriteriaHash,
    int Shortlisted,
    bool Complete,
    bool FirstRun,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Entered,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Left,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Unresolved,
    string? Error = null);

/// <summary>A screen kept for rerunning.</summary>
/// <param name="ScreenId">Identifier.</param>
/// <param name="Name">Name.</param>
/// <param name="SavedAt">When it was saved.</param>
/// <param name="SavedBy">Who saved it.</param>
/// <param name="Screen">The screen, without a date.</param>
/// <param name="LastRun">What the last complete-enough run left each candidate as.</param>
/// <param name="Monitor">Daily monitoring, when turned on.</param>
/// <param name="History">Recent runs and failed attempts, newest first, at most <c>StrategyBuilderDiscoveryStore.MaxHistory</c>.</param>
/// <param name="ReviewedThrough">Runs up to this time have been reviewed.</param>
/// <param name="ReviewedBy">Who reviewed them.</param>
public sealed record StrategyBuilderDiscoverySavedScreen(
    string ScreenId,
    string Name,
    DateTimeOffset SavedAt,
    string SavedBy,
    StrategyBuilderDiscoveryRequest Screen,
    StrategyBuilderDiscoveryRunRecord? LastRun = null,
    StrategyBuilderDiscoveryMonitor? Monitor = null,
    IReadOnlyList<StrategyBuilderDiscoveryRunHistoryEntry>? History = null,
    DateTimeOffset? ReviewedThrough = null,
    string? ReviewedBy = null);

/// <summary>Turns a saved screen's daily monitoring on or off.</summary>
public sealed record StrategyBuilderDiscoveryMonitorRequest(bool Enabled);

/// <summary>Marks a saved screen's runs as reviewed.</summary>
/// <param name="Through">The newest run the reviewer saw; runs after it stay unreviewed. The newest run when omitted.</param>
public sealed record StrategyBuilderDiscoveryReviewRequest(DateTimeOffset? Through = null);

/// <summary>Why a candidate joined or left the shortlist between two runs.</summary>
/// <param name="IdentityKey">Canonical identity.</param>
/// <param name="Symbol">Symbol.</param>
/// <param name="Explanation">Each criterion whose outcome changed, with the values before and after, or the change of status.</param>
public sealed record StrategyBuilderDiscoveryMembershipChange(string IdentityKey, string Symbol, IReadOnlyList<string> Explanation);

/// <summary>A saved screen's latest run, against the one before it.</summary>
/// <param name="Saved">The saved screen, with this run recorded as its last.</param>
/// <param name="Result">The screen result.</param>
/// <param name="Entered">Candidates shortlisted now that were not before.</param>
/// <param name="Left">Candidates shortlisted before that are not now.</param>
/// <param name="Unresolved">Previously shortlisted candidates that could not be read this time: neither in nor out.</param>
/// <param name="HadPreviousRun">False on the first run, when everything shortlisted is new.</param>
/// <param name="PreviousAsOf">Date the previous run screened as of.</param>
public sealed record StrategyBuilderDiscoverySavedRun(
    StrategyBuilderDiscoverySavedScreen Saved,
    StrategyBuilderDiscoveryResponse Result,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Entered,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Left,
    IReadOnlyList<StrategyBuilderDiscoveryMembershipChange> Unresolved,
    bool HadPreviousRun,
    DateOnly? PreviousAsOf = null)
{
    public IReadOnlyList<StrategyBuilderDiscoveryInputChange> ChangedInputs { get; init; } = [];
}

/// <summary>Asks for a screen's shortlist to be frozen as a named research population.</summary>
/// <param name="Name">What to call it.</param>
/// <param name="Screen">The screen, with the as-of date it is frozen at; today when omitted.</param>
/// <param name="CrossCheckSources">Also screen once per stored source and keep the result with the population.</param>
/// <param name="Sources">Two to four sources to cross-check; every source storing the candidates' bars when omitted.</param>
public sealed record StrategyBuilderPopulationCreateRequest(
    string? Name,
    StrategyBuilderDiscoveryRequest? Screen,
    bool CrossCheckSources = false,
    IReadOnlyList<string>? Sources = null);

/// <summary>How one population member's standing held up across the cross-checked sources.</summary>
public sealed record StrategyBuilderPopulationMemberStability(
    string IdentityKey,
    string Symbol,
    StrategyBuilderDiscoveryStability Stability,
    IReadOnlyList<string> Differences);

/// <summary>
/// The source cross-check recorded when a population was frozen: the same screen, on the same
/// date, read once per source. It records what each member's standing depended on; it does not
/// choose a source.
/// </summary>
/// <param name="AsOf">Date the check screened as of: the population's date.</param>
/// <param name="CriteriaHash">Hash of the screen the check ran, with no source chosen.</param>
/// <param name="Sources">Sources compared.</param>
/// <param name="Members">Each member's standing across them, in member order.</param>
/// <param name="Warnings">What the check said to know when reading it.</param>
public sealed record StrategyBuilderPopulationSourceCheck(
    DateOnly AsOf,
    string CriteriaHash,
    IReadOnlyList<string> Sources,
    IReadOnlyList<StrategyBuilderPopulationMemberStability> Members,
    IReadOnlyList<string> Warnings);

/// <summary>One member of a research population, as it stood when frozen.</summary>
public sealed record StrategyBuilderPopulationMember(
    string IdentityKey,
    string Symbol,
    Guid? SecurityId,
    StrategyBuilderDiscoveryStatus Status,
    int? RankPosition,
    IReadOnlyList<StrategyBuilderDiscoveryMetricValue> Metrics);

/// <summary>
/// A frozen shortlist: its members, the exact screen that selected them and the date it was run
/// as of. It never changes, so research built on it stays reproducible however later screens differ.
/// </summary>
/// <param name="PopulationId">Identifier.</param>
/// <param name="Name">Name.</param>
/// <param name="CreatedAt">When it was frozen.</param>
/// <param name="CreatedBy">Who froze it.</param>
/// <param name="Screen">The effective screen, as-of date included.</param>
/// <param name="CriteriaHash">Hash of that screen.</param>
/// <param name="Members">Members, in rank order.</param>
/// <param name="ContentHash">Hash of the screen and members together.</param>
/// <param name="Limitations">What the screen's result said it could not establish.</param>
/// <param name="SourceCheck">The source cross-check made when it was frozen, when asked for; part of the content hash.</param>
public sealed record StrategyBuilderResearchPopulation(
    string PopulationId,
    string Name,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    StrategyBuilderDiscoveryRequest Screen,
    string CriteriaHash,
    IReadOnlyList<StrategyBuilderPopulationMember> Members,
    string ContentHash,
    IReadOnlyList<string> Limitations,
    StrategyBuilderPopulationSourceCheck? SourceCheck = null);

/// <summary>Asks for a population's members to be backtested with one definition.</summary>
/// <param name="Backtest">Definition (one instrument), window and costs.</param>
/// <param name="Objective">What to rank by.</param>
/// <param name="ExcludeNotReady">
/// Check each member's stored as-traded history against the backtest window first, and leave out,
/// with the reasons, members whose history cannot support it. Limited members still run, named in a warning.
/// </param>
/// <param name="WarmupBars">Bars the readiness check requires before the window's first day.</param>
public sealed record StrategyBuilderPopulationScanRequest(
    StrategyBuilderBacktestRequest? Backtest,
    StrategyBuilderObjective Objective = StrategyBuilderObjective.RuleContribution,
    bool ExcludeNotReady = false,
    int WarmupBars = 0);

/// <summary>A member left out of a population scan because its symbol now names a different security.</summary>
public sealed record StrategyBuilderPopulationExclusion(string IdentityKey, string Symbol, string Reason);

/// <summary>Result of backtesting a population.</summary>
/// <param name="PopulationId">The population.</param>
/// <param name="ContentHash">Its content hash, so the result names exactly which population it ran on.</param>
/// <param name="Scan">The universe scan of its members.</param>
/// <param name="Excluded">Members not run, with why.</param>
public sealed record StrategyBuilderPopulationScanResponse(
    string PopulationId,
    string ContentHash,
    StrategyBuilderUniverseScanResponse Scan,
    IReadOnlyList<StrategyBuilderPopulationExclusion> Excluded);

/// <summary>Asks for candidates to be compared side by side.</summary>
/// <param name="Symbols">Two to eight symbols.</param>
/// <param name="AsOf">Last day compared; today when omitted.</param>
/// <param name="Window">Stored bars to compare over, ending on the latest common bar.</param>
/// <param name="PriceBasis">Which declared price basis to read.</param>
/// <param name="BarSource">The one source to read; required when an instrument's bars come from more than one.</param>
/// <param name="Fundamentals">Fundamental metrics to show for every candidate, read as a screen reads them on the as-of date.</param>
/// <param name="StaleAfterDays">Calendar days the latest close may precede the as-of date before an earnings yield on it is unavailable.</param>
public sealed record StrategyBuilderDiscoveryCompareRequest(
    IReadOnlyList<string>? Symbols,
    DateOnly? AsOf = null,
    int Window = 252,
    StrategyBuilderDiscoveryPriceBasis PriceBasis = StrategyBuilderDiscoveryPriceBasis.AsTraded,
    string? BarSource = null,
    IReadOnlyList<StrategyBuilderDiscoveryFundamental>? Fundamentals = null,
    int StaleAfterDays = 5);

/// <summary>A fundamental metric to compare candidates on.</summary>
/// <param name="Metric">A reported fact, or a growth, ratio or earnings yield calculated from reported facts.</param>
/// <param name="Fact">What it reads.</param>
public sealed record StrategyBuilderDiscoveryFundamental(StrategyBuilderDiscoveryMetric Metric, StrategyBuilderDiscoveryFact? Fact);

/// <summary>One candidate in a comparison.</summary>
/// <param name="Symbol">Symbol.</param>
/// <param name="IdentityKey">Canonical identity.</param>
/// <param name="Currency">Trading currency, when known.</param>
/// <param name="Growth">Value of 100 invested at the first common date, one value per common date; null when the candidate could not be compared.</param>
/// <param name="Metrics">Return, volatility and drawdown over the common dates.</param>
/// <param name="Quality">Its stored history.</param>
/// <param name="Error">Why it could not be compared.</param>
public sealed record StrategyBuilderDiscoveryCompareSeries(
    string Symbol,
    string IdentityKey,
    string? Currency,
    IReadOnlyList<double>? Growth,
    IReadOnlyList<StrategyBuilderDiscoveryMetricValue> Metrics,
    StrategyBuilderDiscoveryDataQuality Quality,
    string? Error = null)
{
    /// <summary>
    /// The requested fundamental metrics, in request order. They do not depend on common price dates,
    /// so they are given even when <see cref="Error"/> says prices could not be compared.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderDiscoveryMetricValue>? Fundamentals { get; init; }
}

/// <summary>Result of a comparison.</summary>
/// <param name="Dates">Dates on which every compared candidate has a bar, oldest first.</param>
/// <param name="Series">One entry per requested symbol.</param>
/// <param name="Warnings">Things to know when reading the comparison.</param>
/// <param name="Error">Why it could not run.</param>
public sealed record StrategyBuilderDiscoveryCompareResponse(
    IReadOnlyList<DateOnly>? Dates = null,
    IReadOnlyList<StrategyBuilderDiscoveryCompareSeries>? Series = null,
    IReadOnlyList<string>? Warnings = null,
    string? Error = null);
