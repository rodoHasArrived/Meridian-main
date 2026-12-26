using System.Buffers;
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

    /// <summary>
    /// Summaries of the newest studies of one account. A list leaves out, and counts, what opening would refuse.
    /// Each study is checked, read once and let go before the next.
    /// </summary>
    /// <param name="summarize">Must not hold on to the study or its result.</param>
    public async Task<(IReadOnlyList<TSummary> Summaries, int Unreadable, int NotShown)> ListAsync<TSummary>(
        Guid? account, int maximum, Func<T, TSummary> summarize, CancellationToken ct) where TSummary : class
    {
        var (summaries, unreadable, total) = await Store(account).ProjectAsync(
            maximum, KeptStudyListing.MaximumFileBytes, KeptStudyListing.Slots, bytes => Summarize(bytes.Span, account, summarize), ct).ConfigureAwait(false);
        return (summaries, unreadable, total - summaries.Count - unreadable);
    }

    private TSummary? Summarize<TSummary>(ReadOnlySpan<byte> bytes, Guid? account, Func<T, TSummary> summarize) where TSummary : class
    {
        // Reading from a stream skips a byte order mark and reading from a span does not.
        if (bytes.StartsWith("\uFEFF"u8))
            bytes = bytes[3..];
        KeptStudyEnvelope? file = null;
        try
        {
            file = JsonSerializer.Deserialize(bytes, KeptStudyJsonContext.Default.KeptStudyEnvelope);
            return file is { Content.Buffer: not null } && file.Format == format && file.ContentDigest == Sha256Digest.Compute(file.Content.Span)
                && JsonSerializer.Deserialize(file.Content.Span, type) is { } content && open(content, file.ContentDigest) is { } study && owner(study).FundAccountId == account
                    ? summarize(study) : null;
        }
        finally
        {
            if (file?.Content.Buffer is { } buffer)
                ArrayPool<byte>.Shared.Return(buffer);
        }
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
        Path.Combine(root, account?.ToString("N", CultureInfo.InvariantCulture) ?? "whole-book"), KeptStudyJsonContext.Default.KeptStudyFile, noun);

    private bool IsIntact(KeptStudyFile file) => file.Format == format && file.Content is not null && file.ContentDigest == Sha256Digest.ComputeUtf8(file.Content);

    private T? Open(KeptStudyFile file) => JsonSerializer.Deserialize(file.Content, type) is { } study ? open(study, file.ContentDigest) : null;
}

/// <summary>Limits shared by every list of kept studies on this host, whatever their kind or account.</summary>
internal static class KeptStudyListing
{
    /// <summary>A replay with the most closes that can be kept takes about 5 MiB.</summary>
    public const int MaximumFileBytes = 64 * 1024 * 1024;

    /// <summary>Files that may be in memory at once. Lists take turns file by file, so none waits for a whole other list.</summary>
    public static readonly SemaphoreSlim Slots = new(2);
}

/// <summary><see cref="KeptStudyFile"/> with its content as UTF-8, which is what the digest covers, in a pooled buffer.</summary>
internal sealed record KeptStudyEnvelope(string? Format, string? ContentDigest, [property: JsonConverter(typeof(PooledUtf8Converter))] PooledUtf8 Content);

/// <param name="Buffer">Null when the text was null or absent.</param>
internal readonly record struct PooledUtf8(byte[]? Buffer, int Length)
{
    public ReadOnlySpan<byte> Span => Buffer.AsSpan(0, Length);
}

/// <summary>Unescapes a JSON string straight to UTF-8. Input must be one contiguous span.</summary>
internal sealed class PooledUtf8Converter : JsonConverter<PooledUtf8>
{
    public override PooledUtf8 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return default;
        if (reader.TokenType != JsonTokenType.String || reader.HasValueSequence)
            throw new JsonException();
        var buffer = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
        return new PooledUtf8(buffer, reader.CopyString(buffer));
    }

    public override void Write(Utf8JsonWriter writer, PooledUtf8 value, JsonSerializerOptions options) => throw new NotSupportedException();
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(KeptStudyFile))]
[JsonSerializable(typeof(KeptStudyEnvelope))]
[JsonSerializable(typeof(HoldingsScenarioRecordContent))]
[JsonSerializable(typeof(HoldingsReplayRecordContent))]
internal sealed partial class KeptStudyJsonContext : JsonSerializerContext;
