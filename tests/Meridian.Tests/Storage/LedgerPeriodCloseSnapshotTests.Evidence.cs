using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Storage;

public sealed partial class LedgerPeriodCloseSnapshotTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task LockedCapitalReceipt_IsReadableThroughHttpAfterStoreRestart_UntilReopened()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var period = await CreateBookAndPeriodAsync(database);
        var receipt = Entry(period, 4120.55m);
        await database.JournalStore.AppendAsync(new LedgerJournalEntryWrite(receipt.Entry, receipt.AggregateId, period.PeriodId));
        var locked = await database.JournalStore.SaveHardClosedPeriodAsync(
            period with { Status = "HardClosed", ClosedAt = At }, period.Version, Close(period));

        var restarted = database.RestartJournalStore();
        await using var app = await EvidenceApp(locked, restarted);
        using var client = app.GetTestClient();
        var result = await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>(PathFor(locked));
        result!.Journals.Single().JournalEntryId.Should().Be(receipt.Entry.JournalEntryId);
        result.Journals.Single().Lines.Select(line => line.Debit).Should().Contain("4120.55");
        result.ContentHashSha256.Should().Be((await restarted.GetCloseSnapshotAsync(period.PeriodId, locked.Version))!.ContentHashSha256);

        var periodPath = $"/api/ledger/periods/{locked.PeriodId}";
        var current = (await client.GetFromJsonAsync<LedgerJournalEntryDto[]>($"{periodPath}/journal-entries"))!.Single();
        current.JournalEntryId.Should().Be(result.Journals.Single().JournalEntryId);
        current.LedgerBookId.Should().Be(result.LedgerBookId);
        current.PeriodId.Should().Be(result.PeriodId);

        await restarted.SavePeriodAsync(locked with { Status = "Open", ClosedAt = null }, locked.Version);
        (await client.GetAsync(PathFor(locked))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var historical = await client.GetFromJsonAsync<LedgerPeriodCloseSnapshot>($"{periodPath}/close-snapshot?periodVersion={locked.Version}");
        historical!.ContentHashSha256.Should().Be(result.ContentHashSha256);
    }

    [Fact]
    public async Task Review_PagesTheRetainedPopulation_FindsBothLegsAndSeparatesHistory()
    {
        var period = Locked();
        var prior = Entry(period, 10m) with { PeriodId = Guid.NewGuid(), GlobalSequence = 0 };
        var entries = Enumerable.Range(1, 21).Select(index =>
            Entry(period, 9007199254740993.123456789m) with { GlobalSequence = index }).ToArray();
        var snapshot = LedgerPeriodCloseSnapshot.Capture(period, Close(period), [prior, .. entries]);
        var store = Store(period, snapshot);
        await using var app = await EvidenceApp(period, store);
        using var client = app.GetTestClient();
        var path = PathFor(period);
        var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("payloadJson");
        var first = (await response.Content.ReadFromJsonAsync<LedgerMonthCloseEvidenceDto>())!;
        first.PeriodCount.Should().Be(21);
        first.HistoryCount.Should().Be(1);
        first.Journals.Should().HaveCount(20);
        first.ClosedBy.Should().Be("synthetic-controller");
        first.PeriodVersion.Should().Be("9007199254740993");
        var last = (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>($"{path}&offset=20"))!;
        last.Journals.Single().JournalEntryId.Should().Be(entries[^1].Entry.JournalEntryId);
        var found = (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>($"{path}&referenceId={entries[^1].SourceEventId}"))!;
        found.MatchingCount.Should().Be(1);
        var journal = found.Journals.Single();
        journal.Lines.Should().HaveCount(2);
        journal.Lines.Single(line => line.Debit == "9007199254740993.123456789").Currency!.FunctionalCurrency.Should().Be("USD");
        journal.Lines.Single(line => line.Credit == "9007199254740993.123456789").Currency!.TransactionCredit.Should().Be("9007199254740993.123456789");
        (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>($"{path}&referenceId={prior.Entry.JournalEntryId}"))!.Journals.Should().BeEmpty();
        (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>($"{path}&history=true"))!.Journals.Single().PeriodId.Should().Be(prior.PeriodId);
        _ = store.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Search_FindsAnOverlappingAdjustmentByJournalSecurityOrLineInstrument_WithoutDroppingTheOtherLeg()
    {
        var period = Locked();
        var securityId = Guid.NewGuid();
        var instrumentId = Guid.NewGuid();
        var adjustment = Entry(period, 125m, securityId, instrumentId) with { PeriodId = Guid.NewGuid() };
        var snapshot = LedgerPeriodCloseSnapshot.Capture(period, Close(period), [adjustment]);
        await using var app = await EvidenceApp(period, Store(period, snapshot));
        using var client = app.GetTestClient();
        foreach (var id in new[] { securityId, instrumentId, adjustment.Entry.Lines.First().EntryId })
        {
            var page = (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>($"{PathFor(period)}&history=true&referenceId={id}"))!;
            page.PeriodCount.Should().Be(0);
            page.HistoryCount.Should().Be(1);
            var journal = page.Journals.Single();
            journal.PeriodId.Should().Be(adjustment.PeriodId);
            journal.AccountingDate.Should().Be(period.EndDate);
            journal.SecurityId.Should().Be(securityId);
            journal.Lines.Should().HaveCount(2);
            journal.Lines.Count(line => line.InstrumentId == instrumentId).Should().Be(1);
        }
    }

    [Fact]
    public async Task Evidence_RetainsTheTradeDateAndOriginalCurrency_OfALateCommission()
    {
        var posted = new DateTimeOffset(2026, 7, 1, 0, 30, 0, TimeSpan.Zero);
        var closed = posted.AddDays(1);
        var period = new LedgerAccountingPeriod(Guid.NewGuid(), Guid.NewGuid(), 2026, 6, "June 2026",
            new(2026, 6, 1), new(2026, 6, 30), "HardClosed", posted.AddDays(-30), closed, 2);
        var id = Guid.NewGuid();
        const string description = "Synthetic commission";
        var journal = new JournalEntry(id, posted, description,
        [
            new LedgerEntry(Guid.NewGuid(), id, posted, LedgerAccounts.CommissionExpense, 125m, 0m, description,
                currency: new LedgerEntryCurrency("EUR", "USD", 100m, 0m, 1.25m)),
            new LedgerEntry(Guid.NewGuid(), id, posted, LedgerAccounts.Cash, 0m, 125m, description,
                currency: new LedgerEntryCurrency("EUR", "USD", 0m, 100m, 1.25m))
        ], new JournalEntryMetadata(EffectiveDate: period.EndDate, Tags: new Dictionary<string, string>
        {
            ["automation.actionOrigin"] = "AuthorizedSystem",
            ["sourceEventType"] = "execution.trade-commission"
        }));
        var entry = new LedgerJournalEntryRecord(journal, Guid.NewGuid(), period.PeriodId, null, null, 1, posted);
        var snapshot = LedgerPeriodCloseSnapshot.Capture(period, Close(period) with { RecordedAt = closed }, [entry]);
        await using var app = await EvidenceApp(period, Store(period, snapshot));
        using var client = app.GetTestClient();
        var page = (await client.GetFromJsonAsync<LedgerMonthCloseEvidenceDto>(PathFor(period)))!;
        var retained = page.Journals.Single();
        retained.AccountingDate.Should().Be(period.EndDate);
        retained.RecordedAt.Should().Be(posted);
        retained.Lines.Single(line => line.Credit == "125").Currency.Should().Be(
            new LockedJournalCurrencyDto("USD", "EUR", "0", "100", "1.25"));
    }

    [Theory]
    [InlineData("permission", HttpStatusCode.Forbidden)]
    [InlineData("anonymous", HttpStatusCode.Unauthorized)]
    [InlineData("api-key", HttpStatusCode.Unauthorized)]
    [InlineData("company", HttpStatusCode.NotFound)]
    [InlineData("tenant", HttpStatusCode.NotFound)]
    [InlineData("period", HttpStatusCode.NotFound)]
    [InlineData("version", HttpStatusCode.Conflict)]
    [InlineData("reopened", HttpStatusCode.Conflict)]
    [InlineData("invalid", HttpStatusCode.BadRequest)]
    [InlineData("missing", HttpStatusCode.NotFound)]
    [InlineData("integrity", HttpStatusCode.Conflict)]
    [InlineData("foreign", HttpStatusCode.Conflict)]
    [InlineData("unsupported", HttpStatusCode.NotImplemented)]
    [InlineData("timeout", HttpStatusCode.ServiceUnavailable)]
    public async Task Evidence_RefusesUnavailableOrUntrustedLocks(string scenario, HttpStatusCode expected)
    {
        var period = Locked();
        var retained = scenario == "foreign" ? period with { LedgerBookId = Guid.NewGuid() } : period;
        var snapshot = LedgerPeriodCloseSnapshot.Capture(retained, Close(retained), [Entry(retained, 100m)]);
        var store = Store(period, scenario switch
        {
            "missing" => null,
            "integrity" => snapshot with { PayloadJson = "{}" },
            _ => snapshot
        });
        if (scenario == "timeout")
            store.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<LedgerAccountingPeriod?>(new TimeoutException("Internal database detail.")));
        if (scenario == "reopened")
            store.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period,
                period with { Status = "Open", Version = period.Version + 1 });
        if (scenario == "period")
            store.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period with { LedgerBookId = Guid.NewGuid() });
        await using var app = await EvidenceApp(period, scenario == "unsupported" ? Substitute.For<ILedgerJournalStore>() : store,
            scenario == "permission" ? UserPermission.ViewReporting : UserPermission.ViewLedgerReports,
            scenario == "tenant" ? "other" : "tenant", scenario == "company" ? "other" : "company",
            anonymous: scenario == "anonymous", apiKey: scenario == "api-key");
        using var client = app.GetTestClient();
        var path = PathFor(scenario == "version" ? period with { Version = 1 } : period);
        var response = await client.GetAsync(scenario == "invalid" ? path + "&offset=-1" : path);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Synthetic capital").And.NotContain("Internal database detail");
        if (scenario is "permission" or "anonymous" or "api-key" or "company" or "tenant" or "period" or "version" or "invalid")
            _ = ((IAtomicLedgerPeriodCloseStore)store).DidNotReceiveWithAnyArgs().GetCloseSnapshotAsync(default);
    }

    private static LedgerAccountingPeriod Locked() =>
        Period(Guid.NewGuid()) with { Status = "HardClosed", Version = 9007199254740993L, ClosedAt = At };

    private static string PathFor(LedgerAccountingPeriod period) =>
        $"/api/ledger/books/{period.LedgerBookId}/periods/{period.PeriodId}/month-close/evidence?periodVersion={period.Version}";

    private static ILedgerJournalStore Store(LedgerAccountingPeriod period, LedgerPeriodCloseSnapshot? snapshot)
    {
        var store = Substitute.For<ILedgerJournalStore, IAtomicLedgerPeriodCloseStore>();
        store.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period);
        ((IAtomicLedgerPeriodCloseStore)store).GetCloseSnapshotAsync(period.PeriodId, period.Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        return store;
    }

    private static async Task<WebApplication> EvidenceApp(LedgerAccountingPeriod period, ILedgerJournalStore store,
        UserPermission permission = UserPermission.ViewLedgerReports, string tenant = "tenant", string company = "company",
        bool anonymous = false, bool apiKey = false)
    {
        var book = new LedgerBookDto(period.LedgerBookId!.Value, "synthetic-snapshot", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Synthetic snapshot book", "USD", At, At);
        ILedgerBookService books;
        if (store is PostgresLedgerJournalStore postgres)
            books = new PostgresLedgerBookService(postgres);
        else
        {
            books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        }
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(book.FundProfileId, "tenant", "company"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(books).AddSingleton(owners).AddSingleton(store);
        var app = builder.Build();
        app.Use((context, next) =>
        {
            if (anonymous)
                context.Items[LoginSessionMiddleware.AnonymousPrincipalKey] = true;
            if (apiKey)
                context.Items[ApiKeyMiddleware.ApiKeyPrincipalKey] = true;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-reviewer";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            return next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
