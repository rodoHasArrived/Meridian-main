using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Reconciliation;

namespace Meridian.DataIntegration.Reconciliation;

public sealed partial class JsonCanonicalStatementStore
{
    // The index is a bounded candidate locator, never evidence or proof of completeness.
    // Historical imports are not inferred or scanned. Index-before-import publication may leave
    // an orphan after a crash; exact verified import reads must refuse orphans.
    private string DiscoveryFolder(string accountId, StatementAccountingScope scope)
        => Path.Combine(_folder, "scoped-discovery-v1",
            Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { accountId, scope })));

    private async Task IndexForDiscoveryAsync(CanonicalStatementImport import, CancellationToken ct)
    {
        if (import.AccountingScope is not { } scope || string.IsNullOrWhiteSpace(import.FundAccountId)
            || !ValidDiscoveryId(import.ImportId))
            return;

        var folder = DiscoveryFolder(import.FundAccountId, scope);
        Directory.CreateDirectory(folder);
        // Safe identifier alphabet and a digest filename prevent path or case aliasing.
        var path = Path.Combine(folder, Sha256Digest.ComputeUtf8(import.ImportId) + ".id");
        await _atomicFileWriter.WriteAsync(path, import.ImportId, ct).ConfigureAwait(false);
        await _atomicFileWriter.SyncDirectoryOrThrowAsync(folder, ct).ConfigureAwait(false);
        await _atomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetDirectoryName(folder)!, ct).ConfigureAwait(false);
        await _atomicFileWriter.SyncDirectoryOrThrowAsync(_folder, ct).ConfigureAwait(false);
    }

    /// <summary>Read at most four indexed candidates for one exact account and accounting period.
    /// Null means the index cannot safely be used. Empty does not establish absence of statements.
    /// Callers must independently authorize the account and verify every selected import.</summary>
    public async Task<IReadOnlyList<string>?> DiscoverScopedImportIdsAsync(string accountId,
        StatementAccountingScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(scope);
        ct.ThrowIfCancellationRequested();
        var folder = DiscoveryFolder(accountId, scope);
        if (!Directory.Exists(folder))
            return [];

        var ids = new List<string>(4);
        foreach (var path in Directory.EnumerateFiles(folder, "*.id"))
        {
            ct.ThrowIfCancellationRequested();
            if (ids.Count == 4)
                return null; // never silently truncate potential competing evidence
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                256, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is < 1 or > 128)
                return null;
            using var reader = new StreamReader(stream);
            var buffer = new char[129];
            var length = await reader.ReadBlockAsync(buffer, ct).ConfigureAwait(false);
            var id = new string(buffer, 0, length);
            if (!ValidDiscoveryId(id) || Path.GetFileNameWithoutExtension(path) != Sha256Digest.ComputeUtf8(id)
                || ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                return null;
            ids.Add(id);
        }
        return ids.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Repair a missing locator for one explicitly selected historical import. The caller
    /// provides account/period authority and an independent authorization predicate. This operation
    /// never scans imports, never upgrades a legacy unverified envelope, and writes only a locator.
    /// A successful repair is not proof of a complete historical population.</summary>
    internal async Task<bool> BackfillScopedImportIdAsync(string importId, string accountId,
        StatementAccountingScope scope, Func<CanonicalStatementImport, bool> authorized,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(authorized);
        if (string.IsNullOrWhiteSpace(importId) || !ValidDiscoveryId(importId))
            return false;
        ct.ThrowIfCancellationRequested();
        var target = Path.Combine(_folder, $"{ReconciliationRecordFileName.For(importId)}.json");
        if (!File.Exists(target))
            return false;
        await using var claim = await AcquirePublicationClaimAsync(target, ct).ConfigureAwait(false);
        var verified = await GetVerifiedImportAsync(importId, import =>
            import.ImportId == importId && import.FundAccountId == accountId
                && import.AccountingScope == scope && authorized(import), ct).ConfigureAwait(false);
        if (verified is null)
            return false;
        await IndexForDiscoveryAsync(verified.Import, ct).ConfigureAwait(false);
        return true;
    }

    private static bool ValidDiscoveryId(string id)
        => id.Length is >= 1 and <= 128
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');
}
