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
