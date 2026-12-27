using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Operations;
using Meridian.Storage.Operations;
using Xunit;

namespace Meridian.Tests.Storage.Operations;

/// <summary>
/// A store that has already verified the history must react to every outside change exactly as a
/// newly started one does, even when the file keeps its length and write time.
/// </summary>
public sealed class FileOperationalCaseHistoryVerifiedPrefixTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-verified-prefix-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("none")]
    [InlineData("edit-first-record")]
    [InlineData("edit-last-record")]
    [InlineData("swap-records")]
    [InlineData("drop-last-record")]
    [InlineData("drop-final-line-ending")]
    [InlineData("append-to-unterminated-line")]
    [InlineData("append-blank-line")]
    [InlineData("append-malformed-line")]
    [InlineData("append-repeated-record")]
    [InlineData("append-byte-order-mark")]
    [InlineData("empty")]
    [InlineData("delete")]
    public async Task ChangedHistory_IsHandledAsByANewlyStartedStore(string change)
    {
        var store = new FileOperationalCaseHistoryStore(_root);
        for (var number = 0; number < 4; number++)
            await store.AppendAsync(Request(number));
        (await store.ReadAsync(new OperationalCaseHistoryQuery())).Should().HaveCount(4);
        var intact = await File.ReadAllBytesAsync(store.HistoryPath);
        var writtenAt = File.GetLastWriteTimeUtc(store.HistoryPath);

        if (change == "delete")
        {
            File.Delete(store.HistoryPath);
        }
        else
        {
            await File.WriteAllBytesAsync(store.HistoryPath, Changed(change, intact));
            File.SetLastWriteTimeUtc(store.HistoryPath, writtenAt);
        }

        var expected = await OutcomeAsync(new FileOperationalCaseHistoryStore(_root));
        (await OutcomeAsync(store)).Should().Be(expected);
        (await OutcomeAsync(store)).Should().Be(expected, "a rejected history must not become the verified one");
        if (change is not "none" and not "drop-final-line-ending")
            expected.Should().StartWith(nameof(InvalidDataException));

        await File.WriteAllBytesAsync(store.HistoryPath, intact);
        (await store.AppendAsync(Request(4))).Sequence.Should().Be(5);
        (await OutcomeAsync(store)).Should().Be(await OutcomeAsync(new FileOperationalCaseHistoryStore(_root)));
    }

    [Fact]
    public async Task RecordsAppendedByAnotherStore_AreReadAndChainedOnto()
    {
        var first = new FileOperationalCaseHistoryStore(_root);
        var second = new FileOperationalCaseHistoryStore(_root);
        for (var number = 0; number < 6; number++)
            (await (number % 2 == 0 ? first : second).AppendAsync(Request(number))).Sequence.Should().Be(number + 1);

        (await OutcomeAsync(first)).Should().Be(await OutcomeAsync(new FileOperationalCaseHistoryStore(_root)));
        (await first.ReadAsync(new OperationalCaseHistoryQuery { AfterSequence = 4 })).Select(static record => record.Sequence)
            .Should().Equal(5, 6);
    }

    [Fact]
    public async Task PagedReads_ReturnEveryRecordOnce_AndStillVerifyTheWholeHistory()
    {
        var store = new FileOperationalCaseHistoryStore(_root);
        for (var number = 0; number < 5; number++)
            await store.AppendAsync(Request(number));

        var sequences = new List<long>();
        long? after = null;
        while (true)
        {
            var page = await new FileOperationalCaseHistoryStore(_root).ReadAsync(
                new OperationalCaseHistoryQuery { AfterSequence = after, MaxRecords = 2 });
            if (page.Count == 0)
                break;
            page.Count.Should().BeLessThanOrEqualTo(2);
            sequences.AddRange(page.Select(static record => record.Sequence));
            after = page[^1].Sequence;
        }

        sequences.Should().Equal(1, 2, 3, 4, 5);

        // Damage in the last record must refuse even a first page that does not include it.
        var lines = await File.ReadAllLinesAsync(store.HistoryPath);
        lines[^1] = lines[^1][..^2];
        await File.WriteAllLinesAsync(store.HistoryPath, lines);
        Func<Task> read = async () => await new FileOperationalCaseHistoryStore(_root).ReadAsync(
            new OperationalCaseHistoryQuery { MaxRecords = 1 });
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task NonPositivePageSize_IsRejected()
    {
        Func<Task> read = async () => await new FileOperationalCaseHistoryStore(_root).ReadAsync(
            new OperationalCaseHistoryQuery { MaxRecords = 0 });

        await read.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static byte[] Changed(string change, byte[] intact)
    {
        var text = Encoding.UTF8.GetString(intact);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line + "\n").ToArray();
        return change switch
        {
            "none" => intact,
            "edit-first-record" => Encoding.UTF8.GetBytes(text.Replace("Reason 0", "Reason X", StringComparison.Ordinal)),
            "edit-last-record" => Encoding.UTF8.GetBytes(text.Replace("Reason 3", "Reason X", StringComparison.Ordinal)),
            "swap-records" => Encoding.UTF8.GetBytes(string.Concat(lines[1], lines[0], lines[2], lines[3])),
            "drop-last-record" => Encoding.UTF8.GetBytes(string.Concat(lines[..3])),
            "drop-final-line-ending" => intact[..^1],
            "append-to-unterminated-line" => [.. intact[..^1], .. "{}\n"u8],
            "append-blank-line" => [.. intact, .. "\n"u8],
            "append-malformed-line" => [.. intact, .. "{\"caseId\":\n"u8],
            "append-repeated-record" => [.. intact, .. Encoding.UTF8.GetBytes(lines[3])],
            "append-byte-order-mark" => [.. intact, 0xEF, 0xBB, 0xBF, .. "\n"u8],
            "empty" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null)
        };
    }

    private static async Task<string> OutcomeAsync(FileOperationalCaseHistoryStore store)
    {
        try
        {
            return JsonSerializer.Serialize(await store.ReadAsync(new OperationalCaseHistoryQuery()));
        }
        catch (InvalidDataException exception)
        {
            return $"{nameof(InvalidDataException)}: {exception.Message}";
        }
    }

    private static OperationalCaseHistoryAppendRequest Request(int number) => new()
    {
        CaseId = $"case-{number}",
        CaseType = "synthetic-case",
        HistoryEventId = $"event-{number}",
        EventType = "Recorded",
        OccurredAtUtc = new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.Zero),
        ActorId = "synthetic",
        Reason = $"Reason {number}",
        CorrelationId = $"correlation-{number}",
        InputHashSha256 = new string('a', 64)
    };
}
