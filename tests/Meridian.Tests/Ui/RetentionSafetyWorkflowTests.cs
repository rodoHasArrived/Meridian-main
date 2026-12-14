using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The retention-safety workflow an operator follows through the HTTP surface the browser and
/// desktop workstations call: see what retention would delete, protect data with a hold, run the
/// guarded sweep (dry run, then for real), inspect the receipts, and release the hold. All data is
/// synthetic and lives under a temporary root.
/// </summary>
public sealed class RetentionSafetyWorkflowTests : TempDirectoryTestBase
{
    private static readonly DateOnly OldDay = new(2024, 1, 2);

    [Fact]
    public async Task HoldsAndRetainedBacktestsSurviveTheGuardedSweep_AndTheReceiptRecordsWhatWasDeleted()
    {
        var spy = WriteExpiredPartition("SPY");
        var gld = WriteExpiredPartition("GLD");
        var iwm = WriteExpiredPartition("IWM");
        var backtests = new FixedDependencySource(new MarketDataDependency(
            "strategy-run:run-7", "RetainedBacktest", "Backtest 'Mean reversion' run run-7 read SPY.", ["SPY"], OldDay, OldDay));
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "ops-lead", guarded: true, backtests);
        using var client = app.GetTestClient();

        // Protect GLD for a vendor price challenge.
        using var placed = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleHolds,
            new { reason = "Vendor price challenge", symbols = new[] { "GLD" } });
        placed.StatusCode.Should().Be(HttpStatusCode.Created);
        var holdId = (await ReadJsonAsync(placed)).GetProperty("holdId").GetString()!;

        // The preview explains each file against the host's configured period.
        var preview = await GetPreviewAsync(client);
        preview.GetProperty("policy").GetProperty("authority").GetString().Should().Be(nameof(MarketDataRetentionPolicyAuthority.HostConfiguration));
        preview.GetProperty("dependencyCoverageComplete").GetBoolean().Should().BeTrue();
        Decision(preview, "IWM").Should().BeEquivalentTo((nameof(MarketDataDispositionDecision.Eligible), Array.Empty<string>()));
        Decision(preview, "GLD").Should().BeEquivalentTo((nameof(MarketDataDispositionDecision.BlockedByPreservationHold), new[] { holdId }));
        Decision(preview, "SPY").Should().BeEquivalentTo((nameof(MarketDataDispositionDecision.BlockedByRetainedDependency), new[] { "strategy-run:run-7" }));

        // A dry run reports what would go and deletes nothing.
        using var dryRun = await client.PostAsJsonAsync(UiApiRoutes.AdminRetentionApply, new { dryRun = true });
        dryRun.StatusCode.Should().Be(HttpStatusCode.OK);
        var dryRunBody = await ReadJsonAsync(dryRun);
        dryRunBody.GetProperty("wasDryRun").GetBoolean().Should().BeTrue();
        dryRunBody.GetProperty("filesDeleted").GetInt32().Should().Be(0);
        dryRunBody.GetProperty("filesWouldDelete").GetInt32().Should().Be(1);
        dryRunBody.GetProperty("filesPreserved").GetInt32().Should().Be(2);
        new[] { spy, gld, iwm }.Should().OnlyContain(path => File.Exists(path));

        // The real run deletes only the eligible file and says so.
        using var applied = await client.PostAsync(UiApiRoutes.AdminRetentionApply, content: null);
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var appliedBody = await ReadJsonAsync(applied);
        appliedBody.GetProperty("wasDryRun").GetBoolean().Should().BeFalse();
        appliedBody.GetProperty("filesDeleted").GetInt32().Should().Be(1);
        appliedBody.GetProperty("bytesFreed").GetInt64().Should().BeGreaterThan(0);
        appliedBody.GetProperty("receipts").GetString().Should().Be(UiApiRoutes.StorageLifecycleDispositionReceipts);
        File.Exists(iwm).Should().BeFalse();
        File.Exists(gld).Should().BeTrue("an active preservation hold covers it");
        File.Exists(spy).Should().BeTrue("a retained backtest read it");

        // The receipt names the deleted file and its content hash; no run is left interrupted.
        using var receiptsResponse = await client.GetAsync(UiApiRoutes.StorageLifecycleDispositionReceipts);
        var receipts = await ReadJsonAsync(receiptsResponse);
        receipts.GetProperty("interruptedReceiptIds").GetArrayLength().Should().Be(0);
        var outcome = receipts.GetProperty("receipts").EnumerateArray().First(static receipt => receipt.GetProperty("phase").GetString() == "Outcome");
        outcome.GetProperty("executionId").GetString().Should().Be(appliedBody.GetProperty("executionId").GetString());
        var deleted = outcome.GetProperty("files").EnumerateArray().Single();
        deleted.GetProperty("relativePath").GetString().Should().Be("IWM/Trade/2024-01-02.jsonl");
        deleted.GetProperty("outcome").GetString().Should().Be("Deleted");
        deleted.GetProperty("contentSha256").GetString().Should().MatchRegex("^[0-9a-f]{64}$");

        // Releasing the hold (with a reason) makes GLD subject to the other checks again; the record stays.
        var releaseRoute = UiApiRoutes.StorageLifecycleHoldRelease.Replace("{holdId}", holdId, StringComparison.Ordinal);
        using var released = await client.PostAsJsonAsync(releaseRoute, new { reason = "Challenge resolved" });
        released.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterRelease = await GetPreviewAsync(client);
        Decision(afterRelease, "GLD").Should().BeEquivalentTo((nameof(MarketDataDispositionDecision.Eligible), Array.Empty<string>()));
        Decision(afterRelease, "SPY").Decision.Should().Be(nameof(MarketDataDispositionDecision.BlockedByRetainedDependency));
        afterRelease.GetProperty("basisFingerprint").GetString().Should().NotBe(preview.GetProperty("basisFingerprint").GetString());
        File.Exists(gld).Should().BeTrue("a preview never deletes");
    }

    [Fact]
    public async Task ApplyRetention_RefusesToRunAnUnguardedSweep_InsteadOfReportingSuccess()
    {
        var file = WriteExpiredPartition("SPY");
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "ops-lead", guarded: false);
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(UiApiRoutes.AdminRetentionApply, new { dryRun = false });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not guarded");
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task ApplyRetention_RequiresManageStorage()
    {
        var file = WriteExpiredPartition("IWM");
        await using var app = await CreateAppAsync(UserPermission.ViewDiagnostics, "viewer", guarded: true,
            new FixedDependencySource());
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(UiApiRoutes.AdminRetentionApply, new { dryRun = false });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        File.Exists(file).Should().BeTrue();
    }

    private string StorageRoot => Path.Combine(TestDataRoot, "data");

    private string WriteExpiredPartition(string symbol)
    {
        var path = Path.Combine(StorageRoot, symbol, "Trade", $"{OldDay:yyyy-MM-dd}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"{{\"symbol\":\"{symbol}\",\"price\":101.25,\"day\":\"{OldDay:yyyy-MM-dd}\"}}\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        return path;
    }

    private static async Task<JsonElement> GetPreviewAsync(HttpClient client)
    {
        using var response = await client.GetAsync(UiApiRoutes.StorageLifecycleDispositionPreview);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    private static (string Decision, string[] References) Decision(JsonElement preview, string symbol)
    {
        var item = preview.GetProperty("items").EnumerateArray()
            .Single(entry => entry.GetProperty("scope").GetProperty("symbol").GetString() == symbol);
        return (
            item.GetProperty("decision").GetString()!,
            item.GetProperty("blockingReferences").EnumerateArray().Select(static reference => reference.GetString()!).ToArray());
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<WebApplication> CreateAppAsync(
        UserPermission permissions,
        string actor,
        bool guarded,
        params IMarketDataDependencySource[] sources)
    {
        Directory.CreateDirectory(StorageRoot);
        var options = new StorageOptions { RootPath = StorageRoot, RetentionDays = 30 };
        var holds = new FileMarketDataPreservationHoldStore(StorageRoot);
        var assessor = new MarketDataDispositionAssessor(options, holds, sources);
        var manager = new ArchiveMaintenanceScheduleManager(
            NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(TestDataRoot, "maintenance"));
        var maintenance = guarded
            ? new ScheduledArchiveMaintenanceService(
                NullLogger<ScheduledArchiveMaintenanceService>.Instance, manager,
                Substitute.For<IFileMaintenanceService>(), Substitute.For<ITierMigrationService>(), options, assessor)
            : new ScheduledArchiveMaintenanceService(
                NullLogger<ScheduledArchiveMaintenanceService>.Instance, manager,
                Substitute.For<IFileMaintenanceService>(), Substitute.For<ITierMigrationService>(), options);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IMarketDataPreservationHoldStore>(holds);
        builder.Services.AddSingleton(assessor);
        builder.Services.AddSingleton(manager);
        builder.Services.AddSingleton(maintenance);
        builder.Services.AddRateLimiter(settings => settings.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter<string>("retention-safety-test")));
        var app = builder.Build();
        app.UseRateLimiter();
        app.Use((context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserKey] = actor;
            return next();
        });
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        app.MapStorageLifecycleEndpoints(json);
        app.MapAdminEndpoints(json);
        await app.StartAsync();
        return app;
    }

    private sealed class FixedDependencySource(params MarketDataDependency[] dependencies) : IMarketDataDependencySource
    {
        public string Name => "Retained backtests";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies));
    }
}
