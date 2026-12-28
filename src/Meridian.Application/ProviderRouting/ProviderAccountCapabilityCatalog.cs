using Meridian.Contracts.Plaid;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.IbFlex;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Adapters.Schwab;
using Meridian.Infrastructure.Adapters.SnapTrade;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// One account capability a provider family declares, and the adapter type and contract that back
/// the declaration. A declaration says this build contains code for the capability. It is not
/// evidence that an institution grants it to an account, and it authorizes nothing.
/// </summary>
/// <param name="ProviderFamilyId">The provider family, as connections name it.</param>
/// <param name="Capability">The declared capability.</param>
/// <param name="Implementation">The adapter type that implements <paramref name="Contract"/>.</param>
/// <param name="Contract">The contract whose implementation is the declaration.</param>
/// <param name="Meaning">What the contract delivers for this capability, in plain words.</param>
public sealed record ProviderAccountCapabilityDeclaration(
    string ProviderFamilyId,
    ProviderCapabilityKind Capability,
    Type Implementation,
    Type Contract,
    string Meaning)
{
    /// <summary>The declaration as the operator's report states it, for example "AlpacaBrokerageGateway implements IBrokeragePortfolioSync".</summary>
    public string Evidence => $"{Implementation.Name} implements {Contract.Name}";
}

/// <summary>
/// What each provider family's adapters declare about accounts: order execution, balances,
/// positions, execution history, cash transactions, bank statements, the reconciliation feed, and
/// the settlement, margin and stock-borrow facts an account read carries.
/// </summary>
/// <remarks>
/// <para>
/// Brokerage families are read from the types the provider capability catalog already names: a
/// gateway that implements <see cref="IBrokeragePortfolioSync"/> declares balances and positions
/// without a second registration. A family whose account access is not a brokerage gateway (a bank
/// aggregator, a statement feed) is listed here with the type and contract that back it.
/// </para>
/// <para>
/// A family with at least one declaration is described completely: an account capability it does
/// not declare is one it does not offer, whatever the connection's type suggests. A family with no
/// declaration is unknown to this catalog and keeps the older assumption from its connection type.
/// </para>
/// </remarks>
public static class ProviderAccountCapabilityCatalog
{
    private sealed record ContractRule(Type Contract, ProviderCapabilityKind Capability, string Meaning);

    // The reconciliation feed is the broker's own statement of positions and balances that the
    // ledger is compared with, which is what a portfolio sync reads.
    private static readonly ContractRule[] BrokerageContractRules =
    [
        new(typeof(IBrokerageGateway), ProviderCapabilityKind.OrderExecution, "Submits, modifies and cancels orders."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.AccountBalances, "Reads the account's broker-reported balances."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.AccountPositions, "Reads the account's broker-reported positions."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.ReconciliationFeed, "Reads the broker's positions and balances that the ledger is reconciled against."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.SettlementStatus, "Reads the settled or unsettled cash the broker reports."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.MarginAndFinancing, "Reads the margin loan the broker reports."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.MarginRequirements, "Reads the initial margin, maintenance margin and excess liquidity the broker reports."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.SecuritiesBorrow, "Reads the stock-borrow or lending terms the broker reports."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.BorrowAvailability, "Reads how much of a security the broker reports as available to borrow."),
        new(typeof(IBrokeragePortfolioSync), ProviderCapabilityKind.CollateralHoldings, "Reads the collateral the broker reports against securities borrowed or lent."),
        new(typeof(IBrokerageActivitySync), ProviderCapabilityKind.ExecutionHistory, "Reads the account's fills and order activity."),
        new(typeof(IBrokerageActivitySync), ProviderCapabilityKind.CashTransactions, "Reads the account's cash activity: dividends, interest, fees and transfers.")
    ];

    // Account-sync types of a brokerage family that are not its order gateway.
    private static readonly IReadOnlyDictionary<string, Type[]> AdditionalBrokerageTypes =
        new Dictionary<string, Type[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["robinhood"] = [typeof(RobinhoodReadOnlyBrokerageSyncAdapter)]
        };

