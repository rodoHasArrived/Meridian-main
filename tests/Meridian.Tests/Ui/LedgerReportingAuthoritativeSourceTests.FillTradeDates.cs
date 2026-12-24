using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Automatic fills belong to the accounting period of their exchange trade date. Each close snapshot here holds
/// the journals the ledger store retains for it: those effective on or before the period's last day.
/// </summary>
public sealed partial class LedgerReportingAuthoritativeSourceTests
{
    // 19:30 New York on 31 December, already 1 January in UTC.
    private static readonly DateTimeOffset YearEndEveningFill = new(2027, 1, 1, 0, 30, 0, TimeSpan.Zero);
    // The last Saturday of January; the next session is Monday 1 February.
    private static readonly DateTimeOffset MonthEndWeekendFill = new(2027, 1, 30, 15, 0, 0, TimeSpan.Zero);
    private static readonly ReportingAuthoritativeSourceCaptureIntent ControlPack =
        new(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId);

    [Theory]
    [InlineData("execution.trade-fill")]
    [InlineData("execution.trade-commission")]
    [InlineData("execution.trade-fee")]
    public async Task ComparativeClose_IncludesAYearEndEveningFillInItsTradeDatePeriod(string source)
    {
        var fixture = ControlFixture(new(2027, 1, 1));
        var december = Prior(fixture, new(2026, 12, 1));
        var fill = Fill(fixture, YearEndEveningFill, new(2026, 12, 31), 1, december.PeriodId, source);
        var activity = Record(fixture, new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero), 2);
        CloseWith(fixture, december, [fill], [fill, activity]);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack);

        var pack = capture.CertifiedLedgerPresentation!.ReportPack;
        var controls = pack.StatementControl!;
        controls.Comparison!.Prior.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(125m);
        controls.Comparison.Prior.LineMappings.Should().OnlyContain(line => !line.IsOpening, "the fill is December activity");
        controls.LineMappings.Where(line => line.JournalEntryId == fill.Entry.JournalEntryId)
            .Should().NotBeEmpty().And.OnlyContain(line => line.IsOpening, "January opens with the December fill");
        controls.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(250m);
        GeneralLedger(pack).Should().NotContain(fill.Entry.JournalEntryId.ToString("D"));
        AssertReplays(capture);
    }

    [Fact]
    public async Task FinalPack_IncludesAYearEndEveningFillInDecemberAndShowsWhenItOccurred()
    {
        var fixture = ControlFixture(new(2026, 12, 1));
        var fill = Fill(fixture, YearEndEveningFill, new(2026, 12, 31), 1);
        var january = Record(fixture, YearEndEveningFill.AddHours(1), 2) with { PeriodId = Guid.NewGuid() };
        fixture.JournalStore.Records.AddRange([fill, january]);
        fixture.JournalStore.RetainedClose = Close(fixture.Period, [fill]);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack);

        var pack = capture.CertifiedLedgerPresentation!.ReportPack;
        pack.StatementControl!.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(125m);
        capture.DatasetRows.Should().HaveCount(2).And.OnlyContain(row =>
            row["journalEntryId"] == fill.Entry.JournalEntryId.ToString("D") && row["timestampUtc"] == "2027-01-01T00:30:00.0000000+00:00");
        GeneralLedger(pack).Should().Contain($"2027-01-01T00:30:00.0000000+00:00,{fill.Entry.JournalEntryId:D}",
            "the ledger detail keeps the time the fill occurred");
        AssertReplays(capture);
    }

    [Fact]
    public async Task FinalPack_LeavesAMonthEndWeekendFillOutOfJanuary()
    {
        var fixture = ControlFixture(new(2027, 1, 1));
        var activity = Record(fixture, new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero), 1);
        var fill = Fill(fixture, MonthEndWeekendFill, new(2027, 2, 1), 2, Guid.NewGuid());
        fixture.JournalStore.Records.AddRange([activity, fill]);
        fixture.JournalStore.RetainedClose = Close(fixture.Period, [activity]);
        // The store returns lot history for every journal it read, including the February sale left out here.
        fixture.JournalStore.Disposals.Add(new LedgerTaxLotDisposalHistoryRecord(Guid.NewGuid(), fill.Entry.JournalEntryId,
            fill.Entry.Lines[0].Account, LedgerTaxLotReliefMethod.Fifo, [], [], 0m));

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack);

        capture.CertifiedLedgerPresentation!.ReportPack.StatementControl!.Rows.Single(row => row.RowKey == "equity")
            .Amount.Should().Be(125m);
        ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint).Journals.Should().ContainSingle()
            .Which.Entry.JournalEntryId.Should().Be(activity.Entry.JournalEntryId);
    }

    [Fact]
    public async Task ComparativeClose_LeavesAMonthEndWeekendFillOutOfJanuaryAndCountsItInFebruary()
    {
        var fixture = ControlFixture(new(2027, 2, 1));
        var january = Prior(fixture, new(2027, 1, 1));
        var opening = Record(fixture, new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero), 1) with { PeriodId = january.PeriodId };
        var fill = Fill(fixture, MonthEndWeekendFill, new(2027, 2, 1), 2);
        CloseWith(fixture, january, [opening], [opening, fill]);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack);

        var pack = capture.CertifiedLedgerPresentation!.ReportPack;
        pack.StatementControl!.Comparison!.Prior.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(125m);
        pack.StatementControl.LineMappings.Where(line => line.JournalEntryId == fill.Entry.JournalEntryId)
            .Should().NotBeEmpty().And.OnlyContain(line => !line.IsOpening, "the fill is February activity");
        GeneralLedger(pack).Should().Contain($"2027-01-30T15:00:00.0000000+00:00,{fill.Entry.JournalEntryId:D}");
        AssertReplays(capture);
    }

    // The store retains a journal in a close by its effective date, but only an automatic fill is posted by it.
    // How such a journal should be dated is the owner's decision, so the comparative stays refused.
    [Theory]
    [InlineData(null, "execution.trade-fill")]
    [InlineData("AuthorizedSystem", "synthetic.other")]
    public async Task ComparativeClose_KeepsEveryOtherJournalOnItsUtcDay(string? origin, string source)
    {
        var fixture = ControlFixture(new(2027, 1, 1));
        var december = Prior(fixture, new(2026, 12, 1));
        var other = Fill(fixture, YearEndEveningFill, new(2026, 12, 31), 1, source: source, origin: origin);
        CloseWith(fixture, december, [other], [other]);

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack).AsTask();

        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>()
            .WithMessage("*comparative hard-close population differs*");
    }

    [Fact]
    public async Task RetainedPopulationWithoutTradeDatePlacement_ReplaysExactlyAsItWasCertified()
    {
        var fixture = ControlFixture(new(2027, 1, 1));
        fixture.JournalStore.Records.Add(Record(fixture, new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero), 1));
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);
        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, ControlPack);
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        capture.Checkpoint.LedgerPopulation!.PayloadJson.Should().NotContain("TradeDate",
            "a population with no crossing fill keeps its existing content and digest");

        // A population certified before this rule placed the fill by its timestamp; its replay must not move.
        var older = retained with { Journals = [Fill(fixture, YearEndEveningFill, new(2026, 12, 31), 1)] };

        older.Replay().StatementControl!.LineMappings.Should().OnlyContain(line => !line.IsOpening);
    }

    private static Fixture ControlFixture(DateOnly periodStart)
    {
        var fixture = CreateFixture(at: new DateTimeOffset(periodStart.AddDays(14).ToDateTime(new TimeOnly(20, 0)), TimeSpan.Zero));
        fixture.Parameters = fixture.Parameters with { AsOfDate = fixture.Period.EndDate, OutputFormat = ReportingOutputFormatDto.Xlsx };
        return fixture;
    }

    private static LedgerAccountingPeriod Prior(Fixture fixture, DateOnly start)
    {
        var prior = fixture.Period with
        {
            PeriodId = Guid.NewGuid(),
            FiscalYear = start.Year,
            PeriodNo = start.Month,
            Label = $"{start:yyyy-MM}",
            StartDate = start,
            EndDate = start.AddMonths(1).AddDays(-1),
            Version = 3
        };
        fixture.JournalStore.ComparisonPeriod = prior;
        fixture.Parameters = fixture.Parameters with
        {
            TemplateParameters = new Dictionary<string, string>
            {
                [LedgerReportingAuthoritativeSource.ComparisonPeriodParameter] = prior.PeriodId.ToString("D")
            }
        };
        return prior;
    }

    private static void CloseWith(Fixture fixture, LedgerAccountingPeriod prior,
        LedgerJournalEntryRecord[] priorPopulation, LedgerJournalEntryRecord[] population)
    {
        fixture.JournalStore.Records.AddRange(population);
        fixture.JournalStore.RetainedComparisonClose = Close(prior, priorPopulation);
        fixture.JournalStore.RetainedClose = Close(fixture.Period, population);
    }

    private static LedgerJournalEntryRecord Fill(Fixture fixture, DateTimeOffset at, DateOnly tradeDate, long sequence,
        Guid? periodId = null, string source = "execution.trade-fill", string? origin = "AuthorizedSystem")
    {
        var record = Record(fixture, at, sequence);
        var tags = new Dictionary<string, string> { ["sourceEventType"] = source };
        if (origin is not null)
            tags["automation.actionOrigin"] = origin;
        return record with
        {
            PeriodId = periodId ?? fixture.Period.PeriodId,
            Entry = new JournalEntry(record.Entry.JournalEntryId, at, record.Entry.Description, record.Entry.Lines,
                new JournalEntryMetadata(ActivityType: source, EffectiveDate: tradeDate, Tags: tags))
        };
    }

    private static string GeneralLedger(LedgerFinancialReportPack pack)
        => pack.Artifacts.Single(artifact => artifact.Name == "gl-detail.csv").Content;

    private static void AssertReplays(ReportingAuthoritativeSourceCapture capture)
    {
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        retained.Replay().Signature.Should().Be(capture.CertifiedLedgerPresentation!.ReportPack.Signature);
        ReportAmountBindingBuilder.MatchesRetained(retained).Should().BeTrue();
        ReportingRetainedLedgerPopulationValidation.Validate(capture.Checkpoint, capture.DatasetRows);
    }
}
