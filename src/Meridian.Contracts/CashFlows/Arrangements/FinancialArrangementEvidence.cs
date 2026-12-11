using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// Exports and reproduces complete hypothetical arrangements without storage or live dependencies.
/// This bounded exchange format is deliberately separate from authoritative Security Master terms
/// and existing security/loan run packets, whose engine contract does not include arrangement fees.
/// </summary>
public static partial class FinancialArrangementEvidence
{
    public const int SchemaVersion = 1;
    public const int MaxPackageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Exports a calculated preview only after its exact request and retained dependencies reproduce
    /// every financial component, total and capability. Financial decimals are JSON strings.
    /// The calculation culture defaults to the caller's current culture; re-exporting retained output
    /// requires its original calculation culture when it differs from the caller's culture.
    /// </summary>
    /// <exception cref="ArgumentException">The preview is incomplete, inconsistent or not reproducible.</exception>
    public static string Export(FinancialArrangementPreviewRequest request, FinancialArrangementPreview preview,
        string? calculationCulture = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preview);
        FinancialArrangementEvidencePacket packet;
        try
        {
            RequireCompleteShape(request, preview);
            var culture = CultureInfo.GetCultureInfo(calculationCulture ?? CultureInfo.CurrentCulture.Name);
            var content = new FinancialArrangementEvidenceContent(SchemaVersion, FinancialArrangementVersions.Builder,
                culture.Name, request, preview);
            packet = new FinancialArrangementEvidencePacket(content.SchemaVersion, content.BuilderVersion,
                content.CalculationCulture, request, preview, Hash(content));
        }
        catch (Exception ex) when (IsInvalidInput(ex))
        {
            throw new ArgumentException("Only a complete, internally consistent arrangement with supported retained dependencies can be exported.", nameof(preview), ex);
        }
        var result = ReplayPacket(packet);
        if (!result.Verified)
            throw new ArgumentException(result.Diagnostics[0].Message, nameof(preview));
        var json = JsonSerializer.Serialize(packet, FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidencePacket);
        if (Encoding.UTF8.GetByteCount(json) > MaxPackageBytes)
            throw new ArgumentException("The complete evidence package exceeds the supported 4 MiB limit.", nameof(preview));
        return json;
    }

    /// <summary>
    /// Reads an untrusted exchange package, checks its complete digest and reproduces its economics
    /// from retained dependencies. No installed calendar, provider, curve store, record or clock is read.
    /// </summary>
    public static FinancialArrangementEvidenceReplay Replay(string packageJson)
    {
        if (string.IsNullOrWhiteSpace(packageJson))
            return Refused("EvidencePackageMissing", "Choose a complete arrangement evidence JSON file.");
        if (packageJson.Length > MaxPackageBytes || Encoding.UTF8.GetByteCount(packageJson) > MaxPackageBytes)
            return Refused("EvidencePackageTooLarge", "The evidence package exceeds the supported 4 MiB limit.");
        try
        {
            using var document = JsonDocument.Parse(packageJson, new JsonDocumentOptions { MaxDepth = 64 });
            ValidateJsonShape(document.RootElement);
            var packet = document.RootElement.Deserialize(FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidencePacket);
            if (packet is null)
                return Refused("EvidencePackageMalformed", "The evidence package must contain a complete object.");
            RequireCompleteShape(packet.Request, packet.Preview);

            // Read-only and computed JSON members must agree too. Deserialization alone would discard
            // a forged isPostable/isCalculated flag or insert defaults for omitted optional members.
            var normalized = JsonSerializer.SerializeToElement(packet, FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidencePacket);
            if (!JsonElement.DeepEquals(document.RootElement, normalized))
                return Refused("EvidencePackageShapeChanged", "The file contains missing, changed or unsupported evidence fields; retain the complete exported package.");
            return ReplayPacket(packet);
        }
        catch (Exception ex) when (IsInvalidInput(ex))
        {
            return Refused("EvidencePackageMalformed", "The evidence package contains malformed, duplicate, missing or unsupported fields.");
        }
    }

    /// <summary>Serializes the API replay response without routing decimal values through client numbers.</summary>
    public static string SerializeReplay(FinancialArrangementEvidenceReplay replay)
        => JsonSerializer.Serialize(replay, FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidenceReplay);

    private static FinancialArrangementEvidenceReplay ReplayPacket(FinancialArrangementEvidencePacket packet)
    {
        try
        {
            if (packet.SchemaVersion != SchemaVersion || packet.BuilderVersion != FinancialArrangementVersions.Builder)
                return Refused("EvidenceVersionUnsupported", "This installation does not support the package schema or arrangement methodology version.");
            RequireCompleteShape(packet.Request, packet.Preview);
            var content = new FinancialArrangementEvidenceContent(packet.SchemaVersion, packet.BuilderVersion,
                packet.CalculationCulture, packet.Request, packet.Preview);
            if (!string.Equals(packet.ContentHash, Hash(content), StringComparison.Ordinal))
                return Refused("EvidenceDigestMismatch", "The request, financial output or retained dependencies no longer match the package digest.");
            var culture = CultureInfo.GetCultureInfo(packet.CalculationCulture);
            ValidateDependencies(packet.Request, packet.Preview);
            if (HasNegativeInterest(packet.Request, packet.Preview))
                return Refused("EvidenceNegativeInterestUnsupported",
                    "Portable arrangement evidence does not support negative interest: signed payment totals and comparison require a separately reviewed methodology.",
                    ArrangementDiagnosticSeverity.Unsupported);
            var evidence = packet.Preview.EngineResult!.Evidence;
            FinancialArrangementPreview replay;
            var originalCulture = CultureInfo.CurrentCulture;
            try
            {
                // CurrentCulture belongs to the execution context. This synchronous scope preserves
                // existing formatted evidence without changing process defaults or leaking to callers.
                CultureInfo.CurrentCulture = culture;
                replay = FinancialArrangementBuilder.Preview(packet.Request,
                    ContractualCashFlowEngine.ReplayCalendars(evidence.Calendars), evidence.Curves);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
            }
            if (!replay.IsCalculated || !string.Equals(HashPreview(replay), HashPreview(packet.Preview), StringComparison.Ordinal))
                return Refused("EvidenceReplayMismatch", "The retained inputs do not reproduce the complete arrangement output under this supported methodology.");
            return new(true, packet, replay,
                [new("EvidenceReproduced", ArrangementDiagnosticSeverity.Info, "packageJson",
                    "Cash flows, fees, totals and capability statements were reproduced from the retained inputs. This establishes internal consistency, not source authenticity or financial approval.")]);
        }
        catch (CultureNotFoundException)
        {
            return Refused("EvidenceCultureUnsupported", "The retained calculation culture is unavailable on this installation.");
        }
        catch (Exception ex) when (IsInvalidInput(ex))
        {
            return Refused("EvidenceDependenciesInvalid", "The package has incomplete or unsupported terms, methodology, culture, calendar or curve evidence and cannot be reproduced.");
        }
    }

    private static string Hash(FinancialArrangementEvidenceContent content)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(content, FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidenceContent));

    private static string HashPreview(FinancialArrangementPreview preview)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(preview, FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementPreview));

    private static FinancialArrangementEvidenceReplay Refused(string code, string message,
        ArrangementDiagnosticSeverity severity = ArrangementDiagnosticSeverity.Error)
        => new(false, null, null, [new(code, severity, "packageJson", message)]);

    private static bool IsInvalidInput(Exception exception)
        => exception is ArgumentException or JsonException or InvalidOperationException or OverflowException or NotSupportedException;
}
