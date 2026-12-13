using System.Globalization;

namespace Meridian.Mcp.Tools;

/// <summary>Ledger reads use server authorization and never open journal files or post entries.</summary>
[McpServerToolType]
public sealed class LedgerTools(LedgerApiClient api)
{
    [McpServerTool(Name = "get_run_trial_balance")]
    [Description("Read a strategy run's trial balance at an inclusive as-of instant. Calls the configured Meridian workstation API and honors its issued operator session, tenant scope and run visibility. Returns an explicit unavailable/refused error when no authorized retained ledger exists.")]
    public async Task<string> GetRunTrialBalanceAsync(
        [Description("Retained strategy run identifier")] string runId,
        [Description("Inclusive as-of instant with UTC offset, for example 2026-10-31T23:59:59Z")] DateTimeOffset asOf,
        CancellationToken ct = default)
    {
        LedgerApiClient.ValidateSegment(runId, nameof(runId));
        if (runId.Any(char.IsControl))
            throw new ArgumentException("Run identifier is invalid.", nameof(runId));
        return await WorkstationReads.ExplainAsync("Trial balance", () => api.ReadAsync(runId.Trim(), "trial-balance",
            new Dictionary<string, string?> { ["asOf"] = asOf.ToString("O", CultureInfo.InvariantCulture) },
            ct, maxResponseCharacters: 1_048_576), ct,
            notFound: "Trial balance unavailable: the run is not visible or has no retained ledger.",
            tooLarge: "Trial balance exceeds the MCP response size limit; use the workstation export.").ConfigureAwait(false);
    }

    [McpServerTool(Name = "get_run_ledger_integrity")]
    [Description("Re-verify a strategy run's append-only, hash-chained ledger journal from its first record. Reports whether the chain is intact, how many journal entries were verified, the head hash, the functional currency, and the first broken record if any. Calls the configured Meridian workstation API, which applies run visibility; it never opens journal files itself.")]
    public async Task<string> GetRunLedgerIntegrityAsync(
        [Description("Retained strategy run identifier")] string runId,
        CancellationToken ct = default)
    {
        LedgerApiClient.ValidateSegment(runId, nameof(runId));
        if (runId.Any(char.IsControl))
            throw new ArgumentException("Run identifier is invalid.", nameof(runId));
        return await WorkstationReads.ExplainAsync("Ledger integrity", () => api.ReadAsync(runId.Trim(), "integrity", null, ct), ct,
            notFound: "Ledger integrity unavailable: the run is not visible or has no durable ledger journal.").ConfigureAwait(false);
    }

    [McpServerTool(Name = "get_posted_ledger_journal")]
    [Description("Read authoritative posted journal entries in an accessible accounting period, including policy, rule and source-event evidence.")]
    public Task<string> GetPostedJournalAsync(Guid periodId, CancellationToken ct = default) =>
        Explain("Posted journal", () => api.ReadPeriodAsync(periodId, "journal-entries", null, ct), ct);

    [McpServerTool(Name = "get_posted_trial_balance")]
    [Description("Read the authoritative accounting-period trial balance using server-owned book and tenant access.")]
    public Task<string> GetPostedTrialBalanceAsync(Guid periodId, CancellationToken ct = default) =>
        Explain("Posted trial balance", () => api.ReadPeriodAsync(periodId, "trial-balance", null, ct), ct);

    [McpServerTool(Name = "get_posted_running_balance")]
    [Description("Read an account's posted accounting-period running balance. The server applies ledger, period and tenant authorization.")]
    public Task<string> GetPostedRunningBalanceAsync(Guid periodId, string account, CancellationToken ct = default) =>
        Explain("Posted running balance", () => api.ReadPeriodAsync(periodId, "accounts/running-balance", account, ct), ct);

