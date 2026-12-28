using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Ui.Shared.Services;

public sealed partial class LiveBrokeragePortfolioSyncService
{
    private static bool Active(string? status) => string.Equals(status, "active", StringComparison.OrdinalIgnoreCase);

    // Keep explicit refusals apart from the economic snapshot. A provider can report a
    // trading suspension even when the cash or equity observation cannot be used.
    private sealed record ScopedDenial(ObservationScope Scope, BrokerageReadinessContract Evidence,
        OrderAccountPermissions Permissions, DateTimeOffset RestrictionAt);

    private ScopedDenial Restriction(ObservationScope scope, BrokerageReadinessContract evidence,
        OrderAccountPermissions permissions)
    {
        // Preserve the provider timestamp for inspection. An impossible future date still
        // stops an order, but a trustworthy report after receipt can lift the restriction.
        var received = _timeProvider.GetUtcNow();
        return new(scope, evidence, permissions,
            permissions.AsOf > received + TimeSpan.FromSeconds(5) ? received : permissions.AsOf);
    }

    private ScopedDenial? DenialFrom(BrokeragePortfolioSnapshotDto snapshot, string expectedAccount,
        ObservationScope scope, BrokerageReadinessContract evidence)
    {
        if (!evidence.Supports(snapshot.Account.ProviderId) ||
            !evidence.SameAccount(snapshot.Account.AccountId, expectedAccount))
            return null;
        var suspended = !string.IsNullOrWhiteSpace(snapshot.Account.Status) && !Active(snapshot.Account.Status);
        if (snapshot.AccountSnapshot is not { } account || !evidence.Supports(account.ProviderId) ||
            !evidence.SameAccount(account.AccountId, expectedAccount))
        {
            if (!suspended)
                return null;
            return Restriction(scope, evidence, new(snapshot.Account.RetrievedAt, false, null, null, null, null)
            { HasUnresolvedRestrictions = true });
        }

        var blocked = account.TradingBlocked == true || account.AccountBlocked;
        var restricted = evidence.HasUnresolvedRestrictions(account) ||
            (!string.IsNullOrWhiteSpace(account.Status) && !Active(account.Status)) ||
            suspended;
        if (!blocked && !restricted)
            return null;
        var asOf = suspended && snapshot.Account.RetrievedAt > account.AsOf ? snapshot.Account.RetrievedAt : account.AsOf;
        return Restriction(scope, evidence, new(asOf, IsFresh(snapshot), blocked ? true : account.TradingBlocked,
            null, null, null)
        { HasUnresolvedRestrictions = restricted });
    }

    // Even when account-wide permissions are incomplete, a provider may have explicitly
    // denied short sales or limited options. Surface only those constraints, without any
    // fresh, unblocked or available-unit evidence that could authorize an order.
    private ScopedDenial? LimitsFrom(BrokeragePortfolioSnapshotDto read, string expectedAccount,
        ObservationScope scope, BrokerageReadinessContract evidence)
    {
        if (!evidence.Supports(read.Account.ProviderId) || !evidence.SameAccount(read.Account.AccountId, expectedAccount) ||
            read.AccountSnapshot is not { } account || !evidence.Supports(account.ProviderId) ||
            !evidence.SameAccount(account.AccountId, expectedAccount))
            return null;
        var approval = account.OptionsApprovedLevel < OptionsEntitlement.SpreadLevel ? account.OptionsApprovedLevel : null;
        var trading = account.OptionsTradingLevel < OptionsEntitlement.SpreadLevel ? account.OptionsTradingLevel : null;
        if (approval is null && trading is null && account.ShortingEnabled != false)
            return null;
        return Restriction(scope, evidence, new(account.AsOf, false, null, account.ShortingEnabled == false ? false : null,
            approval, null)
        { OptionsTradingLevel = trading });
    }

    // While a reconciliation is incomplete, combine only limits. A subsequent partial read
    // cannot relax one dimension by reporting a different limit on another dimension.
    private static ScopedDenial CombineLimits(ScopedDenial previous, ScopedDenial observed)
    {
        var prior = previous.Permissions;
        var current = observed.Permissions;
        return observed with
        {
            RestrictionAt = previous.RestrictionAt > observed.RestrictionAt ? previous.RestrictionAt : observed.RestrictionAt,
            Permissions = current with
            {
                AsOf = prior.AsOf > current.AsOf ? prior.AsOf : current.AsOf,
                ShortingEnabled = prior.ShortingEnabled == false ? false : current.ShortingEnabled,
                OptionsApprovedLevel = OptionsEntitlement.EffectiveLevel(prior.OptionsApprovedLevel, current.OptionsApprovedLevel),
                OptionsTradingLevel = OptionsEntitlement.EffectiveLevel(prior.OptionsTradingLevel, current.OptionsTradingLevel)
            }
        };
    }

