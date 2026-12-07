using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The research working-set endpoints over a synthetic root: only an authenticated storage manager
/// seals or retires, researchers can list and verify, and nothing exports or rewrites market data.
/// </summary>
public sealed class ResearchWorkingSetEndpointsTests : TempDirectoryTestBase
{
    [Fact]
    public async Task SealListVerifyRetire_RoundTrip_KeepsTheRetiredManifest()
    {
        var partition = WritePartition("SPY", "Trade", "2024-01-02");
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, actor: "ops-lead");
        using var client = app.GetTestClient();

        using var sealedResponse = await client.PostAsJsonAsync(UiApiRoutes.StorageWorkingSets,
            new { name = "Jan SPY", symbols = new[] { "spy" }, from = "2024-01-02", to = "2024-01-05", purpose = "Offline momentum study" });
        sealedResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var manifest = JsonDocument.Parse(await sealedResponse.Content.ReadAsStringAsync()).RootElement;
        var id = manifest.GetProperty("workingSetId").GetString()!;
        manifest.GetProperty("sealedBy").GetString().Should().Be("ops-lead");
        manifest.GetProperty("usageRights").GetString().Should().Be("NotEstablished");

        using var listed = await client.GetAsync(UiApiRoutes.StorageWorkingSets);
        var listing = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()).RootElement;
        listing.GetProperty("complete").GetBoolean().Should().BeTrue();
        var summary = listing.GetProperty("workingSets").EnumerateArray().Single();
        summary.GetProperty("partitionCount").GetInt32().Should().Be(1);
        summary.GetProperty("coveredWeekdays").GetInt32().Should().Be(1);
        summary.GetProperty("expectedWeekdays").GetInt32().Should().Be(4);
        summary.TryGetProperty("entries", out _).Should().BeFalse("the listing leaves out the partition list");

        using var verified = await client.PostAsync(Route(UiApiRoutes.StorageWorkingSetVerify, id), content: null);
        JsonDocument.Parse(await verified.Content.ReadAsStringAsync()).RootElement
            .GetProperty("integrity").GetString().Should().Be("Intact");

        using var noReason = await client.PostAsJsonAsync(Route(UiApiRoutes.StorageWorkingSetRetire, id), new { reason = "" });
        noReason.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var retired = await client.PostAsJsonAsync(Route(UiApiRoutes.StorageWorkingSetRetire, id), new { reason = "Study finished" });
        retired.StatusCode.Should().Be(HttpStatusCode.OK);

        using var fetched = await client.GetAsync(Route(UiApiRoutes.StorageWorkingSetById, id));
        var kept = JsonDocument.Parse(await fetched.Content.ReadAsStringAsync()).RootElement;
        kept.GetProperty("retireReason").GetString().Should().Be("Study finished");
        kept.GetProperty("entries").GetArrayLength().Should().Be(1);
        File.Exists(partition).Should().BeTrue("no endpoint moves or deletes market data");
    }

    [Fact]
    public async Task SealingAndRetiring_RequireManageStorage_AndAnAuthenticatedActor_ButResearchersCanListAndVerify()
    {
        WritePartition("SPY", "Trade", "2024-01-02");
        await using var researcher = await CreateAppAsync(UserPermission.ViewHistoricalData, actor: "researcher");
        using var researcherClient = researcher.GetTestClient();
        using var forbidden = await researcherClient.PostAsJsonAsync(UiApiRoutes.StorageWorkingSets,
            new { name = "x", symbols = new[] { "SPY" }, from = "2024-01-02", to = "2024-01-05" });
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var list = await researcherClient.GetAsync(UiApiRoutes.StorageWorkingSets);
        list.StatusCode.Should().Be(HttpStatusCode.OK);

        await using var anonymous = await CreateAppAsync(UserPermission.ManageStorage, actor: null);
        using var anonymousClient = anonymous.GetTestClient();
        using var noActor = await anonymousClient.PostAsJsonAsync(UiApiRoutes.StorageWorkingSets,
            new { name = "x", symbols = new[] { "SPY" }, from = "2024-01-02", to = "2024-01-05" });
        noActor.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        Directory.Exists(FileResearchWorkingSetStore.DirectoryFor(StorageRoot)).Should().BeFalse();
    }

    [Fact]
    public async Task InvalidAndEmptySelections_AreRefused_AndUnknownIdsAreNotFound()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, actor: "ops-lead");
        using var client = app.GetTestClient();

        using var noSymbols = await client.PostAsJsonAsync(UiApiRoutes.StorageWorkingSets,
            new { name = "x", symbols = Array.Empty<string>(), from = "2024-01-02", to = "2024-01-05" });
        noSymbols.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var nothingStored = await client.PostAsJsonAsync(UiApiRoutes.StorageWorkingSets,
            new { name = "x", symbols = new[] { "QQQ" }, from = "2024-01-02", to = "2024-01-05" });
        nothingStored.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        using var unknown = await client.GetAsync(Route(UiApiRoutes.StorageWorkingSetById, $"ws-{Guid.NewGuid():N}"));
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var traversal = await client.PostAsync(Route(UiApiRoutes.StorageWorkingSetVerify, "..%2F..%2Fetc"), content: null);
        traversal.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private string StorageRoot => Path.Combine(TestDataRoot, "data");

    private static string Route(string template, string id) => template.Replace("{workingSetId}", id, StringComparison.Ordinal);

    private string WritePartition(string symbol, string eventType, string day)
    {
        var path = Path.Combine(StorageRoot, symbol, eventType, $"{day}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"{{\"symbol\":\"{symbol}\",\"price\":472.65}}\n");
        return path;
    }

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, string? actor)
    {
        Directory.CreateDirectory(StorageRoot);
        var options = new StorageOptions { RootPath = StorageRoot };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IResearchWorkingSetStore>(new FileResearchWorkingSetStore(options));
        builder.Services.AddRateLimiter(settings => settings.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter<string>("working-set-test")));
        var app = builder.Build();
        app.UseRateLimiter();
        app.Use((context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (actor is not null)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            return next();
        });
        app.MapResearchWorkingSetEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
