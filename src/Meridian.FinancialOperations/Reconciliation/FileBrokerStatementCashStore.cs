using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.Reconciliation;

public sealed record BrokerCashScope(string TenantId, string CompanyId, StatementReconciliationRunAuthorization Run);
internal sealed record BrokerCashClaim(string ReviewId, string RowId, string Actor, DateTimeOffset ClaimedAtUtc);
internal sealed record BrokerCashReceipt(BrokerStatementCashReviewSummaryDto Summary, string CreatedBy, string Hash);
internal sealed record BrokerCashIndex(BrokerCashScope Scope, BrokerCashReceipt[] Reviews, BrokerCashClaim[] Claims);
internal sealed record BrokerCashEnvelope(BrokerCashIndex Index, string Hash);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BrokerCashScope))]
[JsonSerializable(typeof(BrokerCashIndex))]
[JsonSerializable(typeof(BrokerCashEnvelope))]
[JsonSerializable(typeof(BrokerStatementCashReviewDto))]
internal sealed partial class BrokerCashJsonContext : JsonSerializerContext;

/// <summary>
/// One partition per authorized statement run. The atomic index publishes immutable comparisons
/// and investigation claims. Readers load only the selected comparison. User input and account
/// references never become path components.
/// </summary>
public sealed class FileBrokerStatementCashStore(string dataRoot)
{
    private static readonly BrokerCashJsonContext Json = BrokerCashJsonContext.Default;
    private static readonly UnixFileMode? PrivateMode = OperatingSystem.IsWindows()
        ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string _root = Path.Combine(dataRoot, "reconciliation", "broker-statement-cash");

    // Match ReconciliationBreakQueueScope.Owns while retaining exact broker identities.
    private static BrokerCashScope Owner(BrokerCashScope scope) =>
        new(scope.TenantId.ToUpperInvariant(), scope.CompanyId.ToUpperInvariant(), scope.Run);

    internal static string Partition(BrokerCashScope scope)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(Owner(scope), Json.BrokerCashScope));

    internal async Task<BrokerStatementCashQueueDto> LoadAsync(BrokerCashScope scope, string? reviewId,
        bool canInvestigate, CancellationToken ct, BrokerStatementCashReviewDto? comparison = null,
        BrokerCashClaim? claim = null, string? actor = null)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.Combine(_root, Partition(scope));
        var path = Path.Combine(directory, "index.json");
        var writing = comparison is not null || claim is not null;
        if (writing)
            ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (writing && !canInvestigate)
            throw new UnauthorizedAccessException();

        await using var lease = writing
            ? await ExclusiveFileLock.AcquireAsync(path + ".lock", TimeSpan.FromSeconds(10), ct, FileOptions.Asynchronous | FileOptions.WriteThrough).ConfigureAwait(false)
            : null;
        var index = await ReadIndexAsync(path, Owner(scope), comparison is not null, ct).ConfigureAwait(false);
        var original = index;
        var selectedId = claim?.ReviewId ?? comparison?.Summary.ReviewId ?? reviewId;
        var receipt = selectedId is null ? index.Reviews.FirstOrDefault()
            : index.Reviews.SingleOrDefault(entry => entry.Summary.ReviewId == selectedId);

        BrokerStatementCashReviewDto? selected = null;
        if (receipt is not null)
        {
            // An identical retry always returns the first receipt and its open investigations.
            var bytes = await File.ReadAllBytesAsync(Path.Combine(directory, receipt.Hash + ".json"), ct).ConfigureAwait(false);
            if (!Sha256Digest.FixedEquals(receipt.Hash, Sha256Digest.Compute(bytes)))
                throw Corrupt();
            selected = JsonSerializer.Deserialize(bytes, Json.BrokerStatementCashReviewDto);
            if (selected?.Summary != receipt.Summary)
                throw Corrupt();
        }
        else if (comparison is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(comparison, Json.BrokerStatementCashReviewDto);
            var hash = Sha256Digest.Compute(bytes);
            await AtomicFileWriter.WriteAsync(Path.Combine(directory, hash + ".json"), bytes, PrivateMode, ct).ConfigureAwait(false);
            receipt = new(comparison.Summary, actor!, hash);
            index = index with { Reviews = [receipt, .. index.Reviews] };
            selected = comparison;
        }
        else if (selectedId is not null || claim is not null)
        {
            throw new KeyNotFoundException();
        }

        if (selected is not null)
        {
            var claims = index.Claims.Where(entry => entry.ReviewId == selected.Summary.ReviewId)
                .ToDictionary(entry => entry.RowId, StringComparer.Ordinal);
            if (claim is not null)
            {
                if (claim.Actor != actor || !selected.Rows.Any(row => row.RowId == claim.RowId && row.Classification != "Matched"))
                    throw new KeyNotFoundException();
                if (claims.TryGetValue(claim.RowId, out var existing))
                {
                    if (existing.Actor != actor)
                        throw new BrokerCashReviewException("An operator already claimed this exception. Reload the review.");
                }
                else
                {
                    index = index with { Claims = [.. index.Claims, claim] };
                    claims.Add(claim.RowId, claim);
                }
            }

            if (claims.Count > 0)
                selected = selected with
                {
                    Rows = selected.Rows.Select(row => claims.TryGetValue(row.RowId, out var owner)
                        ? row with { Investigator = owner.Actor, ClaimedAtUtc = owner.ClaimedAtUtc } : row).ToArray()
                };
        }

        if (!ReferenceEquals(index, original))
            await WriteIndexAsync(path, index, ct).ConfigureAwait(false);

        var run = scope.Run;
        return new(run.RunId, run.FundAccountId, run.PeriodStart, run.PeriodEnd,
            index.Reviews.Select(entry => entry.Summary).ToArray(), selected, canInvestigate);
    }

    private static async Task<BrokerCashIndex> ReadIndexAsync(string path, BrokerCashScope scope, bool initialize, CancellationToken ct)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var envelope = JsonSerializer.Deserialize(bytes, Json.BrokerCashEnvelope);
            if (envelope?.Index?.Scope != scope || !Sha256Digest.FixedEquals(envelope.Hash, IndexHash(envelope.Index))
                || envelope.Index.Reviews.Any(entry => !Sha256Digest.IsCanonical(entry.Hash)))
                throw Corrupt();
            return envelope.Index;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Establish an empty index before the first immutable write. A crash can leave
            // unreferenced evidence, but loss of a published index must never reset claims.
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.json").Any())
                throw Corrupt();
            var empty = new BrokerCashIndex(scope, [], []);
            if (initialize)
                await WriteIndexAsync(path, empty, ct).ConfigureAwait(false);
            return empty;
        }
    }

    private static Task WriteIndexAsync(string path, BrokerCashIndex index, CancellationToken ct)
    {
        var envelope = new BrokerCashEnvelope(index, IndexHash(index));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json.BrokerCashEnvelope);
        return AtomicFileWriter.WriteAsync(path, bytes, PrivateMode, ct);
    }

    private static string IndexHash(BrokerCashIndex index)
        => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(index, Json.BrokerCashIndex));

    private static InvalidDataException Corrupt() => new("The retained broker cash review failed integrity verification.");
}
