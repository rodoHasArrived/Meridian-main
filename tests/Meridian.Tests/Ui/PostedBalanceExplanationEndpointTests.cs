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

/// <summary>Complete HTTP workflow over synthetic immutable postings; no live source or database.</summary>
public sealed class PostedBalanceExplanationEndpointTests
{
    [Fact]
    public async Task ExplainSelectedCashBalance_ReconcilesIndependentScenarioAndNeverWrites()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var comparison = await fixture.ReadAsync(fixture.Path);
        var cash = Cash(comparison.RootElement);
        Amount(cash, "priorBalance").Should().Be(100_000m);
        Amount(cash, "currentBalance").Should().Be(72_700m);

        using var response = await fixture.Client.GetAsync(fixture.ExplanationPath(comparison.RootElement));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var explanation = result.RootElement.GetProperty("explanation");

        // Independent pencil-and-paper expectations: 100,000 + 2,500 + 40,000 - 70,000 - 150 + 350.
        Amount(explanation, "priorBalance").Should().Be(100_000m);
        Amount(explanation, "currentBalance").Should().Be(72_700m);
        Amount(explanation, "change").Should().Be(-27_300m);
        Amount(explanation, "classifiedChange").Should().Be(-27_650m);
        Amount(explanation, "unclassifiedChange").Should().Be(350m);
        Amount(explanation, "reconciliationResidual").Should().Be(0m);
        explanation.GetProperty("status").GetString().Should().Be("Incomplete");
        explanation.GetProperty("arithmeticReconciled").GetBoolean().Should().BeTrue();
        explanation.GetProperty("evidenceVerification").GetString().Should().Be("NotPerformed");
        explanation.GetProperty("unclassifiedEntryCount").GetInt32().Should().Be(1);
        explanation.GetProperty("missingEvidenceCount").GetInt32().Should().Be(1);
        explanation.GetProperty("populationHash").GetString().Should().Be(comparison.RootElement.GetProperty("populationHash").GetString());
        explanation.GetProperty("entries").GetArrayLength().Should().Be(5, "the inherited opening posting cancels exactly once");
        var sale = explanation.GetProperty("entries").EnumerateArray().Single(entry => entry.GetProperty("activityType").GetString() == "SecuritySold");
        sale.GetProperty("sourceEventId").GetString().Should().Be(Fixture.Id(103).ToString());
        sale.GetProperty("evidenceReferences").GetArrayLength().Should().Be(1);
        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task RepeatingSameScopedRequest_RetainsExactExplanationAndSourceFingerprints()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var comparison = await fixture.ReadAsync(fixture.Path);
        var path = fixture.ExplanationPath(comparison.RootElement);
        using var first = await fixture.ReadAsync(path);
        using var second = await fixture.ReadAsync(path);
        first.RootElement.GetProperty("explanation").GetRawText()
            .Should().Be(second.RootElement.GetProperty("explanation").GetRawText());
        fixture.Records.Reverse();
        using var reordered = await fixture.ReadAsync(path);
        reordered.RootElement.GetProperty("explanation").GetRawText()
            .Should().Be(first.RootElement.GetProperty("explanation").GetRawText());
        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task SourceChangesAfterComparison_RefusesAnExplanationForPreviouslyDisplayedTotals()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var comparison = await fixture.ReadAsync(fixture.Path);
        fixture.Records.Add(Fixture.Record(7, fixture.Current, 25m, "CashReceipt"));
        using var changed = await fixture.ReadAsync(fixture.ExplanationPath(comparison.RootElement));
        var explanation = changed.RootElement.GetProperty("explanation");
        explanation.GetProperty("status").GetString().Should().Be("StalePopulation");
        explanation.GetProperty("currentBalance").ValueKind.Should().Be(JsonValueKind.Null);
        explanation.GetProperty("entries").GetArrayLength().Should().Be(0);
        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task PostingLearnedAfterCutoff_DoesNotEnterTheExplanation()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Records.Add(Fixture.Record(7, fixture.Current, 9_999m, "CashReceipt") with { CreatedAt = Fixture.Cutoff.AddDays(1) });
        using var comparison = await fixture.ReadAsync(fixture.Path);
        using var result = await fixture.ReadAsync(fixture.ExplanationPath(comparison.RootElement));
        Amount(result.RootElement.GetProperty("explanation"), "currentBalance").Should().Be(72_700m);
        result.RootElement.GetProperty("explanation").GetProperty("entries").EnumerateArray()
            .Should().NotContain(entry => entry.GetProperty("journalEntryId").GetString() == Fixture.Id(7).ToString());
    }

    [Theory]
    [InlineData("retained", 0)]
    [InlineData("reviewed", 0)]
    [InlineData("retained", 1)]
    [InlineData("reviewed", 1)]
    public async Task CloseInvestigation_EvidenceKnowledgeBoundary_RejectsLaterSupportWithoutHidingPostedBalances(
        string dateKind, int ticksAfterCutoff)
    {
        await using var fixture = await Fixture.CreateAsync();
        var original = fixture.Records[1];
        var boundary = Fixture.Cutoff.AddTicks(ticksAfterCutoff);
        var references = original.Entry.Metadata.EvidenceReferences.Select(reference => dateKind == "retained"
            ? reference with { RetainedAtUtc = boundary }
            : reference with { ReviewedAtUtc = boundary, ReviewedBy = "synthetic-reviewer", ReviewStatus = "Reviewed" }).ToArray();
        fixture.Records[1] = original with
        {
            Entry = new JournalEntry(original.Entry.JournalEntryId,
            original.Entry.Timestamp, original.Entry.Description, original.Entry.Lines,
            original.Entry.Metadata with { EvidenceReferences = references })
        };

        using var comparison = await fixture.ReadAsync(fixture.Path);
        using var result = await fixture.ReadAsync(fixture.ExplanationPath(comparison.RootElement));
        result.RootElement.GetProperty("status").GetString().Should().Be("Ready");
        Amount(Cash(result.RootElement), "currentBalance").Should().Be(72_700m);
        var explanation = result.RootElement.GetProperty("explanation");
        if (ticksAfterCutoff == 0)
        {
            explanation.GetProperty("status").GetString().Should().Be("Incomplete", "the separate unclassified receipt remains visible");
            Amount(explanation, "currentBalance").Should().Be(72_700m);
            explanation.GetProperty("evidenceVerification").GetString().Should().Be("NotPerformed");
        }
        else
        {
            explanation.GetProperty("status").GetString().Should().Be("Unavailable");
            explanation.GetProperty("reason").GetString().Should().Contain("knowledge cutoff");
            explanation.GetProperty("currentBalance").ValueKind.Should().Be(JsonValueKind.Null);
            explanation.GetProperty("entries").GetArrayLength().Should().Be(0);
        }
        fixture.AssertReadOnly();
    }

    [Theory]
    [InlineData("cash", true)]
    [InlineData("journal", true)]
    [InlineData("revenue-sibling", false)]
    [InlineData("foreign-fund", false)]
    [InlineData("foreign-book", false)]
    [InlineData("foreign-period", false)]
    [InlineData("wrong-side", false)]
    [InlineData("missing-subject", false)]
    public async Task CloseInvestigation_AmountBoundEvidence_StaysWithItsExactPosting(string supportScope, bool applies)
    {
        await using var fixture = await Fixture.CreateAsync();
        var original = fixture.Records[1]; // Coupon: Dr Cash 2,500 / Cr Interest income 2,500.
        // Literal expected identity is constructed independently of the production scope helper.
        var fund = supportScope == "foreign-fund" ? "another-fund" : "synthetic-portfolio";
        var book = Fixture.Id(supportScope == "foreign-book" ? 999 : 20);
        var period = supportScope == "foreign-period" ? Fixture.Id(998) : fixture.Current.PeriodId;
        var line = Fixture.Id(supportScope == "revenue-sibling" ? 2002 : 1002);
        var side = supportScope is "revenue-sibling" or "wrong-side" ? "credit" : "debit";
        var subject = $"{fund}:{book:D}:{period:D}:{Fixture.Id(2):D}:{line:D}:{side}";
        var references = original.Entry.Metadata.EvidenceReferences.Select(reference => reference with
        {
            SubjectType = supportScope == "journal" ? null : "ledger-amount",
            SubjectId = supportScope is "journal" or "missing-subject" ? null : subject
        }).ToArray();
        fixture.Records[1] = original with
        {
            Entry = new JournalEntry(original.Entry.JournalEntryId,
            original.Entry.Timestamp, original.Entry.Description, original.Entry.Lines,
            original.Entry.Metadata with { EvidenceReferences = references })
        };

        using var comparison = await fixture.ReadAsync(fixture.Path);
        using var result = await fixture.ReadAsync(fixture.ExplanationPath(comparison.RootElement));
        var explanation = result.RootElement.GetProperty("explanation");
        Amount(explanation, "currentBalance").Should().Be(72_700m);
        explanation.GetProperty("missingEvidenceCount").GetInt32().Should().Be(applies ? 1 : 2);
        explanation.GetProperty("evidenceVerification").GetString().Should().Be("NotPerformed");
        var coupon = explanation.GetProperty("entries").EnumerateArray()
            .Single(entry => entry.GetProperty("activityType").GetString() == "CouponReceived");
        coupon.GetProperty("evidenceReferences").GetArrayLength().Should().Be(applies ? 1 : 0);
        fixture.AssertReadOnly();
    }

    [Theory]
    [InlineData(null, "company", true)]
    [InlineData("tenant", null, true)]
    [InlineData("tenant", "company", false)]
    public async Task MissingScopeOrPermission_IsRefusedBeforeReadingFinancialPopulation(string? tenant, string? company, bool canRead)
    {
        await using var fixture = await Fixture.CreateAsync(tenant, company, canRead);
        using var response = await fixture.Client.GetAsync(fixture.Path + "&explainAccountKey=" + new string('a', 64) + "&expectedPopulationHash=" + new string('b', 64));
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = fixture.Journals.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task ForeignBookOwner_IsRefusedEvenWithGeneralLedgerReadPermission()
    {
        await using var fixture = await Fixture.CreateAsync(ownerTenant: "another-tenant");
        using var response = await fixture.Client.GetAsync(fixture.Path);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _ = fixture.Journals.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("&explainAccountKey=abc")]
    [InlineData("&expectedPopulationHash=abc")]
    [InlineData("&explainAccountKey=abc&expectedPopulationHash=def")]
    [InlineData("&shareClassId=unrecognized-scope")]
    public async Task IncompleteOrUnsupportedExplanationQuery_IsRejected(string suffix)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var response = await fixture.Client.GetAsync(fixture.Path + suffix);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fixture.AssertReadOnly();
    }

    [Fact]
    public async Task UnknownAccountKey_CannotSubstituteAnotherAccount()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var comparison = await fixture.ReadAsync(fixture.Path);
        var path = fixture.Path + "&explainAccountKey=" + new string('0', 64)
            + "&expectedPopulationHash=" + comparison.RootElement.GetProperty("populationHash").GetString();
        using var result = await fixture.ReadAsync(path);
        var explanation = result.RootElement.GetProperty("explanation");
        explanation.GetProperty("status").GetString().Should().Be("Unavailable");
        explanation.GetProperty("entries").GetArrayLength().Should().Be(0);
        explanation.GetProperty("currentBalance").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static JsonElement Cash(JsonElement comparison)
        => comparison.GetProperty("lines").EnumerateArray().Single(line => line.GetProperty("accountName").GetString() == "Cash");

    private static decimal Amount(JsonElement element, string property)
    {
        var amount = element.GetProperty(property);
        amount.ValueKind.Should().Be(JsonValueKind.String, "financial amounts must retain exact decimal wire values");
        return decimal.Parse(amount.GetString()!, CultureInfo.InvariantCulture);
    }

    private sealed class Fixture(WebApplication app, ILedgerJournalStore journals, LedgerBookDto book,
        LedgerAccountingPeriod current, List<LedgerJournalEntryRecord> records) : IAsyncDisposable
    {
        public static readonly DateTimeOffset Cutoff = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        public HttpClient Client { get; } = app.GetTestClient();
        public ILedgerJournalStore Journals => journals;
        public LedgerAccountingPeriod Current => current;
        public List<LedgerJournalEntryRecord> Records => records;
        public string Path => $"/api/ledger/books/{book.LedgerBookId:D}/periods/{current.PeriodId:D}/comparison?measure=ClosingBalances&asOf={Uri.EscapeDataString(Cutoff.ToString("O"))}";

        public string ExplanationPath(JsonElement comparison) => Path
            + "&explainAccountKey=" + Cash(comparison).GetProperty("accountKey").GetString()
            + "&expectedPopulationHash=" + comparison.GetProperty("populationHash").GetString();

        public async Task<JsonDocument> ReadAsync(string path)
        {
            using var response = await Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return JsonDocument.Parse(body);
        }

        public void AssertReadOnly()
            => journals.ReceivedCalls().Select(call => call.GetMethodInfo().Name)
                .Should().OnlyContain(name => name == "GetPeriodAsync" || name == "ListPeriodsAsync" || name == "QueryAsync");

        public static async Task<Fixture> CreateAsync(string? tenant = "tenant", string? company = "company",
            bool canRead = true, string ownerTenant = "tenant")
        {
            var book = new LedgerBookDto(Id(20), "synthetic-portfolio", Id(21), FundStructureNodeKindDto.Account,
                "Synthetic cash investigation", "USD", Cutoff.AddMonths(-3), Cutoff.AddMonths(-3));
            var prior = new LedgerAccountingPeriod(Id(22), book.LedgerBookId, 2026, 1, "2026-P01",
                new(2026, 1, 1), new(2026, 1, 31), "HardClosed", Cutoff.AddMonths(-2), Cutoff.AddMonths(-1), 1);
            var current = new LedgerAccountingPeriod(Id(23), book.LedgerBookId, 2026, 2, "2026-P02",
                new(2026, 2, 1), new(2026, 2, 28), "HardClosed", Cutoff.AddMonths(-1), Cutoff, 1);
            var records = new List<LedgerJournalEntryRecord>
            {
                Record(1, prior, 100_000m, "OpeningBalance"),
                Record(2, current, 2_500m, "CouponReceived"),
                Record(3, current, 40_000m, "SecuritySold"),
                Record(4, current, -70_000m, "SecurityPurchased"),
                Record(5, current, -150m, "CustodyFee"),
                Record(6, current, 350m, null)
            };
            var journals = Substitute.For<ILedgerJournalStore>();
            journals.GetPeriodAsync(prior.PeriodId, Arg.Any<CancellationToken>()).Returns(prior);
            journals.GetPeriodAsync(current.PeriodId, Arg.Any<CancellationToken>()).Returns(current);
            journals.ListPeriodsAsync(book.LedgerBookId, null, null, null, Arg.Any<CancellationToken>()).Returns([prior, current]);
            journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(call => records.Where(record => call.Arg<LedgerJournalEntryQuery>().PeriodId is not { } id || record.PeriodId == id).ToArray());
            var books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
            books.GetBookAsOfAsync(book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(book);
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(book.FundProfileId, ownerTenant, "company"));
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(journals);
            builder.Services.AddSingleton(books);
            builder.Services.AddSingleton(tenancy);
            builder.Services.AddRateLimiter(options => options.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
                _ => RateLimitPartition.GetNoLimiter("synthetic-balance-explanation")));
            var app = builder.Build();
            app.Use((context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-accountant";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = canRead ? UserPermission.ViewLedgerReports : UserPermission.None;
                if (tenant is not null)
                    context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
                if (company is not null)
                    context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
                return next();
            });
            app.UseRouting();
            app.UseRateLimiter();
            app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
            await app.StartAsync();
            return new(app, journals, book, current, records);
        }

        public static Guid Id(int value) => Guid.Parse($"10000000-0000-0000-0000-{value:D12}");

        public static LedgerJournalEntryRecord Record(int sequence, LedgerAccountingPeriod period, decimal cashChange, string? activity)
        {
            var journalId = Id(sequence);
            var timestamp = new DateTimeOffset(period.StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(sequence);
            var amount = Math.Abs(cashChange);
            var description = "Synthetic " + (activity ?? "unclassified cash adjustment");
            var debit = cashChange > 0 ? amount : 0m;
            var credit = cashChange < 0 ? amount : 0m;
            var counterpart = activity switch
            {
                "OpeningBalance" => new LedgerAccount("Opening equity", LedgerAccountType.Equity),
                "CouponReceived" => new LedgerAccount("Interest income", LedgerAccountType.Revenue),
                "SecuritySold" => new LedgerAccount("Securities", LedgerAccountType.Asset, "SYN-A", "synthetic-custody", Id(501)),
                "SecurityPurchased" => new LedgerAccount("Securities", LedgerAccountType.Asset, "SYN-B", "synthetic-custody", Id(502)),
                "CustodyFee" => new LedgerAccount("Custody expense", LedgerAccountType.Expense),
                _ => new LedgerAccount("Unresolved receipts", LedgerAccountType.Liability)
            };
            var metadata = new JournalEntryMetadata(ActivityType: activity, EffectiveDate: DateOnly.FromDateTime(timestamp.UtcDateTime),
                FinancialAccountId: "synthetic-custody", EvidenceReferences: activity is null ? [] :
                [new("synthetic-evidence-" + sequence, "evidence://synthetic/" + sequence, "SyntheticStatement", "SyntheticCustodian",
                    timestamp, "synthetic-preparer", ContentHash: new string('a', 64), ReviewStatus: "Unreviewed")]);
            var entry = new JournalEntry(journalId, timestamp, description,
                [new LedgerEntry(Id(1_000 + sequence), journalId, timestamp, new("Cash", LedgerAccountType.Asset, FinancialAccountId: "synthetic-custody"),
                    debit, credit, description, currency: new("USD", "USD", debit, credit, 1m)),
                 new LedgerEntry(Id(2_000 + sequence), journalId, timestamp, counterpart,
                    credit, debit, description, currency: new("USD", "USD", credit, debit, 1m))], metadata);
            return new(entry, Id(21), period.PeriodId, null, null, sequence, timestamp,
                SourceEventId: Id(100 + sequence));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
