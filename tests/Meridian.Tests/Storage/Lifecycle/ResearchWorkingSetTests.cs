using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Research working sets: bounded, hash-identified selections of local market data for offline
/// research. The failure modes under guard: a sealed set silently drifting from the bytes it named,
/// a damaged manifest being read as valid or as absent, retention disposing of data a researcher set
/// aside, a replay reading data the set did not seal, and a working set being presented as complete
/// or licensed when that is not established. All data is synthetic, in an isolated temporary root,
/// under a controlled clock.
/// </summary>
public sealed class ResearchWorkingSetTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2024, 3, 1, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Jan2 = new(2024, 1, 2);   // Tuesday
    private static readonly DateOnly Jan5 = new(2024, 1, 5);   // Friday
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"working-set-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _clock = new(Now);

    public ResearchWorkingSetTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the synthetic root.
        }
    }

    [Fact]
    public async Task Seal_RecordsEveryPartitionHash_CoverageGaps_AndAContentIdentity()
    {
        // SPY has every weekday of 2-5 January; AAPL is missing Thursday the 4th.
        WriteDays("SPY", "Trade", Jan2, Jan5);
        WriteDays("AAPL", "Trade", Jan2, Jan5, skip: new DateOnly(2024, 1, 4));
        WriteDay("MSFT", "Trade", Jan2); // not selected
        var store = Store();

        var manifest = await store.SealAsync(Request("Jan momentum", ["spy", "aapl"]), "researcher-1");

        manifest.WorkingSetId.Should().MatchRegex("^ws-[0-9a-f]{32}$");
        manifest.Symbols.Should().Equal("AAPL", "SPY");
        manifest.Entries.Should().HaveCount(7).And.OnlyContain(entry => entry.Sha256.Length == 64 && entry.SizeBytes > 0);
        manifest.Entries.Should().NotContain(entry => entry.Symbol == "MSFT");
        var aapl = manifest.Coverage.Single(coverage => coverage.Symbol == "AAPL");
        aapl.ExpectedWeekdays.Should().Be(4);
        aapl.CoveredWeekdays.Should().Be(3);
        aapl.MissingWeekdays.Should().Equal(new DateOnly(2024, 1, 4));
        manifest.Coverage.Single(coverage => coverage.Symbol == "SPY").CoveredWeekdays.Should().Be(4);
        manifest.CompletenessBasis.Should().Contain("holidays are not excluded");
        manifest.SealedBy.Should().Be("researcher-1");
        manifest.SealedAtUtc.Should().Be(Now);

        // Same bytes, sealed again: a new working set with the same content identity.
        var again = await store.SealAsync(Request("Same data, other name", ["AAPL", "SPY"]), "researcher-2");
        again.WorkingSetId.Should().NotBe(manifest.WorkingSetId);
        again.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
    }

    [Fact]
    public async Task Seal_PinsAdjustedSeriesSelectionEvenIfADownloadArrivesWithAnOlderTimestamp()
    {
        WriteDays("SPY", "HistoricalBar", Jan2, Jan5);
        var series = new SeriesDownloads(_root);
        MarketEvent Item(DateOnly day, decimal price, int age)
        {
            var bar = new HistoricalBar("SPY", day, price, price, price, price, 100, "alpaca", PriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1Day", TimeSpan.FromDays(1), "daily", false)
                { Feed = "sip", Vwap = price, TradeCount = 3 }
            };
            return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "SPY", bar, "alpaca") with { ReceivedAtUtc = Now.AddHours(-age) };
        }
        var a = Item(Jan2, 100m, 4);
        var b = Item(Jan2, 50m, 3);
        var end = DateOnly.FromDateTime(Now.UtcDateTime);
        var store = Store();
        var before = await store.SealAsync(Request("Before", ["SPY"]), "researcher");
        before.DailyDownloads.Should().BeEmpty();
        await series.RecordAsync("b", Jan2, end, Now.AddHours(-2), [b, Item(end, 60m, 2)]);
        var after = await store.SealAsync(Request("After", ["SPY"]), "researcher");
        after.Entries.Should().Equal(before.Entries);
        after.DatasetIdentity.Should().NotBe(before.DatasetIdentity);
        after.DailyDownloads.Should().ContainSingle().Which.Rows.Keys.Should().Equal("2024-01-02");
        await series.RecordAsync("a", Jan2, end, Now.AddHours(-1), [a]);

        async Task<MarketEvent> Chosen(ResearchWorkingSetManifest set, DateTimeOffset cutoff)
        {
            var reloaded = (await Store().GetAsync(set.WorkingSetId))!;
            var chosen = await HistoricalBarVersions.SelectAsync([a, b], reloaded.OpenSeriesDownloads(_root, cutoff));
            return chosen.Single();
        }
        (await Chosen(before, Now)).Should().Be(a);
        (await Chosen(after, Now)).Should().Be(b);
        (await Chosen(after, Now.AddHours(-3))).Should().Be(a);
        (await HistoricalBarVersions.SelectAsync([a, b], new SeriesDownloads(_root))).Single().Should().Be(a);
        var legacy = before with { DailyDownloads = null };
        // Even a single stored value could have been omitted by a whole-series refresh.
        var single = () => HistoricalBarVersions.SelectAsync([a], legacy.OpenSeriesDownloads(_root, Now));
        await single.Should().ThrowAsync<InvalidDataException>().WithMessage("*legacy working set*");
        var raw = new HistoricalBar("SPY", Jan2, 100m, 100m, 100m, 100m, 100, "alpaca", PriceBasis: HistoricalPriceBasis.Raw);
        var asTraded = MarketEvent.HistoricalBar(raw.ToTimestampUtc(), raw.Symbol, raw, raw.Source);
        (await HistoricalBarVersions.SelectAsync([asTraded], legacy.OpenSeriesDownloads(_root, Now))).Single().Should().Be(asTraded);
        var choose = () => HistoricalBarVersions.SelectAsync([a, b], legacy.OpenSeriesDownloads(_root, Now));
        await choose.Should().ThrowAsync<InvalidDataException>().WithMessage("*legacy working set*");
    }

    [Fact]
    public async Task Seal_SlicingARepricing_DoesNotLoseTheProofOfALaterSession()
    {
        var path = WriteDays("SPY", "HistoricalBar", Jan2, Jan2).Single();
        var next = Jan2.AddDays(1);
        var now = UsEquityTradeDate.CalendarStartUtc(next).AddHours(11);
        var series = new SeriesDownloads(_root);
        MarketEvent Row(DateOnly day, decimal price, DateTimeOffset received)
        {
            var bar = new HistoricalBar("SPY", day, price, price, price, price, 100, "alpaca",
                IsAdjusted: true, PriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(day), "1Day", TimeSpan.FromDays(1), "daily", false)
                { Feed = "iex" }
            };
            return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "SPY", bar, "alpaca") with { ReceivedAtUtc = received };
        }
        var old = Row(Jan2, 50, now.AddHours(-1));
        var revised = Row(Jan2, 25, now);
        await series.RecordAsync("first", Jan2, next, old.ReceivedAtUtc, [old, Row(next, 51, old.ReceivedAtUtc)]);
        // The inventory placeholder lacks an event type. It must not prove that the
        // stored price range is empty. Then exercise the actual stored wire format.
        var unreadable = await Assert.ThrowsAsync<InvalidDataException>(() =>
            series.RecordClosedDailyAsync("invalid", Jan2, Jan2, now, now, [revised]));
        unreadable.Message.Should().Contain("unreadable");
        await File.WriteAllLinesAsync(path, [StoredMarketEventWriter.Serialize(old), StoredMarketEventWriter.Serialize(revised)]);
        await series.RecordClosedDailyAsync("one-day", Jan2, Jan2, now, now, [revised]);
        var request = Request("One day", ["SPY"]) with { To = Jan2 };
        var before = await Store().SealAsync(request, "researcher");
        var late = now.AddDays(1);
        await series.RecordClosedDailyAsync("both-days", Jan2, next, late, late, [revised, Row(next, 25.5m, late)]);
        (await HistoricalBarVersions.SelectAsync([old, revised], new SeriesDownloads(_root))).Should().Equal(old);
        var final = UsEquityTradeDate.CalendarStartUtc(Jan5.AddDays(1)).AddMinutes(1);
        await series.RecordClosedDailyAsync("through-friday", Jan2, Jan5, final, final,
            [revised, Row(next, 25.5m, final), Row(next.AddDays(1), 26m, final), Row(Jan5, 26.5m, final)]);
        var after = await Store().SealAsync(request, "researcher");
        before.DatasetIdentity.Should().NotBe(after.DatasetIdentity);
        foreach (var (id, expected) in new[] { (before.WorkingSetId, old), (after.WorkingSetId, revised) })
        {
            var set = (await Store().GetAsync(id))!;
            set.DailyDownloads!.SelectMany(part => part.Rows.Keys).Should().OnlyContain(d => d == "2024-01-02");
            set.DailyDownloads!.Single(part => part.DownloadId == "first").LastReportedDayOutsideSeal.Should().Be("2024-01-03");
            var rows = await HistoricalBarVersions.SelectAsync([old, revised], set.OpenSeriesDownloads(_root, Now));
            rows.Should().Equal(expected);
        }
    }

    [Fact]
    public async Task Seal_NeverClaimsUsageRights_ItCannotEstablish()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);

        var manifest = await Store().SealAsync(Request("Rights", ["SPY"]), "researcher-1");

        manifest.UsageRights.Should().Be(ResearchWorkingSetUsageRights.NotEstablished);
        manifest.UsageRightsExplanation.Should().Contain("not established").And.Contain("grants no export or sharing right");
    }

    [Fact]
    public async Task Seal_RefusesUnboundedUnsettledOrEmptySelections_AndRetainsNothing()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var store = Store();

        await FluentActions.Awaiting(() => store.SealAsync(Request("No symbols", []), "r"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*at least one symbol*");
        await FluentActions.Awaiting(() => store.SealAsync(
                new ResearchWorkingSetRequest("Today", ["SPY"], Jan2, DateOnly.FromDateTime(Now.UtcDateTime)), "r"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*before the current UTC day*");
        await FluentActions.Awaiting(() => store.SealAsync(new ResearchWorkingSetRequest("Backwards", ["SPY"], Jan5, Jan2), "r"))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.SealAsync(Request("Nothing stored", ["QQQ"]), "r"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*nothing to seal*");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.SealAsync(Request("Cancelled", ["SPY"]), "r", cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await store.ListAsync()).WorkingSets.Should().BeEmpty("a refused or interrupted seal retains no partial working set");
    }

    [Fact]
    public async Task Verify_ReportsMissingModifiedAndUnsealedPartitions_AndChangesNothing()
    {
        var paths = WriteDays("SPY", "Trade", Jan2, Jan5);
        var store = Store();
        var manifest = await store.SealAsync(Request("Verify", ["SPY"]), "r");

        (await store.VerifyAsync(manifest.WorkingSetId))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);

        await File.AppendAllTextAsync(paths[0], "{\"symbol\":\"SPY\",\"price\":1}\n"); // rewritten after sealing
        File.Delete(paths[1]);                                                         // removed
        WriteDay("SPY", "Quote", Jan2);                                               // added in scope later

        var verification = (await store.VerifyAsync(manifest.WorkingSetId))!;

        verification.Integrity.Should().Be(ResearchWorkingSetIntegrity.Changed);
        verification.Modified.Should().Equal("SPY/Trade/2024-01-02.jsonl");
        verification.Missing.Should().Equal("SPY/Trade/2024-01-03.jsonl");
        verification.Unsealed.Should().Equal("SPY/Quote/2024-01-02.jsonl");
        verification.DatasetIdentity.Should().Be(manifest.DatasetIdentity);
        (await store.GetAsync(manifest.WorkingSetId)).Should().BeEquivalentTo(manifest, "verification changes nothing");
    }

    [Fact]
    public async Task Manifest_SurvivesRestart_AndRetiringKeepsItAsEvidence()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var sealedManifest = await Store().SealAsync(Request("Restart", ["SPY"]), "r");

        // A new store instance stands in for a host restart.
        var restarted = Store();
        (await restarted.GetAsync(sealedManifest.WorkingSetId)).Should().BeEquivalentTo(sealedManifest);

        await FluentActions.Awaiting(() => restarted.RetireAsync(sealedManifest.WorkingSetId, " ", "r"))
            .Should().ThrowAsync<ArgumentException>();
        _clock.Advance(TimeSpan.FromDays(1));
        var retired = (await restarted.RetireAsync(sealedManifest.WorkingSetId, "Study finished", "lead"))!;
        var retiredAgain = (await restarted.RetireAsync(sealedManifest.WorkingSetId, "Second attempt", "other"))!;

        retired.IsActive.Should().BeFalse();
        retired.RetiredBy.Should().Be("lead");
        retired.RetiredAtUtc.Should().Be(Now.AddDays(1));
        retired.DatasetIdentity.Should().Be(sealedManifest.DatasetIdentity);
        retired.Entries.Should().BeEquivalentTo(sealedManifest.Entries);
        retiredAgain.Should().BeEquivalentTo(retired, "retiring twice changes nothing");
        (await Store().ListAsync()).WorkingSets.Should().ContainSingle().Which.IsActive.Should().BeFalse();
    }

    [Theory]
    [InlineData("tamper")]
    [InlineData("schema")]
    [InlineData("garbage")]
    public async Task DamagedManifest_IsRefused_ReportedInTheListing_AndMakesRetentionCoverageUnavailable(string damage)
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var store = Store();
        var manifest = await store.SealAsync(Request("Damaged", ["SPY"]), "r");
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(_root), $"{manifest.WorkingSetId}.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        switch (damage)
        {
            case "tamper":
                node["to"] = "2024-12-31"; // widen the scope without re-sealing
                await File.WriteAllTextAsync(path, node.ToJsonString());
                break;
            case "schema":
                node["schemaVersion"] = 2;
                await File.WriteAllTextAsync(path, node.ToJsonString());
                break;
            default:
                await File.WriteAllTextAsync(path, "{ not json");
                break;
        }

        await FluentActions.Awaiting(() => store.GetAsync(manifest.WorkingSetId)).Should().ThrowAsync<InvalidDataException>();
        var listing = await store.ListAsync();
        listing.IsComplete.Should().BeFalse();
        listing.Problems.Should().ContainSingle().Which.FileName.Should().Be($"{manifest.WorkingSetId}.json");

        var scan = await new ResearchWorkingSetMarketDataDependencySource(store).ScanAsync();
        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable, "an unreadable working set is unknown, not absent");

        var replay = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY"], Jan2, Jan5, _clock);
        replay.Permitted.Should().BeFalse();
        replay.Reason.Should().Contain("cannot be read");
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("ws-NOTHEX")]
    [InlineData("")]
    public async Task MalformedIds_AreNotFound_AndNeverTouchPathsOutsideTheStore(string id)
    {
        var store = Store();

        (await store.GetAsync(id)).Should().BeNull();
        (await store.VerifyAsync(id)).Should().BeNull();
        (await store.RetireAsync(id, "reason", "r")).Should().BeNull();
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, id, ["SPY"], Jan2, Jan5, _clock)).Permitted.Should().BeFalse();
    }

    [Fact]
    public async Task ActiveWorkingSets_PreserveTheirDataFromRetention_UntilRetired()
    {
        var sealedPaths = WriteDays("SPY", "Trade", Jan2, Jan5);
        var other = WriteDay("QQQ", "Trade", Jan2);
        foreach (var path in sealedPaths.Append(other))
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        var store = Store();
        var manifest = await store.SealAsync(Request("Preserve", ["SPY"]), "r");
        var options = new StorageOptions { RootPath = _root };
        var assessor = new MarketDataDispositionAssessor(options, new FileMarketDataPreservationHoldStore(_root),
            [new ResearchWorkingSetMarketDataDependencySource(store)]);

        var basis = await assessor.CaptureBasisAsync();
        var spy = assessor.Assess(new FileInfo(sealedPaths[0]), basis);
        var qqq = assessor.Assess(new FileInfo(other), basis);

        spy.Decision.Should().Be(MarketDataDispositionDecision.BlockedByRetainedDependency);
        spy.BlockingReferences.Should().Equal($"research-working-set:{manifest.WorkingSetId}");
        qqq.Decision.Should().Be(MarketDataDispositionDecision.Eligible);

        await store.RetireAsync(manifest.WorkingSetId, "Study finished", "lead");
        var afterRetire = await assessor.CaptureBasisAsync();
        assessor.Assess(new FileInfo(sealedPaths[0]), afterRetire).Decision.Should().Be(MarketDataDispositionDecision.Eligible);
        Directory.EnumerateFiles(FileResearchWorkingSetStore.DirectoryFor(_root)).Should().ContainSingle("the retired manifest is kept");
    }

    [Fact]
    public async Task Replay_IsPermittedOnlyInsideTheSealedScope_WithUnchangedData()
    {
        var paths = WriteDays("SPY", "Trade", Jan2, Jan5);
        WriteDays("AAPL", "Trade", Jan2, Jan5);
        var store = Store();
        var manifest = await store.SealAsync(Request("Replay", ["SPY"]), "r");

        var subset = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["spy"], new DateOnly(2024, 1, 3), Jan5, _clock);
        subset.Permitted.Should().BeTrue(subset.Reason);
        subset.Verification!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);

        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY", "AAPL"], Jan2, Jan5, _clock))
            .Reason.Should().Contain("does not cover AAPL");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, null, Jan2, Jan5, _clock))
            .Reason.Should().Contain("must name its symbols");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY"], Jan2, new DateOnly(2024, 1, 8), _clock))
            .Reason.Should().Contain("outside working set");
        (await FileResearchWorkingSetStore.CheckReplayAsync(Path.Combine(_root, "elsewhere"), manifest.WorkingSetId, ["SPY"], Jan2, Jan5, _clock))
            .Reason.Should().Contain("No research working set");

        await File.AppendAllTextAsync(paths[2], "{\"symbol\":\"SPY\",\"price\":1}\n");
        var changed = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY"], Jan2, Jan5, _clock);
        changed.Permitted.Should().BeFalse();
        changed.Verification!.Modified.Should().Equal("SPY/Trade/2024-01-04.jsonl");

        await store.RetireAsync(manifest.WorkingSetId, "done", "r");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY"], Jan2, Jan5, _clock))
            .Reason.Should().Contain("was retired");
    }

    [Fact]
    public async Task Replay_RefusesAnEventTypeTheWorkingSetExcluded_BecauseAReplayReadsEveryTypeForItsSymbols()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        WriteDays("SPY", "Quote", Jan2, Jan5);
        var store = Store();
        var tradesOnly = await store.SealAsync(Request("Trades only", ["SPY"]) with { EventTypes = ["Trade"] }, "r");

        (await store.VerifyAsync(tradesOnly.WorkingSetId))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact,
            "against its own scope the working set is intact");
        var replay = await FileResearchWorkingSetStore.CheckReplayAsync(_root, tradesOnly.WorkingSetId, ["SPY"], Jan2, Jan5, _clock);
        replay.Permitted.Should().BeFalse();
        replay.Verification!.Unsealed.Should().HaveCount(4).And.OnlyContain(path => path.StartsWith("SPY/Quote/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APartitionNamedBeforeTheRange_IsSealed_BecauseItCanHoldLaterObservations()
    {
        // An imported multi-session file is named for its first session, before the range starts,
        // while the daily file from the week before is older still and cannot reach the range.
        WriteDay("XYZ", "HistoricalBar", new DateOnly(2023, 12, 20));
        var imported = WriteDay("XYZ", "HistoricalBar", new DateOnly(2023, 12, 28));
        var store = Store();

        var manifest = await store.SealAsync(Request("Imported", ["XYZ"]), "r");

        manifest.Entries.Should().ContainSingle().Which.RelativePath.Should().Be("XYZ/HistoricalBar/2023-12-28.jsonl");
        manifest.Coverage.Single().CoveredWeekdays.Should().Be(0, "a partition named before the range is not counted as covering it");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["XYZ"], Jan2, Jan5, _clock))
            .Permitted.Should().BeTrue();

        await File.AppendAllTextAsync(imported, "{\"symbol\":\"XYZ\",\"close\":1}\n");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["XYZ"], Jan2, Jan5, _clock))
            .Verification!.Modified.Should().Equal("XYZ/HistoricalBar/2023-12-28.jsonl");
    }

    [Fact]
    public async Task SystemAndRecordStoreDirectories_AreNeverSealed()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var ledger = Path.Combine(_root, "ledger", "SPY", "Trade", "2024-01-02.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(ledger)!);
        await File.WriteAllTextAsync(ledger, "{}\n");

        var manifest = await Store().SealAsync(Request("Scope", ["SPY"]), "r");

        manifest.Entries.Should().OnlyContain(entry => entry.RelativePath.StartsWith("SPY/", StringComparison.Ordinal));
        Directory.EnumerateFiles(FileResearchWorkingSetStore.DirectoryFor(_root)).Should().ContainSingle()
            .Which.Should().Contain($"{Path.DirectorySeparatorChar}_lifecycle{Path.DirectorySeparatorChar}");
    }

    [Fact]
    public async Task Replay_IsRefused_WhenACompressedPartitionIsAddedAfterSealing()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var manifest = await Store().SealAsync(Request("Compressed", ["SPY"]), "r");
        var zst = Path.Combine(_root, "SPY", "Trade", "2024-01-03b.jsonl.zst");
        await File.WriteAllTextAsync(zst, "not really zstd");
        File.Move(zst, Path.Combine(_root, "SPY", "Trade", "2024-01-03.jsonl.zst"));

        var replay = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["SPY"], Jan2, Jan5, _clock);

        replay.Permitted.Should().BeFalse("the replayer reads .jsonl.zst too");
        replay.Verification!.Unsealed.Should().Equal("SPY/Trade/2024-01-03.jsonl.zst");
    }

    [Fact]
    public async Task Replay_IsRefused_WhenTheDataItReadsIncludesAFileWithNoSymbolInItsPath()
    {
        // A file under the symbol's directory whose path carries no date or type, added after sealing.
        WriteDays("QQQ", "Trade", Jan2, Jan5);
        var store = Store();
        var manifest = await store.SealAsync(Request("QQQ", ["QQQ"]), "r");
        (await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["QQQ"], Jan2, Jan5, _clock))
            .Permitted.Should().BeTrue();

        Directory.CreateDirectory(Path.Combine(_root, "QQQ", "imports"));
        await File.WriteAllTextAsync(Path.Combine(_root, "QQQ", "imports", "batch.jsonl"), "{}\n");
        var replay = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["QQQ"], Jan2, Jan5, _clock);
        replay.Permitted.Should().BeFalse();

        // No directory for the symbol: the engine reads the whole root and keeps events by their
        // content symbol, so a flat file with no symbol in its path could hold its observations.
        WriteDays("DIA", "Trade", Jan2, Jan5);
        var dia = await store.SealAsync(Request("DIA", ["DIA"]), "r");
        Directory.Move(Path.Combine(_root, "DIA"), Path.Combine(_root, "dia-moved"));
        await File.WriteAllTextAsync(Path.Combine(_root, "2024-01-03.jsonl"), "{}\n");
        var flat = await FileResearchWorkingSetStore.CheckReplayAsync(_root, dia.WorkingSetId, ["DIA"], Jan2, Jan5, _clock);
        flat.Permitted.Should().BeFalse();
        flat.Reason.Should().Contain("no symbol in their path");
    }

    [Theory]
    [InlineData("../OTHER")]
    [InlineData("A/B")]
    [InlineData(".HIDDEN")]
    public async Task Seal_RefusesSymbolsThatAreNotSafePathSegments(string symbol)
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);

        await FluentActions.Awaiting(() => Store().SealAsync(Request("Unsafe", ["SPY", symbol]), "r"))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*path separator*");
    }

    [Fact]
    public async Task Retention_AlsoProtectsTheEarlierPartitionCarriedIntoTheRange()
    {
        var carried = WriteDay("XYZ", "HistoricalBar", new DateOnly(2023, 12, 28));
        File.SetLastWriteTimeUtc(carried, DateTime.UtcNow.AddDays(-400));
        var store = Store();
        var manifest = await store.SealAsync(Request("Carry", ["XYZ"]), "r");
        var assessor = new MarketDataDispositionAssessor(new StorageOptions { RootPath = _root },
            new FileMarketDataPreservationHoldStore(_root), [new ResearchWorkingSetMarketDataDependencySource(store)]);

        var item = assessor.Assess(new FileInfo(carried), await assessor.CaptureBasisAsync());

        item.Decision.Should().Be(MarketDataDispositionDecision.BlockedByRetainedDependency);
        item.BlockingReferences.Should().Equal($"research-working-set:{manifest.WorkingSetId}");
    }

    [Fact]
    public async Task AManifestWithAMalformedSchemaVersion_IsReportedAsUnreadable_NotThrownAsAnUnexpectedError()
    {
        WriteDays("SPY", "Trade", Jan2, Jan5);
        var store = Store();
        var manifest = await store.SealAsync(Request("Malformed", ["SPY"]), "r");
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(_root), $"{manifest.WorkingSetId}.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        node["schemaVersion"] = 1.5;
        node["entries"]!.AsArray().Add(null);
        await File.WriteAllTextAsync(path, node.ToJsonString());

        await FluentActions.Awaiting(() => store.GetAsync(manifest.WorkingSetId)).Should().ThrowAsync<InvalidDataException>();
        node["schemaVersion"] = 1;
        await File.WriteAllTextAsync(path, node.ToJsonString());
        await FluentActions.Awaiting(() => store.GetAsync(manifest.WorkingSetId)).Should().ThrowAsync<InvalidDataException>();
    }

    private FileResearchWorkingSetStore Store() => new(new StorageOptions { RootPath = _root }, _clock);

    private static ResearchWorkingSetRequest Request(string name, IReadOnlyList<string> symbols) =>
        new(name, symbols, Jan2, Jan5, Purpose: "Synthetic offline research");

    private List<string> WriteDays(string symbol, string eventType, DateOnly from, DateOnly to, DateOnly? skip = null)
    {
        var paths = new List<string>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            if (day == skip || day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            paths.Add(WriteDay(symbol, eventType, day));
        }

        return paths;
    }

    private string WriteDay(string symbol, string eventType, DateOnly day)
    {
        var path = Path.Combine(_root, symbol, eventType, $"{day:yyyy-MM-dd}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { symbol, day = day.ToString("yyyy-MM-dd"), price = 100.25 }) + "\n");
        return path;
    }
}
