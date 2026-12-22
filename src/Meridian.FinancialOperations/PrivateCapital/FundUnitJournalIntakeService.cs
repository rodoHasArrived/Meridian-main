using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <summary>The ledger capital account that holds an investor's interest; the unit register does not record one.</summary>
public sealed record FundUnitCapitalAccount(string InvestorId, string CapitalAccountId);

/// <param name="CapitalAccounts">Needed for each investor whose account no posted journal of this class names yet.</param>
/// <param name="EvidenceLinks">Retained documents behind the activity, in addition to those it was proposed with.</param>
public sealed record PrepareFundUnitJournalsRequest(string PeriodId, IReadOnlyList<FundUnitCapitalAccount>? CapitalAccounts = null, IReadOnlyList<string>? EvidenceLinks = null);

/// <param name="PaymentReference">Bank reference of the payment. The same reference for the same obligation is the same payment.</param>
/// <param name="EvidenceLinks">Retained bank evidence that the payment was made.</param>
public sealed record PrepareFundUnitPaymentRequest(
    Guid ActivityId, string FundEventId, string InvestorId, decimal Amount, DateOnly PaymentDate, string PaymentReference,
    string PeriodId, IReadOnlyList<string> EvidenceLinks, string? CapitalAccountId = null);

/// <param name="AlreadyPrepared">The draft existed before this request and was left as it was.</param>
/// <param name="Issues">What stops the draft from being submitted, such as an account missing from the chart.</param>
public sealed record FundUnitJournalDraftSummary(
    Guid JournalEntryId, string FundEventId, string InvestorId, decimal Amount, ManualJournalEntryStatusDto Status, bool AlreadyPrepared, IReadOnlyList<string> Issues);

public sealed record FundUnitJournalIntakeResult(string ShareClassId, IReadOnlyList<FundUnitJournalDraftSummary> Drafts);

/// <summary>
/// Saves prepared journals to the journal queue and returns the identities of those it created. A
/// journal whose idempotency key is already queued is left as it is.
/// </summary>
public delegate Task<IReadOnlySet<Guid>> AdmitCapitalJournalDrafts(PrivateCapitalScopeDto scope, IReadOnlyList<AutomatedJournalDraft> drafts,
    string periodId, AccountingBasisKindDto accountingBasis, string actor, CancellationToken ct);

