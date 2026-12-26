using Meridian.Contracts.Text;
using Meridian.Contracts.Workstation;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>What the operator reads of a kept replay, and what is needed to work it out again. New fields must be optional.</summary>
/// <param name="FundAccountId">Account whose holdings it describes; null for the whole book.</param>
/// <param name="Record">Its content digest is empty here and filled in from the file when read.</param>
public sealed record HoldingsReplayRecordContent(Guid? FundAccountId, HoldingsReplayRecordDto Record, HoldingsReplayBaseline Baseline);

/// <summary>
/// Keeps period replays with everything they used, and answers what changed since. The rules are those of
/// <see cref="HoldingsScenarioRecordService"/>: copies for analysis, never rewritten, deletable.
/// </summary>
public sealed class HoldingsReplayRecordService(HoldingsPeriodReplayService replays, string dataRoot, TimeProvider? clock = null)
{
    public const string RecordFormat = "holdings-replay-record/1";

    /// <summary>Closes one record may hold. 500 symbols over the longest period would be several times this.</summary>
    public const int MaximumCloses = 250_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly KeptStudyFiles<HoldingsReplayRecordContent> _files = new(
        Path.Combine(dataRoot, "risk", "holdings-replays"), RecordFormat, "kept replay", KeptStudyJsonContext.Default.HoldingsReplayRecordContent,
        static (content, digest) => content is
        {
            Record: { Result: { Assumptions: not null, Holdings: not null, Path: not null }, RecordId: not null, Name: not null },
            Baseline: { Holdings: { Positions: not null, Marks: not null, References: not null }, Dates.Count: > 1, Closes: not null }
        }
            ? content with { Record = content.Record with { ContentDigest = digest } }
            : null,
        static content => (content.FundAccountId, content.Record.RecordId));

    /// <summary>Why a replay cannot be kept as asked, or null when it can.</summary>
    public static string? Validate(HoldingsReplayKeepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Replay is null ? "Give the replay to keep."
            : HoldingsScenarioRecordService.LabelProblem("replay", request.Name, request.Note) ?? HoldingsPeriodReplayService.Validate(request.Replay);
    }

    /// <summary>Replays the period on <paramref name="book"/> now and keeps the result with its inputs.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="HoldingsScenarioConflictException">No period was replayed, or it is too large to keep.</exception>
    public async Task<HoldingsReplayRecordDto> KeepAsync(
        HoldingsScenarioScope scope, HoldingsScenarioBook book, HoldingsReplayKeepRequest request, string keptBy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(keptBy);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        var (result, baseline) = await replays.ReplayAndCaptureAsync(book, request.Replay, ct).ConfigureAwait(false);
        if (baseline is null)
            throw new HoldingsScenarioConflictException($"There is no replay to keep. {result.Summary}");
        var closes = baseline.Closes.Sum(static item => item.Values?.Count ?? 0);
        if (closes > MaximumCloses)
            throw new HoldingsScenarioConflictException($"This replay uses {closes:N0} closes and at most {MaximumCloses:N0} can be kept. Choose a shorter period.");

        var record = new HoldingsReplayRecordDto(Guid.NewGuid().ToString("N"), request.Name.Trim(), TextPrimitives.NormalizeOptional(request.Note), _clock.GetUtcNow(), keptBy, scope.Source, result, string.Empty);
        return record with { ContentDigest = await _files.SaveAsync(new HoldingsReplayRecordContent(scope.FundAccountId, record, baseline), ct).ConfigureAwait(false) };
    }

    /// <summary>Kept replays of one account, newest first.</summary>
    public async Task<HoldingsReplayRecordListDto> ListAsync(Guid? fundAccountId, CancellationToken ct = default)
    {
        var (summaries, unreadable, notShown) = await _files.ListAsync(fundAccountId, HoldingsScenarioRecordService.MaximumListed, static study => Summarize(study.Record), ct).ConfigureAwait(false);
        return new HoldingsReplayRecordListDto(
            [.. summaries.OrderByDescending(static summary => summary.KeptAt)], unreadable, notShown);
    }

    // Takes only small values and the assumptions, so the closes and the path can be let go.
    private static HoldingsReplayRecordSummaryDto Summarize(HoldingsReplayRecordDto record) => new(
        record.RecordId, record.Name, record.Note, record.KeptAt, record.KeptBy, record.Source, record.Result.Assumptions, record.Result.From, record.Result.To, record.Result.Currency,
        record.Result.Current?.EndChange, record.Result.Current?.WorstChange,
        record.Result.Holdings.Count(static holding => holding.Quantity != 0m && holding.Excluded is not null));

    /// <summary>The record exactly as kept, or null when this account has none with that id.</summary>
    /// <exception cref="InvalidDataException">It is damaged, was edited, or has a format this version cannot read.</exception>
    public async Task<HoldingsReplayRecordDto?> GetAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) =>
        (await _files.ReadAsync(fundAccountId, recordId, ct).ConfigureAwait(false))?.Record;

    /// <summary>Deletes a record for good, damaged or not. False when this account has none with that id.</summary>
    public Task<bool> DeleteAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) => _files.DeleteAsync(fundAccountId, recordId, ct);

    /// <summary>What the kept period would do to <paramref name="book"/>, and why that differs. Null when there is no such record.</summary>
    /// <exception cref="InvalidDataException">The record cannot be relied on; see <see cref="GetAsync"/>.</exception>
    /// <exception cref="HoldingsScenarioConflictException">The two sets of holdings come from different kinds of book.</exception>
    public async Task<HoldingsReplaySinceDto?> CompareSinceAsync(HoldingsScenarioScope scope, HoldingsScenarioBook book, string recordId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (await _files.ReadAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false) is not { } file)
            return null;
        HoldingsScenarioRecordService.RequireSameSource(file.Record.Source, scope.Source);
        return await replays.CompareSinceAsync(file.Record, file.Baseline, book, ct).ConfigureAwait(false);
    }
}
