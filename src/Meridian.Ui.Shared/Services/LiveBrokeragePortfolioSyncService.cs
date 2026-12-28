using System.Collections.Concurrent;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution;
using Meridian.Contracts.Workstation;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>Account-scoped execution evidence; never substitutes for the accounting import projection.</summary>
public sealed record LiveBrokeragePortfolioStatus(
    Guid FundAccountId,
    string ProviderId,
    string? ExternalAccountId,
    bool IsConnected,
    bool IsFresh,
    bool IsComplete,
    bool IsConsistent,
    bool IsReconciled,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessfulSyncAt,
    BrokeragePortfolioSnapshotDto? Snapshot,
    BrokerageExecutionReconciliationReport? Reconciliation,
    IReadOnlyList<string> BlockingReasons) : IBrokerageExposureReadiness
{
    internal BrokerageReadinessContract? Contract { get; init; }
    internal bool IsOption(string? assetClass) => Contract?.IsOption(assetClass) == true;

    internal IReadOnlyDictionary<string, LiveBrokeragePortfolioSyncService.ObservedOptionContract> OptionContracts { get; init; }
        = new Dictionary<string, LiveBrokeragePortfolioSyncService.ObservedOptionContract>(StringComparer.OrdinalIgnoreCase);

    public bool IsReady => IsConnected && IsFresh && IsComplete && IsConsistent && IsReconciled
        && BlockingReasons.Count == 0;
}

