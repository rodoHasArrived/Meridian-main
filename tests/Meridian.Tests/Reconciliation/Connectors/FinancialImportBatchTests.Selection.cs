using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private static StatementCanonicalRecord Fee(string? id, decimal amount) =>
        new(StatementRecordKind.Fee, "FUND-A", "", 0, 0, amount, "fee", June(10), Currency: "USD", ExternalTransactionId: id);

    private static StagedFinancialSegment Delivery(params StatementCanonicalRecord[] records) =>
        new(new("segment", "rows.csv", "csv", null, "mapping", "columns", June(1), June(30), "source", "parse",
                records.Length, records.Length, 0, null, DateTimeOffset.UtcNow),
            new(new("csv", null, [], [], records, [], new("source", [], ",")), Enumerable.Range(2, records.Length).ToArray()));

    [Fact]
    public void ProviderRepeatsPreserveAllSourceRowsAndNormalizeDecimalPrecision()
    {
        var first = Fee("same", -5.00m);
        var batch = FinancialImportBatch.Create(Guid.NewGuid(), _subject, null, "operator");
        var findings = new List<FinancialImportFinding>();
        var population = FinancialTransactionResolver.Select(batch, [Delivery(first, Fee("same", -5m))], [], findings, default);
        findings.Should().BeEmpty();
        population.Rows.Should().ContainSingle().Which.Record.Should().Be(first);
        population.Exclusions.Should().ContainSingle().Which.Reason.Should().Be("Repeat");
        population.Exclusions[0].Number.Should().Be(3);
        var id = FinancialEventIdentity.ProviderKey("alpha", "finance", _subject.Scope.FundAccountId!.Value, "Synthetic broker", first);
        population.Rows[0].EconomicId.Should().Be(id);
        FinancialEventIdentity.ProviderKey("beta", "finance", _subject.Scope.FundAccountId!.Value, "Synthetic broker", first).Should().NotBe(id);
        FinancialEventIdentity.ProviderKey("alpha", "finance", _subject.Scope.FundAccountId!.Value, "other", first).Should().NotBe(id);
    }

    [Theory]
    [InlineData("a", "b", "KeepBoth", 2)]
    [InlineData(null, null, "KeepBoth", 2)]
    [InlineData("ib-flex:1", "ib-flex:2", "Duplicate", 1)]
    [InlineData("a", "b", "Duplicate", 1)]
    public void EconomicMatchesRequireAnExplicitReviewerEvenWhenBothAreLegitimate(string? first, string? second,
        string decision, int count)
    {
        var batch = FinancialImportBatch.Create(Guid.NewGuid(), _subject, null, "operator");
        var records = Delivery(Fee(first, -10), Fee(second, -10));
        var findings = new List<FinancialImportFinding>();
        FinancialTransactionResolver.Select(batch, [records], [], findings, default);
        var match = findings.Should().ContainSingle().Which;
        match.Code.Should().Be("PossibleDuplicate");
        batch = batch with { Assessment = new("", "", 0, 0, 0, 0, findings.ToArray(), [], []) };
        var answer = new FinancialRowDecision(match.CandidateId!, decision, "Checked provider detail");
        Assert.Throws<ArgumentException>(() => FinancialImportBatchService.ApplyDecisions(batch, [answer with { Rationale = "" }], "reviewer"));
        Assert.Throws<InvalidOperationException>(() => FinancialImportBatchService.ApplyDecisions(batch, [answer, answer], "reviewer"));
        var resolved = FinancialImportBatchService.ApplyDecisions(batch, [answer], "reviewer");
        resolved.Reviews.Single().Actor.Should().Be("reviewer");
        findings.Clear();
        var result = FinancialTransactionResolver.Select(resolved, [records], [], findings, default);
        findings.Should().BeEmpty();
        result.Rows.Select(r => r.EconomicId).Distinct().Should().HaveCount(count);
        result.Exclusions.Length.Should().Be(2 - count);
    }

    [Fact]
    public void ASecondReversalOrAConflictingOriginalAmendmentCannotBreakAnotherPeriodsAcceptedReversal()
    {
        var batch = FinancialImportBatch.Create(Guid.NewGuid(), _subject, null, "operator");
        var original = Fee("F-100", -3);
        var reversal = Fee("F-101", 3) with { ActivitySubtype = "reversal", RelatedTransactionId = "F-100" };
        FinancialPriorActivity Previous(StatementCanonicalRecord record) => new(
            FinancialEventIdentity.ProviderKey("alpha", "finance", _subject.Scope.FundAccountId!.Value, "Synthetic broker", record)!,
            FinancialEventIdentity.Revision(record), record, false, false);
        var findings = new List<FinancialImportFinding>();
        FinancialTransactionResolver.Select(batch, [Delivery(reversal with { ExternalTransactionId = "F-102" })],
            [Previous(original), Previous(reversal)], findings, default);
        findings.Should().ContainSingle(f => f.Code == "Reversal");
        findings.Clear();
        FinancialTransactionResolver.Select(batch, [Delivery(original with { CashAmount = -5 })],
            [Previous(original) with { SamePeriod = true }, Previous(reversal)], findings, default);
        findings.Select(f => f.Code).Should().BeEquivalentTo(["Correction", "Reversal"]);
    }

    [Fact]
    public void ConflictCorrectionMissingOriginalAndReversalAreDistinctFindings()
    {
        var batch = FinancialImportBatch.Create(Guid.NewGuid(), _subject, null, "operator");
        var findings = new List<FinancialImportFinding>();
        var original = Fee("F-100", -3);
        var id = FinancialEventIdentity.ProviderKey("alpha", "finance", _subject.Scope.FundAccountId!.Value, "Synthetic broker", original)!;
        var prior = new FinancialPriorActivity(id, FinancialEventIdentity.Revision(original), original, true, true);
        var changed = Fee("F-100", -4);
        FinancialTransactionResolver.Select(batch, [Delivery(changed, original)], [prior], findings, default);
        findings.Select(f => f.Code).Should().BeEquivalentTo(["Conflict", "Correction"]);
        findings.Clear();
        var reversal = Fee("F-101", 3) with { ActivitySubtype = "reversal", RelatedTransactionId = "F-100" };
        var result = FinancialTransactionResolver.Select(batch, [Delivery(reversal, original)], [prior], findings, default);
        findings.Should().BeEmpty();
        result.Rows.Single(r => r.Record == reversal).Reverses.Should().Be(id);
        FinancialTransactionResolver.Select(batch, [Delivery(reversal with { CashAmount = 4 })], [prior], findings, default);
        findings.Select(f => f.Code).Should().BeEquivalentTo(["Reversal", "MissingPrior"]);
        findings.Clear();
        FinancialTransactionResolver.Select(batch, [Delivery(original)], [prior with { SamePeriod = false, MustCarry = false }], findings, default);
        findings.Should().ContainSingle(f => f.Code == "OutsidePeriod");
    }
}
