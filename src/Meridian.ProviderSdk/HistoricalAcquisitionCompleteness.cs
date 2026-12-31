using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.ProviderSdk;

/// <summary>
/// What a source attests about one acquisition of the requested window. Completeness is a
/// property of the acquisition (did the source deliver, and Meridian admit, everything it returned
/// for every requested session it was asked about), not of the market: a session with no trade is
/// not an acquisition defect, and a nonempty answer is not complete merely because each admitted
/// observation is valid.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalAcquisitionCompleteness>))]
public enum HistoricalAcquisitionCompleteness
{
    /// <summary>
    /// The source gives no completeness guarantee (compiled adapters that only return bars).
    /// Returned observations may still be partial; nothing is known either way.
    /// </summary>
    Unattested,

    /// <summary>Every returned row in the window was admitted and every requested session was requested.</summary>
    Complete,

    /// <summary>
    /// Some rows were refused, or some requested sessions were never requested (for example no
    /// provider identifier for part of the window). Admitted observations are valid but do not
    /// stand for the whole window.
    /// </summary>
    Partial,

    /// <summary>The source answered and returned no rows for the window.</summary>
    Empty,

    /// <summary>The request failed or the response was refused as a whole.</summary>
    Failed
}

/// <summary>Whether the acquisition's evidence (its receipt) was retained.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalEvidenceRetention>))]
public enum HistoricalEvidenceRetention
{
    /// <summary>The source does not retain acquisition evidence.</summary>
    NotRetained,

    /// <summary>A sealed receipt was retained; see <see cref="HistoricalAcquisitionAttestation.ReceiptId"/>.</summary>
    Retained,

    /// <summary>The source retains evidence, but this acquisition's receipt could not be written.</summary>
    Failed
}

/// <summary>How complete an acquisition must be before a consumer may use it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoricalCompletenessRequirement>))]
public enum HistoricalCompletenessRequirement
{
    /// <summary>
    /// Exploratory: an explicitly partial acquisition may be served, and is labelled partial.
    /// Permitted for research, display and (by explicit choice) backtest use only.
    /// </summary>
    AllowPartial,

    /// <summary>
    /// An acquisition attested partial is refused and the next eligible source is asked; sources
    /// are never combined. Sources that give no completeness guarantee are still served, labelled
    /// <c>unattested</c>, so compiled adapters keep working.
    /// </summary>
    RequireComplete,

    /// <summary>
    /// Only acquisitions attested complete whose evidence was retained (a receipt identity) are
    /// served. Unattested sources and failed evidence retention are refused.
    /// </summary>
    RequireAttestedComplete
}

/// <summary>Native page evidence. QueryCount counts inputs, ResultsCount counts outputs.</summary>
public sealed record HistoricalAggregatePage(
    string NativeTicker, string? RequestId, string Status, bool? Adjusted, int? QueryCount,
    int? ResultsCount, string RequestedInterval, string Window, DateOnly? From, DateOnly? To,
    string ResponseDigest)
{
    /// <summary>Request scope and timing for a page of raw stock minutes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalMinuteRequest? MinuteRequest { get; init; }
}

/// <summary>
/// A raw minute request. Alpaca uses a half-open interval. Massive uses the page's
/// trading dates, so both instant bounds are null. The feed and price basis describe
/// the request even when the response does not echo either one.
/// </summary>
public sealed record HistoricalMinuteRequest(
    string Feed, HistoricalPriceBasis PriceBasis, DateTimeOffset? FromUtc, DateTimeOffset? ToExclusiveUtc,
    int Page, bool FinalPage, DateTimeOffset SentAtUtc, DateTimeOffset ReceivedAtUtc)
{
    /// <summary>
    /// Bind the admitted financial observations separately from the wire page digests.
    /// Use the retained measurement identity for the feed, timestamps, VWAP and counts.
    /// </summary>
    public static string DigestRows(IEnumerable<AdjustedHistoricalBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var rows = bars.OrderBy(static bar => bar.AggregateWindow?.StartUtc).Select(static bar =>
        {
            var raw = bar.ToHistoricalBar(HistoricalPriceBasis.Raw);
            var window = raw.AggregateWindow ?? throw new InvalidDataException("Missing historical minute window.");
            return FormattableString.Invariant(
                $"{raw.Source.Length}:{raw.Source}|{raw.Symbol.Length}:{raw.Symbol}|{raw.SessionDate:yyyy-MM-dd}|{raw.Open:G29}|{raw.High:G29}|{raw.Low:G29}|{raw.Close:G29}|{raw.Volume}|{bar.SequenceNumber}") +
                FormattableString.Invariant(
                    $"|{window.StartUtc.UtcTicks}|{window.Duration.Ticks}|{window.RequestedInterval.Length}:{window.RequestedInterval}|{window.Session.Length}:{window.Session}|{window.Delayed}") +
                raw.MeasurementIdentitySuffix();
        });
        return Sha256Digest.ComputeUtf8("raw-stock-minutes:v1\n" + string.Join('\n', rows));
    }

    /// <summary>Require complete minutes in one provider trading date before making any request.</summary>
    public static DateOnly ValidateRange(DateTimeOffset from, DateTimeOffset toExclusive, DateTimeOffset now,
        Func<DateTimeOffset, DateOnly> resolveDate)
    {
        if (from < DateTimeOffset.UnixEpoch || from >= toExclusive || toExclusive > now ||
            from.UtcTicks % TimeSpan.TicksPerMinute != 0 || toExclusive.UtcTicks % TimeSpan.TicksPerMinute != 0 ||
            toExclusive - from > TimeSpan.FromDays(1) ||
            resolveDate(from) != resolveDate(toExclusive.AddTicks(-1)))
            throw new ArgumentException("Reconciliation needs closed, aligned minutes in a single trading date.");
        return resolveDate(from);
    }
}

