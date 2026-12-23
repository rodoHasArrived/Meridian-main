using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class LedgerJournalPostingRuleEndpointTests
{
    private static readonly DateTimeOffset PostedAt = new(2026, 5, 31, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(UserPermission.None)]
    [InlineData(UserPermission.ViewReporting)]
    public async Task PostingRule_WithoutLedgerPermission_RejectsBeforeReading(UserPermission permission)
    {
        var fixture = Fixture.Create();
        await using var app = await fixture.StartAsync(permission);

        (await app.GetTestClient().GetAsync(fixture.Url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        fixture.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task PostingRule_ForAnotherTenantsFund_IsRefusedBeforeTheJournalIsRead()
    {
        var fixture = Fixture.Create();
        var guard = Substitute.For<IFundProfileTenantGuard>();
        guard.EvaluateAsync(Arg.Any<WorkstationTenantContext>(), "fund-alpha", Arg.Any<CancellationToken>())
            .Returns(Fixture.Denied());
        await using var app = await fixture.StartAsync(UserPermission.ViewLedgerReports, services => services.AddSingleton(guard));

        (await app.GetTestClient().GetAsync(fixture.Url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await fixture.Store.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Fact]
    public async Task PostingRule_LedgerReader_ReceivesTheRecordedStandingAndDefinition()
    {
        var fixture = Fixture.Create();
        await using var app = await fixture.StartAsync(UserPermission.ViewLedgerReports);

        var response = await app.GetTestClient().GetAsync(fixture.Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var lineage = await response.Content.ReadFromJsonAsync<PostedJournalRuleLineageDto>();
        lineage!.JournalEntryId.Should().Be(fixture.JournalEntryId);
        lineage.LedgerBookId.Should().Be(fixture.Book.LedgerBookId);
        lineage.State.Should().Be(PostedJournalRuleLineageStateDto.DefinitionRetained);
        lineage.Evidence!.Standing.Should().Be(PostingRuleActivationStandingDto.DiffersFromActivated);
        lineage.Rule!.RuleId.Should().Be("rule-purchase");
        lineage.RuleConfigurationVersion.Should().BeNull("the journal holds its own copy");
        await fixture.Store.DidNotReceiveWithAnyArgs().AppendAsync(default!, default);
    }

    [Theory]
    [InlineData("unknown-period")]
    [InlineData("foreign-period-journal")]
    [InlineData("unknown-journal")]
    public async Task PostingRule_OutsideTheRequestedPeriodAndJournal_ReturnsNotFound(string fault)
    {
        var fixture = Fixture.Create();
        var url = fixture.Url;
        if (fault == "unknown-period")
            fixture.Store.GetPeriodAsync(fixture.Period.PeriodId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<LedgerAccountingPeriod?>(null));
        else if (fault == "foreign-period-journal")
            fixture.Store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>([fixture.Record with { PeriodId = Guid.NewGuid() }]));
        else
            url = Fixture.UrlFor(fixture.Period.PeriodId, Guid.NewGuid());
        await using var app = await fixture.StartAsync(UserPermission.ViewLedgerReports);

        (await app.GetTestClient().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    public void WorkstationComposition_ReadsTheActivatedRulesSetting(string? value, bool required)
    {
        using var provider = Compose(value);

        provider.GetRequiredService<PostingRuleActivationOptions>().RequireActivatedRules.Should().Be(required);
    }

    [Fact]
    public void WorkstationComposition_RefusesAnUnclearActivatedRulesSetting()
    {
        using var provider = Compose("on");
        var resolve = () => provider.GetRequiredService<PostingRuleActivationOptions>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage($"*{PostingRuleActivationOptions.ConfigurationKey}*");
    }

    private static ServiceProvider Compose(string? value)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PostingRuleActivationOptions.ConfigurationKey] = value })
            .Build());
        services.AddWorkstationSharedServices();
        return services.BuildServiceProvider();
    }

    private sealed record Fixture(ILedgerJournalStore Store, LedgerBookRecord Book, LedgerAccountingPeriod Period, LedgerJournalEntryRecord Record)
    {
        public Guid JournalEntryId => Record.Entry.JournalEntryId;

        public string Url => UrlFor(Period.PeriodId, JournalEntryId);

        public static string UrlFor(Guid period, Guid journal) => $"/api/ledger/periods/{period:D}/journal-entries/{journal:D}/posting-rule";

        public static FundProfileTenantDecision Denied() => new(false, "fund belongs to another tenant");

        public static Fixture Create()
        {
            var rule = new PostingRuleDto("rule-purchase", "Purchase", "SecurityPurchase", "", RuleVersion: "v2");
            var evidence = new PostingRuleEvidenceDto(1, rule.RuleId, rule.RuleVersion,
                AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule), "v-active", AccountingConfigurationStatusDto.Draft,
                PostedAt, PostingRuleActivationStandingDto.DiffersFromActivated, "v-active", ["The activated version of this rule is v1."])
            { UnactivatedRule = rule };
            var journalId = Guid.NewGuid();
            LedgerEntry Line(string account, decimal debit, decimal credit)
                => new(Guid.NewGuid(), journalId, PostedAt, new LedgerAccount(account, LedgerAccountType.Asset), debit, credit, "Purchase");
            var entry = new JournalEntry(journalId, PostedAt, "Purchase", [Line("Investments", 10_000m, 0m), Line("Cash", 0m, 10_000m)],
                new JournalEntryMetadata
                {
                    Tags = new Dictionary<string, string>
                    {
                        [PostingRuleEvidenceDto.JournalTag] = JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web)
                    }
                });
            var book = new LedgerBookRecord(Guid.NewGuid(), "fund-alpha", Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Book", "USD", PostedAt, PostedAt);
            var period = new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 5, "2026-05",
                new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "Open", PostedAt, null, 1);
            var record = new LedgerJournalEntryRecord(entry, book.LedgerBookId, period.PeriodId, null, null, 1, PostedAt);
            var store = Substitute.For<ILedgerJournalStore>();
            store.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period);
            store.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
            store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>([record]));
            return new Fixture(store, book, period, record);
        }

        public async Task<WebApplication> StartAsync(UserPermission permission, Action<IServiceCollection>? configure = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(Store);
            builder.Services.AddSingleton<IPostedJournalRuleLineageReader>(new PostedJournalRuleLineageReader());
            configure?.Invoke(builder.Services);
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "ledger-reader";
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
                await next();
            });
            app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await app.StartAsync();
            return app;
        }
    }
}
