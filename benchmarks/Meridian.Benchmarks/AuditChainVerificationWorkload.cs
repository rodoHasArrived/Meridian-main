using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meridian.Storage.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Deterministic retained evidence for the archive-health audit verification call boundary.
/// Setup constructs the chain independently of the production append and digest helpers,
/// so setup is linear and does not validate the implementation with its own output.
/// </summary>
public sealed class AuditChainVerificationWorkload : IDisposable
{
    private static readonly DateTimeOffset EvidenceTimestamp = new(2026, 12, 1, 13, 30, 0, TimeSpan.Zero);
    private const string SourceContent =
        "{\"symbol\":\"SYNTH\",\"price\":101.25,\"quantity\":10,\"currency\":\"USD\",\"source\":\"synthetic-benchmark\",\"timestamp\":\"2026-12-01T13:30:00.0000000+00:00\"}\n";

    private readonly StorageChecksumService _checksums;
    private readonly string _sourceDigest;
    private readonly string _chainDigest;
    private bool _disposed;

    private AuditChainVerificationWorkload(
        int entryCount,
        bool corruptFirstEntry,
        string dataRoot,
        string sourceDigest,
        string chainDigest)
    {
        EntryCount = entryCount;
        CorruptFirstEntry = corruptFirstEntry;
        DataRoot = dataRoot;
        SourcePath = Path.Combine(dataRoot, "retained-trade.jsonl");
        ChainLogPath = Path.Combine(dataRoot, "chain.log");
        SourceBytes = new FileInfo(SourcePath).Length;
        ChainBytes = new FileInfo(ChainLogPath).Length;
        _sourceDigest = sourceDigest;
        _chainDigest = chainDigest;
        _checksums = new StorageChecksumService(
            log: null,
            auditChainService: new AuditChainService(log: null));
    }

    public int EntryCount { get; }
    public bool CorruptFirstEntry { get; }
    public string DataRoot { get; }
    public string SourcePath { get; }
    public string ChainLogPath { get; }
    public long SourceBytes { get; }
    public long ChainBytes { get; }
    public int ExpectedEntriesChecked => CorruptFirstEntry ? 1 : EntryCount;

    /// <summary>
    /// Creates an isolated synthetic archive. The source file is intentionally reused by
    /// every entry; the production verifier must still read and hash it for each entry.
    /// No source-file digest cache or production data is involved.
    /// </summary>
    public static async Task<AuditChainVerificationWorkload> CreateAsync(
        int entryCount,
        bool corruptFirstEntry,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(entryCount, 1);
        ct.ThrowIfCancellationRequested();

        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-bench-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var sourcePath = Path.Combine(dataRoot, "retained-trade.jsonl");
            var chainLogPath = Path.Combine(dataRoot, "chain.log");
            var sourceBytes = Encoding.UTF8.GetBytes(SourceContent);
            await File.WriteAllBytesAsync(sourcePath, sourceBytes, ct).ConfigureAwait(false);

            // An independent BCL digest is the fixture oracle, rather than Sha256Digest
            // or AppendEntryAsync, whose correctness is part of the measured workload.
            var sourceDigest = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();
            var previousHash = string.Empty;
            var timestamp = EvidenceTimestamp.ToString("O", CultureInfo.InvariantCulture);
            await using (var stream = new FileStream(
                chainLogPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 64 * 1024))
            {
                writer.NewLine = "\n";
                for (var index = 0; index < entryCount; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entryBytes = Encoding.UTF8.GetBytes(sourcePath + sourceDigest + previousHash);
                    var validHash = Convert.ToHexString(SHA256.HashData(entryBytes)).ToLowerInvariant();
                    var recordedHash = corruptFirstEntry && index == 0
                        ? (validHash[0] == '0' ? "1" : "0") + validHash[1..]
                        : validHash;
                    var entry = JsonSerializer.Serialize(new
                    {
                        path = sourcePath,
                        fileHash = sourceDigest,
                        hash = recordedHash,
                        prev = previousHash,
                        ts = timestamp
                    });
                    await writer.WriteLineAsync(entry.AsMemory(), ct).ConfigureAwait(false);
                    previousHash = validHash;
                }
            }

            // These reads are setup work and deliberately leave the fixture warm. The
            // benchmark measures local warm-file verification, not a cold physical disk.
            await using var chain = File.OpenRead(chainLogPath);
            var chainDigest = Convert.ToHexString(await SHA256.HashDataAsync(chain, ct).ConfigureAwait(false))
                .ToLowerInvariant();
            return new AuditChainVerificationWorkload(entryCount, corruptFirstEntry, dataRoot, sourceDigest, chainDigest);
        }
        catch
        {
            Directory.Delete(dataRoot, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Runs the same shared-service operation used by archive health. This is the entire
    /// measured operation; result assertions and retained-byte checks are separate.
    /// </summary>
    public Task<AuditChainVerifyResult> VerifyAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _checksums.VerifyAuditChainAsync(DataRoot, ct);
    }

    /// <summary>Checks the independently specified result outside the timed operation.</summary>
    public void VerifyResult(AuditChainVerifyResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var expectedPath = CorruptFirstEntry ? SourcePath : null;
        DateTimeOffset? expectedTimestamp = CorruptFirstEntry ? EvidenceTimestamp : null;
        if (result.IsValid != !CorruptFirstEntry ||
            result.EntriesChecked != ExpectedEntriesChecked ||
            !string.Equals(result.FirstTamperPath, expectedPath, StringComparison.Ordinal) ||
            result.TamperedAt != expectedTimestamp)
        {
            throw new InvalidOperationException(
                $"Audit verification result mismatch: valid={result.IsValid}, entries={result.EntriesChecked}, " +
                $"tamperPath={result.FirstTamperPath}, tamperedAt={result.TamperedAt:O}; " +
                $"expected valid={!CorruptFirstEntry}, entries={ExpectedEntriesChecked}, " +
                $"tamperPath={expectedPath}, tamperedAt={expectedTimestamp:O}.");
        }
    }

    /// <summary>
    /// Confirms that verification preserved all retained source and chain bytes. Call
    /// outside measurement, after a sequence of benchmark or standalone probe runs.
    /// </summary>
    public void VerifyRetainedEvidence()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var source = File.OpenRead(SourcePath);
        var actualSourceDigest = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        using var chain = File.OpenRead(ChainLogPath);
        var actualChainDigest = Convert.ToHexString(SHA256.HashData(chain)).ToLowerInvariant();
        if (source.Length != SourceBytes || chain.Length != ChainBytes ||
            !string.Equals(actualSourceDigest, _sourceDigest, StringComparison.Ordinal) ||
            !string.Equals(actualChainDigest, _chainDigest, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Audit verification changed retained synthetic source or chain bytes.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // DataRoot is created by this fixture and contains only its synthetic files.
        // Never remove a caller-supplied archive or a shared temporary-directory parent.
        if (Directory.Exists(DataRoot))
            Directory.Delete(DataRoot, recursive: true);
        _disposed = true;
    }
}
