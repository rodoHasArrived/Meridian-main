using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Incremental daily-bar imports: a repeated or overlapping vendor file must never duplicate a
/// session, a revised session must never silently replace stored evidence, and a preview must
/// never authorise a different file, store state or option set.
/// </summary>
public sealed class HistoricalBarIncrementalImportTests : IDisposable
{
    private const string Symbol = "EXAMPLE-EQUITY";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-bar-incremental-{Guid.NewGuid():N}");

    public HistoricalBarIncrementalImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string DataRoot => Path.Combine(_root, "data");

    [Fact]
    public async Task FirstImport_WritesEverySession_AndRetainsReceipt()
    {
        var csv = WriteCsv(Month1);

        var plan = await PlanAsync(csv);
        plan.Should().BeEquivalentTo(new { NewSessions = 3, IdenticalSessions = 0, RevisedSessions = 0, StoredSessions = 0 });
        plan.CanApply.Should().BeTrue();
        Directory.Exists(DataRoot).Should().BeFalse("a preview writes nothing");

        var receipt = await ApplyAsync(csv, plan.PlanHash);

        receipt.WrittenSessions.Should().Be(3);
        File.Exists(receipt.ReceiptPath).Should().BeTrue();
        (await StoredSessionsAsync()).Should().Equal(D(3), D(4), D(5));
        var retained = await HistoricalBarIncrementalImport.ReadReceiptsAsync(DataRoot, Symbol);
        retained.Should().ContainSingle().Which.Plan.SourceContentSha256.Should().Be(plan.SourceContentSha256);
    }

    [Fact]
    public async Task RepeatedFile_IsIdentical_AndWritesNothing()
    {
        var csv = WriteCsv(Month1);
        await ImportAsync(csv);

        var plan = await PlanAsync(csv);
        var receipt = await ApplyAsync(csv, plan.PlanHash);

        plan.Should().BeEquivalentTo(new { NewSessions = 0, IdenticalSessions = 3, RevisedSessions = 0, StoredSessions = 3 });
        receipt.WrittenSessions.Should().Be(0);
        receipt.WrittenPath.Should().BeNull();
        (await StoredSessionsAsync()).Should().HaveCount(3, "a repeated file must not replay any session twice");
        (await HistoricalBarIncrementalImport.ReadReceiptsAsync(DataRoot, Symbol)).Should().ContainSingle();
    }

    [Fact]
    public async Task OverlappingExtension_AppendsOnlyNewSessions()
    {
        await ImportAsync(WriteCsv(Month1));
        // Two sessions overlap the stored series exactly (written with different decimal scale),
        // two are new.
        var extension = WriteCsv("""
            date,open,high,low,close,volume
            2024-01-04,10.50,10.90,10.40,10.80,1100
            2024-01-05,10.8,11.0,10.7,10.9,900
            2024-01-08,10.9,11.2,10.8,11.1,1000
            2024-01-09,11.1,11.3,11.0,11.2,0
            """);

        var plan = await PlanAsync(extension);
        var receipt = await ApplyAsync(extension, plan.PlanHash);

        plan.Should().BeEquivalentTo(new { NewSessions = 2, IdenticalSessions = 2, RevisedSessions = 0 });
        plan.FirstNewSession.Should().Be(D(8));
        plan.LastNewSession.Should().Be(D(9));
        receipt.WrittenSessions.Should().Be(2);
        (await StoredSessionsAsync()).Should().Equal(D(3), D(4), D(5), D(8), D(9));
    }

    [Theory]
    [InlineData(VolumeAvailability.Unavailable)]
    [InlineData(VolumeAvailability.NotApplicable)]
    public async Task MissingStoredVolume_IsNotAMeasuredZero(VolumeAvailability status)
    {
        await StoreFixtureAsync(new HistoricalBar(Symbol, D(3), 10m, 10.6m, 9.9m, 10.5m, 0, "fixture",
            PriceBasis: HistoricalPriceBasis.Raw)
        { VolumeStatus = status });
        var csv = WriteCsv("""
            date,open,high,low,close,volume
            2024-01-03,10,10.6,9.9,10.5,0
            """);

        var plan = await PlanAsync(csv);
        var revision = Assert.Single(plan.Revisions);
        Assert.Equal(status, revision.Stored.VolumeStatus);
        Assert.Equal(VolumeAvailability.Available, revision.Incoming.VolumeStatus);
        Assert.Contains(HistoricalBarImportBlocker.UnresolvedRevisions, plan.Blockers);
    }

