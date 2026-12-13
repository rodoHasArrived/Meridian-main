using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The lifecycle endpoints over a synthetic root: holds are placed and released only by an
/// authenticated storage manager with a reason, and the disposition preview changes nothing.
/// </summary>
public sealed class StorageLifecycleEndpointsTests : TempDirectoryTestBase
{
    [Fact]
    public async Task Holds_ArePlacedAndReleasedWithAReason_AndTheReleasedRecordIsKept()
    {
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, actor: "ops-lead");
        using var client = app.GetTestClient();

        using var placed = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleHolds,
            new { reason = "Vendor price challenge", symbols = new[] { "gld" }, from = "2024-01-01", to = "2024-03-31" });
        placed.StatusCode.Should().Be(HttpStatusCode.Created);
        var holdId = JsonDocument.Parse(await placed.Content.ReadAsStringAsync()).RootElement.GetProperty("holdId").GetString()!;

        var releaseRoute = UiApiRoutes.StorageLifecycleHoldRelease.Replace("{holdId}", holdId, StringComparison.Ordinal);
        using var noReason = await client.PostAsJsonAsync(releaseRoute, new { reason = " " });
        noReason.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var released = await client.PostAsJsonAsync(releaseRoute, new { reason = "Challenge resolved" });
        released.StatusCode.Should().Be(HttpStatusCode.OK);

        using var listed = await client.GetAsync(UiApiRoutes.StorageLifecycleHolds);
        var register = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()).RootElement;
        register.GetProperty("revision").GetInt64().Should().Be(2);
        register.GetProperty("activeCount").GetInt32().Should().Be(0);
        var hold = register.GetProperty("holds").EnumerateArray().Single();
        hold.GetProperty("placedBy").GetString().Should().Be("ops-lead");
        hold.GetProperty("symbols").EnumerateArray().Select(static s => s.GetString()).Should().Equal("GLD");
        hold.GetProperty("releaseReason").GetString().Should().Be("Challenge resolved");
    }

    [Fact]
    public async Task PlacingAHold_RequiresManageStorage_AndAnAuthenticatedActor()
    {
        await using var viewer = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer");
        using var viewerClient = viewer.GetTestClient();
        using var forbidden = await viewerClient.PostAsJsonAsync(UiApiRoutes.StorageLifecycleHolds, new { reason = "x" });
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var anonymous = await CreateAppAsync(UserPermission.ManageStorage, actor: null);
        using var anonymousClient = anonymous.GetTestClient();
        using var noActor = await anonymousClient.PostAsJsonAsync(UiApiRoutes.StorageLifecycleHolds, new { reason = "x" });
        noActor.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        File.Exists(new FileMarketDataPreservationHoldStore(StorageRoot).RegisterPath).Should().BeFalse();
    }

    [Fact]
    public async Task DispositionPreview_ExplainsEachFile_AndDeletesNothing()
    {
        var expired = Path.Combine(StorageRoot, "SPY", "Trade", "2024-01-02.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(expired)!);
        await File.WriteAllTextAsync(expired, "{\"symbol\":\"SPY\",\"price\":472.65}\n");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-400));
        await using var app = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer");
        using var client = app.GetTestClient();

        using var invalid = await client.GetAsync($"{UiApiRoutes.StorageLifecycleDispositionPreview}?retentionDays=0");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var response = await client.GetAsync($"{UiApiRoutes.StorageLifecycleDispositionPreview}?retentionDays=30");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        preview.GetProperty("candidateCount").GetInt32().Should().Be(1);
        preview.GetProperty("eligibleCount").GetInt32().Should().Be(0, "no dependency source is registered in this host");
        preview.GetProperty("dependencyCoverageComplete").GetBoolean().Should().BeFalse();
        preview.GetProperty("policy").GetProperty("authority").GetString().Should().Be(nameof(MarketDataRetentionPolicyAuthority.OperatorWhatIf));
        preview.GetProperty("items")[0].GetProperty("decision").GetString().Should().Be(nameof(MarketDataDispositionDecision.BlockedByIncompleteCoverage));
        File.Exists(expired).Should().BeTrue();
    }

    [Fact]
    public async Task ArchiveIntegrity_ReportsAnAlteredArchive_AndRefusesAnUnreadableLog()
    {
        var log = new MarketDataTierTransitionLog(StorageRoot);
        var archived = Path.Combine(StorageRoot, "warm", "SPY", "Trade", "2024-01-02.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        await using (var stream = File.Create(archived))
        await using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
            await gzip.WriteAsync("{\"symbol\":\"SPY\",\"price\":472.65}\n"u8.ToArray());
        await log.AppendAsync(new MarketDataTierTransitionReceipt(
            MarketDataTierTransitionLog.SchemaVersion, "r1", DateTimeOffset.UtcNow, "SPY/Trade/2024-01-02.jsonl",
            new MarketDataPartitionScope("SPY", "Trade", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2)),
            "Hot", "hot/SPY/Trade/2024-01-02.jsonl", "Warm", "warm/SPY/Trade/2024-01-02.jsonl.gz",
            40, 60, new string('0', 64), SourceRetained: true, MarketDataTierTransitionOutcome.Moved, null));
        await using var app = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer");
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(UiApiRoutes.StorageLifecycleArchiveIntegrity);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        report.GetProperty("alteredCount").GetInt32().Should().Be(1);
        var item = report.GetProperty("items").EnumerateArray().Single();
        item.GetProperty("status").GetString().Should().Be("Altered");
        item.GetProperty("logicalPath").GetString().Should().Be("SPY/Trade/2024-01-02.jsonl");
        File.Exists(archived).Should().BeTrue("the check is read-only");

        await File.WriteAllTextAsync(log.LogPath, "{\"schemaVersion\":9}\n");
        using var unreadable = await client.GetAsync(UiApiRoutes.StorageLifecycleArchiveIntegrity);
        unreadable.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private string StorageRoot => Path.Combine(TestDataRoot, "data");

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, string? actor)
    {
        Directory.CreateDirectory(StorageRoot);
        var options = new StorageOptions { RootPath = StorageRoot };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<IStorageSearchService>());
        builder.Services.AddSingleton(Substitute.For<IFileMaintenanceService>());
        builder.Services.AddSingleton(Substitute.For<ITierMigrationService>());
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IMarketDataPreservationHoldStore>(new FileMarketDataPreservationHoldStore(StorageRoot));
        builder.Services.AddSingleton(sp => new MarketDataDispositionAssessor(
            options, sp.GetRequiredService<IMarketDataPreservationHoldStore>(), sp.GetServices<IMarketDataDependencySource>()));
        builder.Services.AddRateLimiter(settings => settings.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter<string>("storage-lifecycle-test")));
        var app = builder.Build();
        app.UseRateLimiter();
        app.Use((context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            if (actor is not null)
                context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            return next();
        });
        app.MapStorageLifecycleEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }
}