/// <summary>
/// Turns what the unit register approved, and the payments that settle it, into journal drafts. A
/// draft changes no balance: it follows the ordinary submit, independent approval and post steps, and
/// is checked against the register again at each of them.
/// </summary>
public sealed class FundUnitJournalIntakeService(
    FundUnitRegisterService register, AdmitCapitalJournalDrafts admit, IManualJournalEntryDraftStore drafts, TimeProvider? timeProvider = null)
{
    // Two payments prepared together must see each other before either is counted as owed.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Prepares one draft for each investor the activity affects. All are prepared or none.</summary>
    /// <exception cref="InvalidOperationException">The activity is not in effect, or its capital is already posted or drafted elsewhere.</exception>
    public async Task<FundUnitJournalIntakeResult> PrepareAsync(PrivateCapitalScopeDto scope, string shareClassId, Guid activityId,
        PrepareFundUnitJournalsRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tie = await register.TieOutAsync(scope, shareClassId, ct).ConfigureAwait(false);
            var rows = tie.Rows.Where(row => row.ActivityId == activityId).ToArray();
            if (rows.Length == 0)
                throw new InvalidOperationException("Only an approved activity that is still in effect and moves capital has journals to prepare.");
            var activity = (await register.GetAsync(scope, shareClassId, DateOnly.MaxValue, ct: ct).ConfigureAwait(false)).Activities.Single(item => item.ActivityId == activityId);
            var links = Links(activity.Dealing?.Input.EvidenceLinks ?? activity.Distribution?.Input.EvidenceLinks, request.EvidenceLinks);
            var supplied = Accounts(request.CapitalAccounts);
            var queue = await QueueAsync(tie.Scope, ct).ConfigureAwait(false);
            var problems = new List<string>();
            var prepared = new List<AutomatedJournalDraft>();
            foreach (var item in FundUnitCapitalJournals.EventsOf(tie.ShareClassId, activity))
            {
                var row = rows.Single(candidate => Same(candidate.FundEventId, item.FundEventId) && Same(candidate.InvestorId, item.InvestorId));
                var attempt = queue.Count(draft => IsReversed(draft) && Matches(draft, item, item.Kind.ToString()));
                var key = FundUnitCapitalJournals.CapitalKey(item, attempt);
                if (row.JournalEntryIds.Count > 0 && !queue.Any(draft => IsKey(draft, key)))
                    problems.Add($"Capital for '{item.FundEventId}' is already posted by another journal. Reverse that journal first if it is wrong.");
                else if (queue.FirstOrDefault(draft => IsOpen(draft) && !IsKey(draft, key) && Matches(draft, item, item.Kind.ToString())) is { } other)
                    problems.Add($"Journal draft {other.JournalEntryId:D} already covers '{item.FundEventId}' for {item.InvestorId}. Reject it before preparing another.");
                else if (AccountFor(tie, item.InvestorId, supplied, problems) is { } account)
                    prepared.Add(FundUnitCapitalJournals.BuildCapitalDraft(tie.Scope, item, account, request.PeriodId, activity.DecidedAt ?? activity.ProposedAt,
                        Evidence(links, item.FundEventId, actor), attempt));
            }
            if (problems.Count > 0)
                throw new InvalidOperationException("Nothing was prepared. " + string.Join(" ", problems.Distinct(StringComparer.Ordinal)));
            return await AdmitAsync(tie, prepared, request.PeriodId, actor, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Prepares the journal for a payment already made. It is refused when it is more than what is
    /// owed after posted payments and payments still waiting in the journal queue.
    /// </summary>
    public async Task<FundUnitJournalIntakeResult> PreparePaymentAsync(PrivateCapitalScopeDto scope, string shareClassId,
        PrepareFundUnitPaymentRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reference = request.PaymentReference?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > 200 || reference.Any(char.IsControl))
            throw new ArgumentException("A payment reference of at most 200 characters is required.", nameof(request));
        if (request.PaymentDate == default || request.PaymentDate > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(1))
            throw new ArgumentException("A payment needs the date it was made, which is not in the future.", nameof(request));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tie = await register.TieOutAsync(scope, shareClassId, ct).ConfigureAwait(false);
            if (request.Amount <= 0m || LedgerCurrencyRounding.RoundCurrency(request.Amount, tie.Scope.Currency) != request.Amount)
                throw new ArgumentException($"A payment needs a positive {tie.Scope.Currency} amount at currency precision.", nameof(request));
            var row = tie.Rows.SingleOrDefault(item => item.ActivityId == request.ActivityId && item.RegisterAmount < 0m
                    && Same(item.FundEventId, request.FundEventId) && Same(item.InvestorId, request.InvestorId))
                ?? throw new InvalidOperationException("The register owes this investor nothing under that dealing or distribution.");
            if (row.Status != FundUnitLedgerTieStatus.Matched)
                throw new InvalidOperationException("Post the payable correctly before recording its payment. " + row.Issue);
            if (request.PaymentDate < row.DealingDate)
                throw new ArgumentException($"The payment cannot precede the obligation, dated {row.DealingDate:yyyy-MM-dd}.", nameof(request));

            var item = new FundUnitCapitalEvent(row.ActivityId!.Value, tie.ShareClassId, row.Kind!.Value, row.FundEventId, row.InvestorId!,
                row.DealingDate!.Value, row.RegisterAmount!.Value, row.PaymentDate);
            var queue = await QueueAsync(tie.Scope, ct).ConfigureAwait(false);
            var attempt = queue.Count(draft => IsReversed(draft) && Matches(draft, item, FundUnitCapitalJournals.PaymentTypeOf(item.Kind))
                && Same(draft.TreasuryContext?.SettlementReference, reference));
            var key = FundUnitCapitalJournals.PaymentKey(item, reference, attempt);
            var same = queue.FirstOrDefault(draft => IsKey(draft, key));
            if (same is not null && (same.TotalDebits != request.Amount || same.AccountingDate != request.PaymentDate))
                throw new InvalidOperationException($"Payment '{reference}' is already recorded in draft {same.JournalEntryId:D} with a different amount or date.");
            if (same is null)
            {
                var waiting = queue.Where(draft => IsOpen(draft) && Matches(draft, item, FundUnitCapitalJournals.PaymentTypeOf(item.Kind))).Sum(static draft => draft.TotalDebits);
                if (request.Amount > row.Outstanding - waiting)
                    throw new InvalidOperationException($"This payment is more than is owed: {row.Outstanding} {tie.Scope.Currency} is unpaid and {waiting} is already waiting in the journal queue.");
            }
            var problems = new List<string>();
            var account = AccountFor(tie, item.InvestorId, request.CapitalAccountId is { Length: > 0 } id ? Accounts([new(item.InvestorId, id)]) : [], problems)
                ?? throw new InvalidOperationException(string.Join(" ", problems));
            var draft = FundUnitCapitalJournals.BuildPaymentDraft(tie.Scope, item, account, request.Amount, request.PaymentDate, reference, request.PeriodId,
                _time.GetUtcNow(), Evidence(Links(request.EvidenceLinks), item.FundEventId, actor), attempt);
            return await AdmitAsync(tie, [draft], request.PeriodId, actor, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<FundUnitJournalIntakeResult> AdmitAsync(FundUnitLedgerTieOut tie, IReadOnlyList<AutomatedJournalDraft> prepared, string periodId, string actor, CancellationToken ct)
    {
        var scope = tie.Scope;
        var created = await admit(scope, prepared, periodId, await register.GetAccountingBasisAsync(scope, ct).ConfigureAwait(false), actor, ct).ConfigureAwait(false);
        var queue = await QueueAsync(scope, ct).ConfigureAwait(false);
        return new(tie.ShareClassId, prepared.Select(draft =>
        {
            var saved = queue.Single(item => IsKey(item, draft.Metadata.IdempotencyKey!));
            return new FundUnitJournalDraftSummary(saved.JournalEntryId, draft.Metadata.FundEventId!, draft.Metadata.InvestorId!, saved.TotalDebits, saved.Status,
                !created.Contains(saved.JournalEntryId), saved.ValidationIssues.Where(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical)
                    .Select(static issue => issue.Message).Distinct(StringComparer.Ordinal).ToArray());
        }).ToArray());
    }

    private Task<IReadOnlyList<ManualJournalEntryDraftDto>> QueueAsync(PrivateCapitalScopeDto scope, CancellationToken ct) =>
        drafts.ListAsync(scope.FundProfileId, scope.LedgerBookId, ct, scope.TenantId, scope.CompanyId);

    // One investor's interest in a class has one capital account; a second would split it silently.
    private static string? AccountFor(FundUnitLedgerTieOut tie, string investorId, IReadOnlyDictionary<string, string> supplied, List<string> problems)
    {
        var posted = tie.Rows.Where(row => row.RegisterAmount is not null && Same(row.InvestorId, investorId)).Select(static row => row.CapitalAccountId)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        supplied.TryGetValue(investorId, out var chosen);
        if (posted.Length > 1 || posted.Length == 1 && chosen is not null && !Same(posted[0], chosen))
        {
            problems.Add($"Posted capital for {investorId} uses account {string.Join(" and ", posted)}; use that account.");
            return null;
        }
        if (posted.Length == 0 && chosen is null)
            problems.Add($"Name the capital account of {investorId}.");
        return posted.FirstOrDefault() ?? chosen;
    }

    private static Dictionary<string, string> Accounts(IReadOnlyList<FundUnitCapitalAccount>? accounts)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in accounts ?? [])
            if (item is null || !result.TryAdd(PrivateCapitalAuthorityRules.Id(item.InvestorId, "investor identifier"), PrivateCapitalAuthorityRules.Id(item.CapitalAccountId, "capital account identifier")))
                throw new ArgumentException("Name each investor's capital account once.", nameof(accounts));
        return result;
    }

    private static string[] Links(params IReadOnlyList<string>?[] sources)
    {
        var links = sources.SelectMany(static source => source ?? []).Where(static link => !string.IsNullOrWhiteSpace(link)).Select(static link => link.Trim())
            .Distinct(StringComparer.Ordinal).ToArray();
        return links.Length > 0 ? links : throw new ArgumentException("Retained source evidence is required for a capital journal.", nameof(sources));
    }

    private JournalEvidenceReference[] Evidence(IReadOnlyList<string> links, string subject, string actor) =>
        links.Select((link, index) => new JournalEvidenceReference($"unit-register:{subject}:{index + 1}", link, "capital-activity", "fund-unit-register",
            _time.GetUtcNow(), actor, SubjectId: subject)).ToArray();

    private static bool IsOpen(ManualJournalEntryDraftDto draft) => draft.ReversalOfJournalEntryId is null && draft.Status is ManualJournalEntryStatusDto.Draft
        or ManualJournalEntryStatusDto.NeedsFix or ManualJournalEntryStatusDto.Submitted or ManualJournalEntryStatusDto.Approved;
    private static bool IsReversed(ManualJournalEntryDraftDto draft) => draft.Status == ManualJournalEntryStatusDto.Reversed;
    private static bool Matches(ManualJournalEntryDraftDto draft, FundUnitCapitalEvent item, string type) => draft.TreasuryContext is { } context
        && Same(context.FundEventId, item.FundEventId) && Same(context.FundEventType, type) && Same(context.InvestorId, item.InvestorId);
    private static bool IsKey(ManualJournalEntryDraftDto draft, string key) => Same(draft.TreasuryContext?.IdempotencyKey, key);
    private static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
