using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Reuse certification's tenant, fund, scope and pricing checks to detect changed correction inputs.</summary>
public sealed class ReportingFinancialCorrectionAuthority(
    IReportingAuthoritativeSource source, ILedgerJournalStore? ledger = null) : IFinancialCorrectionAuthority
{
    public async ValueTask<FinancialCorrectionAuthorityDto> ReadAsync(
        ReportingOutputManifest manifest, ReportAccessQueryContext access, CancellationToken ct = default)
    {
        var parameters = manifest.ResolvedParameters;
        var scope = manifest.OperationalScope;
        if (ledger is null || parameters is null || scope is null || scope.TenantId != access.TenantId
            || scope.CompanyId != access.CompanyId || !Guid.TryParse(scope.PeriodId, out var periodId))
            return new(null, null, "Unavailable");
        try
        {
            var capture = await source.CaptureAsync(parameters, access,
                new ReportingAuthoritativeSourceCaptureIntent(manifest.TemplateId)
                {
                    RequiresCertifiedLedgerPresentation = manifest.CertifiedSnapshot?.RequiresCertifiedLedgerPresentation == true
                }, ct).ConfigureAwait(false);
            var current = capture.Checkpoint;
            var period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
            if (period?.PeriodId != periodId || period.LedgerBookId?.ToString("D") != scope.BookId
                || current.TenantId != scope.TenantId || current.CompanyId != scope.CompanyId
                || current.FundId != scope.FundId || current.OrganizationId != scope.OrganizationId
                || current.LedgerBookId != scope.BookId || current.AccountingPeriodId != scope.PeriodId)
                return new(null, null, "Unavailable");
            return new(current.CheckpointHash, period.Version, period.Status);
        }
        catch (Exception ex) when (ex is ReportingAuthoritativeSourceUnavailableException or NotSupportedException)
        {
            // A historical illustration is still useful, but cannot be presented for a current decision.
            return new(null, null, "Unavailable");
        }
    }
}
