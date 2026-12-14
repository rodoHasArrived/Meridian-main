using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

/// <summary>
/// The overview endpoint, and its authorization parity with each source endpoint. Every principal
/// fixture calls the source route and the overview through one host; the overview section state
/// must match the source's outcome for the same caller and book.
/// </summary>
public sealed class IntercompanyAgreementOverviewEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly DateOnly AsOf = new(2026, 11, 30);

    [Fact]
    public async Task Overview_Returns404_WhenAgreementNotVisible_WithoutListingBooks()
    {
        var fixture = new Fixture();
        fixture.Agreements.GetAsync(Arg.Any<IntercompanyAgreementCallContext>(), fixture.AgreementId,
            Arg.Any<DateOnly?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns((IntercompanyAgreementDetailDto?)null);
        await using var app = await fixture.CreateAppAsync(Principal.Admin);

        var response = await app.GetTestClient().GetAsync(fixture.OverviewUrl());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await fixture.Ledger.DidNotReceive().ListLedgerBooksAsync(Arg.Any<string?>(), Arg.Any<Guid?>(),
            Arg.Any<FundStructureNodeKindDto?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Overview_OmitsBooksNotHeldByTenant()
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(Principal.Admin);

        var overview = await GetOverviewAsync(app, fixture.OverviewUrl());

        overview.Books.Select(b => b.LedgerBookId).Should().BeEquivalentTo([fixture.BookA.LedgerBookId, fixture.BookB.LedgerBookId]);
        overview.Books.Should().NotContain(b => b.LedgerBookId == fixture.ForeignBook.LedgerBookId);
        overview.BooksTruncated.Should().BeFalse();
        overview.Header.AgreementId.Should().Be(fixture.AgreementId);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("unrelated")]
    public async Task Overview_Returns404_ForBookOutsideTheAgreementOrTenant(string kind)
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(Principal.Admin);
        var bookId = kind == "foreign" ? fixture.ForeignBook.LedgerBookId : Guid.NewGuid();

        var response = await app.GetTestClient().GetAsync(fixture.OverviewUrl($"&ledgerBookId={bookId}"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("&knownAtUtc=2026-11-01T00:00:00Z")]
    [InlineData("&itemLimit=0")]
    [InlineData("&itemLimit=101")]
    public async Task Overview_RejectsUnsupportedQueries(string query)
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(Principal.Admin);

        var response = await app.GetTestClient().GetAsync(fixture.OverviewUrl(query));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Overview_SectionUnavailable_DoesNotFailOtherSections()
    {
        var fixture = new Fixture();
        fixture.Proposals.ListAsync("tenant-a", fixture.BookA.LedgerBookId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new Npgsql.NpgsqlException("synthetic outage"));
        await using var app = await fixture.CreateAppAsync(Principal.Admin);

        var overview = await GetOverviewAsync(app, fixture.OverviewUrl($"&ledgerBookId={fixture.BookA.LedgerBookId}"));

        var book = overview.Books.Single();
        book.Proposals.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Unavailable);
        book.WorkItems.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Available);
        book.WorkItems.Items.Should().ContainSingle().Which.AgreementId.Should().Be(fixture.AgreementId);
        overview.Diagnostics.Should().ContainSingle(d => d.StartsWith("Proposals", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Overview_BoundsBooks_AndReportsTruncation()
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(Principal.Admin,
            services => services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new IntercompanyAgreementOverviewOptions { MaxBooks = 1 })));

        var overview = await GetOverviewAsync(app, fixture.OverviewUrl());

        overview.Books.Should().ContainSingle();
        overview.BooksTruncated.Should().BeTrue();
    }

    [Fact]
    public async Task Overview_TimeLimit_MarksPendingSectionsUnavailable()
    {
        var fixture = new Fixture();
        fixture.Proposals.ListAsync("tenant-a", fixture.BookA.LedgerBookId, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(2));
                return (IReadOnlyList<IntercompanyProposalDto>)[];
            });
        await using var app = await fixture.CreateAppAsync(Principal.Admin,
            services => services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new IntercompanyAgreementOverviewOptions { OverviewTimeout = TimeSpan.FromMilliseconds(200) })));

        var overview = await GetOverviewAsync(app, fixture.OverviewUrl($"&ledgerBookId={fixture.BookA.LedgerBookId}"));

        var book = overview.Books.Single();
        book.Proposals.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Unavailable);
        book.Proposals.Status.Reason.Should().Contain("time limit");
        book.WorkItems.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Unavailable);
    }

    [Fact]
    public async Task Overview_FiltersProposalsToTheAgreement_LikeTheSourceRows()
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(Principal.Admin);

        var overview = await GetOverviewAsync(app, fixture.OverviewUrl($"&ledgerBookId={fixture.BookA.LedgerBookId}"));

        var proposals = overview.Books.Single().Proposals;
        proposals.Status.State.Should().Be(IntercompanyOverviewSectionStateDto.Available);
        proposals.Items.Should().ContainSingle().Which.Source.IntercompanyAgreementId.Should().Be(fixture.AgreementId);
    }

    public static TheoryData<Principal, Section> ParityCases()
    {
        var data = new TheoryData<Principal, Section>();
        foreach (var principal in Enum.GetValues<Principal>())
            foreach (var section in Enum.GetValues<Section>())
                data.Add(principal, section);
        return data;
    }

    [Theory]
    [MemberData(nameof(ParityCases))]
    public async Task Overview_SectionState_MatchesSourceEndpoint(Principal principal, Section section)
    {
        var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync(principal);
        var client = app.GetTestClient();
        var book = fixture.BookA.LedgerBookId;

        var source = await client.GetAsync(fixture.SourceUrl(section, book));
        var overviewResponse = await client.GetAsync(fixture.OverviewUrl());
        overviewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var overview = (await overviewResponse.Content.ReadFromJsonAsync<IntercompanyAgreementOverviewDto>(JsonOptions))!;
        var overviewBook = overview.Books.SingleOrDefault(b => b.LedgerBookId == book);

        if (overviewBook is null)
        {
            // A book the tenant does not hold is left out, and the source must refuse it too.
            source.IsSuccessStatusCode.Should().BeFalse($"{section} source returned {source.StatusCode} for an omitted book");
            return;
        }
        var state = StateOf(overviewBook, section);
        var expected = source.StatusCode switch
        {
            HttpStatusCode.OK => new[] { IntercompanyOverviewSectionStateDto.Available, IntercompanyOverviewSectionStateDto.Empty },
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound => [IntercompanyOverviewSectionStateDto.NotPermitted],
            HttpStatusCode.ServiceUnavailable => [IntercompanyOverviewSectionStateDto.Unavailable],
            _ => throw new InvalidOperationException($"Unexpected source status {source.StatusCode} for {section}.")
        };
        state.Should().BeOneOf(expected, $"{section} source returned {(int)source.StatusCode} for {principal}");
    }

    public enum Principal { Admin, ScopedLedgerViewer, ScopedLedgerManager, UnscopedLedgerViewer, AgreementOnly, OtherCompany }

    public enum Section { Profiles, AccrualSchedules, Proposals, Breaks, Confirmations, WorkItems, JournalCoverage }

    private static IntercompanyOverviewSectionStateDto StateOf(IntercompanyAgreementOverviewBookDto book, Section section) => section switch
    {
        Section.Profiles => book.Profiles.Status.State,
        Section.AccrualSchedules => book.AccrualSchedules.Status.State,
        Section.Proposals => book.Proposals.Status.State,
        Section.Breaks => book.Breaks.Status.State,
        Section.Confirmations => book.Confirmations.Status.State,
        Section.WorkItems => book.WorkItems.Status.State,
        _ => book.JournalCoverage.Status.State
    };

    private static async Task<IntercompanyAgreementOverviewDto> GetOverviewAsync(WebApplication app, string url)
    {
        var response = await app.GetTestClient().GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<IntercompanyAgreementOverviewDto>(JsonOptions))!;
    }

    /// <summary>Two parties, one held book each, plus a foreign-tenant book of party one.</summary>
    private sealed class Fixture
    {
        public Guid AgreementId { get; } = Guid.NewGuid();
        public Guid EntityA { get; } = Guid.NewGuid();
        public Guid EntityB { get; } = Guid.NewGuid();
        public LedgerBookRecord BookA { get; }
        public LedgerBookRecord BookB { get; }
        public LedgerBookRecord ForeignBook { get; }
        public IIntercompanyAgreementService Agreements { get; } = Substitute.For<IIntercompanyAgreementService>();
        public ILedgerJournalStore Ledger { get; } = Substitute.For<ILedgerJournalStore>();
        public IFundProfileTenancyRegistry Tenancy { get; } = Substitute.For<IFundProfileTenancyRegistry>();
        public IIntercompanyProposalStore Proposals { get; } = Substitute.For<IIntercompanyProposalStore>();
        public IIntercompanyAgreementWorkQueueService WorkQueue { get; } = Substitute.For<IIntercompanyAgreementWorkQueueService>();
        public IScopedAuthorizationService Scoped { get; } = Substitute.For<IScopedAuthorizationService>();

        public Fixture()
        {
            BookA = Book("fund-a", EntityA);
            BookB = Book("fund-b", EntityB);
            ForeignBook = Book("fund-x", EntityA);
            var detail = new IntercompanyAgreementDetailDto(AgreementId, 1, "IC-1", "Synthetic agreement",
                EntityA, "Lender", EntityB, "Borrower", IntercompanyAgreementTypeDto.Loan, "USD", AsOf,
                IntercompanyAgreementStatusDto.Active, null, null, [], [], [], new(false, false, false, false, false, false, false));
            Agreements.GetAsync(Arg.Any<IntercompanyAgreementCallContext>(), AgreementId, Arg.Any<DateOnly?>(),
                Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(detail);

            foreach (var book in new[] { BookA, BookB, ForeignBook })
                Ledger.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
            Ledger.ListLedgerBooksAsync(Arg.Any<string?>(), EntityA, FundStructureNodeKindDto.Entity, Arg.Any<CancellationToken>())
                .Returns([BookA, ForeignBook]);
            Ledger.ListLedgerBooksAsync(Arg.Any<string?>(), EntityB, FundStructureNodeKindDto.Entity, Arg.Any<CancellationToken>())
                .Returns([BookB]);
            Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([]);
            Tenancy.ResolveAsync("fund-a", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("fund-a", "tenant-a", "company-a"));
            Tenancy.ResolveAsync("fund-b", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("fund-b", "tenant-a", "company-a"));
            Tenancy.ResolveAsync("fund-x", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("fund-x", "tenant-x", "company-x"));

            Proposals.ListAsync("tenant-a", Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
                (IReadOnlyList<IntercompanyProposalDto>)[
                    IntercompanyAgreementOverviewComposerTests.Proposal(AgreementId, AsOf, call.ArgAt<Guid>(1)),
                    IntercompanyAgreementOverviewComposerTests.Proposal(Guid.NewGuid(), AsOf, call.ArgAt<Guid>(1))]);
            WorkQueue.GetAsync(Arg.Any<IntercompanyAgreementCallContext>(), Arg.Any<string?>(),
                Arg.Any<IntercompanyObligationMonitorRequestDto>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    var scope = call.ArgAt<IntercompanyObligationMonitorRequestDto>(2);
                    var mine = IntercompanyAgreementOverviewComposerTests.WorkItem("case-1", IntercompanyAgreementWorkItemStateDto.Open, 3)
                        with
                    { AgreementId = AgreementId, LedgerBookId = scope.LedgerBookId!.Value };
                    var other = mine with { CaseId = "case-2", AgreementId = Guid.NewGuid() };
                    return new IntercompanyAgreementWorkQueueDto(scope.AsOf, 30, DateTimeOffset.UtcNow, "Complete", true, "fingerprint",
                        [mine, other], [], [])
                    { LedgerBookId = scope.LedgerBookId.Value };
                });
        }

        public string OverviewUrl(string extra = "")
            => $"/api/fund-structure/intercompany-agreements/{AgreementId}/overview?asOf={AsOf:yyyy-MM-dd}{extra}";

        public string SourceUrl(Section section, Guid book) => section switch
        {
            Section.Profiles => $"/api/ledger/intercompany-accounting-arrangements?bookId={book}&asOf={AsOf:yyyy-MM-dd}",
            Section.AccrualSchedules => $"/api/ledger/intercompany/accrual-schedules?ledgerBookId={book}",
            Section.Proposals => $"/api/ledger/intercompany/proposals?sourceBookId={book}",
            Section.Breaks => $"/api/ledger/intercompany/breaks?sourceBookId={book}&asOf={AsOf:yyyy-MM-dd}",
            Section.Confirmations => $"/api/ledger/intercompany/confirmations?ledgerBookId={book}&asOf={AsOf:yyyy-MM-dd}",
            Section.WorkItems => $"/api/ledger/intercompany/work-queue?ledgerBookId={book}&asOf={AsOf:yyyy-MM-dd}",
            _ => $"/api/fund-structure/intercompany-agreements/{AgreementId}/journal-lines?ledgerBookId={book}&asOf={AsOf:yyyy-MM-dd}"
        };

        public async Task<WebApplication> CreateAppAsync(Principal principal, Action<IServiceCollection>? configure = null)
        {
            var (permissions, scopedEntities, company) = principal switch
            {
                Principal.Admin => (UserPermission.AdminMaintenance | UserPermission.ManageFundStructure, Array.Empty<Guid>(), "company-a"),
                Principal.ScopedLedgerViewer => (UserPermission.ViewLedgerReports | UserPermission.ManageFundStructure, [EntityA], "company-a"),
                Principal.ScopedLedgerManager => (UserPermission.ManageLedgerReports | UserPermission.ManageFundStructure, [EntityA], "company-a"),
                Principal.UnscopedLedgerViewer => (UserPermission.ViewLedgerReports | UserPermission.ManageFundStructure, [], "company-a"),
                Principal.AgreementOnly => (UserPermission.ManageFundStructure, [], "company-a"),
                _ => (UserPermission.AdminMaintenance | UserPermission.ManageFundStructure, [], "company-b")
            };
            Scoped.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), Arg.Any<AccessScopeKindDto>(), Arg.Any<Guid?>(),
                Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    var required = call.ArgAt<UserPermission>(1);
                    var id = call.ArgAt<Guid?>(3);
                    var allowed = id is { } entity && scopedEntities.Contains(entity) && (permissions & required) == required;
                    return new ScopedAuthorizationDecisionDto(allowed, "operator-a", required, call.ArgAt<AccessScopeKindDto>(2), id, "synthetic");
                });

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(Agreements);
            builder.Services.AddSingleton(Ledger);
            builder.Services.AddSingleton(Tenancy);
            builder.Services.AddSingleton(Proposals);
            builder.Services.AddSingleton(WorkQueue);
            builder.Services.AddSingleton(Scoped);
            configure?.Invoke(builder.Services);
            var app = builder.Build();
            app.Use(async (http, next) =>
            {
                http.Items[LoginSessionMiddleware.CurrentUserKey] = "operator-a";
                http.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
                http.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-a";
                http.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
                await next(http);
            });
            app.MapIntercompanyAgreementEndpoints(JsonOptions);
            app.MapIntercompanyOperationsEndpoints(JsonOptions);
            app.MapIntercompanyAgreementWorkQueueEndpoints(JsonOptions);
            app.MapIntercompanyAccountingArrangementEndpoints();
            app.MapIntercompanyAccrualScheduleEndpoints(JsonOptions);
            app.MapIntercompanyBalanceConfirmationEndpoints(JsonOptions);
            await app.StartAsync();
            return app;
        }

        private static LedgerBookRecord Book(string fund, Guid entity) => new(Guid.NewGuid(), fund, entity,
            FundStructureNodeKindDto.Entity, $"Book {fund}", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }
}
