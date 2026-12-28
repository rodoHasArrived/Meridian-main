using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>One recording-dated history, optionally funded, or a simultaneous borrower ladder with funding.</summary>
public sealed record ArrangementStudyRequest(
    FinancialArrangementRevisionHistoryRequest? History = null,
    FinancialArrangementObligationLadderRequest? Ladder = null,
    IReadOnlyList<ArrangementFunding>? Funding = null);

public sealed record ArrangementStudyContent(
    int SchemaVersion, string BuilderVersion, string EngineVersion, string ScheduleVersion,
    string RevisionVersion, string CoverageVersion, string CalculationCulture,
    ArrangementStudyRequest Request, IReadOnlyList<CashFlowCalendarSnapshot> Calendars,
    IReadOnlyList<CashFlowCurveSnapshot> Curves, FinancialArrangementRevisionHistory? History,
    ArrangementCoverage? Coverage)
{
    public bool IsHypothetical => true;
    public bool GrantsTransactionAuthority => false;
    public bool IsPostable => false;
}

public sealed record ArrangementStudyPacket(ArrangementStudyContent Content, string ContentHash);

public static partial class FinancialArrangementEvidence
{
    private const int StudySchema = 1;

    /// <summary>Save only studies that can be reproduced immediately without the originating host.</summary>
    public static string ExportStudy(ArrangementStudyRequest request, IBusinessDayCalendarSource? calendars = null,
        IReadOnlyList<CashFlowCurveSnapshot>? curves = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var content = CalculateStudy(request, calendars, curves ?? [], ct);
        var json = SerializeStudy(content);
        if (Encoding.UTF8.GetByteCount(json) > MaxPackageBytes)
            throw new ArgumentException("The complete study exceeds 4 MiB. Reduce the number of arrangements or revisions.");
        return ReplayStudy(json, ct);
    }

    /// <summary>Return only a freshly calculated, matching study. The digest checks consistency, not authorship.</summary>
    public static string ReplayStudy(string packageJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(packageJson) || packageJson.Length > MaxPackageBytes || Encoding.UTF8.GetByteCount(packageJson) > MaxPackageBytes)
            throw new ArgumentException("Choose a complete arrangement study of at most 4 MiB.");

        var previous = CultureInfo.CurrentCulture;
        try
        {
            using var document = JsonDocument.Parse(packageJson);
            var root = document.RootElement;
            ValidateJsonShape(root);
            var packet = root.Deserialize(FinancialArrangementEvidenceJsonContext.Default.ArrangementStudyPacket);
            Require(packet?.Content is not null, "Missing study content.");
            var saved = packet.Content;
            Require(saved.SchemaVersion == StudySchema && packet.ContentHash == StudyHash(saved), "Unknown schema or inconsistent study digest.");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(saved.CalculationCulture);
            var rebuilt = CalculateStudy(saved.Request, ContractualCashFlowEngine.ReplayCalendars(saved.Calendars), saved.Curves, ct);
            var json = SerializeStudy(rebuilt);
            using var result = JsonDocument.Parse(json);
            Require(JsonElement.DeepEquals(root, result.RootElement), "The complete study must reproduce, including calculated fields.");
            return json;
        }
        catch (Exception ex) when (IsInvalidInput(ex) || ex is FormatException)
        {
            throw new ArgumentException("This study has missing, changed or unsupported terms, evidence or results.", nameof(packageJson), ex);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static string StudyHash(ArrangementStudyContent content)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(content, FinancialArrangementEvidenceJsonContext.Default.ArrangementStudyContent));

    private static string SerializeStudy(ArrangementStudyContent content)
        => JsonSerializer.Serialize(new ArrangementStudyPacket(content, StudyHash(content)), FinancialArrangementEvidenceJsonContext.Default.ArrangementStudyPacket);

    /// <summary>Reject unsupported shapes before looking up any pinned versions.</summary>
    public static void ValidateStudyRequest(ArrangementStudyRequest request)
    {
        Require((request.History is null) != (request.Ladder is null), "Supply one revision history or one simultaneous ladder.");
        Require(request.History?.Amendments is not { Count: > FinancialArrangementRevisions.MaxAmendments },
            "The study exceeds the revision limit.");
        if (request.Ladder is { } ladder)
        {
            Require(ladder.AsOfDate is not null && ladder.Arrangements is { Count: >= 1 and <= FinancialArrangementObligations.MaximumLadderArrangements },
                "Supply a bounded, dated ladder.");
            Require(request.Funding is not null, "Supply funding for every ladder currency.");
        }
        Require(request.Funding is not { Count: 0 or > 1000 }, "Provide 1 to 1000 funding entries or omit funding for a history.");
        var pins = request.History?.CurvePins ?? request.Ladder?.CurvePins ?? [];
        var count = request.Ladder?.Arrangements.Count ?? 1;
        Require(pins.Count <= count && pins.All(p => p.CurveId != Guid.Empty && p.CurveVersionId != Guid.Empty && !string.IsNullOrWhiteSpace(p.BenchmarkKey))
            && pins.Select(p => p.CurveVersionId).Distinct().Count() == pins.Count,
            "Use unique forward curve pins, at most one per arrangement.");
    }

