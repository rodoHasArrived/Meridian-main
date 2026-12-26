using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task FinancialMovements_ReplayEverySupportedMeasureIncludingNetAssetsAndInvestorAccounts()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var prior = ControlManifest(fixture, "prior", [fixture.Opening]);
        var earnings = Activity(fixture, 3, 80m, LedgerAccounts.CashInterestIncome);
        var fee = Activity(fixture, 4, -5m, LedgerAccounts.CommissionExpense);
        var investment = Activity(fixture, 5, -60m, new LedgerAccount("Investments", LedgerAccountType.Asset));
        var fx = Activity(fixture, 6, 3m, LedgerAccounts.RealizedFxGain);
        var current = ControlManifest(fixture, "current",
            [fixture.Opening, fixture.Current, earnings, fee, investment, fx], [fx.Entry.JournalEntryId]);
        var reader = MovementReader(prior, current);
        var selected = reader.ListMovementMeasures("prior", "current", fixture.Access);
        selected.Select(row => row.Statement).Distinct().Should().BeEquivalentTo(
            ["Income Statement", "Balance Sheet", "Cash Bridge", "Partners' Capital", "NAV"]);
        var expected = new Dictionary<string, decimal>
        {
            ["assets"] = 53m,
            ["equity"] = 53m,
            ["net-assets"] = 53m,
            ["ending-capital"] = 53m,
            ["operating-cash"] = 75m,
            ["investing-cash"] = -60m,
            ["financing-cash"] = -25m,
            ["exchange-rate-effects"] = 3m,
            ["ending-cash"] = -7m,
            ["total-revenue"] = 83m,
            ["total-expenses"] = 5m,
            ["net-income"] = 78m
        };
        foreach (var (key, change) in expected)
        {
            var measure = selected.Single(row => row.RowKey == key);
            var request = new FinancialMovementRequestDto("prior", "current", measure.Statement, key, measure.Measure);
            var result = await reader.CreateMovementAsync(request, fixture.Access);
            result.Status.Should().Be("Reconciled", key);
            result.Movement.Should().Be(change, key);
            result.ExplainedAmount.Should().Be(change, key);
            result.ResidualAmount.Should().Be(0, key);
            var replay = await reader.GetMovementAsync(result.ComparisonId, fixture.Access);
            replay.Should().BeEquivalentTo(result);
        }
        var partner = selected.Single(row => row.Statement == "Partners' Capital" && row.Measure == "Distributions");
        var distribution = await reader.CreateMovementAsync(new("prior", "current", partner.Statement, partner.RowKey, partner.Measure),
            fixture.Access);
        distribution.Movement.Should().Be(-25m);
        distribution.Contributions.Single().JournalEntryId.Should().Be(fixture.Current.Entry.JournalEntryId);
        var full = new StatementMovementProjector(current);
        foreach (var row in full.Measures)
        {
            var input = full.Project(new("prior", "current", row.Statement, row.RowKey, row.Measure),
                ReportingIncomeComparisonEngine.Describe(current));
            input.Parts.Sum(part => part.Amount).Should().Be(input.Amount, $"{row.Statement} {row.Label} {row.Measure}");
        }
    }

    [Fact]
    public async Task FinancialMovements_RetainedFxTreatmentAndNativeSupportAreDistinctFromANewPosting()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var journal = Activity(fixture, 3, 11m, LedgerAccounts.CashInterestIncome);
        var lines = journal.Entry.Lines.Select(line => new LedgerEntry(line.EntryId, line.JournalEntryId,
            line.Timestamp, line.Account, line.Debit, line.Credit, line.Description, line.Dimensions,
            new LedgerEntryCurrency("EUR", "USD", line.Debit > 0m ? 10m : 0m, line.Credit > 0m ? 10m : 0m, 1.1m))).ToArray();
        journal = journal with
        {
            Entry = new JournalEntry(journal.Entry.JournalEntryId, lines[0].Timestamp, lines[0].Description, lines, journal.Entry.Metadata)
        };
        var revaluation = Activity(fixture, 4, 3m, LedgerAccounts.UnrealizedFxGain);
        var prior = ControlManifest(fixture, "prior", [fixture.Opening, revaluation]);
        var current = ControlManifest(fixture, "current", [fixture.Opening, journal, revaluation], [revaluation.Entry.JournalEntryId]);
        var reader = MovementReader(prior, current);
        var result = await reader.CreateMovementAsync(new("prior", "current", "Cash Bridge", "exchange-rate-effects", "Total"),
            fixture.Access);
        result.Status.Should().Be("Reconciled");
        result.Contributions.Single().Kind.Should().Be("FX treatment");
        result.Movement.Should().Be(3m);
        var cash = await reader.CreateMovementAsync(new("prior", "current", "Cash Bridge", "ending-cash", "Total"), fixture.Access);
        cash.Movement.Should().Be(11m);
        var posting = cash.Contributions.Single(item => item.JournalEntryId == journal.Entry.JournalEntryId);
        var support = await reader.GetMovementSupportAsync(cash.ComparisonId, posting.ContributionId, fixture.Access);
        support.Records.Should().OnlyContain(line => line["currency"] == "USD" && line["transactionCurrency"] == "EUR"
            && line["fxRateToFunctional"] == "1.1");
    }

    [Fact]
    public async Task FinancialMovements_ClosingEntryMovesTemporaryAccountsWithoutInventingNetIncomeOrNav()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var income = Activity(fixture, 3, 80m, LedgerAccounts.CashInterestIncome);
        var journal = fixture.NewRecord(fixture.Scope.PeriodId, income.Entry.Timestamp.AddDays(1), 4, 80m, []);
        var lines = journal.Entry.Lines.Select(line => new LedgerEntry(line.EntryId, line.JournalEntryId,
            line.Timestamp, line.Debit > 0 ? LedgerAccounts.CashInterestIncome : LedgerAccounts.RetainedEarnings,
            line.Debit, line.Credit, line.Description, line.Dimensions)).ToArray();
        var transfer = journal with
        {
            PostingKind = LedgerPostingKindDto.ClosingEntry,
            Entry = new JournalEntry(journal.Entry.JournalEntryId, lines[0].Timestamp, lines[0].Description, lines, journal.Entry.Metadata)
        };
        var prior = ControlManifest(fixture, "prior", [fixture.Opening, income]);
        var current = ControlManifest(fixture, "current", [fixture.Opening, income, transfer]);
        var reader = MovementReader(prior, current);
        var result = await reader.CreateMovementAsync(new("prior", "current", "NAV", "net-assets", "Total"), fixture.Access);
        result.Status.Should().Be("Reconciled");
        result.Contributions.Should().HaveCount(2).And.OnlyContain(part => part.Kind == "Reclassification");
        result.Movement.Should().Be(0m);
        var net = await reader.CreateMovementAsync(new("prior", "current", "Income Statement", "net-income", "Total"), fixture.Access);
        net.CurrentAmount.Should().Be(80m);
        net.Contributions.Should().BeEmpty();
    }

    [Theory]
    [InlineData("prior")]
    [InlineData("current")]
    public async Task FinancialMovements_BothRetainedAccessPoliciesAreCheckedOnEveryRead(string restrictedRun)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var prior = ControlManifest(fixture, "prior", [fixture.Opening], restrictedRun: restrictedRun);
        var current = ControlManifest(fixture, "current", [fixture.Opening, fixture.Current], restrictedRun: restrictedRun);
        var runs = new[] { prior, current }.ToDictionary(run => run.RunId);
        var reader = MovementReader(runs);
        var reviewer = fixture.Access with { GroupPrincipalIds = ["report-reviewers"] };
        var request = new FinancialMovementRequestDto("prior", "current", "Balance Sheet", "assets", "Total");
        var result = await reader.CreateMovementAsync(request, reviewer);
        var part = result.Contributions.Single();
        part.Amount.Should().Be(-25m);
        var refused = () => reader.CreateMovementAsync(request, fixture.Access);
        await refused.Should().ThrowAsync<UnauthorizedAccessException>();
        runs.Clear();
        fixture.LiveRecords.Clear();
        var read = () => reader.GetMovementAsync(result.ComparisonId, fixture.Access);
        var support = () => reader.GetMovementSupportAsync(result.ComparisonId, part.ContributionId, fixture.Access);
        await read.Should().ThrowAsync<UnauthorizedAccessException>();
        await support.Should().ThrowAsync<UnauthorizedAccessException>();
        (await reader.GetMovementAsync(result.ComparisonId, reviewer)).Should().BeEquivalentTo(result);
        var retained = await reader.GetMovementSupportAsync(result.ComparisonId, part.ContributionId, reviewer);
        retained.Records.Single()["entryId"].Should().Be(fixture.CurrentCash.EntryId.ToString("D"));
        retained.Records.Single()["credit"].Should().Be("25");
        retained.EvidenceReferences.Should().Contain("current-source");
    }

    [Fact]
    public async Task FinancialMovements_RejectChangedRetainedBindingsAndUnavailableRows()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = ControlManifest(fixture, "prior", [fixture.Opening]);
        var current = ControlManifest(fixture, "current", [fixture.Opening, fixture.Current]);
        var population = ReportingLedgerPopulationSnapshot.ReadCertified(current);
        var modified = population with
        {
            ReportAmounts = population.ReportAmounts.SetItem(0, population.ReportAmounts[0] with { Amount = 12345m })
        };
        FluentActions.Invoking(() => new StatementMovementProjector(fixture.BuildManifest(modified)))
            .Should().Throw<ReportingGovernanceException>();
        var reader = MovementReader(manifest, current);
        var unsupported = () => reader.CreateMovementAsync(
            new("prior", "current", "Cash Bridge", "not-retained", "Total"), fixture.Access);
        await unsupported.Should().ThrowAsync<ArgumentException>();
    }

    private static ReportingIncomeComparisonService MovementReader(params ReportingOutputManifest[] manifests)
        => MovementReader(manifests.ToDictionary(manifest => manifest.RunId));

    private static ReportingIncomeComparisonService MovementReader(Dictionary<string, ReportingOutputManifest> manifests)
    {
        var runs = Substitute.For<IReportingRunStore>();
        runs.GetManifest(Arg.Any<string>(), Arg.Any<string>()).Returns(call => manifests.GetValueOrDefault(call.ArgAt<string>(1)));
        runs.ListRuns(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>()).Returns(call =>
            manifests.Values.Skip(call.ArgAt<int>(2)).Take(call.ArgAt<int>(3)).Select(manifest =>
                new ReportingRunSnapshot(manifest, [], DateTimeOffset.UtcNow)).ToArray());
        return ReportingIncomeComparisonServiceTests.CreateMovementReader(runs);
    }

    private static LedgerJournalEntryRecord Activity(Fixture fixture, long sequence, decimal amount, LedgerAccount counterpart)
    {
        var record = fixture.NewRecord(fixture.Scope.PeriodId, fixture.Current.Entry.Timestamp.AddDays(sequence), sequence, amount, []);
        var other = record.Entry.Lines[1];
        var line = new LedgerEntry(other.EntryId, other.JournalEntryId, other.Timestamp, counterpart,
            other.Debit, other.Credit, other.Description, other.Dimensions);
        return record with
        {
            Entry = new JournalEntry(other.JournalEntryId, other.Timestamp, other.Description,
                [record.Entry.Lines[0], line], record.Entry.Metadata)
        };
    }

    private static ReportingOutputManifest ControlManifest(Fixture fixture, string runId,
        ImmutableArray<LedgerJournalEntryRecord> journals, IReadOnlyList<Guid>? fx = null, string? restrictedRun = null,
        ImmutableArray<LedgerTaxLotReliefProjection> disposals = default)
    {
        var statement = new LedgerStatementControlDefinition(LedgerStatementControlDefinition.CurrentVersion, AccountingBasisKindDto.Gaap)
        { CashFxRevaluationJournalIds = fx ?? [] };
        var population = fixture.Snapshot with
        {
            Request = fixture.Snapshot.Request with { StatementControl = statement },
            Journals = journals,
            TaxLotReliefProjections = disposals.IsDefault ? [] : disposals,
            DatasetRows = [.. journals.Where(record => record.PeriodId == fixture.Scope.PeriodId)
                .SelectMany(record => record.Entry.Lines).Select(line =>
                    (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
                    {
                        ["journalEntryId"] = line.JournalEntryId.ToString("D"), ["entryId"] = line.EntryId.ToString("D"),
                        ["account"] = line.Account.Name, ["netAmount"] = (line.Debit - line.Credit).ToString(CultureInfo.InvariantCulture)
                    })]
        };
        population = population with { ReportAmounts = ReportAmountBindingBuilder.Build(population) };
        var template = new VersionedReportTemplateIdDto(DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId, 1);
        var manifest = fixture.BuildManifest(population);
        manifest = manifest with
        {
            RunId = runId,
            TemplateId = template.Name,
            ResolvedTemplate = template,
            Readiness = manifest.Readiness! with { ResolvedTemplate = template },
            ImmutableAccessScope = restrictedRun != runId ? manifest.ImmutableAccessScope : manifest.ImmutableAccessScope! with
            {
                Mode = ReportingGovernanceAccessMode.Restricted,
                Principals = [new(ReportingAccessPrincipalKind.Group, "report-reviewers")]
            }
        };
        return manifest with
        {
            CertifiedSnapshot = manifest.CertifiedSnapshot! with { SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest) }
        };
    }
}
