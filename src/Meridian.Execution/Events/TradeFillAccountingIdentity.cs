using Meridian.Ledger;

namespace Meridian.Execution.Events;

/// <summary>Shared deterministic identities for runtime and canonical accounting lots.</summary>
internal static class TradeFillAccountingIdentity
{
    internal static Guid Create(string postingScope, Guid fillId, string component)
        => SecurityTradeIdentity.ForFill(postingScope, fillId, component);
}
