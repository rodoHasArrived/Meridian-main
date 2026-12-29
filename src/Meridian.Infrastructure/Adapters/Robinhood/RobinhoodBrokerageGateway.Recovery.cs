using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Infrastructure.Adapters.Robinhood;

public sealed partial class RobinhoodBrokerageGateway
{
    // ── Restart recovery ──────────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Without retained broker identities a cancelled order is ambiguous: Robinhood amends by
    /// cancel and resubmit and does not link the two, so a cancelled original may have a working
    /// successor this lookup cannot see. That case is reported as unresolved.
    /// </remarks>
    public async Task<ExecutionReport?> GetOrderForRecoveryAsync(string clientOrderId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientOrderId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureConnected();
        var generation = ConnectionGeneration;
        using var client = CreateHttpClient();
        if (_orderChains.TryGetValue(clientOrderId, out var known))
            return await ObserveKnownChainAsync(client, known, retainedOrder: null, generation, ct).ConfigureAwait(false);

        var found = await FindOrderByReferenceAsync(client, clientOrderId, ct).ConfigureAwait(false);
        if (found is null || found.Status == OrderStatus.Cancelled || !HasCompleteExecutionFields(found))
            return null;
        return InstallRecoveredChain(clientOrderId, found, found.Quantity, priorChainBrokerOrderIds: [],
            priorFilledQuantity: 0m, priorFilledNotional: 0m, generation);
    }

    /// <inheritdoc />
    public async Task<ExecutionReport?> GetOrderForRecoveryAsync(
        string clientOrderId,
        OrderState retainedOrder,
        string? activeBrokerOrderId,
        IReadOnlyList<string> priorChainBrokerOrderIds,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientOrderId);
        ArgumentNullException.ThrowIfNull(retainedOrder);
        ArgumentNullException.ThrowIfNull(priorChainBrokerOrderIds);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureConnected();
        // Evidence read under one connection epoch must not be installed under another.
        var generation = ConnectionGeneration;
        using var client = CreateHttpClient();
        if (_orderChains.TryGetValue(clientOrderId, out var known))
            return await ObserveKnownChainAsync(client, known, retainedOrder, generation, ct).ConfigureAwait(false);

        OrderSnapshot? active;
        decimal priorQuantity = 0m, priorNotional = 0m;
        if (string.IsNullOrWhiteSpace(activeBrokerOrderId))
        {
            // No acknowledgement was retained, so no amendment can have been dispatched: the
            // client reference identifies the only order there can be. Earlier chain members
            // without a current one are contradictory evidence.
            if (priorChainBrokerOrderIds.Count > 0)
                return null;
            active = await FindOrderByReferenceAsync(client, clientOrderId, ct).ConfigureAwait(false);
        }
        else
        {
            active = await ReadOrderSnapshotAsync(client, activeBrokerOrderId, ct).ConfigureAwait(false);
            if (priorChainBrokerOrderIds.Count == 0)
            {
                // An unamended order is the one submitted under the client reference.
                if (active is not null && !string.Equals(active.RefId, clientOrderId, StringComparison.Ordinal))
                    return null;
            }
            else
            {
                if (priorChainBrokerOrderIds.Contains(activeBrokerOrderId, StringComparer.Ordinal)
                    || await ReadPriorChainFillsAsync(client, priorChainBrokerOrderIds, retainedOrder, ct).ConfigureAwait(false)
                        is not { } prior)
                    return null;
                (priorQuantity, priorNotional) = prior;
            }
        }

        // Each replacement is sized as the amended total less the fills confirmed before it, so
        // the chain's earlier fills plus the current member's quantity must be the retained total.
        if (active is null
            || !string.Equals(active.Symbol, retainedOrder.Symbol, StringComparison.OrdinalIgnoreCase)
            || active.Side != retainedOrder.Side
            || !HasCompleteExecutionFields(active)
            || priorQuantity + active.Quantity != retainedOrder.Quantity)
            return null;

