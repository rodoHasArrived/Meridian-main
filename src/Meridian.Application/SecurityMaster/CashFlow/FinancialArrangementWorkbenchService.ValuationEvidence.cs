using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Application.SecurityMaster.CashFlow;

public sealed partial class FinancialArrangementWorkbenchService
{
    /// <summary>
    /// Capture both discount and forward observations in the existing portable projection. Its
    /// admission rules verify immutable curve versions, recording cutoffs, calendars and cash flows.
    /// The valuation engine selects only forward curves when projecting the contractual payments.
    /// </summary>
    public async Task<string> ExportValuationAsync(ArrangementValuationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var projection = ValuationProjection(request);
        var preview = await PreviewAsync(projection, ct).ConfigureAwait(false);
        var retained = FinancialArrangementEvidence.Export(projection, preview);
        ct.ThrowIfCancellationRequested();
        var value = ArrangementValuationEngine.Value(request, calendars, preview.EngineResult!.Evidence.Curves);
        var json = WriteValuation(request, retained, value);
        return ReplayValuation(json, ct);
    }

    /// <summary>
    /// Recalculate the entire value, exclusions and risk with no installed market or calendar lookup.
    /// A matching packet proves internal consistency only. It cannot authenticate the analyst's spread.
    /// </summary>
    public string ReplayValuation(string packageJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(packageJson) || Encoding.UTF8.GetByteCount(packageJson) > FinancialArrangementEvidence.MaxPackageBytes)
            throw new ArgumentException("Select a nonempty valuation package of at most 4 MiB.", nameof(packageJson));
        try
        {
            using var document = JsonDocument.Parse(packageJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var content = document.RootElement.GetProperty("content");
            if (content.GetProperty("schemaVersion").GetInt32() != 1
                || content.GetProperty("methodVersion").GetString() != ArrangementValuationEngine.Version)
                throw new ArgumentException("Unsupported valuation evidence schema or calculation method.");
            var request = FinancialArrangementEvidence.ReadValuationRequest(content.GetProperty("request"));
            var projection = ValuationProjection(request);
            var retained = content.GetProperty("projection").GetRawText();
            var verified = ReplayEvidence(retained, ct);
            if (!verified.Verified || verified.Packet is not { Scenarios: null } packet || verified.Replay is not { } preview
                || preview.DefinitionHash != FinancialArrangementBuilder.Hash(request.Definition)
                || packet.Request.AsOfDate != request.ValuationDate
                || !Nullable.Equals(packet.Request.KnowledgeCutoff, request.KnowledgeCutoff)
                || packet.Request.RateScenario != projection.RateScenario
                || !(packet.Request.CurvePins ?? []).SequenceEqual(projection.CurvePins!))
                throw new ArgumentException("The retained projection does not reproduce the valuation terms and curve pins.");

            var evidence = preview.EngineResult!.Evidence;
            if (evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded:", StringComparison.Ordinal))
                || evidence.Curves.Count != projection.CurvePins!.Count
                || evidence.Curves.Any(c => c.Version.CurveVersionId != request.Basis.DiscountCurve.CurveVersionId
                    && (c.Definition.Kind != SecurityCurveKind.Forward || c.Definition.IndexName != request.Definition.Floating?.IndexName)))
                throw new ArgumentException("Use calendar coverage for the entire schedule and matching curve observations.");

            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(packet.CalculationCulture);
                var source = FinancialArrangementEvidence.RetainedCalendars(preview);
                var value = ArrangementValuationEngine.Value(request, source, evidence.Curves);
                ct.ThrowIfCancellationRequested();
                var regenerated = WriteValuation(request, retained, value);
                using var expected = JsonDocument.Parse(regenerated);
                if (!JsonElement.DeepEquals(expected.RootElement, document.RootElement))
                    throw new ArgumentException("The retained inputs, valuation, risk or digest differ from the recalculation.");
                return regenerated;
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or OverflowException or NullReferenceException)
        {
            throw new ArgumentException("The valuation evidence is incomplete or malformed.", nameof(packageJson), ex);
        }
    }

    private static FinancialArrangementPreviewRequest ValuationProjection(ArrangementValuationRequest request)
    {
        if (request.Definition is null || request.Basis?.DiscountCurve is not { BenchmarkKey: "Discount" } discount
            || request.CurvePins is { Count: > 0 } pins && (pins.Count != 1 || request.Definition.Floating is null
                || pins[0]?.BenchmarkKey != request.Definition.Floating.IndexName))
            throw new ArgumentException("Pin one Discount curve and, when required, one forward curve for the arrangement index.");
        return new(request.Definition, request.ValuationDate, request.KnowledgeCutoff,
            CurvePins: [.. request.CurvePins ?? [], discount]);
    }

    private static string WriteValuation(ArrangementValuationRequest request, string projection, ArrangementValuation value)
    {
        if (!value.IsCalculated || value.Risk is null)
            throw new ArgumentException("Calculate a value and its sensitivities before saving valuation evidence.");
        using var retained = JsonDocument.Parse(projection);
        var content = new ValuationEvidenceContent(1, ArrangementValuationEngine.Version,
            FinancialArrangementEvidence.ValuationRequestJson(request), retained.RootElement, FinancialArrangementEvidence.ValuationJson(value));
        var context = ValuationEvidenceJsonContext.Default;
        var digest = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(content, context.ValuationEvidenceContent));
        return JsonSerializer.Serialize(new ValuationEvidencePacket(content, digest), context.ValuationEvidencePacket);
    }
}

internal sealed record ValuationEvidenceContent(int SchemaVersion, string MethodVersion, JsonElement Request, JsonElement Projection, JsonElement Valuation);
internal sealed record ValuationEvidencePacket(ValuationEvidenceContent Content, string ContentHash);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ValuationEvidencePacket))]
[JsonSerializable(typeof(ValuationEvidenceContent))]
internal sealed partial class ValuationEvidenceJsonContext : JsonSerializerContext;
