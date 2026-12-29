using System.Text.Json;
using Meridian.Storage.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.Services;

/// <summary>
/// Archive health used to probe <c>/api/archive/health</c>, a route the host never mapped, before
/// falling back to the local calculation, and it dropped the caller's cancellation token on the way.
/// Health is now calculated locally only, and cancellation reaches the calculation.
/// </summary>
public sealed class ArchiveHealthServiceTests
{
    [Fact]
    public async Task GetHealthStatusAsync_WhenRefreshIsCancelled_ThrowsInsteadOfCalculating()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ArchiveHealthService.Instance.GetHealthStatusAsync(forceRefresh: true, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task VerifyAuditChainAsync_WhenCancelled_ThrowsBeforeLoadingConfiguration()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ArchiveHealthService.Instance.VerifyAuditChainAsync(cts.Token);

        var exception = await act.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task VerifyAuditChainAsync_WithRetainedEvidence_VerifiesEntriesAndReportsSecondSourceTampering()
    {
        var storageRoot = Path.Combine(Path.GetTempPath(), $"meridian-archive-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageRoot);
        try
        {
            var firstSource = Path.Combine(storageRoot, "first.jsonl");
            var secondSource = Path.Combine(storageRoot, "second.jsonl");
            await File.WriteAllTextAsync(firstSource, "{\"symbol\":\"SYNTH-A\",\"price\":101.25,\"quantity\":10}\n");
            await File.WriteAllTextAsync(secondSource, "{\"symbol\":\"SYNTH-B\",\"price\":202.50,\"quantity\":20}\n");
            var auditChain = new AuditChainService();
            await auditChain.AppendEntryAsync(firstSource);
            await auditChain.AppendEntryAsync(secondSource);
            var chainPath = Path.Combine(storageRoot, "chain.log");
            var retainedChain = await File.ReadAllBytesAsync(chainPath);
            using var secondEntry = JsonDocument.Parse(File.ReadLines(chainPath).Last());
            var secondTimestamp = secondEntry.RootElement.GetProperty("ts").GetDateTimeOffset();

            var valid = await ArchiveHealthService.VerifyAuditChainAsync(storageRoot);

            valid.IsValid.Should().BeTrue();
            valid.EntriesChecked.Should().Be(2);
            valid.FirstTamperPath.Should().BeNull();
            valid.TamperedAt.Should().BeNull();

            const string changedSource = "{\"symbol\":\"SYNTH-B\",\"price\":999.99,\"quantity\":20}\n";
            await File.WriteAllTextAsync(secondSource, changedSource);

            var tampered = await ArchiveHealthService.VerifyAuditChainAsync(storageRoot);

            tampered.IsValid.Should().BeFalse();
            tampered.EntriesChecked.Should().Be(2);
            tampered.FirstTamperPath.Should().Be(secondSource);
            tampered.TamperedAt.Should().Be(secondTimestamp);
            (await File.ReadAllBytesAsync(chainPath)).Should().Equal(retainedChain);
            (await File.ReadAllTextAsync(secondSource)).Should().Be(changedSource);
        }
        finally
        {
            Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public void ServiceSource_DoesNotProbeAServerArchiveHealthRoute()
    {
        var source = File.ReadAllText(GetRepositoryFilePath("src/Meridian.Wpf/Services/ArchiveHealthService.cs"));

        source.Should().NotContain("/api/archive/health", "the host maps no archive health route");
        source.Should().NotContain("HttpClient");
    }

    private static string GetRepositoryFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository file '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }
}