/// <summary>A part of the requested window an acquisition does not stand for.</summary>
/// <param name="From">First session affected; null when undated or unbounded.</param>
/// <param name="To">Last session affected; null when undated or unbounded.</param>
/// <param name="Code">Stable reason code, for example <c>unresolved-instrument</c> or <c>missing-field</c>.</param>
/// <param name="Dated">
/// Whether the gap's sessions are known. An undated gap (for example a row whose date could not be
/// read) may affect any requested session.
/// </param>
public sealed record HistoricalAcquisitionGap(DateOnly? From, DateOnly? To, string Code, bool Dated = true)
{
    /// <summary>The acquisition includes an observation made before its daily window closed.</summary>
    public const string OpenDailyWindow = "open-daily-window";
}

/// <summary>
/// Evidence about one acquisition, carried with its bars rather than read from shared provider
/// state, so concurrent acquisitions never see each other's evidence.
/// </summary>
/// <param name="SourceId">Source that answered.</param>
/// <param name="Completeness">What the source attests about the window.</param>
/// <param name="RowsReceived">Rows the source returned, admitted or not; 0 when unattested.</param>
/// <param name="RowsAdmitted">Observations admitted (after identical duplicates collapsed).</param>
/// <param name="RowsRejected">Rows refused individually (response-level refusals fail the acquisition instead).</param>
/// <param name="DuplicateRowsCollapsed">Identical duplicate rows collapsed into one observation.</param>
/// <param name="RejectionsByCode">Refused rows and unrequested windows per stable reason code.</param>
/// <param name="Gaps">Parts of the window the acquisition does not stand for, in session order.</param>
/// <param name="Evidence">Whether the acquisition's receipt was retained.</param>
/// <param name="ReceiptId">Sealed receipt identity (<c>sha256:</c>) when retained.</param>
/// <param name="Revision">Configuration revision in force, when the source has one.</param>
public sealed record HistoricalAcquisitionAttestation(
    string SourceId,
    HistoricalAcquisitionCompleteness Completeness,
    int RowsReceived,
    int RowsAdmitted,
    int RowsRejected,
    int DuplicateRowsCollapsed,
    IReadOnlyDictionary<string, int> RejectionsByCode,
    IReadOnlyList<HistoricalAcquisitionGap> Gaps,
    HistoricalEvidenceRetention Evidence,
    string? ReceiptId = null,
    string? Revision = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HistoricalAggregatePage>? AggregatePages { get; init; }

    /// <summary>Digest of the admitted raw minutes, after any verified duplicates have been collapsed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AdmittedMinuteDigest { get; init; }

    /// <summary>
    /// Share of received rows that were not refused, or null when nothing was received. This is a
    /// response admission rate, not session coverage: rows outside the window and collapsed
    /// duplicates are not refusals, and a session the provider never returned does not lower it.
    /// </summary>
    public double? AdmissionRate => RowsReceived <= 0 ? null : (RowsReceived - RowsRejected) / (double)RowsReceived;

    /// <summary>Whether the source attested anything about completeness.</summary>
    public bool IsAttested => Completeness != HistoricalAcquisitionCompleteness.Unattested;

    /// <summary>The attestation of a source that gives no completeness guarantee.</summary>
    public static HistoricalAcquisitionAttestation Unattested(string sourceId, int observations)
        => new(sourceId, HistoricalAcquisitionCompleteness.Unattested, 0, observations, 0, 0,
            new Dictionary<string, int>(StringComparer.Ordinal), [], HistoricalEvidenceRetention.NotRetained);

    /// <summary>Short operator text, for example <c>partial: 80 of 100 rows admitted (missing-field x20)</c>.</summary>
    public string Describe()
    {
        var codes = RejectionsByCode.Count == 0
            ? string.Empty
            : $" ({string.Join(", ", RejectionsByCode.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => $"{p.Key} x{p.Value}"))})";
        return Completeness switch
        {
            HistoricalAcquisitionCompleteness.Unattested => $"unattested: {RowsAdmitted} observations, no completeness guarantee",
            HistoricalAcquisitionCompleteness.Failed => $"failed{codes}",
            HistoricalAcquisitionCompleteness.Empty => "empty: the source returned no rows",
            _ => $"{Completeness.ToString().ToLowerInvariant()}: {RowsAdmitted} of {RowsReceived} rows admitted{codes}"
        };
    }
}

