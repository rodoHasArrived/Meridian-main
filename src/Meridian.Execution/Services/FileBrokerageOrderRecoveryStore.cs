using System.Text.Json;
using Meridian.Execution.Sdk;
using Meridian.Execution.Serialization;

namespace Meridian.Execution.Services;

/// <summary>
/// Durable broker-dispatch identities and their last completely processed order state.
/// A write must succeed before dispatch; unreadable or foreign evidence fails startup closed.
/// </summary>
public sealed partial class FileBrokerageOrderRecoveryStore
{
    private readonly string _path;
    private readonly object _sync = new();
    private readonly Dictionary<string, RetainedBrokerageOrder> _orders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BrokerageOrderTombstone> _tombstones = new(StringComparer.Ordinal);

    public FileBrokerageOrderRecoveryStore(string path, string gatewayId)
        : this(path, gatewayId, DefaultJournalEntryLimit)
    {
    }

    internal FileBrokerageOrderRecoveryStore(string path, string gatewayId, int journalEntryLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        _path = Path.GetFullPath(path);
        GatewayId = gatewayId;
        _journalEntryLimit = journalEntryLimit;
        LoadRetained();
    }

    private void RestoreSnapshot(string? text)
    {
        if (text is null)
            return;

        var snapshot = JsonSerializer.Deserialize(text, ExecutionJsonContext.Default.BrokerageOrderRecoverySnapshot)
            ?? throw new InvalidDataException("Brokerage order recovery snapshot is empty.");
        if (snapshot.Version is not (1 or 2 or JournaledSnapshotVersion) || snapshot.Orders is null
            || (snapshot.Version >= 2 && snapshot.Tombstones is null)
            || (snapshot.Version == JournaledSnapshotVersion && snapshot.JournalGeneration is not > 0)
            || !string.Equals(snapshot.GatewayId, GatewayId, StringComparison.Ordinal))
            throw new InvalidDataException("Brokerage order recovery snapshot belongs to a different gateway or unsupported version.");
        ScopeIdentity = snapshot.ScopeIdentity;
        _generation = snapshot.Version == JournaledSnapshotVersion ? snapshot.JournalGeneration!.Value : 0;
        foreach (var order in snapshot.Orders)
        {
            ValidateOrder(order);
            if (!_orders.TryAdd(order.State.OrderId, order))
                throw new InvalidDataException("Brokerage order recovery snapshot contains missing or duplicate order identities.");
        }
        foreach (var tombstone in snapshot.Tombstones ?? [])
        {
            ValidateTombstone(tombstone);
            if (_orders.ContainsKey(tombstone.OrderId) || !_tombstones.TryAdd(tombstone.OrderId, tombstone))
                throw new InvalidDataException("Brokerage recovery tombstones contain invalid or duplicate terminal identities.");
        }
    }

    private static void ValidateOrder(RetainedBrokerageOrder? order)
    {
        if (order is null || order.State is null || string.IsNullOrWhiteSpace(order.State.OrderId)
            || string.IsNullOrWhiteSpace(order.State.Symbol) || order.State.Quantity <= 0m
            || order.State.FilledQuantity < 0m || order.State.FilledQuantity > order.State.Quantity)
            throw new InvalidDataException("Brokerage order recovery evidence contains a missing or invalid order.");
        if (order.PendingAmendment is { } pending &&
            (pending.Original is null || pending.Proposed is null
                || pending.Original.OrderId != order.State.OrderId || pending.Proposed.OrderId != order.State.OrderId
                || pending.Original.Symbol != order.State.Symbol || pending.Proposed.Symbol != order.State.Symbol
                || pending.Original.Side != order.State.Side || pending.Proposed.Side != order.State.Side
                || pending.Original.Quantity <= 0m || pending.Proposed.Quantity <= 0m))
            throw new InvalidDataException("Retained amendment terms do not belong to their order.");
    }

    private static void ValidateTombstone(BrokerageOrderTombstone? tombstone)
    {
        if (tombstone is null || string.IsNullOrWhiteSpace(tombstone.OrderId)
            || tombstone.Quantity <= 0m || tombstone.FilledQuantity < 0m
            || tombstone.FilledQuantity > tombstone.Quantity
            || !IsCompactableTerminalState(tombstone.Status, tombstone.Quantity, tombstone.FilledQuantity))
            throw new InvalidDataException("Brokerage recovery tombstones contain invalid or duplicate terminal identities.");
    }

