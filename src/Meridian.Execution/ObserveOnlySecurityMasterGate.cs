using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Logging;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution;

/// <summary>
/// Runs the Security Master identity check on every order and reports what enforcement would have done,
/// without changing the order: it never refuses, and it never supplies an identity, so fills keep
/// posting to the accounts they post to today. A slow or failing Security Master cannot hold an order.
/// </summary>
/// <remarks><see cref="SecurityMasterGateMode.Enforce"/> replaces it with <see cref="SecurityMasterGate"/>.</remarks>
public sealed class ObserveOnlySecurityMasterGate(ISecurityMasterGate inner, ILogger<ObserveOnlySecurityMasterGate> logger) : ISecurityMasterGate
{
    /// <summary>The longest an observation may delay an order.</summary>
    internal static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(2);

    private readonly ISecurityMasterGate _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly ILogger<ObserveOnlySecurityMasterGate> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    internal ObserveOnlySecurityMasterGate ForPaperOrders() =>
        new(SecurityMasterGateFactory.ForPaperOrders(_inner), _logger);

    /// <inheritdoc />
    public async Task<SecurityMasterGateResult> CheckAsync(string symbol, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ObservationLimit);
            var observed = await _inner.CheckAsync(symbol, limit.Token).WaitAsync(ObservationLimit, ct).ConfigureAwait(false);
            if (!observed.IsApproved)
            {
                _logger.LogWarning(
                    "Security Master gate (observe only): order for '{Symbol}' would be refused under enforcement: {Reason}",
                    LogSanitizer.Sanitize(symbol), LogSanitizer.Sanitize(observed.Reason));
            }
            else if (observed.SecurityId is null)
            {
                _logger.LogWarning(
                    "Security Master gate (observe only): '{Symbol}' was approved without a SecurityId, so its fills would lack one",
                    LogSanitizer.Sanitize(symbol));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "Security Master gate (observe only): the identity check for '{Symbol}' failed; the order is unaffected",
                LogSanitizer.Sanitize(symbol));
        }

        return new SecurityMasterGateResult(true);
    }
}

/// <summary>Stands in when the host has no Security Master: nothing can be identified, so nothing is approved.</summary>
internal sealed class UnavailableSecurityMasterGate : ISecurityMasterGate
{
    internal const string Reason = "The Security Master is not configured on this host, so the order's security cannot be identified.";

    public Task<SecurityMasterGateResult> CheckAsync(string symbol, CancellationToken ct = default)
        => Task.FromResult(new SecurityMasterGateResult(false, Reason));
}

/// <summary>Composes the gate for the configured mode. Both hosts register it through <c>AddBrokerageExecution</c>.</summary>
internal static class SecurityMasterGateFactory
{
    internal static ISecurityMasterGate ForPaperOrders(ISecurityMasterGate gate) => gate switch
    {
        SecurityMasterGate enforcing => enforcing.ForPaperOrders(),
        ObserveOnlySecurityMasterGate observing => observing.ForPaperOrders(),
        _ => gate
    };

    internal static ISecurityMasterGate Create(IServiceProvider services)
    {
        var resolver = services.GetService<ISecurityResolver>();
        ISecurityMasterGate gate = resolver is null
            ? new UnavailableSecurityMasterGate()
            : new SecurityMasterGate(resolver, services.GetRequiredService<ILogger<SecurityMasterGate>>());
        return services.GetRequiredService<BrokerageConfiguration>().SecurityMasterGateMode switch
        {
            SecurityMasterGateMode.Enforce => gate,
            SecurityMasterGateMode.ObserveOnly => new ObserveOnlySecurityMasterGate(
                gate, services.GetRequiredService<ILogger<ObserveOnlySecurityMasterGate>>()),
            var unknown => throw new InvalidOperationException($"Unknown Security Master gate mode '{unknown}'.")
        };
    }
}
