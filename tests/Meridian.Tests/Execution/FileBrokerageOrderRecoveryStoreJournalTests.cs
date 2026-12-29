using System.Text.Json;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The recovery store journals each mutation and periodically compacts it into the snapshot. These
/// tests put the files in every state a crash can leave and require the acknowledged state back.
/// </summary>
public sealed class FileBrokerageOrderRecoveryStoreJournalTests : IDisposable
{
    private const string Scope = "alpaca:paper:account-1";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-recovery-deltas-").FullName;

    private string Snapshot => Path.Combine(_root, "orders.json");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void MutationsAfterTheFirst_AreJournaledWithoutRewritingTheSnapshot()
    {
        var store = Open();
        store.Save(Order(1));
        var snapshot = File.ReadAllBytes(Snapshot);

        store.Save(Order(2));
        store.RequireRecovery("ord-1");
        store.Save(Order(3, OrderStatus.Filled, 10));
        store.TryCompact("ord-3").Should().BeTrue();

        File.ReadAllBytes(Snapshot).Should().Equal(snapshot);
        File.ReadAllLines(Journal(1)).Should().HaveCount(5, "a header and one line per mutation");
        StateOf(Reopen()).Should().Be(StateOf(store));
        Reopen().ScopeIdentity.Should().Be(Scope);
    }

    [Fact]
    public void EachMutation_IsVisibleToARestartAsSoonAsItReturns()
    {
        var store = Open(limit: 4);
        for (var number = 1; number <= 30; number++)
        {
            store.Save(Order(number, OrderStatus.Filled, 10));
            StateOf(Reopen()).Should().Be(StateOf(store));
            if (number % 3 == 0)
                store.TryCompact($"ord-{number}").Should().BeTrue();
            StateOf(Reopen()).Should().Be(StateOf(store));
        }
    }

    [Fact]
    public void TornFinalEntry_IsIgnoredAtEveryLengthAndNeverExtended()
    {
        var store = Open();
        store.Save(Order(1));
        store.Save(Order(2));
        var acknowledged = StateOf(store);
        var before = new FileInfo(Journal(1)).Length;
        store.Save(Order(3));
        var whole = File.ReadAllBytes(Journal(1));

        for (var length = (int)before; length < whole.Length; length++)
        {
            File.WriteAllBytes(Journal(1), whole[..length]);
            StateOf(Reopen()).Should().Be(acknowledged);
        }

        var reopened = Open();
        reopened.Save(Order(4));
        StateOf(Reopen()).Should().Be(StateOf(reopened));
        Reopen().Load().Select(order => order.State.OrderId).Should().BeEquivalentTo("ord-1", "ord-2", "ord-4");
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("missing")]
    [InlineData("repeated")]
    [InlineData("blank")]
    [InlineData("empty-entry")]
    [InlineData("invalid-order")]
    [InlineData("unknown-tombstone")]
    [InlineData("unreadable-last")]
    [InlineData("foreign-gateway")]
    [InlineData("foreign-generation")]
    [InlineData("future-version")]
    [InlineData("no-header")]
    public void CorruptCommittedJournal_FailsStartupClosed(string corruption)
    {
        var store = Open();
        for (var number = 1; number <= 4; number++)
            store.Save(Order(number));
        var lines = File.ReadAllLines(Journal(1)).ToList();
        switch (corruption)
        {
            case "unreadable":
                lines[2] = lines[2][..^5];
                break;
            case "missing":
                lines.RemoveAt(2);
                break;
            case "repeated":
                lines.Insert(2, lines[2]);
                break;
            case "blank":
                lines.Insert(2, "");
                break;
            case "empty-entry":
                lines[2] = "{\"sequence\":2}";
                break;
            case "invalid-order":
                lines[2] = lines[2].Replace("\"quantity\":10", "\"quantity\":0", StringComparison.Ordinal);
                break;
            case "unknown-tombstone":
                lines[2] = "{\"sequence\":2,\"tombstone\":{\"orderId\":\"other\",\"status\":\"Filled\",\"quantity\":1,\"filledQuantity\":1}}";
                break;
            case "unreadable-last":
                lines[^1] = lines[^1][..^5];
                break;
            case "foreign-gateway":
                lines[0] = lines[0].Replace("alpaca", "ibkr", StringComparison.Ordinal);
                break;
            case "foreign-generation":
                lines[0] = lines[0].Replace("\"generation\":1", "\"generation\":2", StringComparison.Ordinal);
                break;
            case "future-version":
                lines[0] = lines[0].Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal);
                break;
            case "no-header":
                lines.Clear();
                break;
            default:
                throw new InvalidOperationException();
        }

