using FluentAssertions;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    [Fact]
    public async Task ChangedLiveMappingBlocksPublicationWithoutReinterpretingRetainedRows()
    {
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var original = StatementBuiltInProfiles.All.Single(p => p.ProfileId == StatementMappingProfileRegistry.CanonicalCsvV1ProfileId)
            with
        { ProfileId = "scoped-test-v1", IsBuiltIn = false };
        await catalog.UpsertAsync(original);
        var service = OpenBatch();
        var created = await service.CreateAsync(_subject, Guid.NewGuid(), null, "operator");
        var file = Csv("FUND-A,,0,0,-2,fee,2026-06-19,USD,F-1") with { MappingProfileId = original.ProfileId };
        var staged = await Stage(service, created, file);
        var complete = await Validate(service, staged, [Cash(98)]);
        complete.Status.Should().Be(FinancialBatchStatus.Complete);

        await catalog.UpsertAsync(original with { Culture = original.Culture == "en-GB" ? "en-US" : "en-GB" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(complete));
        var changed = await Validate(service, complete, [Cash(98)]);
        changed.Assessment!.Findings.Should().ContainSingle(f => f.Code == "MappingChanged");
        var retained = await service.RowsAsync(_subject, changed.BatchId, changed.Version, 0, 10);
        retained.Rows.Single().Record.CashAmount.Should().Be(-2);
        var replaced = await Stage(service, changed, file, replace: changed.Segments.Single().Id);
        replaced.Segments.Select(s => s.MappingRevision).Distinct().Should().HaveCount(2);
        replaced.Segments.Select(s => s.SourceDigest).Distinct().Should().ContainSingle();
        (await Validate(service, replaced, [Cash(98)])).Status.Should().Be(FinancialBatchStatus.Complete);
    }

    [Fact]
    public async Task AdjacentPeriodOpeningMustMatchThePreviousAcceptedCloseAndItsLaterRevision()
    {
        _authority.Ingestion = Commit;
        var june = await Publish(await FeeBatch(4));
        var service = OpenBatch();
        var july = _subject with
        {
            Scope = _subject.Scope with { PeriodId = Guid.NewGuid().ToString("D") },
            Start = new(2026, 7, 1),
            End = new(2026, 7, 31)
        };
        var batch = await service.CreateAsync(july, Guid.NewGuid(), null, "operator");
        var staged = await service.StageAsync(july, batch.BatchId, batch.Version,
            Csv("FUND-A,,0,0,-1,fee,2026-07-10,USD,FEE2"), null, july.Start, july.End, null, "operator");
        var mismatch = await Validate(service, staged, [Cash(99)]);
        mismatch.Assessment!.Totals.Single().ReportedOpening.Should().Be(96);
        mismatch.Status.Should().Be(FinancialBatchStatus.NeedsAttention);
        var verified = await Validate(service, mismatch, [Cash(95) with { Opening = 96 }]);
        await Publish(verified);
        var reader = new FinancialImportReader(new FileFinancialImportStore(_root));
        (await reader.EvaluateAsync(july.Scope, "alpha", "finance", default))!.Status.Should().Be("Ready");

        var revised = await FeeBatch(5, june.BatchId);
        var amendment = revised.Assessment!.Findings.Single(f => f.Code == "Correction");
        await Publish(await Validate(service, revised, [Cash(95)],
            new FinancialRowDecision(amendment.CandidateId!, "UseIncoming", "Corrected invoice")));
        var recheck = await reader.EvaluateAsync(july.Scope, "alpha", "finance", default);
        recheck!.Status.Should().Be("Blocked");
        recheck.Message.Should().Contain("previous statement close");
    }
}
