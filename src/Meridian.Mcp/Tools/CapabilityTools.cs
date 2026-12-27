namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only capability discovery: what the routed execution gateway declares it accepts and
/// whether it is connected, which provider families serve each instrument type, and which
/// accounting, pricing and valuation workflows each held asset class is supported for. Each tool
/// is a GET through the operator's own workstation session, the same read the workstation screen
/// makes, so the API's permissions and tenant scope decide what is visible. None of them connects,
/// submits, changes configuration or grants authority.
/// </summary>
[McpServerToolType]
public sealed class CapabilityTools(LedgerApiClient api)
{
    internal const string OrderTermsRoute = "api/execution/order-terms";
    internal const string GatewayHealthRoute = "api/execution/health";
    internal const string ProviderCapabilityMatrixRoute = "api/providers/capability-matrix";
    internal const string InstrumentAvailabilityRoute = "api/providers/instrument-availability";
    internal const string BacktestSupportRoute = "api/workstation/strategy/backtest-support";
    internal const string MultiAssetCoverageRoute = "api/workstation/portfolio/multi-asset-coverage";

    [McpServerTool(Name = "get_execution_order_terms")]
    [Description("Read the order terms the gateway orders are actually routed through declares it accepts, the same panel the Trading order ticket shows: order types, time in force, amendment support, extended-hours, fractional-share and short-sale terms, asset classes and markets, the basis of the declaration (BrokerageAdapterDeclaration or GatewayDeclaration) and termsEnforcedAtAdmission, the terms an order is refused on before it is sent. Use it before proposing an order so you never suggest a type or session the connection refuses. It is the adapter's own declaration: it is not the account's permissions, not evidence the gateway is connected (use get_execution_gateway_health) and never authority to trade. Terms not listed in termsEnforcedAtAdmission are informational only. Reading it changes nothing.")]
    public Task<string> GetExecutionOrderTermsAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Execution order terms", OrderTermsRoute, null, null, ct);

    [McpServerTool(Name = "get_execution_gateway_health")]
    [Description("Read which execution gateway is selected and whether it is connected: brokerName, mode (Paper or Live), selectedGatewayId, isAvailable (a gateway is configured and answered this read), isConnected (the routed broker gateway's own report of its connection; null for the in-process paper gateway, which has no broker connection) and connectionDetail explaining the state. isAvailable alone never means orders can reach a broker: a brokerage gateway reporting isConnected false refuses orders until it connects. It reports the connection, not whether the broker's market is open or the account may trade. Reading it changes nothing and never connects.")]
    public Task<string> GetExecutionGatewayHealthAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Execution gateway health", GatewayHealthRoute, null, null, ct);

