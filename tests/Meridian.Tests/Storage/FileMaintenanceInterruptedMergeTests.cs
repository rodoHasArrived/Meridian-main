using FluentAssertions;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Services;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// DL-47: a merge publishes one file and then deletes its sources. Whatever interrupts it, the next
/// run must leave every event stored exactly once.
/// </summary>
public sealed class FileMaintenanceInterruptedMergeTests : TempDirectoryAsyncTestBase
{
    private const string Partition = "SPY_trade_20260101";

    private string PlanDirectory => Path.Combine(TestDataRoot, "_lifecycle", "merge-plans");

    [Theory]
    [InlineData("planned", 0)]
    [InlineData("published", 0)]
    [InlineData("retiring:", 0)]
    [InlineData("retiring:", 1)]
    [InlineData("retiring:", 2)]
    public async Task NextRun_AfterCrashAtEveryStep_StoresEachEventOnce(string step, int skip)
    {
        var sources = await WriteFragmentsAsync(3);
        await CrashAsync(step, skip);
        Directory.GetFiles(PlanDirectory).Should().ContainSingle("an unfinished merge must be on record");

        var result = await Maintenance().DefragmentAsync(new DefragOptions());

        result.Errors.Should().BeEmpty();
        (await EventsAsync()).Should().Equal("{\"sequence\":0}", "{\"sequence\":1}", "{\"sequence\":2}");
        sources.Should().OnlyContain(path => !File.Exists(path));
        Directory.GetFiles(PlanDirectory).Should().BeEmpty();
    }

    [Fact]
    public async Task NextRun_WhenAnEventArrivedAfterTheCrash_KeepsItAndRemovesOnlyTheMergedPart()
    {
        var sources = await WriteFragmentsAsync(2);
        await CrashAsync("published");
        await File.AppendAllTextAsync(sources[0], "{\"sequence\":9}\n");

        var result = await Maintenance().DefragmentAsync(new DefragOptions());

        result.Errors.Should().BeEmpty();
        (await EventsAsync()).Should().Equal("{\"sequence\":0}", "{\"sequence\":1}", "{\"sequence\":9}");
        (await File.ReadAllTextAsync(sources[0])).Should().Be("{\"sequence\":9}\n");
    }

    [Fact]
    public async Task NextRun_WhenTheSourceNameWasReused_KeepsTheNewFileAndSaysSo()
    {
        var sources = await WriteFragmentsAsync(2);
        await CrashAsync("retiring:", skip: 1);
        File.Exists(sources[0]).Should().BeFalse("the crash came after the first delete");
        await File.WriteAllTextAsync(sources[0], "{\"sequence\":77,\"late\":true}\n");

        var result = await Maintenance().DefragmentAsync(new DefragOptions());

        result.Errors.Should().ContainSingle(error => error.Contains(sources[0], StringComparison.Ordinal));
        (await EventsAsync()).Should().BeEquivalentTo(
            "{\"sequence\":0}", "{\"sequence\":1}", "{\"sequence\":77,\"late\":true}");
        Directory.GetFiles(PlanDirectory).Should().BeEmpty();
    }

    [Fact]
    public async Task NextRun_WhenTheMergedFileIsDamaged_DeletesNothing()
    {
        var sources = await WriteFragmentsAsync(2);
        await CrashAsync("published");
        var merged = Directory.GetFiles(TestDataRoot, "*.jsonl").Except(sources).Should().ContainSingle().Subject;
        await File.WriteAllTextAsync(merged, "{\"sequence\":0}\n");

        var result = await Maintenance().DefragmentAsync(new DefragOptions());

        result.Errors.Should().ContainSingle(error => error.Contains("does not hold the planned content", StringComparison.Ordinal));
        sources.Should().OnlyContain(path => File.Exists(path));
        Directory.GetFiles(PlanDirectory).Should().ContainSingle("the merge still needs attention");
    }

    [Fact]
    public async Task NextRun_WhileAWriterHoldsASource_ReportsItAndFinishesLater()
    {
        var sources = await WriteFragmentsAsync(2);
        await CrashAsync("published");
        using (await JsonlWriteFence.EnterWriteAsync(sources[0], CancellationToken.None))
        {
            var blocked = await Maintenance().DefragmentAsync(new DefragOptions());
            blocked.Errors.Should().ContainSingle(error => error.Contains("may appear twice", StringComparison.Ordinal));
            blocked.MergeGroupsAttempted.Should().Be(0, "files of an unfinished merge must not be merged again");
        }

        (await Maintenance().DefragmentAsync(new DefragOptions())).Errors.Should().BeEmpty();
        (await EventsAsync()).Should().Equal("{\"sequence\":0}", "{\"sequence\":1}");
    }

