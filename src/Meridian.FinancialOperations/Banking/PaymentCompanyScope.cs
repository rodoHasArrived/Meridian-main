using Meridian.Contracts.Banking;
using Meridian.Contracts.Tenancy;

namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// Which company a payment belongs to, and who may therefore see and act on it. The company listing
/// and every entity route use this one rule. Ids compare trimmed and without regard to case, as the
/// PostgreSQL read does.
/// </summary>
public static class PaymentCompanyScope
{
    /// <summary>True when the payment records neither a tenant nor a company, so its owner is unknown.</summary>
    public static bool IsUnattributed(PendingPaymentDto payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return string.IsNullOrWhiteSpace(payment.TenantId) && string.IsNullOrWhiteSpace(payment.CompanyId);
    }

    /// <summary>True only when the caller's tenant and company are both resolved and both match.</summary>
    public static bool BelongsTo(PendingPaymentDto payment, string? tenantId, string? companyId)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return IsResolved(tenantId, companyId)
            && Same(payment.TenantId, tenantId)
            && Same(payment.CompanyId, companyId);
    }

    /// <summary>
    /// Whether an entity route may show or act on the payment. An unattributed payment stays reachable
    /// by entity id, as before companies were recorded; an attributed one is reachable only by its company.
    /// </summary>
    public static bool IsVisibleTo(PendingPaymentDto payment, string? tenantId, string? companyId)
        => IsUnattributed(payment) || BelongsTo(payment, tenantId, companyId);

    /// <summary>True when both ids name one concrete tenant and company.</summary>
    public static bool IsResolved(string? tenantId, string? companyId)
        => TenantReadPredicate.IsResolvedTenant(tenantId) && TenantReadPredicate.IsResolvedTenant(companyId);

    internal static CompanyPendingPayments SelectForCompany(
        IEnumerable<PendingPaymentDto> payments, string tenantId, string companyId)
    {
        if (!IsResolved(tenantId, companyId))
            throw new ArgumentException("A concrete tenant and company are required to list a company's payments.");

        var pending = payments.Where(static payment => payment.Status == PaymentApprovalStatus.Pending).ToArray();
        return new CompanyPendingPayments(
            pending.Where(payment => BelongsTo(payment, tenantId, companyId))
                .OrderBy(static payment => payment.InitiatedAt)
                .ThenBy(static payment => payment.PendingPaymentId)
                .ToArray(),
            pending.Any(IsUnattributed));
    }

    private static bool Same(string? owner, string? caller)
        => string.Equals(owner?.Trim(), caller?.Trim(), StringComparison.OrdinalIgnoreCase);
}