    [Fact]
    public async Task SameWholeVolume_DifferentQuantity_IsAnUnappliedRevisionWithEvidence()
    {
        var bar = new HistoricalBar(Symbol, D(3), 10m, 10.6m, 9.9m, 10.5m, 1200, "fixture",
            PriceBasis: HistoricalPriceBasis.Raw)
        {
            ExactVolume = 1200.0000000000000000001m
        };
        var path = await StoreFixtureAsync(bar);
        var retainedBytes = await File.ReadAllBytesAsync(path);
        var csv = WriteCsv(Month1);

        var plan = await PlanAsync(csv);
        plan.IdenticalSessions.Should().Be(0);
        plan.Revisions.Should().ContainSingle().Which.SessionDate.Should().Be(D(3));
        plan.Blockers.Should().Contain(HistoricalBarImportBlocker.UnresolvedRevisions);
        var apply = () => ApplyAsync(csv, plan.PlanHash);
        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UnresolvedRevisions*");

        var limited = await PlanAsync(csv, newSessionsOnly: true);
        var receipt = await ApplyAsync(csv, limited.PlanHash, newSessionsOnly: true);
        receipt.WrittenSessions.Should().Be(2);
        var retained = (await HistoricalBarIncrementalImport.ReadReceiptsAsync(DataRoot, Symbol)).Should().ContainSingle().Which;
        retained.Plan.Warnings.Should().Contain(message => message.Contains("1200.0000000000000000001") && message.Contains("1200 in the file"));
        (await File.ReadAllBytesAsync(path)).Should().Equal(retainedBytes);
        (await StoredBarsAsync()).Single(b => b.SessionDate == D(3)).Quantity.Should().Be(bar.Quantity);
    }

    [Theory]
    [InlineData(VolumeAvailability.Available)]
    [InlineData(VolumeAvailability.Unavailable)]
    [InlineData(VolumeAvailability.NotApplicable)]
    public async Task FractionalOnlyRevision_DoesNotHideAnAdjustedPriceRebase(VolumeAvailability status)
    {
        await StoreFixtureAsync(new HistoricalBar(Symbol, D(3), 100m, 100m, 100m, 100m, 1000, "fixture",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted));
        await StoreFixtureAsync(new HistoricalBar(Symbol, D(4), 40m, 40m, 40m, 40m, 1200, "fixture",
            PriceBasis: HistoricalPriceBasis.SplitAdjusted)
        { VolumeStatus = status, ExactVolume = status == VolumeAvailability.Available ? 1200.5m : null });
        var csv = WriteCsv("""
            date,open,high,low,close,volume
            2024-01-03,50,50,50,50,1000
            2024-01-04,40,40,40,40,1200
            2024-01-05,41,41,41,41,200
            """);

        var plan = await PlanAsync(csv, HistoricalPriceBasis.SplitAdjusted, newSessionsOnly: true);
        plan.Revisions.Should().HaveCount(2);
        plan.CommonRevisionCloseRatio.Should().Be(0.5m);
        plan.Blockers.Should().Contain(HistoricalBarImportBlocker.ProbableAdjustmentRebase);
        var apply = () => ApplyAsync(csv, plan.PlanHash, HistoricalPriceBasis.SplitAdjusted, newSessionsOnly: true);
        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ProbableAdjustmentRebase*");
        (await StoredSessionsAsync()).Should().Equal(D(3), D(4));
    }

