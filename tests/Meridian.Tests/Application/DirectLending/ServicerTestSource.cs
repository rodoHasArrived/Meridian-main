using Meridian.Application.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>Explicit synthetic source permissions for tests exercising the production admission policy.</summary>
internal static class ServicerTestSource
{
    internal const string BindingId = "northwind";
    internal const string AccountId = "origin-1";

    internal static DirectLendingServicerStatementService Create(
        IDirectLendingService lending, Guid[] loans, IServicerStatementBatchStore? store = null,
        bool includeSecondSource = false)
    {
        var binding = new ServicerSourceBinding("tenant", "entity", BindingId, AccountId,
            "fund-direct-lending", "cash-operating", loans);
        return new DirectLendingServicerStatementService(lending, store,
            new ServicerSourcePolicy(includeSecondSource ? [binding, binding with { SourceBindingId = "other-servicer" }] : [binding]));
    }
}
