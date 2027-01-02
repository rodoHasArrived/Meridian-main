using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class EffectiveBarReplayTests : IDisposable
{
    private static readonly DateOnly Session = new(2025, 12, 9);
    private static readonly DateTimeOffset First = new(2025, 12, 10, 5, 20, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Next = First.AddHours(10);
    private readonly TestArtifactDirectory _data = TestArtifactDirectory.Create(nameof(EffectiveBarReplayTests));

    private string Root => _data.RootPath;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedSession_RefreshCorrectsVolumeAndVwap_WithoutChangingEarlierSeal(bool compress)
    {
        var options = new StorageOptions { RootPath = Root, Compress = compress };
        var store = new FileResearchWorkingSetStore(options);
        await WriteAsync(options, Raw(1_000, First, vwap: 24.99m, trades: 30));
        var original = await store.SealAsync(new("original", ["PREF"], Session, Session), "researcher");
        var path = Path.Combine(Root, original.Entries.Single().RelativePath);
        var sealedBytes = await File.ReadAllBytesAsync(path);
        await WriteAsync(options, Raw(946, Next, vwap: 24.98m, trades: 28));

        var evidence = await ReadAsync(new JsonlReplayer(Root));
        evidence.Select(Volume).Should().BeEquivalentTo([1_000L, 946L]);
        (await ReadAsync(new JsonlReplayer(Root) { OrderByReceipt = true })).Should().HaveCount(2);
        var earlier = (await ProjectAsync(Next.AddTicks(-1))).Single();
        Volume(earlier).Should().Be(1_000);
        earlier.ReceivedAtUtc.Should().Be(First);
        var replacement = (await ProjectAsync(Next)).Single();
        var price = Bar(replacement);
        price.Close.Should().Be(Bar(earlier).Close);
        price.Volume.Should().Be(946);
        price.AggregateWindow!.Vwap.Should().Be(24.98m);
        price.AggregateWindow.TradeCount.Should().Be(28);
        replacement.ReceivedAtUtc.Should().Be(Next);

        (await File.ReadAllBytesAsync(path)).Should().Equal(sealedBytes);
        var verified = (await store.VerifyAsync(original.WorkingSetId))!;
        verified.Modified.Should().BeEmpty();
        verified.Unsealed.Should().ContainSingle();
        var pinned = new JsonlReplayer(Root) { EffectiveObservations = true, VerifiedPartitions = original.Entries };
        (await ReadAsync(pinned)).Select(Volume).Should().Equal(1_000L);
        var refreshed = await store.SealAsync(new("refreshed", ["PREF"], Session, Session), "researcher");
        refreshed.ContentHash.Should().NotBe(original.ContentHash);
        refreshed.Entries.Should().HaveCount(2);
        (await ProjectAsync()).Select(Volume).Should().Equal(946L);
    }

    [Fact]
    public async Task DuplicateCopiesStraddlingMergePages_CannotPromoteAnOldRevisionOrDoubleCountTheReplacement()
    {
        var original = Raw(1_000, First) with { BackfillRevisionId = new string('a', 64) };
        var correction = Raw(1_500, Next) with { BackfillRevisionId = new string('b', 64) };
        var repeated = Enumerable.Repeat(correction, JsonlReplayer.ReplayPageRecordLimit + 2).ToArray();
        await WriteAsync(Options(), [correction, original, .. repeated, original with { ReceivedAtUtc = Next.AddMinutes(1) }]);

        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(repeated.Length + 3);
        var projection = new JsonlReplayer(Root, sortRunRecordLimit: 9, maxMergeReaders: 2) { EffectiveObservations = true };
        var selected = (await ReadAsync(projection)).Should().ContainSingle().Which;
        selected.BackfillRevisionId.Should().Be(correction.BackfillRevisionId);
        Volume(selected).Should().Be(1_500);
        selected.ReceivedAtUtc.Should().Be(Next);
    }

    [Fact]
    public async Task SamePricesAndWholeShares_DifferentFractionalQuantity_ChangesTheEffectiveObservation()
    {
        var a = Raw(1, First);
        var b = Raw(1, Next);
        await WriteAsync(Options(), b with { Payload = Bar(b) with { ExactVolume = 1.75m } },
            a with { Payload = Bar(a) with { ExactVolume = 1.25m } });
        (await ProjectAsync(First)).Select(row => Bar(row).Quantity).Should().Equal(1.25m);
        (await ProjectAsync()).Select(row => Bar(row).Quantity).Should().Equal(1.75m);
    }

    [Fact]
    public async Task IndependentFeedsProvidersAndDays_AreNeverVersionsOfEachOther()
    {
        await WriteAsync(Options(), Raw(100, First, "iex"), Raw(300, First), Raw(400, Next),
            Raw(500, First, source: "polygon"), Raw(200, Next, "iex"), Raw(600, Next, day: Session.AddDays(-1)));
        var selected = await ProjectAsync();
        selected.Select(Volume).Should().BeEquivalentTo([200L, 400L, 500L, 600L]);
        selected.Single(item => Bar(item).AggregateWindow!.Feed == "iex").ReceivedAtUtc.Should().Be(Next);
    }

    [Fact]
    public async Task SameVersionAtDifferentLocations_IdenticalFinancialContentIsReturnedOnce()
    {
        await WriteAsync(Options(), Raw(100, Next), Raw(100, First));
        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(2);
        (await ProjectAsync()).Should().ContainSingle().Which.ReceivedAtUtc.Should().Be(First);
    }

    [Fact]
    public async Task AProvenLaterPublication_CanReturnToAnEarlierValue()
    {
        await WriteAsync(Options(), Raw(100, First) with { BackfillRevisionId = new string('a', 64) },
            Raw(80, Next) with { BackfillRevisionId = new string('b', 64) },
            Raw(100, Next.AddHours(1)) with { BackfillRevisionId = new string('c', 64) });
        (await ProjectAsync(Next)).Select(Volume).Should().Equal(80L);
        var restored = (await ProjectAsync()).Should().ContainSingle().Which;
        Volume(restored).Should().Be(100);
        restored.ReceivedAtUtc.Should().Be(Next.AddHours(1));
    }

    [Theory]
    [InlineData("same clock")]
    [InlineData("legacy clocks")]
    [InlineData("conflicting receipt")]
    [InlineData("conflicting instrument")]
    public async Task InconsistentEvidence_IsInspectableButCannotSupplyTwoEffectivePrices(string conflict)
    {
        var a = Raw(100, First);
        var b = Raw(200, Next);
        switch (conflict)
        {
            case "same clock":
                b = b with { ReceivedAtUtc = First };
                break;
            case "legacy clocks":
                a = a with { ReceivedAtUtc = default };
                b = b with { ReceivedAtUtc = default };
                break;
            case "conflicting receipt":
                a = a with { BackfillRevisionId = new string('a', 64) };
                b = b with { BackfillRevisionId = a.BackfillRevisionId };
                break;
            case "conflicting instrument":
                a = a with { SecurityId = Guid.Parse("11111111-1111-1111-1111-111111111111") };
                b = b with { SecurityId = Guid.Parse("22222222-2222-2222-2222-222222222222") };
                break;
        }

        await WriteAsync(Options(), a, b);
        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(2);
        Func<Task> read = () => ProjectAsync();
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task AdjustedPrices_SwitchTogetherOnlyWhenTheFullDownloadWasKnown()
    {
        var monday = Session.AddDays(-1);
        var original = new[] { Adjusted(monday, 200m, First), Adjusted(Session, 202m, First) };
        var split = new[] { Adjusted(monday, 100m, Next), Adjusted(Session, 101m, Next) };
        await WriteAsync(Options(), [.. original, .. split]);
        var downloads = new SeriesDownloads(Root);
        await downloads.RecordAsync("one-day", Session, Session.AddDays(1), Next, [split[1]]);
        (await ProjectAsync()).Select(Price).Should().Equal(200m, 202m);
        await downloads.RecordAsync("from-monday", monday, Session.AddDays(1), Next.AddMinutes(1), split);
        (await ProjectAsync(Next)).Select(Price).Should().Equal(200m, 202m);
        (await ProjectAsync(Next.AddMinutes(1))).Select(Price).Should().Equal(100m, 101m);
        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(4);
    }

    [Fact]
    public async Task NewEarlierDayInRejectedSplit_IsNotReleasedBeforeTheConflictingLaterDayIsChecked()
    {
        await WriteAsync(Options(), Adjusted(Session, 202m, First), Adjusted(Session, 101m, Next),
            Adjusted(Session.AddDays(-1), 100m, Next));
        (await ProjectAsync()).Select(Price).Should().Equal(202m);
    }

    [Fact]
    public async Task SealPinsAdjustedDownloadEvidence_EvenWhenOnlyTheReceiptsChange()
    {
        var store = new FileResearchWorkingSetStore(Options());
        var before = Adjusted(Session, 200m, First);
        var after = Adjusted(Session, 100m, Next);
        await WriteAsync(Options(), before, after);
        var initial = await store.SealAsync(new("original", ["PREF"], Session, Session), "researcher");
        initial.DailyDownloads.Should().BeEmpty();

        var complete = Next.AddMinutes(1);
        await new SeriesDownloads(Root).RecordAsync("split", Session, Session.AddDays(1), complete, [after]);
        (await ProjectAsync()).Select(Price).Should().Equal(100m);
        var verified = await store.VerifyAsync(initial.WorkingSetId);
        verified!.Modified.Should().BeEmpty();
        verified.Unsealed.Should().BeEmpty();

        var revised = await store.SealAsync(new("refreshed", ["PREF"], Session, Session), "researcher");
        revised.Entries.Should().Equal(initial.Entries);
        revised.DatasetIdentity.Should().NotBe(initial.DatasetIdentity);

        async Task<decimal> ReadPriceAsync(ResearchWorkingSetManifest manifest, DateTimeOffset? cutoff = null)
        {
            var reader = await JsonlReplayer.ForEffectiveWorkingSetAsync(Root, manifest.WorkingSetId,
                ["pref"], Session, Session, cutoff);
            return Price((await ReadAsync(reader)).Single());
        }

        (await ReadPriceAsync(initial)).Should().Be(200m);
        (await ReadPriceAsync(revised, complete.AddTicks(-1))).Should().Be(200m);
        (await ReadPriceAsync(revised, complete)).Should().Be(100m);

        var missingEvidence = new JsonlReplayer(Root) { EffectiveObservations = true, VerifiedPartitions = initial.Entries };
        Func<Task> unpinned = () => ReadAsync(missingEvidence);
        await unpinned.Should().ThrowAsync<InvalidDataException>().WithMessage("*sealed download evidence*");

        // The same file could belong to either seal. It supplies neither decision on its own.
        var file = Path.Combine(Root, initial.Entries.Single().RelativePath);
        (await ReadAsync(new JsonlReplayer(file))).Select(Price).Should().BeEquivalentTo([200m, 100m]);
        Func<Task> detached = () => ReadAsync(new JsonlReplayer(file) { EffectiveObservations = true });
        await detached.Should().ThrowAsync<InvalidDataException>().WithMessage("*standalone file*");
    }

    [Fact]
    public async Task SealedReader_RechecksBytesAndDoesNotWidenItsScopeOnRotation()
    {
        var store = new FileResearchWorkingSetStore(Options());
        await WriteAsync(Options(), Raw(800, First));
        var original = await store.SealAsync(new("original", ["PREF"], Session, Session), "researcher");

        Task<JsonlReplayer> OpenAsync(string symbol) =>
            JsonlReplayer.ForEffectiveWorkingSetAsync(Root, original.WorkingSetId, [symbol], Session, Session);

        Func<Task> other = () => OpenAsync("OTHER");
        await other.Should().ThrowAsync<InvalidDataException>();
        var reader = await OpenAsync("PREF");
        await WriteAsync(Options(), Raw(700, Next));
        (await ReadAsync(reader)).Select(Volume).Should().Equal(800L);
        (await ProjectAsync()).Select(Volume).Should().Equal(700L);
        Func<Task> wider = () => OpenAsync("PREF");
        await wider.Should().ThrowAsync<InvalidDataException>();

        var path = Path.Combine(Root, original.Entries.Single().RelativePath);
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[^2] ^= 1;
        await File.WriteAllBytesAsync(path, bytes);
        Func<Task> changed = () => ReadAsync(reader);
        await changed.Should().ThrowAsync<InvalidDataException>().WithMessage("*changed before replay*");
    }

    [Fact]
    public async Task EarlierStartForAnotherSeries_DoesNotBlockACompleteReplacement()
    {
        var other = Adjusted(Session.AddDays(-1), 80m, First, "ALT");
        var repriced = Adjusted(Session, 100m, Next);
        await WriteAsync(Options(), other,
            Adjusted(Session, 200m, First), repriced);
        await new SeriesDownloads(Root).RecordAsync("split", Session, Session.AddDays(1), Next, [repriced]);
        (await ProjectAsync()).Select(Price).Should().Equal(80m, 100m);
        var bounded = new JsonlReplayer(Root, new Dictionary<string, int> { ["PREF"] = 0 }, Session.AddDays(-1), Session)
        {
            EffectiveObservations = true
        };
        (await ReadAsync(bounded)).Select(Price).Should().Equal(200m);
    }

    [Fact]
    public async Task NamedWindowRawCorrection_DoesNotDisplaceASeparateIntradayWindow()
    {
        MarketEvent Minute(int offset, long volume, DateTimeOffset received)
        {
            var item = Raw(volume, received);
            var bar = Bar(item);
            var minute = bar.AggregateWindow! with
            {
                Session = "intraday",
                RequestedInterval = "1Min",
                StartUtc = bar.AggregateWindow.StartUtc.AddHours(9.5).AddMinutes(offset),
                Duration = TimeSpan.FromMinutes(1)
            };
            return item with { Payload = bar with { AggregateWindow = minute } };
        }
        await WriteAsync(Options(), Minute(0, 50, First), Minute(1, 60, First), Minute(0, 75, Next), Raw(400, First));
        (await ProjectAsync()).Select(Volume).Should().BeEquivalentTo([75L, 60L, 400L]);
    }

    [Fact]
    public async Task ReadWithoutCutoff_UsesDatedCorrectionOverLegacy_ButDoesNotCertifyUnknownArrivalTime()
    {
        await WriteAsync(Options(), Raw(800, default), Raw(700, Next));
        (await ProjectAsync(First)).Should().BeEmpty();
        (await ProjectAsync()).Select(Volume).Should().Equal(700L);
    }

    [Fact]
    public async Task InconsistentEventTime_CannotSplitOneDailySessionAcrossIndependentWindows()
    {
        var revised = Raw(700, Next);
        await WriteAsync(Options(), Raw(800, First), revised with { Timestamp = revised.Timestamp.AddHours(5) });
        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(2);
        Func<Task> read = () => ProjectAsync();
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*session*");
    }

    [Fact]
    public async Task IntradayRevisionWithDifferentEnvelopeTime_UsesOneDeclaredWindowEnd()
    {
        var original = Raw(800, First);
        var start = original.Timestamp.AddHours(14.5);
        var minute = new HistoricalAggregateWindow(start, "1Min", TimeSpan.FromMinutes(1), "regular", false)
        {
            Feed = "sip"
        };
        var corrected = Raw(700, Next);
        await WriteAsync(Options(),
            original with { Payload = Bar(original) with { AggregateWindow = minute } },
            corrected with { Payload = Bar(corrected) with { AggregateWindow = minute }, Timestamp = start });
        var effective = (await ProjectAsync()).Should().ContainSingle().Which;
        Volume(effective).Should().Be(700);
        effective.Timestamp.Should().Be(start.AddMinutes(1));
        (await ReadAsync(new JsonlReplayer(Root))).Select(item => item.Timestamp).Should().Equal(original.Timestamp, start);
    }

    [Fact]
    public async Task StandaloneAdjustedFile_CannotCertifyTheAbsenceOfAnIncompleteReceipt()
    {
        var item = Adjusted(Session, 100m, Next);
        await WriteAsync(Options(), item);
        await new SeriesDownloads(Root).RecordIncompleteAsync("partial", "PREF", Session, Session, First, Next, [item]);
        (await ProjectAsync()).Should().BeEmpty();
        var file = Directory.GetFiles(Root, "*.jsonl", SearchOption.AllDirectories).Single();
        (await ReadAsync(new JsonlReplayer(file))).Select(Price).Should().Equal(100m);
        Func<Task> unproven = () => ReadAsync(new JsonlReplayer(file) { EffectiveObservations = true });
        await unproven.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SealTime_IsAnUpperBoundOnReceivedEvidence_WhenTheCallerOmitsTheCutoff()
    {
        var store = new FileResearchWorkingSetStore(Options(), new FixedClock(First.AddMinutes(1)));
        await WriteAsync(Options(), Raw(1_000, First), Raw(946, Next));
        var seal = await store.SealAsync(new("clock", ["PREF"], Session, Session), "researcher");
        foreach (var cutoff in new DateTimeOffset?[] { null, seal.SealedAtUtc, Next })
        {
            var reader = await JsonlReplayer.ForEffectiveWorkingSetAsync(
                Root, seal.WorkingSetId, ["PREF"], Session, Session, cutoff);
            (await ReadAsync(reader)).Select(Volume).Should().Equal(1_000L);
        }
        (await ProjectAsync()).Select(Volume).Should().Equal(946L);
    }

    [Fact]
    public async Task UnknownReceipt_CannotMakeAPartialSplitLookLikeTheFirstPriceAtACutoff()
    {
        var monday = Session.AddDays(-1);
        var split = Adjusted(Session, 101m, Next);
        await WriteAsync(Options(), Adjusted(monday, 200m, First), Adjusted(Session, 202m, default), split);
        await new SeriesDownloads(Root).RecordAsync("one-day", Session, Session.AddDays(1), Next, [split]);
        (await ProjectAsync()).Select(Price).Should().Equal(200m, 202m);
        (await ProjectAsync(Next)).Select(Price).Should().Equal(200m);
        (await ReadAsync(new JsonlReplayer(Root) { KnownBy = Next })).Select(Price).Should().Equal(200m, 101m);
    }

    [Fact]
    public async Task DatedCopyOfUndatedRevision_VerifiesArrivalWithoutDisclosingUnknownOrFutureReceipts()
    {
        var original = Adjusted(Session, 25m, default) with { BackfillRevisionId = new string('a', 64) };
        var dated = original with { ReceivedAtUtc = First };
        await WriteAsync(Options(), Adjusted(Session, 24m, Next), original, dated, dated);
        var observed = new List<MarketEvent>();
        var reader = new JsonlReplayer(Root)
        {
            EffectiveObservations = true,
            KnownBy = First,
            InspectAdjustedVersionsAsync = async (versions, ct) =>
            {
                await foreach (var item in versions.WithCancellation(ct))
                    observed.Add(item);
            }
        };
        (await ProjectAsync(First.AddTicks(-1))).Should().BeEmpty();
        var result = (await ReadAsync(reader)).Should().ContainSingle().Which;
        result.ReceivedAtUtc.Should().Be(First);
        result.BackfillRevisionId.Should().Be(original.BackfillRevisionId);
        Price(result).Should().Be(25m);
        observed.Should().HaveCount(2).And.OnlyContain(item => item.ReceivedAtUtc == First);
        (await ReadAsync(new JsonlReplayer(Root))).Should().HaveCount(4);
    }

    [Fact]
    public async Task NewerAdjustedRow_CannotOutrunTheReceiptHorizonOfItsIncompleteDownload()
    {
        var later = DateTimeOffset.UtcNow.AddDays(1);
        var repriced = Adjusted(Session, 101m, later);
        await WriteAsync(Options(), Adjusted(Session.AddDays(-1), 200m, First), repriced);
        await new SeriesDownloads(Root).RecordIncompleteAsync("repriced", "PREF", Session,
            Session, later.AddMinutes(-5), later, [repriced]);
        (await ProjectAsync(later)).Select(Price).Should().Equal(200m);
        (await ProjectAsync()).Select(Price).Should().Equal(200m);
        (await ReadAsync(new JsonlReplayer(Root))).Select(Price).Should().Equal(200m, 101m);
    }

    [Fact]
    public async Task SealAlsoCapsTheIndependentlyReceivedValuationOfAnOptionChainMember()
    {
        var observed = First.AddHours(-12);
        var expiry = Session.AddMonths(1);
        var contract = new OptionContractSpec("PREF", 25m, expiry, OptionRight.Call);
        var quote = new OptionQuote(observed, "PREF260109C00025000", contract, 1m, 10, 2m, 15, 25m, Source: "alpaca")
        {
            Observation = new(Next, new("alpaca", null, "Paper", "opra", "fixture", "fixture"),
                new(observed, null, "REAL-TIME"), new(observed, null, "REAL-TIME"))
        };
        var chain = new OptionChainSnapshot(observed, "PREF", 25m, expiry, [25m], [quote], [], Source: "alpaca");
        var item = MarketEvent.OptionChain(observed, "PREF", chain, "alpaca") with { ReceivedAtUtc = First };
        await WriteAsync(Options(), item);
        var store = new FileResearchWorkingSetStore(Options(), new FixedClock(First.AddMinutes(1)));
        var seal = await store.SealAsync(new("members", ["PREF"], Session, Session), "researcher");
        (await ProjectAsync(Next)).Should().ContainSingle().Which.ReceivedAtUtc.Should().Be(Next);
        foreach (var cutoff in new DateTimeOffset?[] { seal.SealedAtUtc, Next, null })
        {
            var reader = await JsonlReplayer.ForEffectiveWorkingSetAsync(
                Root, seal.WorkingSetId, ["PREF"], Session, Session, cutoff);
            (await ReadAsync(reader)).Should().BeEmpty();
        }
    }

    private sealed class FixedClock(DateTimeOffset time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => time;
    }

    private StorageOptions Options() => new() { RootPath = Root };

    private static MarketEvent Raw(long volume, DateTimeOffset received, string feed = "sip",
        string source = "alpaca", decimal vwap = 25m, int trades = 10, DateOnly? day = null)
    {
        var session = day ?? Session;
        var start = new DateTimeOffset(session.ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc));
        var bar = new HistoricalBar("PREF", session, 25m, 26m, 24m, 25m, volume, source,
            IsAdjusted: false, PriceBasis: HistoricalPriceBasis.Raw)
        {
            AggregateWindow = new(start, "1Day", TimeSpan.FromDays(1), "daily", false)
            {
                Feed = feed,
                Vwap = vwap,
                TradeCount = trades
            }
        };
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, source) with { ReceivedAtUtc = received };
    }

    private static MarketEvent Adjusted(DateOnly day, decimal value, DateTimeOffset received, string symbol = "PREF")
    {
        var bar = new HistoricalBar(symbol, day, value, value, value, value, 1_000, "stooq",
            IsAdjusted: true, PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source) with { ReceivedAtUtc = received };
    }

    private static HistoricalBar Bar(MarketEvent item) => (HistoricalBar)item.Payload;
    private static long Volume(MarketEvent item) => Bar(item).Volume;
    private static decimal Price(MarketEvent item) => Bar(item).Close;

    private static async Task WriteAsync(StorageOptions options, params MarketEvent[] rows)
    {
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
        foreach (var row in rows)
            await sink.AppendAsync(row);
        await sink.FlushAsync();
    }

    private Task<List<MarketEvent>> ProjectAsync(DateTimeOffset? cutoff = null) =>
        ReadAsync(new JsonlReplayer(Root) { EffectiveObservations = true, KnownBy = cutoff });

    private static async Task<List<MarketEvent>> ReadAsync(JsonlReplayer reader)
    {
        var rows = new List<MarketEvent>();
        await foreach (var item in reader.ReadEventsAsync())
            rows.Add(item);
        return rows;
    }

    public void Dispose() => _data.Dispose();
}
