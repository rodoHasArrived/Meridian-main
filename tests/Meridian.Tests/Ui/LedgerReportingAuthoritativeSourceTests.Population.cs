using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class LedgerReportingAuthoritativeSourceTests
{
    [Theory]
    [InlineData(ReportingOutputFormatDto.Csv)]
    [InlineData(ReportingOutputFormatDto.Pdf)]
    public async Task CaptureAsync_PreservesWholeHistoryAndBindsOnlySelectedLinesInBothFormats(
        ReportingOutputFormatDto format)
    {
        var fixture = CreateFixture();
        fixture.Parameters = fixture.Parameters with { OutputFormat = format };
        var prior = Record(fixture, CutoffUtc.AddMonths(-1), 4) with { PeriodId = Guid.NewGuid() };
        var mixed = Record(fixture, CutoffUtc.AddDays(-3), 2, creditCostCenterId: "other");
        var full = Record(fixture, CutoffUtc.AddDays(-5), 8);
        var excluded = Record(fixture, CutoffUtc, 11, debitCostCenterId: "other", creditCostCenterId: "other");
        fixture.JournalStore.Records.AddRange([excluded, prior, full, mixed]);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access,
            new ReportingAuthoritativeSourceCaptureIntent("capital-account-statement"));

        fixture.JournalStore.QueryCount.Should().Be(1);
        capture.Checkpoint.HighestGlobalSequence.Should().Be(11);
        capture.Checkpoint.JournalEntryCount.Should().Be(2);
        capture.DatasetRows.Select(row => Guid.Parse(row["entryId"])).Should().Equal(
            full.Entry.Lines.Select(line => line.EntryId).Order().Prepend(mixed.Entry.Lines[0].EntryId));

        var snapshot = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        snapshot.Journals.Select(journal => journal.GlobalSequence).Should().Equal(2, 4, 8, 11);
        snapshot.Journals.Should().OnlyContain(journal => journal.Entry.Lines.Count == 2);
        var cash = snapshot.ReportAmounts.Single(amount => amount.Label == "Assets:Cash");
        cash.Amount.Should().Be(375m);
        cash.LedgerEntryIds.Should().Equal(
            prior.Entry.Lines[0].EntryId, full.Entry.Lines[0].EntryId, mixed.Entry.Lines[0].EntryId);
        var capital = snapshot.ReportAmounts.Single(amount => amount.Label == "Equity:Capital");
        capital.Amount.Should().Be(250m);
        capital.LedgerEntryIds.Should().Equal(prior.Entry.Lines[1].EntryId, full.Entry.Lines[1].EntryId);
        ReportAmountBindingBuilder.TryReplayRetained(snapshot, out var replay).Should().BeTrue();
        if (format == ReportingOutputFormatDto.Pdf)
        {
            capture.CertifiedLedgerPresentation!.ReportPack.Signature.Should().Be(replay!.Signature);
        }
        else
        {
            capture.CertifiedLedgerPresentation.Should().BeNull();
            capture.Checkpoint.EvidenceIds.Should().NotContain(id => id.StartsWith("ledger-report-pack:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CaptureAsync_RejectsDuplicateSequenceAcrossPeriodsEvenWhenEarlierJournalIsOutsideSelection()
    {
        var fixture = CreateFixture();
        var prior = Record(fixture, CutoffUtc.AddMonths(-1), 7,
            debitCostCenterId: "other", creditCostCenterId: "other") with
        { PeriodId = Guid.NewGuid() };
        fixture.JournalStore.Records.AddRange([Record(fixture, CutoffUtc, 7), prior]);

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*invalid sequence*");
    }

    [Fact]
    public async Task CaptureAsync_RejectsDuplicateJournalAcrossPeriodsWithDistinctSequences()
    {
        var fixture = CreateFixture();
        var journal = Record(fixture, CutoffUtc, 7);
        fixture.JournalStore.Records.AddRange([journal, journal with { PeriodId = Guid.NewGuid(), GlobalSequence = 6 }]);

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage($"*{journal.Entry.JournalEntryId:D}*cannot be replayed*");
    }

    [Fact]
    public async Task CaptureAsync_RejectsUnbalancedJournalEvenWhenNoLineMatchesTheSelectedCostCenter()
    {
        var fixture = CreateFixture();
        var excluded = Record(fixture, CutoffUtc, 9, debitCostCenterId: "other", creditCostCenterId: "other");
        var entry = excluded.Entry;
        var unbalanced = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, [entry.Lines[0]]);
        fixture.JournalStore.Records.AddRange([Record(fixture, CutoffUtc, 7), excluded with { Entry = unbalanced }]);

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage($"*{entry.JournalEntryId:D}*cannot be replayed*");
    }

    [Fact]
    public async Task CaptureAsync_RejectsPartiallySelectedCorporateActionEvenWithACompleteReceipt()
    {
        var fixture = CreateFixture(successors: true);
        var batch = SuccessorBatch(fixture, advanceRefunding: false);
        fixture.JournalStore.Records.Add(batch.Journal);
        fixture.JournalStore.Successors.Add(batch);
        var scope = fixture.Parameters.Scope;
        fixture.Parameters = fixture.Parameters with
        {
            Scope = scope with
            {
                Dimensions = scope.Dimensions! with { TaxLotId = batch.CorporateAction!.ExpectedLot.LotId }
            }
        };

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*crosses the selected report-pack dimensions*");
    }

    [Fact]
    public async Task CaptureAsync_HistoricalSuccessorBindsReportEvidenceWithoutAddingActivity()
    {
        var fixture = CreateFixture(successors: true);
        var otherPeriod = new Fixture(fixture.TenantId, fixture.CompanyId, fixture.FundId,
            fixture.OrganizationId, fixture.FundNodeId, fixture.Book,
            fixture.Period with { PeriodId = Guid.NewGuid() }, fixture.JournalStore, fixture.Parameters, fixture.Access);
        var batch = SuccessorBatch(otherPeriod, advanceRefunding: false);
        var activity = Record(fixture, batch.Journal.Entry.Timestamp, 12);
        fixture.JournalStore.Records.AddRange([batch.Journal, activity]);
        fixture.JournalStore.Successors.Add(batch);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access);

        capture.Checkpoint.JournalEntryCount.Should().Be(1);
        capture.DatasetRows.Should().HaveCount(2).And.OnlyContain(row =>
            row["journalEntryId"] == activity.Entry.JournalEntryId.ToString("D") && !row.ContainsKey("openLotSuccessorEvidence"));
        var snapshot = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        snapshot.CorporateActionLotReports.Should().ContainSingle()
            .Which.JournalEntryId.Should().Be(batch.Journal.Entry.JournalEntryId);
        ReportAmountBindingBuilder.MatchesRetained(snapshot).Should().BeTrue();
    }

    [Fact]
    public async Task CaptureAsync_RequiresSuccessorReceiptBoundToOriginalJournalPeriod()
    {
        var fixture = CreateFixture(successors: true);
        var batch = SuccessorBatch(fixture, advanceRefunding: false);
        var prior = batch.Journal with { PeriodId = Guid.NewGuid() };
        fixture.JournalStore.Records.AddRange([prior, Record(fixture, prior.Entry.Timestamp, 12)]);

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*missing its complete retained successor mutation evidence*");

        fixture.JournalStore.Successors.Add(batch with { Journal = prior });
        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*differs from the certified owner, period or accounting basis*");
    }

    [Fact]
    public async Task CaptureAsync_DoesNotIgnoreSuccessorReceiptAttachedToAnUntaggedActivityJournal()
    {
        var fixture = CreateFixture(successors: true);
        var batch = SuccessorBatch(fixture, advanceRefunding: false);
        var regular = Record(fixture, batch.Journal.Entry.Timestamp, 12);
        fixture.JournalStore.Records.Add(regular);
        fixture.JournalStore.Successors.Add(batch with { Journal = regular });

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*journal does not bind the retained successor instruction*");
    }

    [Fact]
    public async Task CaptureAsync_StopsBeforeValidationWhenCancelledAfterAtomicRead()
    {
        var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        // The invalid sequence would fail certification if processing continued after cancellation.
        fixture.JournalStore.Records.Add(Record(fixture, CutoffUtc, 0));
        fixture.JournalStore.AfterFirstQuerySnapshot = () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, cancellation.Token).AsTask();

        await capture.Should().ThrowAsync<OperationCanceledException>();
    }
}
