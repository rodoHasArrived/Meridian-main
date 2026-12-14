using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class AuditChainServiceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly AuditChainService _service;

    public AuditChainServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"mdc_audit_chain_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testRoot);
        _service = new AuditChainService();
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyChainAsync_DetectsDataFileTampering()
    {
        var dataPath = Path.Combine(_testRoot, "sample.jsonl");
        await File.WriteAllTextAsync(dataPath, "before tamper");

        await _service.AppendEntryAsync(dataPath);

        await File.WriteAllTextAsync(dataPath, "after tamper");

        var chainLogPath = Path.Combine(_testRoot, "chain.log");
        var result = await _service.VerifyChainAsync(chainLogPath);

        Assert.False(result.IsValid);
        Assert.Equal(dataPath, result.FirstTamperPath);
    }

    [Fact]
    public async Task VerifyChainAsync_MissingChainLog_IsInvalid()
    {
        var chainLogPath = Path.Combine(_testRoot, "chain.log");

        var result = await _service.VerifyChainAsync(chainLogPath);

        Assert.False(result.IsValid);
        Assert.Equal(chainLogPath, result.FirstTamperPath);
    }

    [Fact]
    public async Task VerifyChainAsync_CallerCancellation_ThrowsInsteadOfReportingAnInvalidChain()
    {
        var dataPath = Path.Combine(_testRoot, "cancelled.jsonl");
        await File.WriteAllTextAsync(dataPath, "line-1");
        await _service.AppendEntryAsync(dataPath);
        var chainLogPath = Path.Combine(_testRoot, "chain.log");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // An interrupted verification read nothing; IsValid = false would read as tamper evidence.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.VerifyChainAsync(chainLogPath, cts.Token));

        var result = await _service.VerifyChainAsync(chainLogPath);
        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task VerifyChainAsync_ValidChain_IsValid()
    {
        var dataPath = Path.Combine(_testRoot, "valid.jsonl");
        await File.WriteAllTextAsync(dataPath, "line-1");

        await _service.AppendEntryAsync(dataPath);

        var chainLogPath = Path.Combine(_testRoot, "chain.log");
        var result = await _service.VerifyChainAsync(chainLogPath);

        Assert.True(result.IsValid);
        Assert.Equal(1, result.EntriesChecked);
    }

    [Fact]
    public async Task AppendEntryAsync_CorruptedEarlierLink_LeavesChainUnchanged()
    {
        var dataPath = Path.Combine(_testRoot, "original.jsonl");
        await File.WriteAllTextAsync(dataPath, "payload");
        await _service.AppendEntryAsync(dataPath);
        await _service.AppendEntryAsync(dataPath);
        var chainPath = Path.Combine(_testRoot, "chain.log");
        var lines = await File.ReadAllLinesAsync(chainPath);
        lines[0] = lines[0].Replace("original.jsonl", "tampered.jsonl", StringComparison.Ordinal);
        await File.WriteAllLinesAsync(chainPath, lines);
        var retained = await File.ReadAllBytesAsync(chainPath);

        await Assert.ThrowsAsync<InvalidDataException>(() => new AuditChainService().AppendEntryAsync(dataPath));

        Assert.Equal(retained, await File.ReadAllBytesAsync(chainPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n \n")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"hash\":null}")]
    [InlineData("{\"hash\":42}")]
    [InlineData("{\"hash\":\"\"}")]
    public async Task AppendEntryAsync_InvalidRetainedChain_ThrowsWithoutReplacingHistory(string retainedText)
    {
        var dataPath = Path.Combine(_testRoot, "next.jsonl");
        await File.WriteAllTextAsync(dataPath, "payload");
        var chainPath = Path.Combine(_testRoot, "chain.log");
        await File.WriteAllTextAsync(chainPath, retainedText);
        var retained = await File.ReadAllBytesAsync(chainPath);

        var exception = await Record.ExceptionAsync(() => new AuditChainService().AppendEntryAsync(dataPath));

        Assert.NotNull(exception);
        Assert.True(exception is InvalidDataException or System.Text.Json.JsonException);
        Assert.Equal(retained, await File.ReadAllBytesAsync(chainPath));
    }

    [Fact]
    public async Task AppendEntryAsync_ConcurrentServiceInstances_PreserveSingleChain()
    {
        var services = Enumerable.Range(0, 4).Select(_ => new AuditChainService()).ToArray();
        var files = Enumerable.Range(0, 24)
            .Select(index => Path.Combine(_testRoot, $"concurrent-{index:D2}.jsonl"))
            .ToArray();
        await Task.WhenAll(files.Select((path, index) => File.WriteAllTextAsync(path, $"payload-{index}")));

        await Task.WhenAll(files.Select((path, index) =>
            services[index % services.Length].AppendEntryAsync(path)));

        var result = await _service.VerifyChainAsync(Path.Combine(_testRoot, "chain.log"));
        Assert.True(result.IsValid);
        Assert.Equal(files.Length, result.EntriesChecked);
    }
}
