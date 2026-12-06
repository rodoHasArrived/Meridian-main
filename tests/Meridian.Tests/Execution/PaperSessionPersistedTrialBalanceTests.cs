using FluentAssertions;
using Meridian.Execution.Services;
using Meridian.Ledger;

namespace Meridian.Tests.Execution;

public sealed class PaperSessionPersistedTrialBalanceTests
{
    [Fact]
    public void UnreadableAccountType_IsReportedAndNeverTreatedAsAnAsset()
    {
        var journalId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var journal = new PersistedJournalEntryDto(
            journalId, now, "Commission",
            [
                new PersistedLedgerLineDto(Guid.NewGuid(), journalId, now,
                    new PersistedLedgerAccountDto("Commission Expense", "Expnse", null, null), 5m, 0m, "Commission"),
                new PersistedLedgerLineDto(Guid.NewGuid(), journalId, now,
                    new PersistedLedgerAccountDto("Cash", "Asset", null, null), 0m, 5m, "Commission"),
                new PersistedLedgerLineDto(Guid.NewGuid(), journalId, now,
                    new PersistedLedgerAccountDto("Mystery", "42", null, null), 1m, 0m, "Out-of-range numeric type")
            ]);
        var reasons = new List<string>();

        var balances = PaperSessionPersistenceService.BuildPersistedTrialBalance([journal], reasons);

        balances.Should().ContainSingle();
        balances[new LedgerAccount("Cash", LedgerAccountType.Asset)].Should().Be(-5m);
        balances.Keys.Should().NotContain(account => account.Name == "Commission Expense" || account.Name == "Mystery");
        reasons.Should().HaveCount(2)
            .And.Contain(reason => reason.Contains("'Commission Expense'") && reason.Contains("'Expnse'"))
            .And.Contain(reason => reason.Contains("'Mystery'"));
    }
}
