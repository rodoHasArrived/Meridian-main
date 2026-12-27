using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging;

namespace Meridian.Risk;

/// <summary>
/// The production <see cref="ICircuitBreakerTripHandler"/>: sweeps the open order book through
/// the order manager's kill-switch cancel-all when an automated critical breach trips the
/// execution circuit breaker, and records the sweep's outcome on the execution audit trail —
/// the same sweep, and the same <c>controls/CircuitBreakerCancelAll</c> evidence, the operator
/// circuit-breaker endpoint produces. Outcome is what is audited, not invocation: a broker that
/// refuses cancellations is recorded as Partial/Failed, never absorbed as success.
/// </summary>
public sealed class KillSwitchSweepTripHandler : ICircuitBreakerTripHandler
{
    // Accessor rather than a constructed dependency: the OMS depends on the risk validator for
    // pre-trade checks, and the validator holds this handler, so resolving the order manager
    // eagerly would close a DI cycle. The OMS is resolved only when a trip actually fires.
    private readonly Func<IOrderManager?> _orderManagerAccessor;
    private readonly ILogger<KillSwitchSweepTripHandler> _logger;
    private readonly IRiskControlAuditWriter? _auditTrail;

    public KillSwitchSweepTripHandler(
        Func<IOrderManager?> orderManagerAccessor,
        ILogger<KillSwitchSweepTripHandler> logger,
        IRiskControlAuditWriter? auditTrail = null)
    {
        _orderManagerAccessor = orderManagerAccessor ?? throw new ArgumentNullException(nameof(orderManagerAccessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _auditTrail = auditTrail;
    }

    /// <inheritdoc />
    public Task OnCircuitBreakerTrippedAsync(string reason, string trippedBy, CancellationToken ct) =>
        OnCircuitBreakerTrippedAsync(reason, trippedBy, null, ct);

    public async Task OnCircuitBreakerTrippedAsync(string reason, string trippedBy, DateTimeOffset? openedAt, CancellationToken ct)
    {
        var orderManager = _orderManagerAccessor();
        if (orderManager is null)
        {
            // Mirrors the operator endpoint, which only sweeps when an order manager is
            // composed: no OMS means there is no tracked book to empty.
            _logger.LogWarning(
                "Circuit breaker tripped by {TrippedBy} but no order manager is composed; there is no open book to sweep",
                trippedBy);
            return;
        }

        // Only the sweep knows which orders it reached. A preliminary local
        // listing can fail independently and must never prevent cancellation.
        try
        {
            // A null sweep is an order manager that established nothing about the book. Fail
            // closed on it rather than dereferencing, exactly as the operator endpoint does.
            // The automated trip sweeps under kill-switch authority naming what tripped it, so each
            // cancellation's audit record says who acted, not just that something did.
            var killSwitch = OrderSubmissionAuthority.ForKillSwitch(
                string.IsNullOrWhiteSpace(trippedBy) ? "circuit-breaker" : trippedBy,
                $"circuit-breaker-trip-{Guid.NewGuid():N}");
            var sweep = await orderManager.CancelAllAsync(new OrderCancelAllCommand(killSwitch), ct).ConfigureAwait(false)
                ?? KillSwitchSweepResult.Unestablished();

            // Outcome, not invocation: the catch below fires only on a thrown exception, so a
            // broker that merely refuses a cancellation still lands in this branch and is
            // reported by what survived.
            if (sweep.RequiresOperatorAction)
            {
                _logger.LogError(
                    "Circuit breaker tripped by {TrippedBy} but the cancel-all sweep did not establish an empty broker book: {StillWorking} order(s) still working, broker view unavailable: {BrokerViewUnavailable}, broker listing uncertified: {BrokerListingUncertified}; manual cancellation or broker verification is required",
                    trippedBy,
                    sweep.StillWorking.Count,
                    sweep.BrokerViewUnavailable,
                    sweep.BrokerListingUncertified);
            }
            else
            {
                _logger.LogInformation(
                    "Circuit breaker tripped by {TrippedBy}; cancel-all emptied the book of {Count} open order(s)",
                    trippedBy,
                    sweep.Requested);
            }

            if (_auditTrail is not null)
            {
                await _auditTrail.RecordCircuitBreakerSweepAsync(
                        sweep.Outcome.ToString(),
                        actor: trippedBy,
                        message: sweep.Describe(),
                        reason: reason,
                        requiresOperatorAction: sweep.RequiresOperatorAction,
                        openedAt: openedAt,
                        ct: CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Circuit breaker tripped by {TrippedBy} but the cancel-all sweep failed; open orders may remain working",
                trippedBy);
            if (_auditTrail is not null)
            {
                await _auditTrail.RecordCircuitBreakerSweepAsync(
                        "Failed",
                        actor: trippedBy,
                        message: "Kill-switch cancel-all failed. Check the broker book because manual cancellation is required.",
                        reason: exception.Message,
                        requiresOperatorAction: true,
                        openedAt: openedAt,
                        ct: CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }
}
