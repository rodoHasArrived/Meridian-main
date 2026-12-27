using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Application.Accounting;

/// <summary>Posted valuation marks to re-check, by valuation date.</summary>
public sealed record ValuationMarkCorrectionRequest(
    string FundProfileId,
    DateOnly From,
    DateOnly To,
    Guid? LedgerBookId = null,
    string? TenantId = null,
    string? CompanyId = null);

/// <summary>How the source of a posted mark differs today from what was retained at valuation.</summary>
public enum ValuationMarkCorrectionKind
{
    /// <summary>The source now reports a different price or observation date: the mark needs review and likely a re-mark.</summary>
    PriceChanged,

    /// <summary>Price and date are unchanged but the source record differs (for example a revised source hash).</summary>
    SourceChanged,

    /// <summary>The source no longer returns an admissible price for the valuation date.</summary>
    MarkUnavailable
}

/// <summary>One posted mark whose source has changed since it was posted.</summary>
public sealed record ValuationMarkCorrectionFinding(
    Guid JournalEntryId,
    string Symbol,
    Guid? SecurityId,
    string? FinancialAccountId,
    DateOnly ValuationDate,
    ValuationMarkCorrectionKind Kind,
    decimal PostedPrice,
    DateOnly? PostedObservedOn,
    string PostedEvidenceReference,
    decimal? CurrentPrice,
    DateOnly? CurrentObservedOn,
    string? CurrentEvidenceReference,
    string? CurrentSource,
    decimal? PriceDifference,
    string Detail)
{
    /// <summary>The posted journal the mark was read from, for callers in this process. Not part of the wire contract.</summary>
    [JsonIgnore]
    public ManualJournalEntryDraftDto? PostedJournal { get; init; }
}

/// <summary>Result of re-checking posted valuation marks against their source.</summary>
public sealed record ValuationMarkCorrectionReport(
    DateTimeOffset CheckedAt,
    int PostedMarkCount,
    int UnchangedCount,
    IReadOnlyList<ValuationMarkCorrectionFinding> Findings,
    IReadOnlyList<string> Unreadable)
{
    /// <summary>
    /// The prior-period adjustments in the journals this check read. They carry no mark evidence, so
    /// they never supersede a finding here. For callers in this process; not part of the wire contract.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<ManualJournalEntryDraftDto> PriorPeriodAdjustments { get; init; } = [];
}

/// <summary>
/// Detects price corrections after the fact: re-resolves the source price for each posted
/// valuation mark and reports the marks whose source no longer matches the evidence retained with
/// the journal. Read-only by design — it posts and drafts nothing. Re-marking stays with the
/// governed daily valuation run, which drafts a new journal because its input fingerprint changes.
/// </summary>
public sealed class ValuationMarkCorrectionService
{
    /// <summary>Longest valuation-date window one check may cover.</summary>
    public const int MaximumWindowDays = 366;

    private readonly IManualJournalEntryDraftStore _drafts;
    private readonly IMarkPriceSource _prices;
    private readonly TimeProvider _time;

