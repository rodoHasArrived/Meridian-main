using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Operator inputs for one month-end depreciation schedule. The book supplies the currency.</summary>
public sealed record DepreciationScheduleInput(string FundProfileId, Guid LedgerBookId, string EntityId,
    RecurringJournalCadence Cadence, DateOnly FirstRunOn, IReadOnlyList<JournalEvidenceReference> Evidence,
    DateOnly? EndsOn = null, string? FundAccountId = null);

/// <summary>The reviewed result changed before it was retained.</summary>
public sealed class DepreciationPreviewStaleException(string message) : InvalidOperationException(message);

/// <summary>
/// Reads a ledger book's fixed assets with what runs have charged, and previews and retains the
/// month-end schedules that depreciate them. Drafting stays with <see cref="RecurringJournalRunner"/>;
/// nothing here submits, approves or posts.
/// </summary>
public sealed class FixedAssetDepreciationService(
    IFixedAssetRegister register,
    IRecurringJournalStore store,
    IRecurringJournalPeriodAuthority periods,
    IManualJournalEntryDraftStore drafts,
    ILedgerJournalStore? ledger = null,
    TimeProvider? clock = null)
{
    public const string ScheduleIdPrefix = "depreciation:";
    private const int FutureRuns = 12;
    private const int MaximumRuns = 240;

    public async Task<LedgerBookRecord> RequireBookAsync(string fundProfileId, Guid ledgerBookId, CancellationToken ct)
    {
        if (ledger is null)
            throw new InvalidOperationException("The ledger is unavailable, so the book's currency cannot be confirmed.");
        var book = await ledger.GetLedgerBookAsync(ledgerBookId, ct).ConfigureAwait(false);
        return book is not null && Same(book.FundProfileId, fundProfileId) ? book
            : throw new ArgumentException("The ledger book was not found for this fund.");
    }

    public async Task<FixedAssetWorkbenchDto> GetAsync(string tenant, string company, string fundProfileId, Guid ledgerBookId,
        bool canManage, bool canSetUp, CancellationToken ct)
    {
        var book = await RequireBookAsync(fundProfileId, ledgerBookId, ct).ConfigureAwait(false);
        var scope = new RecurringJournalScope(book.FundProfileId, ledgerBookId, string.Empty, book.BaseCurrency, tenant, company);
        var entries = await register.ListAsync(tenant, company, book.FundProfileId, ledgerBookId, ct).ConfigureAwait(false);
        IReadOnlyList<RecurringScheduleDefinition> schedules = [];
        IReadOnlyList<RecurringOccurrenceRecord> occurrences = [];
        string? issue = null;
        try
        {
            await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
            schedules = DepreciationSchedules(session, scope);
            occurrences = session.Occurrences.Where(item => FixedAssetDepreciationHistory.IsDepreciation(item.TemplateDefinition.Template)
                && FixedAssetDepreciationHistory.SameBook(item.ScheduleDefinition.Scope, scope)).ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or DbException)
        {
            issue = ex.Message;
        }

        var amounts = new Dictionary<string, (Guid Asset, DateOnly PeriodEnd, decimal Amount)>(StringComparer.Ordinal);
        foreach (var entry in entries)
            foreach (var (periodEnd, amount, key) in FixedAssetDepreciationPlanner.Periods(scope, entry.Asset))
                amounts[key] = (entry.Asset.AssetId, periodEnd, amount);

        var charged = new List<(Guid Asset, DateOnly PeriodEnd, decimal Amount, string? Status)>();
        var runs = new List<DepreciationRunDto>();
        foreach (var occurrence in occurrences.OrderByDescending(static item => item.EffectiveDate))
        {
            var draft = await drafts.GetAsync(book.FundProfileId, occurrence.DraftId, ct, tenant, company).ConfigureAwait(false);
            var owned = (occurrence.EconomicObligationKeys ?? []).Where(amounts.ContainsKey).Select(key => amounts[key]).ToArray();
            charged.AddRange(owned.Select(item => (item.Asset, item.PeriodEnd, item.Amount, draft?.Status.ToString())));
            runs.Add(new(occurrence.OccurrenceKey, occurrence.ScheduleDefinition.ScheduleId, occurrence.EffectiveDate, occurrence.State.ToString(),
                owned.Length > 0 ? owned.Sum(static item => item.Amount) : draft?.TotalDebits ?? 0m,
                owned.Select(static item => item.Asset).Distinct().Count(), draft?.JournalEntryId, draft?.Status.ToString(),
                draft?.PeriodId ?? occurrence.PeriodId, FixReason(draft) ?? occurrence.Reason, occurrence.LockOwner, occurrence.ReopenPath));
        }

        return new(book.FundProfileId, ledgerBookId, book.BaseCurrency, canManage, issue is not null && canSetUp, issue,
            entries.Select(entry => Position(scope, entry, charged.Where(item => item.Asset == entry.Asset.AssetId).ToArray())).ToArray(),
            schedules.Select(Dto).ToArray(), runs);
    }

    /// <summary>What the workbench's own validation says is wrong, such as an account missing from the chart.</summary>
    private static string? FixReason(ManualJournalEntryDraftDto? draft)
        => draft is { Status: ManualJournalEntryStatusDto.NeedsFix, ValidationIssues.Count: > 0 }
            ? string.Join(" ", draft.ValidationIssues.Select(static issue => issue.Message).Distinct(StringComparer.Ordinal))
            : null;

    public async Task<DepreciationPreviewDto> PreviewAsync(DepreciationScheduleInput input, string tenant, string company, CancellationToken ct)
    {
        var prepared = await PrepareAsync(input, tenant, company, ct).ConfigureAwait(false);
        IReadOnlyList<RecurringOccurrenceRecord> occurrences;
        await using (var session = await store.OpenSessionAsync(ct).ConfigureAwait(false))
        {
            RequireNoOverlap(session, prepared.Schedule, prepared.Scope);
            occurrences = session.Occurrences.ToArray();
        }

        return await PreviewAsync(prepared, input, occurrences, ct).ConfigureAwait(false);
    }

    /// <summary>Retains exactly the schedule and amounts that were reviewed; a retry returns the retained schedule.</summary>
    public async Task<DepreciationScheduleDto> ConfigureAsync(DepreciationScheduleInput input, string fingerprint, string actor,
        string tenant, string company, CancellationToken ct)
    {
        var prepared = await PrepareAsync(input, tenant, company, ct).ConfigureAwait(false);
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        var existing = session.CurrentSchedules.SingleOrDefault(item => Same(item.ScheduleId, prepared.Schedule.ScheduleId));
        if (existing is not null && existing.Scope == prepared.Scope && existing.Schedule.Cadence == input.Cadence
            && existing.Schedule.AnchorDate == input.FirstRunOn && existing.Schedule.EndsOn == input.EndsOn
            && existing.Evidence.SequenceEqual(input.Evidence.Select(static item => item.Normalize())))
            return Dto(existing);
        RequireNoOverlap(session, prepared.Schedule, prepared.Scope);
        var current = await PreviewAsync(prepared, input, session.Occurrences, ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(fingerprint, current.Fingerprint))
            throw new DepreciationPreviewStaleException("The assets, periods or amounts changed after the preview. Preview again.");
        if (current.Runs.FirstOrDefault(static run => run.Blocker is not null && !run.PeriodMissing) is { } blocked)
            throw new DepreciationPreviewStaleException($"The {blocked.EffectiveDate:yyyy-MM-dd} run is blocked: {blocked.Blocker}");
        var now = Now();
        var schedule = new RecurringJournalSchedule(prepared.Schedule.ScheduleId, prepared.Template.TemplateId, prepared.Schedule.LedgerKey,
            input.Cadence, input.FirstRunOn, actor, now, endsOn: input.EndsOn, dimensions: prepared.Schedule.Dimensions,
            description: prepared.Schedule.Description, monthEnd: true);
        return Dto(await session.ConfigureAsync(schedule, prepared.Template, prepared.Scope, input.Evidence, actor, 0, 0, now, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Plays the schedule forward from the retained state: every run already due and the next twelve.
    /// It uses the planner the runner uses, so each amount is what that run would draft today.
    /// </summary>
    private async Task<DepreciationPreviewDto> PreviewAsync(Prepared prepared, DepreciationScheduleInput input,
        IReadOnlyList<RecurringOccurrenceRecord> occurrences, CancellationToken ct)
    {
        var scope = prepared.Scope;
        var entries = await register.ListAsync(scope.TenantId, scope.CompanyId, scope.FundProfileId, scope.LedgerBookId, ct).ConfigureAwait(false);
        if (entries.Count == 0)
            throw new ArgumentException("Register at least one fixed asset before scheduling its depreciation.");
        var today = DateOnly.FromDateTime(Now().UtcDateTime);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        DateOnly? unsettled = null;
        var rows = new List<DepreciationPreviewRunDto>();
        for (int index = 0, future = 0; future < FutureRuns; index++)
        {
            var date = prepared.Schedule.EffectiveDateFor(index);
            if (input.EndsOn is { } end && date > end)
                break;
            if (index >= MaximumRuns)
                throw new ArgumentException($"This schedule would start with more than {MaximumRuns} runs. Choose a later first run.");
            if (date > today)
                future++;
            DateOnly? windowStart = index == 0 ? null : prepared.Schedule.EffectiveDateFor(index - 1).AddDays(1);
            string? blocker = null;
            var periodMissing = false;
            IReadOnlyList<FixedAssetDepreciationCharge> charges = [];
            try
            {
                var period = await periods.ResolveAsync(scope, date, ct).ConfigureAwait(false);
                windowStart ??= period.StartDate;
                blocker = period.IsOpen ? null : period.Blocker ?? "The accounting period is closed.";
            }
            catch (InvalidOperationException ex)
            {
                // Later periods are often created month by month, so only the first run needs one now.
                blocker = ex.Message;
                periodMissing = ex is RecurringJournalPeriodMissingException && index > 0 && date > today;
            }

            if (windowStart is { } start && (blocker is null || periodMissing))
            {
                var history = FixedAssetDepreciationHistory.From(occurrences, scope, date);
                history = history with
                {
                    ClaimedKeys = history.ClaimedKeys.Union(claimed).ToHashSet(StringComparer.Ordinal),
                    UnsettledThrough = Later(history.UnsettledThrough, unsettled)
                };
                try
                {
                    charges = FixedAssetDepreciationPlanner.Plan(scope, entries, start, date, history);
                    claimed.UnionWith(charges.SelectMany(static charge => charge.ObligationKeys));
                }
                catch (InvalidOperationException ex)
                {
                    blocker = ex.Message;
                    periodMissing = false;
                }
            }

            if (blocker is not null && !periodMissing)
                unsettled = date;
            rows.Add(new(date, windowStart, charges.Sum(static charge => charge.Amount), charges.Sum(static charge => charge.EarlierAmount),
                blocker, periodMissing, charges.Select(static charge => new DepreciationPreviewAssetDto(charge.Entry.Asset.AssetId,
                    charge.Entry.Asset.DisplayName, charge.Amount, charge.EarlierAmount, charge.PeriodEnds.Count)).ToArray()));
        }

        var fingerprint = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { input, scope, rows }));
        return new(fingerprint, scope.Currency, prepared.Schedule.ScheduleId, rows);
    }

    private sealed record Prepared(RecurringJournalSchedule Schedule, JournalTemplate Template, RecurringJournalScope Scope);

    private async Task<Prepared> PrepareAsync(DepreciationScheduleInput input, string tenant, string company, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.FundProfileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.EntityId);
        if (!Enum.IsDefined(input.Cadence) || input.Cadence is RecurringJournalCadence.Daily or RecurringJournalCadence.Weekly)
            throw new ArgumentException("Depreciation is calculated by month; choose a monthly or longer cadence.");
        if (input.FirstRunOn.AddDays(1).Day != 1)
            throw new ArgumentException("The first run must fall on the last day of a month.");
        if (input.EndsOn < input.FirstRunOn)
            throw new ArgumentException("The last run cannot be before the first run.");
        if (RecurringJournalEvidenceGuard.ValidateSources(input.Evidence ?? []) is { } evidenceIssue)
            throw new ArgumentException(evidenceIssue);
        string? account = null;
        if (!string.IsNullOrWhiteSpace(input.FundAccountId))
            account = Guid.TryParse(input.FundAccountId, out var accountId) && accountId != Guid.Empty ? accountId.ToString("D")
                : throw new ArgumentException("Select a valid retained fund account for this book.");
        var book = await RequireBookAsync(input.FundProfileId, input.LedgerBookId, ct).ConfigureAwait(false);
        var scope = new RecurringJournalScope(book.FundProfileId, book.LedgerBookId, input.EntityId.Trim(), book.BaseCurrency, tenant, company, account);
        var scheduleId = $"{ScheduleIdPrefix}{book.LedgerBookId:N}:{input.FirstRunOn:yyyyMMdd}";
        var template = new JournalTemplate(scheduleId + ":template", "Fixed-asset depreciation",
            "Depreciation of every asset registered to the ledger book", [], calculation: new(FixedAssetDepreciationPlanner.CalculationKind));
        var schedule = new RecurringJournalSchedule(scheduleId, template.TemplateId, new(scope.FundProfileId, scope.LedgerBookId.ToString("D")),
            input.Cadence, input.FirstRunOn, "server-preview", DateTimeOffset.UnixEpoch, endsOn: input.EndsOn,
            dimensions: new LedgerLineDimensionSet(FundId: scope.FundProfileId, EntityId: scope.EntityId, AccountId: account),
            description: "Fixed-asset depreciation", monthEnd: true);
        return new(schedule, template, scope);
    }

    /// <summary>Obligation keys already stop a double charge; this stops an operator from retaining a schedule that would do nothing.</summary>
    private static void RequireNoOverlap(IRecurringJournalSession session, RecurringJournalSchedule schedule, RecurringJournalScope scope)
    {
        var other = DepreciationSchedules(session, scope).FirstOrDefault(item =>
            (item.Schedule.EndsOn is not { } end || end >= schedule.AnchorDate) && (schedule.EndsOn is not { } last || item.Schedule.AnchorDate <= last));
        if (other is not null)
            throw new ArgumentException($"This book already has a depreciation schedule from {other.Schedule.AnchorDate:yyyy-MM-dd}"
                + $"{(other.Schedule.EndsOn is { } ends ? $" to {ends:yyyy-MM-dd}" : string.Empty)}. It covers every registered asset.");
    }

    private static RecurringScheduleDefinition[] DepreciationSchedules(IRecurringJournalSession session, RecurringJournalScope scope)
        => session.CurrentSchedules.Where(item => FixedAssetDepreciationHistory.SameBook(item.Scope, scope)
            && FixedAssetDepreciationHistory.IsDepreciation(session.GetCurrentTemplate(item.Schedule.TemplateId).Template)).ToArray();

    private static FixedAssetPositionDto Position(RecurringJournalScope scope, FixedAssetRegisterEntry entry,
        IReadOnlyList<(Guid Asset, DateOnly PeriodEnd, decimal Amount, string? Status)> charged)
    {
        var asset = entry.Asset;
        decimal Sum(Func<string?, bool> status) => charged.Where(item => status(item.Status)).Sum(static item => item.Amount);
        static bool IsPosted(string? status) => status is nameof(ManualJournalEntryStatusDto.Posted) or nameof(ManualJournalEntryStatusDto.CloseLocked);
        // A rejected, reversed or rebooked charge no longer stands as drafted, so it is neither posted nor awaiting posting.
        static bool IsWithdrawn(string? status) => status is nameof(ManualJournalEntryStatusDto.Rejected)
            or nameof(ManualJournalEntryStatusDto.Reversed) or nameof(ManualJournalEntryStatusDto.Rebooked);
        var recorded = FixedAssetDepreciationPlanner.Periods(scope, asset).Where(period => period.PeriodEnd <= entry.DepreciatedThrough).Sum(static period => period.Amount);
        var posted = Sum(IsPosted);
        var withdrawn = Sum(IsWithdrawn);
        var awaiting = Sum(static status => !IsPosted(status) && !IsWithdrawn(status));
        var afterRetirement = charged.Where(item => item.PeriodEnd > entry.RetiredOn && !IsWithdrawn(item.Status)).Sum(static item => item.Amount);
        return new(asset.AssetId, asset.DisplayName, asset.Currency, asset.Cost, asset.SalvageValue, asset.InServiceDate, asset.UsefulLifeMonths,
            asset.Method.ToString(), asset.DecliningBalanceFactor, entry.DepreciatedThrough, entry.RetiredOn, recorded, posted, awaiting, withdrawn,
            asset.Cost - recorded - posted, entry.RetiredOn is null ? asset.Cost - asset.SalvageValue - recorded - posted - awaiting : 0m,
            afterRetirement, FixedAssetDepreciationPlanner.UnsupportedReason(asset, scope.Currency), entry.RegisteredBy, entry.RegisteredAtUtc,
            entry.EvidenceUri, entry.Revisions.Select(static item => new FixedAssetRevisionDto(item.RegisteredBy, item.RegisteredAtUtc,
                item.EvidenceUri, item.RetiredOn, item.DepreciatedThrough)).ToArray());
    }

    private static DepreciationScheduleDto Dto(RecurringScheduleDefinition item) => new(item.ScheduleId, item.Version, item.Scope.EntityId,
        item.Schedule.Cadence.ToString(), item.Schedule.AnchorDate, item.Schedule.EndsOn, item.Schedule.MonthEnd, item.Schedule.CreatedBy, item.Schedule.CreatedAtUtc);

    private DateTimeOffset Now() => (clock ?? TimeProvider.System).GetUtcNow();
    private static DateOnly? Later(DateOnly? left, DateOnly? right) => left is null || right > left ? right : left;
    private static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