    public string GatewayId { get; }

    public string? ScopeIdentity { get; private set; }

    /// <summary>Bind retained identities to the broker-verified account and trading environment.</summary>
    public void BindScope(string scopeIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeIdentity);
        lock (_sync)
        {
            if (ScopeIdentity is not null && !string.Equals(ScopeIdentity, scopeIdentity, StringComparison.Ordinal))
                throw new InvalidOperationException("Retained brokerage orders belong to a different broker account or trading environment.");
            if (ScopeIdentity is null && (_orders.Count > 0 || _tombstones.Count > 0))
                throw new InvalidOperationException("Retained brokerage orders lack verified account and environment scope.");
            if (ScopeIdentity is null)
                _journalLength = 0; // The scope is retained by the snapshot, so the next mutation must write one.
            ScopeIdentity = scopeIdentity;
        }
    }

    public void RequireRecovery(string orderId)
    {
        lock (_sync)
        {
            if (_tombstones.ContainsKey(orderId))
                throw new InvalidOperationException("A compacted brokerage order cannot be reopened for recovery.");
            if (_orders.TryGetValue(orderId, out var order))
                Save(order with { RequiresRecovery = true });
        }
    }

    public IReadOnlyList<RetainedBrokerageOrder> Load()
    {
        lock (_sync)
            return _orders.Values.ToArray();
    }

    /// <summary>Terminal client identities retained to prevent submission after full-state eviction.</summary>
    public IReadOnlyList<BrokerageOrderTombstone> LoadTombstones()
    {
        lock (_sync)
            return _tombstones.Values.ToArray();
    }

    /// <summary>
    /// Atomically replaces safe terminal state with its permanent client-identity tombstone.
    /// Cancelled, expired, uncertain, and partially filled orders retain full recovery evidence.
    /// </summary>
    public bool TryCompact(string orderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        lock (_sync)
        {
            if (!_orders.TryGetValue(orderId, out var order) || order.RequiresRecovery || order.PendingAmendment is not null
                || !IsCompactableTerminalState(order.State.Status, order.State.Quantity, order.State.FilledQuantity)
                || (order.State.Status == OrderStatus.Rejected && !string.IsNullOrWhiteSpace(order.BrokerOrderId)))
                return false;

            var state = order.State;
            var tombstone = new BrokerageOrderTombstone(state.OrderId, state.Status, state.Quantity, state.FilledQuantity)
            { BrokerOrderAliases = order.BrokerOrderAliases };
            Persist(order: null, tombstone);
            _orders.Remove(orderId);
            _tombstones[orderId] = tombstone;
            return true;
        }
    }

    public void Save(RetainedBrokerageOrder order)
    {
        lock (_sync)
        {
            if (_tombstones.ContainsKey(order.State.OrderId))
                throw new InvalidOperationException("A compacted brokerage order identity cannot be overwritten.");
            // Concurrent acknowledgement and stream paths must never persist a fill regression.
            if (_orders.TryGetValue(order.State.OrderId, out var previous)
                && previous.State.FilledQuantity > order.State.FilledQuantity)
                order = order with { State = previous.State };
            Persist(order, tombstone: null);
            _orders[order.State.OrderId] = order;
        }
    }

    private static bool IsCompactableTerminalState(OrderStatus status, decimal quantity, decimal filledQuantity) =>
        quantity > 0m && ((status == OrderStatus.Filled && filledQuantity == quantity)
            || (status == OrderStatus.Rejected && filledQuantity == 0m));
}

public sealed record RetainedBrokerageOrder(OrderState State, string? BrokerOrderId, bool RequiresRecovery)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingOrderAmendment? PendingAmendment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresAmendmentRecovery { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? BrokerOrderAliases { get; init; }
}

/// <summary>Minimal terminal identity that permanently reserves a dispatched client order id.</summary>
public sealed record BrokerageOrderTombstone(string OrderId, OrderStatus Status, decimal Quantity, decimal FilledQuantity)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? BrokerOrderAliases { get; init; }
}

internal sealed record BrokerageOrderRecoverySnapshot(
    int Version,
    string GatewayId,
    RetainedBrokerageOrder[] Orders,
    string? ScopeIdentity = null,
    BrokerageOrderTombstone[]? Tombstones = null,
    long? JournalGeneration = null);
