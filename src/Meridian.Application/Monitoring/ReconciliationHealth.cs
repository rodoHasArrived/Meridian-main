using System.Collections.Concurrent;

namespace Meridian.Application.Monitoring;

/// <summary>
/// Latest three-way reconciliation health per account, as exported in <c>mdc_reconciliation_health</c>:
/// 0 healthy, 1 blocked or overdue, 2 broker fills missing from the ledger.
/// </summary>
public static class ReconciliationHealth
{
    private static readonly ConcurrentDictionary<Guid, double> Accounts = new();

    /// <summary>Records an account's health once a comparison has completed or is overdue.</summary>
    public static void Report(Guid accountId, double health) => Accounts[accountId] = health;

    /// <summary>The worst account's health, or null when no account has been compared.</summary>
    public static double? Worst => Accounts.Values.ToArray() is { Length: > 0 } values ? values.Max() : null;

    internal static ServiceObjectiveReading Read(double? worst) => worst is { } value
        ? ServiceObjectiveReading.Of(value)
        : ServiceObjectiveReading.Missing("No three-way reconciliation has run since this service started.");
}