    [McpServerTool(Name = "explain_accounting_policy_resolution")]
    [Description("Explain which accounting policy, and which rule of its rule pack, Meridian's posting services would select for a fund scope, basis and date. Returns every candidate policy with why it was selected, tied, out-ranked or excluded, and reports an ambiguous or missing policy or rule instead of guessing. Read-only: it never creates, activates or posts, and confers no posting authority.")]
    public Task<string> ExplainAccountingPolicyResolutionAsync(
        [Description("Fund profile identifier; only global policies and policies scoped to this fund are shown")] string fundProfileId,
        [Description("Accounting basis: Primary, Gaap, Cash, Tax or Statutory")] string accountingBasis = "Primary",
        [Description("Effective date (yyyy-MM-dd); omitted means the server's current date")] string? effectiveDate = null,
        [Description("Optional policy id to pin")] string? policyId = null,
        [Description("Optional policy version to pin")] string? policyVersion = null,
        [Description("Optional instrument identifier scope")] string? instrumentId = null,
        [Description("Optional rule id to select from the policy's rule pack")] string? ruleId = null,
        [Description("Optional treatment kind, for example Accrual or ConsolidationElimination")] string? treatmentKind = null,
        [Description("Optional source event type, for example execution.trade-fill")] string? sourceEventType = null,
        CancellationToken ct = default) =>
        Explain("Accounting policy resolution", () => api.ReadAccountingPolicyResolutionAsync(new Dictionary<string, string?>
        {
            ["fundProfileId"] = fundProfileId,
            ["accountingBasis"] = accountingBasis,
            ["effectiveDate"] = effectiveDate,
            ["policyId"] = policyId,
            ["policyVersion"] = policyVersion,
            ["instrumentId"] = instrumentId,
            ["ruleId"] = ruleId,
            ["treatmentKind"] = treatmentKind,
            ["sourceEventType"] = sourceEventType
        }, ct), ct);

    [McpServerTool(Name = "compare_accounting_policy_versions")]
    [Description("Compare two retained accounting-policy versions for a fund before relying on the candidate: policy applicability changes (basis, scope, effective window), added, removed and modified rule-pack rules, loosened or tightened approval, evidence and automatic-posting controls, and which rule each source event type would route to under each version. Reports ambiguous or newly unresolved routing as critical findings. Read-only: it never activates a policy, never re-evaluates posted journals and confers no posting authority.")]
    public Task<string> CompareAccountingPolicyVersionsAsync(
        [Description("Fund profile identifier; only global policies and policies scoped to this fund can be compared")] string fundProfileId,
        [Description("Baseline policy id")] string baselinePolicyId,
        [Description("Baseline policy version")] string baselineVersion,
        [Description("Candidate policy version")] string candidateVersion,
        [Description("Candidate policy id; omitted means the baseline policy id")] string? candidatePolicyId = null,
        [Description("Accounting basis of the baseline: Primary, Gaap, Cash, Tax or Statutory")] string accountingBasis = "Primary",
        [Description("Accounting basis of the candidate; omitted means the baseline basis")] string? candidateAccountingBasis = null,
        [Description("Optional comma-separated source event types to route in addition to those the rule packs name")] string? sourceEventTypes = null,
        CancellationToken ct = default) =>
        Explain("Accounting policy comparison", () => api.ReadAccountingPolicyComparisonAsync(new Dictionary<string, string?>
        {
            ["fundProfileId"] = fundProfileId,
            ["accountingBasis"] = accountingBasis,
            ["baselinePolicyId"] = baselinePolicyId,
            ["baselineVersion"] = baselineVersion,
            ["candidatePolicyId"] = candidatePolicyId,
            ["candidateVersion"] = candidateVersion,
            ["candidateAccountingBasis"] = candidateAccountingBasis,
            ["sourceEventTypes"] = sourceEventTypes
        }, ct), ct);

