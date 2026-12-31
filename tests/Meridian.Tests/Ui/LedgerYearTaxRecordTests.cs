using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class LedgerYearTaxRecordTests
{
    private static readonly DateOnly Through = new(2026, 12, 29);
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Build_SplitsGainsByHoldingPeriodAndTiesToTheLedger()
    {
        var shortLot = CanonicalOpenLotConsumerTests.DurableLot(1);
        var longLot = HeldSince(CanonicalOpenLotConsumerTests.DurableLot(2), new DateOnly(2024, 3, 1));
        var (shortSale, shortDisposal) = Sale(shortLot, 50m);
        var (longSale, longDisposal) = Sale(longLot, 80m);

        var record = Build([shortSale, longSale], [shortDisposal, longDisposal], Positions(longLot));

        record.Purpose.Should().Contain("not tax advice");
        record.Limits.Should().NotBeEmpty();
        record.Gains.Should().BeEquivalentTo([
            new LedgerYearTaxGainDto("ShortTerm", "350", "300", "50", "0", "50"),
            new LedgerYearTaxGainDto("LongTerm", "380", "300", "80", "0", "80")]);
        record.TieOut.RecordRecognized.Should().Be("130");
        record.TieOut.LedgerRealized.Should().Be("130");
        record.TieOut.Difference.Should().Be("0");
        record.TieOut.Differences.Should().BeEmpty();
        record.Sales.Should().HaveCount(2).And.OnlyContain(sale => sale.InTotals);
        record.OpenLots.Should().ContainSingle().Which.CharacterIfSold.Should().Be("LongTerm");
        Codes(record).Should().NotContain(["ledger-difference", "sale-amounts-missing", "period-open", "period-missing"]);
    }

    [Fact]
    public void Build_LossWithoutPolicyEvidence_CountsInTotalsAndIsFlagged()
    {
        var (sale, disposal) = Sale(CanonicalOpenLotConsumerTests.DurableLot(1), -40m);

        var record = Build([sale], [disposal]);

        record.Gains.Single(gain => gain.Character == "ShortTerm").RecognizedGainOrLoss.Should().Be("-40");
        record.TieOut.Difference.Should().Be("0");
        Codes(record).Should().Contain("sale-not-settled").And.NotContain("sale-amounts-missing");
    }

    [Fact]
    public void Build_SaleThatCannotBeCertified_IsLeftOutAndExplainsTheDifference()
    {
        var (sale, disposal) = Sale(CanonicalOpenLotConsumerTests.DurableLot(1), 50m);

        var record = Build([sale], [disposal with { CanonicalLots = null }]);

        record.Sales.Should().ContainSingle().Which.InTotals.Should().BeFalse();
        record.Gains.Should().OnlyContain(gain => gain.RecognizedGainOrLoss == "0");
        record.TieOut.Difference.Should().Be("-50");
        record.TieOut.Differences.Should().ContainSingle().Which.Reason.Should().Contain("missing an amount");
        Codes(record).Should().Contain(["sale-amounts-missing", "ledger-difference"]);
    }

    [Fact]
    public void Build_RealizedResultWithoutALotSale_IsListedAsADifference()
    {
        var journal = Journal("Manual gain", (LedgerAccounts.Cash, 25m, 0m), (LedgerAccounts.RealizedGain, 0m, 25m));

        var record = Build([journal], []);

        var difference = record.TieOut.Differences.Should().ContainSingle().Which;
        difference.LedgerRealized.Should().Be("25");
        difference.Reason.Should().Contain("without a lot sale");
    }

    [Fact]
    public void Build_GroupsIncomeByTypeWithTheDocumentBehindEachPosting()
    {
        var evidence = new JournalEvidenceReference("statement-7", "evidence://statement-7", "Statement", "custodian", Now, "operator",
            Description: "July statement");
        var dividend = Journal("Dividend", new JournalEntryMetadata(EvidenceReferences: [evidence]),
            (LedgerAccounts.Cash, 85m, 0m), (LedgerAccounts.WithholdingTaxExpenseFor("acct"), 15m, 0m),
            (LedgerAccounts.DividendIncome, 0m, 100m));
        var reversal = Journal("Dividend correction", (LedgerAccounts.DividendIncome, 10m, 0m), (LedgerAccounts.Cash, 0m, 10m));
        var unknown = Journal("Odd income", (LedgerAccounts.Cash, 5m, 0m), (new("Lottery", LedgerAccountType.Revenue), 0m, 5m));

        var record = Build([dividend, reversal, unknown], []);

        var dividends = record.Income.Single(line => line.Type == "Dividends");
        dividends.Amount.Should().Be("90");
        dividends.Postings.Select(posting => posting.Amount).Should().Equal("100", "-10");
        dividends.Postings[0].Documents.Should().ContainSingle().Which.Label.Should().Be("July statement");
        record.Expenses.Should().ContainSingle(line => line.Type == "Tax withheld" && line.Amount == "15");
        record.Income.Should().ContainSingle(line => line.AccountName == "Lottery" && line.Type == "Other income");
        record.Gaps.Single(gap => gap.Code == "document-missing").Count.Should().Be(2);
        Codes(record).Should().Contain("type-unrecognized");
    }

    [Fact]
    public void Build_LeavesOutClosingEntriesAndUnrealizedResults()
    {
        var closing = Journal("Close the year", (LedgerAccounts.DividendIncome, 100m, 0m), (LedgerAccounts.RetainedEarnings, 0m, 100m))
            with
        { PostingKind = LedgerPostingKindDto.ClosingEntry };
        var valuation = Journal("Month-end price", (new("Investments", LedgerAccountType.Asset, "ABC"), 7m, 0m),
            (LedgerAccounts.UnrealizedGain, 0m, 7m));

        var record = Build([closing, valuation], []);

        record.Income.Should().BeEmpty();
        record.TieOut.LedgerRealized.Should().Be("0");
        record.Gaps.Single(gap => gap.Code == "unrealized-excluded").Count.Should().Be(1);
    }

    [Fact]
    public void Build_NamesSelfAttestedJournals()
    {
        var attestation = (AssetAccountingPreparerAttestationDto)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(AssetAccountingPreparerAttestationDto));
        var dividend = Journal("Dividend", new JournalEntryMetadata { PreparerAttestation = attestation },
            (LedgerAccounts.Cash, 100m, 0m), (LedgerAccounts.DividendIncome, 0m, 100m));

        var record = Build([dividend], []);

        record.Income.Single().Postings.Single().SelfAttested.Should().BeTrue();

        // An opening or a statement trade that one person prepared and posted says so in its own words.
        foreach (var (tag, value) in new[]
        {
            (LedgerAccountOpeningMetadata.AttestationTag, LedgerAccountOpeningMetadata.SelfAttested),
            (LedgerStatementTradeMetadata.AttestationTag, LedgerStatementTradeMetadata.SelfAttested),
            (SelfAttestedStep.JournalTag, SelfAttestedStep.JournalTagValue)
        })
        {
            var posted = Journal("Posted", new JournalEntryMetadata(Tags: new Dictionary<string, string> { [tag] = value }),
                (LedgerAccounts.Cash, 5m, 0m), (LedgerAccounts.DividendIncome, 0m, 5m));
            Build([posted], []).Income.Single().Postings.Single().SelfAttested.Should().BeTrue();
        }

        record.Gaps.Single(gap => gap.Code == "self-attested").Message.Should().Contain("not independently reviewed");
    }

    [Fact]
    public void Build_WithoutOpenLotsOrPeriods_SaysSoInsteadOfShowingNone()
    {
        var record = LedgerYearTaxRecordBuilder.Build(Book, 2026, Through, new LedgerReportingSnapshot([], []), [], Now);

        record.OpenLots.Should().BeNull();
        Codes(record).Should().Contain(["open-lots-unavailable", "period-missing"]);
        record.Gaps.Single(gap => gap.Code == "period-missing").Count.Should().Be(363);
    }

    [Fact]
    public void Build_CountsOpenPeriodsAndUncoveredDays()
    {
        var record = LedgerYearTaxRecordBuilder.Build(Book, 2026, new DateOnly(2026, 3, 31), new LedgerReportingSnapshot([], []),
            [Period(1, "HardClosed"), Period(3, "Open")], Now);

        record.Gaps.Single(gap => gap.Code == "period-open").Count.Should().Be(1);
        record.Gaps.Single(gap => gap.Code == "period-missing").Count.Should().Be(28);
    }

    [Fact]
    public async Task Endpoint_ReadsTheWholeYearFromOneSnapshot()
    {
        var lot = CanonicalOpenLotConsumerTests.DurableLot(1);
        var (sale, disposal) = Sale(lot, 50m);
        var store = Store(new LedgerReportingSnapshot([sale], [disposal]) { OpenPositions = Positions(lot) });
        await using var app = await CreateAppAsync(store, UserPermission.ViewLedgerReports);

        var response = await app.GetTestClient().GetAsync($"{Route}/2025");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var record = await response.Content.ReadFromJsonAsync<LedgerYearTaxRecordDto>();
        record!.Year.Should().Be(2025);
        record.Through.Should().Be(new DateOnly(2025, 12, 31));
        await ((ILedgerOpenPositionReportingSnapshotSource)store).Received(1).CaptureOpenPositionReportingSnapshotAsync(
            new LedgerJournalEntryQuery(LedgerBookId: Book.LedgerBookId, EffectiveFrom: new DateOnly(2025, 1, 1),
                EffectiveTo: new DateOnly(2025, 12, 31)), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("/1899")]
    [InlineData("/9000")]
    [InlineData("/2025?through=2024-12-31")]
    [InlineData("/2025?through=2026-01-01")]
    public async Task Endpoint_RefusesDatesOutsideTheYear(string path)
    {
        await using var app = await CreateAppAsync(Store(new LedgerReportingSnapshot([], [])), UserPermission.ViewLedgerReports);

        (await app.GetTestClient().GetAsync(Route + path)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(UserPermission.ViewReporting, "tenant-alpha", HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewLedgerReports, "tenant-beta", HttpStatusCode.NotFound)]
    public async Task Endpoint_DoesNotReadABookTheCallerCannotOpen(UserPermission permission, string tenant, HttpStatusCode expected)
    {
        var store = Store(new LedgerReportingSnapshot([], []));
        await using var app = await CreateAppAsync(store, permission, tenant);

        (await app.GetTestClient().GetAsync($"{Route}/2025")).StatusCode.Should().Be(expected);
        store.ReceivedCalls().Should().BeEmpty();
    }

    private static string Route => $"/api/ledger/books/{Book.LedgerBookId:D}/tax-record";

    private static readonly LedgerBookDto Book = new(CanonicalOpenLotConsumerTests.DurableLot(1).LedgerBookId, "entity-books",
        Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Entity book", "USD", Now, Now);

    private static LedgerYearTaxRecordDto Build(IReadOnlyList<LedgerJournalEntryRecord> journals,
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord> disposals, LedgerReportingOpenPositions? positions = null)
        => LedgerYearTaxRecordBuilder.Build(Book, 2026, Through,
            new LedgerReportingSnapshot(journals, disposals) { OpenPositions = positions ?? Positions() },
            Enumerable.Range(1, 12).Select(month => Period(month, "HardClosed")).ToArray(), Now);

    private static IEnumerable<string> Codes(LedgerYearTaxRecordDto record) => record.Gaps.Select(gap => gap.Code);

    private static LedgerReportingOpenPositions Positions(params LedgerTaxLotRecord[] lots) => new(Through, lots, []);

    private static LedgerAccountingPeriod Period(int month, string status)
    {
        var start = new DateOnly(2026, month, 1);
        return new(Guid.NewGuid(), Book.LedgerBookId, 2026, month, $"2026-{month:D2}", start, start.AddMonths(1).AddDays(-1),
            status, Now, null, 1);
    }

    private static LedgerTaxLotRecord HeldSince(LedgerTaxLotRecord lot, DateOnly acquired)
        => lot with
        {
            AcquiredDate = acquired,
            Acquisition = lot.Acquisition! with
            {
                HoldingPeriodStartDate = acquired,
                Evidence = [lot.Acquisition.Evidence[0] with { EffectiveDate = acquired }]
            }
        };

    private static (LedgerJournalEntryRecord Sale, LedgerTaxLotDisposalHistoryRecord Disposal) Sale(LedgerTaxLotRecord lot, decimal result)
    {
        var entry = CanonicalOpenLotConsumerTests.DisposalJournal(lot, 300m, result);
        return (Record(entry), CanonicalOpenLotConsumerTests.History(lot, entry, lot.ToOpenLot()) with { PolicyRevision = "policy-1" });
    }

    private static LedgerJournalEntryRecord Journal(string description, params (LedgerAccount Account, decimal Debit, decimal Credit)[] lines)
        => Journal(description, new JournalEntryMetadata(), lines);

    private static LedgerJournalEntryRecord Journal(string description, JournalEntryMetadata metadata,
        params (LedgerAccount Account, decimal Debit, decimal Credit)[] lines)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero);
        return Record(new JournalEntry(id, at, description, lines.Select(line =>
            new LedgerEntry(Guid.NewGuid(), id, at, line.Account, line.Debit, line.Credit, description)).ToArray(), metadata));
    }

    private static long _sequence;

    private static LedgerJournalEntryRecord Record(JournalEntry entry)
        => new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, Interlocked.Increment(ref _sequence), entry.Timestamp);

    private static ILedgerJournalStore Store(LedgerReportingSnapshot snapshot)
    {
        var store = Substitute.For<ILedgerJournalStore, ILedgerOpenPositionReportingSnapshotSource>();
        store.ListPeriodsAsync(Book.LedgerBookId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<LedgerAccountingPeriod>>([Period(1, "Open")]));
        ((ILedgerOpenPositionReportingSnapshotSource)store).CaptureOpenPositionReportingSnapshotAsync(
            Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        store.ClearReceivedCalls();
        return store;
    }

    private static async Task<WebApplication> CreateAppAsync(ILedgerJournalStore store, UserPermission permission, string tenant = "tenant-alpha")
    {
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Book);
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(Book.FundProfileId, Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(Book.FundProfileId, "tenant-alpha", "company-alpha"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store).AddSingleton(books).AddSingleton(owners);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "tax-record-reader";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-alpha";
            await next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
