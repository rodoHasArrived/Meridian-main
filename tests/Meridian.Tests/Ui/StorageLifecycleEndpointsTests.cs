using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Maintenance;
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
    public async Task OrphanPreview_ExplainsEachCandidate_AndDeletesNothing()
    {
        var marked = Path.Combine(StorageRoot, "DELETED_SPY", "Trade", "2024-01-02.jsonl");
        var journal = Path.Combine(StorageRoot, "ledger", "_temp", "journal.jsonl");
        foreach (var path in new[] { marked, journal })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{\"price\":472.65}\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        }

        await using var app = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer");
        app.Services.GetRequiredService<IFileMaintenanceService>().FindOrphansAsync(Arg.Any<CancellationToken>())
            .Returns(new OrphanReport(DateTime.UtcNow,
                [
                    new OrphanedFile(marked, "symbol_marked_deleted", 18, DateTime.UtcNow.AddDays(-400)),
                    new OrphanedFile(journal, "temporary_file", 18, DateTime.UtcNow.AddDays(-400))
                ], 36));
        using var client = app.GetTestClient();

        using var invalid = await client.GetAsync($"{UiApiRoutes.StorageLifecycleOrphanPreview}?orphanAgeDays=0");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var response = await client.GetAsync(UiApiRoutes.StorageLifecycleOrphanPreview);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        preview.GetProperty("orphanCount").GetInt32().Should().Be(2);
        preview.GetProperty("orphanAgeDays").GetInt32().Should().Be(7);
        preview.GetProperty("eligibleCount").GetInt32().Should().Be(0, "no dependency source is registered in this host");
        var decisions = preview.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("assessment").GetProperty("decision").GetString())
            .ToArray();
        decisions.Should().BeEquivalentTo(
            nameof(MarketDataDispositionDecision.BlockedByIncompleteCoverage),
            nameof(MarketDataDispositionDecision.BlockedByUnidentifiedScope));
        File.Exists(marked).Should().BeTrue();
        File.Exists(journal).Should().BeTrue();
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

    [Fact]
    public async Task ArchiveRetrieval_PreviewIsReadOnly_RetrievalNeedsManageStorageAndTheReviewedReceipt()
    {
        var log = new MarketDataTierTransitionLog(StorageRoot);
        var payload = "{\"symbol\":\"SPY\",\"price\":472.65}\n";
        var archived = Path.Combine(StorageRoot, "warm", "SPY", "Trade", "2024-01-02.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(archived)!);
        await using (var stream = File.Create(archived))
        await using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest))
            await gzip.WriteAsync(System.Text.Encoding.UTF8.GetBytes(payload));
        await log.AppendAsync(new MarketDataTierTransitionReceipt(
            MarketDataTierTransitionLog.SchemaVersion, "r1", DateTimeOffset.UtcNow, "SPY/Trade/2024-01-02.jsonl",
            new MarketDataPartitionScope("SPY", "Trade", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2)),
            "Hot", "hot/SPY/Trade/2024-01-02.jsonl", "Warm", "warm/SPY/Trade/2024-01-02.jsonl.gz",
            payload.Length, new FileInfo(archived).Length, Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(payload),
            SourceRetained: true, MarketDataTierTransitionOutcome.Moved, null));
        var restored = Path.Combine(StorageRoot, "hot", "SPY", "Trade", "2024-01-02.jsonl");
        var previewRoute = UiApiRoutes.StorageLifecycleArchiveRetrievalPreview + "?logicalPath=SPY/Trade/2024-01-02.jsonl";

        await using (var viewer = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer"))
        {
            using var viewerClient = viewer.GetTestClient();
            using var preview = await viewerClient.GetAsync(previewRoute);
            preview.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = JsonDocument.Parse(await preview.Content.ReadAsStringAsync()).RootElement;
            body.GetProperty("readiness").GetString().Should().Be("Retrievable");
            body.GetProperty("receiptId").GetString().Should().Be("r1");
            File.Exists(restored).Should().BeFalse("the preview is read-only");

            using var unsafePath = await viewerClient.GetAsync(UiApiRoutes.StorageLifecycleArchiveRetrievalPreview + "?logicalPath=../x.jsonl");
            unsafePath.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            using var denied = await viewerClient.PostAsJsonAsync(UiApiRoutes.StorageLifecycleArchiveRetrieval,
                new { logicalPath = "SPY/Trade/2024-01-02.jsonl", expectedReceiptId = "r1", reason = "audit" });
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            File.Exists(restored).Should().BeFalse();
        }

        await using var manager = await CreateAppAsync(UserPermission.ManageStorage, actor: "ops-lead");
        using var client = manager.GetTestClient();

        using var stale = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleArchiveRetrieval,
            new { logicalPath = "SPY/Trade/2024-01-02.jsonl", expectedReceiptId = "not-reviewed", reason = "audit" });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonDocument.Parse(await stale.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString().Should().Be("StalePreview");
        File.Exists(restored).Should().BeFalse();

        using var retrieved = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleArchiveRetrieval,
            new { logicalPath = "SPY/Trade/2024-01-02.jsonl", expectedReceiptId = "r1", reason = "audit" });
        retrieved.StatusCode.Should().Be(HttpStatusCode.Created);
        (await File.ReadAllTextAsync(restored)).Should().Be(payload);
        File.Exists(archived).Should().BeTrue("retrieval keeps the archive");

        using var receipts = await client.GetAsync(UiApiRoutes.StorageLifecycleArchiveRetrievals);
        receipts.StatusCode.Should().Be(HttpStatusCode.OK);
        var log2 = JsonDocument.Parse(await receipts.Content.ReadAsStringAsync()).RootElement;
        log2.GetProperty("totalReceipts").GetInt32().Should().Be(2);
        log2.GetProperty("interruptedRetrievalIds").GetArrayLength().Should().Be(0);
        log2.GetProperty("receipts")[0].GetProperty("actor").GetString().Should().Be("ops-lead");
    }

    [Fact]
    public async Task StorageUsage_IsReadOnly_AndSeparatesRecordsFromMarketData()
    {
        var market = Path.Combine(StorageRoot, "hot", "SPY", "Trade", "2024-01-02.jsonl");
        var ledger = Path.Combine(StorageRoot, "ledger", "journal.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(market)!);
        Directory.CreateDirectory(Path.GetDirectoryName(ledger)!);
        await File.WriteAllBytesAsync(market, new byte[64]);
        await File.WriteAllBytesAsync(ledger, new byte[16]);
        await using var app = await CreateAppAsync(UserPermission.ViewDiagnostics, actor: "viewer");
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(UiApiRoutes.StorageLifecycleStorageUsage);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        report.GetProperty("totalBytes").GetInt64().Should().Be(80);
        var classes = report.GetProperty("classes").EnumerateArray()
            .ToDictionary(static c => c.GetProperty("informationClass").GetString()!, static c => c.GetProperty("bytes").GetInt64());
        classes["MarketData"].Should().Be(64);
        classes["FinancialAndOperationalRecords"].Should().Be(16);
        report.GetProperty("marketData").GetProperty("logicalPartitions").GetInt32().Should().Be(1);
        File.Exists(market).Should().BeTrue();
    }

    private RetentionScopeFile WriteCandidate(string symbol)
    {
        var relative = $"{symbol}/Trade/2024-01-02.jsonl";
        var path = Path.Combine(StorageRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = "{\"price\":123.4501,\"quantity\":8}\n"u8.ToArray();
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-100));
        return new(relative, bytes.Length, Sha256Digest.Compute(bytes), symbol, "Tick");
    }

    [Theory]
    [InlineData(LoginSessionMiddleware.AnonymousPrincipalKey)]
    [InlineData(ApiKeyMiddleware.ApiKeyPrincipalKey)]
    public async Task ScopedRetention_RejectsNonSessionManagers(string principalFlag)
    {
        var file = WriteCandidate("SPY");
        var request = new RetentionScopeRequest(StorageRoot, [file]);
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "operator", configured: true, principalFlag: principalFlag);
        using var client = app.GetTestClient();
        var token = await app.Services.GetRequiredService<MarketDataScopedRetention>().PreviewAsync(request, "operator");
        token.PreviewToken.Should().NotBeNull();
        using var preview = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopePreview, request);
        using var execution = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopeExecute, request with { PreviewToken = token.PreviewToken });
        preview.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        execution.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        File.Exists(Path.Combine(StorageRoot, file.RelativePath)).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(StorageRoot)).Should().BeFalse();
    }

    [Theory]
    [InlineData("IB", "Tick")]
    [InlineData("SPY", "Bar")]
    public async Task ScopedPreview_RejectsDisagreementWithDesktopPolicyIdentity(string symbol, string dataType)
    {
        var file = WriteCandidate("SPY");
        var request = new RetentionScopeRequest(StorageRoot, [file with { Symbol = symbol, DataType = dataType }]);
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "operator", configured: true);
        var result = await app.Services.GetRequiredService<MarketDataScopedRetention>().PreviewAsync(request, "operator");
        result.PreviewToken.Should().BeNull();
        result.Files.Single().Reason.Should().Contain("disagree");
        File.Exists(Path.Combine(StorageRoot, file.RelativePath)).Should().BeTrue();
    }

    [Fact]
    public async Task ReviewedScope_OnlyDeletesTheNamedPartition_RecordsActorAndRefusesReplay()
    {
        var requested = WriteCandidate("SPY");
        var unrelated = WriteCandidate("QQQ");
        var request = new RetentionScopeRequest(StorageRoot, [requested]);
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "controller", configured: true);
        using var client = app.GetTestClient();

        using var preview = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopePreview, request);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await preview.Content.ReadFromJsonAsync<RetentionScopeResponse>())!.PreviewToken;
        token.Should().NotBeNullOrEmpty();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(StorageRoot)).Should().BeFalse();
        var command = request with { PreviewToken = token };
        using var widened = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopeExecute,
            command with { Files = [requested, unrelated] });
        widened.StatusCode.Should().Be(HttpStatusCode.Conflict);
        File.Exists(Path.Combine(StorageRoot, requested.RelativePath)).Should().BeTrue();

        using var applied = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopeExecute, command);
        applied.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await applied.Content.ReadFromJsonAsync<RetentionScopeResponse>();
        result!.Files.Single().Outcome.Should().Be("Deleted");
        result.Warning.Should().BeNull();
        File.Exists(Path.Combine(StorageRoot, requested.RelativePath)).Should().BeFalse();
        var retained = await File.ReadAllBytesAsync(Path.Combine(StorageRoot, unrelated.RelativePath));
        Sha256Digest.Compute(retained).Should().Be(unrelated.Sha256);
        using var replay = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopeExecute, command);
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var receipts = await new MarketDataDispositionReceiptLog(StorageRoot).ReadAllAsync();
        receipts.Should().HaveCount(2);
        receipts.Should().OnlyContain(receipt => receipt.ReceiptId == result.ReceiptId &&
            receipt.Policy.Explanation.Contains("controller") && receipt.Files.Single().ContentSha256 == requested.Sha256);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("correction")]
    [InlineData("restart")]
    [InlineData("expiry")]
    public async Task ScopedExecution_RejectsStalePreviewWithoutDeletingOtherFiles(string change)
    {
        var first = WriteCandidate("IWM");
        var second = WriteCandidate("SPY");
        var request = new RetentionScopeRequest(StorageRoot, [first, second]);
        var clock = new TestClock();
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "controller", configured: true, clock);
        var service = app.Services.GetRequiredService<MarketDataScopedRetention>();
        var preview = await service.PreviewAsync(request, "controller");
        preview.PreviewToken.Should().NotBeNull();
        var execute = request with { PreviewToken = preview.PreviewToken };
        (await service.ExecuteAsync(execute, "different-actor")).Should().BeNull();

        if (change == "hold")
            await new FileMarketDataPreservationHoldStore(StorageRoot).PlaceAsync(
                new MarketDataPreservationHoldRequest("Correction under review", ["SPY"]), "reviewer");
        if (change == "correction")
        {
            var path = Path.Combine(StorageRoot, second.RelativePath);
            var stamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, File.ReadAllText(path).Replace("123.4501", "123.4502"));
            File.SetLastWriteTimeUtc(path, stamp);
        }
        if (change == "expiry")
            clock.Offset = TimeSpan.FromMinutes(11);
        if (change == "restart")
            service = ActivatorUtilities.CreateInstance<MarketDataScopedRetention>(app.Services);
        (await service.ExecuteAsync(execute, "controller")).Should().BeNull();
        request.Files.Should().OnlyContain(file => File.Exists(Path.Combine(StorageRoot, file.RelativePath)));
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(StorageRoot)).Should().BeFalse();
    }

    [Fact]
    public async Task ScopedRetention_RefusesUntrustedScopeAndMissingAuthority()
    {
        var file = WriteCandidate("SPY");
        var request = new RetentionScopeRequest(StorageRoot, [file]);
        await using var app = await CreateAppAsync(UserPermission.ManageStorage, "operator", configured: true);
        using var client = app.GetTestClient();
        foreach (var invalid in new[]
        {
            request with { Files = [file, file] }, request with { Files = [] }, request with { RootPath = TestDataRoot },
            request with { Files = [file with { RelativePath = "../other.jsonl" }] },
            request with { Files = [file with { RelativePath = "ledger/Trade/2024-01-02.jsonl" }] }
        })
        {
            using var denied = await client.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopePreview, invalid);
            denied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        await using var noPolicy = await CreateAppAsync(UserPermission.ManageStorage, "operator");
        using var noPolicyClient = noPolicy.GetTestClient();
        using var noPolicyPreview = await noPolicyClient.PostAsJsonAsync(UiApiRoutes.StorageLifecycleScopePreview, request);
        noPolicyPreview.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        await using var viewer = await CreateAppAsync(UserPermission.ViewDiagnostics, "read-only", configured: true);
        using var viewerClient = viewer.GetTestClient();
        foreach (var route in new[] { UiApiRoutes.StorageLifecycleScopeExecute, UiApiRoutes.StorageLifecycleScopePreview })
        {
            using var denied = await viewerClient.PostAsJsonAsync(route, request);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        File.Exists(Path.Combine(StorageRoot, file.RelativePath)).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(StorageRoot)).Should().BeFalse();
    }

    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    private string StorageRoot => Path.Combine(TestDataRoot, "data");

    private async Task<WebApplication> CreateAppAsync(UserPermission permissions, string? actor, bool configured = false, TimeProvider? clock = null, string? principalFlag = null)
    {
        Directory.CreateDirectory(StorageRoot);
        var options = new StorageOptions
        {
            RootPath = StorageRoot,
            RetentionDays = configured ? 30 : null,
            Tiering = new TieringOptions
            {
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = Path.Combine(StorageRoot, "hot") },
                    new TierConfig { Name = "Warm", Path = Path.Combine(StorageRoot, "warm"), Compression = CompressionCodec.Gzip }
                ]
            }
        };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Substitute.For<IStorageSearchService>());
        builder.Services.AddSingleton(Substitute.For<IFileMaintenanceService>());
        builder.Services.AddSingleton(Substitute.For<ITierMigrationService>());
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<MarketDataScopedRetention>();
        if (clock is not null)
            builder.Services.AddSingleton(clock);
        if (configured)
        {
            var source = Substitute.For<IMarketDataDependencySource>();
            source.Name.Returns("fixture");
            source.ScanAsync(Arg.Any<CancellationToken>()).Returns(
                new MarketDataDependencyScan("fixture", MarketDataDependencyCoverageStatus.Complete, []));
            builder.Services.AddSingleton(source);
        }
        builder.Services.AddSingleton<IMarketDataPreservationHoldStore>(new FileMarketDataPreservationHoldStore(StorageRoot));
        builder.Services.AddSingleton(sp => new MarketDataDispositionAssessor(
            options, sp.GetRequiredService<IMarketDataPreservationHoldStore>(), sp.GetServices<IMarketDataDependencySource>()));
        builder.Services.AddRateLimiter(settings => settings.AddPolicy(UiEndpoints.MutationRateLimitPolicy,
            _ => RateLimitPartition.GetNoLimiter<string>("storage-lifecycle-test")));
        var app = builder.Build();
        app.UseRateLimiter();
        app.Use((context, next) =>
        {
            if (principalFlag is not null)
                context.Items[principalFlag] = true;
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
