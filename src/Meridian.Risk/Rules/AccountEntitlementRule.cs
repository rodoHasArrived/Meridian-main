using System.Globalization;
using Meridian.Execution;
using Meridian.Execution.Sdk;

namespace Meridian.Risk.Rules;

/// <summary>
/// Refuses short, options, and margin-dependent orders that the synchronized brokerage account is
/// not entitled to place, before they are dispatched. Risk owns the decision; broker adapters only
/// report the account snapshot.
/// </summary>
/// <remarks>
/// <para>
/// A permission the broker did not report (or a stale snapshot) is unknown. Unknown refuses the order
/// on a live account and only warns on a paper account. A cash account is never entitled to short or
/// margin-dependent orders.
/// </para>
/// <para>
/// Options approval levels follow Alpaca's scheme: level 1 covers covered calls and cash-secured puts,
/// level 2 adds buying calls and puts, and level 3 adds multi-leg spreads. Any option order needs
/// level 1 or higher, a buy-to-open (or a buy with no stated intent) needs level 2, and a multi-leg option order needs level 3.
/// </para>
/// </remarks>
public sealed class AccountEntitlementRule(IPortfolioExposureProvider exposureProvider) : IRiskRule
{
    public const string NotEntitledShortCode = "ACCOUNT_NOT_ENTITLED_SHORT";
    public const string NotEntitledOptionsCode = "ACCOUNT_NOT_ENTITLED_OPTIONS";
    public const string NotEntitledMarginCode = "ACCOUNT_NOT_ENTITLED_MARGIN";
    public const string TradingBlockedCode = "ACCOUNT_TRADING_BLOCKED";
    public const string UnknownCode = "ACCOUNT_ENTITLEMENT_UNKNOWN";

    public string RuleName => "AccountEntitlement";
    public int Priority => -90;
    public RiskRuleSeverity Severity => RiskRuleSeverity.Error;

    public Task<RiskValidationResult> EvaluateAsync(OrderRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = exposureProvider.GetSnapshot(request.FundAccountId);
        if (!snapshot.IsBrokerageSnapshot)
            return Task.FromResult(RiskValidationResult.Approved());

        var requirements = Classify(request, snapshot);
        if (requirements.Count == 0)
            return Task.FromResult(RiskValidationResult.Approved());

        var entitlements = snapshot.Entitlements;
        if (entitlements is null)
            return Task.FromResult(RiskValidationResult.Rejected(
                    $"The brokerage account snapshot reports no account permissions; cannot confirm entitlement for {Describe(requirements)}.")
                with
            { Code = UnknownCode });

        var evidence = $"(broker snapshot as of {entitlements.AsOf.ToString("O", CultureInfo.InvariantCulture)})";
        if (entitlements.TradingBlocked)
            return Task.FromResult(Rejected(TradingBlockedCode, $"The broker reports trading is blocked on this account {evidence}."));

        var unknown = new List<string>();
        foreach (var requirement in requirements)
        {
            var decision = Evaluate(requirement, entitlements);
            if (decision.NotEntitledCode is { } code)
                return Task.FromResult(Rejected(code, $"{decision.Reason} {evidence}."));
            if (decision.Reason is { } reason)
                unknown.Add(reason);
        }

        if (unknown.Count == 0)
            return Task.FromResult(RiskValidationResult.Approved());

        var message = $"{string.Join(" ", unknown)} {evidence}.";
        return Task.FromResult(entitlements.IsLiveAccount
            ? Rejected(UnknownCode, message)
            : RiskValidationResult.ApprovedWithWarnings($"Paper account: {message}"));
    }

