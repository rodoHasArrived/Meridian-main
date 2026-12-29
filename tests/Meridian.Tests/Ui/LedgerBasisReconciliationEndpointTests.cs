using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// HTTP fixtures for the cross-basis reconciliation endpoint over synthetic retained postings. The
/// two book "policies" are hypothetical treatments that separate the books; they do not state what
/// GAAP, a statutory framework or a tax code requires. No database and no write path is involved.
/// </summary>
public sealed class LedgerBasisReconciliationEndpointTests
{
    // Fixture B over HTTP — Book A carries the investment at 100, Book B measures it at 110.
    [Fact]
    public async Task DistinctMeasurementBases_ReturnExactScopedDifferenceAndStatementBridge()
    {
        await using var fixture = await Fixture.CreateAsync();

        using var response = await fixture.Client.GetAsync(fixture.Path());
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        root.GetProperty("status").GetString().Should().Be("Explained");
        root.GetProperty("functionalCurrency").GetString().Should().Be("USD");
        root.GetProperty("primary").GetProperty("ledgerBookId").GetGuid().Should().Be(fixture.BookA.LedgerBookId);
        root.GetProperty("primary").GetProperty("accountingBasis").GetString().Should().Be("Primary");
        root.GetProperty("comparison").GetProperty("ledgerBookId").GetGuid().Should().Be(fixture.BookB.LedgerBookId);
        root.GetProperty("comparison").GetProperty("accountingBasis").GetString().Should().Be("Gaap");
        root.GetProperty("contentHash").GetString().Should().MatchRegex("^[a-f0-9]{64}$");

        var investments = root.GetProperty("lines").EnumerateArray()
            .Single(line => line.GetProperty("accountName").GetString() == Fixture.Investments.Name);
        investments.GetProperty("primaryBalance").GetString().Should().Be("100", "amounts travel as exact decimal text");
        Amount(investments, "comparisonBalance").Should().Be(110m);
        Amount(investments, "difference").Should().Be(10m);
        Amount(investments, "unexplainedResidual").Should().Be(0m);

        var assets = root.GetProperty("bridge").EnumerateArray()
            .Single(section => section.GetProperty("section").GetString() == "Assets");
        Amount(assets, "primaryTotal").Should().Be(0m, "the purchase moves 100 from cash into investments");
        Amount(assets, "recognitionOrTiming").Should().Be(10m);
        Amount(assets, "comparisonTotal").Should().Be(10m);
        Amount(assets, "difference").Should().Be(10m);

        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task RepeatedRequest_ReproducesTheSameContentHash()
    {
        await using var fixture = await Fixture.CreateAsync();

        var first = await fixture.ContentHashAsync();
        fixture.ReverseRecords();
        var second = await fixture.ContentHashAsync();

        second.Should().Be(first, "the result is reproducible from the same retained population");
    }

    [Fact]
    public async Task ComparisonBookOwnedByAnotherTenant_IsForbidden()
    {
        await using var fixture = await Fixture.CreateAsync(comparisonOwnerTenant: "other-tenant");

        using var response = await fixture.Client.GetAsync(fixture.Path());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.AssertNoJournalRead();
    }

    [Fact]
    public async Task UnknownComparisonBook_IsForbiddenWithoutRevealingWhetherItExists()
    {
        await using var fixture = await Fixture.CreateAsync();

        using var response = await fixture.Client.GetAsync(fixture.Path(comparison: Fixture.Id(999)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.AssertNoJournalRead();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrSameComparisonBook_IsRejected(bool sameBook)
    {
        await using var fixture = await Fixture.CreateAsync();
        var path = sameBook
            ? fixture.Path(comparison: fixture.BookA.LedgerBookId)
            : $"/api/ledger/books/{fixture.BookA.LedgerBookId:D}/basis-reconciliation";

        using var response = await fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fixture.AssertNoJournalRead();
    }

    [Fact]
    public async Task OperatorWithoutLedgerReadPermission_IsForbidden()
    {
        await using var fixture = await Fixture.CreateAsync(canRead: false);

        using var response = await fixture.Client.GetAsync(fixture.Path());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fixture.AssertNoJournalRead();
    }

    [Fact]
    public async Task BooksInDifferentFunctionalCurrencies_AreIncompatibleWithNoAmountsOrBridge()
    {
        await using var fixture = await Fixture.CreateAsync(comparisonCurrency: "EUR");

        using var response = await fixture.Client.GetAsync(fixture.Path());
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);

        document.RootElement.GetProperty("status").GetString().Should().Be("Incompatible");
        document.RootElement.GetProperty("lines").GetArrayLength().Should().Be(0);
        document.RootElement.GetProperty("bridge").GetArrayLength().Should().Be(0);
        document.RootElement.GetProperty("contentHash").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static decimal Amount(JsonElement element, string property)
        => decimal.Parse(element.GetProperty(property).GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);

    private sealed class Fixture(WebApplication app, ILedgerJournalStore journals, LedgerBookRecord bookA, LedgerBookRecord bookB,
        List<LedgerJournalEntryRecord> records) : IAsyncDisposable
    {
        public static readonly LedgerAccount Investments = new("Assets:Investments", LedgerAccountType.Asset);
        private static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);
        private static readonly LedgerAccount UnrealizedGain = new("Revenue:UnrealizedGain", LedgerAccountType.Revenue);
        private static readonly DateTimeOffset Trade = new(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset Mark = new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset AsOf = new(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);

        public HttpClient Client { get; } = app.GetTestClient();
        public LedgerBookRecord BookA => bookA;
        public LedgerBookRecord BookB => bookB;

        public string Path(Guid? comparison = null)
            => $"/api/ledger/books/{bookA.LedgerBookId:D}/basis-reconciliation?comparisonBookId={(comparison ?? bookB.LedgerBookId):D}&asOf={Uri.EscapeDataString(AsOf.ToString("O", CultureInfo.InvariantCulture))}";

        public async Task<string> ContentHashAsync()
        {
            using var response = await Client.GetAsync(Path());
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("contentHash").GetString()!;
        }

        public void ReverseRecords() => records.Reverse();

        public void AssertReadOnly()
            => journals.ReceivedCalls().Select(call => call.GetMethodInfo().Name)
                .Should().OnlyContain(name => name == "GetLedgerBookAsync" || name == "ListPeriodsAsync" || name == "QueryAsync");

        public void AssertNoJournalRead()
            => journals.ReceivedCalls().Select(call => call.GetMethodInfo().Name).Should().NotContain("QueryAsync");

        public static async Task<Fixture> CreateAsync(bool canRead = true, string comparisonOwnerTenant = "tenant",
            string comparisonCurrency = "USD")
        {
            var bookA = BookRecord(Id(1), "synthetic-multibook-fund", AccountingBasisKindDto.Primary, "USD");
            var bookB = BookRecord(Id(2), comparisonOwnerTenant == "tenant" ? "synthetic-multibook-fund" : "foreign-fund",
                AccountingBasisKindDto.Gaap, comparisonCurrency);
            var periodA = Period(Id(11), bookA.LedgerBookId);
            var periodB = Period(Id(12), bookB.LedgerBookId);
            var purchase = Id(21);
            var remeasurement = Id(22);
            var records = new List<LedgerJournalEntryRecord>
            {
                Posting(Id(31), bookA, periodA, Trade, purchase, (Investments, 100m), (Cash, -100m)),
                Posting(Id(32), bookB, periodB, Trade, purchase, (Investments, 100m), (Cash, -100m)),
                Posting(Id(33), bookB, periodB, Mark, remeasurement, (Investments, 10m), (UnrealizedGain, -10m))
            };

            var journals = Substitute.For<ILedgerJournalStore>();
            journals.GetLedgerBookAsync(bookA.LedgerBookId, Arg.Any<CancellationToken>()).Returns(bookA);
            journals.GetLedgerBookAsync(bookB.LedgerBookId, Arg.Any<CancellationToken>()).Returns(bookB);
            journals.ListPeriodsAsync(bookA.LedgerBookId, null, null, null, Arg.Any<CancellationToken>()).Returns([periodA]);
            journals.ListPeriodsAsync(bookB.LedgerBookId, null, null, null, Arg.Any<CancellationToken>()).Returns([periodB]);
            journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(call => records.Where(record => record.AggregateId == call.Arg<LedgerJournalEntryQuery>().LedgerBookId).ToArray());

            var books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(bookA.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Dto(bookA));
            books.GetBookAsync(bookB.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Dto(bookB));
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync(bookA.FundProfileId, Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(bookA.FundProfileId, "tenant", "company"));
            if (bookB.FundProfileId != bookA.FundProfileId)
            {
                tenancy.ResolveAsync(bookB.FundProfileId, Arg.Any<CancellationToken>())
                    .Returns(new FundProfileOwnership(bookB.FundProfileId, comparisonOwnerTenant, "company"));
            }

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(journals);
            builder.Services.AddSingleton(books);
            builder.Services.AddSingleton(tenancy);
            builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
                _ => RateLimitPartition.GetNoLimiter("synthetic-basis-reconciliation")));
            var app = builder.Build();
            app.Use((context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-controller";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = canRead ? UserPermission.ViewLedgerReports : UserPermission.None;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
                return next();
            });
            app.UseRouting();
            app.UseRateLimiter();
            app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
            await app.StartAsync();
            return new(app, journals, bookA, bookB, records);
        }

        public static Guid Id(int value) => Guid.Parse($"20000000-0000-0000-0000-{value:D12}");

        private static LedgerBookRecord BookRecord(Guid id, string fundProfileId, AccountingBasisKindDto basis, string currency)
            => new(id, fundProfileId, Id(100), FundStructureNodeKindDto.Entity, $"Synthetic {basis} book", currency,
                Trade.AddMonths(-1), Trade.AddMonths(-1), AccountingBasis: basis,
                AccountingPolicyId: "synthetic-policy", AccountingPolicyVersion: "v1");

        private static LedgerBookDto Dto(LedgerBookRecord book)
            => new(book.LedgerBookId, book.FundProfileId, book.FundStructureNodeId, book.FundStructureNodeKind,
                book.DisplayName, book.BaseCurrency, book.CreatedAt, book.UpdatedAt, AccountingBasis: book.AccountingBasis,
                AccountingPolicyId: book.AccountingPolicyId, AccountingPolicyVersion: book.AccountingPolicyVersion);

        private static LedgerAccountingPeriod Period(Guid id, Guid bookId)
            => new(id, bookId, 2026, 6, "2026-P06", new(2026, 6, 1), new(2026, 6, 30), "Open", Trade.AddDays(-9), null, 1);

        /// <summary>Positive amounts debit the account; negative amounts credit it.</summary>
        private static LedgerJournalEntryRecord Posting(Guid id, LedgerBookRecord book, LedgerAccountingPeriod period,
            DateTimeOffset at, Guid sourceEvent, params (LedgerAccount Account, decimal Amount)[] lines)
        {
            const string description = "Synthetic multi-book posting";
            var journal = new JournalEntry(id, at, description,
                lines.Select((line, index) => new LedgerEntry(Guid.Parse($"30000000-0000-0000-{index:D4}-{id.ToString("N")[20..]}"), id, at,
                    line.Account, line.Amount > 0m ? line.Amount : 0m, line.Amount < 0m ? -line.Amount : 0m, description)).ToArray(),
                new JournalEntryMetadata());
            return new LedgerJournalEntryRecord(journal, book.LedgerBookId, period.PeriodId, null, null, 1, at,
                book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion, SourceEventId: sourceEvent);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
