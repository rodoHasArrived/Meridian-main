using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.FundAdministration;

/// <summary>Operator inputs for one fee or expense schedule. Rates are percentages; the book supplies the currency.</summary>
public sealed record FundFeeScheduleInput(string FundProfileId, Guid LedgerBookId, string EntityId, string Kind,
    RecurringJournalCadence Cadence, DateOnly FirstRunOn, IReadOnlyList<JournalEvidenceReference> Evidence,
    decimal? RatePercent = null, int? YearBasisDays = null, decimal? HighWaterMark = null, decimal? HurdleAmount = null,
    bool Crystallize = false, decimal? AnnualAmount = null, string? ExpenseId = null, DateOnly? AccrueFrom = null,
    DateOnly? EndsOn = null, string? FundAccountId = null, DateOnly? HighWaterMarkDate = null);

/// <summary>What a fee calculation would draft: zero when nothing is due.</summary>
public sealed record FundFeeAmount(decimal Amount, bool Reduces, string Basis);

/// <summary>The posting calculations the recurring runner uses, so a preview cannot disagree with a run.</summary>
public interface IFundFeeCalculator
{
    Task<FundFeeAmount> CalculateAsync(RecurringJournalScope scope, RecurringJournalSchedule schedule,
        JournalTemplateCalculation calculation, IReadOnlyList<JournalEvidenceReference> evidence, DateOnly effectiveDate,
        DateOnly windowStart, string periodId, CancellationToken ct);

    /// <summary>An enabled monthly fee schedule on the same book, which would charge the same fees again.</summary>
    Task<string?> FindMonthlyFeeScheduleAsync(RecurringJournalScope scope, CancellationToken ct);
}

/// <summary>The reviewed result changed before it was retained.</summary>
public sealed class FundFeePreviewStaleException(string message) : InvalidOperationException(message);

