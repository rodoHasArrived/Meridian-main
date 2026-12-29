using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.Setup;

/// <summary>Result of one host lifecycle readiness check, as reported by <c>/ready</c>.</summary>
public sealed record SetupLifecycleCheckEvidence(LifecycleCheckStatus Status, string Message);

/// <summary>Which PostgreSQL schemas the host attested as migrated during this process.</summary>
public sealed record SetupSchemaEvidence(
    bool LedgerReady,
    bool FundAccountsReady,
    bool FundStructureReady,
    bool DirectLendingReady = false,
    bool BankingReady = false,
    bool MoneyMarketReady = false,
    bool AssetOperationsReady = false)
{
    public bool SecurityMasterSchemaReady { get; init; }
    public bool SecurityMasterTermsVerified { get; init; }
}

/// <summary>
/// Connection evidence for one provider, taken from the host's provider readiness read model
/// (<c>/api/providers/readiness</c>). It records credentials and connection tests only; it never
/// carries secrets, and it says nothing about which feeds, instruments, or accounts are entitled.
/// </summary>
public sealed record SetupProviderEvidence(
    string ProviderId,
    string DisplayName,
    ProviderReadinessStatusDto Status,
    ProviderCredentialStateDto CredentialState,
    ProviderVerificationStateDto VerificationState,
    DateTimeOffset? LastVerifiedAt);

/// <summary>
/// Facts gathered from the host's authoritative services. The planner never reads configuration
/// or environment itself, so every readiness result is traceable to one of these facts.
/// A <see langword="null"/> member means the evidence could not be gathered and must never be
/// read as success.
/// </summary>
public sealed record SetupAssistantEvidence(
    SetupEnvironmentDto Environment,
    IReadOnlyDictionary<string, SetupLifecycleCheckEvidence>? LifecycleChecks,
    string? LifecycleUnavailableReason,
    IReadOnlyCollection<string> PersistenceConfiguredDomains,
    SetupSchemaEvidence? Schemas,
    string? MarketDataSource,
    SetupBrokerageEvidence? Brokerage,
    SetupProviderEvidence? MarketDataProvider = null,
    SetupProviderEvidence? BrokerageProvider = null,
    string EvaluatedBy = SetupAssistantPlanner.HostEvaluator,
    SetupPriceHistoryEvidence? PriceHistory = null,
    bool MarketDataSourceChangePending = false,
    SetupInstrumentIdentityEvidence? InstrumentIdentity = null)
{
    /// <summary>
    /// True when the evidence was gathered by the offline command-line assessment rather than a
    /// running host: runtime checks the host performs (workstation bundle, database connectivity
    /// and schema, provider connections) were not observed and must stay unverified.
    /// </summary>
    public bool IsOffline => string.Equals(EvaluatedBy, SetupAssistantPlanner.OfflineEvaluator, StringComparison.Ordinal);
}

/// <summary>
/// What the host's own Security Master validation gate decided for a few instruments that have
/// stored bars. A backtest asks the same gate and is refused when any of its instruments fails.
/// </summary>
public sealed record SetupInstrumentIdentityEvidence(
    IReadOnlyList<string> AcceptedSymbols,
    IReadOnlyList<string> RefusedSymbols);

