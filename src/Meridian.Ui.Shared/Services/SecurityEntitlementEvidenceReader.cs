using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

internal sealed record SecurityEntitlementEvidence(
    IReadOnlyList<DataVendorEntitlementDto> Entitlements, string? Unavailable = null);

/// <summary>Restrict retained license details before exposing any names, contracts or counts.</summary>
internal sealed class SecurityEntitlementEvidenceReader(IDataVendorEntitlementService? entitlements)
{
    public async Task<SecurityEntitlementEvidence> ReadAsync(
        WorkspaceReadContext context, Guid securityId, string? accountId, ILogger logger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (entitlements is null)
            return new([], "Vendor entitlement evidence is unavailable on this host.");

        try
        {
            var rows = await entitlements.GetAllAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new(rows.Where(row => (!row.SecurityId.HasValue || row.SecurityId == securityId)
                && string.IsNullOrWhiteSpace(row.ClientId)
                && Matches(row.FundProfileId, context.FundProfileId)
                && Matches(row.AccountId, accountId)
                && row.EffectiveFrom <= context.AsOfUtc
                && row.CreatedAt <= context.AsOfUtc)
                .Select(row => AtReadTime(row, context.AsOfUtc))
                .ToArray());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(ex, "Entitlements unavailable for security {SecurityId}", securityId);
            return new([], "Vendor entitlement evidence is temporarily unavailable.");
        }
    }

    private static DataVendorEntitlementDto AtReadTime(DataVendorEntitlementDto row, DateTimeOffset asOf)
    {
        // A cached Active state cannot extend an agreement. A terminal or pending state is
        // never upgraded just because its date is still within the renewal window.
        if (row.EffectiveTo is not { } end)
            return row;
        if (end < asOf)
            return row with { Status = DataVendorEntitlementStatus.Expired };
        return row.Status == DataVendorEntitlementStatus.Active && (end - asOf).TotalDays <= row.RenewalReminderDays
            ? row with { Status = DataVendorEntitlementStatus.ExpiringSoon }
            : row;
    }

    internal static bool Matches(string? binding, string? selected) =>
        string.IsNullOrWhiteSpace(binding)
        || string.Equals(binding.Trim(), selected?.Trim(), StringComparison.OrdinalIgnoreCase);
}