    private IReadOnlyList<Requirement> Classify(OrderRequest request, PortfolioExposureSnapshot snapshot)
    {
        var requirements = new List<Requirement>();
        if (IsOptionOrder(request))
        {
            var requiredLevel = (request.Legs?.Count ?? 0) > 1
                ? 3
                : OpensLongOption(request.Side, EffectivePositionIntent(request)) ||
                  (request.Legs ?? []).Any(static leg => OpensLongOption(leg.Side, leg.PositionIntent))
                    ? 2
                    : 1;
            requirements.Add(new Requirement(RequirementKind.Options, requiredLevel));
            return requirements;
        }

        if (request.Legs is { Count: > 0 })
            return requirements;

        // An amendment probe carries the working order's ID and its full amended quantity, fills
        // included, while the snapshot has already subtracted that order's own reservation and the
        // broker position already reflects its fills; count both back as coverage.
        var covered = snapshot.BrokerAvailableCoveredSaleQuantities.GetValueOrDefault(request.Symbol) +
            (request.ClientOrderId is { } orderId
                ? snapshot.BrokerWorkingSellCoverageByOrderId.GetValueOrDefault(orderId)
                : 0m);
        var isShort = request.PositionIntent == PositionIntent.SellToOpen ||
                      (request.Side == OrderSide.Sell && !(SoldShares(request) is { } sold && sold <= Math.Max(0m, covered)));
        if (isShort)
        {
            requirements.Add(new Requirement(RequirementKind.Short));
            return requirements;
        }

        if (request.Side == OrderSide.Buy)
        {
            var notional = OrderNotionalResolver.Resolve(
                request,
                snapshot,
                symbol => exposureProvider.TryGetExecutablePrice(symbol, request.Side),
                (symbol, side) => exposureProvider.TryGetExecutablePrice(symbol, side));
            var available = snapshot.Entitlements?.SettledCash ?? snapshot.Entitlements?.Cash ?? snapshot.Cash;
            // An unmeasurable notional is refused by the buying-power rule; only flag measurable borrowing.
            if (notional is { } measured && available is { } cash && measured > Math.Max(0m, cash))
                requirements.Add(new Requirement(RequirementKind.Margin));
        }

        return requirements;
    }

    /// <summary>
    /// Shares a sell will deliver. A broker-notional sell carries dollars, so it is converted at the
    /// executable sell price; without a price its share count is unknown and it is not provably covered.
    /// </summary>
    private decimal? SoldShares(OrderRequest request)
    {
        if (BrokerNotionalMetadata.TryRead(request.Metadata, request.Quantity) is not { } dollars)
            return request.Quantity;
        return exposureProvider.TryGetExecutablePrice(request.Symbol, OrderSide.Sell) is { } price && price > 0m
            ? dollars / price
            : null;
    }

    /// <summary>
    /// Classifies the instrument that will actually route: an explicit contract, an option leg, an
    /// option asset class in metadata, or an OCC option symbol the broker adapter would infer.
    /// </summary>
    private static bool IsOptionOrder(OrderRequest request)
        => request.OptionContract is not null ||
           (request.Legs ?? []).Any(static leg => leg.OptionContract is not null || OrderNotionalResolver.IsOccOptionSymbol(leg.Symbol)) ||
           (TryReadMetadata(request.Metadata, out var assetClass, "asset_class", "assetClass", "alpaca:asset_class") &&
            assetClass.Contains("option", StringComparison.OrdinalIgnoreCase)) ||
           OrderNotionalResolver.IsOccOptionSymbol(request.Symbol);

