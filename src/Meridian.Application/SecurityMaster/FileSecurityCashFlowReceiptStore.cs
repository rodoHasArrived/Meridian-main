using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Archival;

namespace Meridian.Application.SecurityMaster;

/// <summary>Content-addressed calculation evidence committed through the durable atomic writer.</summary>
public sealed class FileSecurityCashFlowReceiptStore : ISecurityCashFlowReceiptStore
{
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileSecurityCashFlowReceiptStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public async Task RetainAsync(SecurityCashFlowCalculationReceipt receipt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!string.Equals(receipt.ContentSha256, SecurityMasterCashFlowService.ReceiptHash(receipt), StringComparison.Ordinal))
            throw new ArgumentException("Calculation receipt content digest is invalid.", nameof(receipt));
        var path = ReceiptPath(receipt.ContentSha256);
        var json = JsonSerializer.Serialize(receipt, SecurityCashFlowReceiptJsonContext.Default.SecurityCashFlowCalculationReceipt);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                if (!string.Equals(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), json, StringComparison.Ordinal))
                    throw new InvalidOperationException("Retained calculation evidence is immutable and cannot be replaced.");
                return;
            }
            await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<SecurityCashFlowCalculationReceipt?> GetAsync(string contentSha256, CancellationToken ct = default)
    {
        var path = ReceiptPath(contentSha256);
        if (!File.Exists(path))
            return null;
        var receipt = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), SecurityCashFlowReceiptJsonContext.Default.SecurityCashFlowCalculationReceipt);
        if (receipt is null || receipt.ContentSha256 != contentSha256 || SecurityMasterCashFlowService.ReceiptHash(receipt) != contentSha256)
            throw new InvalidDataException("Retained calculation evidence has an invalid content digest.");
        return receipt;
    }

    public async Task<SecurityCashFlowReceiptSearch?> FindBySecurityVersionAsync(
        Guid securityId, long version, int maxScanned, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScanned);
        if (!Directory.Exists(_directory))
            return new([], Complete: true);
        var files = new DirectoryInfo(_directory).EnumerateFiles("*.json")
            .OrderByDescending(static file => file.LastWriteTimeUtc).ThenBy(static file => file.Name, StringComparer.Ordinal)
            .Take(maxScanned + 1).ToArray();
        var matches = new List<SecurityCashFlowReceiptMatch>();
        var complete = files.Length <= maxScanned;
        var id = securityId.ToString("D");
        foreach (var file in files.Take(maxScanned))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Most receipts belong to other securities; only a possible match is parsed and verified.
                if (!(await File.ReadAllTextAsync(file.FullName, ct).ConfigureAwait(false)).Contains(id, StringComparison.OrdinalIgnoreCase))
                    continue;
                var receipt = await GetAsync(Path.GetFileNameWithoutExtension(file.Name), ct).ConfigureAwait(false);
                if (receipt?.Security.SecurityId == securityId && receipt.Security.Version == version)
                    matches.Add(new(receipt.ContentSha256, receipt.ModelVersion, receipt.Context.AsOf));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or ArgumentException)
            {
                complete = false;
            }
        }

        return new(matches, complete);
    }

    private string ReceiptPath(string digest)
    {
        if (digest is null || digest.Length != 64 || digest.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new ArgumentException("Receipt identity must be a lowercase SHA-256 digest.", nameof(digest));
        return Path.Combine(_directory, digest + ".json");
    }
}