        return InstallRecoveredChain(clientOrderId, active, retainedOrder.Quantity, priorChainBrokerOrderIds,
            priorQuantity, priorNotional, generation);
    }

    private ExecutionReport InstallRecoveredChain(
        string clientOrderId, OrderSnapshot active, decimal totalQuantity,
        IReadOnlyList<string> priorChainBrokerOrderIds, decimal priorFilledQuantity, decimal priorFilledNotional,
        long generation)
    {
        if (generation != ConnectionGeneration)
            throw new InvalidDataException("Robinhood connection changed while recovering the order.");
        // Installed before the report is returned so the poll resumes observing a working order.
        var chain = _orderChains.GetOrAdd(clientOrderId, _ => new OrderChain(active, clientOrderId, totalQuantity)
        {
            PriorFilledQuantity = priorFilledQuantity,
            PriorFilledNotional = priorFilledNotional
        });
        _orderChains[active.Id] = chain;
        foreach (var priorId in priorChainBrokerOrderIds)
            _orderChains[priorId] = chain;
        return BuildOrderReport(chain, chain.Snapshot);
    }

    private async Task<ExecutionReport?> ObserveKnownChainAsync(
        HttpClient client, OrderChain chain, OrderState? retainedOrder, long generation, CancellationToken ct)
    {
        await chain.OperationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // An unconfirmed replacement is settled by amendment recovery, not by this lookup.
            if (chain.HasUnconfirmedReplacement)
                return null;
            var observed = await ReadOrderSnapshotAsync(client, chain.ActiveBrokerId, ct).ConfigureAwait(false);
            if (observed is null)
                return null;
            var merged = MergeObservation(chain.Snapshot, observed);
            if (!HasCompleteExecutionFields(merged)
                || retainedOrder is not null
                    && (!string.Equals(merged.Symbol, retainedOrder.Symbol, StringComparison.OrdinalIgnoreCase)
                        || merged.Side != retainedOrder.Side))
                return null;
            if (generation != ConnectionGeneration)
                throw new InvalidDataException("Robinhood connection changed while recovering the order.");
            chain.Snapshot = merged;
            return BuildOrderReport(chain, merged);
        }
        finally
        {
            chain.OperationGate.Release();
        }
    }

    private static bool HasCompleteExecutionFields(OrderSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(snapshot.Id)
        && snapshot.Quantity > 0m
        && snapshot.FilledQuantity is { } filled && filled >= 0m && filled <= snapshot.Quantity
        && (filled == 0m || snapshot.AverageFillPrice is > 0m);

    /// <summary>
    /// Finds the one order submitted under a client reference, on either the equity or the option
    /// route. Every state and every page is read: an empty page is not proof the order does not
    /// exist, and a first match is not proof it is the only one. Null means unresolved.
    /// </summary>
    private async Task<OrderSnapshot?> FindOrderByReferenceAsync(HttpClient client, string reference, CancellationToken ct)
    {
        var matches = new Dictionary<string, OrderSnapshot>(StringComparer.Ordinal);
        try
        {
            foreach (var path in ReferenceSearchPaths)
            {
                string? next = $"{BaseUrl}{path}?ref_id={Uri.EscapeDataString(reference)}";
                var visited = new HashSet<string>(StringComparer.Ordinal);
                for (var page = 0; next is not null; page++)
                {
                    if (page >= 100 || !TryBuildTrustedRobinhoodUri(next, out var uri) || uri.AbsolutePath != path
                        || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo) || !visited.Add(uri.AbsoluteUri))
                        return null;
                    using var response = await client.GetAsync(uri, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        return null;
                    OrderSnapshot[] orders;
                    if (path == "/orders/")
                    {
                        var result = await response.Content.ReadFromJsonAsync(
                            RobinhoodBrokerageSerializerContext.Default.RobinhoodOrderListResponse, ct).ConfigureAwait(false);
                        if (result?.Results is null)
                            return null;
                        orders = [.. result.Results.Select(ToOrderSnapshot)];
                        next = result.Next;
                    }
                    else
                    {
                        var result = await response.Content.ReadFromJsonAsync(
                            RobinhoodBrokerageSerializerContext.Default.RobinhoodOptionOrderListResponse, ct).ConfigureAwait(false);
                        if (result?.Results is null)
                            return null;
                        orders = [.. result.Results.Select(ToOrderSnapshot)];
                        next = result.Next;
                    }

                    foreach (var candidate in orders.Where(order => order.RefId == reference))
                    {
                        if (string.IsNullOrWhiteSpace(candidate.Id))
                            return null;
                        matches[candidate.Id] = matches.TryGetValue(candidate.Id, out var prior)
                            ? MergeObservation(prior, candidate)
                            : candidate;
                    }

                    if (matches.Count > 1)
                        return null;
                    if (string.IsNullOrWhiteSpace(next))
                        next = null;
                }
            }

            if (matches.Count != 1)
                return null;
            // The list can lag the order; the single-order read is the current state.
            var found = matches.Values.Single();
            var current = await ReadOrderSnapshotAsync(client, found.Id, ct).ConfigureAwait(false);
            return current is null || current.RefId != reference ? null : MergeObservation(found, current);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning("Robinhood order lookup by reference {ReferenceHash} is unresolved ({FailureType}).",
                Sha256Digest.ComputeUtf8(reference), ex.GetType().Name);
            return null;
        }
    }

    private static readonly string[] ReferenceSearchPaths = ["/orders/", "/options/orders/"];
}
