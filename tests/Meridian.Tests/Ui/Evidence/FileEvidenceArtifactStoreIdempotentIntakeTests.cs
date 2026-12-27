using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.ProcessTestHelper;
using Meridian.Ui.Shared.Evidence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui.Evidence;

public sealed class FileEvidenceArtifactStoreIdempotentIntakeTests : IDisposable
{
    private const string Key = "synthetic-retained-bond-calculation";
    private const string Tenant = "synthetic-valuation-tenant";
    private const string Scope = "synthetic-valuation-company";
    private const string Content = "{\"cleanMarketValue\":\"980000.00\",\"settlementAccruedInterest\":\"15000.00\",\"marketOverBookDifference\":\"10000.00\"}";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-intake-once-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(45));
    private string EvidenceRoot => Path.Combine(_root, "workstation", "evidence");
    private string VaultRoot => Path.Combine(EvidenceRoot, "_vault");
    private string MarkerPath => Directory.EnumerateFiles(Path.Combine(EvidenceRoot, "_idempotent-intake"), "*.json").Single();
    private static EvidenceVaultIntakeRequestDto Request() => new(
        "instrument", "60000000-0000-0000-0000-000000000001", "asset-position-valuation", "synthetic-valuation.json",
        Convert.ToBase64String(Encoding.UTF8.GetBytes(Content)), "application/json",
        SourceSystem: "Meridian.AssetPositionValuation", SourceReference: Key,
        Linkage: new("synthetic-bond-position", Key, null, null, null))
    {
        TenantId = Tenant,
        Scope = Scope,
        Classification = EvidenceDocumentClassificationDto.ValuationSupport,
        ExpectedContentHashSha256 = Sha256Digest.ComputeUtf8(Content)
    };

    [Fact]
    public async Task ConcurrentStoreInstances_RetainOnePublicationAndOneCompletedReceipt()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token)));

        results.Select(result => result.VaultId).Distinct().Should().ContainSingle();
        results.Select(result => result.Documents.Single().DocumentId).Distinct().Should().ContainSingle();
        Directory.EnumerateFiles(VaultRoot, "*.json").Should().ContainSingle();
        Directory.EnumerateDirectories(VaultRoot).Should().ContainSingle();
        var marker = await ReadMarkerAsync();
        marker["PlannedVaultId"]!.GetValue<string>().Should().Be(results[0].VaultId);
        marker["VaultId"]!.GetValue<string>().Should().Be(results[0].VaultId);
        (await Store().VerifyIntakeReceiptAsync(Request(), Key, results[0].VaultId, _timeout.Token)).Should().BeTrue();
    }

    [Fact]
    public async Task LostResponseAfterPublication_RestartCompletesReceiptWithoutChangingPublishedBytes()
    {
        var pending = await PublishWithoutCompletingReceiptAsync();
        var before = PublishedBytes();

        var recovered = await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);

        recovered.VaultId.Should().Be(pending.VaultId);
        recovered.RetainedAt.Should().Be(pending.CapturedAt);
        AssertPublishedUnchanged(before);
        (await Store().VerifyIntakeReceiptAsync(Request(), Key, recovered.VaultId, _timeout.Token)).Should().BeTrue();
        var reopened = await Store().TryGetVaultIdentityAsync(recovered.VaultId, Tenant, Scope, _timeout.Token);
        reopened!.Documents.Single().SourceHashSha256.Should().Be(Sha256Digest.ComputeUtf8(Content));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("manifest")]
    [InlineData("content")]
    public async Task PendingReceiptWithCorruptPublishedEvidence_RefusesAndPreservesEveryFile(string damaged)
    {
        var pending = await PublishWithoutCompletingReceiptAsync();
        var identity = (await Store().TryGetVaultIdentityAsync(pending.VaultId, Tenant, Scope, _timeout.Token))!;
        var path = damaged switch
        {
            "index" => Path.Combine(VaultRoot, pending.VaultId + ".json"),
            "manifest" => Path.Combine(_root, identity.ManifestPath),
            _ => Path.Combine(_root, identity.Artifacts.Single().RelativePath)
        };
        await File.WriteAllTextAsync(path, "{ corrupt retained evidence", _timeout.Token);
        var before = PublishedBytes();
        var originalMarker = await File.ReadAllTextAsync(MarkerPath, _timeout.Token);

        var retry = () => Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);
        await retry.Should().ThrowAsync<InvalidOperationException>().WithMessage("*restore*");

        AssertPublishedUnchanged(before);
        (await File.ReadAllTextAsync(MarkerPath, _timeout.Token)).Should().Be(originalMarker);
        (await Store().VerifyIntakeReceiptAsync(Request(), Key, pending.VaultId, _timeout.Token)).Should().BeFalse();
    }

    [Fact]
    public async Task PendingReceiptWithUnownedOrphanAndMissingIndex_CannotPublishAnotherVaultOrOverwriteOrphan()
    {
        var pending = await PublishWithoutCompletingReceiptAsync();
        File.Delete(Path.Combine(VaultRoot, pending.VaultId + ".json"));
        var before = PublishedBytes();
        var originalMarker = await File.ReadAllTextAsync(MarkerPath, _timeout.Token);

        var retry = () => Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);
        await retry.Should().ThrowAsync<IOException>().WithMessage("*replace an existing*");

        AssertPublishedUnchanged(before);
        Directory.EnumerateFiles(VaultRoot, "*.json").Should().BeEmpty();
        Directory.EnumerateDirectories(VaultRoot).Should().ContainSingle();
        (await File.ReadAllTextAsync(MarkerPath, _timeout.Token)).Should().Be(originalMarker);
    }

    [Fact]
    public async Task PendingReceiptBeforePublication_RetryUsesTheOriginalPlannedIdentityAndTimestamp()
    {
        var pending = await ClaimPlanBeforeContentFailureAsync();

        var retained = await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);

        retained.VaultId.Should().Be(pending.VaultId);
        retained.RetainedAt.Should().Be(pending.CapturedAt);
        Directory.EnumerateFiles(VaultRoot, "*.json").Should().ContainSingle();
        (await Store().VerifyRetainedContentAsync(retained.VaultId, Tenant, Scope, _timeout.Token)).Should().BeTrue();
    }

    [Fact]
    public async Task PendingReceiptWithOwnedAbandonedAttempt_UsesExistingQuotaRecoveryAndOriginalTarget()
    {
        var pending = await ClaimPlanBeforeContentFailureAsync();
        var attempt = "70000000000000000000000000000001";
        var package = Path.Combine(VaultRoot, pending.VaultId);
        var manifest = Path.Combine(package, $"{pending.CapturedAt:yyyyMMddTHHmmssfffZ}-intake-manifest.json");
        var staging = Path.Combine(EvidenceRoot, "_staging", attempt);
        var quota = Path.Combine(_root, "workstation", "evidence-quota");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(quota);
        await File.WriteAllTextAsync(Path.Combine(package, "partial-orphan.dat"), "unpublished owned bytes", _timeout.Token);
        await File.WriteAllTextAsync(manifest, "unpublished partial manifest", _timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(staging, "publication.json"), JsonSerializer.Serialize(new
        { PackagePath = package, ManifestPath = manifest, IndexPath = package + ".json" }), _timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(quota, attempt + ".json"), JsonSerializer.Serialize(new
        { id = attempt, tenantId = Tenant, reservedBytes = 4096, writtenBytes = 128, preparedBytes = 0, artifactCount = 1 }), _timeout.Token);

        var recovered = await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);

        recovered.VaultId.Should().Be(pending.VaultId);
        recovered.RetainedAt.Should().Be(pending.CapturedAt);
        File.Exists(Path.Combine(package, "partial-orphan.dat")).Should().BeFalse();
        File.Exists(Path.Combine(quota, attempt + ".json")).Should().BeFalse();
        Directory.Exists(staging).Should().BeFalse();
        Directory.EnumerateFiles(VaultRoot, "*.json").Should().ContainSingle();
        (await Store().VerifyRetainedContentAsync(recovered.VaultId, Tenant, Scope, _timeout.Token)).Should().BeTrue();
    }

    [Theory]
    [InlineData("legacy-pending")]
    [InlineData("default-time")]
    [InlineData("non-utc-time")]
    [InlineData("planned-mismatch")]
    [InlineData("completed-mismatch")]
    public async Task MissingOrInconsistentPublicationPlan_FailsClosed(string defect)
    {
        var pending = await PublishWithoutCompletingReceiptAsync();
        var marker = await ReadMarkerAsync();
        switch (defect)
        {
            case "legacy-pending":
                marker.Remove("CapturedAt");
                marker.Remove("PlannedVaultId");
                break;
            case "default-time":
                marker["CapturedAt"] = default(DateTimeOffset).ToString("O");
                break;
            case "non-utc-time":
                marker["CapturedAt"] = pending.CapturedAt.ToOffset(TimeSpan.FromHours(1)).ToString("O");
                break;
            case "planned-mismatch":
                marker["PlannedVaultId"] = "ev-ffffffffffffffffffffffff";
                break;
            case "completed-mismatch":
                marker["VaultId"] = "ev-ffffffffffffffffffffffff";
                break;
        }
        await File.WriteAllTextAsync(MarkerPath, marker.ToJsonString(), _timeout.Token);
        var before = PublishedBytes();

        var retry = () => Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);
        await retry.Should().ThrowAsync<InvalidOperationException>().WithMessage("*publication identity*");

        AssertPublishedUnchanged(before);
        var claimedId = marker["VaultId"]?.GetValue<string>() ?? pending.VaultId;
        (await Store().VerifyIntakeReceiptAsync(Request(), Key, claimedId, _timeout.Token)).Should().BeFalse();
    }

    [Fact]
    public async Task CompletedReceipt_RestartReusesOriginalAndRejectsChangedProvenance()
    {
        var retained = await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);
        var before = PublishedBytes();
        (await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token)).VaultId.Should().Be(retained.VaultId);
        var changed = () => Store().RetainIntakeOnceAsync(Request() with { SourceReference = "synthetic-correction" }, Key, _timeout.Token);
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different content or provenance*");
        AssertPublishedUnchanged(before);
    }

    [Fact]
    public async Task KilledProcessAfterIndexPublication_ReleasesLeaseAndReopensOriginalOnRestart()
    {
        Directory.CreateDirectory(_root);
        var requestFile = Path.Combine(_root, "synthetic-request.json");
        var ready = Path.Combine(_root, "published.ready");
        await File.WriteAllTextAsync(requestFile, JsonSerializer.Serialize(Request()), _timeout.Token);
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[]
        {
            "exec", "--depsfile", Path.Combine(AppContext.BaseDirectory, "Meridian.Tests.deps.json"),
            "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "Meridian.Tests.runtimeconfig.json"),
            typeof(ProcessTestHelperMarker).Assembly.Location, "evidence-intake-publish-and-wait", _root, requestFile, Key, ready
        })
            start.ArgumentList.Add(argument);
        using var writer = Process.Start(start) ?? throw new InvalidOperationException("Synthetic evidence writer did not start.");
        try
        {
            while (!File.Exists(ready))
            {
                if (writer.HasExited)
                    throw new InvalidOperationException(await writer.StandardError.ReadToEndAsync(_timeout.Token));
                await Task.Delay(20, _timeout.Token);
            }
            var pending = await PendingPlanAsync();
            var before = PublishedBytes();
            Directory.EnumerateFiles(VaultRoot, "*.json").Should().ContainSingle();
            using (var blocked = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                var concurrentRetry = () => Store().RetainIntakeOnceAsync(Request(), Key, blocked.Token);
                await concurrentRetry.Should().ThrowAsync<OperationCanceledException>("the original process still owns the exact intake key");
            }
            writer.Kill(entireProcessTree: true);
            await writer.WaitForExitAsync(_timeout.Token);

            var recovered = await Store().RetainIntakeOnceAsync(Request(), Key, _timeout.Token);

            recovered.VaultId.Should().Be(pending.VaultId);
            recovered.RetainedAt.Should().Be(pending.CapturedAt);
            AssertPublishedUnchanged(before);
            (await Store().VerifyIntakeReceiptAsync(Request(), Key, recovered.VaultId, _timeout.Token)).Should().BeTrue();
        }
        finally
        {
            if (!writer.HasExited)
            { writer.Kill(entireProcessTree: true); await writer.WaitForExitAsync(); }
        }
    }

    private FileEvidenceArtifactStore Store(ILogger<FileEvidenceArtifactStore>? logger = null)
        => new(_root, logger ?? NullLogger<FileEvidenceArtifactStore>.Instance);

    private async Task<(string VaultId, DateTimeOffset CapturedAt)> PublishWithoutCompletingReceiptAsync()
    {
        var write = () => Store(new LostResponseLogger()).RetainIntakeOnceAsync(Request(), Key, _timeout.Token);
        await write.Should().ThrowAsync<IOException>().WithMessage("Synthetic response lost after publication.");
        return await PendingPlanAsync();
    }

    private async Task<(string VaultId, DateTimeOffset CapturedAt)> ClaimPlanBeforeContentFailureAsync()
    {
        var invalidContent = Request() with { ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("wrong synthetic bytes")) };
        var write = () => Store().RetainIntakeOnceAsync(invalidContent, Key, _timeout.Token);
        await write.Should().ThrowAsync<ArgumentException>().WithMessage("*does not match the expected SHA-256 hash*");
        return await PendingPlanAsync();
    }

    private async Task<JsonObject> ReadMarkerAsync()
        => JsonNode.Parse(await File.ReadAllTextAsync(MarkerPath, _timeout.Token))!.AsObject();

    private async Task<(string VaultId, DateTimeOffset CapturedAt)> PendingPlanAsync()
    {
        var marker = await ReadMarkerAsync();
        marker["VaultId"].Should().BeNull("publication must not claim a completed receipt before it returns");
        var capturedAt = marker["CapturedAt"]!.GetValue<DateTimeOffset>();
        capturedAt.Should().NotBe(default).And.HaveOffset(TimeSpan.Zero);
        return (marker["PlannedVaultId"]!.GetValue<string>(), capturedAt);
    }

    private Dictionary<string, byte[]> PublishedBytes() => Directory.Exists(VaultRoot)
        ? Directory.EnumerateFiles(VaultRoot, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes)
        : [];

    private void AssertPublishedUnchanged(Dictionary<string, byte[]> before)
    {
        var after = PublishedBytes();
        after.Keys.Should().BeEquivalentTo(before.Keys, "a retry must not create another retained publication");
        foreach (var file in before)
            after[file.Key].Should().Equal(file.Value);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class LostResponseLogger : ILogger<FileEvidenceArtifactStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Retained evidence vault intake ", StringComparison.Ordinal))
                throw new IOException("Synthetic response lost after publication.");
        }
    }
}
