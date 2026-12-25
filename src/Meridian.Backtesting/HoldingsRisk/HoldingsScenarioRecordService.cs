using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>A kept scenario as stored.</summary>
/// <param name="ContentDigest">
/// SHA-256 of <paramref name="Content"/> exactly as kept. It is never worked out from typed
/// objects: a type that gains a field later would then disown every file kept before it.
/// </param>
/// <param name="Content">
/// A <see cref="HoldingsScenarioRecordContent"/> as JSON text. It is a string, not nested JSON, because
/// a writer may escape nested JSON differently and so change what the digest covers.
/// </param>
public sealed record HoldingsScenarioRecordFile(string Format, string ContentDigest, string Content);

/// <summary>What the operator reads, and what is needed to work it out again. New fields must be optional.</summary>
/// <param name="FundAccountId">Account whose holdings it describes; null for the whole book.</param>
/// <param name="Record">Its content digest is empty here and filled in from the file when read.</param>
public sealed record HoldingsScenarioRecordContent(
    Guid? FundAccountId,
    HoldingsScenarioRecordDto Record,
    HoldingsScenarioBaseline Baseline);

/// <summary>Where a scenario's holdings came from. The caller must already be allowed to read them.</summary>
/// <param name="FundAccountId">Account; null for the whole book.</param>
/// <param name="Source">A <see cref="HoldingsScenarioRecordTokens"/> source token.</param>
public sealed record HoldingsScenarioScope(Guid? FundAccountId, string Source);