    private static bool RelaxesLimits(ScopedDenial limits, BrokerageAccountSnapshotDto? account)
    {
        var prior = limits.Permissions;
        // Even the same limit on an older report could roll back the date required to remove it.
        if (account is null || account.AsOf < limits.RestrictionAt)
            return true;
        bool Relaxed(int? previous, int? observed) => previous.HasValue &&
            (!observed.HasValue || observed > previous && account.AsOf <= limits.RestrictionAt);
        return Relaxed(prior.OptionsApprovedLevel, account.OptionsApprovedLevel) ||
            Relaxed(prior.OptionsTradingLevel, account.OptionsTradingLevel) ||
            prior.ShortingEnabled == false && (account.ShortingEnabled is null ||
                account.ShortingEnabled == true && account.AsOf <= limits.RestrictionAt);
    }

    private bool CurrentScope(Guid id, ObservationScope scope, BrokerageReadinessContract evidence) =>
        ReferenceEquals(scope.Gateway, _gatewayAccessor()) && scope.Current() && evidence == Evidence(scope.Gateway)
        && (_bindings.GetValueOrDefault(id)?.Generation ?? 0L) == scope.BindingGeneration;

    private static bool ReportedBlocks(BrokerageAccountSnapshotDto account)
    {
        // A default false from an older adapter is not evidence of an unblocked account.
        if (account.SourceAttributes is not { } attributes || !account.TradingBlocked.HasValue)
            return false;
        var reported = false;
        foreach (var pair in attributes)
        {
            if (pair.Key.Equals(BrokerageReadinessContract.AccountBlockReportedAttribute, StringComparison.OrdinalIgnoreCase))
            {
                if (reported || !string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase))
                    return false;
                reported = true;
            }
            if (pair.Key.Equals(BrokerReportedAccountState.BlocksNotReportedAttribute, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return reported;
    }

    public OrderAccountPermissions? GetPermissions(Guid fundAccountId, string symbol, string? excludingOrderId = null)
    {
        if (!_entries.TryGetValue(fundAccountId, out var entry))
            return null;
        if (entry.Denial is { } denial && CurrentScope(fundAccountId, denial.Scope, denial.Evidence))
        {
            var observed = denial.Permissions;
            return observed with { IsFresh = observed.IsFresh && observed.AsOf >= _timeProvider.GetUtcNow() - _maxAge };
        }
        if ((entry.PermissionScope is null || !entry.Status.IsConsistent) &&
            entry.Limits is { } limits && CurrentScope(fundAccountId, limits.Scope, limits.Evidence))
            return limits.Permissions;
        if (!entry.Status.IsConsistent || entry.PermissionScope is not { } scope || entry.Status.Contract is not { } evidence ||
            !CurrentScope(fundAccountId, scope, evidence) ||
            entry.Status.Snapshot is not { } snapshot ||
            !evidence.Supports(snapshot.Account.ProviderId) ||
            !evidence.SameAccount(snapshot.Account.AccountId, entry.Status.ExternalAccountId) ||
            snapshot.AccountSnapshot is not { } account ||
            !evidence.SameAccount(account.AccountId, snapshot.Account.AccountId) ||
            !evidence.Supports(account.ProviderId) ||
            !ReportedBlocks(account) || !Active(account.Status) || !Active(snapshot.Account.Status))
            return null;

        decimal? available = null;
        if (account.ShortingEnabled != true && _orderManagerAccessor() is { } orders)
        {
            var held = snapshot.Positions.Where(p => string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                .Sum(p => p.Quantity);
            var sells = orders.GetUnitReservingOrders().Where(o => (o.FundAccountId == fundAccountId || o.FundAccountId is null) &&
                o.OrderId != excludingOrderId && o.Side == OrderSide.Sell && string.Equals(o.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToArray();
            // Read reservations before validating the holdings fingerprint. A fill during
            // these reads must never free units against the pre-fill broker position.
            if (sells.All(o => o.RoutedNotional is null) && EvaluateStatus(fundAccountId, entry, scope.Gateway).IsReady)
                available = Math.Max(0m, held - sells.Sum(o => OrderQuantities.Unfilled(o.Quantity, o.FilledQuantity)));
        }

        return new(account.AsOf, IsFresh(snapshot), account.TradingBlocked, account.ShortingEnabled,
            account.OptionsApprovedLevel, available)
        { OptionsTradingLevel = account.OptionsTradingLevel };
    }
}
