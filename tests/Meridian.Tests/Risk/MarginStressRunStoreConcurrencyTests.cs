using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Independent store instances must not replace a previously retained analysis, including when
/// publication of the same identity races. These are synthetic analysis artifacts, not accounts.
/// </summary>
public sealed class MarginStressRunStoreConcurrencyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-stress-publication-{Guid.NewGuid():N}");
    private const string RunId = "7af40000000000000000000000000001";

    [Fact]
    public async Task Listings_SelectFilesBeforeStableExecutionOrderingAndAuthorizeBeforeTakingThePage()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "risk", "margin-stress-runs"));
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var template = Record("synthetic");
        for (var i = 0; i <= 5000; i++)
        {
            var id = i.ToString("x32");
            // Oldest file has newest execution. The next two tie, falling back to file order.
            var run = template.Run with
            {
                RunId = id,
                ExecutedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(i == 0 ? 10000 : i <= 2 ? 9000 : i),
                Scenarios = i == 3 ? null! : []
            };
            var record = new MarginStressRunRecord(run, i > 4500 ? [] : template.Owners);
            var path = Path.Combine(directory.FullName, id + ".json");
            File.WriteAllBytes(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(record, options));
            File.SetLastWriteTimeUtc(path, template.Run.ExecutedAtUtc.UtcDateTime.AddSeconds(i));
        }

        var service = new MarginStressScenarioService(null!, new MarginStressRunStore(_root));
        var listed = await service.ListAsync(_ => true);
        listed.Should().HaveCount(500);
        listed.Select(x => x.RunId).Should().Equal(
            new[] { 2, 1 }.Concat(Enumerable.Range(4003, 498).Reverse()).Select(n => n.ToString("x32")));
    }

    [Fact]
    public async Task Listings_PreserveScopeUnreadableCountAndVisibleProjectionFailures()
    {
        var store = new MarginStressRunStore(_root);
        var service = new MarginStressScenarioService(null!, store);
        var ok = Record("visible");
        await store.SaveAsync(ok);
        var denied = new MarginStressRunOwner("other", "provider", "two");
        var malformed = ok.Run with { RunId = new string('a', 32), Scenarios = null! };
        await store.SaveAsync(new(malformed, [ok.Owners.Single(), denied]));
        await store.SaveAsync(new(ok.Run with { RunId = new string('b', 32) }, []));
        var directory = Path.Combine(_root, "risk", "margin-stress-runs");
        await File.WriteAllTextAsync(Path.Combine(directory, "bad.json"), "{");
        await File.WriteAllTextAsync(Path.Combine(directory, "missing.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(directory, "invalid.json"),
            """{"owners":[],"run":{"baselines":[{"positions":[{"quantity":"bad"}]}],"scenarios":[]}}""");

        var lists = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            service.ListAsync(owner => owner.FundAccountId == "synthetic-fund")));
        foreach (var list in lists)
            list.Should().ContainSingle().Which.RunId.Should().Be(RunId);
        (await store.ListSummariesAsync(default)).UnreadableCount.Should().Be(3);
        (await store.ListAsync()).UnreadableCount.Should().Be(3);
        await Assert.ThrowsAsync<ArgumentNullException>(() => service.ListAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ListAsync(ct: new CancellationToken(true)));
    }

    [Fact]
    public async Task Listings_BufferedAndLargeStreamingRecordsRetainFullValidation()
    {
        var store = new MarginStressRunStore(_root);
        var small = Record("small");
        var largeId = new string('c', 32);
        var largeNote = new string('x', 70_000);
        await store.SaveAsync(small);
        await store.SaveAsync(small with { Run = small.Run with { RunId = largeId, Note = largeNote } });
        var service = new MarginStressScenarioService(null!, store);
        var listed = await service.ListAsync(_ => true);
        listed.Should().Contain(row => row.RunId == RunId && row.Note == "small");
        listed.Should().Contain(row => row.RunId == largeId && row.Note == largeNote);

        var path = Path.Combine(_root, "risk", "margin-stress-runs", RunId + ".json");
        var original = await File.ReadAllBytesAsync(path);
        await File.WriteAllBytesAsync(path, [0xef, 0xbb, 0xbf, .. original]);
        (await service.ListAsync(_ => true)).Should().Contain(row => row.RunId == RunId && row.Note == "small");
        // Trailing content is not a valid record even when the initial JSON value is complete.
        await File.AppendAllTextAsync(path, "garbage");
        (await service.ListAsync(_ => true)).Should().ContainSingle().Which.RunId.Should().Be(largeId);
        (await store.ListSummariesAsync(default)).UnreadableCount.Should().Be(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync(RunId));
        (await new MarginStressRunStore(_root).GetAsync(largeId))!.Run.Note.Should().Be(largeNote);
    }

    [Fact]
    public async Task Listings_AskWhoMayReadEachRunEveryTimeAndNeverAnswerOneViewerWithAnother()
    {
        var store = new MarginStressRunStore(_root);
        var service = new MarginStressScenarioService(null!, store);
        await store.SaveAsync(Record("mine"));
        var other = Record("other").Run with { RunId = new string('b', 32) };
        await store.SaveAsync(new(other, [new MarginStressRunOwner("other-fund", "provider", "two")]));

        (await service.ListAsync(static owner => owner.FundAccountId == "synthetic-fund")).Should().ContainSingle().Which.Note.Should().Be("mine");
        (await service.ListAsync(static owner => owner.FundAccountId == "other-fund")).Should().ContainSingle().Which.Note.Should().Be("other");

        // Access withdrawn between two listings by the same store takes effect at once.
        (await service.ListAsync(static _ => false)).Should().BeEmpty();
        (await service.ListAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Listings_ReadARunOnceAndFollowFilesAddedReplacedRepairedAndRemoved()
    {
        var store = new MarginStressRunStore(_root);
        var directory = Path.Combine(_root, "risk", "margin-stress-runs");
        var path = Path.Combine(directory, $"{RunId}.json");
        await store.SaveAsync(Record("first"));
        var before = await NotesAsync();
        before.Should().Equal("first");

        // Same length and time, different content: still the first answer, so the file was not read again.
        var written = File.GetLastWriteTimeUtc(path);
        var content = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, content.Replace("\"first\"", "\"FIRST\"", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, written);
        (await NotesAsync()).Should().Equal("first");
        (await store.GetAsync(RunId))!.Run.Note.Should().Be("FIRST", "opening a run always reads its file");

        // A change of time alone, then of length alone, is read again.
        File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
        (await NotesAsync()).Should().Equal("FIRST");
        await File.WriteAllTextAsync(path, content.Replace("\"first\"", "\"longer\"", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, written.AddSeconds(1));
        (await NotesAsync()).Should().Equal("longer");

        // Damage is counted instead of hidden by the earlier answer, and a repair is picked up.
        await File.WriteAllTextAsync(path, "{");
        (await store.ListSummariesAsync(default)).UnreadableCount.Should().Be(1);
        (await NotesAsync()).Should().BeEmpty();
        await File.WriteAllTextAsync(path, content);
        (await NotesAsync()).Should().Equal("first");

        await store.SaveAsync(new(Record("second").Run with { RunId = new string('b', 32) }, Record("second").Owners));
        (await NotesAsync()).Should().BeEquivalentTo("first", "second");
        File.Delete(path);
        (await NotesAsync()).Should().Equal("second");

        async Task<string?[]> NotesAsync()
        {
            var kept = await store.ListSummariesAsync(default);
            var fresh = await new MarginStressRunStore(_root).ListSummariesAsync(default);
            kept.UnreadableCount.Should().Be(fresh.UnreadableCount);
            return [.. kept.Runs.Select(static run => run.Summary().Note)];
        }
    }

    [Fact]
    public async Task Listings_StayCompleteWhileRunsAreKeptAndOtherListingsAreCancelled()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var store = new MarginStressRunStore(_root);
        var service = new MarginStressScenarioService(null!, store);
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 60; i++)
            {
                await store.SaveAsync(new(Record($"run {i}").Run with { RunId = i.ToString("x32"), ExecutedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(i) },
                    Record("").Owners), timeout.Token);
                // A listing that starts after a save returned must show that run.
                (await service.ListAsync(ct: timeout.Token))[0].Note.Should().Be($"run {i}");
            }
        }, timeout.Token);
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            while (!writer.IsCompleted)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pending = service.ListAsync(ct: stop.Token);
                await stop.CancelAsync();
                try
                {
                    await pending;
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                }

                var seen = await service.ListAsync(ct: timeout.Token);
                seen.Select(static run => run.RunId).Should().OnlyHaveUniqueItems();
            }
        }, timeout.Token)).ToArray();
        await Task.WhenAll([writer, .. readers]);

        (await service.ListAsync(ct: timeout.Token)).Should().BeEquivalentTo(
            await new MarginStressScenarioService(null!, new MarginStressRunStore(_root)).ListAsync(ct: timeout.Token), static o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task ProjectionsKeptByAStore_NeverOutnumberTheFilesListed()
    {
        var directory = Path.Combine(_root, "bounded");
        var store = new Meridian.Storage.Store.WriteOnceJsonStore<MarginStressRunOwner>(directory,
            (System.Text.Json.Serialization.Metadata.JsonTypeInfo<MarginStressRunOwner>)System.Text.Json.JsonSerializerOptions.Web.GetTypeInfo(typeof(MarginStressRunOwner)), "owner");
        var kept = new Meridian.Storage.Store.WriteOnceProjections<string>();
        for (var i = 1; i <= 12; i++)
        {
            var id = i.ToString("x32");
            await store.SaveAsync(id, new(null, "provider", id));
            File.SetLastWriteTimeUtc(Path.Combine(directory, id + ".json"), DateTime.UnixEpoch.AddSeconds(i));
            var (records, _, total) = await store.ListProjectedAsync(5, static owner => owner.AccountId, kept);
            records.Should().Equal(Enumerable.Range(1, i).Reverse().Take(5).Select(static n => n.ToString("x32")));
            total.Should().Be(i);
            kept.Count.Should().Be(Math.Min(i, 5));
        }
    }

    [Fact]
    public async Task SaveAsync_ConcurrentWritersWithTheSameRunIdentity_PublishesExactlyOneCompleteArtifact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var firstStore = new MarginStressRunStore(_root);
        var secondStore = new MarginStressRunStore(_root);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new[]
        {
            AttemptAsync(firstStore, Record("first scenario revision")),
            AttemptAsync(secondStore, Record("second scenario revision"))
        };
        start.SetResult();

        var accepted = await Task.WhenAll(attempts).WaitAsync(timeout.Token);

        accepted.Count(value => value).Should().Be(1, "retained run identity has one publication winner");
        accepted.Count(value => !value).Should().Be(1);
        var retained = await new MarginStressRunStore(_root).GetAsync(RunId, timeout.Token).WaitAsync(timeout.Token);
        retained.Should().NotBeNull();
        retained!.Run.Note.Should().Be(accepted[0] ? "first scenario revision" : "second scenario revision");
        retained.Run.RunId.Should().Be(RunId);
        retained.Owners.Should().Equal(new MarginStressRunOwner("synthetic-fund", "synthetic-provider", "synthetic-account"));
        var files = Directory.GetFiles(Path.Combine(_root, "risk", "margin-stress-runs"));
        files.Should().ContainSingle().Which.Should().EndWith($"{RunId}.json");

        async Task<bool> AttemptAsync(MarginStressRunStore store, MarginStressRunRecord record)
        {
            await start.Task.WaitAsync(timeout.Token);
            try
            {
                await store.SaveAsync(record, timeout.Token).WaitAsync(timeout.Token);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// One round rarely lines the two writers up, so a check-then-rename publication passed most runs.
    /// Repeating it makes that defect fail nearly every time.
    /// </summary>
    [Fact]
    public async Task SaveAsync_ManyConcurrentRounds_NeverAcceptsTwoWriters()
    {
        for (var round = 0; round < 200; round++)
        {
            var root = Path.Combine(_root, round.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var gate = new Barrier(2);
            var accepted = await Task.WhenAll(AttemptAsync("first"), AttemptAsync("second"));

            accepted.Count(value => value).Should().Be(1, "round {0} has one winner", round);
            (await new MarginStressRunStore(root).GetAsync(RunId))!.Run.Note.Should().Be(accepted[0] ? "first" : "second");

            Task<bool> AttemptAsync(string note) => Task.Factory.StartNew(() =>
            {
                gate.SignalAndWait(TimeSpan.FromSeconds(10));
                try
                {
                    new MarginStressRunStore(root).SaveAsync(Record(note)).GetAwaiter().GetResult();
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }, TaskCreationOptions.LongRunning);
        }
    }

    [Fact]
    public async Task SaveAsync_ExistingRunIdentity_RefusesReplacementAndPreservesExactBytes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await new MarginStressRunStore(_root).SaveAsync(Record("original"), timeout.Token).WaitAsync(timeout.Token);
        var path = Path.Combine(_root, "risk", "margin-stress-runs", $"{RunId}.json");
        var original = await File.ReadAllBytesAsync(path, timeout.Token);

        var act = () => new MarginStressRunStore(_root).SaveAsync(Record("replacement"), timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await File.ReadAllBytesAsync(path, timeout.Token)).Should().Equal(original);
        (await new MarginStressRunStore(_root).GetAsync(RunId, timeout.Token).WaitAsync(timeout.Token))!
            .Run.Note.Should().Be("original");
    }

    [Fact]
    public async Task SaveAsync_CancelledBeforePublication_LeavesNoRetainedRunOrTemporaryArtifact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var store = new MarginStressRunStore(_root);

        var act = () => store.SaveAsync(Record("cancelled"), cancelled.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await store.GetAsync(RunId, timeout.Token).WaitAsync(timeout.Token)).Should().BeNull();
        if (Directory.Exists(_root))
            Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    private static MarginStressRunRecord Record(string note)
        => new(new MarginStressRunDto(
            RunId: RunId,
            ExecutedAtUtc: new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
            ExecutedBy: "synthetic-analyst",
            ModelId: LinearAccountStressModel.ModelId,
            ModelVersion: LinearAccountStressModel.ModelVersion,
            Retained: true,
            Note: note,
            Baselines: [],
            Scenarios: [],
            Methodology: [],
            Limitations: [],
            AuthorityNote: "Synthetic analysis-store publication fixture; no financial authority."),
            [new MarginStressRunOwner("synthetic-fund", "synthetic-provider", "synthetic-account")]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