        File.WriteAllText(Journal(1), string.Concat(lines.Select(line => line + "\n")));

        ((Action)(() => Open())).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void MissingJournal_FailsStartupClosed()
    {
        Open().Save(Order(1));
        File.Delete(Journal(1));

        ((Action)(() => Open())).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void LostOrOlderSnapshot_WithLaterJournalEntries_FailsStartupClosed()
    {
        var store = Open(limit: 2);
        store.Save(Order(1));
        var older = File.ReadAllBytes(Snapshot);
        for (var step = 2; step <= 5; step++)
            store.Save(Order(1) with { BrokerOrderId = $"broker-step-{step}" });
        File.Exists(Journal(2)).Should().BeTrue();
        File.WriteAllText(Journal(1), File.ReadAllLines(Journal(2))[0].Replace("\"generation\":2", "\"generation\":1", StringComparison.Ordinal) + "\n");

        File.WriteAllBytes(Snapshot, older);
        ((Action)(() => Open())).Should().Throw<InvalidDataException>();
        File.Delete(Snapshot);
        ((Action)(() => Open())).Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CrashAroundEachCompactionStep_RecoversTheAcknowledgedState(int limit)
    {
        // Drive real compactions, keep the files on both sides, and rebuild each state between.
        var store = Open(limit);
        store.Save(Order(1));
        var compactions = 0;
        for (var step = 2; step <= 12; step++)
        {
            var before = Files();
            var acknowledged = StateOf(store);
            store.Save(Order(step % 2 + 1) with { BrokerOrderId = $"broker-step-{step}" });
            var after = Files();
            var committed = StateOf(store);
            var oldJournal = before.Keys.Single(IsJournal);
            var newJournal = after.Keys.Single(IsJournal);
            if (oldJournal == newJournal)
                continue;

            compactions++;
            const string interruptedTemp = ".orders.json.interrupted.tmp";
            AssertRecovers(before, acknowledged);
            AssertRecovers(new(before) { [interruptedTemp] = after[newJournal][..5] }, acknowledged);
            // Step 1 done: the next journal exists and no snapshot names it.
            AssertRecovers(new(before) { [newJournal] = after[newJournal] }, acknowledged);
            AssertRecovers(new(before) { [newJournal] = after[newJournal], [interruptedTemp] = after["orders.json"][..20] }, acknowledged);
            // Step 2 done: the snapshot is committed and the superseded journal remains.
            AssertRecovers(new(after) { [oldJournal] = before[oldJournal] }, committed);
            AssertRecovers(after, committed);
            Restore(after);
        }

        compactions.Should().BeGreaterThan(2);
    }

    [Fact]
    public void FailedCompaction_KeepsTheAcknowledgedStateAndIsRetried()
    {
        var store = Open(limit: 1);
        store.Save(Order(1));
        store.Save(Order(2));
        var acknowledged = StateOf(store);
        var snapshot = File.ReadAllBytes(Snapshot);
        File.Delete(Snapshot);
        Directory.CreateDirectory(Snapshot);

        ((Action)(() => store.Save(Order(3)))).Should().Throw<Exception>();
        ((Action)(() => store.Save(Order(3)))).Should().Throw<Exception>();

        StateOf(store).Should().Be(acknowledged);
        Directory.Delete(Snapshot);
        File.WriteAllBytes(Snapshot, snapshot);
        StateOf(Reopen()).Should().Be(acknowledged);
        store.Save(Order(3));
        store.Save(Order(4));
        StateOf(Reopen()).Should().Be(StateOf(store));
        Files().Keys.Count(IsJournal).Should().Be(1, "abandoned generations are removed");
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("extended")]
    [InlineData("blocked")]
    public void JournalThatCanNoLongerBeExtended_IsReplacedByACompaction(string change)
    {
        var store = Open();
        store.Save(Order(1));
        store.Save(Order(2));
        if (change == "extended")
            File.AppendAllText(Journal(1), "{\"torn\"");
        else
            File.Delete(Journal(1));
        if (change == "blocked")
            Directory.CreateDirectory(Journal(1));

        store.Save(Order(3));

        StateOf(Reopen()).Should().Be(StateOf(store));
        Reopen().Load().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SnapshotFromBeforeTheJournal_LoadsAndIsContinued(int version)
    {
        var tombstones = version == 1 ? "" :
            """, "tombstones": [{ "orderId": "ord-9", "status": "Filled", "quantity": 1, "filledQuantity": 1 }]""";
        File.WriteAllText(Snapshot, $$"""
            { "version": {{version}}, "gatewayId": "alpaca", "scopeIdentity": "{{Scope}}",
              "orders": [{ "state": { "orderId": "ord-1", "symbol": "SYN", "side": "Buy", "type": "Limit", "quantity": 10,
                "filledQuantity": 4, "status": "PartiallyFilled" }, "brokerOrderId": "broker-1", "requiresRecovery": true }]{{tombstones}} }
            """);

        var store = Open();
        store.Load().Should().ContainSingle().Which.State.FilledQuantity.Should().Be(4m);
        store.LoadTombstones().Should().HaveCount(version - 1);
        store.Save(Order(2));
        store.Save(Order(3));

        StateOf(Reopen()).Should().Be(StateOf(store));
        Reopen().Load().Should().HaveCount(3);
        Reopen().LoadTombstones().Should().HaveCount(version - 1);
    }

    [Fact]
    public void ReplayedSave_KeepsTheFillWatermarkAndPendingAmendment()
    {
        var store = Open();
        store.Save(Order(1));
        store.Save(Order(1, OrderStatus.PartiallyFilled, 6));
        store.Save(Order(1) with { RequiresAmendmentRecovery = true, BrokerOrderAliases = ["a", "b"] });

        var retained = Reopen().Load().Should().ContainSingle().Which;
        retained.State.FilledQuantity.Should().Be(6m);
        retained.RequiresAmendmentRecovery.Should().BeTrue();
        retained.BrokerOrderAliases.Should().Equal("a", "b");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 8)]
    [InlineData(4, 1024)]
    public void RandomMutationsRestartsAndTornWrites_MatchAnInMemoryOracle(int seed, int limit)
    {
        var random = new Random(seed);
        var orders = new Dictionary<string, RetainedBrokerageOrder>();
        var tombstones = new Dictionary<string, BrokerageOrderTombstone>();
        var store = Open(limit);
        for (var step = 0; step < 600; step++)
        {
            var id = $"ord-{random.Next(1, 40 + step / 10)}";
            var number = int.Parse(id.AsSpan(4));
            switch (random.Next(10))
            {
                case < 5:
                    var filled = random.Next(0, 11);
                    var status = filled == 10 ? OrderStatus.Filled : filled > 0 ? OrderStatus.PartiallyFilled
                        : random.Next(2) == 0 ? OrderStatus.Rejected : OrderStatus.Accepted;
                    var order = Order(number, status, filled) with
                    {
                        RequiresRecovery = random.Next(4) == 0,
                        BrokerOrderId = status == OrderStatus.Rejected ? null : $"broker-{step}"
                    };
                    var save = () => store.Save(order);
                    if (tombstones.ContainsKey(id))
                    {
                        save.Should().Throw<InvalidOperationException>();
                        break;
                    }
                    save();
                    orders[id] = orders.TryGetValue(id, out var previous) && previous.State.FilledQuantity > filled
                        ? order with { State = previous.State } : order;
                    break;
                case < 8:
                    var compactable = orders.TryGetValue(id, out var candidate) && !candidate.RequiresRecovery
                        && (candidate.State.Status == OrderStatus.Filled
                            || candidate.State.Status == OrderStatus.Rejected && candidate.BrokerOrderId is null);
                    store.TryCompact(id).Should().Be(compactable);
                    if (compactable)
                    {
                        orders.Remove(id);
                        tombstones[id] = new(id, candidate!.State.Status, 10m, candidate.State.FilledQuantity);
                    }
                    break;
                case 8:
                    if (tombstones.ContainsKey(id))
                        break;
                    store.RequireRecovery(id);
                    if (orders.TryGetValue(id, out var uncertain))
                        orders[id] = uncertain with { RequiresRecovery = true };
                    break;
                default:
                    if (random.Next(2) == 0 && Directory.GetFiles(_root, "*.journal-*").SingleOrDefault() is { } journal)
                        File.AppendAllText(journal, "{\"sequence\":999,\"order\":{\"st");
                    store = Open(limit);
                    break;
            }

            var expected = State(orders.Values, tombstones.Values);
            StateOf(store).Should().Be(expected, "step {0} in memory", step);
            StateOf(Reopen()).Should().Be(expected, "step {0} after restart", step);
        }
    }

    [Fact]
    public async Task ConcurrentMutationsAndReaders_RetainEveryOrder()
    {
        var store = Open(limit: 5);
        var writers = Enumerable.Range(0, 4).Select(writer => Task.Run(() =>
        {
            for (var number = 1; number <= 25; number++)
                store.Save(Order(writer * 100 + number));
        })).ToArray();
        var writing = Task.WhenAll(writers);
        var seen = 0;
        while (!writing.IsCompleted)
        {
            var retained = Reopen().Load().Count;
            retained.Should().BeGreaterThanOrEqualTo(seen);
            seen = retained;
        }

        await writing;
        Reopen().Load().Should().HaveCount(100);
    }

    private void AssertRecovers(Dictionary<string, byte[]> files, string expected)
    {
        Restore(files);
        StateOf(Reopen()).Should().Be(expected);

        // The recovered host must also be able to continue from this state.
        var continued = Open(limit: 1);
        continued.Save(Order(900));
        continued.Save(Order(901));
        StateOf(Reopen()).Should().Be(StateOf(continued));
        continued.Load().Should().HaveCount(JsonDocument.Parse(expected).RootElement.GetProperty("orders").GetArrayLength() + 2);
    }

    private Dictionary<string, byte[]> Files() =>
        Directory.GetFiles(_root).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);

    private void Restore(Dictionary<string, byte[]> files)
    {
        foreach (var file in Directory.GetFiles(_root))
            File.Delete(file);
        foreach (var (name, content) in files)
            File.WriteAllBytes(Path.Combine(_root, name), content);
    }

    private static bool IsJournal(string name) => name.Contains(".journal-", StringComparison.Ordinal);

    private string Journal(long generation) => $"{Snapshot}.journal-{generation}";

    private FileBrokerageOrderRecoveryStore Open(int limit = 1024)
    {
        var store = new FileBrokerageOrderRecoveryStore(Snapshot, "alpaca", limit);
        store.BindScope(Scope);
        return store;
    }

    private FileBrokerageOrderRecoveryStore Reopen() => new(Snapshot, "alpaca");

    private static string StateOf(FileBrokerageOrderRecoveryStore store) => State(store.Load(), store.LoadTombstones());

    private static string State(IEnumerable<RetainedBrokerageOrder> orders, IEnumerable<BrokerageOrderTombstone> tombstones) =>
        JsonSerializer.Serialize(new
        {
            orders = orders.OrderBy(order => order.State.OrderId, StringComparer.Ordinal),
            tombstones = tombstones.OrderBy(tombstone => tombstone.OrderId, StringComparer.Ordinal)
        });

    private static RetainedBrokerageOrder Order(int number, OrderStatus status = OrderStatus.Accepted, decimal filled = 0m) => new(
        new OrderState
        {
            OrderId = $"ord-{number}",
            Symbol = "SYN",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 10m,
            FilledQuantity = filled,
            Status = status,
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(number)
        }, $"broker-{number}", RequiresRecovery: false);
}
