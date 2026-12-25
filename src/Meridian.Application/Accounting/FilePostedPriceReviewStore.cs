using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Application.Accounting;

/// <summary>One immutable file per reviewed change, in a folder per tenant and company. The first review wins.</summary>
/// <remarks>
/// Concurrency posture: write-once files with no read-modify-write. Each review is published with
/// <see cref="ExclusiveFilePublisher"/>, so of two writers one publishes and the other reads that review back.
/// </remarks>
public sealed class FilePostedPriceReviewStore(string directory) : IPostedPriceReviewStore
{
    private readonly string _directory = Path.GetFullPath(directory);

    public async Task<PostedPriceReview?> GetAsync(PostedPriceReviewScope scope, string changeKey, CancellationToken ct = default)
    {
        var path = ReviewPath(scope, changeKey);
        string json;
        try
        {
            json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        PostedPriceReview? review;
        try
        {
            review = JsonSerializer.Deserialize(json, PostedPriceChangeJsonContext.Default.PostedPriceReview);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("A saved price review cannot be read.", ex);
        }

        return review is not null && string.Equals(review.ChangeKey, changeKey, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(review.Reason) && !string.IsNullOrWhiteSpace(review.ReviewedBy)
            ? review
            : throw new InvalidDataException("A saved price review does not match the change it is filed under.");
    }

    public async Task<PostedPriceReview> AddAsync(PostedPriceReviewScope scope, PostedPriceReview review, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        var path = ReviewPath(scope, review.ChangeKey);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await AtomicFileWriter.WriteAsync(
                temporary, JsonSerializer.Serialize(review, PostedPriceChangeJsonContext.Default.PostedPriceReview), ct).ConfigureAwait(false);
            try
            {
                ExclusiveFilePublisher.PublishNew(temporary, path);
                await AtomicFileWriter.SyncDirectoryAsync(folder, CancellationToken.None).ConfigureAwait(false);
                return review;
            }
            catch (IOException) when (File.Exists(path))
            {
                return await GetAsync(scope, review.ChangeKey, ct).ConfigureAwait(false)
                    ?? throw new IOException("The saved price review could not be read back.");
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private string ReviewPath(PostedPriceReviewScope scope, string changeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.CompanyId);
        if (!Sha256Digest.IsCanonical(changeKey))
            throw new ArgumentException("The change key is not valid.", nameof(changeKey));
        var owner = JsonSerializer.Serialize(new[] { scope.TenantId.Trim(), scope.CompanyId.Trim() }, StringArrayJson.Default.StringArray);
        return Path.Combine(_directory, Sha256Digest.ComputeUtf8(owner), changeKey + ".json");
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class StringArrayJson : System.Text.Json.Serialization.JsonSerializerContext;