    [Fact]
    public async Task RevisedSession_BlocksByDefault_AndIsNeverApplied()
    {
        await ImportAsync(WriteCsv(Month1));
        var revised = WriteCsv("""
            date,open,high,low,close,volume
            2024-01-05,10.8,12.1,10.7,12.0,900
            2024-01-08,10.9,11.2,10.8,11.1,1000
            """);

        var blocked = await PlanAsync(revised);
        blocked.Blockers.Should().Equal(HistoricalBarImportBlocker.UnresolvedRevisions);
        blocked.Revisions.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            SessionDate = D(5),
            Stored = new { Close = 10.9m },
            Incoming = new { Close = 12.0m }
        });
        var applyBlocked = () => ApplyAsync(revised, blocked.PlanHash);
        await applyBlocked.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UnresolvedRevisions*");

        var limited = await PlanAsync(revised, newSessionsOnly: true);
        limited.CanApply.Should().BeTrue();
        limited.PlanHash.Should().NotBe(blocked.PlanHash, "limiting to new sessions is a different decision");
        var receipt = await ApplyAsync(revised, limited.PlanHash, newSessionsOnly: true);

        receipt.WrittenSessions.Should().Be(1);
        receipt.Plan.Revisions.Should().ContainSingle("the unapplied correction is retained with both values");
        var stored = await StoredBarsAsync();
        stored.Single(bar => bar.SessionDate == D(5)).Close.Should().Be(10.9m, "stored evidence is never overwritten");
        stored.Should().HaveCount(4);
    }

    [Fact]
    public async Task AdjustedSeriesRebase_IsRefused_EvenForNewSessionsOnly()
    {
        await ImportAsync(WriteCsv("date,close\n2024-01-03,100\n2024-01-04,102\n"), HistoricalPriceBasis.SplitAdjusted);
        // A 2-for-1 split re-based the vendor's adjusted history: every stored close halves.
        var rebased = WriteCsv("date,close\n2024-01-03,50\n2024-01-04,51\n2024-01-05,26\n");

        var plan = await PlanAsync(rebased, HistoricalPriceBasis.SplitAdjusted, newSessionsOnly: true);

        plan.CommonRevisionCloseRatio.Should().Be(0.5m);
        plan.Blockers.Should().Equal(HistoricalBarImportBlocker.ProbableAdjustmentRebase);
        var apply = () => ApplyAsync(rebased, plan.PlanHash, HistoricalPriceBasis.SplitAdjusted, newSessionsOnly: true);
        await apply.Should().ThrowAsync<InvalidOperationException>();
        (await StoredSessionsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task DifferentPriceBasis_IsRefused()
    {
        await ImportAsync(WriteCsv(Month1), HistoricalPriceBasis.Raw);
        var adjusted = WriteCsv("date,close\n2024-01-08,11.1\n");

        var plan = await PlanAsync(adjusted, HistoricalPriceBasis.FullyAdjusted);

        plan.Blockers.Should().Equal(HistoricalBarImportBlocker.PriceBasisConflict);
        plan.StoredPriceBases.Should().Equal(HistoricalPriceBasis.Raw);
    }

    [Fact]
    public async Task RevisedVwapAfterPreview_RequiresANewPreview()
    {
        var bar = new HistoricalBar(Symbol, D(5), 10m, 11m, 9m, 10m, 1000, "alpaca", PriceBasis: HistoricalPriceBasis.Raw);
        var window = new HistoricalAggregateWindow(bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false)
        { Vwap = 10m, Feed = "iex" };
        var writer = new JsonlBackfillBarWriter(DataRoot);
        await writer.WriteAsync(DataGranularity.Daily, [bar with { AggregateWindow = window }], "alpaca");
        var extension = WriteCsv("date,close\n2024-01-08,11.1\n");
        var plan = await PlanAsync(extension);
        await writer.WriteAsync(DataGranularity.Daily,
            [bar with { AggregateWindow = window with { Vwap = 10.002m } }], "alpaca");
        var apply = () => ApplyAsync(extension, plan.PlanHash);
        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed since the preview*");
    }

    [Fact]
    public async Task StoreChangedAfterPreview_RequiresANewPreview()
    {
        await ImportAsync(WriteCsv(Month1));
        var extension = WriteCsv("date,close\n2024-01-08,11.1\n2024-01-09,11.2\n");
        var plan = await PlanAsync(extension);
        // Another import lands between preview and apply.
        await ImportAsync(WriteCsv("date,close\n2024-01-08,11.1\n"));

        var apply = () => ApplyAsync(extension, plan.PlanHash);

        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed since the preview*");
        var fresh = await PlanAsync(extension);
        fresh.NewSessions.Should().Be(1);
        (await ApplyAsync(extension, fresh.PlanHash)).WrittenSessions.Should().Be(1);
        (await StoredSessionsAsync()).Should().Equal(D(3), D(4), D(5), D(8), D(9));
    }

    [Fact]
    public async Task FileChangedAfterPreview_RequiresANewPreview()
    {
        var csv = WriteCsv(Month1);
        var plan = await PlanAsync(csv);
        await File.WriteAllTextAsync(csv, Month1.Replace("10.9,900", "10.95,900", StringComparison.Ordinal));

        var apply = () => ApplyAsync(csv, plan.PlanHash);

        await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*changed since the preview*");
        Directory.Exists(Path.Combine(DataRoot, Symbol)).Should().BeFalse();
    }

    [Fact]
    public async Task InterruptedBeforeReceipt_RetryWritesNothingTwice()
    {
        var csv = WriteCsv(Month1);
        var receipt = await ImportAsync(csv);
        // Simulate a stop after the bars were written but before the receipt was retained.
        File.Delete(receipt.ReceiptPath!);

        var retry = await PlanAsync(csv);

        retry.NewSessions.Should().Be(0);
        retry.IdenticalSessions.Should().Be(3);
        (await ApplyAsync(csv, retry.PlanHash)).WrittenSessions.Should().Be(0);
        (await StoredSessionsAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Preview_DisclosesSynthesisedPricesAndUnreadColumns()
    {
        var csv = WriteCsv("Date,Close,Adj Close\n2024-01-03,10,9.5\n2024-01-04,10.5,10\n");

        var plan = await PlanAsync(csv);

        plan.OhlcDefaultedFromCloseSessions.Should().Be(2);
        plan.IgnoredColumns.Should().Equal("Adj Close");
        plan.Warnings.Should().Contain(warning => warning.Contains("took them from the close", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileDeclaringAnotherSymbol_IsBlocked()
    {
        var csv = WriteCsv("symbol,date,close\nOTHER,2024-01-03,10\n");

        var plan = await PlanAsync(csv);

        plan.FileSymbol.Should().Be("OTHER");
        plan.Blockers.Should().Contain(HistoricalBarImportBlocker.SymbolMismatch);
    }

    [Fact]
    public void Parse_AdoptsFileDeclaredBasis_WhenCallerDeclaresNone()
    {
        var result = CsvHistoricalBarImporter.ParseDetailed(
            new StringReader("SessionDate,Close,PriceBasis\n2024-01-03,10,SplitAdjusted\n2024-01-04,10.5,split-adjusted\n"), "X");

        result.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        result.BasisDeclaredByFile.Should().BeTrue();
        result.Bars.Should().OnlyContain(bar => bar.PriceBasis == HistoricalPriceBasis.SplitAdjusted);
    }

    [Theory]
    [InlineData("date,close,pricebasis\n2024-01-03,10,SplitAdjusted\n", HistoricalPriceBasis.Raw, "declares price basis SplitAdjusted")]
    [InlineData("date,close,pricebasis\n2024-01-03,10,Raw\n2024-01-04,10,FullyAdjusted\n", HistoricalPriceBasis.Unknown, "Line 3")]
    [InlineData("date,close,pricebasis\n2024-01-03,10,adjusted-ish\n", HistoricalPriceBasis.Unknown, "Line 2")]
    [InlineData("ticker,date,close\nAAA,2024-01-03,10\nBBB,2024-01-04,10\n", HistoricalPriceBasis.Unknown, "one symbol per file")]
    public void Parse_RejectsContradictoryDeclarations(string csv, HistoricalPriceBasis declared, string expected)
    {
        var act = () => CsvHistoricalBarImporter.ParseDetailed(new StringReader(csv), "X", priceBasis: declared);

        act.Should().Throw<FormatException>().WithMessage($"*{expected}*");
    }

    private const string Month1 = """
        date,open,high,low,close,volume
        2024-01-03,10.0,10.6,9.9,10.5,1200
        2024-01-04,10.5,10.9,10.4,10.8,1100
        2024-01-05,10.8,11.0,10.7,10.9,900
        """;

    private static DateOnly D(int day) => new(2024, 1, day);

    private Task<HistoricalBarImportPlan> PlanAsync(
        string csv, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw, bool newSessionsOnly = false) =>
        HistoricalBarIncrementalImport.PlanAsync(csv, DataRoot, Symbol, priceBasis: basis, acceptNewSessionsOnly: newSessionsOnly);

    private Task<HistoricalBarImportReceipt> ApplyAsync(
        string csv, string planHash, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw, bool newSessionsOnly = false) =>
        HistoricalBarIncrementalImport.ApplyAsync(csv, DataRoot, Symbol, planHash, priceBasis: basis, acceptNewSessionsOnly: newSessionsOnly);

    private async Task<HistoricalBarImportReceipt> ImportAsync(string csv, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw)
    {
        var plan = await PlanAsync(csv, basis);
        return await ApplyAsync(csv, plan.PlanHash, basis);
    }

    private async Task<string> StoreFixtureAsync(HistoricalBar bar)
    {
        var stored = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source);
        var policy = new JsonlStoragePolicy(new StorageOptions
        {
            RootPath = DataRoot,
            NamingConvention = FileNamingConvention.BySymbol,
            DatePartition = DatePartition.Daily,
            FilePrefix = "bars_csv"
        });
        var path = policy.GetPath(stored);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(stored, MarketDataJsonContext.HighPerformanceOptions) + "\n");
        return path;
    }

    private async Task<List<HistoricalBar>> StoredBarsAsync()
    {
        var bars = new List<HistoricalBar>();
        await foreach (var evt in new JsonlReplayer(Path.Combine(DataRoot, Symbol)).ReadEventsAsync())
            bars.Add((HistoricalBar)evt.Payload!);
        return bars;
    }

    private async Task<List<DateOnly>> StoredSessionsAsync() =>
        (await StoredBarsAsync()).Select(bar => bar.SessionDate).Order().ToList();

    private string WriteCsv(string content)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content.Replace("\r\n", "\n", StringComparison.Ordinal));
        return path;
    }
}