/// <summary>Personal, secret-free setup progress for one operator.</summary>
public sealed record SetupAssistantProgress(
    string? ProfileId,
    IReadOnlyList<string> AdditionalCapabilityIds,
    IReadOnlyList<string> DeferredPrerequisiteIds,
    IReadOnlyDictionary<string, DateTimeOffset> LastVerifiedAtUtc)
{
    public static SetupAssistantProgress Empty { get; } = new(
        null,
        Array.Empty<string>(),
        Array.Empty<string>(),
        new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Turns host evidence into capability readiness and an ordered setup plan. Pure and
/// deterministic: the same evidence and progress always produce the same plan.
/// </summary>
public static class SetupAssistantPlanner
{
    public const string DatabaseDocumentation = "docs/reference/environment-variables.md";
    public const string SecurityMasterActivationDocumentation = "docs/operators/security-master-terms-contract-rollout.md";
    public const string LiveExecutionDocumentation = "docs/engineering/live-trading-engine.md";
    public const string ProviderDocumentation = "docs/operators/provider-credentials.md";
    public const string PaperTradingDocumentation = "docs/operators/setup-assistant.md";

    /// <summary>Evidence gathered by the running Meridian host.</summary>
    public const string HostEvaluator = "host";

    /// <summary>
    /// Evidence gathered by <c>--setup-readiness</c> on this machine without a running host. It can
    /// read configuration and the data directory, but never observes runtime checks.
    /// </summary>
    public const string OfflineEvaluator = "offline-cli";

    /// <summary>
    /// The operator-facing label of a Setup Assistant capability, or null when no capability has
    /// that id. Lets other surfaces (feature switches, the CLI) name the readiness a feature
    /// depends on without evaluating it.
    /// </summary>
    public static string? GetCapabilityLabel(string? capabilityId) =>
        string.IsNullOrWhiteSpace(capabilityId)
            ? null
            : CapabilityCatalog.FirstOrDefault(definition =>
                string.Equals(definition.Id, capabilityId.Trim(), StringComparison.Ordinal))?.Label;

    private sealed record PrerequisiteDefinition(
        string Id,
        string Label,
        SetupConfigurationAuthority Authority);

    private sealed record CapabilityDefinition(
        string Id,
        string Label,
        string Outcome,
        string[] Required,
        string[] Optional,
        string? FirstUseLabel,
        string? FirstUseRoute);

    // Catalog order is the configuration order: earlier prerequisites must be in place before
    // later ones can be verified (configuration and storage before databases, database
    // connections before schemas, data sources before execution).
    private static readonly PrerequisiteDefinition[] PrerequisiteCatalog =
    [
        new("configuration-file", "Host configuration file", SetupConfigurationAuthority.HostConfiguration),
        new("data-root", "Local data directory", SetupConfigurationAuthority.HostConfiguration),
        new("workstation-assets", "Browser workstation bundle", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-security-master", "Security Master database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-ledger", "Ledger database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-fund-accounts", "Fund accounts database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-fund-structure", "Fund structure database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-direct-lending", "Direct lending database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-banking", "Banking database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-money-market", "Money-market database connection", SetupConfigurationAuthority.HostEnvironment),
        new("persistence-asset-operations", "Asset operations database connection", SetupConfigurationAuthority.HostEnvironment),
        new("schema-security-master", "Security Master schema and terms compatibility", SetupConfigurationAuthority.HostEnvironment),
        new("schema-ledger", "Ledger schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-fund-accounts", "Fund accounts schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-fund-structure", "Fund structure schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-direct-lending", "Direct lending schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-banking", "Banking schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-money-market", "Money-market schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("schema-asset-operations", "Asset operations schema migrated", SetupConfigurationAuthority.HostEnvironment),
        new("reporting-durability", "Durable reporting components", SetupConfigurationAuthority.HostEnvironment),
        new("market-data-source", "Market data source", SetupConfigurationAuthority.HostConfiguration),
        new("price-history", "Stored price history", SetupConfigurationAuthority.HostData),
        new("instrument-identity", "Instruments accepted by Security Master", SetupConfigurationAuthority.HostData),
        new("paper-order-routing", "Simulated order routing", SetupConfigurationAuthority.HostConfiguration),
        new("brokerage-gateway", "Brokerage gateway", SetupConfigurationAuthority.HostConfiguration),
        new("live-execution-authority", "Live trading authority", SetupConfigurationAuthority.Governed)
    ];

    // A prerequisite that cannot be acted on until another one is configured. When the
    // dependency is still unmet, the dependent step is folded into it instead of being listed
    // as separate work (a schema cannot be migrated before its database is configured).
    private static readonly IReadOnlyDictionary<string, string[]> BlockedUntil = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["schema-security-master"] = ["persistence-security-master"],
        ["schema-ledger"] = ["persistence-ledger"],
        ["schema-fund-accounts"] = ["persistence-fund-accounts"],
        ["schema-fund-structure"] = ["persistence-fund-structure"],
        ["schema-direct-lending"] = ["persistence-direct-lending"],
        ["schema-banking"] = ["persistence-banking"],
        ["schema-money-market"] = ["persistence-money-market"],
        ["schema-asset-operations"] = ["persistence-asset-operations"],
        ["reporting-durability"] = ["persistence-ledger"],
        ["instrument-identity"] = ["persistence-security-master", "price-history"]
    };

    private static readonly CapabilityDefinition[] CapabilityCatalog =
    [
        new("local-workspace", "Local workstation", "Open Meridian and keep local workspace data.",
            ["configuration-file", "data-root", "workstation-assets"], [], "Open the workstation", "/"),
        new("historical-research", "Historical research and backtesting", "Backtest a strategy against stored price history.",
            ["data-root", "persistence-security-master", "price-history", "instrument-identity"], [], "Backtest a strategy", "/strategy/builder"),
        new("market-data-collection", "Market data collection", "Collect, store, and compare market data.",
            ["data-root", "market-data-source"], ["persistence-security-master"], "Open Data", "/data"),
        new("security-master", "Security Master", "Keep durable instrument identities and terms.",
            ["persistence-security-master", "schema-security-master"], [], "Open Security Master", "/data/security-master"),
        new("portfolio-records", "Portfolio records", "Track accounts, positions, and holdings durably.",
            ["persistence-fund-accounts", "schema-fund-accounts"], [], "Open Portfolio", "/portfolio"),
        new("investment-accounting", "Investment accounting", "Post to books, reconcile, and close periods with retained evidence.",
            ["persistence-ledger", "schema-ledger", "persistence-fund-structure", "schema-fund-structure"], ["persistence-security-master"], "Open Accounting", "/accounting"),
        new("loan-servicing", "Loan servicing", "Set up loans and keep their servicing history.",
            ["persistence-direct-lending", "schema-direct-lending"], [], "Open the loan book", "/portfolio/loan-book"),
        new("payment-approvals", "Payment approvals", "Review payments and keep bank transactions.",
            ["persistence-banking", "schema-banking"], [], "Open approvals", "/accounting/approvals"),
        new("asset-operations", "Asset operations", "Keep instrument positions and their accounting events, such as factor paydowns.",
            ["persistence-asset-operations", "schema-asset-operations"], ["persistence-security-master"], "Open factor paydown", "/accounting/factor-paydown"),
        // Read through the API only: no workstation page shows these records yet.
        new("money-market-funds", "Money-market funds", "Keep money-market fund records and liquidity settings.",
            ["persistence-money-market", "schema-money-market"], [], null, null),
        new("governed-reporting", "Governed reporting", "Run reports whose evidence survives a restart.",
            ["persistence-ledger", "schema-ledger", "reporting-durability"], [], "Run a report", "/reporting/run"),
        new("paper-execution", "Paper trading", "Simulate orders against a paper gateway; no real orders are sent.",
            ["paper-order-routing", "market-data-source"], [], "Open Trading", "/trading"),
        new("live-execution", "Live trading", "Route real orders to a broker after promotion and approval.",
            ["brokerage-gateway", "live-execution-authority"], [], null, null)
    ];

    private static readonly SetupProfileDto[] ProfileCatalog =
    [
        new("minimal-offline", "Minimal or offline",
            "Local workspace and market data on this machine, including generated synthetic prices. No database, provider account, or internet connection required. Backtesting also needs the Security Master database; add it when you want it.",
            ["local-workspace", "market-data-collection"]),
        new("market-data", "Market data workstation",
            "Collect, store, and compare market data from configured providers.",
            ["local-workspace", "market-data-collection", "security-master"]),
        new("strategy-research", "Quantitative research",
            "Research and backtest strategies, then validate them with paper trading.",
            ["local-workspace", "historical-research", "market-data-collection", "paper-execution"]),
        new("personal-portfolio", "Portfolio management",
            "Track accounts, holdings, and portfolio changes.",
            ["local-workspace", "portfolio-records", "market-data-collection"]),
        new("accounting-reconciliation", "Investment accounting",
            "Books, reconciliation, close, and governed reporting with durable evidence.",
            ["local-workspace", "security-master", "portfolio-records", "investment-accounting", "governed-reporting"]),
        new("fund-operations", "Fund operations",
            "Daily fund controls, accounting, and governed reporting.",
            ["local-workspace", "security-master", "portfolio-records", "investment-accounting", "governed-reporting"]),
        new("trading-execution", "Trading and execution",
            "Research, paper trading, and preparation for governed live execution. Setup never grants trading authority.",
            ["local-workspace", "historical-research", "market-data-collection", "paper-execution", "live-execution"]),
        new("custom", "Custom",
            "Start from the local workstation and add only the capabilities you choose.",
            ["local-workspace"])
    ];

    public static IReadOnlyList<SetupProfileDto> Profiles => ProfileCatalog;

    /// <summary>Every capability id the planner evaluates, in catalog order.</summary>
    public static IReadOnlyList<string> CapabilityIds { get; } = CapabilityCatalog.Select(capability => capability.Id).ToArray();

    /// <summary>Capabilities that list <paramref name="prerequisiteId"/> as a required or optional prerequisite, in catalog order.</summary>
    public static IReadOnlyList<string> CapabilitiesRequiring(string prerequisiteId) =>
        CapabilityCatalog
            .Where(capability => capability.Required.Contains(prerequisiteId, StringComparer.OrdinalIgnoreCase)
                || capability.Optional.Contains(prerequisiteId, StringComparer.OrdinalIgnoreCase))
            .Select(capability => capability.Id)
            .ToArray();

    public static bool IsKnownProfile(string id) =>
        ProfileCatalog.Any(profile => profile.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static bool IsKnownCapability(string id) =>
        CapabilityCatalog.Any(capability => capability.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static bool IsKnownPrerequisite(string id) =>
        PrerequisiteCatalog.Any(prerequisite => prerequisite.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static string CanonicalProfileId(string id) =>
        ProfileCatalog.First(profile => profile.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id;

    public static string CanonicalCapabilityId(string id) =>
        CapabilityCatalog.First(capability => capability.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id;

    public static string CanonicalPrerequisiteId(string id) =>
        PrerequisiteCatalog.First(prerequisite => prerequisite.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Id;

    /// <summary>
    /// Statuses that mean something must change before the capability can work. Unverified states
    /// are not blocking: the host could not check them, which is not evidence of a problem.
    /// </summary>
    public static bool IsBlocking(SetupCapabilityStatus status) => status
        is SetupCapabilityStatus.NotConfigured
        or SetupCapabilityStatus.ConfigurationIncomplete
        or SetupCapabilityStatus.ConfigurationInvalid
        or SetupCapabilityStatus.DependencyUnavailable;

    /// <summary>
    /// Evaluates the capabilities one workstation page needs. Each carries only its own remaining
    /// setup steps. Personal goals and deferrals do not apply: deferring a step leaves the page
    /// just as limited.
    /// </summary>
    public static SetupPageReadinessDto BuildPage(
        string page,
        IReadOnlyList<string> capabilityIds,
        SetupAssistantEvidence evidence,
        DateTimeOffset evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(capabilityIds);

        var plan = Build(evidence, SetupAssistantProgress.Empty with { AdditionalCapabilityIds = capabilityIds }, evaluatedAtUtc);
        var capabilities = capabilityIds.Select(id =>
        {
            var capability = plan.Capabilities.First(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var steps = plan.Plan
                .Where(step => step.UnblocksCapabilityIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                .Select((step, index) => step with { Order = index + 1 })
                .ToArray();
            return new SetupPageCapabilityDto(
                capability.Id,
                capability.Label,
                capability.Status,
                Headline(capability.Label, capability.Status),
                capability.StatusDetail,
                IsBlocking(capability.Status) || capability.Status == SetupCapabilityStatus.Degraded,
                steps);
        }).ToArray();

        return new SetupPageReadinessDto(plan.EvaluatedAtUtc, plan.EvaluatedBy, page, capabilities);
    }

    private static string Headline(string label, SetupCapabilityStatus status) => status switch
    {
        SetupCapabilityStatus.Ready => $"{label}: ready",
        SetupCapabilityStatus.AvailableUnverified => $"{label}: configured but not verified",
        SetupCapabilityStatus.Degraded => $"{label}: degraded",
        SetupCapabilityStatus.NotConfigured => $"{label}: not configured on this host",
        SetupCapabilityStatus.ConfigurationIncomplete => $"{label}: setup is incomplete",
        SetupCapabilityStatus.ConfigurationInvalid => $"{label}: configuration was rejected",
        SetupCapabilityStatus.DependencyUnavailable => $"{label}: a dependency is unavailable",
        SetupCapabilityStatus.RestrictedByAuthorization => $"{label}: governed separately",
        _ => $"{label}: not verified"
    };

    public static SetupAssistantPlanDto Build(
        SetupAssistantEvidence evidence,
        SetupAssistantProgress progress,
        DateTimeOffset evaluatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(progress);

        var deferred = new HashSet<string>(progress.DeferredPrerequisiteIds, StringComparer.OrdinalIgnoreCase);
        var prerequisites = PrerequisiteCatalog
            .Select(definition => EvaluatePrerequisite(definition, evidence, deferred.Contains(definition.Id)))
            .ToArray();
        var byId = prerequisites.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);

        var selected = SelectedCapabilityIds(progress);
        var capabilities = CapabilityCatalog
            .Select(definition => EvaluateCapability(definition, byId, evidence, progress, selected.Contains(definition.Id)))
            .ToArray();

        var plan = BuildPlan(prerequisites, capabilities.Where(capability => capability.IsSelected).ToArray());

        return new SetupAssistantPlanDto(
            evaluatedAtUtc,
            evidence.EvaluatedBy,
            progress.ProfileId,
            progress.AdditionalCapabilityIds,
            evidence.Environment,
            ProfileCatalog,
            capabilities,
            prerequisites,
            plan,
            BuildNotices(evidence));
    }

    private static HashSet<string> SelectedCapabilityIds(SetupAssistantProgress progress)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "local-workspace" };
        var profile = progress.ProfileId is null
            ? null
            : ProfileCatalog.FirstOrDefault(item => item.Id.Equals(progress.ProfileId, StringComparison.OrdinalIgnoreCase));
        if (profile is not null)
        {
            selected.UnionWith(profile.CapabilityIds);
        }

        selected.UnionWith(progress.AdditionalCapabilityIds.Where(IsKnownCapability));
        return selected;
    }

    private static IReadOnlyList<string> BuildNotices(SetupAssistantEvidence evidence)
    {
        var notices = new List<string>
        {
            evidence.IsOffline
                ? "Readiness is evaluated each time this assessment runs. Saving a setting does not mark it ready; only evidence does."
                : "Readiness is evaluated by the Meridian host each time this page loads. Saving a setting does not mark it ready; only host evidence does.",
            "Setup never creates, migrates, or resets databases, and never grants trading authority."
        };
        if (evidence.IsOffline)
        {
            notices.Add("Evaluated from this machine's configuration without a running host. The workstation bundle, database connectivity and schema, and provider connections are verified only by the running host, so they are shown as unverified here.");
        }
        else if (evidence.LifecycleChecks is null)
        {
            notices.Add($"Host readiness checks could not be read ({evidence.LifecycleUnavailableReason ?? "unavailable"}). Affected prerequisites are shown as unverified.");
        }

        return notices;
    }

    private static SetupPrerequisiteDto EvaluatePrerequisite(
        PrerequisiteDefinition definition,
        SetupAssistantEvidence evidence,
        bool isDeferred)
    {
        var (status, detail, remediation) = definition.Id switch
        {
            "configuration-file" => EvaluateConfigurationFile(evidence),
            "data-root" => EvaluateDataRoot(evidence),
            "workstation-assets" => FromLifecycle(evidence, "workstation-assets",
                Remediate("Build the browser workstation bundle (npm --prefix src/Meridian.Ui/dashboard run build) or install a release that includes it, then restart the host.",
                    null, null, [], requiresRestart: true, null)),
            "persistence-security-master" => EvaluatePersistence(evidence, "security-master", "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING"),
            "persistence-ledger" => EvaluatePersistence(evidence, "ledger", "MERIDIAN_LEDGER_CONNECTION_STRING"),
            "persistence-fund-accounts" => EvaluatePersistence(evidence, "fund-accounts", "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING"),
            "persistence-fund-structure" => EvaluatePersistence(evidence, "fund-structure", "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING"),
            "persistence-direct-lending" => EvaluatePersistence(evidence, "direct-lending", "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING"),
            "persistence-banking" => EvaluatePersistence(evidence, "banking", "MERIDIAN_BANKING_CONNECTION_STRING"),
            "persistence-money-market" => EvaluatePersistence(evidence, "money-market", "MERIDIAN_MONEY_MARKET_CONNECTION_STRING"),
            "persistence-asset-operations" => EvaluatePersistence(evidence, "asset-operations", "MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING"),
            "schema-direct-lending" => EvaluateSchema(evidence, "direct-lending", schemas => schemas.DirectLendingReady),
            "schema-banking" => EvaluateSchema(evidence, "banking", schemas => schemas.BankingReady),
            "schema-money-market" => EvaluateSchema(evidence, "money-market", schemas => schemas.MoneyMarketReady),
            "schema-asset-operations" => EvaluateSchema(evidence, "asset-operations", schemas => schemas.AssetOperationsReady),
            "schema-security-master" => EvaluateSecurityMaster(evidence),
            "schema-ledger" => EvaluateSchema(evidence, "ledger", schemas => schemas.LedgerReady),
            "schema-fund-accounts" => EvaluateSchema(evidence, "fund-accounts", schemas => schemas.FundAccountsReady),
            "schema-fund-structure" => EvaluateSchema(evidence, "fund-structure", schemas => schemas.FundStructureReady),
            "reporting-durability" => FromLifecycle(evidence, "reporting-durability",
                Remediate("Durable reporting uses the ledger database. Configure the ledger connection (or MERIDIAN_REPORTING_CONNECTION_STRING) and restart; the host applies the bundled reporting migrations at startup.",
                    null, null, ["MERIDIAN_DATABASE_URL", "MERIDIAN_REPORTING_CONNECTION_STRING"], requiresRestart: true, DatabaseDocumentation)),
            "market-data-source" => EvaluateMarketDataSource(evidence),
            "price-history" => EvaluatePriceHistory(evidence),
            "instrument-identity" => EvaluateInstrumentIdentity(evidence),
            "paper-order-routing" => EvaluatePaperOrderRouting(evidence),
            "brokerage-gateway" => EvaluateBrokerageGateway(evidence),
            "live-execution-authority" => EvaluateLiveAuthority(evidence),
            _ => (SetupPrerequisiteStatus.Unverified, "No evaluation is defined for this prerequisite.", null)
        };

        return new SetupPrerequisiteDto(definition.Id, definition.Label, status, detail, definition.Authority, remediation, isDeferred);
    }

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateConfigurationFile(SetupAssistantEvidence evidence)
    {
        // An absent file is a fresh installation running on built-in defaults: something to
        // configure, not a broken dependency. The host's own check fails for the same reason, so
        // the direct fact wins over the check's "unavailable" wording.
        if (!evidence.Environment.ConfigurationFileExists)
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                $"No configuration file exists at {evidence.Environment.ConfigurationPath}; Meridian is using built-in defaults.",
                ConfigurationFileRemediation(evidence));
        }

        if (evidence.LifecycleChecks?.TryGetValue("configuration", out var check) == true && check.Status != LifecycleCheckStatus.Passing)
        {
            return (MapLifecycle(check.Status), check.Message, ConfigurationFileRemediation(evidence));
        }

        return (SetupPrerequisiteStatus.Satisfied, $"Configuration loaded from {evidence.Environment.ConfigurationPath}.", null);
    }

    private static SetupRemediationDto ConfigurationFileRemediation(SetupAssistantEvidence evidence) =>
        Remediate(
            "Save settings once from Settings, or copy config/appsettings.sample.json to the configuration path. Existing files are never overwritten by setup.",
            "Open Settings", "/settings", [evidence.Environment.ConfigurationPath], requiresRestart: false, null);

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateDataRoot(SetupAssistantEvidence evidence)
    {
        var remediation = Remediate(
            "Point DataRoot at an existing, writable directory with free space. Changing DataRoot does not move data already stored under the previous directory.",
            "Open Diagnostics", "/settings/diagnostics", ["DataRoot"], requiresRestart: true, null);

        // The host's data-root check measures the directory the running host was composed with.
        // After a saved DataRoot change that check still describes the old directory, so it cannot
        // verify the saved one until the host restarts.
        if (evidence.Environment.DataRootChangePendingRestart)
        {
            return (SetupPrerequisiteStatus.ConfiguredUnverified,
                $"DataRoot is saved as {evidence.Environment.DataRoot}, but the running host still uses {evidence.Environment.EffectiveDataRoot} until it restarts. Data under the old directory was not moved.",
                Remediate(
                    "Restart the Meridian host to start using the saved data directory, then recheck readiness.",
                    null, null, ["DataRoot"], requiresRestart: true, null));
        }

        if (evidence.Environment.DataRootAccessDenied)
        {
            return (SetupPrerequisiteStatus.Invalid,
                $"Data directory {evidence.Environment.DataRoot} exists, but Meridian cannot list it. Grant the account running the host read and write access.",
                remediation);
        }

        if (evidence.LifecycleChecks?.TryGetValue("data-root", out var check) == true)
        {
            return (MapLifecycle(check.Status), check.Message, check.Status == LifecycleCheckStatus.Passing ? null : remediation);
        }

        if (!evidence.Environment.DataRootExists)
        {
            return (SetupPrerequisiteStatus.Unavailable, $"Data directory {evidence.Environment.DataRoot} does not exist.", remediation);
        }

        // Directory exists, but without the host's own data-root check (free space and
        // writability) we cannot claim it is ready.
        return (SetupPrerequisiteStatus.Unverified,
            $"Data directory {evidence.Environment.DataRoot} exists; the host data-root check was not available.",
            remediation);
    }

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) FromLifecycle(
        SetupAssistantEvidence evidence,
        string checkId,
        SetupRemediationDto remediation)
    {
        if (evidence.LifecycleChecks is null)
        {
            return (SetupPrerequisiteStatus.Unverified, "Host readiness checks could not be read.", remediation);
        }

        if (!evidence.LifecycleChecks.TryGetValue(checkId, out var check))
        {
            return (SetupPrerequisiteStatus.Unverified,
                evidence.IsOffline
                    ? "Only the running host verifies this; the offline assessment did not check it."
                    : "This host does not report this readiness check.",
                remediation);
        }

        var status = MapLifecycle(check.Status);
        return (status, check.Message, status == SetupPrerequisiteStatus.Satisfied ? null : remediation);
    }

    private static SetupPrerequisiteStatus MapLifecycle(LifecycleCheckStatus status) => status switch
    {
        LifecycleCheckStatus.Passing => SetupPrerequisiteStatus.Satisfied,
        LifecycleCheckStatus.Degraded => SetupPrerequisiteStatus.Degraded,
        LifecycleCheckStatus.Failing => SetupPrerequisiteStatus.Unavailable,
        LifecycleCheckStatus.Pending => SetupPrerequisiteStatus.Pending,
        _ => SetupPrerequisiteStatus.Unverified
    };

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluatePersistence(
        SetupAssistantEvidence evidence,
        string domain,
        string variable)
    {
        if (evidence.PersistenceConfiguredDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            // A configured connection string is configuration, not connectivity. Connectivity and
            // schema compatibility are attested separately by the schema prerequisites.
            return (SetupPrerequisiteStatus.Satisfied, $"A {domain} database connection is configured in the host environment.", null);
        }

        return (SetupPrerequisiteStatus.NotConfigured,
            $"No {domain} database connection is configured. {DescribeUnconfiguredStore(domain)}",
            Remediate(
                $"Set MERIDIAN_DATABASE_URL (or {variable}) in the host environment and restart Meridian. The host applies its bundled migrations at startup; setup never creates or migrates a database. {NewSecurityMasterDatabase(domain)}",
                null, null, ["MERIDIAN_DATABASE_URL", variable], requiresRestart: true,
                domain == "security-master" ? SecurityMasterActivationDocumentation : DatabaseDocumentation));
    }

    /// <summary>
    /// The host refuses to start on a Security Master database whose terms capability floor was
    /// never activated (<c>SecurityMasterTermsCapabilityVerifier</c>), and migrations only create the
    /// empty table. MERIDIAN_DATABASE_URL configures Security Master too, so every step that names it
    /// says so before the restart rather than after the host fails to come back.
    /// </summary>
    private static string NewSecurityMasterDatabase(string domain) => domain == "security-master"
        ? "On a new database the host then stops until an authorized operator activates the Security Master terms capability floor; plan that before you restart."
        : $"MERIDIAN_DATABASE_URL also configures Security Master: on a new database the host then stops until an authorized operator activates its terms capability floor ({SecurityMasterActivationDocumentation}).";

    /// <summary>
    /// What the host does without each database, as <c>StorageFeatureRegistration</c> and
    /// <c>PortfolioRecordsServiceRegistration</c> compose it. The domains differ: some have no
    /// store at all, others fall back to a local file or to memory.
    /// </summary>
    private static string DescribeUnconfiguredStore(string domain) => domain switch
    {
        "ledger" => "This host has no ledger store, so ledger books and journal posting are unavailable.",
        "security-master" => "This host has no Security Master store: instruments cannot be created or amended, and lookups return no records.",
        "fund-accounts" => "Fund accounts are kept in a local file under the data directory (governance/fund-accounts.json). That mode is for development only.",
        "fund-structure" => "The fund structure is kept in a local file under the data directory (governance/fund-structure.json). That mode is for development only.",
        "direct-lending" => "Loans and their servicing history are held in memory and lost when the host restarts. That mode is for development only.",
        "banking" => "Payments and bank transactions are held in memory and lost when the host restarts. That mode is for development only.",
        "money-market" => "Money-market fund records are held in memory and lost when the host restarts. That mode is for development only.",
        "asset-operations" => "Instrument positions and their accounting events are held in memory and lost when the host restarts. That mode is for development only.",
        _ => "This host has no database-backed store for it."
    };

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateSecurityMaster(SetupAssistantEvidence evidence)
    {
        var schema = EvaluateSchema(evidence, "security-master", schemas => schemas.SecurityMasterSchemaReady);
        if (schema.Status != SetupPrerequisiteStatus.Satisfied)
            return schema;

        if (evidence.Schemas?.SecurityMasterTermsVerified != true)
        {
            return (SetupPrerequisiteStatus.Unverified,
                "The host migrated the Security Master schema. It has not confirmed terms compatibility at startup.",
                Remediate("Check the startup log and the active Security Master terms capability floor. Setup cannot activate it.",
                    "Open Diagnostics", "/settings/diagnostics", [], requiresRestart: false, SecurityMasterActivationDocumentation));
        }

        return (SetupPrerequisiteStatus.Satisfied,
            "The host confirmed the Security Master schema and verified terms compatibility at startup.", null);
    }

    private static (SetupPrerequisiteStatus Status, string Detail, SetupRemediationDto? Remediation) EvaluateSchema(
        SetupAssistantEvidence evidence,
        string domain,
        Func<SetupSchemaEvidence, bool> isReady)
    {
        if (!evidence.PersistenceConfiguredDomains.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                $"Requires the {domain} database connection first.",
                null);
        }

        if (evidence.LifecycleChecks?.TryGetValue("postgresql", out var database) == true
            && database.Status == LifecycleCheckStatus.Pending)
        {
            return (SetupPrerequisiteStatus.Pending, "Database startup is still running; schema readiness is not yet known.", null);
        }

        if (evidence.IsOffline || evidence.Schemas is null)
        {
            return (SetupPrerequisiteStatus.Unverified,
                evidence.IsOffline
                    ? $"Only the running host confirms the {domain} schema, when it migrates at startup. The offline assessment does not connect to the database; use Assess upgrade readiness in Settings to inspect pending migrations read-only."
                    : "This host does not report schema migration evidence.",
                null);
        }

        if (isReady(evidence.Schemas))
        {
            return (SetupPrerequisiteStatus.Satisfied, $"The host connected and confirmed the {domain} schema is migrated.", null);
        }

        // The connection is configured and startup finished, but the host never attested the
        // schema: the database was unreachable, rejected the credentials, or a migration failed.
        return (SetupPrerequisiteStatus.Invalid,
            $"The {domain} connection is configured, but the host did not confirm a migrated schema. The database may be unreachable, reject the credentials, or have a migration that did not complete.",
            Remediate(
                "Review the host startup log for the migration error, correct the connection or database permissions, and restart. Migrations run only through the host's governed startup path; setup does not run them.",
                "Open Diagnostics", "/settings/diagnostics", ["MERIDIAN_DATABASE_URL"], requiresRestart: true, DatabaseDocumentation));
    }

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateMarketDataSource(SetupAssistantEvidence evidence)
    {
        var source = evidence.MarketDataSource;
        if (source is null)
        {
            return (SetupPrerequisiteStatus.Unverified,
                "The host configuration could not be read, so the configured market data source is unknown.",
                Remediate("Open Settings to review the configuration file; setup does not rewrite it.",
                    "Open Settings", "/settings", ["DataSource"], requiresRestart: false, null));
        }

        // Everything below describes the saved source. Until the host restarts it still runs the
        // source it started with, so evidence about the saved one is not evidence of what is running.
        if (evidence.MarketDataSourceChangePending)
        {
            return (SetupPrerequisiteStatus.ConfiguredUnverified,
                $"Market data source '{source}' is saved, but the running host has not confirmed it and may still use the source it started with.",
                Remediate("Restart the Meridian host to use the saved market data source, then recheck readiness.",
                    "Open Provider Connections", "/settings/providers", ["DataSource"], requiresRestart: true, ProviderDocumentation));
        }

        if (source.Equals("synthetic", StringComparison.OrdinalIgnoreCase))
        {
            return (SetupPrerequisiteStatus.Satisfied,
                "Synthetic market data is configured. It is deterministic demonstration data, labelled as synthetic, and never a substitute for real prices.",
                Remediate("Connect a market-data provider when you need real prices. Paper and read-only options are listed first.",
                    "Open Provider Connections", "/settings/providers", ["DataSource"], requiresRestart: false, ProviderDocumentation));
        }

        var remediation = Remediate("Test the connection from Provider Connections and review which feeds it is entitled to.",
            "Open Provider Connections", "/settings/providers", ["DataSource"], requiresRestart: false, ProviderDocumentation);
        return FromProviderEvidence(evidence.MarketDataProvider, $"Market data source '{source}'", remediation,
            "A verified connection does not establish entitlement to every feed, exchange, or instrument the provider offers; entitlement shows only when data arrives.");
    }

    private const string BackfillRoute = "/data/backfills";

    /// <summary>
    /// A backtest replays bars already stored under the data directory, so a configured market
    /// data source is no substitute for them.
    /// </summary>
    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluatePriceHistory(SetupAssistantEvidence evidence)
    {
        var history = evidence.PriceHistory;
        switch (history?.State)
        {
            case SetupPriceHistoryState.DailyBarsStored:
                var count = $"{(history.IsPartial ? "at least " : string.Empty)}{history.SymbolCount} {(history.SymbolCount == 1 ? "instrument" : "instruments")}";
                var more = history.SymbolCount > history.ExampleSymbols.Count ? ", …" : string.Empty;
                var origin = history.BarSources.Count == 0
                    ? "Where the bars came from was not determined."
                    : $"Sources seen: {string.Join(", ", history.BarSources)}.";
                var refused = history.UnreplayableSymbols is { Count: > 0 } mixed
                    ? $" A backtest over {string.Join(", ", mixed)} finds no bars: it reads only the instrument's own folder, and those bars are stored elsewhere."
                    : string.Empty;
                return (SetupPrerequisiteStatus.Satisfied,
                    $"Daily bars are stored for {count} ({string.Join(", ", history.ExampleSymbols)}{more}). {origin}{refused} A backtest is still refused when no stored bars cover its own instruments and dates.",
                    null);

            case SetupPriceHistoryState.OtherMarketDataOnly:
                return (SetupPrerequisiteStatus.ConfiguredUnverified,
                    history.UnreplayableSymbols is { Count: > 0 } unreadable
                        ? $"Daily bars are stored for {string.Join(", ", unreadable)}, but a backtest finds none: it reads only the instrument's own folder, and those bars are stored elsewhere."
                        : "Market data files are stored, but no daily bars. Strategy Builder backtests read daily bars.",
                    PriceHistoryRemediation(history));

            case SetupPriceHistoryState.Empty:
                return (SetupPrerequisiteStatus.NotConfigured,
                    "No price history is stored in the data directory, so a backtest has nothing to replay. Choosing a market data source does not load any.",
                    PriceHistoryRemediation(history));

            default:
                return (SetupPrerequisiteStatus.Unverified,
                    "Stored price history could not be inspected completely, so whether any daily bars exist is unknown.",
                    PriceHistoryRemediation(history));
        }
    }

    /// <summary>
    /// Every host checks a backtest's instruments with the Security Master validation gate before it
    /// starts. Only that gate's own answer satisfies this; a configured database does not.
    /// </summary>
    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateInstrumentIdentity(SetupAssistantEvidence evidence)
    {
        if (!evidence.PersistenceConfiguredDomains.Contains("security-master", StringComparer.OrdinalIgnoreCase))
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                "Requires the Security Master database connection first. A backtest is refused when Security Master does not know its instruments.", null);
        }

        if (evidence.PriceHistory?.State == SetupPriceHistoryState.Empty)
            return (SetupPrerequisiteStatus.NotConfigured, "Requires stored price history first.", null);

        if (evidence.InstrumentIdentity is not { } identity)
        {
            return (SetupPrerequisiteStatus.Unverified,
                evidence.IsOffline
                    ? "Only the running host can ask Security Master whether it accepts the stored instruments."
                    : "Security Master did not answer whether it accepts the stored instruments.",
                null);
        }

        var remediation = Remediate(
            "Create or correct the Security Master record for each instrument you want to backtest. Setup never creates instrument records.",
            "Open Security Master", "/data/security-master", [], requiresRestart: false, null);
        if (identity.AcceptedSymbols.Count == 0)
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                $"Security Master refuses every instrument checked ({string.Join(", ", identity.RefusedSymbols)}), so a backtest over them is refused.",
                remediation);
        }

        var refused = identity.RefusedSymbols.Count == 0
            ? string.Empty
            : $" It refuses {string.Join(", ", identity.RefusedSymbols)}.";
        return (SetupPrerequisiteStatus.Satisfied,
            $"Security Master accepts {string.Join(", ", identity.AcceptedSymbols)}.{refused} Only a few instruments with stored bars are checked here; a backtest checks all of its own.",
            identity.RefusedSymbols.Count == 0 ? null : remediation);
    }

    private static SetupRemediationDto PriceHistoryRemediation(SetupPriceHistoryEvidence? history)
    {
        const string import = "You can also import a CSV on the host with --import-bars-csv.";
        const string enableSynthetic = "To work offline, turn on generated prices in the Setup Assistant in Settings.";
        var sources = history?.HistoricalSources;

        if (sources is null)
        {
            return Remediate($"Start the host and load daily bars from Backfills. {import}",
                "Open Backfills", BackfillRoute, [], requiresRestart: false, null);
        }

        if (sources.Count == 0)
        {
            return Remediate($"No historical source is active on this host. Connect one in Provider Connections. {enableSynthetic} {import}",
                "Open Provider Connections", "/settings/providers", [SetupGeneratedPricesService.ConfigurationKey], requiresRestart: false, ProviderDocumentation);
        }

        var simulated = sources.FirstOrDefault(source => source.IsSimulated);
        var real = sources.Where(source => !source.IsSimulated).Select(source => source.DisplayName).ToArray();

        // The link fills in the backfill form only when generated prices are the only choice. With a
        // real source available the operator picks, so demonstration bars never land in a store of
        // real ones by default.
        if (simulated is not null && real.Length == 0)
        {
            return Remediate(
                $"Load daily bars from Backfills. {simulated.DisplayName} needs no account or internet connection; its prices are generated for demonstration and are never real prices. No source of real prices is active. {import}",
                "Load generated prices",
                $"{BackfillRoute}?load=history&provider={Uri.EscapeDataString(simulated.ProviderId)}&symbols=SPY",
                [], requiresRestart: false, null);
        }

        var offline = simulated is null
            ? enableSynthetic
            : $"{simulated.DisplayName} works offline but generates demonstration prices.";
        return Remediate(
            $"Load daily bars from Backfills. Sources of real prices: {string.Join(", ", real)}. {offline} {import}",
            "Load price history", $"{BackfillRoute}?load=history", [], requiresRestart: false, null);
    }

    /// <summary>
    /// Maps provider readiness evidence onto a prerequisite. Only a connection the host verified
    /// and currently sees as ready satisfies it; credentials alone, a stale test, or no evidence
    /// stay "configured but not verified". Entitlement and authority are never inferred.
    /// </summary>
    internal static (SetupPrerequisiteStatus, string, SetupRemediationDto?) FromProviderEvidence(
        SetupProviderEvidence? provider,
        string subject,
        SetupRemediationDto remediation,
        string scopeCaveat)
    {
        if (provider is null)
        {
            return (SetupPrerequisiteStatus.ConfiguredUnverified,
                $"{subject} is configured, but the host has no connection evidence for it yet. Run a connection test to verify it. {scopeCaveat}",
                remediation);
        }

        var name = provider.DisplayName;
        if (provider.CredentialState is ProviderCredentialStateDto.Missing)
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                $"{subject} is selected, but {name} has no stored credentials.", remediation);
        }

        if (provider.CredentialState is ProviderCredentialStateDto.Partial)
        {
            return (SetupPrerequisiteStatus.NotConfigured,
                $"{subject} is selected, but only some of the credentials {name} needs are stored.", remediation);
        }

        if (provider.CredentialState is ProviderCredentialStateDto.Invalid
            || provider.VerificationState is ProviderVerificationStateDto.Failed
            || provider.Status is ProviderReadinessStatusDto.Blocked)
        {
            return (SetupPrerequisiteStatus.Invalid,
                $"{name} rejected its stored credentials or its last connection test failed.", remediation);
        }

        if (provider.Status is ProviderReadinessStatusDto.Degraded)
        {
            return (SetupPrerequisiteStatus.Degraded,
                $"{name} is connected but degraded (failover active or a high degradation score). {scopeCaveat}", remediation);
        }

        if (provider.VerificationState is ProviderVerificationStateDto.Verified or ProviderVerificationStateDto.NotRequired
            && provider.Status is ProviderReadinessStatusDto.Ready)
        {
            var when = provider.LastVerifiedAt is { } at ? $" (last verified {at:yyyy-MM-dd HH:mm} UTC)" : string.Empty;
            return (SetupPrerequisiteStatus.Satisfied,
                $"{name} connection is verified by the host{when}. {scopeCaveat}", null);
        }

        return (SetupPrerequisiteStatus.ConfiguredUnverified,
            provider.VerificationState is ProviderVerificationStateDto.Stale
                ? $"{name} was verified before, but that test is stale. Test the connection again. {scopeCaveat}"
                : $"{name} has credentials, but the host has not verified a live connection. {scopeCaveat}",
            remediation);
    }

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateBrokerageGateway(SetupAssistantEvidence evidence)
    {
        if (evidence.Brokerage is null)
        {
            return (SetupPrerequisiteStatus.Unverified, "This host does not report its brokerage gateway configuration.", null);
        }

        if (evidence.Brokerage.Gateway.Equals("paper", StringComparison.OrdinalIgnoreCase))
        {
            return (SetupPrerequisiteStatus.Satisfied, "The paper gateway is selected; orders are simulated and never sent to a broker.", null);
        }

        return FromProviderEvidence(
            evidence.BrokerageProvider,
            $"Brokerage gateway '{evidence.Brokerage.Gateway}'",
            Remediate("Verify the brokerage connection and its account scope.", "Open Provider Connections", "/settings/providers",
                ["Execution:Brokerage:Gateway"], requiresRestart: true, ProviderDocumentation),
            "A verified connection does not grant trading authority or widen account scope; live orders stay governed by promotion and approval.");
    }

    /// <summary>
    /// Paper trading is judged by the answer of the host's own order gate, not by the gateway's
    /// name: the gate refuses every paper order until they are switched on, and a host routed to a broker does not
    /// simulate orders at all, however well that connection tests.
    /// </summary>
    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluatePaperOrderRouting(SetupAssistantEvidence evidence)
    {
        if (evidence.Brokerage?.PaperOrders is not { } orders)
            return (SetupPrerequisiteStatus.Unverified, "This host does not report whether it accepts simulated orders.", null);

        var refusal = orders.Refusal is null ? string.Empty : $" The host answers: \"{orders.Refusal}\"";
        const string unchanged = "Setup does not change order routing.";
        switch (orders.State)
        {
            case SetupPaperOrderState.Admitted:
                return (SetupPrerequisiteStatus.Satisfied,
                    "The host's order gate accepts simulated orders, and none are sent to a broker. A paper ticket still needs a fund account, and every order still passes the host's risk checks.",
                    null);

            case SetupPaperOrderState.PaperOrdersDisabled:
                return (SetupPrerequisiteStatus.NotConfigured,
                    $"The paper gateway is selected, but the host refuses every paper order.{refusal}",
                    Remediate($"To accept simulated orders, set {SetupBrokerageEvidence.PaperOrdersKey} to true in the host configuration and restart. This does not enable live trading. {unchanged}",
                        null, null, [SetupBrokerageEvidence.PaperOrdersKey], requiresRestart: true, PaperTradingDocumentation));

            case SetupPaperOrderState.LiveSwitchOn:
                // Switching live execution off alone would leave a named broker mismatched with the paper gateway.
                var isPaperGateway = evidence.Brokerage.Gateway.Equals("paper", StringComparison.OrdinalIgnoreCase);
                return (SetupPrerequisiteStatus.Invalid,
                    $"Orders are simulated here, but live execution is switched on, so the host refuses every order.{refusal}",
                    Remediate(isPaperGateway
                            ? $"For paper trading, set {SetupBrokerageEvidence.LiveExecutionKey} to false in the host configuration and restart. {unchanged}"
                            : $"For paper trading, set {SetupBrokerageEvidence.GatewayKey} to paper, {SetupBrokerageEvidence.LiveExecutionKey} to false and {SetupBrokerageEvidence.PaperOrdersKey} to true in the host configuration, then restart. {unchanged}",
                        null, null,
                        isPaperGateway
                            ? [SetupBrokerageEvidence.LiveExecutionKey]
                            : [SetupBrokerageEvidence.GatewayKey, SetupBrokerageEvidence.LiveExecutionKey, SetupBrokerageEvidence.PaperOrdersKey],
                        requiresRestart: true, PaperTradingDocumentation));

            case SetupPaperOrderState.GatewayMismatch:
                return (SetupPrerequisiteStatus.Invalid,
                    $"Gateway '{evidence.Brokerage.Gateway}' is configured with live execution off. The host then runs the paper gateway and refuses every order because the two differ.{refusal}",
                    Remediate($"For paper trading, set {SetupBrokerageEvidence.GatewayKey} to paper and {SetupBrokerageEvidence.PaperOrdersKey} to true in the host configuration, then restart. {unchanged}",
                        null, null, [SetupBrokerageEvidence.GatewayKey, SetupBrokerageEvidence.PaperOrdersKey], requiresRestart: true, PaperTradingDocumentation));

            case SetupPaperOrderState.RoutedToBroker:
                return (SetupPrerequisiteStatus.NotConfigured,
                    $"This host routes orders to '{evidence.Brokerage.Gateway}', so Meridian does not simulate them. An accepted order goes to the broker account behind that connection.",
                    Remediate($"For paper trading, use a host whose gateway is paper. {unchanged}",
                        null, null, [SetupBrokerageEvidence.GatewayKey, SetupBrokerageEvidence.LiveExecutionKey], requiresRestart: true, PaperTradingDocumentation));

            default:
                return (SetupPrerequisiteStatus.Unverified, $"The host's answer about simulated orders was not recognized.{refusal}", null);
        }
    }

    private static (SetupPrerequisiteStatus, string, SetupRemediationDto?) EvaluateLiveAuthority(SetupAssistantEvidence evidence)
    {
        var remediation = Remediate(
            "Live trading is governed outside setup: the host must enable Execution:Brokerage:LiveExecutionEnabled, and each strategy still needs promotion and approval.",
            "Open strategy promotions", "/strategy/promotions", ["Execution:Brokerage:LiveExecutionEnabled"], requiresRestart: true, LiveExecutionDocumentation);

        if (evidence.Brokerage is null)
        {
            return (SetupPrerequisiteStatus.Restricted, "Live trading authority is governed separately and cannot be established by setup.", remediation);
        }

        return (SetupPrerequisiteStatus.Restricted,
            evidence.Brokerage.LiveExecutionEnabled
                ? "Live routing is enabled in host configuration. Setup does not verify or grant trading authority; every strategy still requires promotion and approval."
                : "Live routing is disabled in host configuration. Enabling it is a governed host change outside setup.",
            remediation);
    }

    private static SetupCapabilityDto EvaluateCapability(
        CapabilityDefinition definition,
        IReadOnlyDictionary<string, SetupPrerequisiteDto> prerequisites,
        SetupAssistantEvidence evidence,
        SetupAssistantProgress progress,
        bool isSelected)
    {
        var required = definition.Required.Select(id => prerequisites[id]).ToArray();
        var optional = definition.Optional.Select(id => prerequisites[id]).ToArray();
        var status = Aggregate(required);
        var blocking = required.Where(item => item.Status != SetupPrerequisiteStatus.Satisfied).ToArray();

        var statusDetail = status switch
        {
            SetupCapabilityStatus.Ready => evidence.IsOffline
                ? "Every required prerequisite is verified on this machine."
                : "Every required prerequisite is verified by the host.",
            SetupCapabilityStatus.RestrictedByAuthorization => "Requires governed authorization that setup cannot grant.",
            _ => "Needs: " + string.Join("; ", blocking.Select(item => $"{item.Label} ({Describe(item.Status)})"))
        };

        var limitations = optional
            .Where(item => item.Status != SetupPrerequisiteStatus.Satisfied)
            .Select(item => $"Optional: {item.Label} is {Describe(item.Status)}. {item.Detail}")
            .ToList();

        var usesSynthetic = definition.Required.Contains("market-data-source")
            && string.Equals(evidence.MarketDataSource, "synthetic", StringComparison.OrdinalIgnoreCase);
        if (usesSynthetic)
        {
            limitations.Add("Results use synthetic demonstration data until a market-data provider is connected.");
        }

        if (definition.Required.Contains("price-history") && evidence.PriceHistory?.HasSimulatedBars == true)
        {
            usesSynthetic = true;
            limitations.Add("Some stored bars are synthetic demonstration prices. Results over them are not evidence about a real market.");
        }

        progress.LastVerifiedAtUtc.TryGetValue(definition.Id, out var lastVerified);
        var wasVerified = lastVerified != default;

        return new SetupCapabilityDto(
            definition.Id,
            definition.Label,
            definition.Outcome,
            status,
            statusDetail,
            definition.Required,
            definition.Optional,
            limitations,
            status is SetupCapabilityStatus.Ready or SetupCapabilityStatus.AvailableUnverified or SetupCapabilityStatus.Degraded
                ? definition.FirstUseLabel
                : null,
            status is SetupCapabilityStatus.Ready or SetupCapabilityStatus.AvailableUnverified or SetupCapabilityStatus.Degraded
                ? definition.FirstUseRoute
                : null,
            usesSynthetic,
            isSelected,
            wasVerified,
            wasVerified ? lastVerified : null,
            HasRegressed: wasVerified && status != SetupCapabilityStatus.Ready);
    }

    internal static SetupCapabilityStatus Aggregate(IReadOnlyCollection<SetupPrerequisiteDto> required)
    {
        bool Any(SetupPrerequisiteStatus status) => required.Any(item => item.Status == status);

        if (Any(SetupPrerequisiteStatus.Restricted))
            return SetupCapabilityStatus.RestrictedByAuthorization;
        if (Any(SetupPrerequisiteStatus.Invalid))
            return SetupCapabilityStatus.ConfigurationInvalid;
        if (Any(SetupPrerequisiteStatus.Unavailable))
            return SetupCapabilityStatus.DependencyUnavailable;
        if (Any(SetupPrerequisiteStatus.NotConfigured))
        {
            // Only prerequisites the operator actually configured count; a degraded check that
            // is itself a symptom of the missing configuration does not make setup "partial".
            var anyConfigured = required.Any(item => item.Status is SetupPrerequisiteStatus.Satisfied
                or SetupPrerequisiteStatus.ConfiguredUnverified);
            return anyConfigured ? SetupCapabilityStatus.ConfigurationIncomplete : SetupCapabilityStatus.NotConfigured;
        }

        if (Any(SetupPrerequisiteStatus.Pending) || Any(SetupPrerequisiteStatus.Unverified))
            return SetupCapabilityStatus.Unverified;
        if (Any(SetupPrerequisiteStatus.Degraded))
            return SetupCapabilityStatus.Degraded;
        if (Any(SetupPrerequisiteStatus.ConfiguredUnverified))
            return SetupCapabilityStatus.AvailableUnverified;
        return SetupCapabilityStatus.Ready;
    }

    private static IReadOnlyList<SetupPlanStepDto> BuildPlan(
        IReadOnlyList<SetupPrerequisiteDto> prerequisites,
        IReadOnlyList<SetupCapabilityDto> selectedCapabilities)
    {
        var steps = new List<SetupPlanStepDto>();
        foreach (var prerequisite in prerequisites)
        {
            // Restricted prerequisites are governed elsewhere and never become setup steps.
            if (prerequisite.Status is SetupPrerequisiteStatus.Satisfied or SetupPrerequisiteStatus.Restricted)
                continue;

            if (BlockedUntil.TryGetValue(prerequisite.Id, out var dependencies)
                && prerequisites.Any(item => dependencies.Contains(item.Id, StringComparer.OrdinalIgnoreCase)
                    && item.Status == SetupPrerequisiteStatus.NotConfigured))
                continue;

            var unblocks = selectedCapabilities
                .Where(capability => capability.RequiredPrerequisiteIds.Any(id =>
                    id.Equals(prerequisite.Id, StringComparison.OrdinalIgnoreCase)
                    || (BlockedUntil.TryGetValue(id, out var blockers) && blockers.Contains(prerequisite.Id, StringComparer.OrdinalIgnoreCase))))
                .Select(capability => capability.Id)
                .ToArray();
            if (unblocks.Length == 0)
                continue;

            steps.Add(new SetupPlanStepDto(
                0,
                prerequisite.Id,
                prerequisite.Label,
                prerequisite.Status,
                prerequisite.Detail,
                prerequisite.Remediation,
                unblocks,
                prerequisite.IsDeferred));
        }

        // Deferred steps keep their place in the dependency order but move after active work.
        return steps
            .OrderBy(step => step.IsDeferred)
            .Select((step, index) => step with { Order = index + 1 })
            .ToArray();
    }

    private static string Describe(SetupPrerequisiteStatus status) => status switch
    {
        SetupPrerequisiteStatus.Satisfied => "verified",
        SetupPrerequisiteStatus.ConfiguredUnverified => "configured but not verified",
        SetupPrerequisiteStatus.Degraded => "degraded",
        SetupPrerequisiteStatus.NotConfigured => "not configured",
        SetupPrerequisiteStatus.Invalid => "invalid",
        SetupPrerequisiteStatus.Unavailable => "unavailable",
        SetupPrerequisiteStatus.Pending => "still being checked",
        SetupPrerequisiteStatus.Unverified => "unverified",
        SetupPrerequisiteStatus.Restricted => "governed separately",
        _ => status.ToString()
    };

    private static SetupRemediationDto Remediate(
        string summary,
        string? actionLabel,
        string? route,
        IReadOnlyList<string> keys,
        bool requiresRestart,
        string? documentation) =>
        new(summary, actionLabel, route, keys, requiresRestart, documentation);
}