/// <summary>Daily bars with the evidence of the acquisition that produced them.</summary>
/// <param name="Bars">Admitted bars.</param>
/// <param name="Attestation">Evidence for exactly this acquisition.</param>
public sealed record HistoricalDailyBarAcquisition(IReadOnlyList<HistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation);

/// <summary>Whether one acquisition may be used for a requirement, and why.</summary>
/// <param name="Admitted">Whether the bars may be served.</param>
/// <param name="Status">
/// <c>complete</c>, <c>partial</c>, <c>unattested</c> or <c>empty</c> when admitted;
/// <c>incomplete</c>, <c>unattested</c> or <c>evidence-retention-failed</c> when refused.
/// </param>
/// <param name="Detail">Explanation safe to show an operator; null for a plain complete acquisition.</param>
public sealed record HistoricalAcquisitionVerdict(bool Admitted, string Status, string? Detail);

/// <summary>
/// Purpose-specific admission of acquisitions. Pure: it never contacts a provider and never
/// combines observations from different acquisitions.
/// </summary>
public static class HistoricalAcquisitionAdmission
{
    /// <summary>
    /// Uses whose observations feed governed financial outputs. They always require complete
    /// acquisitions, and an evidence-retaining source whose receipt was not written is refused.
    /// </summary>
    public static bool IsGoverned(HistoricalDataUse use) => use is HistoricalDataUse.Valuation or HistoricalDataUse.Redistribution;

    /// <summary>The requirement applied when none is stated: exploratory uses allow partial acquisitions.</summary>
    public static HistoricalCompletenessRequirement DefaultFor(HistoricalDataUse use)
        => use is HistoricalDataUse.Research or HistoricalDataUse.Display
            ? HistoricalCompletenessRequirement.AllowPartial
            : HistoricalCompletenessRequirement.RequireComplete;

    /// <summary>The weakest requirement a use may state.</summary>
    public static HistoricalCompletenessRequirement MinimumFor(HistoricalDataUse use)
        => IsGoverned(use) ? HistoricalCompletenessRequirement.RequireComplete : HistoricalCompletenessRequirement.AllowPartial;

    /// <summary>Parses <c>allowPartial</c>, <c>complete</c> or <c>attested</c> (case-insensitive); null when unreadable.</summary>
    public static HistoricalCompletenessRequirement? Parse(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "allowpartial" or "allow-partial" or "partial" => HistoricalCompletenessRequirement.AllowPartial,
            "complete" or "requirecomplete" or "require-complete" => HistoricalCompletenessRequirement.RequireComplete,
            "attested" or "requireattestedcomplete" or "require-attested-complete" => HistoricalCompletenessRequirement.RequireAttestedComplete,
            _ => null
        };

    /// <summary>Stable name of a requirement, as <see cref="Parse"/> reads it.</summary>
    public static string Name(HistoricalCompletenessRequirement requirement) => requirement switch
    {
        HistoricalCompletenessRequirement.AllowPartial => "allowPartial",
        HistoricalCompletenessRequirement.RequireAttestedComplete => "attested",
        _ => "complete"
    };

    /// <summary>
    /// Whether any gap affects a session the consumer expects. With no expected sessions every gap
    /// counts. A gap entirely on days the consumer's calendar does not trade (for example a row a
    /// provider publishes for an exchange holiday and Meridian refuses) is not a defect for it.
    /// </summary>
    public static bool AffectsExpectedSessions(IEnumerable<HistoricalAcquisitionGap> gaps, IReadOnlyCollection<DateOnly>? expectedSessions)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        foreach (var gap in gaps)
        {
            // A refused holiday row is absent from the result. An open row is
            // still in it, so a calendar mismatch cannot authorize its use.
            if (expectedSessions is null || !gap.Dated || gap.Code == HistoricalAcquisitionGap.OpenDailyWindow)
                return true;
            var from = gap.From ?? DateOnly.MinValue;
            var to = gap.To ?? DateOnly.MaxValue;
            if (expectedSessions.Any(session => session >= from && session <= to))
                return true;
        }

