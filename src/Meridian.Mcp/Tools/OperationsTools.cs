using System.Globalization;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only operations investigation: what needs attention, which reconciliation breaks are open
/// and why, whether an account can close, what the Security Master holds, and what the retained
/// audit trail recorded. Every tool is a GET through the operator's own workstation session, so
/// the API's permissions and tenant scope decide what is visible. No tool assigns, resolves,
/// approves, posts, submits or changes configuration.
/// </summary>
[McpServerToolType]
public sealed class OperationsTools(LedgerApiClient api)
{
    /// <summary>Names of <c>ReconciliationBreakQueueStatus</c>; the server ignores an unknown status, so it is refused here.</summary>
    internal static readonly string[] BreakStatuses = ["Open", "InReview", "Resolved", "Dismissed", "SignedOff"];

    /// <summary>Names of <c>AuditTrailObjectKindDto</c>; an unknown kind would silently match nothing.</summary>
    internal static readonly string[] AuditObjectKinds =
        ["Audit", "Order", "ExecutionControl", "OperatorAction", "Promotion", "Run", "Reconciliation", "Report", "Evidence"];

    [McpServerTool(Name = "get_operator_inbox")]
    [Description("Start-of-session triage: the workstation's shared operator inbox, the same list Today shows. Returns each work item with its kind, tone, label, detail, created time, fund account and workstation route, plus critical/warning/review counts and the as-of time. Optionally narrowed to one fund account. Items are what the server could evaluate at as-of; an empty inbox is not proof that no issue exists in sources the server could not read.")]
    public Task<string> GetOperatorInboxAsync(
        [Description("Optional fund account identifier (GUID) to narrow the inbox to one account")] string? fundAccountId = null,
        CancellationToken ct = default)
    {
        var query = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(fundAccountId))
            query["fundAccountId"] = RequireGuid(fundAccountId, nameof(fundAccountId)).ToString("D");
        return ReadAsync("Operator inbox", "api/workstation/operator/inbox", null, query, ct);
    }

    [McpServerTool(Name = "get_setup_readiness")]
    [Description("Explain what this Meridian installation can do and what to configure next: the Setup Assistant plan the host evaluates for the signed-in operator, the same panel Settings shows. Returns each capability with a status (Ready, AvailableUnverified, Degraded, NotConfigured, ConfigurationIncomplete, ConfigurationInvalid, DependencyUnavailable, Unverified, RestrictedByAuthorization) and the prerequisites behind it, ordered setup steps naming the setting, its owner and the guide, and the installation environment. Database connections and schemas are separate prerequisites; a verified provider connection does not establish feed entitlement or trading authority, and live trading always stays governed separately. Unverified is never ready. Reading it changes nothing: no configuration, progress, database or authority.")]
    public Task<string> GetSetupReadinessAsync(CancellationToken ct = default) =>
        ReadAsync("Setup readiness", "api/workstation/setup-assistant", null, null, ct);

    [McpServerTool(Name = "get_page_readiness")]
    [Description("Explain why one workstation page is empty, refusing or limited: the setup capabilities that page needs, the same answer the browser and desktop workstations show above it. Returns each capability's status, statusDetail, needsAttention (blocked or degraded) and only the setup steps it still lacks, naming the setting, its owner and what the host does without it. An empty capabilities list means the page has no declared requirement and was not assessed; it is never evidence that the page is ready. needsAttention false can still be Unverified, which is not ready. It does not cover permissions, provider entitlement or trading authority. Use get_setup_readiness for the whole installation. Reading it changes nothing.")]
    public Task<string> GetPageReadinessAsync(
        [Description("Workstation page path, for example /accounting/close, /reporting/run or /trading")] string page,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(page) || !page.TrimStart().StartsWith('/') || page.Length > 512 || page.Any(char.IsControl))
            throw new ArgumentException("A workstation page path starting with / is required, at most 512 characters.", nameof(page));
        return ReadAsync("Page readiness", "api/workstation/setup-assistant/page-readiness", null,
            new Dictionary<string, string?> { ["page"] = page.Trim() }, ct);
    }

    [McpServerTool(Name = "get_feature_capabilities")]
    [Description("List the workstation's declared feature switches, the same list Settings shows: each capability's key, workspace, whether it is on, the rule that decided it (Default, Override or Permanent), whether it can be switched off, the surfaces that actually read the switch (enforcedBy: BrowserWorkstation, WpfWorkstation) and an enforcementGap explaining what switching it off would fail to change, the desktop pages it hides (desktopPageTags), the Setup Assistant capability the feature depends on (setupCapabilityId, setupCapabilityLabel), plus configured overrides that match no declared capability. A switch that is on is not evidence the feature is configured, connected or authorized: use get_setup_readiness for that. A switch no surface reads changes nothing when off; never present it as hiding or disabling a feature. Reading it changes nothing.")]
    public Task<string> GetFeatureCapabilitiesAsync(CancellationToken ct = default) =>
        ReadAsync("Feature capabilities", "api/workstation/settings/feature-capabilities", null, null, ct);

    [McpServerTool(Name = "list_reconciliation_breaks")]
    [Description("List reconciliation breaks in the operator's tenant and company, filtered by status (Open, InReview, Resolved, Dismissed, SignedOff), fund account, ledger book, team, assignee or counterparty. Each break carries its server-reported variance and measures, severity, tolerance, SLA state, age, assignee, lifecycle and explanation. Variances belong to their own account and basis; do not add them across accounts or currencies. A break absent from this list is not evidence that the sources agree.")]
    public Task<string> ListReconciliationBreaksAsync(
        [Description("Optional status: Open, InReview, Resolved, Dismissed or SignedOff")] string? status = null,
        [Description("Optional fund account identifier")] string? fundAccountId = null,
        [Description("Optional ledger book identifier (GUID)")] string? ledgerBookId = null,
        [Description("Optional team")] string? team = null,
        [Description("Optional assignee")] string? assignee = null,
        [Description("Optional counterparty")] string? counterparty = null,
        CancellationToken ct = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["status"] = string.IsNullOrWhiteSpace(status) ? null : RequireOneOf(status, BreakStatuses, nameof(status)),
            ["fundAccountId"] = OptionalBoundedFilter(fundAccountId, nameof(fundAccountId)),
            ["ledgerBookId"] = string.IsNullOrWhiteSpace(ledgerBookId) ? null : RequireGuid(ledgerBookId, nameof(ledgerBookId)).ToString("D"),
            ["team"] = OptionalBoundedFilter(team, nameof(team)),
            ["assignee"] = OptionalBoundedFilter(assignee, nameof(assignee)),
            ["counterparty"] = OptionalBoundedFilter(counterparty, nameof(counterparty)),
        };
        return ReadAsync("Reconciliation breaks", "api/workstation/reconciliation/break-queue", null, query, ct);
    }

    [McpServerTool(Name = "get_reconciliation_break")]
    [Description("Read one reconciliation break with its lineage, measures, explanation, disposition, sign-off history, state transitions, comments and evidence links. Use the break identifier returned by list_reconciliation_breaks or the operator inbox.")]
    public Task<string> GetReconciliationBreakAsync(
        [Description("Break identifier")] string breakId,
        CancellationToken ct = default) =>
        ReadAsync("Reconciliation break", "api/workstation/reconciliation/break-queue/{breakId}",
            new Dictionary<string, string> { ["breakId"] = RequireBreakId(breakId) }, null, ct);

    [McpServerTool(Name = "get_reconciliation_break_history")]
    [Description("Read the retained audit history of one reconciliation break: who assigned, reviewed, resolved, signed off or reopened it, when, and with what rationale.")]
    public Task<string> GetReconciliationBreakHistoryAsync(
        [Description("Break identifier")] string breakId,
        CancellationToken ct = default) =>
        ReadAsync("Reconciliation break history", "api/workstation/reconciliation/break-queue/{breakId}/audit",
            new Dictionary<string, string> { ["breakId"] = RequireBreakId(breakId) }, null, ct);

    [McpServerTool(Name = "get_close_readiness")]
    [Description("Explain whether a fund account can close: the server's evaluation with status, IsReadyToClose, the latest provider sync, ledger as-of date and reconciliation run, each component's reason and evidence link, the blockers and the next actions. The score is a weighted summary; explain readiness from the blockers, not the score. Requires maintenance or lending management permission. Readiness reflects retained evidence at evaluation time; reading it does not close anything.")]
    public Task<string> GetCloseReadinessAsync(
        [Description("Fund account identifier (GUID)")] string accountId,
        CancellationToken ct = default) =>
        ReadAsync("Close readiness", "api/fund-accounts/{accountId}/close-readiness",
            new Dictionary<string, string> { ["accountId"] = RequireGuid(accountId, nameof(accountId)).ToString("D") }, null, ct);

    [McpServerTool(Name = "search_security_master")]
    [Description("Search the Security Master by ticker, name or identifier. Returns matching securities with display name, status, classification (asset class, primary and matched identifier) and economic definition (currency, version, effective window). Active securities only unless activeOnly is false. The result is a bare list capped at the requested maximum: a result with exactly that many items may be cut short, so raise the maximum or narrow the filter before treating it as complete.")]
    public Task<string> SearchSecurityMasterAsync(
        [Description("Search text: ticker, name or identifier")] string query,
        [Description("Maximum results, 1 to 100 (default 25)")] int take = 25,
        [Description("Return only active securities (default true)")] bool activeOnly = true,
        CancellationToken ct = default)
    {
        if (take is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(take), "take must be between 1 and 100.");
        return ReadAsync("Security Master search", "api/workstation/security-master/securities", null, new Dictionary<string, string?>
        {
            ["query"] = OptionalBoundedFilter(query, nameof(query)) ?? throw new ArgumentException("A search query is required.", nameof(query)),
            ["take"] = take.ToString(CultureInfo.InvariantCulture),
            ["activeOnly"] = activeOnly ? "true" : "false",
        }, ct);
    }

    [McpServerTool(Name = "get_security_master_record")]
    [Description("Read one Security Master record by its security identifier: display name, status, classification and the economic definition in force (currency, version and effective window).")]
    public Task<string> GetSecurityMasterRecordAsync(
        [Description("Security identifier (GUID)")] string securityId,
        CancellationToken ct = default) =>
        ReadAsync("Security Master record", "api/workstation/security-master/securities/{securityId}",
            new Dictionary<string, string> { ["securityId"] = RequireGuid(securityId, nameof(securityId)).ToString("D") }, null, ct);

    [McpServerTool(Name = "get_security_master_history")]
    [Description("Read the retained change history of one Security Master record, each event with its type, stream version, timestamp, actor, correlation and payload. Use it to see whether a term changed after a result was calculated. The result is a bare list capped at the requested maximum: a result with exactly that many items may be cut short, so raise the maximum or narrow the filter before treating it as complete.")]
    public Task<string> GetSecurityMasterHistoryAsync(
        [Description("Security identifier (GUID)")] string securityId,
        [Description("Maximum events, 1 to 500 (default 50)")] int take = 50,
        CancellationToken ct = default)
    {
        if (take is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(take), "take must be between 1 and 500.");
        return ReadAsync("Security Master history", "api/workstation/security-master/securities/{securityId}/history",
            new Dictionary<string, string> { ["securityId"] = RequireGuid(securityId, nameof(securityId)).ToString("D") },
            new Dictionary<string, string?> { ["take"] = take.ToString(CultureInfo.InvariantCulture) }, ct);
    }

    [McpServerTool(Name = "search_audit_trail")]
    [Description("Search the retained cross-object audit timeline (execution audit, operations-continuity workflows and, for one order, its session execution reports) by text, order, object kind, object, actor, run or time window. Returns entries newest first with their source, hash-chain status and evidence route, plus which sources were available and a coverage note. Retained evidence only: a missing event is not proof that a step did not happen.")]
    public Task<string> SearchAuditTrailAsync(
        [Description("Optional free text matched against identifiers, actions, messages and metadata")] string? searchText = null,
        [Description("Optional canonical client order identifier; resolves one order's journey")] string? orderId = null,
        [Description("Optional object kind: Audit, Order, ExecutionControl, OperatorAction, Promotion, Run, Reconciliation, Report or Evidence")] string? objectKind = null,
        [Description("Optional object identifier")] string? objectId = null,
        [Description("Optional actor")] string? actor = null,
        [Description("Optional strategy run identifier")] string? runId = null,
        [Description("Optional inclusive start with UTC offset, for example 2026-12-01T00:00:00Z")] DateTimeOffset? fromUtc = null,
        [Description("Optional inclusive end with UTC offset")] DateTimeOffset? toUtc = null,
        [Description("Maximum entries, 1 to 1000 (default 100)")] int limit = 100,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 1000.");
        if (fromUtc > toUtc)
            throw new ArgumentException("fromUtc must not be after toUtc.", nameof(fromUtc));
        return ReadAsync("Audit trail", "api/execution/audit/search", null, new Dictionary<string, string?>
        {
            ["searchText"] = OptionalBoundedFilter(searchText, nameof(searchText)),
            ["orderId"] = OptionalBoundedFilter(orderId, nameof(orderId)),
            ["objectKind"] = string.IsNullOrWhiteSpace(objectKind) ? null : RequireOneOf(objectKind, AuditObjectKinds, nameof(objectKind)),
            ["objectId"] = OptionalBoundedFilter(objectId, nameof(objectId)),
            ["actor"] = OptionalBoundedFilter(actor, nameof(actor)),
            ["runId"] = OptionalBoundedFilter(runId, nameof(runId)),
            ["fromUtc"] = fromUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["toUtc"] = toUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
        }, ct);
    }

    [McpServerTool(Name = "list_investigations")]
    [Description("List the configured operator's own investigations: each question, its notes, revision, created and updated times, the pages gathered to answer it (route, label, when added, and the record each page shows when the host recognises one), and the figures kept with it (label, exact amount, currency, when added and source address). Investigations are personal working state, never financial records or approvals. Use get_investigation_changes before relying on a page: a page reopens the record as it is now. Reading it changes nothing.")]
    public Task<string> ListInvestigationsAsync(CancellationToken ct = default) =>
        ReadAsync("Investigations", "api/workstation/operator/investigations", null, null, ct);

    [McpServerTool(Name = "get_investigation_changes")]
    [Description("For one of the operator's investigations, say whether the record behind each page changed since the page was added. Status per page: Unchanged, Changed (with the version and state then and now), NoLongerAvailable (not found or no longer visible to this operator), NotCheckable (the page shows no recognised record, or no version was captured) or Unavailable (the source could not be read; nothing is known). Only instruments, reconciliation cases and report runs are checked, under the same permissions as their own pages. Unchanged means the same version and state, not that the underlying figures were re-verified. Each kept figure is read again under the same permissions and returned with the same statuses, its amount then and its amount now; amounts in different currencies or scopes are never compared. Reading it changes nothing.")]
    public Task<string> GetInvestigationChangesAsync(
        [Description("Investigation identifier, as list_investigations returns it")] string investigationId,
        CancellationToken ct = default) =>
        ReadAsync("Investigation changes", "api/workstation/operator/investigations/{investigationId}/freshness",
            new Dictionary<string, string> { ["investigationId"] = RequireInvestigationId(investigationId) }, null, ct);

    private static string RequireInvestigationId(string value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > 64 || !trimmed.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            throw new ArgumentException("An investigation identifier such as inv-0123456789ab is required.", nameof(value));
        return trimmed;
    }

    private Task<string> ReadAsync(string subject, string route, IReadOnlyDictionary<string, string>? routeValues,
        IReadOnlyDictionary<string, string?>? query, CancellationToken ct) =>
        WorkstationReads.ReadAsync(api, subject, route, routeValues, query, ct);

    /// <summary>
    /// The host serves the case taxonomy at <c>break-queue/taxonomy</c>, beside
    /// <c>break-queue/{breakId}</c>. That word as an identifier would return the taxonomy
    /// labelled as a break, so it is refused before any request is made.
    /// </summary>
    private static string RequireBreakId(string breakId)
    {
        if (string.Equals(breakId?.Trim(), "taxonomy", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("'taxonomy' is not a break identifier. Use an identifier returned by list_reconciliation_breaks or get_operator_inbox.", nameof(breakId));
        return breakId!;
    }

    private static Guid RequireGuid(string value, string parameter)
    {
        if (!Guid.TryParse(value?.Trim(), out var parsed) || parsed == Guid.Empty)
            throw new ArgumentException("A non-empty GUID identifier is required.", parameter);
        return parsed;
    }

    private static string RequireOneOf(string value, IReadOnlyList<string> allowed, string parameter)
    {
        var match = allowed.FirstOrDefault(candidate => string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ArgumentException($"Unsupported value. Accepted values: {string.Join(", ", allowed)}.", parameter);
    }

    private static string? OptionalBoundedFilter(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Length > 256 || value.Any(char.IsControl))
            throw new ArgumentException("Filter values must be at most 256 characters without control characters.", parameter);
        return value.Trim();
    }
}
