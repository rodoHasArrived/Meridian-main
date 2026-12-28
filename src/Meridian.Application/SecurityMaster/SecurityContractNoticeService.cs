using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <inheritdoc cref="ISecurityContractNoticeService"/>
/// <remarks>
/// Scalar dates come from the terms schema's notice roles
/// (<see cref="SecurityAssetTermField.NoticeRole"/>). Declared call and put schedules go through
/// <see cref="BondExerciseNoticeWatch"/>, the reader bond analytics and the cash ladder use, so one
/// record cannot show two notice deadlines. A schedule that reader refuses is reported, not guessed.
/// </remarks>
public sealed class SecurityContractNoticeService : ISecurityContractNoticeService
{
    internal static readonly IReadOnlyList<string> CoveredDates =
    [
        "Futures first notice, last trade and expiry",
        "Option last trade; option, warrant and swaption expiry",
        "Guarantee and commitment expiry",
        "Bond, certificate of deposit and structured-credit call and put notice deadlines from declared schedules",
        "Recorded call and mandatory put dates where no schedule is declared",
        "Non-deliverable forward fixing dates"
    ];

    internal static readonly IReadOnlyList<string> NotCoveredDates =
    [
        "Maturities, coupons and other cash dates (see the cash calendar)",
        "Swap and loan reset dates, and swaption or cap and floor fixings",
        "Preferred share call and redemption dates",
        "Private fund notices, and any date held only in a document or custom profile"
    ];

    private readonly ISecurityMasterStore _securities;
    private readonly IBusinessDayCalendarSource? _calendars;
    private readonly IBondCalculationPolicy? _policy;
    private readonly IAccountBondHoldingsSource? _holdings;

    public SecurityContractNoticeService(
        ISecurityMasterStore securities,
        IBusinessDayCalendarSource? calendars = null,
        IBondCalculationPolicy? policy = null,
        IAccountBondHoldingsSource? holdings = null)
    {
        _securities = securities ?? throw new ArgumentNullException(nameof(securities));
        _calendars = calendars;
        _policy = policy;
        _holdings = holdings;
    }

    public async Task<SecurityContractNoticeListDto?> ListAsync(
        DateOnly asOf, int days = ISecurityContractNoticeService.DefaultDays, Guid? accountId = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, ISecurityContractNoticeService.MaxDays);

        AccountBondHoldingsSnapshotDto? statement = null;
        HashSet<Guid>? held = null;
        if (accountId is { } account)
        {
            statement = _holdings is null ? null : await _holdings.GetHoldingsAsync(account, asOf, null, ct).ConfigureAwait(false);
            if (statement is null)
            {
                return null;
            }

            held = statement.Positions.Where(static position => position.Quantity != 0m)
                .Select(static position => position.SecurityId).OfType<Guid>().ToHashSet();
        }

        var through = asOf.AddDays(days);
        var notices = new List<SecurityContractNoticeDto>();
        var unresolved = new List<SecurityContractNoticeGapDto>();
        var read = 0;
        foreach (var security in await _securities.LoadActiveAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (security.Status != SecurityStatusDto.Active || (held is not null && !held.Contains(security.SecurityId)))
            {
                continue;
            }

            read++;
            var callsDeclared = await AddScheduledAsync(security, asOf, days, through, notices, unresolved, ct).ConfigureAwait(false);
            AddDeclaredDates(security, asOf, through, callsDeclared, notices);
        }

        return new SecurityContractNoticeListDto(
            asOf, through, days, accountId, statement?.AsOfDate,
            statement?.Positions.Count(static position => position.Quantity != 0m && position.SecurityId is null) ?? 0,
            read,
            notices.OrderBy(static notice => notice.NoticeDate)
                .ThenBy(static notice => notice.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static notice => notice.Kind)
                .ToArray(),
            unresolved.OrderBy(static gap => gap.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(),
            CoveredDates,
            NotCoveredDates);
    }

