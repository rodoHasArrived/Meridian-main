using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>A list reads each kept file once, one at a time, and answers exactly what the first version did.</summary>
public sealed class KeptStudyListingTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-kept-listing-").FullName;
    private readonly string _fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "holdings-scenario", "kept-replay-v1.json"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    public static TheoryData<string, bool> Files() => new()
    {
        { "as kept", true }, { "byte order mark", true }, { "property case", true }, { "extra property", true }, { "content repeated", true },
        { "escapes and emoji", true }, { "id of another file", true }, { "close is text", true },
        { "empty", false }, { "null", false }, { "array", false }, { "cut short", false }, { "trailing text", false }, { "comment", false },
        { "format changed", false }, { "format is a number", false }, { "digest changed", false }, { "digest in capitals", false }, { "digest missing", false },
        { "content edited", false }, { "content null", false }, { "content missing", false }, { "content is an object", false }, { "half a surrogate pair", false }, { "invalid UTF-8", false },
        { "close is a flag", false }, { "path missing", false }, { "one date", false }, { "content cut short", false }, { "another account", false },
    };

    [Theory]
    [MemberData(nameof(Files))]
    public async Task List_AnswersWhatTheFirstVersionDid(string kind, bool listed)
    {
        await WriteAsync(null, Id, Make(kind));
        await WriteAsync(null, new string('a', 32), Encoding.UTF8.GetBytes(_fixture));

        var list = await Records().ListAsync(null);

        var (records, unreadable, notShown) = await FirstVersionAsync(100);
        JsonSerializer.Serialize(list).Should().Be(JsonSerializer.Serialize(new HoldingsReplayRecordListDto(records, unreadable, notShown)));
        (list.Records.Count, list.Unreadable, list.NotShown).Should().Be(listed ? (2, 0, 0) : (1, 1, 0));
    }

    [Fact]
    public async Task List_CountsUnreadableFilesOnlyAmongTheNewest_AndTheRestAsNotShown()
    {
        var at = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 103; i++)
        {
            var id = i.ToString("x32", CultureInfo.InvariantCulture);
            await WriteAsync(null, id, i is 1 or 50 ? "{"u8.ToArray() : Encoding.UTF8.GetBytes(_fixture));
            File.SetLastWriteTimeUtc(PathOf(null, id), at.AddMinutes(i));
        }

        var list = await Records().ListAsync(null);

        (list.Records.Count, list.Unreadable, list.NotShown).Should().Be((99, 1, 3), "file 1 is among the three oldest, which are not read");
    }

    [Fact]
    public async Task List_AfterALargerFileOfAnotherAccount_ShowsNothingOfIt()
    {
        var other = Guid.NewGuid();
        await WriteAsync(other, Id, Rewrite(root => { root["fundAccountId"] = other.ToString(); root["record"]!["note"] = new string('x', 400_000); }));
        (await Records().ListAsync(other)).Records.Should().ContainSingle();
        // Shorter, so the reused buffer still ends in the other account's text.
        await WriteAsync(null, Id, Encoding.UTF8.GetBytes(_fixture));
        await WriteAsync(null, new string('b', 32), Encoding.UTF8.GetBytes(_fixture)[..^40]);

        var list = await Records().ListAsync(null);

        (list.Records.Single().Note, list.Unreadable).Should().Be(("It's a fixture", 1));
        (await Records().ListAsync(Guid.NewGuid())).Should().BeEquivalentTo(new { Unreadable = 0, NotShown = 0 });
    }

    [Fact]
    public async Task List_ParsesEachStudyOnce_AndLetsItGoBeforeTheNext()
    {
        const int count = 12;
        for (var i = 0; i < count; i++)
            await WriteAsync(null, i.ToString("x32", CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(_fixture));
        var (seen, alive) = (new List<WeakReference>(), new List<int>());
        var files = Kept(content =>
        {
            GC.Collect();
            alive.Add(seen.Count(static item => item.IsAlive));
            seen.Add(new WeakReference(content.Baseline));
        });

        var (summaries, _, _) = await files.ListAsync(null, 100, static study => study.Record.Name, CancellationToken.None);

        summaries.Should().HaveCount(count);
        seen.Should().HaveCount(count, "each file is parsed once");
        alive.Should().OnlyContain(static before => before <= 1);
    }

    [Fact]
    public async Task Lists_AtTheSameTime_HoldAtMostTwoFiles_AndAllFinish()
    {
        for (var i = 0; i < 3; i++)
            await WriteAsync(null, i.ToString("x32", CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(_fixture));
        var (now, most) = (0, new ConcurrentBag<int>());
        var files = Kept(_ =>
        {
            most.Add(Interlocked.Increment(ref now));
            // Long enough for a third to arrive, if anything would let it.
            SpinWait.SpinUntil(() => Volatile.Read(ref now) > 2, TimeSpan.FromMilliseconds(40));
            most.Add(Volatile.Read(ref now));
            Interlocked.Decrement(ref now);
        });

        var lists = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => files.ListAsync(null, 100, static study => study.Record.Name, CancellationToken.None))));

        lists.Should().OnlyContain(static list => list.Summaries.Count == 3);
        most.Max().Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task List_Cancelled_StopsAtTheNextFile_AndGivesItsTurnBack()
    {
        for (var i = 0; i < 6; i++)
            await WriteAsync(null, i.ToString("x32", CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(_fixture));
        for (var round = 0; round < 4; round++)
        {
            using var stop = new CancellationTokenSource();
            var opened = 0;
            var files = Kept(_ => { opened++; stop.Cancel(); });
            var list = () => files.ListAsync(null, 100, static study => study.Record.Name, stop.Token);
            await list.Should().ThrowAsync<OperationCanceledException>();
            opened.Should().Be(1);
        }

        // Four cancelled lists over two turns: a turn that was not given back would leave this waiting.
        (await Records().ListAsync(null).WaitAsync(TimeSpan.FromSeconds(30))).Records.Should().HaveCount(6);
    }

    [Fact]
    public async Task List_DoesNotReadAFileLargerThanAnyThatCanBeKept()
    {
        await WriteAsync(null, Id, Encoding.UTF8.GetBytes(_fixture));
        using (var sparse = File.Create(PathOf(null, new string('c', 32))))
            sparse.SetLength(KeptStudyListing.MaximumFileBytes + 1L);

        (await Records().ListAsync(null)).Should().BeEquivalentTo(new { Unreadable = 1, NotShown = 0 });
    }

    // ------------------------------------------------------------------ //

    private byte[] Make(string kind)
    {
        var file = JsonNode.Parse(_fixture)!.AsObject();
        var content = file["content"]!.GetValue<string>();
        byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
        byte[] With(string name, JsonNode? value)
        {
            file[name] = value;
            return Text(file.ToJsonString());
        }
        byte[] Without(string name)
        {
            file.Remove(name);
            return Text(file.ToJsonString());
        }
        return kind switch
        {
            "as kept" => Text(_fixture),
            "byte order mark" => [0xEF, 0xBB, 0xBF, .. Text(_fixture)],
            "property case" => Text(_fixture.Replace("\"contentDigest\"", "\"ContentDigest\"", StringComparison.Ordinal).Replace("\"content\"", "\"CONTENT\"", StringComparison.Ordinal)),
            "extra property" => With("later", new JsonObject { ["content"] = "other" }),
            "content repeated" => Text(_fixture.Replace("\"format\"", "\"content\": \"first\", \"format\"", StringComparison.Ordinal)),
            "escapes and emoji" => Rewrite(static root => root["record"]!["name"] = "\U0001F4C9 \u00C9t\u00E9 \"quoted\" \\ \t"),
            "id of another file" => Rewrite(static root => root["record"]!["recordId"] = new string('d', 32)),
            "empty" => [],
            "null" => Text("null"),
            "array" => Text("[]"),
            "cut short" => Text(_fixture[..^30]),
            "trailing text" => Text(_fixture + " x"),
            "comment" => Text("/* c */" + _fixture),
            "format changed" => With("format", "holdings-replay-record/2"),
            "format is a number" => With("format", 1),
            "digest changed" => With("contentDigest", new string('0', 64)),
            "digest in capitals" => With("contentDigest", file["contentDigest"]!.GetValue<string>().ToUpperInvariant()),
            "digest missing" => Without("contentDigest"),
            "content edited" => With("content", content.Replace("-4000", "-400", StringComparison.Ordinal)),
            "content null" => With("content", null),
            "content missing" => Without("content"),
            "content is an object" => With("content", JsonNode.Parse(content)),
            "half a surrogate pair" => Text(_fixture.Replace("\"content\": \"", "\"content\": \"\\ud800", StringComparison.Ordinal)),
            "invalid UTF-8" => Broken(Text(_fixture)),
            "close is text" => Rewrite(static root => root["baseline"]!["closes"]![0]!["values"]![1] = "90"),
            "close is a flag" => Rewrite(static root => root["baseline"]!["closes"]![0]!["values"]![1] = true),
            "path missing" => Rewrite(static root => root["record"]!["result"]!.AsObject().Remove("path")),
            "one date" => Rewrite(static root => root["baseline"]!["dates"] = new JsonArray("2020-03-02")),
            "content cut short" => Sealed(content[..^1]),
            "another account" => Rewrite(static root => root["fundAccountId"] = Guid.NewGuid().ToString()),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        static byte[] Broken(byte[] bytes)
        {
            bytes[bytes.AsSpan().IndexOf("synthetic"u8)] = 0xFF;
            return bytes;
        }
    }

    /// <summary>The fixture with its content changed and its digest made again, as another version could have written it.</summary>
    private byte[] Rewrite(Action<JsonNode> change)
    {
        var file = JsonNode.Parse(_fixture)!;
        var content = JsonNode.Parse(file["content"]!.GetValue<string>())!;
        change(content);
        return Sealed(content.ToJsonString());
    }

    private byte[] Sealed(string text)
    {
        var file = JsonNode.Parse(_fixture)!;
        (file["content"], file["contentDigest"]) = (text, Sha256Digest.ComputeUtf8(text));
        return Encoding.UTF8.GetBytes(file.ToJsonString());
    }

    /// <summary>What #4826 did: all envelopes as text, parsed to check them and again to list them. Do not optimize it.</summary>
    private async Task<(IReadOnlyList<HoldingsReplayRecordSummaryDto> Records, int Unreadable, int NotShown)> FirstVersionAsync(int maximum)
    {
        var type = KeptStudyJsonContext.Default.HoldingsReplayRecordContent;
        HoldingsReplayRecordContent? Parse(KeptStudyFile file) => JsonSerializer.Deserialize(file.Content, type) is { } study ? Open(study, file.ContentDigest) : null;
        var store = new Meridian.Storage.Store.WriteOnceJsonStore<KeptStudyFile>(Path.GetDirectoryName(PathOf(null, Id))!, KeptStudyJsonContext.Default.KeptStudyFile, "kept replay",
            file => file.Format == HoldingsReplayRecordService.RecordFormat && file.Content is not null && file.ContentDigest == Sha256Digest.ComputeUtf8(file.Content)
                && Parse(file) is { } study && study.FundAccountId is null);
        var (files, unreadable, total) = await store.ListAsync(maximum);
        return ([.. files.Select(file => Parse(file)!.Record).OrderByDescending(static record => record.KeptAt).Select(static record => new HoldingsReplayRecordSummaryDto(
            record.RecordId, record.Name, record.Note, record.KeptAt, record.KeptBy, record.Source, record.Result.Assumptions, record.Result.From, record.Result.To, record.Result.Currency,
            record.Result.Current?.EndChange, record.Result.Current?.WorstChange, record.Result.Holdings.Count(static holding => holding.Quantity != 0m && holding.Excluded is not null)))],
            unreadable, total - files.Count - unreadable);
    }

    private static HoldingsReplayRecordContent? Open(HoldingsReplayRecordContent content, string digest) => content is
    {
        Record: { Result: { Assumptions: not null, Holdings: not null, Path: not null }, RecordId: not null, Name: not null },
        Baseline: { Holdings: { Positions: not null, Marks: not null, References: not null }, Dates.Count: > 1, Closes: not null }
    } ? content with { Record = content.Record with { ContentDigest = digest } } : null;

    private KeptStudyFiles<HoldingsReplayRecordContent> Kept(Action<HoldingsReplayRecordContent> opened) => new(
        Path.Combine(_root, "risk", "holdings-replays"), HoldingsReplayRecordService.RecordFormat, "kept replay", KeptStudyJsonContext.Default.HoldingsReplayRecordContent,
        (content, digest) => { opened(content); return Open(content, digest); }, static content => (content.FundAccountId, content.Record.RecordId));

    // Listing never replays anything.
    private HoldingsReplayRecordService Records() => new(null!, _root);

    private string PathOf(Guid? account, string id) => Path.Combine(_root, "risk", "holdings-replays", account?.ToString("N") ?? "whole-book", $"{id}.json");

    private async Task WriteAsync(Guid? account, string id, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(account, id))!);
        await File.WriteAllBytesAsync(PathOf(account, id), bytes);
    }
}