/// <summary>The request is valid but cannot be answered for these holdings. The message is written for the operator.</summary>
public sealed class HoldingsScenarioConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// Keeps scenarios with everything they read, and answers what changed since. Records are analysis
/// only: they hold copies, nothing reads them as positions or balances, and none is ever rewritten. One
/// can be deleted, because no other record or control depends on it.
/// </summary>
/// <remarks>
/// Each account has its own directory and a record is looked up only in the caller's, so an id from
/// another account is not found rather than refused.
/// </remarks>
public sealed class HoldingsScenarioRecordService(HoldingsScenarioService scenarios, string dataRoot, TimeProvider? clock = null)
{
    public const string RecordFormat = "holdings-scenario-record/1";
    public const int MaximumNoteLength = 500;
    public const int MaximumListed = 100;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Why a scenario cannot be kept as asked, or null when it can.</summary>
    public static string? Validate(HoldingsScenarioKeepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Scenario is null)
            return "Give the scenario to keep.";
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > HoldingsScenarioService.MaximumNameLength)
            return $"Give the scenario a name of at most {HoldingsScenarioService.MaximumNameLength} characters.";
        if (request.Note?.Trim().Length > MaximumNoteLength)
            return $"The note must be at most {MaximumNoteLength} characters.";
        return HoldingsScenarioService.Validate(request.Scenario);
    }

    /// <summary>Evaluates the scenario on <paramref name="book"/> now and keeps the result with its inputs.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="HoldingsScenarioConflictException">Nothing could be repriced, so there is no result to keep.</exception>
    public async Task<HoldingsScenarioRecordDto> KeepAsync(
        HoldingsScenarioScope scope, HoldingsScenarioBook book, HoldingsScenarioKeepRequest request, string keptBy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(keptBy);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        var (result, baseline) = await scenarios.EvaluateAndCaptureAsync(book, request.Scenario, ct).ConfigureAwait(false);
        if (result.Status == HoldingsScenarioTokens.StatusUnavailable)
            throw new HoldingsScenarioConflictException($"There is no result to keep. {result.Summary}");

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        var record = new HoldingsScenarioRecordDto(Guid.NewGuid().ToString("N"), request.Name.Trim(), note, _clock.GetUtcNow(), keptBy, scope.Source, result, string.Empty);
        var content = JsonSerializer.Serialize(new HoldingsScenarioRecordContent(scope.FundAccountId, record, baseline), HoldingsScenarioRecordJsonContext.Default.HoldingsScenarioRecordContent);
        var file = new HoldingsScenarioRecordFile(RecordFormat, Sha256Digest.ComputeUtf8(content), content);
        await Store(scope.FundAccountId).SaveAsync(record.RecordId, file, ct).ConfigureAwait(false);
        return record with { ContentDigest = file.ContentDigest };
    }

    /// <summary>Kept scenarios of one account, newest first.</summary>
    public async Task<HoldingsScenarioRecordListDto> ListAsync(Guid? fundAccountId, CancellationToken ct = default)
    {
        var (files, unreadable, total) = await Store(fundAccountId).ListAsync(MaximumListed, ct).ConfigureAwait(false);
        return new HoldingsScenarioRecordListDto(
            [.. files.Select(static file => Open(file)!.Record).OrderByDescending(static record => record.KeptAt).Select(static record => new HoldingsScenarioRecordSummaryDto(
                record.RecordId, record.Name, record.Note, record.KeptAt, record.KeptBy, record.Source, record.Result.Assumptions, record.Result.Currency,
                record.Result.Current?.Change, record.Result.Current?.OfPortfolio,
                record.Result.Holdings.Count(static holding => holding.Quantity != 0m && holding.Excluded is not null)))],
            unreadable, total - files.Count - unreadable);
    }

    /// <summary>The record exactly as kept, or null when this account has none with that id.</summary>
    /// <exception cref="InvalidDataException">It is damaged, was edited, or has a format this version cannot read.</exception>
    public async Task<HoldingsScenarioRecordDto?> GetAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) =>
        (await ReadAsync(fundAccountId, recordId, ct).ConfigureAwait(false))?.Record;

    /// <summary>Deletes a record for good, damaged or not. False when this account has none with that id.</summary>
    public Task<bool> DeleteAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) => Store(fundAccountId).DeleteAsync(recordId, ct);

    /// <summary>What the kept assumptions would do to <paramref name="book"/>, and why that differs. Null when there is no such record.</summary>
    /// <exception cref="InvalidDataException">The record cannot be relied on; see <see cref="GetAsync"/>.</exception>
    /// <exception cref="HoldingsScenarioConflictException">The two sets of holdings come from different kinds of book.</exception>
    public async Task<HoldingsScenarioSinceDto?> CompareSinceAsync(HoldingsScenarioScope scope, HoldingsScenarioBook book, string recordId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (await ReadAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false) is not { } file)
            return null;
        if (file.Record.Source != scope.Source)
            throw new HoldingsScenarioConflictException("The kept holdings and today's come from different books: one is simulated and one was reported by a broker. Comparing them would describe neither.");
        return await scenarios.CompareSinceAsync(file.Record, file.Baseline, book, ct).ConfigureAwait(false);
    }

    /// <summary>Compares choices on the kept holdings and prices. Null when there is no such record.</summary>
    /// <exception cref="InvalidDataException">The record cannot be relied on; see <see cref="GetAsync"/>.</exception>
    public async Task<HoldingsChoicesDto?> CompareChoicesAsync(Guid? fundAccountId, HoldingsChoicesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await ReadAsync(fundAccountId, request.RecordId, ct).ConfigureAwait(false) is { } file
            ? await scenarios.CompareChoicesAsync(file.Baseline, request, ct).ConfigureAwait(false)
            : null;
    }

    private async Task<HoldingsScenarioRecordContent?> ReadAsync(Guid? fundAccountId, string? recordId, CancellationToken ct)
    {
        if (await Store(fundAccountId).GetAsync(recordId, ct).ConfigureAwait(false) is not { } file)
            return null;
        if (file.Format is not null and not RecordFormat)
            throw new InvalidDataException($"Kept scenario {recordId} has the format {file.Format}, which this version cannot read.");
        if (!IsIntact(file))
            throw new InvalidDataException($"Kept scenario {recordId} no longer matches what was kept, so it is not shown.");
        if (Open(file) is not { } content || content.Record.RecordId != recordId || content.FundAccountId != fundAccountId)
            throw new InvalidDataException($"Kept scenario {recordId} is incomplete or belongs elsewhere, so it is not shown.");
        return content;
    }

    // A list leaves out what opening would refuse.
    private WriteOnceJsonStore<HoldingsScenarioRecordFile> Store(Guid? fundAccountId) => new(
        Path.Combine(dataRoot, "risk", "holdings-scenarios", fundAccountId?.ToString("N", CultureInfo.InvariantCulture) ?? "whole-book"),
        HoldingsScenarioRecordJsonContext.Default.HoldingsScenarioRecordFile, "kept scenario",
        file => IsIntact(file) && Open(file) is { } content && content.FundAccountId == fundAccountId);

    private static bool IsIntact(HoldingsScenarioRecordFile file) =>
        file is { Format: RecordFormat, Content: not null } && file.ContentDigest == Sha256Digest.ComputeUtf8(file.Content);

    /// <summary>The content of an intact file, or null when something a reader needs is missing.</summary>
    /// <exception cref="JsonException">The content is not a kept scenario.</exception>
    private static HoldingsScenarioRecordContent? Open(HoldingsScenarioRecordFile file) =>
        JsonSerializer.Deserialize(file.Content, HoldingsScenarioRecordJsonContext.Default.HoldingsScenarioRecordContent) is
        { Record: { Result: { Assumptions: not null, Holdings: not null }, RecordId: not null, Name: not null }, Baseline: { Positions: not null, Marks: not null, References: not null } } content
            ? content with { Record = content.Record with { ContentDigest = file.ContentDigest } }
            : null;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HoldingsScenarioRecordFile))]
[JsonSerializable(typeof(HoldingsScenarioRecordContent))]
internal sealed partial class HoldingsScenarioRecordJsonContext : JsonSerializerContext;
