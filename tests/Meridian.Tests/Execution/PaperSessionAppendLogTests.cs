using System.Text;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The order, fill and acknowledgement logs are appended in place, so a crash can leave one
/// unterminated final line. A torn one was never acknowledged and is ignored; a whole one is kept.
/// </summary>
public sealed class PaperSessionAppendLogTests : IDisposable
{
    private const string Session = "session-1";
    private const string Orders = "orders.jsonl";
    private const string Claims = "fills.jsonl";
    private const string Acknowledgements = "fills.applied.jsonl";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-append-logs-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(Orders)]
    [InlineData(Claims)]
    [InlineData(Acknowledgements)]
    public async Task TornFinalLine_IsIgnoredByLoadAndReplacedByTheNextAppend(string log)
    {
        await AppendAsync(Store(), 1);
        await AppendAsync(Store(), 2);
        var whole = await File.ReadAllBytesAsync(PathOf(log));
        var secondLine = whole.AsSpan(0, whole.Length - 1).LastIndexOf((byte)'\n') + 1;

        // Every length a crash could have left of the second line, short of the whole record.
        for (var length = secondLine; length < whole.Length - 1; length += 7)
        {
            await File.WriteAllBytesAsync(PathOf(log), whole[..length]);
            await AssertLoadsAsync(log, retained: 1);
        }

        await AppendAsync(Store(), 2);

        await AssertLoadsAsync(log, retained: 2);
        (await File.ReadAllLinesAsync(PathOf(log))).Should().HaveCount(2);
        (await File.ReadAllBytesAsync(PathOf(log))).Should().EndWith("\n"u8.ToArray());
    }

    [Theory]
    [InlineData(Orders)]
    [InlineData(Claims)]
    [InlineData(Acknowledgements)]
    public async Task TornFirstLine_LeavesAnEmptyLogThatStillAcceptsAppends(string log)
    {
        await AppendAsync(Store(), 1);
        var whole = await File.ReadAllBytesAsync(PathOf(log));
        await File.WriteAllBytesAsync(PathOf(log), whole[..(whole.Length / 2)]);
        if (log == Claims)
            File.Delete(PathOf(Acknowledgements)); // An acknowledgement always follows a durable claim.

        await AssertLoadsAsync(log, retained: 0);
        await AppendAsync(Store(), 1);

        await AssertLoadsAsync(log, retained: 1);
    }

    [Theory]
    [InlineData(Orders)]
    [InlineData(Claims)]
    [InlineData(Acknowledgements)]
    public async Task WholeFinalRecordWithoutNewline_IsReadAndSurvivesTheNextAppend(string log)
    {
        var store = Store();
        await AppendAsync(store, 1);
        var whole = await File.ReadAllBytesAsync(PathOf(log));
        await File.WriteAllBytesAsync(PathOf(log), whole[..^1]);

        await AssertLoadsAsync(log, retained: 1);
        (await File.ReadAllBytesAsync(PathOf(log))).Should().Equal(whole[..^1], "reading must not repair the log");
        await AppendAsync(store, 2);

        await AssertLoadsAsync(log, retained: 2);
        (await File.ReadAllBytesAsync(PathOf(log))).Should().StartWith(whole);
    }

    [Fact]
    public async Task WholeFinalRecordAfterByteOrderMark_IsKept()
    {
        await AppendAsync(Store(), 1);
        var whole = await File.ReadAllBytesAsync(PathOf(Claims));
        await File.WriteAllBytesAsync(PathOf(Claims), [.. Encoding.UTF8.GetPreamble(), .. whole[..^1]]);

        await AppendAsync(Store(), 2);

        await AssertLoadsAsync(Claims, retained: 2);
    }

    [Theory]
    [InlineData(Claims, "{\"torn\":")]
    [InlineData(Claims, "{}")]
    [InlineData(Acknowledgements, "{\"torn\":")]
    [InlineData(Acknowledgements, "{}")]
    public async Task CorruptTerminatedLine_StillFailsClosed(string log, string corrupt)
    {
        var store = Store();
        await AppendAsync(store, 1);
        await AppendAsync(store, 2);
        var lines = await File.ReadAllLinesAsync(PathOf(log));

        foreach (var content in new[] { $"{lines[0]}\n{corrupt}\n{lines[1]}\n", $"{lines[0]}\n{lines[1]}\n{corrupt}\n" })
        {
            await File.WriteAllTextAsync(PathOf(log), content);
            var load = () => Store().LoadFillRecordsAsync(Session);
            var append = () => store.TryAppendFillAsync(Session, Fill(3));

            await load.Should().ThrowAsync<Exception>();
            await append.Should().ThrowAsync<Exception>();
            (await File.ReadAllTextAsync(PathOf(log))).Should().Be(content);
        }
    }

    [Fact]
    public async Task WholeButInvalidFinalRecord_FailsClosedInsteadOfBeingTruncated()
    {
        var store = Store();
        await AppendAsync(store, 1);
        await File.AppendAllTextAsync(PathOf(Claims), (await File.ReadAllTextAsync(PathOf(Claims)))
            .TrimEnd('\n').Replace("\"SYN\"", "\"SYX\"", StringComparison.Ordinal));
        var retained = await File.ReadAllBytesAsync(PathOf(Claims));

        var append = () => store.TryAppendFillAsync(Session, Fill(2));

        await append.Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllBytesAsync(PathOf(Claims))).Should().Equal(retained);
    }

    [Theory]
    [InlineData(true, PaperSessionFillAppendStatus.ExistingSame)]
    [InlineData(false, PaperSessionFillAppendStatus.Added)]
    public async Task RetryAfterInterruptedAppend_RetainsTheFillOnce(bool wholeRecordReachedDisk, PaperSessionFillAppendStatus expected)
    {
        var store = Store();
        await store.TryAppendFillAsync(Session, Fill(1));
        await store.TryAppendFillAsync(Session, Fill(2));
        var content = await File.ReadAllBytesAsync(PathOf(Claims));
        await File.WriteAllBytesAsync(PathOf(Claims), wholeRecordReachedDisk ? content[..^1] : content[..^20]);

        (await store.TryAppendFillAsync(Session, Fill(2))).Status.Should().Be(expected);
        (await store.TryAppendFillAsync(Session, Fill(3))).Status.Should().Be(PaperSessionFillAppendStatus.Added);
        (await store.TryAppendFillAsync(Session, Fill(2))).Status.Should().Be(PaperSessionFillAppendStatus.ExistingSame);

        (await Store().LoadFillRecordsAsync(Session)).Should().HaveCount(3);
        (await File.ReadAllLinesAsync(PathOf(Claims))).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(Orders)]
    [InlineData(Claims)]
    [InlineData(Acknowledgements)]
    public async Task Append_ExtendsTheSameFile(string log)
    {
        var store = Store();
        await AppendAsync(store, 1);
        // A handle follows the file, not its name: a rewritten log would leave this one unchanged.
        await using var original = new FileStream(PathOf(log), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var before = original.Length;

        await AppendAsync(store, 2);

        original.Length.Should().BeGreaterThan(before).And.Be(new FileInfo(PathOf(log)).Length);
    }

    [Fact]
    public async Task CancelledAppend_LeavesTheLogsUnchanged()
    {
        var store = Store();
        await AppendAsync(store, 1);
        var before = await File.ReadAllBytesAsync(PathOf(Orders));

        var append = () => store.AppendOrderUpdateAsync(Session, Order(2), new CancellationToken(canceled: true));

        await append.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllBytesAsync(PathOf(Orders))).Should().Equal(before);
    }

    [Fact]
    public async Task ReadsDuringAppends_AlwaysSeeWholeAcknowledgedRecords()
    {
        var writer = Store();
        var reader = Store();
        await AppendAsync(writer, 1);
        var writing = Task.Run(async () =>
        {
            for (var number = 2; number <= 40; number++)
                await AppendAsync(writer, number);
        });

        var seen = 0;
        while (!writing.IsCompleted)
        {
            var orders = (await reader.LoadOrderHistoryAsync(Session)).Count;
            orders.Should().BeGreaterThanOrEqualTo(seen);
            seen = orders;
            (await reader.LoadFillRecordsAsync(Session)).Should().NotBeEmpty();
        }

        await writing;
        (await reader.LoadOrderHistoryAsync(Session)).Should().HaveCount(40);
        (await reader.LoadFillRecordsAsync(Session)).Should().HaveCount(40).And.OnlyContain(record => record.IsApplied);
    }

    private JsonlFilePaperSessionStore Store() => new(_root, NullLogger<JsonlFilePaperSessionStore>.Instance);

    private string PathOf(string log) => Path.Combine(_root, Session, log);

    private static async Task AppendAsync(JsonlFilePaperSessionStore store, int number)
    {
        var fill = Fill(number);
        if ((await store.LoadOrderHistoryAsync(Session)).All(order => order.OrderId != fill.Fill.OrderId))
            await store.AppendOrderUpdateAsync(Session, Order(number));
        await store.TryAppendFillAsync(Session, fill);
        await store.MarkFillAppliedAsync(Session, fill.FillId, fill.CanonicalHash);
    }

    private async Task AssertLoadsAsync(string log, int retained)
    {
        var store = Store();
        if (log == Orders)
        {
            (await store.LoadOrderHistoryAsync(Session)).Select(order => order.OrderId)
                .Should().Equal(Enumerable.Range(1, retained).Select(number => $"order-{number}"));
            return;
        }

        // A claim cannot be torn once its acknowledgement exists, so drop the later acknowledgement.
        if (log == Claims && File.Exists(PathOf(Acknowledgements)))
        {
            var kept = (await File.ReadAllLinesAsync(PathOf(Acknowledgements))).Take(retained);
            await File.WriteAllTextAsync(PathOf(Acknowledgements), string.Concat(kept.Select(line => line + "\n")));
        }

        var fills = await store.LoadFillRecordsAsync(Session);
        (log == Claims ? fills.Count : fills.Count(fill => fill.IsApplied)).Should().Be(retained);
    }

    private static OrderState Order(int number) => new()
    {
        OrderId = $"order-{number}",
        Symbol = "SYN",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 1m,
        Status = OrderStatus.Filled,
        CreatedAt = DateTimeOffset.UnixEpoch
    };

    private static PaperSessionFillRecord Fill(int number) => PaperSessionFillRecord.CreateCanonical(new ExecutionReport
    {
        OrderId = $"order-{number}",
        ReportType = ExecutionReportType.Fill,
        Symbol = "SYN",
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = 1m,
        FilledQuantity = 1m,
        FillPrice = 100m + number,
        Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(number)
    });
}