/// <summary>
/// Publishes a live account only after complete portfolio evidence and OMS reconciliation agree.
/// Restart, disconnect, stale evidence, and subsequent order/fill changes require a fresh sync.
/// No cached snapshot is restored as trading authority after a restart.
/// </summary>
public sealed partial class LiveBrokeragePortfolioSyncService : IOrderAccountPermissionSource, IBrokerageExposureSource
{
    private readonly Func<IBrokerageGateway?> _gatewayAccessor;
    private readonly Func<IOrderManager?> _orderManagerAccessor;
    private readonly BrokerageExecutionReconciliationService _reconciliation;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _maxAge;
    private readonly Guid _hostEpoch = Guid.NewGuid();
    private readonly ISecurityMasterQueryService? _securityMaster;
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, AccountBinding> _bindings = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public LiveBrokeragePortfolioSyncService(
        Func<IBrokerageGateway?> gatewayAccessor,
        Func<IOrderManager?> orderManagerAccessor,
        BrokerageExecutionReconciliationService reconciliation,
        TimeProvider? timeProvider = null,
        TimeSpan? maxAge = null,
        ISecurityMasterQueryService? securityMaster = null)
    {
        _gatewayAccessor = gatewayAccessor;
        _orderManagerAccessor = orderManagerAccessor;
        _reconciliation = reconciliation;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _securityMaster = securityMaster;
        _maxAge = maxAge ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_maxAge, TimeSpan.Zero);
    }

    internal StudyReviews Reviews { get; } = new();

    internal IReadOnlyList<OrderState> StudyOrders(Guid account, BrokeragePortfolioSnapshotDto observation)
    {
        if (!_entries.TryGetValue(account, out var entry) || !ReferenceEquals(entry.Status.Snapshot, observation)
            || entry.CapturedOrders is null || !GetStatus(account).IsReady)
            throw new InvalidDataException("Portfolio reconciliation changed. Refresh the study.");
        return entry.CapturedOrders.Where(o => o.FundAccountId == account).ToArray();
    }

    internal bool MatchesStudyGateway(IExecutionGateway? gateway, IOrderManager? orders) =>
        gateway is not null && orders is not null && ReferenceEquals(gateway, _gatewayAccessor())
            && ReferenceEquals(orders, _orderManagerAccessor());

    public bool IsActive => _gatewayAccessor() is not null;

    internal bool SupportsReadiness(string? provider) =>
        _gatewayAccessor() is { } gateway && Evidence(gateway) is { } evidence && evidence.Supports(provider);

    internal bool CanRecover(WorkstationBrokerageSyncStatusDto link) =>
        link.IsLinked && Evidence(_gatewayAccessor()) is { } evidence && evidence.Supports(link.ProviderId) &&
        (evidence.SupportsLegacyLinks || link.LinkId is { } id && id != Guid.Empty);

    private static BrokerageReadinessContract? Evidence(IBrokerageGateway? gateway) =>
        gateway is IBrokerageConnectionState && gateway is IBrokerageReadinessSource source && source.ReadinessContract is { } contract &&
        contract.Supports(gateway.GatewayId) && contract.Supports(source.ProviderId) ? contract : null;

    /// <inheritdoc />
    IBrokerageExposureReadiness IBrokerageExposureSource.GetExposureReadiness(Guid fundAccountId) => GetStatus(fundAccountId);

    public TimeSpan MaximumAge => _maxAge;

    public void InvalidateAccountBinding(Guid fundAccountId, string providerId, string externalAccountId, bool committed = true)
    {
        _bindings.AddOrUpdate(fundAccountId,
            _ => new(providerId, externalAccountId, 1L, committed),
            (_, old) => new(providerId, externalAccountId, old.Generation + 1L, committed));
        if (_entries.TryGetValue(fundAccountId, out var entry))
            _entries[fundAccountId] = entry with
            {
                Status = entry.Status with
                {
                    IsComplete = false,
                    IsConsistent = false,
                    IsReconciled = false,
                    BlockingReasons = ["Account binding changed; synchronize the linked broker account again."]
                }
            };
    }

    public IReadOnlyList<LiveBrokeragePortfolioStatus> GetStatuses() =>
        _entries.Keys.Select(GetStatus).ToArray();

    internal Guid? GetSingleBoundPositionAccountId()
    {
        if (_gatewayAccessor() is not { } gateway)
            return null;

        var available = _entries
            .Where(pair => HasBoundPositionObservation(pair.Key, pair.Value, gateway))
            .Select(static pair => pair.Key)
            .Take(2)
            .ToArray();
        return available.Length == 1 ? available[0] : null;
    }

    internal LiveBrokeragePortfolioStatus? GetBoundPositionObservation(Guid fundAccountId)
    {
        if (_gatewayAccessor() is not { } gateway
            || !_entries.TryGetValue(fundAccountId, out var entry)
            || !HasBoundPositionObservation(fundAccountId, entry, gateway))
        {
            return null;
        }

        var status = EvaluateStatus(fundAccountId, entry, gateway);
        return (_bindings.GetValueOrDefault(fundAccountId)?.Generation ?? 0L) == entry.BindingGeneration
            ? status
            : null;
    }

    private bool HasBoundPositionObservation(Guid fundAccountId, Entry entry, IBrokerageGateway gateway)
    {
        var binding = _bindings.GetValueOrDefault(fundAccountId);
        return ReferenceEquals(entry.Gateway, gateway)
            && entry.Status.Contract is { } evidence && evidence == Evidence(gateway)
            && entry.Status.Snapshot is { } snapshot
            && (binding?.Generation ?? 0L) == entry.BindingGeneration
            && string.Equals(snapshot.Account.ProviderId, gateway.GatewayId, StringComparison.OrdinalIgnoreCase)
            && evidence.SameAccount(snapshot.Account.AccountId, entry.Status.ExternalAccountId)
            && (binding is null
                || string.Equals(binding.ProviderId, snapshot.Account.ProviderId, StringComparison.OrdinalIgnoreCase)
                    && evidence.SameAccount(binding.ExternalAccountId, snapshot.Account.AccountId));
    }

    public AccountPermissionOverrideScope? GetOverrideScope(Guid fundAccountId, IExecutionGateway gateway)
    {
        if (!ReferenceEquals(gateway, _gatewayAccessor()) || !gateway.IsConnected ||
            gateway is not IBrokerageConnectionState
            {
                IsExecutionStreamHealthy: true,
                ScopeIdentity: { Length: > 0 } scope, VerifiedDispatchAccountId: { Length: > 0 } externalId
            } session)
            return null;

        var binding = _bindings.GetValueOrDefault(fundAccountId);
        if (binding is { Committed: false })
            return null;
        var linkedId = binding?.ExternalAccountId;
        if (binding is null)
        {
            // After restart a scoped sync can re-establish the persisted link before any relink event.
            linkedId = GetBoundPositionObservation(fundAccountId)?.ExternalAccountId;
        }
        else if (!string.Equals(binding.ProviderId, gateway.GatewayId, StringComparison.OrdinalIgnoreCase))
            return null;

        if (linkedId is null || gateway is not IBrokerageGateway broker || Evidence(broker) is not { } evidence ||
            !(evidence.SameAccount(linkedId, externalId) ||
            gateway is IBrokerageAccountIdentity identity && identity.IdentifiesConnectedAccount(linkedId)))
            return null;

        return new(gateway.GatewayId, externalId, scope, session.ConnectionGeneration, binding?.Generation ?? 0L, _hostEpoch);
    }

    public BrokeragePortfolioSnapshotDto? GetRiskSnapshot(Guid fundAccountId) =>
        _entries.TryGetValue(fundAccountId, out var entry) ? entry.RiskSnapshot ?? entry.Status.Snapshot : null;

    /// <summary>
    /// Keeps the last reconciled unfilled reservation until holdings are refreshed. Retiring it
    /// from a new fill while retaining old broker holdings would briefly lose that fill's exposure.
    /// </summary>
    public IReadOnlyList<OrderState> GetExposureReservingOrders(Guid fundAccountId)
    {
        var oms = _orderManagerAccessor();
        if (oms is null)
            return [];
        var current = ReadOrders(oms).Where(o => o.FundAccountId == fundAccountId)
            .GroupBy(o => o.OrderId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var live = oms.GetExposureReservingOrders().Where(o => o.FundAccountId == fundAccountId).ToArray();
        if (!_entries.TryGetValue(fundAccountId, out var entry))
            return live;
        var captured = (entry.CapturedOrders ?? []).GroupBy(o => o.OrderId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<OrderState>();
        foreach (var order in entry.CapturedExposureOrders ?? [])
        {
            reserved.Add(order.OrderId);
            current.TryGetValue(order.OrderId, out var now);
            result.Add(order with
            {
                Quantity = Math.Max(order.Quantity, now?.Quantity ?? order.Quantity),
                FilledQuantity = Math.Min(order.FilledQuantity, now?.FilledQuantity ?? order.FilledQuantity),
                LimitPrice = Math.Max(order.LimitPrice ?? 0m, now?.LimitPrice ?? 0m) is > 0m and var limit ? limit : null
            });
        }
        foreach (var order in live.Where(o => !reserved.Contains(o.OrderId)))
        {
            reserved.Add(order.OrderId);
            result.Add(order with { FilledQuantity = 0m });
        }
        foreach (var order in current.Values.Where(o => !reserved.Contains(o.OrderId)))
        {
            var priorFilled = captured.GetValueOrDefault(order.OrderId)?.FilledQuantity ?? 0m;
            var newlyFilled = order.FilledQuantity - priorFilled;
            if (newlyFilled > 0m)
                result.Add(order with { Quantity = newlyFilled, FilledQuantity = 0m, LimitPrice = order.AverageFillPrice ?? order.LimitPrice });
        }
        return result;
    }

    public LiveBrokeragePortfolioStatus GetStatus(Guid fundAccountId)
    {
        var gateway = _gatewayAccessor();
        if (!_entries.TryGetValue(fundAccountId, out var entry))
        {
            return new(fundAccountId, gateway?.GatewayId ?? string.Empty, null,
                gateway?.IsConnected == true, false, false, false, false,
                null, null, null, null, ["Synchronize and reconcile this account before placing orders."]);
        }

        return EvaluateStatus(fundAccountId, entry, gateway);
    }

    private LiveBrokeragePortfolioStatus EvaluateStatus(Guid fundAccountId, Entry entry, IBrokerageGateway? gateway)
    {
        var status = entry.Status;
        var reasons = status.BlockingReasons.ToList();
        var connected = gateway?.IsConnected == true && ReferenceEquals(entry.Gateway, gateway)
            && entry.PermissionScope is { } session && session.Current()
            && session.ConnectionGeneration == entry.ConnectionGeneration;
        var fresh = status.Snapshot is { } snapshot && IsFresh(snapshot);
        var unchanged = _orderManagerAccessor() is { } oms
            && string.Equals(entry.OrderFingerprint, Fingerprint(oms, fundAccountId), StringComparison.Ordinal);
        var bindingUnchanged = (_bindings.GetValueOrDefault(fundAccountId)?.Generation ?? 0L) == entry.BindingGeneration;
        if (status.Contract is null || status.Contract != Evidence(gateway))
            reasons.Add("The gateway cannot supply the required portfolio evidence or its contract changed.");
        if (!connected)
            reasons.Add("Broker connection is unavailable or changed; synchronize after reconnecting.");
        if (!fresh)
            reasons.Add("Portfolio evidence is missing, stale, or has an invalid timestamp.");
        if (!unchanged)
            reasons.Add("Retained order or fill state changed after synchronization; reconcile again.");
        if (!bindingUnchanged)
            reasons.Add("Account binding changed after synchronization; reconcile the current link.");
        if (_orderManagerAccessor() is OrderManagementSystem concrete && concrete.GetRecoveryOrders(fundAccountId).Count > 0)
            reasons.Add("Retained orders still require authoritative broker recovery.");

        return status with
        {
            IsConnected = connected,
            IsFresh = fresh,
            IsReconciled = status.IsReconciled && unchanged && bindingUnchanged,
            BlockingReasons = reasons.Distinct(StringComparer.Ordinal).ToArray()
        };
    }

    public async Task<LiveBrokeragePortfolioStatus> SynchronizeAsync(
        Guid fundAccountId,
        string externalAccountId,
        CancellationToken ct = default, string? expectedProviderId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        if (fundAccountId == Guid.Empty)
            throw new ArgumentException("An explicit account scope is required.", nameof(fundAccountId));
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var gateway = _gatewayAccessor();
            var oms = _orderManagerAccessor();
            var previous = GetStatus(fundAccountId);
            var binding = _bindings.GetValueOrDefault(fundAccountId);
            var bindingGeneration = binding?.Generation ?? 0L;
            _entries.TryGetValue(fundAccountId, out var previousEntry);
            var pending = previous with
            {
                ExternalAccountId = externalAccountId,
                LastAttemptAt = _timeProvider.GetUtcNow(),
                IsComplete = false,
                IsReconciled = false,
                BlockingReasons = ["Portfolio synchronization is in progress."]
            };
            var pendingEntry = previousEntry is null
                ? new Entry(pending, gateway, string.Empty)
                : previousEntry with { Status = pending, PermissionScope = null };
            _entries[fundAccountId] = pendingEntry;
            try
            {
                if (gateway is not IBrokerageReadinessSource portfolioSync || Evidence(gateway) is not { } contract ||
                    expectedProviderId is not null && !contract.Supports(expectedProviderId))
                    throw new InvalidOperationException("The selected gateway cannot supply the required portfolio evidence.");
                if (binding is not null && (!binding.Committed || !string.Equals(binding.ProviderId, gateway.GatewayId, StringComparison.OrdinalIgnoreCase)
                    || !contract.SameAccount(binding.ExternalAccountId, externalAccountId)))
                    throw new InvalidOperationException("The requested account no longer matches the retained account binding.");
                if (!gateway.IsConnected)
                    await gateway.ConnectAsync(ct).ConfigureAwait(false);
                if (!gateway.IsConnected)
                    throw new InvalidOperationException("The gateway did not establish a broker connection.");
                var identity = gateway as IBrokerageAccountIdentity;
                if (gateway is not IBrokerageConnectionState
                    {
                        IsExecutionStreamHealthy: true,
                        ScopeIdentity: { } scope, VerifiedDispatchAccountId: { } verified
                    } session ||
                    string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(verified) ||
                    !(contract.SameAccount(verified, externalAccountId) || identity?.IdentifiesConnectedAccount(externalAccountId) == true))
                    throw new InvalidOperationException("The connected brokerage scope does not match the linked account.");
                var generation = session.ConnectionGeneration;
                var observationScope = new ObservationScope(gateway, generation, bindingGeneration, scope, verified);
                void RequireCurrentSession()
                {
                    if (!ReferenceEquals(gateway, _gatewayAccessor()) || !observationScope.Current() ||
                        Evidence(gateway) != contract || (_bindings.GetValueOrDefault(fundAccountId)?.Generation ?? 0L) != bindingGeneration)
                        throw new InvalidOperationException("The broker session changed during synchronization.");
                }
                // A failed follow-up read must not turn an explicit refusal into an overridable
                // unknown. Keep only denials from this session until full reconciliation succeeds.
                var deniedDuringAttempt = false;
                void RetainDenial(BrokeragePortfolioSnapshotDto read)
                {
                    if (LimitsFrom(read, externalAccountId, observationScope, contract) is { } limits)
                    {
                        if (pendingEntry.Limits is { } priorLimits &&
                            CurrentScope(fundAccountId, priorLimits.Scope, priorLimits.Evidence))
                            limits = CombineLimits(priorLimits, limits);
                        pendingEntry = pendingEntry with { Limits = limits };
                    }
                    if (DenialFrom(read, externalAccountId, observationScope, contract) is { } denied)
                    {
                        deniedDuringAttempt = true;
                        if (pendingEntry.Denial is not { } existing || !CurrentScope(fundAccountId, existing.Scope, existing.Evidence)
                            || existing.RestrictionAt <= denied.RestrictionAt)
                            pendingEntry = pendingEntry with { Denial = denied };
                    }
                    _entries[fundAccountId] = pendingEntry;
                }
                // Check every observation, including the one made before order recovery. A clean
                // follow-up must not replace the previous verified snapshot after an incomplete read.
                bool BlockedObservation(BrokeragePortfolioSnapshotDto read)
                {
                    if (!read.ComparisonOnly)
                        RetainDenial(read);
                    if (!read.ComparisonOnly && !HasAmountGap(read))
                        return false;
                    _entries[fundAccountId] = pendingEntry with
                    {
                        Status = pending with
                        {
                            IsConsistent = false,
                            BlockingReasons = read.ComparisonOnly
                                ? ["A comparison snapshot cannot establish live trading readiness."]
                                : ["Broker cash, equity, buying power, currency or a position amount is missing. Refresh the portfolio and reconcile again."]
                        }
                    };
                    return true;
                }

                if (oms is null)
                    throw new InvalidOperationException("The retained order manager is unavailable.");
                // Two names for one broker account must not bind it to two local accounts.
                if (_entries.Any(pair => pair.Key != fundAccountId && pair.Value.Status.LastSuccessfulSyncAt.HasValue &&
                    pair.Value.Status.Snapshot?.Account.AccountId is { } boundAccountId &&
                    (contract.SameAccount(boundAccountId, externalAccountId)
                        || identity is not null && ReferenceEquals(pair.Value.Gateway, gateway)
                            && identity.IdentifiesConnectedAccount(boundAccountId)
                            && identity.IdentifiesConnectedAccount(externalAccountId))))
                    throw new InvalidOperationException("This broker account is already bound to another local account.");

                var beforeOrders = Fingerprint(oms, fundAccountId);
                RequireCurrentSession();
                var before = await portfolioSync.GetPortfolioSnapshotAsync(externalAccountId, ct).ConfigureAwait(false);
                if (!contract.SameAccount(before.Account.AccountId, externalAccountId)
                    || !string.Equals(before.Account.ProviderId, gateway.GatewayId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Broker evidence does not prove the linked account identity.");
                RequireCurrentSession();
                if (BlockedObservation(before))
                    return GetStatus(fundAccountId);
                var firstAccount = before.AccountSnapshot;
                if (oms is OrderManagementSystem recovering)
                {
                    await _reconciliation.RecoverOrdersAsync(gateway, recovering, fundAccountId, ct).ConfigureAwait(false);
                    beforeOrders = Fingerprint(oms, fundAccountId);
                    before = await portfolioSync.GetPortfolioSnapshotAsync(externalAccountId, ct).ConfigureAwait(false);
                    RequireCurrentSession();
                    if (BlockedObservation(before))
                        return GetStatus(fundAccountId);
                }
                RequireCurrentSession();
                var initialReport = await _reconciliation.ReconcileOpenOrdersAsync(gateway, oms, fundAccountId, ct).ConfigureAwait(false);
                RequireCurrentSession();
                var snapshot = await portfolioSync.GetPortfolioSnapshotAsync(externalAccountId, ct).ConfigureAwait(false);
                // Holdings and cash do not reflect an unfilled order that appears while the
                // portfolio is being read. Bracket that read with the same reconciliation
                // service and require the entire observed broker order book to remain stable.
                RequireCurrentSession();
                if (BlockedObservation(snapshot))
                    return GetStatus(fundAccountId);
                var report = await _reconciliation.ReconcileOpenOrdersAsync(gateway, oms, fundAccountId, ct).ConfigureAwait(false);
                RequireCurrentSession();
                var brokerOrdersUnchanged = initialReport.BrokerOrderSnapshotFingerprint is { } initialBrokerOrders
                    && string.Equals(initialBrokerOrders, report.BrokerOrderSnapshotFingerprint, StringComparison.Ordinal);
                var observedContracts = await ResolveContractMultipliersAsync(snapshot, contract, ct).ConfigureAwait(false);
                var initialContracts = await ResolveContractMultipliersAsync(before, contract, ct).ConfigureAwait(false);
                var capturedOrders = ReadOrders(oms).Where(o => o.FundAccountId == fundAccountId).ToArray();
                var capturedExposure = oms.GetExposureReservingOrders().Where(o => o.FundAccountId == fundAccountId).ToArray();
                var afterOrders = Fingerprint(oms, fundAccountId);
                var issues = Validate(snapshot, externalAccountId, contract, observedContracts);
                var beforeIssues = Validate(before, externalAccountId, contract, initialContracts);
                if (deniedDuringAttempt || pendingEntry.Denial is { } prior &&
                    CurrentScope(fundAccountId, prior.Scope, prior.Evidence) &&
                    (before.AccountSnapshot?.AsOf <= prior.RestrictionAt || snapshot.AccountSnapshot?.AsOf <= prior.RestrictionAt ||
                        before.Account.RetrievedAt <= prior.RestrictionAt || snapshot.Account.RetrievedAt <= prior.RestrictionAt))
                    issues.Add("A broker restriction requires a new reconciliation with later account evidence.");
                if (contract != Evidence(gateway))
                    issues.Add("The gateway portfolio evidence contract changed during synchronization.");
                if (!ContractMultipliersMatch(initialContracts, observedContracts))
                    issues.Add("Security Master option contracts changed during synchronization; reconcile again.");
                if (beforeIssues.Count > 0)
                    issues.Add("The initial portfolio observation was incomplete or inconsistent.");
                if (previousEntry?.Limits is { } held && CurrentScope(fundAccountId, held.Scope, held.Evidence) &&
                    (RelaxesLimits(held, before.AccountSnapshot) || RelaxesLimits(held, snapshot.AccountSnapshot)))
                    issues.Add("Earlier broker limits require later explicit account evidence. Refresh and reconcile again.");
                if (firstAccount?.AsOf > before.AccountSnapshot?.AsOf ||
                    before.AccountSnapshot?.AsOf > snapshot.AccountSnapshot?.AsOf)
                    issues.Add("Broker account observations moved backwards in time. Refresh and reconcile again.");
                if (firstAccount?.OptionsApprovedLevel != before.AccountSnapshot?.OptionsApprovedLevel ||
                    firstAccount?.OptionsTradingLevel != before.AccountSnapshot?.OptionsTradingLevel ||
                    firstAccount?.ShortingEnabled != before.AccountSnapshot?.ShortingEnabled ||
                    before.AccountSnapshot?.OptionsApprovedLevel != snapshot.AccountSnapshot?.OptionsApprovedLevel ||
                    before.AccountSnapshot?.OptionsTradingLevel != snapshot.AccountSnapshot?.OptionsTradingLevel ||
                    before.AccountSnapshot?.ShortingEnabled != snapshot.AccountSnapshot?.ShortingEnabled)
                    issues.Add("Account permissions changed during synchronization. Refresh and reconcile again.");
                if (!string.Equals(EconomicFingerprint(before), EconomicFingerprint(snapshot), StringComparison.Ordinal))
                    issues.Add("Broker holdings or cash changed during synchronization; retry reconciliation.");
                if (!string.Equals(beforeOrders, afterOrders, StringComparison.Ordinal))
                    issues.Add("Retained orders or fills changed during synchronization; retry reconciliation.");
                if (oms is OrderManagementSystem concrete && concrete.GetRecoveryOrders(fundAccountId).Count > 0)
                    issues.Add("Retained orders still require authoritative broker recovery.");
                if (!initialReport.IsClean || !report.IsClean)
                    issues.Add("Broker order reconciliation has unresolved discrepancies or unhealthy connectivity.");
                if (!brokerOrdersUnchanged)
                    issues.Add("Broker open orders changed during portfolio synchronization; retry reconciliation.");
                if ((_bindings.GetValueOrDefault(fundAccountId)?.Generation ?? 0L) != bindingGeneration)
                    issues.Add("Account binding changed during synchronization; reconcile the current link.");
                if (!ReferenceEquals(gateway, _gatewayAccessor()) || !observationScope.Current() || Evidence(gateway) != contract)
                    issues.Add("Broker disconnected or changed during synchronization.");

                var consistent = issues.Count == 0;
                var status = new LiveBrokeragePortfolioStatus(
                    fundAccountId, gateway.GatewayId, externalAccountId, gateway.IsConnected,
                    IsFresh(snapshot), snapshot.IsComplete, consistent, initialReport.IsClean && report.IsClean && brokerOrdersUnchanged,
                    pending.LastAttemptAt, consistent ? _timeProvider.GetUtcNow() : previous.LastSuccessfulSyncAt,
                    snapshot, report, issues.ToArray())
                {
                    Contract = contract,
                    OptionContracts = observedContracts
                };
                _entries[fundAccountId] = consistent
                    ? new(status, gateway, afterOrders, generation,
                        capturedOrders, capturedExposure, snapshot, bindingGeneration, observedContracts, observationScope,
                        Limits: LimitsFrom(snapshot, externalAccountId, observationScope, contract))
                    : pendingEntry with
                    {
                        Status = status,
                        ObservedContracts = observedContracts,
                        PermissionScope = observationScope
                    };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _entries[fundAccountId] = pendingEntry with { Status = pending with { BlockingReasons = ["Portfolio synchronization was interrupted; reconcile again."] } };
                throw;
            }
            catch (Exception)
            {
                // Retain the last observation for display, but revoke its authority. Provider
                // exceptions can contain account credentials or transport details: do not expose them.
                _entries[fundAccountId] = pendingEntry with
                {
                    Status = pending with
                    {
                        BlockingReasons = ["Portfolio synchronization failed. Verify the account binding and broker connection, then reconcile again."]
                    }
                };
            }

            return GetStatus(fundAccountId);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private List<string> Validate(BrokeragePortfolioSnapshotDto snapshot, string externalAccountId,
        BrokerageReadinessContract evidence, IReadOnlyDictionary<string, ObservedOptionContract> contracts)
    {
        var issues = new List<string>();
        if (!snapshot.IsComplete)
            issues.AddRange(snapshot.CompletenessIssues is { Count: > 0 } details ? details : ["Provider did not certify complete portfolio evidence."]);
        if (!string.Equals(snapshot.Account.ProviderId, evidence.ProviderId, StringComparison.OrdinalIgnoreCase)
            || !evidence.SameAccount(snapshot.Account.AccountId, externalAccountId)
            || snapshot.AccountSnapshot is not { } account
            || !evidence.SameAccount(account.AccountId, externalAccountId)
            || !string.Equals(account.ProviderId, evidence.ProviderId, StringComparison.OrdinalIgnoreCase))
            issues.Add("Broker portfolio identity does not match the linked account.");
        if (!IsFresh(snapshot))
            issues.Add("Broker portfolio timestamp is stale or invalid.");
        if (snapshot.AccountSnapshot is not { TradingBlocked: false, AccountBlocked: false } accountState
            || !ReportedBlocks(accountState) || !Active(accountState.Status) || !Active(snapshot.Account.Status))
            issues.Add("The brokerage account is not active for trading.");
        if (snapshot.AccountSnapshot is { } restrictions && evidence.HasUnresolvedRestrictions(restrictions))
            issues.Add("The broker reported account restrictions that require review.");
        if (snapshot.Balance.Currency != "USD" || snapshot.Account.Currency != "USD"
            || snapshot.AccountSnapshot?.Currency != "USD" || snapshot.Positions.Any(p => p.Currency != "USD"))
            issues.Add("Complete USD currency evidence is required for live portfolio synchronization.");
        if (snapshot.AccountSnapshot is { } balances &&
            (balances.Cash != snapshot.Balance.Cash || balances.Equity != snapshot.Balance.Equity
                || balances.BuyingPower != snapshot.Balance.BuyingPower))
            issues.Add("Account and balance evidence disagree.");
        if (snapshot.Positions.GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1))
            issues.Add("Broker positions contain duplicate symbols.");
        foreach (var position in snapshot.Positions)
        {
            var isOption = evidence.IsOption(position.AssetClass);
            var multiplier = isOption
                ? string.IsNullOrWhiteSpace(position.Symbol) ? null : contracts.GetValueOrDefault(position.Symbol)?.Multiplier
                : 1m;
            if (isOption && multiplier is null)
                issues.Add($"The Security Master contract multiplier is unresolved for broker option '{position.Symbol}'.");
            if (string.IsNullOrWhiteSpace(position.Symbol) || position.Quantity == 0m || position.MarketPrice <= 0m
                || !(isOption || position.AssetClass == evidence.EquityAssetCode)
                || multiplier is not { } knownMultiplier
                || Math.Abs(position.MarketValue - position.Quantity * position.MarketPrice * knownMultiplier) > 0.01m)
                issues.Add("A broker holding has unsupported or inconsistent quantity, valuation, or asset evidence.");
        }
        if (Math.Abs(snapshot.Balance.Cash + snapshot.Positions.Sum(p => p.MarketValue) - snapshot.Balance.Equity) > 0.01m)
            issues.Add("Broker cash plus holdings does not reconcile to account equity.");
        return issues;
    }

    private static bool HasAmountGap(BrokeragePortfolioSnapshotDto snapshot) =>
        snapshot.Balance is not { Gaps: BrokerageBalanceGaps.None, ReportedCurrency: not null }
        || snapshot.AccountSnapshot is { Gaps: not BrokerageBalanceGaps.None }
        || snapshot.Positions.Any(static position => position.Gaps != BrokeragePositionGaps.None);

    private bool IsFresh(BrokeragePortfolioSnapshotDto snapshot)
    {
        var now = _timeProvider.GetUtcNow();
        bool Current(DateTimeOffset timestamp) => timestamp >= now - _maxAge && timestamp <= now + TimeSpan.FromSeconds(5);
        return Current(snapshot.RetrievedAt) && Current(snapshot.Account.RetrievedAt)
            && snapshot.AccountSnapshot is { } account && Current(account.AsOf);
    }

    private static string EconomicFingerprint(BrokeragePortfolioSnapshotDto snapshot) => JsonSerializer.Serialize(new
    {
        snapshot.Account.AccountId,
        snapshot.Balance.Cash,
        Positions = snapshot.Positions.OrderBy(p => p.Symbol, StringComparer.Ordinal).Select(p => new { p.Symbol, p.Quantity })
    });

    private static string Fingerprint(IOrderManager oms, Guid fundAccountId)
    {
        var retained = ReadOrders(oms).Where(o => o.FundAccountId == fundAccountId || o.FundAccountId is null);
        // Serialize immutable retained states, including prices, fill quantity, and status; a
        // late fill is authority-changing even when no open order remains.
        return JsonSerializer.Serialize(new
        {
            Orders = retained.OrderBy(o => o.OrderId, StringComparer.Ordinal),
            Reservations = oms.GetExposureReservingOrders()
                .Where(o => o.FundAccountId == fundAccountId || o.FundAccountId is null)
                .OrderBy(o => o.OrderId, StringComparer.Ordinal).ThenBy(o => o.FilledQuantity)
        });
    }

    private static IReadOnlyList<OrderState> ReadOrders(IOrderManager oms) => oms is OrderManagementSystem concrete
        ? concrete.GetAllRetainedOrderStates()
        : oms.GetOpenOrders().Concat(oms.GetCompletedOrders(int.MaxValue))
            .GroupBy(o => o.OrderId, StringComparer.Ordinal).Select(g => g.First()).ToArray();

    private sealed record Entry(LiveBrokeragePortfolioStatus Status, IBrokerageGateway? Gateway, string OrderFingerprint,
        long ConnectionGeneration = 0L, IReadOnlyList<OrderState>? CapturedOrders = null,
        IReadOnlyList<OrderState>? CapturedExposureOrders = null, BrokeragePortfolioSnapshotDto? RiskSnapshot = null,
        long BindingGeneration = 0L,
        IReadOnlyDictionary<string, ObservedOptionContract>? ObservedContracts = null, ObservationScope? PermissionScope = null,
        ScopedDenial? Denial = null, ScopedDenial? Limits = null);

    private sealed record ObservationScope(IBrokerageGateway Gateway, long ConnectionGeneration, long BindingGeneration,
        string ScopeIdentity, string DispatchAccount)
    {
        public bool Current() => Gateway.IsConnected && Gateway is IBrokerageConnectionState state &&
            state.IsExecutionStreamHealthy && state.ConnectionGeneration == ConnectionGeneration &&
            state.ScopeIdentity == ScopeIdentity && state.VerifiedDispatchAccountId == DispatchAccount;
    }

    private sealed record AccountBinding(string ProviderId, string ExternalAccountId, long Generation, bool Committed);
}
