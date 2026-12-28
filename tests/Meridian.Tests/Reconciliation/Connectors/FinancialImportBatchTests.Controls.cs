using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private static FinancialImportControl Cash(decimal closing, int? count = null, string currency = "USD") =>
        new(currency, null, 100m, closing, "control report p.1", Count: count);

    private static Task<FinancialImportBatch> Validate(FinancialImportBatchService service, FinancialImportBatch batch,
        FinancialImportControl[] controls, params FinancialRowDecision[] decisions) =>
        service.ValidateAsync(batch.Subject, batch.BatchId, batch.Version, controls, decisions, "reviewer");

    [Fact]
    public async Task PendingOrUnbalancedImportsBlockTheirOwnAccountAndNeverPublish()
    {
        var service = OpenBatch();
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        (await reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default)).Should().BeNull();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        (await reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default))!.Status.Should().Be("Blocked");
        (await reader.EvaluateAsync(_subject.Scope, "beta", "finance", default)).Should().BeNull();
        (await reader.EvaluateAsync(_subject.Scope with { PeriodId = Guid.NewGuid().ToString("D") }, "alpha", "finance", default))
            .Should().BeNull();
        var first = await Stage(service, batch, Csv(
            "FUND-A,XYZ,2,3,-6.50,BUY,2026-06-03,USD,trade",
            "FUND-A,XYZ,2,4,8,position,2026-06-30,USD,",
            "FUND-A,,0,0,-10.50,fee,2026-06-02,EUR,fee",
            "FUND-A,,0,0,93.50,cash,2026-06-30,USD,"));
        var failed = await Validate(service, first, [Cash(93.49m)]);
        failed.Status.Should().Be(FinancialBatchStatus.NeedsAttention);
        failed.Assessment!.Findings.Should().HaveCount(3);
        failed.Assessment.Totals.Single(t => t.Currency == "USD" && t.Symbol == null).Residual.Should().Be(-0.01m);
        var position = new FinancialImportControl("USD", "xyz", 0, 2, "custody report");
        var badGross = await Validate(service, failed, [Cash(93.50m) with { GrossDecrease = 5 }, Cash(89.50m, 1, "EUR"), position]);
        badGross.Assessment!.Findings.Single().Message.Should().Contain("Gross decrease");
        var good = await Validate(OpenBatch(), badGross, [Cash(93.50m), Cash(89.50m, 1, "EUR"), position]);
        good.Assessment!.Totals.Should().OnlyContain(t => t.Residual == 0 && t.Issue == null);
        good.Status.Should().Be(FinancialBatchStatus.Complete);
        (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Should().BeEmpty();
        (await reader.EvaluateAsync(_subject.Scope, "alpha", "finance", default))!.Status.Should().Be("Blocked");
    }

    [Fact]
    public async Task NoActivityRequiresConfirmedZeroCountAndAClosingObservation()
    {
        var service = OpenBatch();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        var staged = await Stage(service, batch, Csv("FUND-A,,0,0,100,cash,2026-06-30,USD,"));
        var empty = await Validate(service, staged, [Cash(100)]);
        empty.Assessment!.Findings.Should().ContainSingle(f => f.Code == "BalanceControl");
        var verified = await Validate(service, empty, [Cash(100, 0)]);
        verified.Status.Should().Be(FinancialBatchStatus.Complete);
        await Assert.ThrowsAsync<ArgumentException>(() => Validate(service, verified, [Cash(100), Cash(100)]));
        await Assert.ThrowsAsync<ArgumentException>(() => Validate(service, verified, [Cash(100) with { Evidence = " " }]));
    }

    [Fact]
    public async Task ReplacementResetsDecisionsButRetainsTheirAuditRecord()
    {
        var service = OpenBatch();
        var store = new FileFinancialImportStore(_root);
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        var staged = await Stage(service, batch, Csv("FUND-A,,0,0,-1,fee,2026-06-03,USD,D1", "FUND-A,,0,0,-1,fee,2026-06-03,USD,D2"));
        var review = await Validate(service, staged, [Cash(98)]);
        var pending = review.Assessment!.Findings.Single();
        var answer = new FinancialRowDecision(pending.CandidateId!, "KeepBoth", "Two invoices");
        var ready = await Validate(service, review, [Cash(98)], answer);
        ready.Status.Should().Be(FinancialBatchStatus.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Validate(service, review, [Cash(98)], answer));
        var replaced = await Stage(service, ready, Csv("FUND-A,,0,0,-1,fee,2026-06-03,USD,D1"), replace: staged.Segments.Single().Id);
        replaced.Reviews.Should().BeEmpty();
        replaced.Assessment.Should().BeNull();
        var audit = await store.EvidenceAsync(_subject.AccountKey, ready.History.Last().Evidence!, default);
        System.Text.Encoding.UTF8.GetString(audit).Should().Contain("Two invoices");
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    [InlineData("ZAr")]
    public void ControlTotalInAMinorUnitIsRefusedAndNeverReadAsTheMajorCurrency(string currency)
    {
        // 100,000 pence accepted as pounds would become the opening balance of the next period.
        var refused = Assert.Throws<ArgumentException>(() => FinancialImportControls.Normalize([Cash(100_000m, currency: currency)]));
        refused.Message.Should().Contain(currency);
    }

    [Fact]
    public void ControlTotalsPreserveExactCurrencyAndFractionalQuantities()
    {
        var population = new FinancialPopulation([new("segment", 1, "row", "v1", Fee("1", -0.0000000001m))], []);
        var findings = new List<FinancialImportFinding>();
        var total = FinancialImportControls.Compare(population, [], [Cash(100m)], findings).Single();
        total.Residual.Should().Be(0.0000000001m);
        findings.Should().ContainSingle();
        Assert.Throws<InvalidDataException>(() => FinancialImportControls.Compare(population, [],
            [Cash(100m) with { Opening = decimal.MaxValue }], findings));
    }
}
