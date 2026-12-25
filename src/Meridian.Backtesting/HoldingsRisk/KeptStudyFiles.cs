using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Store;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>A kept study as stored.</summary>
/// <param name="ContentDigest">
/// SHA-256 of <paramref name="Content"/> exactly as kept. It is never worked out from typed
/// objects: a type that gains a field later would then disown every file kept before it.
/// </param>
/// <param name="Content">
/// The study as JSON text. It is a string, not nested JSON, because a writer may escape nested JSON
/// differently and so change what the digest covers.
/// </param>
internal sealed record KeptStudyFile(string Format, string ContentDigest, string Content);

/// <summary>
/// Write-once files of one kind of kept study. Each account has its own directory and a study is looked
/// up only in the caller's, so an id from another account is not found rather than refused.
/// </summary>
/// <param name="root">Directory of this kind of study, above the accounts'.</param>
/// <param name="noun">What one is called in messages, for example <c>kept scenario</c>.</param>
/// <param name="open">Returns the study with its digest filled in, or null when something a reader needs is missing.</param>
/// <param name="owner">The account and id a study says it has.</param>
internal sealed class KeptStudyFiles<T>(string root, string format, string noun, JsonTypeInfo<T> type, Func<T, string, T?> open, Func<T, (Guid? FundAccountId, string Id)> owner) where T : class
{
    /// <summary>Keeps a study and returns the digest of what was written.</summary>
    public async Task<string> SaveAsync(T study, CancellationToken ct)
    {
        var (account, id) = owner(study);
        var content = JsonSerializer.Serialize(study, type);
        var digest = Sha256Digest.ComputeUtf8(content);
        await Store(account).SaveAsync(id, new KeptStudyFile(format, digest, content), ct).ConfigureAwait(false);
        return digest;
    }

    /// <summary>The newest studies of one account. A list leaves out, and counts, what opening would refuse.</summary>
    public async Task<(IReadOnlyList<T> Studies, int Unreadable, int NotShown)> ListAsync(Guid? account, int maximum, CancellationToken ct)
    {
        var (files, unreadable, total) = await Store(account).ListAsync(maximum, ct).ConfigureAwait(false);
        return ([.. files.Select(file => Open(file)!)], unreadable, total - files.Count - unreadable);
    }

    /// <summary>The study exactly as kept, or null when this account has none with that id.</summary>
    /// <exception cref="InvalidDataException">It is damaged, was edited, or has a format this version cannot read.</exception>
    public async Task<T?> ReadAsync(Guid? account, string? id, CancellationToken ct)
    {
        if (await Store(account).GetAsync(id, ct).ConfigureAwait(false) is not { } file)
            return null;
        var name = $"{char.ToUpperInvariant(noun[0])}{noun[1..]} {id}";
        if (file.Format is not null && file.Format != format)
            throw new InvalidDataException($"{name} has the format {file.Format}, which this version cannot read.");
        if (!IsIntact(file))
            throw new InvalidDataException($"{name} no longer matches what was kept, so it is not shown.");
        if (Open(file) is not { } study || owner(study) != (account, id))
            throw new InvalidDataException($"{name} is incomplete or belongs elsewhere, so it is not shown.");
        return study;
    }

    /// <summary>Deletes a study for good, damaged or not. False when this account has none with that id.</summary>
    public Task<bool> DeleteAsync(Guid? account, string id, CancellationToken ct) => Store(account).DeleteAsync(id, ct);

    private WriteOnceJsonStore<KeptStudyFile> Store(Guid? account) => new(
        Path.Combine(root, account?.ToString("N", CultureInfo.InvariantCulture) ?? "whole-book"), KeptStudyJsonContext.Default.KeptStudyFile, noun,
        file => IsIntact(file) && Open(file) is { } study && owner(study).FundAccountId == account);

    private bool IsIntact(KeptStudyFile file) => file.Format == format && file.Content is not null && file.ContentDigest == Sha256Digest.ComputeUtf8(file.Content);

    private T? Open(KeptStudyFile file) => JsonSerializer.Deserialize(file.Content, type) is { } study ? open(study, file.ContentDigest) : null;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(KeptStudyFile))]
[JsonSerializable(typeof(HoldingsScenarioRecordContent))]
[JsonSerializable(typeof(HoldingsReplayRecordContent))]
internal sealed partial class KeptStudyJsonContext : JsonSerializerContext;
