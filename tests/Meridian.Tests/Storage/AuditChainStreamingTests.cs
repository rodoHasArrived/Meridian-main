using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Storage.Archival;
using Meridian.Storage.Services;

namespace Meridian.Tests.Storage;

/// <summary>
/// Retained audit generations must keep the same verdict, first failure and source evidence
/// when verification reads incrementally instead of materializing the complete log.
/// </summary>
public sealed class AuditChainStreamingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"audit-streaming-{Guid.NewGuid():N}");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private string ChainPath => Path.Combine(_root, "chain.log");

    public AuditChainStreamingTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task VerifyChainAsync_PreCancelledAndExclusivelyLocked_PropagatesCancellationBeforeOpening()
    {
        await CreateChainAsync();
        using var exclusive = new FileStream(ChainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Func<Task> verify = () => new AuditChainService().VerifyChainAsync(ChainPath, cancellation.Token);

        var failure = await verify.Should().ThrowAsync<OperationCanceledException>();
        failure.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task VerifyAuditChainAsync_IndependentMultiFileChain_PreservesVerdictAndRetainedBytes()
    {
        var fixture = await CreateChainAsync();
        var retainedChain = await File.ReadAllBytesAsync(ChainPath, _timeout.Token);
        var checksumService = new StorageChecksumService(auditChainService: new AuditChainService());

        var result = await checksumService.VerifyAuditChainAsync(_root, _timeout.Token).WaitAsync(_timeout.Token);

        result.Should().BeEquivalentTo(new AuditChainVerifyResult { IsValid = true, EntriesChecked = 5 });
        (await File.ReadAllBytesAsync(ChainPath, _timeout.Token)).Should().Equal(retainedChain);
        for (var index = 0; index < fixture.Paths.Length; index++)
            (await File.ReadAllTextAsync(fixture.Paths[index], _timeout.Token)).Should().Be(fixture.Payloads[index]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task VerifyChainAsync_ChangedSourceAtFirstMiddleOrLastEntry_ReportsFirstFailure(int damagedIndex)
    {
        var fixture = await CreateChainAsync();
        // Damage every later source too: the first failure, not the last one, is authoritative.
        for (var index = damagedIndex; index < fixture.Paths.Length; index++)
            await File.WriteAllTextAsync(fixture.Paths[index], "changed retained observation", _timeout.Token);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        AssertFailure(result, fixture, damagedIndex);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    public async Task VerifyChainAsync_BrokenEntryHashOrPredecessor_ReportsSameFirstFailure(int damagedIndex, bool brokenPredecessor)
    {
        var fixture = await CreateChainAsync();
        var damaged = JsonNode.Parse(fixture.Lines[damagedIndex])!.AsObject();
        if (brokenPredecessor)
        {
            // Rehash this entry independently so only the predecessor check can reject it.
            damaged["prev"] = new string('f', 64);
            damaged["hash"] = HashUtf8(fixture.Paths[damagedIndex] +
                damaged["fileHash"]!.GetValue<string>() + damaged["prev"]!.GetValue<string>());
        }
        else
        {
            damaged["hash"] = new string('0', 64);
        }
        fixture.Lines[damagedIndex] = damaged.ToJsonString();
        await WriteChainAsync(fixture.Lines);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        AssertFailure(result, fixture, damagedIndex);
    }

    [Fact]
    public async Task VerifyChainAsync_BomBlankLinesAndMalformedTail_PreservesPhysicalLineNumbers()
    {
        var fixture = await CreateChainAsync();
        var content = $"\r\n \r\n{fixture.Lines[0]}\r\n\t\r\n{fixture.Lines[1]}\r\n{{";
        await File.WriteAllTextAsync(ChainPath, content, new UTF8Encoding(true), _timeout.Token);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        result.Should().BeEquivalentTo(new AuditChainVerifyResult
        {
            IsValid = false,
            EntriesChecked = 3,
            FirstTamperPath = "<line 6>"
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyChainAsync_UnterminatedLastLine_DistinguishesCompleteJsonFromPartialTail(bool partialTail)
    {
        var fixture = await CreateChainAsync();
        var content = string.Join('\n', fixture.Lines) + (partialTail ? "\n{\"path\":" : string.Empty);
        await File.WriteAllTextAsync(ChainPath, content, new UTF8Encoding(false), _timeout.Token);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        result.Should().BeEquivalentTo(new AuditChainVerifyResult
        {
            IsValid = !partialTail,
            EntriesChecked = partialTail ? 6 : 5,
            FirstTamperPath = partialTail ? "<line 6>" : null
        });
    }

    [Fact]
    public async Task VerifyChainAsync_MissingSecondSource_RetainsFailureTimestampAndCount()
    {
        var fixture = await CreateChainAsync();
        File.Delete(fixture.Paths[1]);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        AssertFailure(result, fixture, 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t\r\n")]
    public async Task VerifyChainAsync_NoNonblankEntries_PreservesExistingEmptyVerificationBehavior(string content)
    {
        await File.WriteAllTextAsync(ChainPath, content, _timeout.Token);

        var result = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);

        result.Should().BeEquivalentTo(new AuditChainVerifyResult { IsValid = true });
    }

    [Fact]
    public async Task OpenChainSnapshot_AtomicSuccessorPublication_KeepsOpenedGeneration()
    {
        var fixture = await CreateChainAsync(entryCount: 128);
        new FileInfo(ChainPath).Length.Should().BeGreaterThan(32 * 1024,
            "verification must read beyond its initial buffers after replacement");
        using var reader = AuditChainService.OpenChainSnapshot(ChainPath);
        (await reader.ReadLineAsync(_timeout.Token)).Should().Be(fixture.Lines[0]);
        var previousHash = JsonNode.Parse(fixture.Lines[^1])!["hash"]!.GetValue<string>();
        var successor = MakeLine(fixture.Paths[0], fixture.Payloads[0], previousHash, fixture.Timestamps[^1].AddMinutes(1));

        // This is the real copy-on-write publication used by the audit appender. A Windows
        // reader must allow replacement while continuing to consume its original handle.
        await AtomicFileWriter.AppendLinesAsync(ChainPath, [successor], _timeout.Token).WaitAsync(_timeout.Token);

        var remaining = new List<string>();
        while (await reader.ReadLineAsync(_timeout.Token) is { } line)
            remaining.Add(line);
        remaining.Should().Equal(fixture.Lines.Skip(1));
        var current = await new AuditChainService().VerifyChainAsync(ChainPath, _timeout.Token).WaitAsync(_timeout.Token);
        current.Should().BeEquivalentTo(new AuditChainVerifyResult { IsValid = true, EntriesChecked = 129 });
        (await File.ReadAllLinesAsync(ChainPath, _timeout.Token)).Should().Equal(fixture.Lines.Concat([successor]));
    }

    [Fact]
    public async Task OpenChainSnapshot_DisposedReader_ReleasesItsOwnedFileHandle()
    {
        await CreateChainAsync();
        using (var reader = AuditChainService.OpenChainSnapshot(ChainPath))
            (await reader.ReadLineAsync(_timeout.Token)).Should().NotBeNull();

        using var exclusive = new FileStream(ChainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        exclusive.CanWrite.Should().BeTrue();
    }

    private async Task<ChainFixture> CreateChainAsync(int entryCount = 5)
    {
        var paths = new string[entryCount];
        var payloads = new string[entryCount];
        var lines = new string[entryCount];
        var timestamps = new DateTimeOffset[entryCount];
        var predecessor = string.Empty;
        for (var index = 0; index < paths.Length; index++)
        {
            paths[index] = Path.Combine(_root, $"synthetic-{index}.jsonl");
            payloads[index] = $"{{\"symbol\":\"SYNTH-{index}\",\"price\":123.4500,\"quantity\":10,\"currency\":\"USD\"}}\n";
            timestamps[index] = new DateTimeOffset(2026, 1, 5, 9, 30, 0, TimeSpan.Zero).AddMinutes(index);
            await File.WriteAllTextAsync(paths[index], payloads[index], new UTF8Encoding(false), _timeout.Token);
            lines[index] = MakeLine(paths[index], payloads[index], predecessor, timestamps[index]);
            predecessor = JsonNode.Parse(lines[index])!["hash"]!.GetValue<string>();
        }
        await WriteChainAsync(lines);
        return new ChainFixture(paths, payloads, lines, timestamps);
    }

    private Task WriteChainAsync(IEnumerable<string> lines) =>
        File.WriteAllTextAsync(ChainPath, string.Join('\n', lines) + "\n", new UTF8Encoding(false), _timeout.Token);

    private static string MakeLine(string path, string payload, string predecessor, DateTimeOffset timestamp)
    {
        var fileHash = HashUtf8(payload);
        return JsonSerializer.Serialize(new
        {
            path,
            fileHash,
            hash = HashUtf8(path + fileHash + predecessor),
            prev = predecessor,
            ts = timestamp.ToString("O", CultureInfo.InvariantCulture)
        });
    }

    // The oracle intentionally uses the BCL, independently of Meridian's digest helper.
    private static string HashUtf8(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void AssertFailure(AuditChainVerifyResult result, ChainFixture fixture, int damagedIndex) =>
        result.Should().BeEquivalentTo(new AuditChainVerifyResult
        {
            IsValid = false,
            EntriesChecked = damagedIndex + 1,
            FirstTamperPath = fixture.Paths[damagedIndex],
            TamperedAt = fixture.Timestamps[damagedIndex]
        });

    public void Dispose()
    {
        _timeout.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed record ChainFixture(string[] Paths, string[] Payloads, string[] Lines, DateTimeOffset[] Timestamps);
}
