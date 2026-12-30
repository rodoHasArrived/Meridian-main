namespace Meridian.Storage.Migrations;

/// <summary>
/// Read-only comparison of one schema's bundled migration scripts with the scripts its migration
/// ledger records as applied. Produced by <see cref="PostgresMigrationRunner.InspectAsync"/>, which
/// never creates the schema or ledger, takes no migration lock, and runs in a read-only transaction.
/// </summary>
/// <param name="DisplayName">Feature name, for example <c>Ledger</c>.</param>
/// <param name="Schema">Schema that owns the feature's tables and migration ledger.</param>
/// <param name="LedgerExists">Whether the migration ledger table exists. False means this database has never been migrated for the feature.</param>
/// <param name="BundledScriptCount">Scripts shipped with this application version.</param>
/// <param name="AppliedScriptCount">Scripts the ledger records as applied.</param>
/// <param name="PendingScripts">Bundled scripts not yet applied. The host applies them at its next start.</param>
/// <param name="ChangedScripts">Applied scripts whose bundled content no longer matches the recorded checksum.</param>
/// <param name="ChangedScriptsBlockStartup">True when the drift policy refuses changed scripts, so the host will not start against this schema.</param>
/// <param name="ScriptsUnknownToThisVersion">Applied scripts this application version does not ship: the database was migrated by a different (usually newer) Meridian version.</param>
/// <param name="OrdinalRefusal">The refusal the runner will raise for an out-of-order ordinal, or <see langword="null"/>.</param>
public sealed record PostgresMigrationInspection(
    string DisplayName,
    string Schema,
    bool LedgerExists,
    int BundledScriptCount,
    int AppliedScriptCount,
    IReadOnlyList<string> PendingScripts,
    IReadOnlyList<string> ChangedScripts,
    bool ChangedScriptsBlockStartup,
    IReadOnlyList<string> ScriptsUnknownToThisVersion,
    string? OrdinalRefusal)
{
    public IReadOnlyList<string> MissingChecksums { get; init; } = [];
    public IReadOnlyList<string> EquivalentLineEndings { get; init; } = [];

    /// <summary>True when the ledger records every bundled script, with matching content, and nothing else.</summary>
    public bool IsCurrent =>
        LedgerExists
        && MissingChecksums.Count == 0
        && PendingScripts.Count == 0
        && ChangedScripts.Count == 0
        && ScriptsUnknownToThisVersion.Count == 0
        && OrdinalRefusal is null;
}
