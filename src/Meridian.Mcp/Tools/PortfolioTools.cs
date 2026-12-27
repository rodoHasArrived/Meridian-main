namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only portfolio and desk investigation: what the operator's authorized accounts hold across
/// strategy runs, the gross and net exposure on the same basis pre-trade risk enforces, one symbol's
/// net and gross quantity, whether the trading desk is ready for paper or live operation, and the
/// cash-ladder scenario catalog. Each tool is a GET through the operator's own
/// workstation session, the same read the Portfolio and Trading workspaces make, so the API's
/// permissions and account scope decide what is visible. None of them trades, syncs, rebalances,
/// changes a limit or saves a scenario.
/// </summary>
[McpServerToolType]
public sealed class PortfolioTools(LedgerApiClient api)
{
    internal const string AggregatePositionsRoute = "api/portfolio/aggregate";
    internal const string ExposureRoute = "api/portfolio/exposure";
    internal const string SymbolExposureRoute = "api/portfolio/symbols/{symbol}/exposure";
    internal const string TradingReadinessRoute = "api/workstation/trading/readiness";
    internal const string CashLadderScenariosRoute = "api/portfolio/cash-ladder/scenarios";

    [McpServerTool(Name = "get_portfolio_positions")]
    [Description("Read the netted positions the operator's authorized accounts hold across active strategy runs, the same aggregation that feeds portfolio-aware pre-trade risk. Each position has its symbol, total, long and short quantity, weighted-average cost and unrealised P&L, plus each contributing run and account with its own signed quantity, cost basis, contract multiplier and unrealised P&L. Contributions from accounts the operator cannot see, and unattributed paper contributions, are removed by the server for a scoped operator. Cost and P&L are in each contribution's own currency; do not add them across currencies. The weighted-average cost of a symbol held long and short at once is not meaningful; use the contributions. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> GetPortfolioPositionsAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Portfolio positions", AggregatePositionsRoute, null, null, ct);

    [McpServerTool(Name = "get_portfolio_exposure")]
    [Description("Read gross, net, long and short exposure across the operator's authorized accounts, the top five symbol concentrations and, when the host composes the entity master, issuer-level concentration, as of the server's timestamp. Exposure is each run contribution's absolute quantity times its cost basis times its contract multiplier, the same basis the pre-trade risk rules enforce; it is cost-basis exposure, not a market valuation, and it is not converted between currencies. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> GetPortfolioExposureAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Portfolio exposure", ExposureRoute, null, null, ct);

    [McpServerTool(Name = "get_symbol_exposure")]
    [Description("Read one symbol's net and gross quantity across the operator's authorized accounts and active strategy runs. Use it before proposing an order to see what is already held. Quantities only: no price, value or currency. Zero means no visible holding, not proof that no other fund holds the symbol. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> GetSymbolExposureAsync(
        [Description("Symbol exactly as held, for example AAPL")] string symbol,
        CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Symbol exposure", SymbolExposureRoute,
            new Dictionary<string, string> { ["symbol"] = RequireSymbol(symbol) }, null, ct);

    [McpServerTool(Name = "get_trading_readiness")]
    [Description("Explain whether the trading desk is ready, the same readiness the Trading workspace shows: overallStatus, readyForPaperOperation, readyForLiveOperation with liveOperationBlockers and liveOperationRequirements, each acceptance gate, the active paper session, replay, controls (kill switch and limits), promotion, the trust gate, brokerage sync, open work items and warnings. Optionally narrowed to one fund account the operator can read. Explain readiness from the blockers and gates, never as permission to trade: live trading stays governed by the workstation's own controls. Requires ViewTrades. Reading it changes nothing.")]
    public Task<string> GetTradingReadinessAsync(
        [Description("Optional fund account identifier (GUID) to narrow readiness to one account")] string? fundAccountId = null,
        CancellationToken ct = default)
    {
        var query = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(fundAccountId))
            query["fundAccountId"] = RequireGuid(fundAccountId, nameof(fundAccountId)).ToString("D");
        return WorkstationReads.ReadAsync(api, "Trading readiness", TradingReadinessRoute, null, query, ct);
    }

    [McpServerTool(Name = "get_cash_ladder_scenarios")]
    [Description("List the cash-ladder stress scenarios the server can apply, each with its identifier, name, description, what it models and what it assumes. The catalog contains no account holdings or projections. Requires ViewTrades.")]
    public Task<string> GetCashLadderScenariosAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Cash ladder scenarios", CashLadderScenariosRoute, null, null, ct);

    private static string RequireSymbol(string symbol)
    {
        var trimmed = symbol?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("A symbol is required.", nameof(symbol));
        // Padded OCC option symbols ("AAPL  260620C00210000") carry embedded ASCII spaces, so only
        // other whitespace is refused; path separators are refused when the route value is bound.
        if (trimmed.Length > 64 || trimmed.Any(char.IsControl) || trimmed.Any(c => char.IsWhiteSpace(c) && c != ' '))
            throw new ArgumentException("A symbol must be at most 64 characters without control characters or whitespace other than spaces.", nameof(symbol));
        return trimmed;
    }

    private static Guid RequireGuid(string value, string parameter)
    {
        if (!Guid.TryParse(value?.Trim(), out var parsed) || parsed == Guid.Empty)
            throw new ArgumentException("A non-empty GUID identifier is required.", parameter);
        return parsed;
    }
}
