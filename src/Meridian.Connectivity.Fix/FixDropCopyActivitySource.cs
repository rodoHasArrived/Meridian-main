using Meridian.Execution.Sdk;

namespace Meridian.Connectivity.Fix;

/// <summary>
/// Exposes the drop-copy book through Meridian's read-only brokerage activity seam, so existing
/// consumers (position and three-way reconciliation, activity import) can use FIX executions as
/// broker evidence. Balances and positions are not provided: a drop copy does not carry them.
/// </summary>
public sealed class FixDropCopyActivitySource : IBrokerageAccountCatalog, IBrokerageActivitySync
{
    private readonly FixDropCopySession _session;
    private readonly TimeProvider _time;

    public FixDropCopyActivitySource(FixDropCopySession session, TimeProvider? timeProvider = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        if (session.Engine is null)
            throw new ArgumentException("A drop-copy session with invalid configuration cannot serve activity.", nameof(session));
        _time = timeProvider ?? TimeProvider.System;
    }

    public string ProviderId => _session.Options.ProviderId;

    public string ProviderDisplayName => _session.Options.DisplayName;

    public Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var status = _session.GetStatus();
        IReadOnlyList<BrokerageExternalAccountDto> accounts =
        [
            new BrokerageExternalAccountDto(
                ProviderId,
                _session.Options.AccountId,
                _session.Options.DisplayName,
                status.State.ToString(),
                _session.Options.AccountCurrency,
                _time.GetUtcNow(),
                new Dictionary<string, string>
                {
                    ["source"] = "fix-drop-copy",
                    ["engine"] = $"{status.Engine} {status.EngineVersion}",
                    ["readOnly"] = "true"
                })
        ];
        return Task.FromResult(accounts);
    }

    public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
        => GetActivitySnapshotAsync(externalAccountId, since, null, ct);

    /// <summary>Supports an exact half-open window because every execution carries TransactTime.</summary>
    public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
        string externalAccountId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        if (!string.Equals(externalAccountId, _session.Options.AccountId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"FIX drop-copy provider '{ProviderId}' observes only its configured account; '{externalAccountId}' is not it.");
        var engine = _session.Engine!;
        if (engine.Fault is { } fault)
            throw new InvalidOperationException($"FIX drop-copy provider '{ProviderId}' is faulted: {fault}");

        var fills = engine.Book.GetFills(since, untilExclusive);
        var (orders, _) = engine.Book.GetOrders(since, untilExclusive);
        return Task.FromResult(new BrokerageActivitySnapshotDto(
            ProviderId,
            externalAccountId,
            _time.GetUtcNow(),
            orders,
            fills,
            CashTransactions: [])
        { CashTransactionsSupported = false });
    }
}