    /// <summary>
    /// The position intent the gateway will send: the typed property first, then the metadata
    /// fallback. An unrecognized metadata value is treated as unspecified.
    /// </summary>
    private static PositionIntent? EffectivePositionIntent(OrderRequest request)
    {
        if (request.PositionIntent is { } intent)
            return intent;
        if (!TryReadMetadata(request.Metadata, out var raw, "position_intent", "positionIntent", "alpaca:position_intent"))
            return null;
        return raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "buytoopen" => PositionIntent.BuyToOpen,
            "buytoclose" => PositionIntent.BuyToClose,
            "selltoopen" => PositionIntent.SellToOpen,
            "selltoclose" => PositionIntent.SellToClose,
            _ => null
        };
    }

    // A buy with no stated intent may open a long option, so it needs the level that allows one.
    private static bool OpensLongOption(OrderSide side, PositionIntent? intent)
        => intent == PositionIntent.BuyToOpen || (intent is null && side == OrderSide.Buy);

    private static bool TryReadMetadata(IReadOnlyDictionary<string, string>? metadata, out string value, params string[] keys)
    {
        value = string.Empty;
        if (metadata is null)
            return false;
        foreach (var key in keys)
        {
            foreach (var (candidateKey, candidateValue) in metadata)
            {
                if (string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(candidateValue))
                {
                    value = candidateValue;
                    return true;
                }
            }
        }

        return false;
    }

    private static Decision Evaluate(Requirement requirement, BrokerageAccountEntitlements entitlements)
    {
        if (!entitlements.IsFresh)
            return Decision.Unknown($"The account snapshot is stale, so {Describe(requirement)} permission is unknown.");

        switch (requirement.Kind)
        {
            case RequirementKind.Short:
                if (entitlements.MarginRegime == BrokerageMarginRegime.Cash)
                    return Decision.NotEntitled(NotEntitledShortCode, "A cash account is not entitled to sell short.");
                if (entitlements.ShortingEnabled == false)
                    return Decision.NotEntitled(NotEntitledShortCode, "The broker reports short selling is disabled for this account.");
                if (entitlements.ShortingEnabled is null)
                    return Decision.Unknown("The broker did not report whether short selling is enabled.");
                if (entitlements.MarginRegime is not (BrokerageMarginRegime.RegulationT or BrokerageMarginRegime.PortfolioMargin))
                    return Decision.Unknown($"The account margin regime ({entitlements.MarginRegime}) does not establish short-sale eligibility.");
                return Decision.Entitled;

            case RequirementKind.Margin:
                if (entitlements.MarginRegime == BrokerageMarginRegime.Cash)
                    return Decision.NotEntitled(NotEntitledMarginCode, "The order exceeds settled cash and a cash account cannot borrow on margin.");
                if (entitlements.MarginRegime is not (BrokerageMarginRegime.RegulationT or BrokerageMarginRegime.PortfolioMargin))
                    return Decision.Unknown($"The order exceeds settled cash and the account margin regime ({entitlements.MarginRegime}) is unknown.");
                return Decision.Entitled;

            case RequirementKind.Options:
                if (entitlements.OptionsApprovedLevel is not { } level)
                    return Decision.Unknown("The broker did not report an options approval level.");
                if (level < requirement.OptionsLevel)
                    return Decision.NotEntitled(
                        NotEntitledOptionsCode,
                        $"The order needs options approval level {requirement.OptionsLevel} but the account is approved for level {level}.");
                return Decision.Entitled;

            default:
                return Decision.Unknown("The order's entitlement requirement is not recognized.");
        }
    }

    private static string Describe(IReadOnlyList<Requirement> requirements)
        => string.Join(", ", requirements.Select(Describe));

    private static string Describe(Requirement requirement) => requirement.Kind switch
    {
        RequirementKind.Short => "short-sale",
        RequirementKind.Margin => "margin",
        RequirementKind.Options => $"options level {requirement.OptionsLevel}",
        _ => "account"
    };

    private static RiskValidationResult Rejected(string code, string reason) =>
        RiskValidationResult.Rejected(reason) with { Code = code };

    private enum RequirementKind
    {
        Short,
        Margin,
        Options
    }

    private sealed record Requirement(RequirementKind Kind, int OptionsLevel = 0);

    private sealed record Decision(string? NotEntitledCode, string? Reason)
    {
        public static Decision Entitled { get; } = new(null, null);
        public static Decision NotEntitled(string code, string reason) => new(code, reason);
        public static Decision Unknown(string reason) => new(null, reason);
    }
}
