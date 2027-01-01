using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Instruments;

/// <summary>
/// A single version of the terms selected by Security Master. A projection is analytical.
/// Registration grants no authority to admit an instrument, change a source or post a journal.
/// </summary>
public sealed record InstrumentProjectionInput(
    SecurityDetailDto Security,
    StructuredCashFlowSourceKind SourceKind,
    StructuredCashFlowScenario Scenario,
    StructuredCashFlowStaleness Staleness,
    DateTimeOffset? SourceLastUpdatedUtc,
    DateTimeOffset AsOf,
    IBusinessDayCalendarSource? Calendars,
    IReadOnlyDictionary<string, SecurityForwardCurve> ForwardCurves,
    bool RetainLegIntervals)
{
    /// <summary>
    /// Published factors selected once for the request. Apply these over each period's contractual
    /// schedule before calculating principal and interest. Null when no observations apply.
    /// </summary>
    public IReadOnlyList<StructuredFactorScheduleEntry>? FactorObservations { get; init; }
}

/// <summary>One compiled calculator per asset class, for explicitly supported calculated sources.</summary>
public interface IInstrumentProjectionModule
{
    string AssetClass { get; }
    IReadOnlyCollection<StructuredCashFlowSourceKind> SupportedSources { get; }
    StructuredCashFlowProjectionDto Project(InstrumentProjectionInput input);
}