    [McpServerTool(Name = "get_ledger_completeness")]
    [Description("Compare independent fill, asset and loan source populations against posted journals in an exact book/period/aggregate/account scope. Unavailable source populations remain incomplete.")]
    public Task<string> GetCompletenessAsync(Guid ledgerBookId, Guid periodId, Guid aggregateId, string financialAccountId,
        string sourceKinds = "Fill,AssetEvent,LoanEvent", string? sessionId = null, CancellationToken ct = default) =>
        Explain("Ledger completeness", () => api.ReadCompletenessAsync(ledgerBookId, periodId, aggregateId, financialAccountId, sourceKinds, sessionId, ct), ct);

    [McpServerTool(Name = "get_ledger_journal")]
    [Description("Read complete journal entries and audit metadata for a retained strategy run. Results are paged; offset starts at 0 and limit is 1..10000.")]
    public Task<string> GetJournalAsync(string runId, string? from = null, string? to = null, int offset = 0, int limit = 500, CancellationToken ct = default)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "offset must be 0 or greater.");
        if (limit is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 10000.");
        return Explain("Run journal", () => api.ReadAsync(runId, "entries", new Dictionary<string, string?>
        {
            ["from"] = from,
            ["to"] = to,
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture)
        }, ct), ct);
    }

    [McpServerTool(Name = "get_ledger_trial_balance")]
    [Description("Read the current or ISO-8601 as-of trial balance of a retained run, with debit/credit totals and financial-account identity.")]
    public Task<string> GetTrialBalanceAsync(string runId, string? asOf = null, string? financialAccountId = null, CancellationToken ct = default) =>
        Explain("Run trial balance", () => api.ReadAsync(runId, asOf is null ? "accounts" : "trial-balance/as-of", new Dictionary<string, string?>
        { ["asOf"] = asOf, ["financialAccountId"] = financialAccountId }, ct), ct);

    [McpServerTool(Name = "get_ledger_accounts")]
    [Description("Read ledger account summaries, including balances, debit/credit totals, posting counts and first/last dates.")]
    public Task<string> GetAccountsAsync(string runId, string? financialAccountId = null, CancellationToken ct = default) =>
        Explain("Ledger accounts", () => api.ReadAsync(runId, "accounts", new Dictionary<string, string?> { ["financialAccountId"] = financialAccountId }, ct), ct);

    [McpServerTool(Name = "get_ledger_running_balance")]
    [Description("Read one account's running balance with source journal metadata. Qualify ambiguous account names with type, symbol and financial account; empty string selects unscoped.")]
    public Task<string> GetRunningBalanceAsync(string runId, string accountName, string? accountType = null, string? symbol = null, string? financialAccountId = null, string? from = null, string? to = null, CancellationToken ct = default) =>
        Explain("Running balance", () => api.ReadAsync(runId, "running-balance", new Dictionary<string, string?>
        {
            ["accountName"] = accountName,
            ["accountType"] = accountType,
            ["symbol"] = symbol,
            ["financialAccountId"] = financialAccountId,
            ["from"] = from,
            ["to"] = to
        }, ct), ct);

    [McpServerTool(Name = "get_symbol_ledger")]
    [Description("Read complete journals linked to a symbol through metadata or securities account lines, including counterpart cash legs.")]
    public Task<string> GetSymbolLedgerAsync(string runId, string symbol, string? from = null, string? to = null, int offset = 0, int limit = 500, CancellationToken ct = default)
    {
        LedgerApiClient.ValidateSegment(symbol, nameof(symbol));
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "offset must be 0 or greater.");
        if (limit is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 10000.");
        return Explain("Symbol ledger", () => api.ReadAsync(runId, "symbols/" + Uri.EscapeDataString(symbol), new Dictionary<string, string?>
        {
            ["from"] = from,
            ["to"] = to,
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture)
        }, ct), ct);
    }

    /// <summary>
    /// Every ledger read states a refusal, an invisible record, an unconfigured session, an
    /// unreachable or slow workstation and an oversized response in the same terms as the
    /// operations tools, instead of surfacing an unexplained tool error.
    /// </summary>
    private static Task<string> Explain(string subject, Func<Task<string>> read, CancellationToken ct) =>
        WorkstationReads.ExplainAsync(subject, read, ct);
}
