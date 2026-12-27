using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class LedgerChartEnforcementTests
{
    private static readonly DateTimeOffset At = new(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StandardChartAndChartReferencedLines_AreResolved()
    {
        var entry = Journal(
            (StandardChartOfAccounts.Instance.Resolve(LedgerAccountRole.Cash), null),
            (new LedgerAccount("Fund Capital: LP A", LedgerAccountType.Equity), new LedgerAccountChartReference("node-7", "rev-3", "3100")));

        LedgerChartEnforcement.FindUnresolvedLines(entry).Should().BeEmpty();
        LedgerChartEnforcement.Apply(LedgerChartEnforcementMode.Enforce, entry).Should().BeEmpty();
    }

    [Fact]
    public void NameOnlyAccount_IsReportedByDefaultAndRefusedWhenEnforced()
    {
        var sourceEventId = Guid.NewGuid();
        var entry = Journal(
            (StandardChartOfAccounts.Instance.Resolve(LedgerAccountRole.Cash), null),
            (new LedgerAccount("Made Up Expense", LedgerAccountType.Expense), null));

        LedgerChartEnforcement.Apply(LedgerChartEnforcementMode.Off, entry).Should().BeEmpty();
        LedgerChartEnforcement.Apply(LedgerChartEnforcementMode.Report, entry)
            .Should().ContainSingle().Which.Account.Name.Should().Be("Made Up Expense");
        var enforce = () => LedgerChartEnforcement.Apply(LedgerChartEnforcementMode.Enforce, entry, sourceEventId: sourceEventId);
        enforce.Should().Throw<LedgerValidationException>().WithMessage(
            $"*'{entry.JournalEntryId}'*source event '{sourceEventId:D}'*no chart of accounts vouches for: 'Made Up Expense' (Expense)*");
    }

    [Theory]
    [InlineData(null, LedgerChartEnforcementMode.Report)]
    [InlineData("", LedgerChartEnforcementMode.Report)]
    [InlineData("enforce", LedgerChartEnforcementMode.Enforce)]
    [InlineData(" Off ", LedgerChartEnforcementMode.Off)]
    [InlineData("bogus", LedgerChartEnforcementMode.Report)]
    [InlineData("7", LedgerChartEnforcementMode.Report)]
    public void Parse_FallsBackToReportRatherThanSwitchingTheCheckOff(string? value, LedgerChartEnforcementMode expected)
        => LedgerChartEnforcement.Parse(value).Should().Be(expected);

    [Fact]
    public void StoreOptions_DefaultToReport()
        => new LedgerJournalStoreOptions().ChartEnforcement.Should().Be(LedgerChartEnforcementMode.Report);

    private static JournalEntry Journal(params (LedgerAccount Account, LedgerAccountChartReference? Chart)[] accounts)
    {
        var id = Guid.NewGuid();
        var lines = accounts.Select((item, index) => new LedgerEntry(
                Guid.NewGuid(), id, At, item.Account,
                index == 0 ? 10m : 0m, index == 0 ? 0m : 10m, "chart check")
        { ChartAccount = item.Chart })
            .ToArray();
        return new JournalEntry(id, At, "chart check", lines);
    }
}
