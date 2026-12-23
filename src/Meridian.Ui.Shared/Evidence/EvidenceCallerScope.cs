using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Evidence;

/// <summary>
/// Resolves the signed-in tenant and company that evidence reads must be limited to.
/// </summary>
internal static class EvidenceCallerScope
{
    /// <summary>
    /// Returns the current caller's scope. Tenant and company are null only outside a signed-in
    /// request; the evidence routes refuse callers without both.
    /// </summary>
    public static WorkstationTenantContext Resolve(IServiceProvider services)
    {
        var accessor = services.GetService<IWorkstationTenantContextAccessor>();
        if (accessor is not null && accessor.TryGetCurrent(out var trustedScope))
        {
            return trustedScope;
        }

        var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext;
        return httpContext is null
            ? new WorkstationTenantContext(null, null, null, null, UserPermission.None)
            : HttpContextWorkstationTenantContextAccessor.Resolve(httpContext);
    }
}
