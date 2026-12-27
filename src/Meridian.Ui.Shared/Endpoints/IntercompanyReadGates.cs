using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>How a book-scoped read check ended. Callers map each outcome to the response they return today.</summary>
internal enum IntercompanyBookGateOutcome { Allowed, NotFound, Forbidden, Unavailable }

internal readonly record struct IntercompanyBookGateResult(IntercompanyBookGateOutcome Outcome, LedgerBookRecord? Book)
{
    public static IntercompanyBookGateResult Allowed(LedgerBookRecord book) => new(IntercompanyBookGateOutcome.Allowed, book);
    public static readonly IntercompanyBookGateResult NotFound = new(IntercompanyBookGateOutcome.NotFound, null);
    public static readonly IntercompanyBookGateResult Forbidden = new(IntercompanyBookGateOutcome.Forbidden, null);
    public static readonly IntercompanyBookGateResult Unavailable = new(IntercompanyBookGateOutcome.Unavailable, null);
}

/// <summary>
/// Book-scoped read checks shared by the intercompany endpoints. Each method is the check one
/// existing endpoint family already applied, moved here without change, so other read surfaces
/// can apply exactly the same rule. The checks intentionally differ from one another; do not
/// unify them here without an explicit authorization decision.
/// </summary>
/// <remarks>
/// Balance confirmations are not listed here: <c>IntercompanyBalanceConfirmationService</c>
/// enforces their access and the endpoint maps its exceptions.
/// </remarks>
internal static class IntercompanyReadGates
{
    /// <summary>
    /// The tenant holds the book's fund profile and, when the profile has a company, it matches the
    /// caller's company ignoring case. Used by proposals, breaks, accruals, fees, accrual schedules
    /// and confirmation close policies.
    /// </summary>
    internal static async Task<bool> TenantHeldBookAsync(HttpContext context, Guid bookId)
    {
        var journals = context.RequestServices.GetService<ILedgerJournalStore>();
        var registry = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        if (journals is null || registry is null)
            return false;
        var book = await journals.GetLedgerBookAsync(bookId, context.RequestAborted).ConfigureAwait(false);
        var owner = book is null ? null : await registry.ResolveAsync(book.FundProfileId, context.RequestAborted).ConfigureAwait(false);
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return owner is not null && owner.IsHeldBy(scope.TenantId)
            && (owner.CompanyId is null || string.Equals(owner.CompanyId, scope.CompanyId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An entity book held by the tenant and company (exact match), with ManageLedgerReports scoped
    /// to the book's legal entity or AdminMaintenance. Used by accounting-profile selection by book.
    /// </summary>
    internal static async Task<LedgerBookRecord?> EntityScopedManageBookAsync(HttpContext context, Guid bookId)
    {
        if (!EndpointAuthorization.HasAnyPermission(context, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance))
            return null;
        var journals = context.RequestServices.GetService<ILedgerJournalStore>();
        var owners = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        if (journals is null || owners is null)
            return null;
        var book = await journals.GetLedgerBookAsync(bookId, context.RequestAborted).ConfigureAwait(false);
        if (book is null || book.FundStructureNodeKind != FundStructureNodeKindDto.Entity)
            return null;
        var owner = await owners.ResolveAsync(book.FundProfileId, context.RequestAborted).ConfigureAwait(false);
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (owner is null || !owner.IsHeldBy(scope.TenantId)
            || !string.Equals(owner.CompanyId, scope.CompanyId, StringComparison.Ordinal))
            return null;
        if (!EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
            && !await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageLedgerReports,
                AccessScopeKindDto.LegalEntity, book.FundStructureNodeId, context.RequestAborted).ConfigureAwait(false))
            return null;
        return book;
    }

    /// <summary>
    /// The agreement journal-lines check: an entity book of either party, held by the tenant and
    /// company (exact match), with View or ManageLedgerReports scoped to the book's legal entity, or
    /// AdminMaintenance. A book outside the agreement or the tenant is reported as not found.
    /// </summary>
    internal static async Task<IntercompanyBookGateResult> AgreementJournalBookAsync(
        HttpContext context, IntercompanyAgreementDetailDto detail, Guid ledgerBookId)
    {
        var ledger = context.RequestServices.GetService<ILedgerJournalStore>();
        var tenancy = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        if (ledger is null || tenancy is null)
            return IntercompanyBookGateResult.Unavailable;
        var book = await ledger.GetLedgerBookAsync(ledgerBookId, context.RequestAborted).ConfigureAwait(false);
        if (book is null || book.FundStructureNodeKind != FundStructureNodeKindDto.Entity
            || book.FundStructureNodeId != detail.PartyOneId && book.FundStructureNodeId != detail.PartyTwoId)
            return IntercompanyBookGateResult.NotFound;
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var owner = await tenancy.ResolveAsync(book.FundProfileId, context.RequestAborted).ConfigureAwait(false);
        if (owner is null || !owner.IsHeldBy(scope.TenantId)
            || !string.Equals(owner.FundProfileId, book.FundProfileId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(owner.CompanyId, scope.CompanyId, StringComparison.Ordinal))
            return IntercompanyBookGateResult.NotFound;
        var permission = EndpointAuthorization.HasPermission(context, UserPermission.ManageLedgerReports)
            ? UserPermission.ManageLedgerReports : UserPermission.ViewLedgerReports;
        if (!EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance)
            && !await EndpointAuthorization.HasScopedPermissionAsync(context, permission,
                AccessScopeKindDto.LegalEntity, book.FundStructureNodeId, context.RequestAborted).ConfigureAwait(false))
            return IntercompanyBookGateResult.Forbidden;
        return IntercompanyBookGateResult.Allowed(book);
    }

    /// <summary>
    /// The work-queue book check: the book is held by the tenant and company (exact match), and any
    /// supplied fund profile or entity filter matches the book. Returns null when the caller must
    /// be refused. The caller still enters <c>IntercompanyLedgerReadPermissionScope</c>.
    /// </summary>
    internal static async Task<LedgerBookRecord?> WorkQueueBookAsync(HttpContext context, ILedgerJournalStore journals,
        IFundProfileTenancyRegistry ownership, Guid bookId, string? fundProfileId, Guid? entityId)
    {
        var caller = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var book = await journals.GetLedgerBookAsync(bookId, context.RequestAborted);
        var owner = book is null ? null : await ownership.ResolveAsync(book.FundProfileId, context.RequestAborted);
        if (book is null || owner is null || !owner.IsHeldBy(caller.TenantId)
            || !string.Equals(owner.CompanyId, caller.CompanyId, StringComparison.Ordinal)
            || fundProfileId is not null && !string.Equals(fundProfileId, book.FundProfileId, StringComparison.Ordinal)
            || entityId.HasValue && entityId != book.FundStructureNodeId)
            return null;
        return book;
    }
}