    [McpServerTool(Name = "get_provider_capability_matrix")]
    [Description("Read the provider by instrument-type capability grid for the operator's tenant, the same grid the Data workspace shows: for each provider family and instrument type, which capabilities (streaming, historical, symbol search, corporate actions, options chain, brokerage) the build implements, plus data-source discovery failures. Use it to answer 'which provider can backfill bonds here?'. A supported cell is implementation support only: it is not evidence the provider is configured, credentialed, entitled or connected (use get_setup_readiness for prerequisites). Requires the ManageProviders permission. Reading it changes nothing.")]
    public Task<string> GetProviderCapabilityMatrixAsync(CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Provider capability matrix", ProviderCapabilityMatrixRoute, null, null, ct);

    [McpServerTool(Name = "get_instrument_capability_availability")]
    [Description("Answer 'what can Meridian do for this instrument type right now?': for each data workflow (Streaming, Backfill, SymbolSearch, CorporateActions, OptionsChain) it gives a state — Available (a provider is usable now), Impaired (configured but degraded, or required connection evidence is missing), NotConfigured (implemented, but no provider is enabled with usable credentials) or Unsupported (no provider in this build implements it) — with the implementing providers, each one's readiness, and the recommended action and settings link for the closest one. syntheticOnly true means only simulated providers serve the workflow. Their generated data is never market evidence. It joins the capability matrix (implementation) with provider readiness (configuration, credentials, connection), so prefer it over get_provider_capability_matrix when the question is whether something works here. Each type also lists which backtests can price it (backtesting); use get_backtest_support for a particular symbol. Available does not prove a symbol is entitled or that a request will return data, and it does not cover order routing (get_execution_order_terms) or accounting and valuation (get_multi_asset_coverage). Omit instrumentType for every type; an unknown type is rejected with the known list. Reading it changes nothing.")]
    public Task<string> GetInstrumentCapabilityAvailabilityAsync(
        [Description("Optional instrument type, for example Equity, Bond, EquityOption, Future, Forex or Crypto")] string? instrumentType = null,
        CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Instrument capability availability", InstrumentAvailabilityRoute, null, new Dictionary<string, string?>
        {
            ["instrumentType"] = BoundedFilter(instrumentType, nameof(instrumentType)),
        }, ct);

    [McpServerTool(Name = "get_backtest_support")]
    [Description("Answer 'can this be backtested?' before proposing or starting a run: for each symbol, and for every asset class, whether each kind of backtest can price it, from the same rule the engine refuses through. Paths: NativeReplay (a coded strategy), StrategyDefinition (a Strategy Builder definition) and CanonicalCorporateActions (raw prices with the Security Master's own corporate actions). States: Supported, SupportedWithLimits (the reason names a simplification to repeat with any result), DependsOnTerms (ask with the symbol), Unsupported (the run is refused; no configuration helps) and Unknown (the Security Master could not be read, which is never support). A symbol with resolution NotFound is replayed as plain USD shares, so say so. It does not establish that price history is stored, and never authority to trade. Reading it changes nothing and starts no run.")]
    public Task<string> GetBacktestSupportAsync(
        [Description("Optional comma-separated symbols, at most 50, for example AAPL,ESZ6. Omit for asset classes only")] string? symbols = null,
        CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Backtest support", BacktestSupportRoute, null, new Dictionary<string, string?>
        {
            ["symbols"] = BoundedFilter(symbols, nameof(symbols), maximumLength: 1024),
        }, ct);

    [McpServerTool(Name = "get_multi_asset_coverage")]
    [Description("Read Meridian's operational coverage by asset class, the same coverage the Portfolio workspace shows: for each asset class its status, the evidence each workflow needs (quotes, corporate actions, accruals, valuation), the blockers that keep it from being ready, its ledger classification and reconciliation signals; and for each asset pack its lifecycle-event coverage, valuation methods, accounting rules, whether admission is enforced, and plannedAssetClasses the Security Master cannot represent yet. Optionally narrowed to one fund account, legal entity or asset class. A class with blockers is not ready for the blocked workflow, so do not present its positions as priced, valued or accounted for. Planned classes are not supported. Reading it changes nothing.")]
    public Task<string> GetMultiAssetCoverageAsync(
        [Description("Optional fund account identifier (GUID)")] string? fundAccountId = null,
        [Description("Optional legal entity")] string? entity = null,
        [Description("Optional asset class, for example Equity, Bond or Loan")] string? assetClass = null,
        CancellationToken ct = default) =>
        WorkstationReads.ReadAsync(api, "Multi-asset coverage", MultiAssetCoverageRoute, null, new Dictionary<string, string?>
        {
            ["fundAccountId"] = OptionalGuid(fundAccountId, nameof(fundAccountId)),
            ["entity"] = BoundedFilter(entity, nameof(entity)),
            ["assetClass"] = BoundedFilter(assetClass, nameof(assetClass)),
        }, ct);

    /// <summary>
    /// The host answers 200 with no account evidence when the fund account is not a GUID, which
    /// reads as account-scoped coverage. Refuse it here so the caller learns the scope was wrong.
    /// </summary>
    private static string? OptionalGuid(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!Guid.TryParse(value.Trim(), out var parsed) || parsed == Guid.Empty)
            throw new ArgumentException("A non-empty GUID identifier is required.", parameter);
        return parsed.ToString("D");
    }

    private static string? BoundedFilter(string? value, string parameter, int maximumLength = 256)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Length > maximumLength || value.Any(char.IsControl))
            throw new ArgumentException($"Filter values must be at most {maximumLength} characters without control characters.", parameter);
        return value.Trim();
    }
}
