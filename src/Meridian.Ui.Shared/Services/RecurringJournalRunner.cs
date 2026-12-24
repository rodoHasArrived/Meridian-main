using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Runs under the existing scheduled worker and admits only retained human-review drafts.</summary>
public sealed class RecurringJournalRunner(
    IRecurringJournalStore store,
    AutomatedJournalDraftIntakeService intake,
    IManualJournalEntryDraftStore drafts,
    IRecurringJournalPeriodAuthority periods,
    IEnumerable<IRecurringJournalCalculation>? calculations = null,
    IAutomatedJournalScheduleStore? monthlySchedules = null) : IRecurringJournalQueueSource, IFundFeeCalculator
{
    private readonly IReadOnlyDictionary<string, IRecurringJournalCalculation> _calculations =
        (calculations ?? []).ToDictionary(item => item.Kind, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a calculated template of this kind can be run by this host.</summary>
    public bool SupportsCalculation(string kind) => _calculations.ContainsKey(kind);

    /// <summary>The inputs a calculated template of this kind must state and does not.</summary>
    public IReadOnlyList<string> MissingCalculationInputs(JournalTemplateCalculation calculation)
        => _calculations.TryGetValue(calculation.Kind, out var implementation)
            ? implementation.RequiredInputs.Where(input => !calculation.Inputs.TryGetValue(input, out var value) || string.IsNullOrWhiteSpace(value)).ToArray()
            : [];

    public async Task<IReadOnlyList<AutomatedJournalScheduledRunResult>> RunDueAsync(
        DateTimeOffset now, string? tenant = null, string? company = null,
        bool scopeSpecified = false, CancellationToken ct = default,
        string? scheduleId = null, RecurringJournalScope? exactScope = null, int? expectedScheduleVersion = null)
    {
        // A process-independent lease spans the retained claim, intake and completion. A crash
        // releases the lease, but preserves the claim and deterministic downstream draft identity.
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        var results = new List<AutomatedJournalScheduledRunResult>();
        foreach (var definition in session.CurrentSchedules.Where(s => (!scopeSpecified ||
                     (Same(s.Scope.TenantId, tenant) && Same(s.Scope.CompanyId, company)))
                     && (scheduleId is null || Same(s.ScheduleId, scheduleId))
                     && (exactScope is null || s.Scope == exactScope)))
        {
            if (expectedScheduleVersion is { } expected && definition.Version != expected)
                throw new RecurringJournalDefinitionChangedException("The schedule changed. Refresh before running.");
            var template = session.GetCurrentTemplate(definition.Schedule.TemplateId);
            var schedule = definition.Schedule.ToSchedule();
            var lastRun = session.LastRunLimit(definition);
            for (var index = 0; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                var date = schedule.EffectiveDateFor(index);
                var instant = schedule.EffectiveAtUtcFor(index);
                if (instant > now || date > lastRun)
                    break;
                var key = RecurringJournalIdentity.OccurrenceKey(schedule.ScheduleId, date);
                RecurringOccurrenceRecord claim;
                try
                {
                    claim = await session.ClaimAsync(schedule.ScheduleId, date, definition.Version,
                        template.Version, now, ct).ConfigureAwait(false);
                }
                catch (RecurringJournalDefinitionChangedException ex)
                {
                    var stale = session.Occurrences.Single(o => o.OccurrenceKey == key);
                    results.Add(Result(stale, instant, ex.Message));
                    continue;
                }
                // A calculated occurrence that had nothing to post is complete; recomputing it
                // later could draft an amount for a window that was already settled as empty.
                if (claim.State == RecurringOccurrenceState.NoDraftRequired)
                {
                    results.Add(Result(claim, instant, null));
                    continue;
                }
                using var authority = FundScopeTenantAuthority.Enter(definition.Scope.TenantId,
                    $"recurring-journal:{schedule.ScheduleId}");
                // Kept once resolved so a blocked occurrence still names its period for close readiness.
                string? resolvedPeriodId = null;
                try
                {
                    var sourceIssue = RecurringJournalEvidenceGuard.ValidateSources(claim.ScheduleDefinition.Evidence);
                    if (sourceIssue is not null)
                        throw new InvalidOperationException(sourceIssue);
                    var period = await periods.ResolveAsync(definition.Scope, date, ct).ConfigureAwait(false);
                    resolvedPeriodId = period.PeriodId;
                    if (!period.IsOpen)
                    {
                        claim = await session.SetOutcomeAsync(key, RecurringOccurrenceState.Blocked,
                            period.Blocker, period.PeriodId, period.LockOwner, period.ReopenPath, now, ct).ConfigureAwait(false);
                        results.Add(Result(claim, instant, period.Blocker));
                        continue;
                    }
                    var existing = await drafts.GetAsync(definition.Scope.FundProfileId, claim.DraftId, ct,
                        definition.Scope.TenantId, definition.Scope.CompanyId).ConfigureAwait(false);
                    if (existing is null && (claim.DraftEvidenceDigest is not null || claim.History.Any(h => h.State == RecurringOccurrenceState.Drafted)))
                        throw new InvalidOperationException("The retained occurrence draft is missing. Restore durable draft state; automatic recreation is refused.");
                    // Amounts are calculated once, when the occurrence first becomes a draft. A
                    // retained draft is authoritative and is never recalculated on retry.
                    AutomatedJournalDraft? calculated = null;
                    if (claim.TemplateDefinition.Template.Calculation is { } calculation && existing is null)
                    {
                        _calculations.TryGetValue(calculation.Kind, out var dependent);
                        // Closing balances are not final until the effective day is over.
                        if (dependent is { ReadsClosingState: true } &&
                            now < new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero))
                            throw new InvalidOperationException(
                                $"This amount is measured at the close of {date:yyyy-MM-dd}; it is calculated once that day has ended.");
                        RequireSingleCouponIncomeMethod(session, definition, calculation, date);
                        if (index > 0 && dependent is { DependsOnPostedHistory: true })
                            await RequirePreviousOccurrenceSettledAsync(session, definition, schedule.EffectiveDateFor(index - 1), ct).ConfigureAwait(false);
                        var isPerformanceFee = IsPerformanceFee(claim.TemplateDefinition);
                        if (isPerformanceFee)
                            await RequireOtherPerformanceFeesSettledAsync(session, definition, date, ct).ConfigureAwait(false);
                        if (index == 0)
                            await RequireEarlierFeeScheduleSettledAsync(session, definition, calculation, date, ct).ConfigureAwait(false);
                        var outcome = await CalculateAsync(calculation, claim, period,
                            index == 0 ? FundFeeScheduleService.FirstWindowStart(schedule, calculation, period) : schedule.EffectiveDateFor(index - 1).AddDays(1),
                            FixedAssetDepreciationHistory.IsDepreciation(claim.TemplateDefinition.Template)
                                ? FixedAssetDepreciationHistory.From(session.Occurrences, definition.Scope, date, key) : null,
                            isPerformanceFee ? SettledCrystallizations(session, definition.Scope, date) : [], ct).ConfigureAwait(false);
                        if (outcome.EconomicObligationKeys.Count > 0)
                        {
                            try
                            {
                                claim = await session.PinEconomicObligationsAsync(key, outcome.EconomicObligationKeys, ct).ConfigureAwait(false);
                            }
                            catch (NotSupportedException exception)
                            {
                                throw new InvalidOperationException("The recurring registry cannot retain economic obligation authority; this accrual is blocked.", exception);
                            }
                        }
                        else if (claim.EconomicObligationKeys is not null)
                            throw new InvalidOperationException("The recalculated occurrence lost its independently retained economic obligations.");
                        if (outcome.Draft is null)
                        {
                            claim = await session.SetOutcomeAsync(key, RecurringOccurrenceState.NoDraftRequired,
                                outcome.Summary, period.PeriodId, null, null, now, ct).ConfigureAwait(false);
                            results.Add(Result(claim, instant, null));
                            continue;
                        }
                        calculated = outcome.Draft;
                    }
                    var prepared = BuildIntake(claim, period, calculated, existing);
                    // On recovery the original period version remains in the retained draft;
                    // period reopen/version increments never rewrite that source provenance.
                    if (existing is not null)
                    {
                        var problem = RecurringJournalEvidenceGuard.Validate(existing);
                        if (problem is not null)
                            throw new InvalidOperationException(problem);
                        var retained = RecurringJournalEvidenceGuard.Deserialize(existing.RecurringJournalEvidenceJson!)!;
                        RecurringJournalEconomicObligationGuard.RequireMatch(claim, retained);
                        if (retained.ScheduleVersion != definition.Version || retained.TemplateVersion != template.Version ||
                            retained.ScheduleId != definition.ScheduleId || retained.TemplateId != template.TemplateId ||
                            retained.ScheduleDefinitionJson != RecurringJournalIdentity.SerializeSchedule(claim.ScheduleDefinition) ||
                            retained.TemplateDefinitionJson != RecurringJournalIdentity.SerializeTemplate(claim.TemplateDefinition))
                            throw new InvalidOperationException("The retained draft belongs to a different schedule or template definition.");
                        prepared = prepared with
                        {
                            Drafts = [prepared.Drafts[0] with
                        { Metadata = prepared.Drafts[0].Metadata with { Tags = new Dictionary<string, string>
                        {
                            [RecurringJournalEvidenceGuard.EvidenceTag] = existing.RecurringJournalEvidenceJson!,
                            [RecurringJournalEvidenceGuard.DigestTag] = existing.RecurringJournalEvidenceDigest!
                        } } }]
                        };
                    }
                    var trustedEvidenceDigest = prepared.Drafts[0].Metadata.Tags![RecurringJournalEvidenceGuard.DigestTag];
                    var preparedEvidence = RecurringJournalEvidenceGuard.Deserialize(prepared.Drafts[0].Metadata.Tags![RecurringJournalEvidenceGuard.EvidenceTag])
                        ?? throw new InvalidOperationException("The trusted recurring intake evidence is unavailable.");
                    var hasCalculatedSources = !definition.Evidence.SequenceEqual(preparedEvidence.SourceEvidence);
                    if (existing is not null && (claim.DraftEvidenceDigest is not null || hasCalculatedSources))
                    {
                        if (claim.DraftEvidenceDigest is null || !Sha256Digest.FixedEquals(claim.DraftEvidenceDigest, trustedEvidenceDigest))
                            throw new InvalidOperationException("The existing recurring calculation draft has no matching independent claim pin; restore trusted intake provenance before retrying.");
                    }
                    var admitted = await intake.IntakeDraftsAsync(prepared, ct).ConfigureAwait(false);
                    if (existing is null && hasCalculatedSources)
                    {
                        var saved = await drafts.GetAsync(definition.Scope.FundProfileId, claim.DraftId, ct,
                            definition.Scope.TenantId, definition.Scope.CompanyId).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("The calculated recurring intake did not retain its draft.");
                        if (saved.RecurringJournalEvidenceJson != prepared.Drafts[0].Metadata.Tags![RecurringJournalEvidenceGuard.EvidenceTag]
                            || !Sha256Digest.FixedEquals(saved.RecurringJournalEvidenceDigest, trustedEvidenceDigest)
                            || RecurringJournalEvidenceGuard.Validate(saved) is not null)
                            throw new InvalidOperationException("The saved recurring draft differs from the trusted calculated intake evidence.");
                        claim = await session.PinDraftEvidenceAsync(key, trustedEvidenceDigest, ct).ConfigureAwait(false);
                    }
                    claim = await session.SetOutcomeAsync(key, RecurringOccurrenceState.Drafted, null,
                        period.PeriodId, null, null, now, ct).ConfigureAwait(false);
                    var ready = Result(claim, instant, null);
                    if (admitted.NeedsFixCount > 0 || admitted.Skipped.Any(s => !s.IsReadyDuplicate))
                        ready = ready with
                        {
                            State = AutomatedJournalScheduleStateDto.NeedsInvestigation,
                            Summary = "The retained recurring draft needs operator review or correction; no duplicate was created."
                        };
                    results.Add(ready);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or DbException)
                {
                    claim = await session.SetOutcomeAsync(key, RecurringOccurrenceState.Blocked,
                        ex.Message, claim.PeriodId ?? resolvedPeriodId, claim.LockOwner, claim.ReopenPath, now, ct).ConfigureAwait(false);
                    results.Add(Result(claim, instant, ex.Message));
                }
            }
        }
        return results;
    }

    /// <summary>
    /// A calculation that reads posted balances must not run while the previous occurrence's draft
    /// is still open: its amount is not in the ledger yet, so this occurrence would repeat it.
    /// </summary>
    private async Task RequirePreviousOccurrenceSettledAsync(IRecurringJournalSession session,
        RecurringScheduleDefinition definition, DateOnly previousDate, CancellationToken ct)
    {
        var previousKey = RecurringJournalIdentity.OccurrenceKey(definition.ScheduleId, previousDate);
        var previous = session.Occurrences.SingleOrDefault(item => item.OccurrenceKey == previousKey);
        if (previous is not null && NeededNoDraft(previous))
            return;
        string status;
        // A posted occurrence is marked Blocked once its period closes, so the retained draft's
        // own status decides, not the occurrence's current state.
        if (previous is null || !RecurringJournalSettlement.WasDrafted(previous))
        {
            // Nothing was drafted, so there is nothing to post or reject: name what does release it.
            throw new InvalidOperationException(previous?.State == RecurringOccurrenceState.DefinitionChanged
                ? $"The {previousDate:yyyy-MM-dd} occurrence stopped when its schedule changed. This amount depends on it; restore the earlier schedule version and complete it, or register a new schedule first due on {previousDate:yyyy-MM-dd} and end this one."
                : $"The {previousDate:yyyy-MM-dd} occurrence is {(previous is null ? "not yet processed" : previous.State.ToString())}. This amount depends on what it posts; clear that occurrence's own blocker first.");
        }
        else
        {
            var draft = await drafts.GetAsync(definition.Scope.FundProfileId, previous.DraftId, ct,
                definition.Scope.TenantId, definition.Scope.CompanyId).ConfigureAwait(false);
            if (draft is not null)
            {
                var all = !RecurringJournalSettlement.IsCorrected(draft) ? [] : await drafts.ListAsync(definition.Scope.FundProfileId, definition.Scope.LedgerBookId, ct,
                    definition.Scope.TenantId, definition.Scope.CompanyId).ConfigureAwait(false);
                if (RecurringJournalSettlement.IsSettled(draft, all))
                    return;
                if (RecurringJournalSettlement.IsCorrected(draft))
                    throw new InvalidOperationException(
                        $"The {previousDate:yyyy-MM-dd} occurrence was reversed or rebooked and its correction journal is not posted yet. This amount depends on it; post the correction first.");
            }
            status = draft is null ? "missing its retained draft" : $"a draft in status {draft.Status}";
        }

        throw new InvalidOperationException(
            $"The {previousDate:yyyy-MM-dd} occurrence is {status}. This amount depends on what it posts; post or reject it first.");
    }

    /// <summary>
    /// Performance fees of one book are cumulative across its schedules, such as a monthly accrual and
    /// a year-end crystallization. An occurrence waits while another schedule's draft up to its date is
    /// open, because both would book the same fee, and while an earlier crystallization is unsettled,
    /// because it decides the mark. Occurrences wait only for the same or an earlier date, and on the
    /// same date only for a draft that exists, so two schedules never wait for each other.
    /// </summary>
    private async Task RequireOtherPerformanceFeesSettledAsync(IRecurringJournalSession session,
        RecurringScheduleDefinition definition, DateOnly date, CancellationToken ct)
    {
        foreach (var other in session.CurrentSchedules.Where(item => !Same(item.ScheduleId, definition.ScheduleId)
                     && FundFeeScheduleService.SameBook(item.Scope, definition.Scope) && IsPerformanceFee(session.GetCurrentTemplate(item.Schedule.TemplateId))))
        {
            var schedule = other.Schedule.ToSchedule();
            for (var index = 0; ; index++)
            {
                var due = schedule.EffectiveDateFor(index);
                if (due > date || (schedule.EndsOn is { } end && due > end))
                    break;
                var key = RecurringJournalIdentity.OccurrenceKey(other.ScheduleId, due);
                var record = session.Occurrences.SingleOrDefault(item => item.OccurrenceKey == key);
                // A changed definition stops its unposted draft from posting, so nothing is pending on it.
                if (record is not null && (NeededNoDraft(record) || record.State == RecurringOccurrenceState.DefinitionChanged))
                    continue;
                if (record is null || !RecurringJournalSettlement.WasDrafted(record))
                {
                    if (due < date && IsCrystallizing(other.Schedule))
                        throw new InvalidOperationException(
                            $"Performance fee schedule '{other.ScheduleId}' crystallizes on {due:yyyy-MM-dd} and that occurrence is {(record is null ? "not yet processed" : record.State.ToString())}. It decides the high-water mark for this amount; clear that occurrence's own blocker first, or end that schedule.");
                    continue;
                }
                var draft = await drafts.GetAsync(other.Scope.FundProfileId, record.DraftId, ct,
                    other.Scope.TenantId, other.Scope.CompanyId).ConfigureAwait(false);
                if (draft?.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked or ManualJournalEntryStatusDto.Rejected)
                    continue;
                if (draft?.Status is ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked
                    && RecurringJournalSettlement.CorrectionIsPosted(draft, await drafts.ListAsync(other.Scope.FundProfileId, other.Scope.LedgerBookId, ct,
                        other.Scope.TenantId, other.Scope.CompanyId).ConfigureAwait(false)))
                    continue;
                throw new InvalidOperationException(
                    $"Performance fee schedule '{other.ScheduleId}' has a journal for {due:yyyy-MM-dd} that is {(draft is null ? "missing its retained draft" : $"in status {draft.Status}")}. Both schedules accrue the same fee; post or reject that journal, or post its correction, first.");
            }
        }
    }

    /// <summary>Earlier crystallizing occurrences of the book, under any schedule version, that completed without a journal.</summary>
    private static DateOnly[] SettledCrystallizations(IRecurringJournalSession session, RecurringJournalScope scope, DateOnly before)
        => session.Occurrences.Where(item => item.EffectiveDate < before && NeededNoDraft(item) && FundFeeScheduleService.SameBook(item.ScheduleDefinition.Scope, scope)
                && IsPerformanceFee(item.TemplateDefinition) && IsCrystallizing(item.ScheduleDefinition.Schedule))
            .Select(static item => item.EffectiveDate).Distinct().Order().ToArray();

    /// <summary>
    /// The occurrence completed with nothing to post. A later schedule version relabels every retained
    /// occurrence as changed, so its history decides, not only its current state.
    /// </summary>
    private static bool NeededNoDraft(RecurringOccurrenceRecord record)
        => record.State == RecurringOccurrenceState.NoDraftRequired
            || record.State == RecurringOccurrenceState.DefinitionChanged && !RecurringJournalSettlement.WasDrafted(record)
                && record.History.LastOrDefault(static item => item.State != RecurringOccurrenceState.DefinitionChanged)?.State == RecurringOccurrenceState.NoDraftRequired;

    private static bool IsPerformanceFee(RecurringTemplateDefinition template)
        => Same(template.Template.Calculation?.Kind, PerformanceFeeAccrualCalculation.CalculationKind);

    private static bool IsCrystallizing(RecurringJournalScheduleSnapshot schedule) => schedule.Parameters.GetValueOrDefault("crystallize") == 1m;

    /// <summary>
    /// A fee schedule that continues an ended one reads what the ended one posted, exactly as its own later runs do.
    /// </summary>
    private async Task RequireEarlierFeeScheduleSettledAsync(IRecurringJournalSession session,
        RecurringScheduleDefinition definition, JournalTemplateCalculation calculation, DateOnly date, CancellationToken ct)
    {
        if (calculation.Kind is not (ManagementFeeAccrualCalculation.CalculationKind or PerformanceFeeAccrualCalculation.CalculationKind))
            return;
        foreach (var earlier in session.CurrentSchedules.Where(other => !Same(other.ScheduleId, definition.ScheduleId)
                     && FundFeeScheduleService.SameBook(other.Scope, definition.Scope)
                     && session.GetCurrentTemplate(other.Schedule.TemplateId).Template.Calculation?.Kind == calculation.Kind))
        {
            if (FundFeeScheduleService.LastRunBefore(earlier.Schedule.ToSchedule(), session.LastRunLimit(earlier), date) is { } last)
                await RequirePreviousOccurrenceSettledAsync(session, earlier, last, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<FundFeeAmount> CalculateAsync(RecurringJournalScope scope, RecurringJournalSchedule schedule,
        JournalTemplateCalculation calculation, IReadOnlyList<JournalEvidenceReference> evidence, DateOnly effectiveDate,
        DateOnly windowStart, string periodId, CancellationToken ct)
    {
        var outcome = await CalculateAsync(calculation, new RecurringJournalCalculationContext(scope, schedule.ScheduleId, effectiveDate,
            windowStart, new DateTimeOffset(effectiveDate.ToDateTime(schedule.PostingTime), TimeSpan.Zero), periodId,
            schedule.Parameters, calculation.Inputs, evidence), ct).ConfigureAwait(false);
        return outcome.Draft is { } draft
            ? new(draft.TotalDebits, draft.Lines.Any(static line => line.account.AccountType == LedgerAccountType.Liability && line.debit > 0m), outcome.Summary)
            : new(0m, false, outcome.Summary);
    }

    /// <inheritdoc />
    public async Task<string?> FindMonthlyFeeScheduleAsync(RecurringJournalScope scope, CancellationToken ct)
        => monthlySchedules is null ? null
            : (await monthlySchedules.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(item => item.IsEnabled
                && item.Kind == AutomatedJournalScheduleKind.FeeAccrual && item.LedgerBookId == scope.LedgerBookId
                && Same(item.TenantId, scope.TenantId) && Same(item.CompanyId, scope.CompanyId))?.ScheduleId;

    // Both calculations recognize bond coupon income. The governed lot-level calculation is
    // blocked while the same ledger scope still schedules the bridge accrual, so adopting it
    // cannot book the same coupon twice; the existing accrual schedules are left as they run.
    private static void RequireSingleCouponIncomeMethod(IRecurringJournalSession session,
        RecurringScheduleDefinition definition, JournalTemplateCalculation calculation, DateOnly date)
    {
        if (!string.Equals(calculation.Kind, BondCouponIncomeCalculation.CalculationKind, StringComparison.OrdinalIgnoreCase))
            return;
        var conflicting = session.CurrentSchedules.FirstOrDefault(other =>
            !Same(other.ScheduleId, definition.ScheduleId)
            && other.Scope == definition.Scope
            && (other.Schedule.EndsOn is null || other.Schedule.EndsOn >= date)
            && string.Equals(session.GetCurrentTemplate(other.Schedule.TemplateId).Template.Calculation?.Kind,
                FixedIncomeAccrualCalculation.CalculationKind, StringComparison.OrdinalIgnoreCase));
        if (conflicting is not null)
            throw new InvalidOperationException(
                $"Schedule '{conflicting.ScheduleId}' already accrues fixed-income coupon income in this ledger book. " +
                "End it before scheduling governed bond coupon income, so the same coupon is not recognized twice.");
    }

    private async Task<RecurringJournalCalculationResult> CalculateAsync(JournalTemplateCalculation calculation,
        RecurringOccurrenceRecord claim, RecurringJournalPeriodState period, DateOnly? windowStart,
        FixedAssetDepreciationHistory? depreciationHistory, IReadOnlyList<DateOnly> settledCrystallizations, CancellationToken ct)
    {
        var definition = claim.ScheduleDefinition;
        var schedule = definition.Schedule.ToSchedule();
        return await CalculateAsync(calculation, new RecurringJournalCalculationContext(definition.Scope, definition.ScheduleId, claim.EffectiveDate,
            windowStart, new DateTimeOffset(claim.EffectiveDate.ToDateTime(schedule.PostingTime), TimeSpan.Zero),
            period.PeriodId, schedule.Parameters, calculation.Inputs, definition.Evidence)
        { DepreciationHistory = depreciationHistory, SettledCrystallizations = settledCrystallizations }, ct).ConfigureAwait(false);
    }

    private async Task<RecurringJournalCalculationResult> CalculateAsync(JournalTemplateCalculation calculation,
        RecurringJournalCalculationContext context, CancellationToken ct)
    {
        if (!_calculations.TryGetValue(calculation.Kind, out var implementation))
            throw new InvalidOperationException($"No posting calculation '{calculation.Kind}' is registered on this host.");
        RecurringJournalCalculationResult outcome;
        try
        {
            outcome = await implementation.CalculateAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LedgerValidationException or NotSupportedException or FormatException or OverflowException
                                       or JsonException)
        {
            // Input and domain failures block this occurrence with their reason; they never stop
            // the remaining schedules from running.
            throw new InvalidOperationException($"Posting calculation '{calculation.Kind}' could not complete: {ex.Message}", ex);
        }
        if (outcome.Draft is { } draft && (draft.Lines.Count == 0 || !draft.IsBalanced || draft.TotalDebits <= 0m))
            throw new InvalidOperationException($"Posting calculation '{calculation.Kind}' produced an empty or unbalanced journal.");
        return outcome;
    }

    private static AutomatedJournalPreparedDraftIntakeRequest BuildIntake(
        RecurringOccurrenceRecord claim, RecurringJournalPeriodState period,
        AutomatedJournalDraft? calculated, ManualJournalEntryDraftDto? existing)
    {
        var definition = claim.ScheduleDefinition;
        var scope = definition.Scope;
        var schedule = definition.Schedule.ToSchedule();
        var instant = new DateTimeOffset(claim.EffectiveDate.ToDateTime(schedule.PostingTime), TimeSpan.Zero);
        // Calculations may retain additional immutable inputs, such as a cash-flow receipt.
        // Freeze those references in the same recurring provenance document as the schedule's
        // source evidence so they survive intake, restart, review and posting.
        var sourceEvidence = definition.Evidence.Concat((calculated?.Metadata.EvidenceReferences ?? [])
            .Where(reference => !definition.Evidence.Contains(reference)).Distinct()).ToArray();
        var evidence = new RecurringJournalEvidence(claim.OccurrenceKey, claim.DraftId,
            definition.ScheduleId, definition.Version, claim.TemplateDefinition.TemplateId, claim.TemplateDefinition.Version,
            RecurringJournalIdentity.SerializeSchedule(definition), RecurringJournalIdentity.SerializeTemplate(claim.TemplateDefinition),
            scope.FundProfileId, scope.LedgerBookId, scope.EntityId, scope.TenantId, scope.CompanyId,
            scope.Currency, claim.EffectiveDate, period.PeriodId, period.Version, sourceEvidence)
        {
            EconomicObligationDigest = claim.EconomicObligationKeys is { } keys
                ? RecurringJournalIdentity.EconomicObligationDigest(keys) : null
        };
        var json = RecurringJournalEvidenceGuard.Serialize(evidence);
        var key = $"recurring|{claim.OccurrenceKey}";
        var recurringTags = new Dictionary<string, string>
        {
            [RecurringJournalEvidenceGuard.EvidenceTag] = json,
            [RecurringJournalEvidenceGuard.DigestTag] = Sha256Digest.ComputeUtf8(json)
        };
        var metadata = new JournalEntryMetadata(ActivityType: "RecurringJournal", LedgerBook: schedule.LedgerKey.LedgerBook,
            EffectiveDate: claim.EffectiveDate, IdempotencyKey: key, EvidenceReferences: sourceEvidence,
            Tags: recurringTags);
        if (claim.TemplateDefinition.Template.Calculation is { } calculation)
        {
            // A calculated draft keeps its own accounts, activity and fund-event identity, but its
            // occurrence identity, dates and source evidence are always the retained claim's.
            var description = calculated?.Description ?? existing?.Memo ?? schedule.Description ?? claim.TemplateDefinition.Template.Name;
            var tags = new Dictionary<string, string>(calculated?.Metadata.Tags ?? new Dictionary<string, string>())
            {
                ["recurring.calculation"] = calculation.Kind
            };
            foreach (var (tag, value) in recurringTags)
                tags[tag] = value;
            var calculatedMetadata = (calculated?.Metadata ?? metadata) with
            {
                LedgerBook = schedule.LedgerKey.LedgerBook,
                EffectiveDate = claim.EffectiveDate,
                IdempotencyKey = key,
                EvidenceReferences = sourceEvidence,
                Tags = tags
            };
            var calculatedEvent = (calculated?.Event ?? new AutomatedJournalEvent(AutomatedJournalEventKind.RecurringTemplate,
                "RECURRING", existing?.TotalDebits ?? 0m, instant)) with
            {
                Timestamp = instant,
                Description = description,
                SourceEventId = claim.OccurrenceKey,
                EffectiveDate = claim.EffectiveDate,
                IdempotencyKey = key,
                EvidenceReferences = sourceEvidence
            };
            return new(scope.FundProfileId, scope.Currency,
                // The schedule's dimensions fill whatever the calculation left unset on a line.
                [new AutomatedJournalDraft(calculatedEvent, description,
                    (calculated?.Lines ?? []).Select(line => (line.account, line.debit, line.credit, WithScheduleDimensions(line.dimensions, schedule.Dimensions))).ToArray(),
                    calculatedMetadata.Normalize()) { LineMemos = calculated?.LineMemos }],
                definition.RegisteredBy, scope.LedgerBookId, period.PeriodId, scope.EntityId, scope.TenantId,
                scope.CompanyId, RecurringJournalEntryId: claim.DraftId);
        }
        var instance = claim.TemplateDefinition.Template.Instantiate(new JournalTemplateInstantiation(instant,
            schedule.Parameters, schedule.Dimensions, metadata, schedule.Description));
        var journalEvent = new AutomatedJournalEvent(AutomatedJournalEventKind.RecurringTemplate, "RECURRING",
            instance.Lines.Sum(l => l.debit), instant, Description: instance.Description,
            SourceEventId: claim.OccurrenceKey, EffectiveDate: claim.EffectiveDate, IdempotencyKey: key,
            EvidenceReferences: definition.Evidence);
        return new(scope.FundProfileId, scope.Currency,
            [new AutomatedJournalDraft(journalEvent, instance.Description, instance.Lines, instance.Metadata)
                { LineMemos = instance.LineMemos }],
            definition.RegisteredBy, scope.LedgerBookId, period.PeriodId, scope.EntityId, scope.TenantId,
            scope.CompanyId, RecurringJournalEntryId: claim.DraftId);
    }

    public async Task<RecurringJournalQueueDto> GetQueueAsync(string fundProfileId, Guid ledgerBookId,
        string entityId, CancellationToken ct = default, string? tenantId = null, string? companyId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        await using var session = await store.OpenSessionAsync(ct).ConfigureAwait(false);
        var rows = new List<RecurringJournalOccurrenceDto>();
        IReadOnlyList<ManualJournalEntryDraftDto>? allDrafts = null;
        foreach (var item in session.Occurrences.Where(o => Same(o.ScheduleDefinition.Scope.FundProfileId, fundProfileId) &&
                     o.ScheduleDefinition.Scope.LedgerBookId == ledgerBookId && Same(o.ScheduleDefinition.Scope.EntityId, entityId) &&
                     Same(o.ScheduleDefinition.Scope.TenantId, tenantId) && Same(o.ScheduleDefinition.Scope.CompanyId, companyId)))
        {
            var draft = await drafts.GetAsync(fundProfileId, item.DraftId, ct, tenantId, companyId).ConfigureAwait(false);
            var reasons = new List<string>();
            if (item.Reason is not null)
                reasons.Add(item.Reason);
            if (draft is null && item.History.Any(h => h.State == RecurringOccurrenceState.Drafted))
                reasons.Add("Retained draft state is unavailable; restore it before continuing.");
            // A reversed or rebooked occurrence is settled only once its correction is posted.
            if (draft?.Status is ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked)
            {
                allDrafts ??= await drafts.ListAsync(fundProfileId, ledgerBookId, ct, tenantId, companyId).ConfigureAwait(false);
                if (!RecurringJournalSettlement.CorrectionIsPosted(draft, allDrafts))
                    reasons.Add("This occurrence's journal was reversed or rebooked and the correction journal is not posted yet.");
            }
            rows.Add(new(item.OccurrenceKey, item.ScheduleDefinition.ScheduleId, item.ScheduleDefinition.Version,
                item.TemplateDefinition.TemplateId, item.TemplateDefinition.Version, item.EffectiveDate,
                fundProfileId, ledgerBookId, entityId, item.PeriodId,
                reasons.Count > 0 && item.State == RecurringOccurrenceState.Drafted ? "Blocked" : item.State.ToString(),
                draft?.JournalEntryId, draft?.Status.ToString(), reasons,
                item.ScheduleDefinition.Evidence.Select(e => e.Uri).ToArray(), item.LockOwner, item.ReopenPath));
        }
        return new(fundProfileId, ledgerBookId, entityId, rows.OrderByDescending(r => r.EffectiveDate).ToArray());
    }

    private static LedgerLineDimensionSet? WithScheduleDimensions(LedgerLineDimensionSet? line, LedgerLineDimensionSet? schedule)
    {
        if (line is null || schedule is null)
            return line ?? schedule;
        var external = new Dictionary<string, string>(schedule.ExternalGlDimensions, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in line.ExternalGlDimensions)
            external[key] = value;
        return line with
        {
            FundId = line.FundId ?? schedule.FundId,
            EntityId = line.EntityId ?? schedule.EntityId,
            SleeveId = line.SleeveId ?? schedule.SleeveId,
            StrategyId = line.StrategyId ?? schedule.StrategyId,
            InvestorId = line.InvestorId ?? schedule.InvestorId,
            CapitalAccountId = line.CapitalAccountId ?? schedule.CapitalAccountId,
            InstrumentId = line.InstrumentId ?? schedule.InstrumentId,
            TaxLotId = line.TaxLotId ?? schedule.TaxLotId,
            CostCenterId = line.CostCenterId ?? schedule.CostCenterId,
            CounterpartyId = line.CounterpartyId ?? schedule.CounterpartyId,
            ExternalGlDimensions = external,
            OrganizationId = line.OrganizationId ?? schedule.OrganizationId,
            PortfolioId = line.PortfolioId ?? schedule.PortfolioId,
            BookId = line.BookId ?? schedule.BookId,
            AccountId = line.AccountId ?? schedule.AccountId,
            CustomerId = line.CustomerId ?? schedule.CustomerId,
            VendorId = line.VendorId ?? schedule.VendorId,
            ProjectId = line.ProjectId ?? schedule.ProjectId,
            PositionId = line.PositionId ?? schedule.PositionId,
            AccountingArrangementId = line.AccountingArrangementId is not null || line.AccountingArrangementRevisionId is not null
                ? line.AccountingArrangementId : schedule.AccountingArrangementId,
            AccountingArrangementRevisionId = line.AccountingArrangementId is not null || line.AccountingArrangementRevisionId is not null
                ? line.AccountingArrangementRevisionId : schedule.AccountingArrangementRevisionId,
            ChartAccountNodeId = line.ChartAccountNodeId is not null || line.AccountBindingRevisionId is not null
                ? line.ChartAccountNodeId : schedule.ChartAccountNodeId,
            AccountBindingRevisionId = line.ChartAccountNodeId is not null || line.AccountBindingRevisionId is not null
                ? line.AccountBindingRevisionId : schedule.AccountBindingRevisionId,
            IntercompanyTransactionId = line.IntercompanyTransactionId ?? schedule.IntercompanyTransactionId,
            IntercompanyAgreementId = line.IntercompanyAgreementId.HasValue || line.IntercompanyAgreementVersion.HasValue
                ? line.IntercompanyAgreementId : schedule.IntercompanyAgreementId,
            IntercompanyAgreementVersion = line.IntercompanyAgreementId.HasValue || line.IntercompanyAgreementVersion.HasValue
                ? line.IntercompanyAgreementVersion : schedule.IntercompanyAgreementVersion
        };
    }

    private static AutomatedJournalScheduledRunResult Result(RecurringOccurrenceRecord claim, DateTimeOffset instant, string? reason)
        => claim.State == RecurringOccurrenceState.NoDraftRequired
            ? new(claim.ScheduleDefinition.ScheduleId, claim.OccurrenceKey, instant, AutomatedJournalScheduleStateDto.NoDraftRequired,
                claim.Reason ?? "The calculation produced nothing to post for this occurrence.", [], [])
            : new(claim.ScheduleDefinition.ScheduleId, claim.OccurrenceKey, instant,
                claim.State == RecurringOccurrenceState.Drafted ? AutomatedJournalScheduleStateDto.DraftReady : AutomatedJournalScheduleStateDto.Blocked,
                reason ?? "Recurring occurrence retained in the journal queue for human approval.",
                claim.State == RecurringOccurrenceState.Drafted ? [claim.DraftId] : [], reason is null ? [] : [reason]);
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