    public ValuationMarkCorrectionService(
        IManualJournalEntryDraftStore drafts,
        IMarkPriceSource prices,
        TimeProvider? timeProvider = null)
    {
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _prices = prices ?? throw new ArgumentNullException(nameof(prices));
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<ValuationMarkCorrectionReport> CheckAsync(
        ValuationMarkCorrectionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundProfileId, nameof(request));
        if (request.To < request.From)
            throw new ArgumentException("The window end must not precede its start.", nameof(request));
        if (request.To.DayNumber - request.From.DayNumber >= MaximumWindowDays)
            throw new ArgumentException($"The window may cover at most {MaximumWindowDays} days.", nameof(request));

        var drafts = await _drafts
            .ListAsync(request.FundProfileId, request.LedgerBookId, ct, request.TenantId, request.CompanyId)
            .ConfigureAwait(false);
        var unreadable = new List<string>();
        var posted = new List<(ManualJournalEntryDraftDto Draft, ValuationMarkEvidence Mark)>();
        foreach (var draft in drafts.Where(static draft =>
                     draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked
                     && !string.IsNullOrWhiteSpace(draft.ValuationMarkEvidenceJson)))
        {
            ValuationMarkEvidence[]? marks;
            try
            {
                marks = JsonSerializer.Deserialize<ValuationMarkEvidence[]>(draft.ValuationMarkEvidenceJson!);
            }
            catch (JsonException)
            {
                marks = null;
            }

            if (marks is null || marks.Length == 0 || marks.Any(static mark => mark is null || string.IsNullOrWhiteSpace(mark.Symbol)))
            {
                unreadable.Add($"Posted valuation journal {draft.JournalEntryId:D} retains mark evidence that cannot be read.");
                continue;
            }

            posted.AddRange(marks
                .Where(mark => mark.ValuationDate >= request.From && mark.ValuationDate <= request.To)
                .Select(mark => (draft, mark)));
        }

        // A re-mark already posted for the same position and date supersedes the earlier mark, so
        // only the latest posted mark is compared with the source.
        var latest = posted
            .GroupBy(static item => string.Join(
                '|',
                item.Mark.Symbol.Trim().ToUpperInvariant(),
                item.Mark.SecurityId?.ToString("N") ?? "-",
                item.Mark.FinancialAccountId?.Trim() ?? "-",
                item.Mark.EntityId?.Trim().ToUpperInvariant() ?? "-",
                item.Mark.ValuationDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            .Select(static group => group
                .OrderByDescending(static item => item.Draft.PostedAtUtc ?? item.Draft.UpdatedAtUtc)
                .ThenByDescending(static item => item.Draft.JournalEntryId)
                .First())
            .OrderBy(static item => item.Mark.ValuationDate)
            .ThenBy(static item => item.Mark.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var quotes = new Dictionary<(string Symbol, DateOnly Date), MarkPriceQuote?>();
        var findings = new List<ValuationMarkCorrectionFinding>();
        var unchanged = 0;
        foreach (var (draft, mark) in latest)
        {
            ct.ThrowIfCancellationRequested();
            var symbol = mark.Symbol.Trim().ToUpperInvariant();
            if (!quotes.TryGetValue((symbol, mark.ValuationDate), out var quote))
            {
                quote = await _prices.GetMarkPriceAsync(symbol, mark.ValuationDate, ct).ConfigureAwait(false);
                quotes[(symbol, mark.ValuationDate)] = quote;
            }

            if (quote is null)
            {
                findings.Add(Finding(draft, mark, ValuationMarkCorrectionKind.MarkUnavailable, quote: null,
                    "The source no longer returns an admissible closing price for this valuation date."));
                continue;
            }

            if (quote.Price != mark.Price || quote.PriceAsOf != mark.ObservedOn)
            {
                var observed = quote.PriceAsOf != mark.ObservedOn
                    ? string.Create(CultureInfo.InvariantCulture, $" The observation date moved from {Format(mark.ObservedOn)} to {Format(quote.PriceAsOf)}.")
                    : string.Empty;
                findings.Add(Finding(draft, mark, ValuationMarkCorrectionKind.PriceChanged, quote,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"The source price is now {quote.Price}, posted at {mark.Price} (difference {quote.Price - mark.Price}).{observed} Rerun the valuation to draft a re-mark.")));
                continue;
            }

            // The cross-check verdict is appended to retained references; compare only the source record.
            if (!string.Equals(
                    CrossCheckedMarkPriceSource.SourceRecordReference(quote.EvidenceReference),
                    CrossCheckedMarkPriceSource.SourceRecordReference(mark.EvidenceReference),
                    StringComparison.Ordinal))
            {
                findings.Add(Finding(draft, mark, ValuationMarkCorrectionKind.SourceChanged, quote,
                    "The price and observation date are unchanged, but the source record differs from the one retained at valuation."));
                continue;
            }

            unchanged++;
        }

        return new ValuationMarkCorrectionReport(_time.GetUtcNow(), latest.Length, unchanged, findings, unreadable)
        {
            PriorPeriodAdjustments = [.. drafts.Where(static draft => draft.PriorPeriodAdjustmentSource is not null)]
        };
    }

    private static string Format(DateOnly? date)
        => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "none";

    private static ValuationMarkCorrectionFinding Finding(
        ManualJournalEntryDraftDto draft,
        ValuationMarkEvidence mark,
        ValuationMarkCorrectionKind kind,
        MarkPriceQuote? quote,
        string detail)
        => new(
            draft.JournalEntryId,
            mark.Symbol.Trim().ToUpperInvariant(),
            mark.SecurityId,
            mark.FinancialAccountId,
            mark.ValuationDate,
            kind,
            mark.Price,
            mark.ObservedOn,
            mark.EvidenceReference,
            quote?.Price,
            quote?.PriceAsOf,
            quote?.EvidenceReference,
            quote?.Source,
            quote is null ? null : quote.Price - mark.Price,
            detail)
        { PostedJournal = draft };
}
