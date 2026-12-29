using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

public sealed partial class SecurityMasterWorkbenchQueryService
{
    private async Task<(SecurityCashFlowSourceDto? Source, SecurityMasterScheduleBlockerDto? Blocker)> ReadCashFlowEvidenceAsync(
        SecurityDetailDto detail, DateTimeOffset asOf, CancellationToken ct)
    {
        if (_cashFlowService is null)
            return (null, null);
        try
        {
            var source = await _cashFlowService.GetCashFlowSourceAsync(detail.SecurityId, ct).ConfigureAwait(false);
            if (source is not null && (source.SecurityId != detail.SecurityId || source.LastUpdatedUtc > asOf
                || source.ClientConfirmedAt > asOf))
                return (null, new("CashFlowSourceMismatch", "The cash-flow source does not match this security or evaluation time."));
            if (source?.SourceKind is not (StructuredCashFlowSourceKind.CalculatedBullet or StructuredCashFlowSourceKind.CalculatedSinker))
                return (source, null);
            // Reuse the selected terms and evaluation time. Rereading today's row could attach a
            // different version's capability decision to this passport; legacy receipt replay is
            // deliberately not consulted by this current-terms read model.
            var blocker = await _cashFlowService.GetProjectionBlockerAsync(detail,
                new BondCalculationContext(asOf, SecurityVersion: detail.Version), ct).ConfigureAwait(false);
            return (source, blocker is null ? null : new SecurityMasterScheduleBlockerDto(blocker.Code, blocker.Reason));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Cash-flow capability resolution failed for security {SecurityId} version {SecurityVersion}", detail.SecurityId, detail.Version);
            ct.ThrowIfCancellationRequested();
            return (null, new("CashFlowCalculationUnavailable", "Cash-flow evidence is unavailable. See the service log for details."));
        }
    }
}
