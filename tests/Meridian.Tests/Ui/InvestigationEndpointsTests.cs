using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class InvestigationEndpointsTests : IDisposable
{
    private const string Path0 = "/api/workstation/operator/investigations";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "investigations", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Investigation_CapturesRecordVersionAndReportsWhenTheRecordChanges()
    {
        var securityId = Guid.NewGuid();
        var version = 3L;
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(_ => Security(securityId, version));
        var store = new FileInvestigationStore(_root, NullLogger<FileInvestigationStore>.Instance);
        await using var app = await CreateAppAsync(store, securities, "alice", UserPermission.ViewSecurityMaster);
        var client = app.GetTestClient();
        var instrumentRoute = $"/records/instrument/{securityId:D}?tab=positions";

        var create = await client.PostAsJsonAsync(Path0, new InvestigationCreateRequest(
            "Why did the coupon change?", new InvestigationPageInputDto(instrumentRoute, "Instrument")), Json);
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await create.Content.ReadFromJsonAsync<InvestigationDto>(Json))!;
        created.Pages.Should().ContainSingle();
        created.Pages[0].Record.Should().Be(new InvestigationRecordReferenceDto("Instrument", securityId.ToString("D")));
        created.Pages[0].Fingerprint.Should().Be("v3|Active");

        var add = await client.PostAsJsonAsync($"{Path0}/{created.InvestigationId}/pages",
            new InvestigationPageAddRequest(created.Revision, "/data/quotes?symbol=AAPL", "Quotes"), Json);
        add.StatusCode.Should().Be(HttpStatusCode.OK);

        var unchanged = await ReadFreshnessAsync(client, created.InvestigationId);
        unchanged.Pages.Select(static page => page.Status).Should().Equal("Unchanged", "NotCheckable");

        version = 4;
        var changed = await ReadFreshnessAsync(client, created.InvestigationId);
        changed.Pages[0].Status.Should().Be("Changed");
        changed.Pages[0].CapturedFingerprint.Should().Be("v3|Active");
        changed.Pages[0].CurrentFingerprint.Should().Be("v4|Active");
    }

    [Fact]
    public async Task Investigation_DoesNotRevealARecordTheCallerCannotRead()
    {
        var securityId = Guid.NewGuid();
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(Security(securityId, 1));
        var store = new FileInvestigationStore(_root, NullLogger<FileInvestigationStore>.Instance);
        await using var app = await CreateAppAsync(store, securities, "bob", UserPermission.ViewTrades);
        var client = app.GetTestClient();

        var create = await client.PostAsJsonAsync(Path0, new InvestigationCreateRequest(
            "Instrument", new InvestigationPageInputDto($"/records/instrument/{securityId:D}", "Instrument")), Json);
        var created = (await create.Content.ReadFromJsonAsync<InvestigationDto>(Json))!;
        created.Pages[0].Fingerprint.Should().BeNull();

        var freshness = await ReadFreshnessAsync(client, created.InvestigationId);
        freshness.Pages[0].Status.Should().Be("NoLongerAvailable");
        freshness.Pages[0].CurrentFingerprint.Should().BeNull();
        await securities.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Investigation_IsPrivateToItsOperatorAndRefusesStaleRevisions()
    {
        var store = new FileInvestigationStore(_root, NullLogger<FileInvestigationStore>.Instance);
        string investigationId;
        await using (var alice = await CreateAppAsync(store, null, "alice", UserPermission.ViewTrades))
        {
            var client = alice.GetTestClient();
            var created = (await (await client.PostAsJsonAsync(Path0, new InvestigationCreateRequest("Mine"), Json))
                .Content.ReadFromJsonAsync<InvestigationDto>(Json))!;
            investigationId = created.InvestigationId;

            var stale = await client.PutAsJsonAsync($"{Path0}/{investigationId}", new InvestigationUpdateRequest(0, Notes: "x"), Json);
            stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await stale.Content.ReadFromJsonAsync<InvestigationProblemDto>(Json))!.Code.Should().Be("stale_revision");

            var external = await client.PostAsJsonAsync($"{Path0}/{investigationId}/pages",
                new InvestigationPageAddRequest(1, "https://example.com/", "Elsewhere"), Json);
            external.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await external.Content.ReadFromJsonAsync<InvestigationProblemDto>(Json))!.Code.Should().Be("invalid_page");
        }

        await using var bob = await CreateAppAsync(store, null, "bob", UserPermission.ViewTrades);
        var bobClient = bob.GetTestClient();
        (await bobClient.GetFromJsonAsync<IReadOnlyList<InvestigationDto>>(Path0, Json)).Should().BeEmpty();
        (await bobClient.GetAsync($"{Path0}/{investigationId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Store_RefusesBeyondTheLimitAndKeepsPagesInOrderAddedOnce()
    {
        var store = new FileInvestigationStore(_root, NullLogger<FileInvestigationStore>.Instance);
        for (var index = 0; index < FileInvestigationStore.MaxInvestigationsPerOperator; index++)
            await store.CreateAsync("op", $"Question {index}", null);
        var limit = () => store.CreateAsync("op", "One more", null);
        (await limit.Should().ThrowAsync<InvestigationException>()).Which.Code.Should().Be("limit_reached");

        var first = (await store.ListAsync("op"))[^1];
        var withPage = await store.AddPageAsync("op", first.InvestigationId, first.Revision, new InvestigationPageDto("/trading", "Trading", default));
        var duplicate = () => store.AddPageAsync("op", first.InvestigationId, withPage.Revision, new InvestigationPageDto("/trading", "Trading", default));
        (await duplicate.Should().ThrowAsync<InvestigationException>()).Which.Code.Should().Be("already_present");

        var reopened = new FileInvestigationStore(_root, NullLogger<FileInvestigationStore>.Instance);
        (await reopened.GetAsync("op", first.InvestigationId))!.Pages.Select(static page => page.Route).Should().Equal("/trading");
    }

    [Theory]
    [InlineData("/accounting/reconciliation?fundAccountId=a&reconciliationBreak=brk-1", "ReconciliationCase", "brk-1")]
    [InlineData("/reporting/runs/detail?runId=run-9#approval", "ReportRun", "run-9")]
    [InlineData("/data/quotes?symbol=AAPL", null, null)]
    [InlineData("/records/instrument/not-a-guid", null, null)]
    public void Recognize_ReadsOnlyRoutesWhoseRecordCanBeChecked(string route, string? type, string? id)
    {
        var record = InvestigationRecordFingerprints.Recognize(route);
        if (type is null)
            record.Should().BeNull();
        else
            record.Should().Be(new InvestigationRecordReferenceDto(type, id!));
    }

    private static async Task<InvestigationFreshnessDto> ReadFreshnessAsync(HttpClient client, string investigationId) =>
        (await client.GetFromJsonAsync<InvestigationFreshnessDto>($"{Path0}/{investigationId}/freshness", Json))!;

    private static SecurityDetailDto Security(Guid id, long version) => new(
        id, "Bond", SecurityStatusDto.Active, "Test bond", "USD",
        JsonDocument.Parse("{}").RootElement, JsonDocument.Parse("{}").RootElement, [], [], version,
        DateTimeOffset.UnixEpoch, null);

    private static async Task<WebApplication> CreateAppAsync(
        IInvestigationStore store, ISecurityMasterQueryService? securities, string user, UserPermission permissions)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        if (securities is not null)
            builder.Services.AddSingleton(securities);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = user;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            await next();
        });
        typeof(WorkstationEndpoints).GetMethod("MapInvestigationEndpoints", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [app.MapGroup("/api/workstation"), Json]);
        await app.StartAsync();
        return app;
    }
}
