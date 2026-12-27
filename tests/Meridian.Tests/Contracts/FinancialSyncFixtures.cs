using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;

namespace Meridian.Tests.Contracts;

internal static class FinancialSyncFixtures
{
    internal static readonly DateOnly Date = new(2026, 1, 8);
    internal static readonly FinancialSyncScope Scope = new("tenant", "company", "plaid", "connection", "sandbox", "item", "transactions");

    internal static PlaidTransactionDto Row(string id, decimal amount, bool pending = false, string? replaces = null) =>
        new(id, "bank", Date, Date.AddDays(-1), amount, "USD", "Synthetic activity", null, null, null, pending, null)
        { PendingTransactionId = replaces };

    internal static PlaidTransactionsSyncResult Page(string cursor, bool more = false, PlaidTransactionDto[]? added = null,
        PlaidTransactionDto[]? modified = null, string? removed = null) =>
        new(cursor, more, added ?? [], modified ?? [], removed is null ? [] : [removed], "request-" + cursor)
        { Removed = removed is null ? [] : [new(removed, "bank")] };

    internal static PlaidTransactionsSyncResult[] R1 => [Page("c1", added: [Row("t1", 25.10m), Row("t2", -100m), Row("p1", 10m, true)])];
    internal static PlaidTransactionsSyncResult[] R2 =>
        [Page("c2", true, removed: "p1"), Page("c3", true, [Row("t3", 10m, replaces: "p1")]), Page("c4", modified: [Row("t1", 27.10m)])];
    internal static PlaidTransactionsSyncResult[] R3 => [Page("c5", removed: "t3")];
}
