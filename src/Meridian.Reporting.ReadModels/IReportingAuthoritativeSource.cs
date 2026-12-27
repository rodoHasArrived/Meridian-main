using System.Collections.Immutable;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Checkpoint-bound input for a canonical ledger presentation. The source implementation must
/// resolve an already-built <see cref="LedgerFinancialReportPack"/> from the exact authoritative
/// checkpoint represented by the reporting manifest. It must not rebuild the report pack from the
/// manifest's display rows because those rows do not prove opening balances or period
/// classifications.
/// </summary>
public sealed record ReportingCertifiedLedgerPresentationInput(
    string SourceCheckpointId,
    string SourceCheckpointHash,
    string CertifiedDatasetHashSha256,
    LedgerFinancialReportPack ReportPack);

public sealed record ReportingAuthoritativeSourceCapture(
    ReportingAuthoritativeSourceCheckpoint Checkpoint,
    ImmutableArray<IReadOnlyDictionary<string, string>> DatasetRows,
    ReportingCertifiedLedgerPresentationInput? CertifiedLedgerPresentation = null);

/// <summary>
/// Template identity supplied by the governed certification/revalidation path when an
/// authoritative source capture may require template-specific presentation evidence.
/// </summary>
public sealed record ReportingAuthoritativeSourceCaptureIntent(
    string TemplateId)
{
    public bool RequiresCertifiedLedgerPresentation { get; init; }

    public static ReportingAuthoritativeSourceCaptureIntent FromTemplate(
        ReportingTemplateMetadata template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new ReportingAuthoritativeSourceCaptureIntent(template.TemplateId)
        {
            RequiresCertifiedLedgerPresentation =
                template.Family == ReportingTemplateFamily.CapitalAccountStatement
        };
    }
}

/// <summary>
/// Durable, server-owned source boundary used by certification. Implementations must return the
/// exact rows represented by the checkpoint hash; callers cannot contribute or replace rows.
/// </summary>
public interface IReportingAuthoritativeSource
{
    ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures the same template-neutral authoritative checkpoint while also retaining any
    /// explicitly required template presentation evidence. Existing sources that do not provide
    /// template-specific presentations retain their normal capture behavior.
    /// </summary>
    ValueTask<ReportingAuthoritativeSourceCapture> CaptureAsync(
        ReportingRunParametersDto parameters,
        ReportAccessQueryContext accessContext,
        ReportingAuthoritativeSourceCaptureIntent intent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return CaptureAsync(parameters, accessContext, cancellationToken);
    }
}

/// <summary>
/// Indicates that an authoritative source required for reporting is unavailable.
/// </summary>
public class ReportingAuthoritativeSourceUnavailableException : InvalidOperationException
{
    public ReportingAuthoritativeSourceUnavailableException(string message) : base(message)
    {
    }
}
