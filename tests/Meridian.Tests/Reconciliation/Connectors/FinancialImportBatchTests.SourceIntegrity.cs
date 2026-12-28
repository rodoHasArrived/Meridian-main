using System.Text;
using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    private static StatementSourceDocument AccountingCsv(params string[] lines) =>
        new("activity.csv", Encoding.UTF8.GetBytes(Header + ",description,securityId\n" + string.Join('\n', lines)),
            StatementBuiltInProfiles.ClassifiedCsvV1ProfileId);

    [Fact]
    public void StandalonePreviewAndBatchSelectionAgreeOnPostingEvidenceAndMovement()
    {
        var fee = Fee("fee", -5m) with { ProviderActivityCode = "commission", Description = "fee" };
        var tax = fee with { ProviderActivityCode = "withholding-tax", Description = "tax" };
        var prior = new StatementLineageDelivery("initial", DateTimeOffset.UtcNow, "csv", [fee]);
        var preview = StatementTransactionLineage.Classify("account", "FUND-A", [prior], [tax]);
        preview.Rows.Single().Status.Should().Be(StatementTransactionLineageStatus.Revision);
        preview.Rows.Single().Changes.Select(c => c.Field).Should().BeEquivalentTo("providerActivityCode", "description");
        StatementTransactionLineage.Classify("account", "FUND-A", [], [fee, tax]).Rows
            .Should().OnlyContain(row => row.Status == StatementTransactionLineageStatus.InFileConflict);

        var declaration = fee with { Kind = StatementRecordKind.Dividend, ProviderActivityCode = "dividend-declaration", CashAmount = 15m };
        var receipt = declaration with { ExternalTransactionId = "paid", ProviderActivityCode = "dividend-receipt", CashAmount = 12m };
        StatementTransactionLineage.Classify("account", "FUND-A", [], [declaration, receipt])
            .CurrencyEffects.Single().NewCash.Should().Be(12m);

        var measured = fee with { JournalPreview = new("commission", "rule", new("cash", -5m, "USD", "cash", "fee", 1), [], 0m, null, []) };
        var scaled = measured with { JournalPreview = measured.JournalPreview! with { Cash = measured.JournalPreview.Cash with { Amount = -5.00m } } };
        FinancialEventIdentity.Revision(scaled).Should().Be(FinancialEventIdentity.Revision(measured));
        var changed = measured with { JournalPreview = measured.JournalPreview with { RuleId = "other" } };
        FinancialEventIdentity.Revision(changed).Should().NotBe(FinancialEventIdentity.Revision(measured));
    }

    [Fact]
    public async Task SameProviderIdAndAmountChangingExpenseTreatmentRequiresExplicitReview()
    {
        _authority.Ingestion = Commit;
        var service = OpenBatch();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        batch = await Stage(service, batch, AccountingCsv(
            "FUND-A,,0,0,-5.00,commission,2026-06-10,USD,F-1,Charge,",
            "FUND-A,,0,0,-5,withholding-tax,2026-06-10,USD,F-1,Charge,"));
        batch = await Validate(service, batch, [Cash(95, 1)]);
        var conflict = batch.Assessment!.Findings.Should().ContainSingle().Which;
        conflict.Code.Should().Be("Conflict");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(batch));
        var ready = await Validate(service, batch, [Cash(95, 1)],
            new FinancialRowDecision(conflict.CandidateId!, "UseIncoming", "Reviewed amended provider tax statement"));
        await Publish(ready);
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        var selected = (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Single();
        selected.Record.ProviderActivityCode.Should().Be("withholding-tax");
        selected.RevisionId.Should().NotBe(FinancialEventIdentity.Revision(conflict.Prior!));
    }

    [Fact]
    public void EqualEconomicsDoNotHideChangedNarrativesAllocationsOrLaterStandaloneImports()
    {
        var batch = FinancialImportBatch.Create(Guid.NewGuid(), _subject, null, "operator");
        var fee = Fee("fee", -5m) with { Description = "Commission", ProviderActivityCode = "fee" };
        var revision = FinancialEventIdentity.Revision(fee);
        FinancialEventIdentity.Revision(fee with { CashAmount = -5.00m }).Should().Be(revision);
        foreach (var changed in new[] { fee with { Description = "Tax" }, fee with { ReceiptAllocations = "[]" },
                     fee with { ProjectedCashFlowId = Guid.NewGuid() }, fee with { ObligationKey = "obligation" } })
            FinancialEventIdentity.Revision(changed).Should().NotBe(revision);
        var id = FinancialEventIdentity.ProviderKey("alpha", "finance", _subject.Scope.FundAccountId!.Value, "Synthetic broker", fee)!;
        var old = new FinancialPriorActivity(id, revision, fee, true, false, "old");
        var other = fee with { Description = "Tax" };
        var prior = new FinancialPriorActivity(id, FinancialEventIdentity.Revision(other), other, true, true);
        var findings = new List<FinancialImportFinding>();
        var selected = FinancialTransactionResolver.Select(batch, [Delivery(other)], [old, prior], findings, default);
        findings.Should().ContainSingle().Which.Code.Should().Be("Correction");
        findings.Clear();
        FinancialTransactionResolver.Select(batch, [Delivery(other)], [old with
        {
            Revision = FinancialEventIdentity.Revision(other), Record = other
        }, old, prior], findings, default);
        findings.Should().ContainSingle().Which.Code.Should().Be("Correction",
            "a matching first occurrence cannot silently supersede a conflicting second row in the same file");
        var confirmed = prior with { ReconciledImports = ["old"] };
        findings.Clear();
        selected = FinancialTransactionResolver.Select(batch, [Delivery(other)], [old, confirmed], findings, default);
        findings.Should().BeEmpty();
        selected.Rows.Single().ReconciledImports.Should().Equal("old");
        FinancialTransactionResolver.Select(batch, [Delivery(other)], [old, old with { ImportId = "later" }, confirmed], findings, default);
        findings.Should().ContainSingle().Which.Code.Should().Be("Correction");
    }

    [Theory]
    [InlineData(15)]
    [InlineData(12)]
    public async Task DeclarationIsRetainedAtGrossValueAndOnlyTheCashReceiptMovesCash(int net)
    {
        _authority.Ingestion = Commit;
        var service = OpenBatch();
        var security = Guid.NewGuid();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        batch = await Stage(service, batch, AccountingCsv(
            $"FUND-A,ACME,0,0,15,dividend-declaration,2026-06-10,USD,D-1,Entitlement,{security:D}",
            $"FUND-A,ACME,0,0,{net},dividend-receipt,2026-06-15,USD,D-2,Payment,{security:D}"));
        batch = await Validate(service, batch, [Cash(115 + net, 2)]);
        batch.Status.Should().Be(FinancialBatchStatus.NeedsAttention);
        batch = await Validate(service, batch, [Cash(100 + net, 1) with { GrossIncrease = net, GrossDecrease = 0m }]);
        batch.Assessment!.Findings.Should().BeEmpty();
        await Publish(batch);
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        var events = await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope);
        events.Select(e => e.Record.CashAmount).Should().Equal(15m, net);
        events.First().Record.IsDividendDeclaration.Should().BeTrue();
    }

    [Theory]
    [InlineData("95", false)]
    [InlineData("90", true)]
    public async Task EachInterimCashObservationReconcilesToSelectedActivityEvenWhenThePeriodBalances(string observed, bool valid)
    {
        _authority.Ingestion = Commit;
        var service = OpenBatch();
        var batch = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        const string original = "FUND-A,,0,0,-10,fee,2026-06-10,USD,one";
        batch = await Stage(service, batch, Csv(original, $"FUND-A,,0,0,{observed},cash,2026-06-10,USD,"), 1, 10);
        batch = await Stage(service, batch, Csv(original, "FUND-A,,0,0,10,fee,2026-06-15,USD,two",
            "FUND-A,,0,0,100,cash,2026-06-30,USD,"), 10, 30);
        var result = await Validate(service, batch, [Cash(100, 2) with { GrossIncrease = 10, GrossDecrease = 10 }]);
        result.Assessment!.Totals.Single().Residual.Should().Be(0);
        if (!valid)
        {
            result.Assessment.Findings.Should().ContainSingle().Which.Code.Should().Be("SegmentBalance");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(result));
            return;
        }

        result.Assessment.Findings.Should().BeEmpty();
        await Publish(result);
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        (await reader.ReadAcceptedAsync("alpha", "finance", _subject.Scope)).Should().HaveCount(2);
    }

    [Fact]
    public void OffsettingBoundaryErrorsAreReportedEvenWhenTheWholePeriodBalances()
    {
        StagedFinancialSegment Segment(int start, int end, decimal opening, decimal closing)
        {
            var cash = Fee(null, closing) with { Kind = StatementRecordKind.CashBalance, TradeDate = June(end) };
            var item = Delivery(cash);
            return new(item.Segment with { Id = $"s-{start}", Start = June(start), End = June(end) },
                item.Evidence with { OpeningBalances = [cash with { CashAmount = opening, TradeDate = June(start) }] });
        }
        var result = FinancialImportBatchService.ValidateCoverage(_subject,
            [Segment(1, 10, 100, 90), Segment(11, 20, 95, 100), Segment(21, 30, 95, 100)]).ToArray();
        result.Should().HaveCount(2).And.OnlyContain(r => r.Code == "SegmentContinuity");
        result.Select(r => r.Incoming!.CashAmount - r.Prior!.CashAmount).Should().Equal(5m, -5m);
    }
}
