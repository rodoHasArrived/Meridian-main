using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed partial class LedgerReportingAuthoritativeSourceTests
{
    [Fact]
    public async Task FinalStatementControlsBindRetainedCloseAndRefuseChangedCurrentJournalPopulation()
    {
        var fixture = CreateFixture();
        fixture.Parameters = fixture.Parameters with { AsOfDate = fixture.Period.EndDate, OutputFormat = ReportingOutputFormatDto.Xlsx };
        var record = Record(fixture, new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero), 1);
        fixture.JournalStore.Records.Add(record);
        fixture.JournalStore.RetainedClose = LedgerPeriodCloseSnapshot.Capture(fixture.Period,
            new PeriodCloseEventRecord(Guid.NewGuid(), fixture.Period.PeriodId, "SoftClosed", "HardClosed", "controller",
                "Closed period", fixture.Period.ClosedAt!.Value), fixture.JournalStore.Records);
        var intent = new ReportingAuthoritativeSourceCaptureIntent(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId);

        var result = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, intent);

        var pack = result.CertifiedLedgerPresentation!.ReportPack;
        pack.StatementControl!.Definition.CloseSnapshotHashSha256.Should().Be(fixture.JournalStore.RetainedClose.ContentHashSha256);
        pack.StatementControl.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(125m);
        var retained = ReportingLedgerPopulationSnapshot.Decode(result.Checkpoint);
        var retainedHash = retained.Replay().Signature.PayloadChecksumSha256;
        retainedHash.Should().Be(pack.Signature.PayloadChecksumSha256);
        retained.ReportAmounts.Should().Contain(amount => amount.Label.StartsWith("Trial Balance /", StringComparison.Ordinal));

        fixture.JournalStore.Records.Add(Record(fixture, new DateTimeOffset(2026, 7, 11, 12, 0, 0, TimeSpan.Zero), 2));

        var capture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, intent).AsTask();
        await capture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>().WithMessage("*differs from the retained hard-close population*");
        retained.Replay().Signature.PayloadChecksumSha256.Should().Be(retainedHash);
    }

    [Fact]
    public async Task FinalStatementControlsBindEarlierBookPeriodAndKeepItsExactAmountSupport()
    {
        var fixture = CreateFixture();
        var prior = fixture.Period with
        {
            PeriodId = Guid.NewGuid(),
            PeriodNo = 6,
            Label = "2026-06",
            StartDate = new(2026, 6, 1),
            EndDate = new(2026, 6, 30),
            Version = 3
        };
        var opening = Record(fixture, new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero), 1) with { PeriodId = prior.PeriodId };
        var activity = Record(fixture, new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero), 2);
        fixture.JournalStore.Records.AddRange([opening, activity]);
        fixture.JournalStore.ComparisonPeriod = prior;
        fixture.JournalStore.RetainedComparisonClose = Close(prior, [opening]);
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);
        fixture.Parameters = fixture.Parameters with
        {
            AsOfDate = fixture.Period.EndDate,
            OutputFormat = ReportingOutputFormatDto.Xlsx,
            TemplateParameters = new Dictionary<string, string>
            {
                [LedgerReportingAuthoritativeSource.ComparisonPeriodParameter] = prior.PeriodId.ToString("D")
            }
        };
        var intent = new ReportingAuthoritativeSourceCaptureIntent(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId);

        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, intent);
        var report = capture.CertifiedLedgerPresentation!.ReportPack;
        var controls = report.StatementControl!;
        controls.Definition.Comparison!.PeriodId.Should().Be(prior.PeriodId);
        controls.Definition.Comparison.CloseSnapshotHashSha256.Should().Be(fixture.JournalStore.RetainedComparisonClose.ContentHashSha256);
        controls.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(250m);
        controls.Comparison!.Prior.Rows.Single(row => row.RowKey == "equity").Amount.Should().Be(125m);
        var comparativeRows = controls.ToTable().Rows.Where(row => row[^1] == "Comparative").ToArray();
        comparativeRows.Should().ContainSingle(row => row[1] == "equity" && row[4] == "125"
            && row[row.Count - 2] == prior.PeriodId.ToString("D"));
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        ReportAmountBindingBuilder.MatchesRetained(retained).Should().BeTrue();
        retained.ReportAmounts.Single(amount => amount.Label.EndsWith(" / Ending equity / Total", StringComparison.Ordinal)
            && amount.Label.StartsWith("Comparative ", StringComparison.Ordinal)).JournalEntryIds.Should().Equal(opening.Entry.JournalEntryId);

        fixture.JournalStore.Records.Add(Record(fixture, opening.Entry.Timestamp.AddHours(1), 3) with { PeriodId = prior.PeriodId });
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);

        var recapture = () => fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access, intent).AsTask();
        await recapture.Should().ThrowAsync<ReportingAuthoritativeSourceUnavailableException>().WithMessage("*comparative hard-close population differs*");
        retained.Replay().Signature.Should().Be(report.Signature);
    }

    [Fact]
    public async Task ComparativeRetainedRows_GiveTheNumberPassportItsPriorPeriodChange()
    {
        var (fixture, prior, capture) = await CaptureWithComparisonAsync();
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        ReportAmountBindingBuilder.TryReplayRetained(retained, out var pack).Should().BeTrue();
        pack!.Signature.Should().Be(capture.CertifiedLedgerPresentation!.ReportPack.Signature);
        var rows = ReportAmountBindingBuilder.DescribeStatementRows(retained, pack);
        var current = retained.ReportAmounts.Single(amount => amount.Label.EndsWith(" / Ending equity / Total", StringComparison.Ordinal)
            && !amount.Label.StartsWith("Comparative ", StringComparison.Ordinal));
        var comparative = retained.ReportAmounts.Single(amount => amount.Label.EndsWith(" / Ending equity / Total", StringComparison.Ordinal)
            && amount.Label.StartsWith("Comparative ", StringComparison.Ordinal));

        rows[current.AmountId].RowKey.Should().Be("equity");
        rows[current.AmountId].ComparisonPeriodId.Should().BeNull();
        rows[comparative.AmountId].ComparisonPeriodId.Should().Be(prior.PeriodId.ToString("D"));
        ReportAmountBindingBuilder.ComparativeIdentity(rows[current.AmountId], prior.PeriodId).Should().Be(comparative.AmountId);
        rows.Values.Where(row => row.Statement == "Partners' Capital").Should().NotBeEmpty()
            .And.OnlyContain(row => row.CapitalInvestorId == null, "the fixture's equity account names no investor");

        var change = ReportLedgerAmountProvenanceService.RetainedChange("run-1", current, retained, capture.Checkpoint, rows);

        change.Should().NotBeNull();
        change!.Basis.Should().Be("retained-comparative");
        change.PriorExactValue.Should().Be("125");
        change.ChangeExactValue.Should().Be("125");
        change.PriorPeriodId.Should().Be(prior.PeriodId.ToString("D"));
        change.PriorStartDate.Should().Be("2026-06-01");
        change.PriorEndDate.Should().Be("2026-06-30");
        change.CloseSnapshotHashSha256.Should().Be(fixture.JournalStore.RetainedComparisonClose!.ContentHashSha256);
        change.PriorPassport.SubjectId.Should().Be($"report:run-1:{comparative.AmountId}");
        change.PriorPassport.Revision.Should().Be(capture.Checkpoint.CheckpointHash);
        ReportLedgerAmountProvenanceService.RetainedChange("run-1", comparative, retained, capture.Checkpoint, rows)
            .Should().BeNull("a comparative row has no prior of its own");
        ReportAmountBindingBuilder.MatchesRetained(retained).Should().BeTrue("describing rows does not alter retained bindings");
        ReportAmountBindingBuilder.MatchesRetained(retained with
        {
            ReportAmounts = [.. retained.ReportAmounts.Select(amount => amount with { ComparativeAmountId = "x" })]
        }).Should().BeFalse("API-only fields must never be retained");
    }

    [Fact]
    public async Task RetainedCashFigures_ExplainTheStatementControlAndUseTheApplicablePeriodDates()
    {
        var (fixture, prior, capture) = await CaptureWithComparisonAsync();
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        var rows = ReportAmountBindingBuilder.DescribeStatementRows(retained);
        ReportLedgerAmountBindingDto Amount(string key) => retained.ReportAmounts.Single(amount =>
            rows.TryGetValue(amount.AmountId, out var row) && row.RowKey == key && row.ComparisonPeriodId is null);
        (DateOnly EffectiveDate, string Calculation) Explain(ReportLedgerAmountBindingDto amount) =>
            ReportLedgerAmountProvenanceService.RetainedCalculation(rows[amount.AmountId], capture.Checkpoint.AsOfDate, retained.Request);

        Amount("opening-cash").Amount.Should().Be(125m);
        Amount("financing-cash").Amount.Should().Be(125m);
        Amount("ending-cash").Amount.Should().Be(250m);
        Amount("cash-bridge").Amount.Should().Be(0m);
        Explain(Amount("opening-cash")).EffectiveDate.Should().Be(fixture.Period.StartDate);
        Explain(Amount("opening-cash")).Calculation.Should().Contain("start of the statement period");
        Explain(Amount("financing-cash")).Calculation.Should().Contain("all period cash activity");
        Explain(Amount("cash-bridge")).Calculation.Should().Contain("exchange-rate effects, less ending cash");
        Explain(Amount("ending-cash")).EffectiveDate.Should().Be(fixture.Period.EndDate);
        var previous = ReportLedgerAmountProvenanceService.Comparative(Amount("ending-cash"), retained, rows)!;
        previous.Amount.Should().Be(125m);
        Explain(previous).EffectiveDate.Should().Be(prior.EndDate);
        Explain(previous).Calculation.Should().Contain("end of the statement period");
        var missingClose = () => ReportLedgerAmountProvenanceService.RetainedCalculation(rows[previous.AmountId],
            capture.Checkpoint.AsOfDate, retained.Request with { StatementControl = null });
        missingClose.Should().Throw<ReportingGovernanceException>();
        ReportLedgerAmountProvenanceService.RetainedCalculation(null, capture.Checkpoint.AsOfDate, retained.Request)
            .Calculation.Should().Contain("trial-balance normal-side balance");
    }

    [Fact]
    public async Task ComparativeListIndex_AgreesWithSinglePassportAndRejectsAmbiguousOrForeignMatches()
    {
        var (_, _, capture) = await CaptureWithComparisonAsync();
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);
        var rows = ReportAmountBindingBuilder.DescribeStatementRows(retained);
        var index = ReportLedgerAmountProvenanceService.IndexComparatives(retained);
        index.Should().NotBeNull();
        foreach (var amount in retained.ReportAmounts)
        {
            var direct = ReportLedgerAmountProvenanceService.Comparative(amount, retained, rows);
            ReportLedgerAmountProvenanceService.Comparative(amount, retained, rows, index).Should().Be(direct);
        }

        var current = retained.ReportAmounts.Single(amount => rows.TryGetValue(amount.AmountId, out var row)
            && row.RowKey == "equity" && row.ComparisonPeriodId is null);
        var prior = ReportLedgerAmountProvenanceService.Comparative(current, retained, rows, index)!;
        prior.Amount.Should().Be(125m);
        var foreign = prior with { Scope = prior.Scope with { CompanyId = "other" } };
        foreach (var amounts in new[]
        {
            retained.ReportAmounts.Add(foreign),
            retained.ReportAmounts.Remove(prior),
            retained.ReportAmounts.Replace(prior, foreign),
            retained.ReportAmounts.Replace(prior, prior with { Currency = "EUR" })
        })
        {
            var changed = retained with { ReportAmounts = amounts };
            var changedIndex = ReportLedgerAmountProvenanceService.IndexComparatives(changed);
            ReportLedgerAmountProvenanceService.Comparative(current, changed, rows, changedIndex).Should().BeNull();
            ReportLedgerAmountProvenanceService.Comparative(current, changed, rows).Should().BeNull();
        }
    }

    [Fact]
    public async Task WithoutComparisonPeriod_NoChangeIsReported()
    {
        var fixture = CreateFixture();
        fixture.Parameters = fixture.Parameters with { AsOfDate = fixture.Period.EndDate, OutputFormat = ReportingOutputFormatDto.Xlsx };
        fixture.JournalStore.Records.Add(Record(fixture, new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero), 1));
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);
        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access,
            new ReportingAuthoritativeSourceCaptureIntent(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId));
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);

        var rows = ReportAmountBindingBuilder.DescribeStatementRows(retained);
        ReportLedgerAmountProvenanceService.IndexComparatives(retained).Should().BeNull();
        retained.ReportAmounts.Should().OnlyContain(amount =>
            ReportLedgerAmountProvenanceService.RetainedChange("run-1", amount, retained, capture.Checkpoint, rows) == null);
    }

    [Fact]
    public async Task PartnersCapitalRows_NameTheInvestorOfTheirEquityAccount()
    {
        var fixture = CreateFixture();
        fixture.Parameters = fixture.Parameters with { AsOfDate = fixture.Period.EndDate, OutputFormat = ReportingOutputFormatDto.Xlsx };
        fixture.JournalStore.Records.Add(Record(fixture, new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero), 1,
            equityFinancialAccountId: "LP-ALPHA"));
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);
        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access,
            new ReportingAuthoritativeSourceCaptureIntent(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId));
        var retained = ReportingLedgerPopulationSnapshot.Decode(capture.Checkpoint);

        var rows = ReportAmountBindingBuilder.DescribeStatementRows(retained);

        var closing = retained.ReportAmounts.Where(amount => rows.TryGetValue(amount.AmountId, out var row)
            && row.Statement == "Partners' Capital" && row.Measure == "Closing").ToArray();
        closing.Should().ContainSingle();
        rows[closing[0].AmountId].CapitalInvestorId.Should().Be("LP-ALPHA");
        closing[0].Amount.Should().Be(125m);
        rows.Values.Where(row => row.RowKey == "ending-capital").Should().OnlyContain(row => row.CapitalInvestorId == null);
    }

    private static async Task<(Fixture Fixture, LedgerAccountingPeriod Prior, ReportingAuthoritativeSourceCapture Capture)>
        CaptureWithComparisonAsync()
    {
        var fixture = CreateFixture();
        // The general reporting fixture uses "Assets:Cash". The ledger recognizes cash accounts by a Cash prefix.
        LedgerJournalEntryRecord Contribution(DateTimeOffset timestamp, long sequence)
        {
            var record = Record(fixture, timestamp, sequence);
            var entry = record.Entry;
            var line = entry.Lines[0];
            var cash = new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp, new LedgerAccount("Cash", LedgerAccountType.Asset),
                line.Debit, line.Credit, line.Description, line.Dimensions);
            return record with { Entry = new JournalEntry(entry.JournalEntryId, timestamp, entry.Description, [cash, entry.Lines[1]]) };
        }

        var prior = fixture.Period with
        {
            PeriodId = Guid.NewGuid(),
            PeriodNo = 6,
            Label = "2026-06",
            StartDate = new(2026, 6, 1),
            EndDate = new(2026, 6, 30),
            Version = 3
        };
        var opening = Contribution(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero), 1) with { PeriodId = prior.PeriodId };
        fixture.JournalStore.Records.AddRange([opening, Contribution(new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero), 2)]);
        fixture.JournalStore.ComparisonPeriod = prior;
        fixture.JournalStore.RetainedComparisonClose = Close(prior, [opening]);
        fixture.JournalStore.RetainedClose = Close(fixture.Period, fixture.JournalStore.Records);
        fixture.Parameters = fixture.Parameters with
        {
            AsOfDate = fixture.Period.EndDate,
            OutputFormat = ReportingOutputFormatDto.Xlsx,
            TemplateParameters = new Dictionary<string, string>
            {
                [LedgerReportingAuthoritativeSource.ComparisonPeriodParameter] = prior.PeriodId.ToString("D")
            }
        };
        var capture = await fixture.Source.CaptureAsync(fixture.Parameters, fixture.Access,
            new ReportingAuthoritativeSourceCaptureIntent(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId));
        return (fixture, prior, capture);
    }

    private static LedgerPeriodCloseSnapshot Close(LedgerAccountingPeriod period, IReadOnlyList<LedgerJournalEntryRecord> records)
        => LedgerPeriodCloseSnapshot.Capture(period, new PeriodCloseEventRecord(Guid.NewGuid(), period.PeriodId, "SoftClosed",
            "HardClosed", "controller", "Synthetic close", period.ClosedAt!.Value), records);
}
