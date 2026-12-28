using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>Only an explicit retained link can own a daily read. Discovery never enrolls an account.</summary>
internal interface IBrokerageRefreshSource
{
    Task<WorkstationBrokerageAccountLinkDto?> CurrentAsync(Guid id, CancellationToken ct);
    Task<WorkstationBrokerageSyncStatusDto> RefreshAsync(WorkstationBrokerageAccountLinkDto link,
        string tenant, string company, string actor, Func<CancellationToken, Task<bool>> authorize, CancellationToken ct);
}

public sealed partial class BrokeragePortfolioSyncService : IBrokerageRefreshSource
{
    internal bool HasRecoveryLink(WorkstationBrokerageSyncStatusDto link) =>
        link.IsLinked && (link.LinkId is { } id && id != Guid.Empty ||
            string.Equals(link.ProviderId, _options.DefaultProviderId, StringComparison.OrdinalIgnoreCase));

    Task<WorkstationBrokerageAccountLinkDto?> IBrokerageRefreshSource.CurrentAsync(Guid id, CancellationToken ct) =>
        LoadLinkAsync(id, ct);

    Task<WorkstationBrokerageSyncStatusDto> IBrokerageRefreshSource.RefreshAsync(WorkstationBrokerageAccountLinkDto link,
        string tenant, string company, string actor, Func<CancellationToken, Task<bool>> authorize, CancellationToken ct)
        => RunSerializedAsync(link.FundAccountId, new(RequestedBy: actor), tenant, company, link, authorize, ct);

    public Task<WorkstationBrokerageSyncStatusDto> RunSyncAsync(
        Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto? request = null,
        CancellationToken ct = default,
        string? passportTenantId = null,
        string? passportCompanyId = null)
        => RunSerializedAsync(fundAccountId, request ?? new(), passportTenantId, passportCompanyId, null, null, ct);

    // Manual and scheduled reads share the gate that serializes account relinking.
    private async Task<WorkstationBrokerageSyncStatusDto> RunSerializedAsync(Guid fundAccountId,
        WorkstationBrokerageSyncRunRequestDto request, string? passportTenantId, string? passportCompanyId,
        WorkstationBrokerageAccountLinkDto? scheduledLink, Func<CancellationToken, Task<bool>>? authorize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gate = _accountGates.GetOrAdd(fundAccountId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncAccountAsync(fundAccountId, request, passportTenantId, passportCompanyId, ct,
                scheduledLink, authorize).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
