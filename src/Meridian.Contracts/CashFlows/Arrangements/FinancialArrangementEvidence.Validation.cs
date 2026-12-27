using System.Diagnostics.CodeAnalysis;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Contracts.CashFlows.Arrangements;

public static partial class FinancialArrangementEvidence
{
    // The existing builder totals use absolute component amounts. Until signed-total semantics
    // are reviewed, reproduction must not qualify negative interest as a supported package.
    // Inspect the evaluated events too: a positive spread can accompany a negative projected rate.
    private static bool HasNegativeInterest(FinancialArrangementPreviewRequest request, FinancialArrangementPreview preview)
        => request.Definition.FixedRate < 0m
           || (request.Definition.RateRevisions?.Any(revision => revision.Rate < 0m) ?? false)
           || preview.EngineResult!.Events.Any(row => row.CashInterest < 0m || row.CapitalizedInterest < 0m);

    private static void RequireCompleteShape(FinancialArrangementPreviewRequest request, FinancialArrangementPreview preview)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ArgumentNullException.ThrowIfNull(preview.Definition);
        ArgumentNullException.ThrowIfNull(preview.Diagnostics);
        ArgumentNullException.ThrowIfNull(preview.Capabilities);
        ArgumentNullException.ThrowIfNull(preview.CashFlows);
        ArgumentNullException.ThrowIfNull(preview.Assumptions);
        ArgumentNullException.ThrowIfNull(preview.Totals);
        ArgumentNullException.ThrowIfNull(preview.Contract);
        ArgumentNullException.ThrowIfNull(preview.EngineResult);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Evidence);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Events);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Blockers);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.ExerciseEligibility);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.ExerciseCalculations);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Evidence.Calendars);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Evidence.Curves);
        ArgumentNullException.ThrowIfNull(preview.EngineResult.Evidence.Warnings);
        Require(preview.Diagnostics.All(d => d is not null) && preview.Capabilities.All(c => c is not null)
            && preview.CashFlows.All(c => c is not null) && preview.Assumptions.All(a => a is not null), "Incomplete preview rows.");
        Require(request.Definition.Conventions is not { PaymentCalendars: null }
            && preview.Definition.Conventions is not { PaymentCalendars: null }, "Incomplete calendar declaration.");
        Require(preview.IsCalculated && preview.IsHypothetical && !preview.IsPostable && !preview.GrantsTransactionAuthority,
            "Only a complete calculated hypothetical arrangement can be retained.");
    }

    private static void ValidateDependencies(FinancialArrangementPreviewRequest request, FinancialArrangementPreview preview)
    {
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        Require(asOf != default && asOf != DateOnly.MaxValue, "A reproducible as-of date is required.");
        var cutoff = request.KnowledgeCutoff ?? FinancialArrangementBuilder.Midnight(asOf.AddDays(1)).AddTicks(-1);
        Require(cutoff != default, "A reproducible knowledge cutoff is required.");
        Require(preview.AsOfDate == asOf && preview.DefinitionHash == FinancialArrangementBuilder.Hash(request.Definition)
            && preview.DefinitionHash == FinancialArrangementBuilder.Hash(preview.Definition), "Preview and request definitions differ.");
        var validation = FinancialArrangementBuilder.Validate(request.Definition);
        Require(!validation.Any(d => d.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported),
            "The retained definition is not supported.");

        var evidence = preview.EngineResult!.Evidence;
        Require(evidence.EngineVersion == ContractualCashFlowVersions.Engine
            && evidence.MappingVersion == ContractualCashFlowVersions.Mapping
            && evidence.KernelVersion == ScheduleGenerator.KernelVersion
            && evidence.SourceVersion == FinancialArrangementDelayedDraw.SourceVersion(request.Definition)
            && ContractualCashFlowVersions.IsSupportedPrepayment(evidence.PrepaymentVersion)
            && evidence.HasContractOverride && evidence.SourceTermsHash == preview.DefinitionHash,
            "The retained methodology or source identity is unsupported.");

        var calendarIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var calendar in evidence.Calendars)
        {
            Require(calendar is not null && !string.IsNullOrWhiteSpace(calendar.CalendarId) && !string.IsNullOrWhiteSpace(calendar.ContentHash),
                "A calendar needs retained identity and content evidence.");
            Require(calendarIds.Add(calendar.CalendarId) && calendar.CoverageStart <= calendar.CoverageEnd
                && calendar.NonBusinessDays is not null, "Calendar coverage or identity is invalid.");
            Require(calendar.SourceCoverageStart is null || calendar.SourceCoverageEnd is null
                || calendar.SourceCoverageStart <= calendar.SourceCoverageEnd, "Original calendar coverage is invalid.");
            Require(calendar.NonBusinessDays.All(d => d >= calendar.CoverageStart && d <= calendar.CoverageEnd)
                && calendar.NonBusinessDays.Distinct().Count() == calendar.NonBusinessDays.Count,
                "Calendar answers must be unique and inside the retained query range.");
        }

        var pins = request.CurvePins ?? [];
        Require(pins.All(p => p is not null && p.CurveId != Guid.Empty && p.CurveVersionId != Guid.Empty && !string.IsNullOrWhiteSpace(p.BenchmarkKey))
            && pins.Select(p => p.BenchmarkKey).Distinct(StringComparer.Ordinal).Count() == pins.Count,
            "Curve pins require unique benchmark keys and immutable identities.");
        var curveVersionIds = new HashSet<Guid>();
        foreach (var curve in evidence.Curves)
        {
            Require(curve is not null && curve.Definition is not null && curve.Version is not null, "A curve snapshot is incomplete.");
            var definition = curve.Definition;
            var version = curve.Version;
            Require(definition.CurveId != Guid.Empty && version.CurveVersionId != Guid.Empty && version.CurveId == definition.CurveId
                && curveVersionIds.Add(version.CurveVersionId) && version.CurveKey == definition.CurveKey && version.Version > 0,
                "Curve definition and version identities must agree.");
            Require(version.AsOf != default && version.RecordedAt != default && version.AsOf <= asOf && version.RecordedAt <= cutoff,
                "A curve snapshot exceeds the recorded economic or knowledge cutoff.");
            Require(string.Equals(definition.Currency, request.Definition.Currency, StringComparison.OrdinalIgnoreCase),
                "Curve and arrangement currencies differ.");
            Require(pins.Any(p => p.CurveId == definition.CurveId && p.CurveVersionId == version.CurveVersionId),
                "Every retained curve must be bound to a request pin.");
            SecurityCurveRules.Normalize(new DefineSecurityCurveRequest(definition.CurveKey, definition.Kind, definition.Currency,
                definition.IndexName, definition.Tenor, definition.DayCount, definition.Interpolation, definition.Source,
                definition.Description, definition.CreatedBy)
            { RatePolicy = definition.RatePolicy });
            SecurityCurveRules.Normalize(new PublishSecurityCurveVersionRequest(version.CurveId, version.AsOf, version.Points,
                version.Source, version.SourcedAt, version.PublishedBy), definition);
            Require(version.ContentSha256 == SecurityCurveRules.ContentSha256(version.AsOf, version.Points), "Retained curve content differs from its digest.");
        }
        Require(pins.All(p => evidence.Curves.Any(c => c.Definition.CurveId == p.CurveId && c.Version.CurveVersionId == p.CurveVersionId)),
            "A required pinned curve snapshot is missing.");
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
            throw new ArgumentException(message);
    }
}
