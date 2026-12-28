using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Reconciliation;

public sealed class ScopedStatementOperandTests
{
    [Fact]
    public void MixedFillGroupPreservesNativeMembershipWithoutInventingAllocation()
    {
        var date = new DateOnly(2026, 12, 27);
        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var account = Guid.NewGuid();
        InternalLedgerTransaction Leg(string id, decimal amount) =>
            new(id, null, "external", "ABC", "USD", date, date, "trade", 0m, amount, "journal:" + id)
            {
                LedgerOperand = new(book, period, account, Guid.NewGuid(), [Guid.NewGuid()],
                    "USD", amount.ToString(System.Globalization.CultureInfo.InvariantCulture))
            };
        var ledger = new[] { Leg("f1-trade", -400m), Leg("f1-commission", -2m),
            Leg("f2-trade", -330m), Leg("f2-commission", -1.50m) };
        var row = new NormalizedStatementTransaction("source", null, "external", "ABC", "USD", date,
            date, "trade", 0m, -702m, "statement:row");
        var result = new StatementMatchResult(StatementMatchKind.Transaction, StatementMatchTier.Candidate,
            0.8m, ["synthetic"], "statement:row", null, new(Amount: 31.50m), new(Amount: 0m), "Grouped comparison")
        {
            BrokerRecords = [row],
            InternalRecords = ledger
        };
        var evidence = new StatementMatchEvidenceBuilder("USD").Build(result);
        evidence.SourceAllocations.Should().ContainSingle().Which.Amount.Should().Be("-702");
        evidence.LedgerAllocations.Select(l => l.LedgerOperand!.NativeAmount)
            .Should().BeEquivalentTo(new[] { "-400", "-2", "-330", "-1.50" });
        evidence.Residuals.Single(r => r.Measure == "Net amount").Residual.Should().Be("31.50");
        evidence.LedgerAllocations.Should().OnlyContain(l => l.LedgerOperand!.BookId == book
            && l.LedgerOperand.AccountId == account && l.LedgerOperand.PeriodId == period);
        var legacy = evidence with { LedgerAllocations = evidence.LedgerAllocations.Select(a => a with { LedgerOperand = null }).ToArray() };
        var prior = new StatementRunMatchArtifact("run", "run", [], [], 1)
        { MatchGroupAllocations = new Dictionary<string, RetainedStatementMatchEvidence> { ["group"] = legacy } };
        var current = prior with { MatchGroupAllocations = new Dictionary<string, RetainedStatementMatchEvidence> { ["group"] = evidence } };
        StatementRunComparisonEvidence.ForDecisionReplay(current, prior).MatchGroupAllocations!["group"]
            .Should().BeEquivalentTo(legacy);
        StatementRunComparisonEvidence.ForDecisionReplay(current, current).MatchGroupAllocations!["group"]
            .Should().BeEquivalentTo(evidence);
    }
}
