namespace Meridian.Identity.Auth;

/// <summary>
/// Fine-grained permission flags used to control access to individual platform features.
/// Roles are mapped to a combination of these flags by <see cref="RolePermissions"/>.
/// </summary>
[Flags]
public enum UserPermission : long
{
    /// <summary>No access.</summary>
    None = 0,

    // ── Market data ──────────────────────────────────────────────────────────
    /// <summary>View real-time streaming market data.</summary>
    ViewMarketData = 1L << 0,

    /// <summary>View historical bars, quotes, and trades.</summary>
    ViewHistoricalData = 1L << 1,

    // ── Backfill / collection ────────────────────────────────────────────────
    /// <summary>Trigger backfill jobs for historical data gaps.</summary>
    TriggerBackfill = 1L << 2,

    /// <summary>Add, remove, or reconfigure data providers.</summary>
    ManageProviders = 1L << 3,

    // ── Trading / execution ──────────────────────────────────────────────────
    /// <summary>View trade records and order history.</summary>
    ViewTrades = 1L << 4,

    /// <summary>Submit orders through the execution gateway.</summary>
    ExecuteTrades = 1L << 5,

    /// <summary>Modify or cancel outstanding orders.</summary>
    ManageOrders = 1L << 6,

    // ── Analytics ────────────────────────────────────────────────────────────
    /// <summary>View analytics dashboards and reports.</summary>
    ViewAnalytics = 1L << 7,

    /// <summary>Export data to CSV, Parquet, or other formats.</summary>
    ExportData = 1L << 8,

    // ── Configuration ────────────────────────────────────────────────────────
    /// <summary>Read platform configuration settings.</summary>
    ViewConfig = 1L << 9,

    /// <summary>Change platform configuration settings.</summary>
    ModifyConfig = 1L << 10,

    /// <summary>Add or rotate provider credentials.</summary>
    ManageCredentials = 1L << 11,

    // ── System administration ────────────────────────────────────────────────
    /// <summary>View diagnostic bundles and connection health.</summary>
    ViewDiagnostics = 1L << 12,

    /// <summary>Manage storage tiers, archival, and maintenance jobs.</summary>
    ManageStorage = 1L << 13,

    /// <summary>Run admin maintenance routines (WAL repair, reindex, etc.).</summary>
    AdminMaintenance = 1L << 14,

    /// <summary>Create, modify, or delete user accounts.</summary>
    ManageUsers = 1L << 15,

    // ── Strategy / backtesting ───────────────────────────────────────────────
    /// <summary>View strategy definitions and backtest results.</summary>
    ViewStrategies = 1L << 16,

    /// <summary>Create, promote, or delete strategies and run backtests.</summary>
    ManageStrategies = 1L << 17,

    // ── Security master ──────────────────────────────────────────────────────
    /// <summary>Read security master reference data.</summary>
    ViewSecurityMaster = 1L << 18,

    /// <summary>Create or update security master entries.</summary>
    ModifySecurityMaster = 1L << 19,

    // ── Direct lending ───────────────────────────────────────────────────────
    /// <summary>View direct-lending contracts and positions.</summary>
    ViewDirectLending = 1L << 20,

    /// <summary>Create and service direct-lending contracts.</summary>
    ManageDirectLending = 1L << 21,

    // ── Fund structure / governance ────────────────────────────────────────────
    /// <summary>Create or modify fund-structure ownership and governance records.</summary>
    ManageFundStructure = 1L << 22,

    // ── Reporting ─────────────────────────────────────────────────────────────
    /// <summary>View governed reporting runs, schedules, delivery posture, and evidence.</summary>
    ViewReporting = 1L << 23,

    /// <summary>Create and manage reporting templates, schedules, runs, and work packages.</summary>
    ManageReporting = 1L << 24,

    /// <summary>Approve, reject, publish, restate, and archive governed report packs.</summary>
    ApproveReporting = 1L << 25,

    /// <summary>Deliver report packs and record delivery failures or retry evidence.</summary>
    DeliverReporting = 1L << 26,

    // ── Ledger reporting / fund accounting ───────────────────────────────────
    // Split out of ManageDirectLending, which had become the de facto fund-accounting
    // grant: closing a month required "manage direct lending" even for a fund with no
    // private-credit book. These name the authority the accounting lane actually needs,
    // so a deployment can grant fund accounting without direct lending.
    /// <summary>Read the governed ledger: trial balance, P&amp;L, periods, and posted journal entries.</summary>
    ViewLedgerReports = 1L << 27,

    /// <summary>Operate the governed ledger: post, close, configure accounting, and run journal automation.</summary>
    ManageLedgerReports = 1L << 28,

    // ── Compliance ───────────────────────────────────────────────────────────
    /// <summary>File and decide compliance approvals, run access reviews, and extract the audit chain.</summary>
    ManageCompliance = 1L << 29,

    // ── Corporate actions ────────────────────────────────────────────────────
    /// <summary>View corporate-action source facts, scoped cases, treatment, and proof.</summary>
    ViewCorporateActions = 1L << 30,

    /// <summary>Run or manage corporate-action provider ingest without accounting authority.</summary>
    IngestCorporateActions = 1L << 31,

    /// <summary>Resolve source conflicts and confirm normalized corporate-action terms.</summary>
    ResolveCorporateActionTerms = 1L << 32,

    /// <summary>Prepare, submit, amend, withdraw, or confirm a holder election.</summary>
    RecordCorporateActionElection = 1L << 33,

    /// <summary>Select policy-supported treatments and generate accounting projections.</summary>
    PrepareCorporateActionAccounting = 1L << 34,

    /// <summary>Approve an exact corporate-action evidence and projection version.</summary>
    ApproveCorporateActionAccounting = 1L << 35,

    /// <summary>Commit approved corporate-action journals and lot mutations.</summary>
    PostCorporateActionAccounting = 1L << 36,

    /// <summary>Finalize corporate-action tax classification and tax-basis treatment.</summary>
    ReviewCorporateActionTax = 1L << 37,

    /// <summary>Apply an authorized, reasoned exception to corporate-action policy.</summary>
    OverrideCorporateActionPolicy = 1L << 38,

    /// <summary>Reopen a closed corporate-action case or initiate correction/restatement.</summary>
    ReopenCorporateActionCase = 1L << 39,

    /// <summary>Administer a reasoned, scoped single-principal declaration; confers no domain approval authority.</summary>
    ManageSinglePrincipalDeclarations = 1L << 40,

    /// <summary>Record non-posting preparer assertions with the existing target-modification permission.</summary>
    RecordPreparerAttestations = 1L << 41,

    /// <summary>Read scoped preparer-assertion receipts, declaration history and audit evidence.</summary>
    ViewPreparerAttestations = 1L << 42,

    /// <summary>Read source-reported private-capital commitments and valuation observations.</summary>
    ViewPrivateCapitalRecords = 1L << 43,

    /// <summary>Register private-capital commitments and accept evidence-backed observation imports.</summary>
    ManagePrivateCapitalRecords = 1L << 44,

    /// <summary>Read account-scoped retained broker option assessments.</summary>
    ViewOptionAssessments = 1L << 45,

    /// <summary>Import and correct evidence-backed broker option assessments.</summary>
    ManageOptionAssessments = 1L << 46,

    /// <summary>Submit C# to an isolated research worker. No built-in role grants this.</summary>
    ExecuteResearchCode = 1L << 47,
}