    private static void AddDeclaredDates(
        SecurityProjectionRecord security, DateOnly asOf, DateOnly through, bool callsDeclared, List<SecurityContractNoticeDto> notices)
    {
        var assetClass = SecurityAssetClassCatalog.Canonicalize(security.AssetClass);
        foreach (var field in SecurityAssetTermsSchema.Fields(assetClass))
        {
            // A declared call schedule is the authority for calls, resolved or not (as on the schedule book).
            // A mandatory put is a separate obligation, so it is always listed.
            if (field.NoticeRole is not { } role
                || (callsDeclared && role == SecurityNoticeDateRole.Call)
                || ReadDate(security.AssetSpecificTerms, field) is not { } date
                || date < asOf || date > through)
            {
                continue;
            }

            notices.Add(Notice(security, role, date, date, asOf, elapsed: false, $"assetSpecificTerms.{field.Key}"));
        }
    }

    /// <summary>Adds call and put deadlines; returns whether the record declares a call schedule.</summary>
    private async Task<bool> AddScheduledAsync(
        SecurityProjectionRecord security, DateOnly asOf, int days, DateOnly through,
        List<SecurityContractNoticeDto> notices, List<SecurityContractNoticeGapDto> unresolved, CancellationToken ct)
    {
        var hasCalls = IsPopulatedArray(security.AssetSpecificTerms, SecurityVersionedTerms.CallScheduleKey);
        if (!hasCalls && !IsPopulatedArray(security.AssetSpecificTerms, SecurityVersionedTerms.PutScheduleKey))
        {
            return false;
        }

        var detail = SecurityMasterMapping.ToDetail(security);
        string? refusal = null;
        BondExerciseNoticeWatchResult? watch = null;
        try
        {
            refusal = _policy is null ? null : await _policy.GetBlockerAsync(detail, ct).ConfigureAwait(false);
            watch = refusal is null ? BondExerciseNoticeWatch.Evaluate(detail, _calendars, asOf, days) : null;
        }
        catch (SecurityScheduleValidationException exception)
        {
            refusal = exception.Message;
        }

        if (watch is { IsBlocked: true })
        {
            refusal = string.Join(" ", watch.Blockers.Select(static blocker => blocker.Reason));
        }

        if (refusal is not null)
        {
            unresolved.Add(new SecurityContractNoticeGapDto(security.SecurityId, security.DisplayName, security.AssetClass, refusal));
            return hasCalls;
        }

        foreach (var window in watch!.Windows)
        {
            var elapsed = window.Status == BondExerciseNoticeStatus.DeadlineElapsed;
            var noticeDate = elapsed ? window.ExerciseDate : window.LatestNoticeDate ?? window.ExerciseDate;
            // A missed deadline stays listed until the exercise date, however far ahead that is: hiding it
            // the day after it passes would hide it when it matters most.
            if (noticeDate < asOf || (!elapsed && noticeDate > through))
            {
                continue;
            }

            var isPut = window.Kind.Contains("Put", StringComparison.OrdinalIgnoreCase);
            notices.Add(Notice(
                security, isPut ? SecurityNoticeDateRole.Put : SecurityNoticeDateRole.Call, noticeDate, window.ExerciseDate, asOf, elapsed,
                $"assetSpecificTerms.{(isPut ? SecurityVersionedTerms.PutScheduleKey : SecurityVersionedTerms.CallScheduleKey)}"));
        }

        return hasCalls;
    }

    private static SecurityContractNoticeDto Notice(
        SecurityProjectionRecord security, SecurityNoticeDateRole kind, DateOnly noticeDate, DateOnly contractDate,
        DateOnly asOf, bool elapsed, string fieldPath)
        => new(
            security.SecurityId, security.DisplayName, security.AssetClass,
            string.IsNullOrWhiteSpace(security.PrimaryIdentifierValue) ? null : security.PrimaryIdentifierValue,
            kind, noticeDate, contractDate, noticeDate.DayNumber - asOf.DayNumber, elapsed, fieldPath);

    private static DateOnly? ReadDate(JsonElement terms, SecurityAssetTermField field)
    {
        if (terms.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var key in field.Aliases.Prepend(field.Key))
        {
            if (!terms.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return date;
            }

            if (value.TryGetDateTimeOffset(out var timestamp))
            {
                return DateOnly.FromDateTime(timestamp.DateTime);
            }
        }

        return null;
    }

    private static bool IsPopulatedArray(JsonElement terms, string key)
        => terms.ValueKind == JsonValueKind.Object
           && terms.TryGetProperty(key, out var value)
           && value.ValueKind == JsonValueKind.Array
           && value.GetArrayLength() > 0;
}