    private static ArrangementStudyContent CalculateStudy(ArrangementStudyRequest request, IBusinessDayCalendarSource? calendars,
        IReadOnlyList<CashFlowCurveSnapshot> curves, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateStudyRequest(request);
        var pins = request.History?.CurvePins ?? request.Ladder?.CurvePins ?? [];
        Require(curves.All(c => c.Definition is not null && c.Version is not null), "A retained curve is incomplete.");
        Require(curves.Count == pins.Count && pins.All(p => curves.Any(c =>
                c.Version.CurveVersionId == p.CurveVersionId && c.Definition.CurveId == p.CurveId
                && c.Definition.Kind == SecurityCurveKind.Forward && c.Definition.IndexName == p.BenchmarkKey)),
            "Each forward pin must match its retained index, curve and version.");
        var ladder = request.Ladder;
        FinancialArrangementRevisionHistory? history = null;
        if (request.History is { } recorded)
        {
            history = FinancialArrangementRevisions.Reconstruct(recorded, calendars, curves);
            Require(history.IsComplete && history.TermsInForce is not null, "Resolve revision diagnostics before retaining a history.");
            // The caller cannot supply a different contract for funding, or use a later recorded revision.
            ladder = new([history.TermsInForce.Definition], history.TermsInForce.AsOfDate, recorded.KnowledgeCutoff, CurvePins: recorded.CurvePins);
        }
        Require(ladder?.AsOfDate is not null && ladder.Arrangements.Count is >= 1 and <= FinancialArrangementObligations.MaximumLadderArrangements,
            "Supply a bounded, dated ladder.");

        ArrangementCoverage? coverage = null;
        if (request.Funding is not null)
        {
            coverage = FinancialArrangementCoverage.Analyze(FinancialArrangementObligations.Ladder(ladder, calendars, curves), request.Funding, ct);
            Require(coverage.IsComplete, "Only a complete borrower funding calculation can be retained.");
        }

        // Include superseded maturities. The selected revision alone may retain too short a holiday window.
        var definitions = history is null ? ladder.Arrangements : history.Revisions.Select(r => r.Definition).ToArray();
        var snapshots = new Dictionary<string, CashFlowCalendarSnapshot>(StringComparer.OrdinalIgnoreCase);
        Require(curves.All(c => definitions.Any(d => d.Floating?.IndexName == c.Definition.IndexName
                && string.Equals(d.Currency, c.Definition.Currency, StringComparison.OrdinalIgnoreCase))),
            "A curve has no corresponding arrangement index and currency.");
        foreach (var definition in definitions)
        {
            ct.ThrowIfCancellationRequested();
            var own = curves.Where(c => string.Equals(c.Definition.Currency, definition.Currency, StringComparison.OrdinalIgnoreCase)).ToArray();
            var ownPins = pins.Where(p => own.Any(c => c.Version.CurveVersionId == p.CurveVersionId)).ToArray();
            var input = new FinancialArrangementPreviewRequest(definition, ladder.AsOfDate, ladder.KnowledgeCutoff, ladder.RateScenario,
                ladder.CurvePins is null ? null : ownPins);
            var preview = FinancialArrangementBuilder.Preview(input, calendars, own);
            RequireCompleteShape(input, preview);
            ValidateDependencies(input, preview);
            Require(!HasNegativeInterest(input, preview), "Negative interest remains outside portable evidence.");
            var evidence = preview.EngineResult!.Evidence;
            Require(!evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded", StringComparison.Ordinal)),
                "The declared calendar does not cover the complete study.");
            foreach (var next in evidence.Calendars)
            {
                if (snapshots.TryGetValue(next.CalendarId, out var prior))
                {
                    Require(prior.ContentHash == next.ContentHash, "Calendar versions disagree.");
                    if (prior.CoverageStart <= next.CoverageStart && prior.CoverageEnd >= next.CoverageEnd)
                        continue;
                    Require(next.CoverageStart <= prior.CoverageStart && next.CoverageEnd >= prior.CoverageEnd,
                        "Use separate studies when no single retained calendar window covers all terms.");
                }
                snapshots[next.CalendarId] = next;
            }
        }
        return new(StudySchema, FinancialArrangementVersions.Builder, ContractualCashFlowVersions.Engine, ScheduleGenerator.KernelVersion,
            FinancialArrangementRevisions.MethodVersion, FinancialArrangementCoverage.MethodVersion, CultureInfo.CurrentCulture.Name,
            request, snapshots.Values.OrderBy(s => s.CalendarId, StringComparer.Ordinal).ToArray(), curves, history, coverage);
    }
}
