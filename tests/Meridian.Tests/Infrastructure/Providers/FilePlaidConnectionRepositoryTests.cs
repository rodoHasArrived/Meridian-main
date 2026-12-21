using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Meridian.Storage.Archival;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class FilePlaidConnectionRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"plaid-sync-{Guid.NewGuid():N}");
    private static readonly DateTimeOffset AsOf = new(2026, 4, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TwoWorkers_ExcludeOnlyTheSameItem_AndReleaseAfterCancellation()
    {
        var first = Open();
        var second = Open();
        await using (await first.AcquireItemSyncLeaseAsync("item-A"))
        {
            using var cancel = new CancellationTokenSource();
            var waiting = second.AcquireItemSyncLeaseAsync("ITEM-a", cancel.Token);
            await using var independent = await second.AcquireItemSyncLeaseAsync("item-B");
            waiting.IsCompleted.Should().BeFalse();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        await using var resumed = await second.AcquireItemSyncLeaseAsync("item-A");
    }

    [Fact]
    public async Task RestartAndRelink_PreserveStagedEvidenceAndRejectWrongCursor()
    {
        var first = Open();
        var item = new PlaidItemDto("item-A", "bank", "Bank", PlaidEnvironmentDto.Sandbox,
            PlaidItemStatusDto.Linked, "vault-key", "start", AsOf, null, null, null, null, null);
        var window = Window();
        await first.UpsertItemAsync(item, []);
        await first.BeginTransactionSyncAsync(item.ItemId, "start");
        await first.StageTransactionsAsync(item.ItemId, "start", window);

        var reopened = Open();
        await reopened.UpsertItemAsync(item with { TransactionsCursor = null }, []);
        await reopened.TouchLastSyncAsync(item.ItemId, AsOf.AddHours(1));
        await reopened.UpdateItemStatusAsync(item.ItemId, PlaidItemStatusDto.RequiresUpdate, "ITEM", "PENDING_EXPIRATION", null);
        (await reopened.GetPendingTransactionsAsync(item.ItemId)).Should().BeEquivalentTo(window);
        (await reopened.GetItemAsync(item.ItemId))!.TransactionsSyncIncomplete.Should().BeTrue();

        var staleCommit = () => reopened.CommitTransactionSyncAsync(item.ItemId, "previous", "end", AsOf);
        await staleCommit.Should().ThrowAsync<InvalidOperationException>();
        var wrongWindow = () => reopened.CommitTransactionSyncAsync(item.ItemId, "start", "different", AsOf);
        await wrongWindow.Should().ThrowAsync<InvalidOperationException>();
        (await reopened.GetItemAsync(item.ItemId))!.TransactionsCursor.Should().Be("start");

        await reopened.CommitTransactionSyncAsync(item.ItemId, "start", "end", AsOf.AddHours(2));
        (await first.GetPendingTransactionsAsync(item.ItemId)).Should().BeNull();
        var current = await first.GetItemAsync(item.ItemId);
        current!.TransactionsCursor.Should().Be("end");
        current.TransactionsSyncIncomplete.Should().BeFalse();
        current.Status.Should().Be(PlaidItemStatusDto.RequiresUpdate);
        var unchanged = await first.GetItemAsync(item.ItemId);
        await first.BeginTransactionSyncAsync(item.ItemId, unchanged!.TransactionsCursor);
        await first.CommitTransactionSyncAsync(item.ItemId, "end", "end", AsOf.AddHours(3));
        (await reopened.GetItemAsync(item.ItemId))!.TransactionsSyncIncomplete.Should().BeFalse();
        var file = Directory.GetFiles(Path.Combine(_root, "plaid", "transaction-windows")).Should().ContainSingle().Which;
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task SuccessiveUpdates_RetainThePreviousDeliveryAndItsScopeAfterRestart()
    {
        var repo = Open();
        var item = new PlaidItemDto("item-A", "bank", "Bank", PlaidEnvironmentDto.Sandbox,
            PlaidItemStatusDto.Linked, "vault-key", "start", AsOf, null, null, null, null, null);
        await repo.UpsertItemAsync(item, []);
        await repo.StageTransactionsAsync(item.ItemId, "start", Window());
        await repo.CommitTransactionSyncAsync(item.ItemId, "start", "end", AsOf);

        var next = Window() with
        {
            StartCursor = "end",
            NextCursor = "later",
            Pages = [new PlaidTransactionsSyncResult("later", false, [], [], [], "request-2")]
        };
        await repo.StageTransactionsAsync(item.ItemId, "end", next);
        await repo.CommitTransactionSyncAsync(item.ItemId, "end", "later", AsOf.AddHours(1));

        using var state = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(_root, "plaid", "connections.json")));
        var latest = state.RootElement.GetProperty("completedTransactions").GetProperty(item.ItemId).GetString();
        var archive = Path.Combine(_root, "plaid", "transaction-windows");
        using var last = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(archive, latest + ".json")));
        var previous = last.RootElement.GetProperty("previousCompletedDigest").GetString();
        using var first = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(archive, previous + ".json")));
        first.RootElement.GetProperty("itemId").GetString().Should().Be(item.ItemId);
        first.RootElement.GetProperty("window").GetProperty("pages")[0].GetProperty("requestId").GetString().Should().Be("request-id");
        (await Open().GetItemAsync(item.ItemId))!.TransactionsCursor.Should().Be("later");
        var history = await Open().ReadCompletedWindowsAsync(item.ItemId, default);
        history.Select(w => w.NextCursor).Should().Equal("end", "later");
        await File.AppendAllTextAsync(Path.Combine(archive, previous + ".json"), " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => Open().ReadCompletedWindowsAsync(item.ItemId, default));
    }

    [Fact]
    public async Task Scope_SeparatesCaseDistinctItemsSharedAccountIdsAndEmbeddedDelimiters()
    {
        var repo = Open();
        foreach (var (itemId, accountId) in new[] { ("i", "A:B"), ("i:A", "B"), ("I", "A:B") })
        {
            var item = new PlaidItemDto(itemId, "bank", "Bank", PlaidEnvironmentDto.Sandbox,
                PlaidItemStatusDto.Linked, "vault-key", null, AsOf, null, null, null, null, null);
            var account = new PlaidAccountDto(accountId, itemId, "Cash", null, null, "depository", null, null, null, null, null);
            await repo.UpsertItemAsync(item, [account]);
        }

        var reopened = Open();
        (await reopened.ListAccountsAsync("i")).Should().ContainSingle(a => a.ItemId == "i" && a.PlaidAccountId == "A:B");
        (await reopened.ListAccountsAsync("I")).Should().ContainSingle(a => a.ItemId == "I" && a.PlaidAccountId == "A:B");
        (await reopened.ListAccountsAsync()).Should().HaveCount(3);
        (await reopened.ListItemsAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Recovery_RefusesCorruptedRetainedEvidence()
    {
        var repo = Open();
        var item = new PlaidItemDto("item-A", "bank", "Bank", PlaidEnvironmentDto.Sandbox,
            PlaidItemStatusDto.Linked, "vault-key", "start", AsOf, null, null, null, null, null);
        await repo.UpsertItemAsync(item, []);
        await repo.StageTransactionsAsync(item.ItemId, "start", Window());
        var path = Directory.GetFiles(Path.Combine(_root, "plaid", "transaction-windows")).Single();
        await File.WriteAllTextAsync(path, "{}");

        var read = () => Open().GetPendingTransactionsAsync(item.ItemId);
        await read.Should().ThrowAsync<InvalidDataException>();
        (await repo.GetItemAsync(item.ItemId))!.TransactionsSyncIncomplete.Should().BeTrue();
        (await repo.GetItemAsync(item.ItemId))!.TransactionsCursor.Should().Be("start");
    }

    private static PlaidTransactionSyncWindow Window() => new("start", "end",
        [new PlaidTransactionsSyncResult("end", false, [], [], [], "request-id")],
        new Dictionary<string, Guid> { ["external"] = Guid.Parse("bc234719-6870-46c0-b1fe-0eff4a81d85b") }, AsOf);

    private FilePlaidConnectionRepository Open() => new(_root, new AtomicFileWriterAdapter());

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
