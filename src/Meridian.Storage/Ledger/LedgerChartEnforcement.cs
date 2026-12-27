using Meridian.Ledger;
using Serilog;

namespace Meridian.Storage.Ledger;

/// <summary>How the durable store treats journal lines whose account is not resolved through a chart.</summary>
public enum LedgerChartEnforcementMode
{
    /// <summary>No check.</summary>
    Off = 0,

    /// <summary>Log each unresolved line and accept the journal. The default, so writers can be migrated first.</summary>
    Report = 1,

    /// <summary>Refuse a journal with any unresolved line.</summary>
    Enforce = 2
}

/// <summary>
/// Chart-of-accounts check at the durable append boundary. A line is resolved when it carries a
/// chart reference (a configured chart node) or its account is registered in the standard
/// posting chart. Anything else is an account no chart vouches for: in Report mode it is logged
/// so the writers that still post name-only accounts can be found, in Enforce mode it is refused.
/// </summary>
public static class LedgerChartEnforcement
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(LedgerChartEnforcement));

    /// <summary>Lines whose account no chart vouches for.</summary>
    public static IReadOnlyList<LedgerEntry> FindUnresolvedLines(JournalEntry entry, IChartOfAccounts? standardChart = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var chart = standardChart ?? StandardChartOfAccounts.Instance;
        return entry.Lines
            .Where(line => line.ChartAccount is null && !chart.TryGetRegistered(line.Account, out _))
            .ToArray();
    }

    /// <summary>Applies <paramref name="mode"/> to one journal. Returns the unresolved lines found.</summary>
    /// <exception cref="LedgerValidationException">In Enforce mode, when any line is unresolved.</exception>
    public static IReadOnlyList<LedgerEntry> Apply(LedgerChartEnforcementMode mode, JournalEntry entry, IChartOfAccounts? standardChart = null, Guid? sourceEventId = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (mode == LedgerChartEnforcementMode.Off)
            return [];

        var unresolved = FindUnresolvedLines(entry, standardChart);
        if (unresolved.Count == 0)
            return unresolved;

        if (mode == LedgerChartEnforcementMode.Enforce)
        {
            var accounts = string.Join(", ", unresolved
                .Select(static line => $"'{line.Account.Name}' ({line.Account.AccountType})")
                .Distinct(StringComparer.Ordinal));
            throw new LedgerValidationException(
                $"Journal entry '{entry.JournalEntryId}' (source event '{sourceEventId?.ToString("D") ?? "none"}') posts to accounts no chart of accounts vouches for: {accounts}. " +
                "Resolve each account through the book's configured chart or the standard posting chart.");
        }

        // Report mode logs the journal and line count only: account names and the activity type
        // are caller-supplied, so they stay out of the log (the journal id locates the entry).
        Log.Warning(
            "Ledger chart check: journal {JournalEntryId} posts {UnresolvedLineCount} line(s) to accounts no chart vouches for",
            entry.JournalEntryId, unresolved.Count);
        return unresolved;
    }

    /// <summary>Parses a configured mode. Unknown values fall back to Report rather than switching the check off.</summary>
    public static LedgerChartEnforcementMode Parse(string? value)
        => Enum.TryParse<LedgerChartEnforcementMode>(value?.Trim(), ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : LedgerChartEnforcementMode.Report;
}
