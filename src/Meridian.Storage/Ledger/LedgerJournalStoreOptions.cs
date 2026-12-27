namespace Meridian.Storage.Ledger;

/// <summary>Configuration for the Postgres-backed ledger journal store.</summary>
public sealed class LedgerJournalStoreOptions
{
    /// <summary>Postgres connection string used for journal and accounting-period persistence.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Database schema that owns the ledger tables.</summary>
    public string SchemaName { get; set; } = "ledger";

    /// <summary>Same-database banking authority required for atomic capital-call funding.</summary>
    public string PrivateCapitalBankingSchema { get; set; } = "banking";

    /// <summary>
    /// Enables explicit row locking when period records are updated.
    /// Serializable transactions still protect writes; this flag controls whether the store also
    /// issues <c>FOR UPDATE</c> before applying the optimistic-version guard.
    /// </summary>
    public bool EnablePeriodLocking { get; set; } = true;

    /// <summary>
    /// Rejects every append that does not carry the typed accounting posting command and every
    /// standalone tax-lot save. Production lot mutations must use the atomic journal/lot boundary.
    /// Supported production composition enables this; isolated compatibility tests may leave it disabled.
    /// </summary>
    public bool RequireGovernedPostingCommand { get; set; }

    /// <summary>
    /// Requires the typed posting command to carry the accounting-period version observed by the
    /// caller. The store compares it while holding the same transaction/row lock as the append.
    /// </summary>
    public bool RequireExpectedVersion { get; set; }

    /// <summary>
    /// How much of the audit chain a posting checks before it commits. Changing it from
    /// <see cref="LedgerPostingAuditCheck.WholeLedger"/> requires something that runs full checks.
    /// </summary>
    public LedgerPostingAuditCheck PostingAuditCheck { get; set; } = LedgerPostingAuditCheck.WholeLedger;

    /// <summary>
    /// Chart-of-accounts check on every append. Report (the default) logs lines no chart vouches
    /// for and accepts the journal; Enforce refuses it. Set from MERIDIAN_LEDGER_CHART_ENFORCEMENT.
    /// </summary>
    public LedgerChartEnforcementMode ChartEnforcement { get; set; } = LedgerChartEnforcementMode.Report;
}

/// <summary>How much of the ledger audit chain a posting checks before it commits.</summary>
public enum LedgerPostingAuditCheck
{
    /// <summary>Every retained event and fact. The cost grows with the ledger.</summary>
    WholeLedger,

    /// <summary>
    /// The newest link, and that the latest full check did not fail. A change made directly in the
    /// database to anything older is found by the next full check, not by the next posting.
    /// </summary>
    NewestLink
}