        return false;
    }

    /// <summary>Decides whether <paramref name="attestation"/> may serve a consumer with the given requirement and use.</summary>
    /// <param name="requirement">Effective completeness requirement.</param>
    /// <param name="use">Intended use.</param>
    /// <param name="attestation">Evidence of the acquisition.</param>
    /// <param name="expectedSessions">Sessions the consumer's calendar expects in the window, when known.</param>
    public static HistoricalAcquisitionVerdict Evaluate(
        HistoricalCompletenessRequirement requirement,
        HistoricalDataUse use,
        HistoricalAcquisitionAttestation attestation,
        IReadOnlyCollection<DateOnly>? expectedSessions = null)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        if (!Enum.IsDefined(requirement) || !Enum.IsDefined(use))
            return new(false, "invalid", "Choose a supported use and completeness requirement.");
        if (requirement < MinimumFor(use))
            requirement = MinimumFor(use);

        if (attestation.Completeness == HistoricalAcquisitionCompleteness.Failed)
            return new(false, "failed", "The acquisition failed. Correct the source and retry.");

        var materiallyPartial = attestation.Completeness == HistoricalAcquisitionCompleteness.Partial &&
                                (attestation.Gaps.Count == 0 || AffectsExpectedSessions(attestation.Gaps, expectedSessions));
        var evidenceFailed = attestation.Evidence == HistoricalEvidenceRetention.Failed;

        if (evidenceFailed && (requirement == HistoricalCompletenessRequirement.RequireAttestedComplete ||
                               (requirement >= HistoricalCompletenessRequirement.RequireComplete && IsGoverned(use))))
        {
            return new(false, "evidence-retention-failed",
                $"{attestation.SourceId} answered but its acquisition receipt could not be retained; {use} use needs retained evidence.");
        }

        // An empty answer is evidence of absence only when it carries the evidence the requirement needs.
        if (attestation.Completeness == HistoricalAcquisitionCompleteness.Empty)
        {
            if (requirement == HistoricalCompletenessRequirement.RequireAttestedComplete &&
                (attestation.Evidence != HistoricalEvidenceRetention.Retained || string.IsNullOrEmpty(attestation.ReceiptId)))
            {
                return new(false, "evidence-retention-failed",
                    $"{attestation.SourceId} answered with no bars and retained no receipt; attested completeness is required.");
            }

            return new(true, "empty", null);
        }

        switch (requirement)
        {
            case HistoricalCompletenessRequirement.RequireAttestedComplete:
                if (!attestation.IsAttested)
                    return new(false, "unattested", $"{attestation.SourceId} gives no completeness guarantee; attested completeness is required.");
                if (materiallyPartial)
                    return new(false, "incomplete", $"{attestation.SourceId} acquisition is {attestation.Describe()}.");
                if (attestation.Evidence != HistoricalEvidenceRetention.Retained || string.IsNullOrEmpty(attestation.ReceiptId))
                    return new(false, "evidence-retention-failed", $"{attestation.SourceId} retained no receipt for the acquisition; attested completeness is required.");
                return new(true, "complete", Note(attestation, expectedSessions));
            case HistoricalCompletenessRequirement.RequireComplete:
                if (!attestation.IsAttested)
                    return new(true, "unattested", $"{attestation.SourceId} gives no completeness guarantee.");
                if (materiallyPartial)
                    return new(false, "incomplete", $"{attestation.SourceId} acquisition is {attestation.Describe()}.");
                return new(true, "complete", Note(attestation, expectedSessions));
            default:
                if (!attestation.IsAttested)
                    return new(true, "unattested", $"{attestation.SourceId} gives no completeness guarantee.");
                return materiallyPartial
                    ? new(true, "partial", $"{attestation.SourceId} acquisition is {attestation.Describe()}.")
                    : new(true, "complete", Note(attestation, expectedSessions));
        }
    }

    private static string? Note(HistoricalAcquisitionAttestation attestation, IReadOnlyCollection<DateOnly>? expectedSessions)
    {
        var notes = new List<string>();
        if (attestation.Completeness == HistoricalAcquisitionCompleteness.Partial)
            notes.Add($"refusals fall only on days outside the expected sessions ({attestation.Describe()})");
        if (attestation.Evidence == HistoricalEvidenceRetention.Failed)
            notes.Add("the acquisition receipt could not be retained");
        return notes.Count == 0 ? null : $"{attestation.SourceId}: {string.Join("; ", notes)}.";
    }
}
