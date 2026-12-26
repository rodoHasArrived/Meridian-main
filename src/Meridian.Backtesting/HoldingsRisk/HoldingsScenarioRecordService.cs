using Meridian.Contracts.Text;
using Meridian.Contracts.Workstation;

namespace Meridian.Backtesting.HoldingsRisk;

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
public sealed class HoldingsScenarioRecordService(HoldingsScenarioService scenarios, string dataRoot, TimeProvider? clock = null)
{
    public const string RecordFormat = "holdings-scenario-record/1";
    public const int MaximumNoteLength = 500;
    public const int MaximumListed = 100;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly KeptStudyFiles<HoldingsScenarioRecordContent> _files = new(
        Path.Combine(dataRoot, "risk", "holdings-scenarios"), RecordFormat, "kept scenario", KeptStudyJsonContext.Default.HoldingsScenarioRecordContent,
        static (content, digest) => content is
        { Record: { Result: { Assumptions: not null, Holdings: not null }, RecordId: not null, Name: not null }, Baseline: { Positions: not null, Marks: not null, References: not null } }
            ? content with { Record = content.Record with { ContentDigest = digest } }
            : null,
        static content => (content.FundAccountId, content.Record.RecordId));

    /// <summary>Why a scenario cannot be kept as asked, or null when it can.</summary>
    public static string? Validate(HoldingsScenarioKeepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Scenario is null)
            return "Give the scenario to keep.";
        return LabelProblem("scenario", request.Name, request.Note) ?? HoldingsScenarioService.Validate(request.Scenario);
    }

    /// <summary>Why a kept study cannot be called this, or null when it can.</summary>
    internal static string? LabelProblem(string what, string? name, string? note) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > HoldingsScenarioService.MaximumNameLength
            ? $"Give the {what} a name of at most {HoldingsScenarioService.MaximumNameLength} characters."
            : note?.Trim().Length > MaximumNoteLength ? $"The note must be at most {MaximumNoteLength} characters." : null;

    /// <summary>Refuses to compare simulated holdings with reported ones.</summary>
    internal static void RequireSameSource(string kept, string today)
    {
        if (kept != today)
            throw new HoldingsScenarioConflictException("The kept holdings and today's come from different books: one is simulated and one was reported by a broker. Comparing them would describe neither.");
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

        var record = new HoldingsScenarioRecordDto(Guid.NewGuid().ToString("N"), request.Name.Trim(), TextPrimitives.NormalizeOptional(request.Note), _clock.GetUtcNow(), keptBy, scope.Source, result, string.Empty);
        return record with { ContentDigest = await _files.SaveAsync(new HoldingsScenarioRecordContent(scope.FundAccountId, record, baseline), ct).ConfigureAwait(false) };
    }

    /// <summary>Kept scenarios of one account, newest first.</summary>
    public async Task<HoldingsScenarioRecordListDto> ListAsync(Guid? fundAccountId, CancellationToken ct = default)
    {
        var (summaries, unreadable, notShown) = await _files.ListAsync(fundAccountId, MaximumListed, static study => Summarize(study.Record), ct).ConfigureAwait(false);
        return new HoldingsScenarioRecordListDto(
            [.. summaries.OrderByDescending(static summary => summary.KeptAt)], unreadable, notShown);
    }

    // Takes only small values and the assumptions, so the closes and the path can be let go.
    private static HoldingsScenarioRecordSummaryDto Summarize(HoldingsScenarioRecordDto record) => new(
        record.RecordId, record.Name, record.Note, record.KeptAt, record.KeptBy, record.Source, record.Result.Assumptions, record.Result.Currency,
        record.Result.Current?.Change, record.Result.Current?.OfPortfolio,
        record.Result.Holdings.Count(static holding => holding.Quantity != 0m && holding.Excluded is not null));

    /// <summary>The record exactly as kept, or null when this account has none with that id.</summary>
    /// <exception cref="InvalidDataException">It is damaged, was edited, or has a format this version cannot read.</exception>
    public async Task<HoldingsScenarioRecordDto?> GetAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) =>
        (await _files.ReadAsync(fundAccountId, recordId, ct).ConfigureAwait(false))?.Record;

    /// <summary>Deletes a record for good, damaged or not. False when this account has none with that id.</summary>
    public Task<bool> DeleteAsync(Guid? fundAccountId, string recordId, CancellationToken ct = default) => _files.DeleteAsync(fundAccountId, recordId, ct);

    /// <summary>What the kept assumptions would do to <paramref name="book"/>, and why that differs. Null when there is no such record.</summary>
    /// <exception cref="InvalidDataException">The record cannot be relied on; see <see cref="GetAsync"/>.</exception>
    /// <exception cref="HoldingsScenarioConflictException">The two sets of holdings come from different kinds of book.</exception>
    public async Task<HoldingsScenarioSinceDto?> CompareSinceAsync(HoldingsScenarioScope scope, HoldingsScenarioBook book, string recordId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (await _files.ReadAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false) is not { } file)
            return null;
        RequireSameSource(file.Record.Source, scope.Source);
        return await scenarios.CompareSinceAsync(file.Record, file.Baseline, book, ct).ConfigureAwait(false);
    }

    /// <summary>Compares choices on the kept holdings and prices. Null when there is no such record.</summary>
    /// <exception cref="InvalidDataException">The record cannot be relied on; see <see cref="GetAsync"/>.</exception>
    public async Task<HoldingsChoicesDto?> CompareChoicesAsync(Guid? fundAccountId, HoldingsChoicesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _files.ReadAsync(fundAccountId, request.RecordId, ct).ConfigureAwait(false) is { } file
            ? await scenarios.CompareChoicesAsync(file.Baseline, request, ct).ConfigureAwait(false)
            : null;
    }
}
