namespace Meridian.Core.Config;

/// <summary>
/// Lists the declared workstation feature capabilities and their default enablement metadata.
/// </summary>
public static class FeatureCapabilityCatalog
{
    /// <summary>
    /// Gates inline provider setup and routing controls in the browser Settings provider
    /// connection center (<c>settings-screen.provider-section.tsx</c> reads this key).
    /// </summary>
    public const string ProviderConnectionCenterInlineManagementKey = "desktop.settings.provider-connection-center-inline-management";

    /// <summary>Gates the Trading hours page in the desktop workstation.</summary>
    public const string TradingHoursKey = "desktop.trading.hours";

    /// <summary>
    /// Gates the desktop Security master and Symbol mapping pages, and the Security Master review
    /// inbox on the browser Accounting screen.
    /// </summary>
    public const string SecurityMasterKey = "desktop.data.security-master";

    /// <summary>Gates the desktop Archive health, Storage optimization and Retention assurance pages.</summary>
    public const string RetentionKey = "desktop.data.retention";

    /// <summary>
    /// Gates the desktop Workflow library page and the workflow entries in the browser command
    /// palette.
    /// </summary>
    public const string WorkflowLibraryKey = "desktop.settings.workflow-library";

    /// <summary>Setup Assistant capability ids a feature switch depends on (see <c>SetupAssistantPlanner</c>).</summary>
    public static class SetupCapabilities
    {
        public const string PaperExecution = "paper-execution";
        public const string MarketDataCollection = "market-data-collection";
        public const string SecurityMaster = "security-master";
        public const string GovernedReporting = "governed-reporting";
    }

    public static IReadOnlyList<FeatureCapabilityDescriptor> Trading { get; } =
    [
        new("desktop.trading.workspace", "Trading workspace", "Trading shell, market feed, order book, position blotter, and run-risk screens.", true, true, "trading",
            SetupCapabilityId: SetupCapabilities.PaperExecution),
        new(TradingHoursKey, "Trading hours", "Market-session briefing and schedule coverage review in the Trading workspace.", true, false, "trading",
            FeatureCapabilitySurfaces.WpfWorkstation, DesktopPageTags: ["TradingHours"])
    ];

    public static IReadOnlyList<FeatureCapabilityDescriptor> Data { get; } =
    [
        new("desktop.data.workspace", "Data workspace", "Provider setup, backfill, storage, quality, and data catalog workstation surfaces.", true, true, "data",
            SetupCapabilityId: SetupCapabilities.MarketDataCollection),
        new(SecurityMasterKey, "Security master", "Reference-data review, security lifecycle readiness, and vendor-symbol mapping workbench.", true, false, "data",
            FeatureCapabilitySurfaces.BrowserWorkstation | FeatureCapabilitySurfaces.WpfWorkstation, DesktopPageTags: ["SecurityMaster", "SymbolMapping"], SetupCapabilityId: SetupCapabilities.SecurityMaster),
        new(RetentionKey, "Retention assurance", "Archive health, storage optimization, and retention-policy assurance surfaces.", true, false, "data",
            FeatureCapabilitySurfaces.WpfWorkstation, DesktopPageTags: ["ArchiveHealth", "StorageOptimization", "RetentionAssurance"], SetupCapabilityId: SetupCapabilities.MarketDataCollection)
    ];

    public static IReadOnlyList<FeatureCapabilityDescriptor> Settings { get; } =
    [
        new("desktop.settings.workspace", "Settings workspace", "Preferences, credentials, diagnostics, service management, notifications, and support surfaces.", true, true, "settings"),
        new("desktop.settings.capabilities", "Capability toggles", "Generated capability-control tab for module-declared desktop feature switches.", true, true, "settings"),
        new(WorkflowLibraryKey, "Workflow library", "Reusable workflow catalog and action launch surface in Settings.", true, false, "settings",
            FeatureCapabilitySurfaces.BrowserWorkstation | FeatureCapabilitySurfaces.WpfWorkstation, DesktopPageTags: ["WorkflowLibrary"]),
        new(ProviderConnectionCenterInlineManagementKey, "Inline provider management", "Provider setup and routing controls inline in the Settings provider connection center. The browser workstation hides them when this is off.", true, false, "settings", FeatureCapabilitySurfaces.BrowserWorkstation)
    ];

    public static IReadOnlyList<FeatureCapabilityDescriptor> Reporting { get; } =
    [
        new("desktop.reporting.workspace", "Reporting workspace", "Governed report-pack review, delivery posture, publication evidence, and line-provenance surfaces.", true, true, "reporting",
            SetupCapabilityId: SetupCapabilities.GovernedReporting),
        new("desktop.reporting.review-workbench", "Reporting review workbench", "Approval, rejection, publication, restatement, and retained evidence review surfaces.", true, false, "reporting",
            SetupCapabilityId: SetupCapabilities.GovernedReporting),
        new("desktop.reporting.delivery-readiness", "Reporting delivery readiness", "Schedule due work, delivery blockers, failure evidence, and readiness warnings.", true, false, "reporting",
            SetupCapabilityId: SetupCapabilities.GovernedReporting)
    ];

    public static IReadOnlyList<FeatureCapabilityDescriptor> All { get; } =
        Trading
            .Concat(Data)
            .Concat(Reporting)
            .Concat(Settings)
            .GroupBy(static capability => capability.CapabilityKey, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .OrderBy(static capability => capability.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Finds the switchable capability that gates a desktop page, by page tag (case-insensitive).
    /// Returns null for pages no switch controls.
    /// </summary>
    public static FeatureCapabilityDescriptor? FindByDesktopPage(string? pageTag)
    {
        if (string.IsNullOrWhiteSpace(pageTag))
        {
            return null;
        }

        var tag = pageTag.Trim();
        return All.FirstOrDefault(descriptor => descriptor.DesktopPageTags is { Count: > 0 } pages
            && pages.Contains(tag, StringComparer.OrdinalIgnoreCase));
    }
}
