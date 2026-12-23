using FluentAssertions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Pins the two file rules the strategy stores share: the reconciliation mutation lease
/// (<see cref="ReconciliationMutationLease"/>) and how an append-only history is opened
/// (<see cref="JsonlHistoryFile"/>).
/// </summary>
public sealed class StrategyFileSeamTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-strategy-file-seams-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task ALease_IsExclusive_AndTheNextWriterGetsItOnlyAfterRelease()
    {
        var lockPath = Path.Combine(_root.FullName, "mutation.lock");
        var first = await ReconciliationMutationLease.AcquireAsync(lockPath, CancellationToken.None);

        var second = ReconciliationMutationLease.AcquireAsync(lockPath, CancellationToken.None);
        await Task.Delay(150);
        second.IsCompleted.Should().BeFalse("the first writer still holds the lease");

        await first.DisposeAsync();
        await using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(10));

        acquired.CanWrite.Should().BeTrue();
        File.Exists(lockPath).Should().BeTrue("the lock file is never deleted");
    }

    [Fact]
    public async Task AWaitingWriter_StopsOnlyWhenCancelled()
    {
        var lockPath = Path.Combine(_root.FullName, "mutation.lock");
        await using var held = await ReconciliationMutationLease.AcquireAsync(lockPath, CancellationToken.None);
        using var cts = new CancellationTokenSource();

        var waiting = ReconciliationMutationLease.AcquireAsync(lockPath, cts.Token);
        await Task.Delay(150);
        waiting.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();

        var wait = async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AnAlreadyCancelledCaller_DoesNotTakeAFreeLease()
    {
        var lockPath = Path.Combine(_root.FullName, "mutation.lock");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var acquire = async () => await ReconciliationMutationLease.AcquireAsync(lockPath, cts.Token);

        await acquire.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(lockPath).Should().BeFalse();
    }

    [Fact]
    public void AMissingHistoryFile_OrDirectory_IsAnEmptyStore()
    {
        var missingFile = Path.Combine(_root.FullName, "history.jsonl");
        var missingDirectory = Path.Combine(_root.FullName, "absent", "history.jsonl");

        JsonlHistoryFile.OpenOrNull(missingFile).Should().BeNull();
        JsonlHistoryFile.OpenOrNull(missingDirectory).Should().BeNull();
        JsonlHistoryFile.IsAbsent(missingFile).Should().BeTrue();
        JsonlHistoryFile.IsAbsent(missingDirectory).Should().BeTrue();
    }

    [Fact]
    public async Task AnExistingHistory_IsOpenedForReading_WhileAWriterAppends()
    {
        var path = Path.Combine(_root.FullName, "history.jsonl");
        await File.WriteAllTextAsync(path, "{\"a\":1}\n");
        await using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        JsonlHistoryFile.IsAbsent(path).Should().BeFalse();
        await using var stream = JsonlHistoryFile.OpenOrNull(path);

        stream.Should().NotBeNull();
        stream!.CanRead.Should().BeTrue();
        stream.CanWrite.Should().BeFalse();
        using var reader = new StreamReader(stream);
        (await reader.ReadLineAsync()).Should().Be("{\"a\":1}");
    }

    [Fact]
    public void AHistoryThatExistsButCannotBeOpened_Throws_AndIsNeverReadAsEmpty()
    {
        // A directory where the history file should be: it exists and cannot be opened as a file.
        var path = Path.Combine(_root.FullName, "history.jsonl");
        Directory.CreateDirectory(path);

        var open = () => JsonlHistoryFile.OpenOrNull(path);
        var absent = () => JsonlHistoryFile.IsAbsent(path);

        open.Should().Throw<Exception>().Which.Should().NotBeOfType<FileNotFoundException>();
        absent.Should().Throw<Exception>();
    }
}