/// <summary>
/// Previews, retains and ends the schedules that accrue a book's management fee, performance fee and expenses.
/// Terms never change in place: a schedule is ended after a run and another continues with new terms, so every
/// posted journal keeps the terms it was calculated with. Drafting stays with the recurring journal runner;
/// nothing here submits, approves or posts.
/// </summary>
public sealed class FundFeeScheduleService(
    IRecurringJournalStore store,
    IRecurringJournalPeriodAuthority periods,
    IManualJournalEntryDraftStore drafts,
    IFundFeeCalculator calculator,
    ILedgerJournalStore? ledger = null,
    TimeProvider? clock = null)
{
    public const string ManagementFee = "management-fee-accrual";
    public const string PerformanceFee = "performance-fee-accrual";
    public const string FundExpense = "fund-expense-accrual";
    public const string AccrueFromInput = "accrueFrom";
    private const string ExpenseIdInput = "expenseId";
    private const int FutureRuns = 12;
    private const int MaximumRuns = 240;

    public static bool SameBook(RecurringJournalScope left, RecurringJournalScope right) => FixedAssetDepreciationHistory.SameBook(left, right);

    /// <summary>
    /// The first accrual day of a schedule's first run: the stated day, or the start of the covering period. A stated
    /// day may reach back over one cadence interval, as every later run does, but no further.
    /// </summary>
    public static DateOnly? FirstWindowStart(RecurringJournalSchedule schedule, JournalTemplateCalculation calculation, RecurringJournalPeriodState period)
    {
        if (!calculation.Inputs.TryGetValue(AccrueFromInput, out var text))
            return period.StartDate;
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            throw new InvalidOperationException("The first accrual day must be a yyyy-MM-dd date.");
        var firstRun = schedule.AnchorDate;
        if (from > firstRun)
            throw new InvalidOperationException("The first accrual day cannot be after the first run.");
        var previous = schedule.Cadence switch
        {
            RecurringJournalCadence.Daily => firstRun.AddDays(-1),
            RecurringJournalCadence.Weekly => firstRun.AddDays(-7),
            RecurringJournalCadence.Monthly => firstRun.AddMonths(-1),
            RecurringJournalCadence.Quarterly => firstRun.AddMonths(-3),
            RecurringJournalCadence.SemiAnnually => firstRun.AddMonths(-6),
            _ => firstRun.AddMonths(-12)
        };
        if (schedule.MonthEnd)
            previous = new DateOnly(previous.Year, previous.Month, DateTime.DaysInMonth(previous.Year, previous.Month));
        var earliest = period.StartDate < previous.AddDays(1) ? period.StartDate.Value : previous.AddDays(1);
        return from < earliest
            ? throw new InvalidOperationException($"The first accrual day cannot be before {earliest:yyyy-MM-dd}, because the first run would cover more than one interval.")
            : from;
    }

    /// <summary>The schedule's last run before <paramref name="date"/>, within its limit, or null when it has none.</summary>
    public static DateOnly? LastRunBefore(RecurringJournalSchedule schedule, DateOnly? limit, DateOnly date)
    {
        DateOnly? last = null;
        for (var index = 0; ; index++)
        {
            var run = schedule.EffectiveDateFor(index);
            if (run >= date || run > limit)
                return last;
            last = run;
        }
    }

    public async Task<FundFeeWorkbenchDto> GetAsync(string tenant, string company, string fundProfileId, Guid ledgerBookId,
        bool canManage, bool canSetUp, CancellationToken ct)
    {
        var book = await RequireBookAsync(fundProfileId, ledgerBookId, ct).ConfigureAwait(false);
        var scope = new RecurringJournalScope(book.FundProfileId, ledgerBookId, string.Empty, book.BaseCurrency, tenant, company);
        IReadOnlyList<FundFeeScheduleDto> schedules = [];
        IReadOnlyList<RecurringOccurrenceRecord> occurrences = [];
        string? issue = null;
        try
        {
            await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
            schedules = FeeSchedules(session, scope).Select(item => Dto(session, item)).ToArray();
            occurrences = session.Occurrences.Where(item => IsFee(item.TemplateDefinition.Template) && SameBook(item.ScheduleDefinition.Scope, scope)).ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or DbException)
        {
            issue = ex.Message;
        }

        var runs = new List<FundFeeRunDto>();
        foreach (var item in occurrences.OrderByDescending(static item => item.EffectiveDate))
        {
            var draft = await drafts.GetAsync(book.FundProfileId, item.DraftId, ct, tenant, company).ConfigureAwait(false);
            var calculation = item.TemplateDefinition.Template.Calculation!;
            var fix = draft is { Status: ManualJournalEntryStatusDto.NeedsFix, ValidationIssues.Count: > 0 }
                ? string.Join(" ", draft.ValidationIssues.Select(static found => found.Message).Distinct(StringComparer.Ordinal)) : null;
            runs.Add(new(item.OccurrenceKey, item.ScheduleDefinition.ScheduleId, calculation.Kind, calculation.Inputs.GetValueOrDefault(ExpenseIdInput),
                item.EffectiveDate, item.State.ToString(), draft?.TotalDebits,
                draft?.Lines.Any(static line => line.Side == AccountingTemplateLineSideDto.Debit
                    && line.AccountPath.StartsWith("Liabilities:", StringComparison.OrdinalIgnoreCase)) ?? false,
                draft?.Memo, draft?.JournalEntryId, draft?.Status.ToString(), draft?.PeriodId ?? item.PeriodId, fix ?? item.Reason, item.LockOwner, item.ReopenPath));
        }

        return new(book.FundProfileId, ledgerBookId, book.BaseCurrency, canManage, issue is not null && canSetUp, issue, schedules, runs);
    }

    public async Task<FundFeePreviewDto> PreviewAsync(FundFeeScheduleInput input, string tenant, string company, CancellationToken ct)
    {
        var prepared = await PrepareAsync(input, tenant, company, ct).ConfigureAwait(false);
        IReadOnlyList<Earlier> others;
        await using (var session = await store.OpenSessionAsync(ct).ConfigureAwait(false))
            others = await SameFeeAsync(session, prepared, ct).ConfigureAwait(false);
        return await PreviewAsync(prepared, input, others, ct).ConfigureAwait(false);
    }

    /// <summary>Retains exactly the terms and amounts that were reviewed; a retry returns the retained schedule.</summary>
    public async Task<FundFeeScheduleDto> ConfigureAsync(FundFeeScheduleInput input, string fingerprint, string actor,
        string tenant, string company, CancellationToken ct)
    {
        var prepared = await PrepareAsync(input, tenant, company, ct).ConfigureAwait(false);
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        var evidence = input.Evidence.Select(static item => item.Normalize()).ToArray();
        var retained = FeeSchedules(session, prepared.Scope).FirstOrDefault(item => session.GetStop(item.ScheduleId) is null
            && item.Scope == prepared.Scope && item.Evidence.SequenceEqual(evidence)
            && item.Schedule.Cadence == input.Cadence && item.Schedule.AnchorDate == input.FirstRunOn && item.Schedule.EndsOn == input.EndsOn
            && prepared.Calculation.Equals(session.GetCurrentTemplate(item.Schedule.TemplateId).Template.Calculation)
            && item.Schedule.Parameters.Count == prepared.Terms.Count
            && prepared.Terms.All(term => item.Schedule.Parameters.TryGetValue(term.Key, out var value) && value == term.Value));
        if (retained is not null)
            return Dto(session, retained);

        var current = await PreviewAsync(prepared, input, await SameFeeAsync(session, prepared, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(fingerprint, current.Fingerprint))
            throw new FundFeePreviewStaleException("The periods, the ledger or another schedule changed after the preview. Preview again.");
        if (current.Runs.FirstOrDefault(static run => run.Blocker is not null && !run.PeriodMissing) is { } blocked)
            throw new FundFeePreviewStaleException($"The {blocked.EffectiveDate:yyyy-MM-dd} run is blocked: {blocked.Blocker}");
        // An ended schedule keeps its identity, so starting again on the same date needs another one.
        var baseId = $"fund-fee:{prepared.Scope.LedgerBookId:N}:{prepared.Calculation.Kind}:{input.FirstRunOn:yyyyMMdd}";
        var used = session.CurrentSchedules.Select(static item => item.ScheduleId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        while (used.Contains($"{baseId}:{number}"))
            number++;
        var now = Now();
        var (schedule, template) = Build(prepared, input, $"{baseId}:{number}", actor, now);
        return Dto(session, await session.ConfigureAsync(schedule, template, prepared.Scope, input.Evidence, actor, 0, 0, now, ct).ConfigureAwait(false));
    }

    /// <summary>The fee schedule in this book, or null; another tenant's schedule reads exactly like a missing one.</summary>
    public async Task<RecurringScheduleDefinition?> FindAsync(string scheduleId, string tenant, string company, string fundProfileId,
        Guid ledgerBookId, CancellationToken ct)
    {
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        return Find(session, scheduleId, tenant, company, fundProfileId, ledgerBookId);
    }

    /// <summary>Ends a schedule after <paramref name="lastRunOn"/>, or before any run when it is null.</summary>
    public async Task<FundFeeScheduleDto?> EndAsync(string scheduleId, string fundProfileId, Guid ledgerBookId, int expectedVersion,
        DateOnly? lastRunOn, string reason, string actor, string tenant, string company, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Say why the schedule ends.");
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        if (Find(session, scheduleId, tenant, company, fundProfileId, ledgerBookId) is not { } definition)
            return null;
        // Once another schedule continues from this end, moving it back would leave the days between charged by neither.
        if (ActualLastRun(session, definition) is { } currentEnd && (lastRunOn ?? definition.Schedule.AnchorDate.AddDays(-1)) < currentEnd
            && Follower(session, definition, currentEnd) is { } follower)
            throw new InvalidOperationException($"Another schedule of this fee continues after {currentEnd:yyyy-MM-dd}, with its first run on {follower.Schedule.AnchorDate:yyyy-MM-dd}. "
                + "An earlier end would leave days uncharged. End that schedule before its first run, then change this one.");
        // A run interrupted after its draft was saved is still only claimed in the registry.
        foreach (var later in session.Occurrences.Where(item => Same(item.ScheduleDefinition.ScheduleId, scheduleId)
                     && (lastRunOn is null || item.EffectiveDate > lastRunOn)))
        {
            if (await drafts.GetAsync(definition.Scope.FundProfileId, later.DraftId, ct, tenant, company).ConfigureAwait(false) is not null)
                throw new InvalidOperationException($"The {later.EffectiveDate:yyyy-MM-dd} run already has a journal. End the schedule on or after that run.");
        }

        await session.StopScheduleAsync(definition.ScheduleId, expectedVersion, lastRunOn, actor, reason, Now(), ct).ConfigureAwait(false);
        return Dto(session, definition);
    }

    /// <summary>
    /// Every run already due and the next twelve. A fee measured from the ledger is calculated for the first run
    /// only: later ones depend on what the runs before them post, so no figure is offered for them.
    /// </summary>
    private async Task<FundFeePreviewDto> PreviewAsync(Prepared prepared, FundFeeScheduleInput input,
        IReadOnlyList<Earlier> others, CancellationToken ct)
    {
        var (schedule, _) = Build(prepared, input, "fund-fee:preview", "server-preview", DateTimeOffset.UnixEpoch);
        var kind = prepared.Calculation.Kind;
        var today = DateOnly.FromDateTime(Now().UtcDateTime);
        var warnings = new List<string>();
        var measurable = true;
        DateOnly? coveredThrough = null;
        var rows = new List<FundFeePreviewRunDto>();
        for (int index = 0, future = 0; future < FutureRuns; index++)
        {
            var date = schedule.EffectiveDateFor(index);
            if (date > input.EndsOn)
                break;
            if (index >= MaximumRuns)
                throw new ArgumentException($"This schedule would start with more than {MaximumRuns} runs. Choose a later first run.");
            if (date > today)
                future++;
            DateOnly? start = index == 0 ? null : schedule.EffectiveDateFor(index - 1).AddDays(1);
            string? blocker = null;
            var periodMissing = false;
            var periodId = "not-created";
            try
            {
                var period = await periods.ResolveAsync(prepared.Scope, date, ct).ConfigureAwait(false);
                periodId = period.PeriodId;
                start ??= FirstWindowStart(schedule, prepared.Calculation, period);
                blocker = period.IsOpen ? null : period.Blocker ?? "The accounting period is closed.";
            }
            catch (InvalidOperationException ex)
            {
                // Later periods are often created month by month, so only the first run needs one now.
                blocker = ex.Message;
                periodMissing = ex is RecurringJournalPeriodMissingException && index > 0 && date > today;
            }

            if (index == 0 && start is { } first)
                (measurable, coveredThrough) = RequireContinuation(kind, first, date, input.HighWaterMarkDate, others, warnings);
            // The runner measures the ledger once the run date has ended and any earlier schedule's last run is
            // posted; until then a posting can still change the amount.
            var certainty = kind == FundExpense ? "Exact" : index > 0 ? "AfterPreviousRun" : date < today && measurable ? "Exact" : "Estimate";
            FundFeeAmount? amount = null;
            if (start is { } from && certainty != "AfterPreviousRun" && (blocker is null || periodMissing))
            {
                try
                {
                    amount = await calculator.CalculateAsync(prepared.Scope, schedule, prepared.Calculation, input.Evidence, date, from, periodId, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    blocker = ex.Message;
                    periodMissing = false;
                }
            }

            if (amount is { Reduces: true })
                warnings.Add($"The {date:yyyy-MM-dd} run would take back {amount.Amount.ToString("0.00", CultureInfo.InvariantCulture)} {prepared.Scope.Currency} of performance fee booked since the high-water mark date. "
                    + "If that fee was crystallized under earlier terms, enter the mark it set and its date instead.");
            rows.Add(new(date, start, amount?.Amount, amount?.Reduces ?? false, certainty, amount?.Basis, blocker, periodMissing));
        }

        // An estimate moves with every posting, and a run that is not due yet is measured again when it is.
        var reviewed = rows.Select(static row => row.Certainty == "Estimate" ? row with { Amount = null, Reduces = false, Basis = null } : row);
        // Where the earlier schedule stops decides whether a gap is named, so moving its end needs a new preview.
        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { input, prepared.Scope, reviewed, coveredThrough }));
        return new(fingerprint, prepared.Scope.Currency, warnings, rows);
    }

    /// <param name="LastRun">Its real last run date, or null while it has no end.</param>
    /// <param name="Settled">Whether that run's journal is final, so the ledger already holds it.</param>
    /// <param name="Crystallizes">Whether its posted performance fees move the high-water mark.</param>
    private sealed record Earlier(DateOnly FirstRunOn, DateOnly? LastRun, bool Settled, bool Crystallizes);

    /// <summary>
    /// One day is charged by one schedule. Schedules of the same fee follow each other and never overlap.
    /// Settled is false while the balance the first run is measured from still misses an earlier schedule's journal;
    /// CoveredThrough is the last day an earlier schedule charges, or null when none does.
    /// </summary>
    private static (bool Settled, DateOnly? CoveredThrough) RequireContinuation(string kind, DateOnly start, DateOnly firstRun, DateOnly? markDate,
        IReadOnlyList<Earlier> others, List<string> warnings)
    {
        DateOnly? covered = null;
        var settled = true;
        var crystallized = false;
        foreach (var (otherFirstRun, lastRun, isSettled, crystallizes) in others)
        {
            if (lastRun is not { } last)
                throw new ArgumentException($"This book already has this fee scheduled from {otherFirstRun:yyyy-MM-dd} with no last run. End that schedule first.");
            if (last < otherFirstRun)
                continue;
            if (kind == PerformanceFee ? firstRun <= last : start <= last)
                throw new ArgumentException(kind == PerformanceFee
                    ? $"An earlier schedule already covers this fee through {last:yyyy-MM-dd}. Choose a later first run."
                    : $"The first run would accrue from {start:yyyy-MM-dd}, but an earlier schedule already covers this fee through {last:yyyy-MM-dd}. Accrue from {last.AddDays(1):yyyy-MM-dd} or later.");
            if (covered is null || last > covered)
                (covered, crystallized) = (last, crystallizes);
            settled &= isSettled;
        }

        if (covered is not { } through)
            return (true, null);
        if (kind != FundExpense && !settled)
            warnings.Add($"The first run waits until the earlier schedule's {through:yyyy-MM-dd} run is posted, because it is measured from that balance.");
        if (kind == PerformanceFee && !crystallized)
            warnings.Add((markDate < through
                ? $"Performance fee booked after the high-water mark date, {markDate:yyyy-MM-dd}, is deducted from the first run, so it is not charged twice."
                : $"The earlier schedule did not crystallize its fee, so measuring from {markDate:yyyy-MM-dd} can charge the same performance again.")
                + " Keep the earlier schedule's mark and date unless its fee was crystallized another way; then enter the mark that set and its date.");
        else if (kind == PerformanceFee && markDate < through)
            warnings.Add($"The earlier schedule crystallizes, so the first run measures from the mark its last posted fee set. A different mark counts only with a date on or after {through:yyyy-MM-dd}.");
        if (kind != PerformanceFee && start > through.AddDays(1))
            warnings.Add($"No schedule charges this fee from {through.AddDays(1):yyyy-MM-dd} to {start.AddDays(-1):yyyy-MM-dd}.");
        return (settled, through);
    }

    private sealed record Prepared(RecurringJournalScope Scope, JournalTemplateCalculation Calculation, IReadOnlyDictionary<string, decimal> Terms);

    private async Task<Prepared> PrepareAsync(FundFeeScheduleInput input, string tenant, string company, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.FundProfileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.EntityId);
        if (!Enum.IsDefined(input.Cadence) || input.Cadence is RecurringJournalCadence.Daily or RecurringJournalCadence.Weekly)
            throw new ArgumentException("Choose a monthly or longer cadence.");
        if (input.FirstRunOn.AddDays(1).Day != 1)
            throw new ArgumentException("The first run must fall on the last day of a month.");
        if (input.EndsOn is { } end && (end < input.FirstRunOn || end.AddDays(1).Day != 1))
            throw new ArgumentException("The last run must be a month end on or after the first run.");
        if (input.EndsOn is { } last && ((last.Year - input.FirstRunOn.Year) * 12 + last.Month - input.FirstRunOn.Month) % MonthsBetweenRuns(input.Cadence) != 0)
            throw new ArgumentException("The last run must be one of the schedule's own run dates, so that no day after it is left out.");
        if (RecurringJournalEvidenceGuard.ValidateSources(input.Evidence ?? []) is { } evidenceIssue)
            throw new ArgumentException(evidenceIssue);
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var terms = new Dictionary<string, decimal>(StringComparer.Ordinal);
        switch (input.Kind)
        {
            case ManagementFee:
                terms["annualRate"] = Rate(input.RatePercent);
                terms["yearBasisDays"] = YearBasis(input.YearBasisDays);
                break;
            case PerformanceFee:
                terms["performanceFeeRate"] = Rate(input.RatePercent);
                terms["highWaterMark"] = input.HighWaterMark is >= 0m and var mark ? mark : throw new ArgumentException("Enter the high-water mark as zero or more.");
                terms["highWaterMarkDate"] = PerformanceFeeBasis.ToDateTerm(input.HighWaterMarkDate
                    ?? throw new ArgumentException("Enter the date the high-water mark was measured at."));
                if (input.HighWaterMarkDate >= input.FirstRunOn)
                    throw new ArgumentException("The high-water mark date must be before the first run.");
                terms["hurdleAmount"] = input.HurdleAmount is >= 0m and var hurdle ? hurdle : throw new ArgumentException("Enter the hurdle amount as zero or more.");
                terms["crystallize"] = input.Crystallize ? 1m : 0m;
                break;
            case FundExpense:
                terms["annualAmount"] = input.AnnualAmount is > 0m and var annual ? annual : throw new ArgumentException("Enter a positive annual amount.");
                terms["yearBasisDays"] = YearBasis(input.YearBasisDays);
                inputs[ExpenseIdInput] = string.IsNullOrWhiteSpace(input.ExpenseId) ? throw new ArgumentException("Name the expense.") : input.ExpenseId.Trim();
                break;
            default:
                throw new ArgumentException("Choose a management fee, a performance fee or an expense.");
        }

        if (input.AccrueFrom is { } from)
        {
            if (input.Kind == PerformanceFee)
                throw new ArgumentException("A performance fee is cumulative, so it has no first accrual day.");
            inputs[AccrueFromInput] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        string? account = null;
        if (!string.IsNullOrWhiteSpace(input.FundAccountId))
            account = Guid.TryParse(input.FundAccountId, out var accountId) && accountId != Guid.Empty ? accountId.ToString("D")
                : throw new ArgumentException("Select a valid retained fund account for this book.");
        var book = await RequireBookAsync(input.FundProfileId, input.LedgerBookId, ct).ConfigureAwait(false);
        var scope = new RecurringJournalScope(book.FundProfileId, book.LedgerBookId, input.EntityId.Trim(), book.BaseCurrency, tenant, company, account);
        if (input.Kind != FundExpense && await calculator.FindMonthlyFeeScheduleAsync(scope, ct).ConfigureAwait(false) is { } monthly)
            throw new ArgumentException($"The monthly fee schedule '{monthly}' already charges fees to this book. Disable it before scheduling them here.");
        return new(scope, new JournalTemplateCalculation(input.Kind, inputs), terms);
    }

    private static (RecurringJournalSchedule Schedule, JournalTemplate Template) Build(Prepared prepared, FundFeeScheduleInput input,
        string scheduleId, string actor, DateTimeOffset now)
    {
        var name = prepared.Calculation.Kind switch
        {
            ManagementFee => "Management fee",
            PerformanceFee => "Performance fee",
            _ => $"Expense {prepared.Calculation.Inputs[ExpenseIdInput]}"
        };
        var scope = prepared.Scope;
        var template = new JournalTemplate(scheduleId + ":template", name, "Calculated from the schedule's terms for each run", [], calculation: prepared.Calculation);
        return (new RecurringJournalSchedule(scheduleId, template.TemplateId, new(scope.FundProfileId, scope.LedgerBookId.ToString("D")),
            input.Cadence, input.FirstRunOn, actor, now, prepared.Terms, endsOn: input.EndsOn,
            dimensions: new LedgerLineDimensionSet(FundId: scope.FundProfileId, EntityId: scope.EntityId, AccountId: scope.FundAccountId),
            description: name, monthEnd: true), template);
    }

    private async Task<LedgerBookRecord> RequireBookAsync(string fundProfileId, Guid ledgerBookId, CancellationToken ct)
    {
        if (ledger is null)
            throw new InvalidOperationException("The ledger is unavailable, so the book's currency cannot be confirmed.");
        var book = await ledger.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false);
        return book is not null && Same(book.FundProfileId, fundProfileId) ? book
            : throw new ArgumentException("The ledger book was not found for this fund.");
    }

    private static int MonthsBetweenRuns(RecurringJournalCadence cadence) => cadence switch
    {
        RecurringJournalCadence.Quarterly => 3,
        RecurringJournalCadence.SemiAnnually => 6,
        RecurringJournalCadence.Annually => 12,
        _ => 1
    };

    private static decimal Rate(decimal? percent) => percent is > 0m and <= 100m and var value ? value / 100m
        : throw new ArgumentException("Enter the rate as a percentage above 0 and at most 100.");

    private static decimal YearBasis(int? days) => days is 360 or 365 or 366 ? days.Value
        : throw new ArgumentException("Choose a year basis of 360, 365 or 366 days.");

    private static bool IsFee(JournalTemplate template) => template.Calculation?.Kind is ManagementFee or PerformanceFee or FundExpense;

    private static RecurringScheduleDefinition[] FeeSchedules(IRecurringJournalSession session, RecurringJournalScope scope)
        => session.CurrentSchedules.Where(item => SameBook(item.Scope, scope) && IsFee(session.GetCurrentTemplate(item.Schedule.TemplateId).Template)).ToArray();

    /// <summary>
    /// The date of the last run a schedule will make, or null while it has no end. An end date can fall between two
    /// runs; the days after the last run are then not charged by it. The day before the first run means it never runs.
    /// </summary>
    private static DateOnly? ActualLastRun(IRecurringJournalSession session, RecurringScheduleDefinition item)
        => session.LastRunLimit(item) is not { } limit ? null
            : LastRunBefore(item.Schedule.ToSchedule(), limit, DateOnly.MaxValue) ?? item.Schedule.AnchorDate.AddDays(-1);

    /// <summary>The first schedule of the same fee that runs after <paramref name="end"/>, or null when none continues from it.</summary>
    private static RecurringScheduleDefinition? Follower(IRecurringJournalSession session, RecurringScheduleDefinition definition, DateOnly end)
        => SameFee(session, definition).Where(item => !Same(item.ScheduleId, definition.ScheduleId) && item.Schedule.AnchorDate > end
                && ActualLastRun(session, item) is var last && (last is null || last >= item.Schedule.AnchorDate))
            .MinBy(static item => item.Schedule.AnchorDate);

    /// <summary>
    /// Refuses a new version of a fee schedule that would run past its current end once another schedule continues
    /// from there, because both would charge the same days.
    /// </summary>
    internal static void RequireEndNotExtendedPastFollower(IRecurringJournalSession session, RecurringScheduleDefinition current, RecurringJournalSchedule next)
    {
        if (!IsFee(session.GetCurrentTemplate(current.Schedule.TemplateId).Template) || ActualLastRun(session, current) is not { } end
            || (next.EndsOn is { } limit && (LastRunBefore(next, limit, DateOnly.MaxValue) is not { } last || last <= end))
            || Follower(session, current, end) is not { } follower)
            return;
        throw new InvalidOperationException($"Another schedule of this fee continues after {end:yyyy-MM-dd}, with its first run on {follower.Schedule.AnchorDate:yyyy-MM-dd}. "
            + "A later end would charge the same days twice. End that schedule before its first run, then change this one.");
    }

    private static IEnumerable<RecurringScheduleDefinition> SameFee(IRecurringJournalSession session, RecurringScheduleDefinition definition)
        => SameFee(session, definition.Scope, session.GetCurrentTemplate(definition.Schedule.TemplateId).Template.Calculation!);

    private static IEnumerable<RecurringScheduleDefinition> SameFee(IRecurringJournalSession session, RecurringJournalScope scope, JournalTemplateCalculation calculation)
        => FeeSchedules(session, scope).Where(item => session.GetCurrentTemplate(item.Schedule.TemplateId).Template.Calculation is { } other
            && other.Kind == calculation.Kind && Same(other.Inputs.GetValueOrDefault(ExpenseIdInput), calculation.Inputs.GetValueOrDefault(ExpenseIdInput)));

    private async Task<IReadOnlyList<Earlier>> SameFeeAsync(IRecurringJournalSession session, Prepared prepared, CancellationToken ct)
    {
        var found = new List<Earlier>();
        foreach (var item in SameFee(session, prepared.Scope, prepared.Calculation))
        {
            var last = ActualLastRun(session, item);
            var run = session.Occurrences.FirstOrDefault(run => Same(run.ScheduleDefinition.ScheduleId, item.ScheduleId) && run.EffectiveDate == last);
            var draft = run is null ? null : await drafts.GetAsync(item.Scope.FundProfileId, run.DraftId, ct, item.Scope.TenantId, item.Scope.CompanyId).ConfigureAwait(false);
            var all = draft is null || !RecurringJournalSettlement.IsCorrected(draft) ? []
                : await drafts.ListAsync(item.Scope.FundProfileId, item.Scope.LedgerBookId, ct, item.Scope.TenantId, item.Scope.CompanyId).ConfigureAwait(false);
            found.Add(new(item.Schedule.AnchorDate, last, run is not null && (run.State == RecurringOccurrenceState.NoDraftRequired
                || (draft is not null && RecurringJournalSettlement.WasDrafted(run) && RecurringJournalSettlement.IsSettled(draft, all))),
                item.Schedule.Parameters.GetValueOrDefault("crystallize") == 1m));
        }

        return found;
    }

    private static RecurringScheduleDefinition? Find(IRecurringJournalSession session, string scheduleId, string tenant, string company,
        string fundProfileId, Guid ledgerBookId)
        => FeeSchedules(session, new RecurringJournalScope(fundProfileId, ledgerBookId, string.Empty, string.Empty, tenant, company))
            .SingleOrDefault(item => Same(item.ScheduleId, scheduleId));

    private static FundFeeScheduleDto Dto(IRecurringJournalSession session, RecurringScheduleDefinition item)
    {
        var calculation = session.GetCurrentTemplate(item.Schedule.TemplateId).Template.Calculation!;
        var stop = session.GetStop(item.ScheduleId);
        decimal? Term(string name) => item.Schedule.Parameters.TryGetValue(name, out var value) ? value : null;
        DateOnly? accrueFrom = DateOnly.TryParseExact(calculation.Inputs.GetValueOrDefault(AccrueFromInput), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ? from : null;
        return new(item.ScheduleId, item.Version, calculation.Kind, item.Scope.EntityId, item.Schedule.Cadence.ToString(), item.Schedule.MonthEnd, item.Schedule.AnchorDate,
            ActualLastRun(session, item), accrueFrom,
            new(Term(calculation.Kind == PerformanceFee ? "performanceFeeRate" : "annualRate") * 100m, Term("yearBasisDays"), Term("highWaterMark"),
                Term("hurdleAmount"), Term("crystallize") == 1m, Term("annualAmount"), calculation.Inputs.GetValueOrDefault(ExpenseIdInput),
                Term("highWaterMarkDate") is { } markDate ? PerformanceFeeBasis.ReadDateTerm(markDate) : null),
            item.Schedule.CreatedBy, item.Schedule.CreatedAtUtc, stop?.Actor, stop?.ActivatedAtUtc, stop?.Reason);
    }

    private DateTimeOffset Now() => (clock ?? TimeProvider.System).GetUtcNow();
    private static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