    // A contract can be implemented without delivering everything it can carry. The Interactive
    // Brokers gateway reads executions from the connected session and returns no cash activity;
    // its Flex statements are the source for cash, dividends, interest and fees. Its account summary
    // carries no stock-borrow terms. Alpaca's account carries no settled-cash figure, and its borrow
    // rows are its short positions restated, with no rate, availability, collateral or recall.
    // No adapter reads a loan's limit, rate or maturity, so none declares FinancingTerms: a margin
    // loan balance is an amount owed, not its terms.
    private static readonly HashSet<(string Family, ProviderCapabilityKind Capability)> NotDelivered =
    [
        ("ibkr", ProviderCapabilityKind.CashTransactions),
        ("ibkr", ProviderCapabilityKind.SecuritiesBorrow),
        ("ibkr", ProviderCapabilityKind.BorrowAvailability),
        ("ibkr", ProviderCapabilityKind.CollateralHoldings),
        ("alpaca", ProviderCapabilityKind.SettlementStatus),
        ("alpaca", ProviderCapabilityKind.SecuritiesBorrow),
        ("alpaca", ProviderCapabilityKind.BorrowAvailability),
        ("alpaca", ProviderCapabilityKind.CollateralHoldings)
    ];

    private static readonly ProviderAccountCapabilityDeclaration[] NonBrokerageDeclarations =
    [
        new("plaid", ProviderCapabilityKind.AccountBalances, typeof(PlaidHttpClient), typeof(IPlaidClient),
            "Reads current and available balances for consented deposit accounts."),
        new("plaid", ProviderCapabilityKind.CashTransactions, typeof(PlaidHttpClient), typeof(IPlaidClient),
            "Syncs posted and pending transactions for consented accounts."),
        new("plaid", ProviderCapabilityKind.BankStatements, typeof(PlaidHttpClient), typeof(IPlaidClient),
            "Synced transactions are retained as bank statement lines. Plaid's statement documents are not fetched."),
        new("plaid", ProviderCapabilityKind.ReconciliationFeed, typeof(PlaidHttpClient), typeof(IPlaidClient),
            "Retained bank lines are the external side of cash reconciliation."),

        new("ib-flex", ProviderCapabilityKind.AccountBalances, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads cash balances from the Flex statement's cash report."),
        new("ib-flex", ProviderCapabilityKind.AccountPositions, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads open positions from the Flex statement."),
        new("ib-flex", ProviderCapabilityKind.ExecutionHistory, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads trades from the Flex statement."),
        new("ib-flex", ProviderCapabilityKind.CashTransactions, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads cash transactions, interest, fees and dividends from the Flex statement."),
        new("ib-flex", ProviderCapabilityKind.ReconciliationFeed, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "The Flex statement is the broker's own record that the ledger is reconciled against."),
        new("ib-flex", ProviderCapabilityKind.SettlementStatus, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads settled and unsettled cash from the Flex statement, when the query includes them."),
        new("ib-flex", ProviderCapabilityKind.MarginAndFinancing, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads the margin loan from the Flex statement, when the query includes it."),
        new("ib-flex", ProviderCapabilityKind.MarginRequirements, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads initial margin, maintenance margin and excess liquidity from the Flex statement, when the query includes them."),
        new("ib-flex", ProviderCapabilityKind.SecuritiesBorrow, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads securities borrowed and lent from the Flex statement, when the query includes them."),
        new("ib-flex", ProviderCapabilityKind.BorrowAvailability, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads the quantity available to borrow from the Flex statement, when the query includes it."),
        new("ib-flex", ProviderCapabilityKind.CollateralHoldings, typeof(IbFlexStatementConnector), typeof(IFetchingStatementConnector),
            "Reads the collateral against securities borrowed and lent from the Flex statement, when the query includes it.")
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<ProviderAccountCapabilityDeclaration>>> ByFamily =
        new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Every declaration, ordered by family then capability.</summary>
    public static IReadOnlyList<ProviderAccountCapabilityDeclaration> Declarations
        => ByFamily.Value.Values.SelectMany(static declarations => declarations).ToArray();

    /// <summary>The capabilities a declaration can name. Any other capability is outside this catalog.</summary>
    public static bool Covers(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.OrderExecution or
            ProviderCapabilityKind.ExecutionHistory or
            ProviderCapabilityKind.AccountBalances or
            ProviderCapabilityKind.AccountPositions or
            ProviderCapabilityKind.CashTransactions or
            ProviderCapabilityKind.BankStatements or
            ProviderCapabilityKind.ReconciliationFeed ||
            ProviderSafetyModes.IsReportedOnly(capability);

    /// <summary>The family's declarations, or an empty list when the catalog does not know the family.</summary>
    /// <remarks>
    /// A connection saved under an accepted alias of a family (<c>ib</c> for <c>ibkr</c>) reads that
    /// family's declarations. The identifier as written is tried first, so an alias never replaces
    /// a family the catalog lists under that exact name.
    /// </remarks>
    public static IReadOnlyList<ProviderAccountCapabilityDeclaration> ForFamily(string? providerFamilyId)
    {
        if (string.IsNullOrWhiteSpace(providerFamilyId))
            return [];

        return ByFamily.Value.TryGetValue(providerFamilyId.Trim(), out var declarations)
            || ByFamily.Value.TryGetValue(ProviderIdentity.NormalizeId(providerFamilyId), out declarations)
            ? declarations
            : [];
    }

    /// <summary>True when the family declares at least one account capability, so its declarations are complete.</summary>
    public static bool Describes(string? providerFamilyId) => ForFamily(providerFamilyId).Count > 0;

    /// <summary>The family's declaration for one capability, or null.</summary>
    public static ProviderAccountCapabilityDeclaration? Find(string? providerFamilyId, ProviderCapabilityKind capability)
        => ForFamily(providerFamilyId).FirstOrDefault(declaration => declaration.Capability == capability);

    private static IReadOnlyDictionary<string, IReadOnlyList<ProviderAccountCapabilityDeclaration>> Build()
    {
        var declarations = new List<ProviderAccountCapabilityDeclaration>();
        foreach (var descriptor in ProviderCapabilityDescriptorCatalog.Descriptors)
        {
            if (descriptor.Brokerage is null)
                continue;

            var types = AdditionalBrokerageTypes.TryGetValue(descriptor.ProviderId, out var additional)
                ? [descriptor.Brokerage, .. additional]
                : new[] { descriptor.Brokerage };
            foreach (var rule in BrokerageContractRules)
            {
                // The order gateway comes first, so it backs a capability both types could.
                var implementation = types.FirstOrDefault(rule.Contract.IsAssignableFrom);
                if (implementation is not null &&
                    !NotDelivered.Contains((descriptor.ProviderId.ToLowerInvariant(), rule.Capability)))
                    declarations.Add(new(descriptor.ProviderId, rule.Capability, implementation, rule.Contract, rule.Meaning));
            }
        }

        // These readers have no execution gateway. Declare only what their snapshots carry.
        AddPortfolioReader<SnapTradeSnapshotReader>("snaptrade");
        AddPortfolioReader<SchwabSnapshotReader>("schwab");
        AddPortfolioReader<ClientPortalSnapshotReader>("ibkr-web");

        void AddPortfolioReader<T>(string id) where T : IBrokeragePortfolioSync, IBrokerageAccountCatalog
        {
            foreach (var rule in BrokerageContractRules.Where(static rule => rule.Capability is
                ProviderCapabilityKind.AccountBalances or ProviderCapabilityKind.AccountPositions))
                declarations.Add(new(id, rule.Capability, typeof(T), rule.Contract, rule.Meaning));
        }

        declarations.AddRange(NonBrokerageDeclarations);

        return declarations
            .GroupBy(static declaration => declaration.ProviderFamilyId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => (IReadOnlyList<ProviderAccountCapabilityDeclaration>)group
                    .OrderBy(static declaration => declaration.Capability)
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);
    }
}
