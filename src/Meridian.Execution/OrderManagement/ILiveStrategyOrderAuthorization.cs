using Meridian.Execution.Sdk;

namespace Meridian.Execution.OrderManagement;

/// <summary>Leases live authority until the gateway call starts. The lease never spans broker acknowledgement.</summary>
public interface ILiveStrategyOrderAuthorization
{
    /// <param name="terms">
    /// The order's side, size and identity, with the OMS's fresh-mark source, so an authorization
    /// that limits the run's capital can tell an opening order from a reduction. Null when the caller
    /// cannot supply them; an authorization with a capital budget then refuses the order.
    /// </param>
    Task<LiveStrategyOrderAuthorizationLease> AcquireAsync(
        string runId, string? strategyArtifactId, Guid? fundAccountId,
        string symbol, Func<decimal?> measureUsdNotional, CancellationToken ct,
        LiveStrategyOrderTerms? terms = null);
}

/// <summary>What a run-scoped capital check needs to know about the order being authorized.</summary>
/// <param name="OrderId">The OMS order id (the client order id). A working order with this id is the one being replaced.</param>
/// <param name="Side">Buy or sell.</param>
/// <param name="Quantity">Unsigned order quantity.</param>
/// <param name="MarkUsdPrice">
/// The OMS's fresh USD reference price for a symbol, or null when none is fresh. A held or working
/// symbol without one makes the run's exposure unmeasurable.
/// </param>
public sealed record LiveStrategyOrderTerms(
    string OrderId, OrderSide Side, decimal Quantity, Func<string, decimal?> MarkUsdPrice)
{
    /// <summary>
    /// The OMS's fresh USD reference price for trading a symbol on one side, or null when none is
    /// fresh. A run loss limit marks a long holding at what selling it would fetch and a short at
    /// what buying it back would cost. Null when the caller has no sided source; the loss limit then
    /// falls back to <see cref="MarkUsdPrice"/>.
    /// </summary>
    public Func<string, OrderSide, decimal?>? MarkUsdPriceForSide { get; init; }
}

public sealed class LiveStrategyOrderAuthorizationLease(
    string? refusal,
    IAsyncDisposable? authorityLock = null,
    string? reasonCode = null) : IAsyncDisposable
{
    public string? Refusal { get; } = refusal;

    /// <summary>A specific refusal code, when the authorization gives one; otherwise the caller's generic code applies.</summary>
    public string? ReasonCode { get; } = refusal is null ? null : reasonCode;

    public ValueTask DisposeAsync() => authorityLock?.DisposeAsync() ?? ValueTask.CompletedTask;
}
