using System.Text.Json.Serialization;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Portable, hypothetical calculation evidence. The complete arrangement preview, including fees,
/// is retained alongside its request and the engine's calendar and curve snapshots. The digest
/// establishes internal consistency, not source authenticity, approval or transaction authority.
/// CalculationCulture retains the source <see cref="System.Globalization.CultureInfo.Name"/> so
/// existing formatted diagnostics and event identities reproduce; an empty name is invariant culture.
/// </summary>
public sealed record FinancialArrangementEvidencePacket(
    int SchemaVersion,
    string BuilderVersion,
    string CalculationCulture,
    FinancialArrangementPreviewRequest Request,
    FinancialArrangementPreview Preview,
    string ContentHash)
{
    /// <summary>
    /// Hypothetical call and prepayment scenarios retained beside the preview (schema version 2). Omitted
    /// from JSON when absent, so version 1 packets keep their exact bytes and digests.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FinancialArrangementEvidenceScenarios? Scenarios { get; init; }
}

/// <summary>The exact downloaded JSON, carried as text so clients never round its financial values.</summary>
public sealed record FinancialArrangementEvidenceReplayRequest(string PackageJson);

/// <summary>
/// A failed check exposes neither an accepted packet nor a financial preview. <paramref name="Verified"/>
/// means that retained inputs reproduce the complete output with this supported implementation;
/// it does not authenticate a document's creator, observations, financial authority or approval.
/// </summary>
public sealed record FinancialArrangementEvidenceReplay(
    bool Verified,
    FinancialArrangementEvidencePacket? Packet,
    FinancialArrangementPreview? Replay,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics);

internal sealed record FinancialArrangementEvidenceContent(
    int SchemaVersion,
    string BuilderVersion,
    string CalculationCulture,
    FinancialArrangementPreviewRequest Request,
    FinancialArrangementPreview Preview)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FinancialArrangementEvidenceScenarios? Scenarios { get; init; }
}