    [Fact]
    public async Task FailedDelete_IsAnErrorAndTheNextRunRetriesIt()
    {
        var sources = await WriteFragmentsAsync(2);
        var service = Maintenance();
        service.DefragCheckpoint = step =>
        {
            if (step == $"retiring:{sources[0]}")
                throw new UnauthorizedAccessException("denied");
        };

        var failed = await service.DefragmentAsync(new DefragOptions());

        failed.MergeGroupsAttempted.Should().Be(1);
        failed.MergeGroupsSucceeded.Should().Be(0);
        failed.FilesDeleted.Should().Be(1);
        failed.Errors.Should().ContainSingle(error => error.Contains(sources[0], StringComparison.Ordinal));

        var retried = await Maintenance().DefragmentAsync(new DefragOptions());
        retried.Errors.Should().BeEmpty();
        retried.FilesDeleted.Should().Be(1);
        (await EventsAsync()).Should().Equal("{\"sequence\":0}", "{\"sequence\":1}");
    }

    [Fact]
    public async Task OtherMaintenance_LeavesFilesOfAnUnfinishedMergeAlone()
    {
        var sources = await WriteFragmentsAsync(2);
        await CrashAsync("published");
        var before = Directory.GetFiles(TestDataRoot, "*.jsonl").Order().ToArray();

        await Maintenance().CompressAsync(new FileCompressionOptions());

        Directory.GetFiles(TestDataRoot, "*.jsonl").Order().Should().Equal(before);
        Directory.GetFiles(TestDataRoot, "*.gz").Should().BeEmpty();
        sources.Should().OnlyContain(path => File.Exists(path));
    }

    [Fact]
    public async Task DryRun_DoesNotTouchAnUnfinishedMerge()
    {
        await WriteFragmentsAsync(2);
        await CrashAsync("published");
        var before = Directory.GetFiles(TestDataRoot, "*.jsonl").Order().ToArray();

        await Maintenance().DefragmentAsync(new DefragOptions(DryRun: true));

        Directory.GetFiles(TestDataRoot, "*.jsonl").Order().Should().Equal(before);
        Directory.GetFiles(PlanDirectory).Should().ContainSingle();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"version\":1,\"planId\":\"11111111-1111-1111-1111-111111111111\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\",\"merged\":{\"path\":\"../outside.jsonl\",\"length\":0,\"sha256\":\"\"},\"sources\":[{\"path\":\"a.jsonl\",\"length\":0,\"sha256\":\"\"}]}")]
    public async Task DamagedPlan_IsReportedAndDoesNotStopOtherMerges(string content)
    {
        await WriteFragmentsAsync(2);
        Directory.CreateDirectory(PlanDirectory);
        await File.WriteAllTextAsync(Path.Combine(PlanDirectory, "bad.json"), content);

        var result = await Maintenance().DefragmentAsync(new DefragOptions());

        result.Errors.Should().ContainSingle(error => error.Contains("bad.json", StringComparison.Ordinal));
        result.MergeGroupsSucceeded.Should().Be(1);
        (await EventsAsync()).Should().Equal("{\"sequence\":0}", "{\"sequence\":1}");
    }

    [Fact]
    public async Task Merge_KeepsBytesAndDropsOnlyALeadingByteOrderMark()
    {
        var sources = await WriteFragmentsAsync(2);
        byte[] second = [0xEF, 0xBB, 0xBF, .. "{\"n\":\"caf\u00e9\"}"u8];
        await File.WriteAllBytesAsync(sources[1], second);
        File.SetLastWriteTimeUtc(sources[1], DateTime.UtcNow.AddDays(-2));

        (await Maintenance().DefragmentAsync(new DefragOptions())).Errors.Should().BeEmpty();

        var merged = Directory.GetFiles(TestDataRoot, "*.jsonl").Should().ContainSingle().Subject;
        (await File.ReadAllBytesAsync(merged)).Should().Equal("{\"sequence\":0}\n{\"n\":\"caf\u00e9\"}\n"u8.ToArray());
    }

    private FileMaintenanceService Maintenance() => new(new StorageOptions
    {
        RootPath = TestDataRoot,
        NamingConvention = FileNamingConvention.Flat
    });

    // The exception type is one the merge does not handle per file, so files stay as a crash leaves them.
    private async Task CrashAsync(string step, int skip = 0)
    {
        var service = Maintenance();
        service.DefragCheckpoint = reached =>
        {
            if (reached.StartsWith(step, StringComparison.Ordinal) && skip-- == 0)
                throw new InvalidOperationException("simulated crash");
        };
        (await service.DefragmentAsync(new DefragOptions())).Errors
            .Should().ContainSingle(error => error.Contains("simulated crash", StringComparison.Ordinal));
    }

    private async Task<string[]> WriteFragmentsAsync(int count)
    {
        var paths = new string[count];
        for (var i = 0; i < count; i++)
        {
            var suffix = i == 0 ? string.Empty : $".merged-{new string((char)('0' + i), 32)}";
            paths[i] = Path.Combine(TestDataRoot, Partition + suffix + ".jsonl");
            await File.WriteAllTextAsync(paths[i], $"{{\"sequence\":{i}}}\n");
            File.SetLastWriteTimeUtc(paths[i], DateTime.UtcNow.AddDays(-2));
        }
        return paths;
    }

    private async Task<string[]> EventsAsync()
    {
        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(TestDataRoot, "*.jsonl"))
            lines.AddRange(await File.ReadAllLinesAsync(file));
        return lines.Order(StringComparer.Ordinal).ToArray();
    }
}
