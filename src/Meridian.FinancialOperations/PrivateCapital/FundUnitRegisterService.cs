using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <summary>
/// The retained unit register of a share class in one ledger book: opening, dealing, distributing,
/// correcting and stating it. The register is the authority for units. It posts no journal and
/// moves no cash; <see cref="TieOutAsync"/> compares it with what the ledger has posted.
/// </summary>
/// <remarks>
/// Events are appended to the tenant and company partition of <see cref="IPrivateCapitalRecordStore"/>,
/// which serializes writers. Each one carries the digest of the event before it, so an altered
/// event, or one missing from the middle of the history, is refused on the next read. A command identity is applied once: repeating it
/// returns the register as it stands, and reusing it for different input is refused.
/// </remarks>
public sealed class FundUnitRegisterService(
    IPrivateCapitalRecordStore store, ILedgerJournalStore? journals = null, TimeProvider? timeProvider = null)
{
    internal const string RecordKind = "fund-unit-register-event";
    private const int MaximumTextLength = 1_000;
    private const int MaximumLines = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<FundUnitRegisterSummary>> ListAsync(PrivateCapitalScopeDto scope, CancellationToken ct = default)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var records = await store.ReadAsync(Partition(scope), ct).ConfigureAwait(false);
        return Decode(records).Where(item => item.Event.Scope == scope).GroupBy(static item => item.Event.ShareClassId, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group =>
            {
                FundUnitRegisterState state;
                try
                {
                    state = FundUnitRegisterState.Fold(Verify(group));
                }
                catch (InvalidDataException)
                {
                    // One damaged class must not hide the others in the book.
                    return new FundUnitRegisterSummary(group.Key, group.Key, false, 0, null, null, null, 0, 0);
                }
                var view = state.View(DateOnly.MaxValue);
                return new FundUnitRegisterSummary(state.ShareClassId, state.Terms.DisplayName, true, state.Revision, view.UnitsOutstanding,
                    view.LastStrikeDate, view.LastStrikeNavPerUnit, view.Activities.Count(static item => item.Status == FundUnitActivityStatus.Proposed),
                    view.Activities.Count(static item => item.Review is not null));
            }).ToArray();
    }

    /// <summary>
    /// The register at the close of <paramref name="asOf"/>. With <paramref name="knownAt"/>, only
    /// events recorded by then are used, which reproduces what an operator would have read at that time.
    /// </summary>
    public async Task<FundUnitRegisterView> GetAsync(PrivateCapitalScopeDto scope, string shareClassId, DateOnly? asOf = null,
        DateTimeOffset? knownAt = null, CancellationToken ct = default)
    {
        var state = await LoadAsync(scope, shareClassId, knownAt, ct).ConfigureAwait(false);
        return state.View(asOf ?? Today, knownAt);
    }

    public Task<FundUnitRegisterView> OpenAsync(PrivateCapitalScopeDto scope, OpenFundUnitRegisterRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The class identifier is a URL segment on every later route.
        if (string.IsNullOrWhiteSpace(request.ShareClassId) || request.ShareClassId.Trim() is not { } id || !char.IsAsciiLetterOrDigit(id[0])
            || id.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            throw new ArgumentException("A share class identifier starts with a letter or digit and uses only letters, digits, '-', '_' and '.'.", nameof(request));
        var terms = request.Terms ?? throw new ArgumentException("A unit register needs its class terms.", nameof(request));
        if (terms.InceptionNavPerUnit <= 0m || NavPerUnitCalculator.RoundPrice(terms.InceptionNavPerUnit) != terms.InceptionNavPerUnit)
            throw new ArgumentException($"The inception NAV per unit must be positive with at most {NavPerUnitCalculator.PriceDecimals} decimals.", nameof(request));
        if (terms.InceptionDate == default)
            throw new ArgumentException("The class needs an inception date.", nameof(request));
        terms = terms with { DisplayName = Text(terms.DisplayName, "class name", 200) };
        return MutateAsync(scope, request.ShareClassId, request.CommandId, expectedRevision: 0, actor, request.Rationale,
            FundUnitRegisterEventKind.Opened, terms, (_, _, item) => item with { Terms = terms }, ct);
    }

    /// <summary>Prices a dealing over the retained register without keeping it.</summary>
    public async Task<FundDealingStrikeResult> PreviewDealingAsync(PrivateCapitalScopeDto scope, string shareClassId,
        FundUnitRegisterDealingInput input, CancellationToken ct = default)
    {
        input = Normalize(input);
        var state = await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false);
        return state.Strike(input);
    }

    public Task<FundUnitRegisterView> ProposeDealingAsync(PrivateCapitalScopeDto scope, string shareClassId,
        ProposeFundUnitDealingRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var input = Normalize(request.Dealing);
        return MutateAsync(scope, shareClassId, request.CommandId, request.ExpectedRevision, actor, request.Rationale,
            FundUnitRegisterEventKind.DealingProposed, input, (state, records, item) =>
            {
                RequireNoOpenProposal(state!);
                var strike = state!.Strike(input);
                state.RequireRetainable(input, strike);
                RequireUnusedInOtherClasses(records, item, input);
                return item with { Dealing = new(input, strike) };
            }, ct);
    }

    public async Task<FundUnitDistributionResult> PreviewDistributionAsync(PrivateCapitalScopeDto scope, string shareClassId,
        FundUnitRegisterDistributionInput input, CancellationToken ct = default)
    {
        input = Normalize(input);
        var state = await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false);
        return state.Allocate(input);
    }

    public Task<FundUnitRegisterView> ProposeDistributionAsync(PrivateCapitalScopeDto scope, string shareClassId,
        ProposeFundUnitDistributionRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var input = Normalize(request.Distribution);
        return MutateAsync(scope, shareClassId, request.CommandId, request.ExpectedRevision, actor, request.Rationale,
            FundUnitRegisterEventKind.DistributionProposed, input, (state, _, item) =>
            {
                RequireNoOpenProposal(state!);
                var allocation = state!.Allocate(input);
                state.RequireRetainable(input, allocation);
                return item with { Distribution = new(input, allocation) };
            }, ct);
    }

    /// <summary>
    /// Proposes taking an approved dealing or distribution out of effect, for activity that should not
    /// have been recorded at all. It follows the same approval as any other change.
    /// </summary>
    public Task<FundUnitRegisterView> ProposeWithdrawalAsync(PrivateCapitalScopeDto scope, string shareClassId, Guid activityId,
        WithdrawFundUnitActivityRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MutateAsync(scope, shareClassId, request.CommandId, request.ExpectedRevision, actor, request.Rationale,
            FundUnitRegisterEventKind.WithdrawalProposed, activityId, (state, _, item) =>
            {
                RequireNoOpenProposal(state!);
                state!.RequireWithdrawable(activityId);
                return item with { ActivityId = activityId };
            }, ct);
    }

    /// <summary>
    /// Approves or rejects the open proposal. Approval needs an operator other than the proposer and
    /// repeats the pricing: a proposal that no longer reproduces its own figures is refused.
    /// The proposer may reject, which withdraws it.
    /// </summary>
    public Task<FundUnitRegisterView> DecideAsync(PrivateCapitalScopeDto scope, string shareClassId, Guid activityId,
        DecideFundUnitActivityRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = request.Approve ? FundUnitRegisterEventKind.ActivityApproved : FundUnitRegisterEventKind.ActivityRejected;
        return MutateAsync(scope, shareClassId, request.CommandId, request.ExpectedRevision, actor, request.Rationale, kind, activityId,
            (state, records, item) =>
            {
                var proposal = state!.OpenProposal is { } open && open.ActivityId == activityId ? open
                    : throw new InvalidOperationException("This activity is not awaiting a decision.");
                if (request.Approve)
                {
                    if (!MayApprove(proposal, item.Actor))
                        throw new UnauthorizedAccessException("The operator who proposed this activity cannot approve it; a different approver is required.");
                    RequireReproduced(state, proposal);
                    if (proposal.Dealing is { } dealing)
                        RequireUnusedInOtherClasses(records, item, dealing.Input);
                }
                return item with { ActivityId = activityId };
            }, ct);
    }

    /// <summary>The separation rule approval enforces, for a client deciding whether to offer it.</summary>
    public static bool MayApprove(FundUnitActivity proposal, string actor)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return !string.IsNullOrWhiteSpace(actor) && !string.Equals(proposal.ProposedBy, actor.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void RequireReproduced(FundUnitRegisterState state, FundUnitActivity proposal)
    {
        string retained, current;
        if (proposal.Dealing is { } dealing)
        {
            var strike = state.Strike(dealing.Input);
            state.RequireRetainable(dealing.Input, strike);
            (retained, current) = (dealing.Strike.InputDigest, strike.InputDigest);
        }
        else if (proposal.Distribution is null)
        {
            state.RequireWithdrawable(proposal.CorrectsActivityId!.Value);
            return;
        }
        else
        {
            var distribution = proposal.Distribution;
            var allocation = state.Allocate(distribution.Input);
            state.RequireRetainable(distribution.Input, allocation);
            (retained, current) = (distribution.Allocation.InputDigest, allocation.InputDigest);
        }
        if (!string.Equals(retained, current, StringComparison.Ordinal))
            throw new InvalidOperationException("The register changed since this proposal was priced. Reject it and propose again.");
    }

    public async Task<FundUnitRegisterStatementPreview> PreviewStatementAsync(PrivateCapitalScopeDto scope, string shareClassId,
        FundUnitRegisterStatementInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var state = await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false);
        var (statement, opening, closing) = state.BuildStatement(input);
        return new(opening, closing, statement, state.StatementBlockers(input, statement));
    }

    /// <summary>Keeps a statement as evidence. It is not published, and a later correction never changes it.</summary>
    public Task<FundUnitRegisterView> RetainStatementAsync(PrivateCapitalScopeDto scope, string shareClassId,
        RetainFundUnitStatementRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var input = request.Statement ?? throw new ArgumentException("A statement needs its period.", nameof(request));
        if (input.PeriodEnd > Today.AddDays(1))
            throw new ArgumentException("A statement cannot be retained for a period that has not ended.", nameof(request));
        return MutateAsync(scope, shareClassId, request.CommandId, request.ExpectedRevision, actor, request.Rationale,
            FundUnitRegisterEventKind.StatementRetained, input, (state, _, item) =>
            {
                var (statement, opening, closing) = state!.BuildStatement(input);
                var blockers = state.StatementBlockers(input, statement);
                if (blockers.Count > 0)
                    throw new InvalidOperationException("The statement cannot be retained yet. " + string.Join(" ", blockers));
                return item with { Statement = new(request.CommandId, input, opening, closing, statement) };
            }, ct);
    }

    public async Task<FundUnitRegisterStatementComparison?> GetStatementAsync(PrivateCapitalScopeDto scope, string shareClassId,
        Guid statementId, CancellationToken ct = default) =>
        (await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false)).Compare(statementId);

    /// <summary>
    /// Compares each dealt order with the journals whose fund event identifier is that order. Only
    /// investor equity in the book currency counts. A journal and the reversal that cancels it are left out.
    /// </summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<FundUnitLedgerTieOut> TieOutAsync(PrivateCapitalScopeDto scope, string shareClassId, CancellationToken ct = default)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        if (journals is null)
            throw new NotSupportedException("The ledger tie-out needs a configured ledger journal store.");
        var state = await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false);
        var classes = await ListAsync(scope, ct).ConfigureAwait(false);
        if (classes.Any(static item => !item.IsReadable))
            throw new InvalidDataException("Another class register in this ledger book failed its integrity check.");
        var posted = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: scope.LedgerBookId), ct).ConfigureAwait(false);
        var byEvent = WithoutReversed(posted, scope.Currency).Where(record => IsDealing(record.Entry.Metadata.FundEventType)
                && !Conflicts(record.Entry.Metadata.Tags?.GetValueOrDefault("tenantId"), scope.TenantId)
                && !Conflicts(record.Entry.Metadata.Tags?.GetValueOrDefault("companyId"), scope.CompanyId))
            .ToLookup(static record => record.Entry.Metadata.FundEventId?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);

        var rows = new List<FundUnitLedgerTieRow>();
        var movements = state.Movements();
        foreach (var movement in movements)
        {
            var amount = movement.Kind == FundDealingOrderKind.Subscription ? movement.CashAmount : -movement.CashAmount;
            var records = byEvent[movement.MovementId].ToArray();
            var ids = records.Select(static record => record.Entry.JournalEntryId).ToArray();
            if (records.Length == 0)
            {
                rows.Add(new(movement.MovementId, movement.InvestorId, movement.DealingDate, amount, null,
                    FundUnitLedgerTieStatus.NotPosted, ids, "No posted journal carries this order as its fund event."));
                continue;
            }
            var equity = Equity(records, scope.Currency);
            var issue = equity is null ? $"A journal line is not evidenced in {scope.Currency}."
                : equity != amount ? "Posted investor equity differs from the dealt amount."
                : records.Any(record => !Same(record.Entry.Metadata.InvestorId, movement.InvestorId)) ? "A journal names a different investor."
                : records.Any(record => EffectiveDate(record) != movement.DealingDate) ? "A journal is effective on a different date."
                : null;
            rows.Add(new(movement.MovementId, movement.InvestorId, movement.DealingDate, amount, equity,
                issue is null ? FundUnitLedgerTieStatus.Matched : FundUnitLedgerTieStatus.Differs, ids, issue));
        }

        // Another class in this book may own the event; only an event no class dealt is unexplained.
        var dealt = movements.Select(static movement => movement.MovementId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var other in classes.Where(item => item.ShareClassId != state.ShareClassId))
            dealt.UnionWith((await LoadAsync(scope, other.ShareClassId, null, ct).ConfigureAwait(false)).Movements().Select(static movement => movement.MovementId));
        foreach (var group in byEvent.Where(group => !dealt.Contains(group.Key)).OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var records = group.ToArray();
            rows.Add(new(group.Key, records[0].Entry.Metadata.InvestorId, EffectiveDate(records[0]), null, Equity(records, scope.Currency),
                FundUnitLedgerTieStatus.NotInRegister, records.Select(static record => record.Entry.JournalEntryId).ToArray(),
                group.Key.Length == 0 ? "A posted capital journal names no fund event." : "No class register in this book dealt this order."));
        }

        var registerTotal = rows.Sum(static row => row.RegisterAmount ?? 0m);
        var ledgerTotal = rows.Sum(static row => row.LedgerAmount ?? 0m);
        return new(scope, state.ShareClassId, state.Revision, registerTotal, ledgerTotal, ledgerTotal - registerTotal,
            rows.All(static row => row.Status == FundUnitLedgerTieStatus.Matched), rows);
    }

    private static IEnumerable<LedgerJournalEntryRecord> WithoutReversed(IReadOnlyList<LedgerJournalEntryRecord> posted, string currency)
    {
        var originals = posted.ToLookup(static record => record.Entry.JournalEntryId);
        var cancelled = new HashSet<Guid>();
        foreach (var reversal in posted)
            // A rebooking or a partial reversal also names its source but leaves capital posted, so only an exact cancellation counts.
            if (ReversedJournal(reversal) is { } source && originals[source].FirstOrDefault() is { } original && Equity([original, reversal], currency) == 0m)
                cancelled.UnionWith([source, reversal.Entry.JournalEntryId]);
        return posted.Where(record => !cancelled.Contains(record.Entry.JournalEntryId));
    }

    private static Guid? ReversedJournal(LedgerJournalEntryRecord record) =>
        Guid.TryParse(record.Entry.Metadata.Tags?.GetValueOrDefault(LedgerJournalReversal.ReversalOfTag), out var tagged) ? tagged
            : record.PostingKind == LedgerPostingKindDto.Adjustment ? record.SourceJournalEntryId : null;

    private static decimal? Equity(IEnumerable<LedgerJournalEntryRecord> records, string currency)
    {
        var lines = records.SelectMany(static record => record.Entry.Lines).Where(static line => line.Account.AccountType == LedgerAccountType.Equity).ToArray();
        return lines.Length == 0 || lines.Any(line => line.Currency is { } evidence && !Same(evidence.FunctionalCurrency, currency))
            ? null : lines.Sum(static line => line.Credit - line.Debit);
    }

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record) =>
        record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    private async Task<FundUnitRegisterState> LoadAsync(PrivateCapitalScopeDto scope, string shareClassId, DateTimeOffset? knownAt, CancellationToken ct)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var classId = PrivateCapitalAuthorityRules.Id(shareClassId, nameof(shareClassId));
        var records = await store.ReadAsync(Partition(scope), ct).ConfigureAwait(false);
        var events = EventsOf(records, scope, classId);
        // Verify the whole history first: a cut must not hide a damaged later event.
        var known = knownAt is { } cut ? events.Where(item => item.RecordedAt <= cut).ToArray() : events;
        return known.Count == 0
            ? throw new KeyNotFoundException("No unit register was retained for this class at the requested time.")
            : FundUnitRegisterState.Fold(known);
    }

    private async Task<FundUnitRegisterView> MutateAsync<TInput>(PrivateCapitalScopeDto scope, string shareClassId, Guid commandId, int expectedRevision,
        string actor, string rationale, FundUnitRegisterEventKind kind, TInput input,
        Func<FundUnitRegisterState?, IReadOnlyList<PrivateCapitalStoredRecord>, FundUnitRegisterEvent, FundUnitRegisterEvent> build, CancellationToken ct)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var classId = PrivateCapitalAuthorityRules.Id(shareClassId, nameof(shareClassId));
        if (commandId == Guid.Empty)
            throw new ArgumentException("A command identity is required.", nameof(commandId));
        if (string.IsNullOrWhiteSpace(actor))
            throw new UnauthorizedAccessException("An authenticated operator is required.");
        actor = actor.Trim();
        rationale = Text(rationale, "rationale", MaximumTextLength);
        var digest = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { scope, classId, expectedRevision, actor, rationale, kind, input }, Json));

        FundUnitRegisterView? result = null;
        await store.AppendAsync(Partition(scope), records =>
        {
            var events = EventsOf(records, scope, classId);
            if (records.SingleOrDefault(record => record.Kind == RecordKind && record.Id == commandId) is { } prior)
            {
                if (Decode([prior]).Single().Event.CommandDigest != digest)
                    throw new InvalidOperationException("This command identity was already used with different input.");
                result = FundUnitRegisterState.Fold(events).View(Today);
                return [];
            }
            var state = events.Count == 0 ? null : FundUnitRegisterState.Fold(events);
            if (kind == FundUnitRegisterEventKind.Opened && state is not null)
                throw new InvalidOperationException("This class already has a unit register in the selected ledger book.");
            if (kind != FundUnitRegisterEventKind.Opened && state is null)
                throw new KeyNotFoundException("No unit register was retained for this class.");
            if (expectedRevision != events.Count)
                throw new InvalidOperationException($"The register is at revision {events.Count}, not {expectedRevision}. Reload it and review the change before continuing.");

            // Recorded times never run backwards, so a knowledge cut always selects a prefix.
            var now = _time.GetUtcNow();
            if (events.Count > 0 && now < events[^1].RecordedAt)
                now = events[^1].RecordedAt;
            var added = build(state, records, new(events.Count + 1, commandId, digest, kind, scope, classId, actor, now, rationale));
            var previous = events.Count == 0 ? "" : Decode(records).Single(item => item.Event.Scope == scope && item.Event.ShareClassId == classId
                && item.Event.Revision == events.Count).Envelope.Digest;
            result = FundUnitRegisterState.Fold([.. events, added]).View(Today);
            return [Encode(added, previous)];
        }, ct).ConfigureAwait(false);
        return result!;
    }

    // Journals identify an order by its identifier alone, and one receipt is one payment, so both are
    // unique across the classes of a book and not only within one.
    private static void RequireUnusedInOtherClasses(IReadOnlyList<PrivateCapitalStoredRecord> records, FundUnitRegisterEvent item, FundUnitRegisterDealingInput input)
    {
        foreach (var other in Decode(records).Where(candidate => candidate.Event.Scope == item.Scope && candidate.Event.ShareClassId != item.ShareClassId)
            .GroupBy(static candidate => candidate.Event.ShareClassId, StringComparer.Ordinal))
        {
            var (orders, receipts) = FundUnitRegisterState.Fold(Verify(other)).Used();
            if (input.Orders.FirstOrDefault(order => orders.Contains(order.OrderId) || order.CashReceiptReference is { } receipt && receipts.Contains(receipt)) is { } used)
                throw new InvalidOperationException($"Order '{used.OrderId}' or its cash receipt was already dealt in class '{other.Key}' of this ledger book.");
        }
    }

    private static void RequireNoOpenProposal(FundUnitRegisterState state)
    {
        if (state.OpenProposal is { } open)
            throw new InvalidOperationException($"A proposal dated {open.EffectiveDate:yyyy-MM-dd} is undecided. Approve or reject it first.");
    }

    private FundUnitRegisterDealingInput Normalize(FundUnitRegisterDealingInput? input)
    {
        if (input is null)
            throw new ArgumentException("A dealing needs its valuation and orders.", nameof(input));
        if (input.DealingDate == default || input.ValuationDate == default || input.DealingDate > Today.AddDays(1))
            throw new ArgumentException("A dealing needs a valuation date and a dealing date that is not in the future.", nameof(input));
        if (input.Valuation is not { Count: > 0 and <= MaximumLines } || input.Valuation.Any(static line => line is null || !Enum.IsDefined(line.Kind)))
            throw new ArgumentException($"A dealing needs between one and {MaximumLines} valuation lines, each an asset or a liability.", nameof(input));
        if ((input.Orders ?? []) is not { Count: <= MaximumLines } orders || orders.Any(static order => order is null || !Enum.IsDefined(order.Kind) || !Enum.IsDefined(order.CashStatus)))
            throw new ArgumentException($"A dealing holds at most {MaximumLines} orders, each a subscription or a redemption.", nameof(input));
        return input with
        {
            Valuation = input.Valuation.Select(static line => line with { LineId = Text(line.LineId, "valuation line", 200), Source = Text(line.Source, "valuation source", MaximumTextLength) }).ToArray(),
            Orders = orders.Select(static order =>
            {
                var confirmed = order.CashStatus == FundSubscriptionCashStatus.Confirmed;
                if (order.Kind == FundDealingOrderKind.Redemption && (confirmed || order.CashReceiptReference is not null))
                    throw new ArgumentException($"Order '{order.OrderId}' is a redemption; it has no cash receipt.", nameof(input));
                if (order.Kind == FundDealingOrderKind.Subscription && confirmed != !string.IsNullOrWhiteSpace(order.CashReceiptReference))
                    throw new ArgumentException($"Order '{order.OrderId}' must name its cash receipt when, and only when, the cash is confirmed.", nameof(input));
                if (order.Kind == FundDealingOrderKind.Subscription && order.CashAmount is not > 0m)
                    throw new ArgumentException($"Order '{order.OrderId}' is a subscription without a positive cash amount.", nameof(input));
                return order with
                {
                    OrderId = PrivateCapitalAuthorityRules.Id(order.OrderId, "order identifier"),
                    InvestorId = PrivateCapitalAuthorityRules.Id(order.InvestorId, "investor identifier"),
                    CashReceiptReference = confirmed ? Text(order.CashReceiptReference, "cash receipt reference", 200) : null
                };
            }).ToArray(),
            SourceReference = Text(input.SourceReference, "source reference", MaximumTextLength),
            EvidenceLinks = Links(input.EvidenceLinks)
        };
    }

    private FundUnitRegisterDistributionInput Normalize(FundUnitRegisterDistributionInput? input)
    {
        if (input is null)
            throw new ArgumentException("A distribution needs its declaration.", nameof(input));
        if (input.RecordDate == default || input.PaymentDate == default || input.RecordDate > Today.AddDays(1))
            throw new ArgumentException("A distribution needs a payment date and a record date that is not in the future.", nameof(input));
        return input with
        {
            DistributionId = PrivateCapitalAuthorityRules.Id(input.DistributionId, "distribution identifier"),
            SourceReference = Text(input.SourceReference, "source reference", MaximumTextLength),
            EvidenceLinks = Links(input.EvidenceLinks)
        };
    }

    private static IReadOnlyList<string>? Links(IReadOnlyList<string>? links) =>
        links is not { Count: > 0 } ? null : links.Select(static link => Text(link, "evidence link", MaximumTextLength)).Distinct(StringComparer.Ordinal).ToArray();

    private static string Text(string? value, string name, int maximum)
    {
        value = value?.Trim();
        return string.IsNullOrEmpty(value) || value.Length > maximum || value.Any(char.IsControl)
            ? throw new ArgumentException($"A {name} of at most {maximum} characters is required.", nameof(value)) : value;
    }

    private static PrivateCapitalScope Partition(PrivateCapitalScopeDto scope) => new(scope.TenantId, scope.CompanyId);

    // The event is stored as text inside the record, so the digest covers exactly what was written
    // whatever the database does to the enclosing JSON.
    private sealed record Envelope(string PreviousDigest, string Digest, string Body);
    private sealed record DecodedEvent(Envelope Envelope, FundUnitRegisterEvent Event);

    private static PrivateCapitalStoredRecord Encode(FundUnitRegisterEvent item, string previous)
    {
        var body = JsonSerializer.Serialize(item, Json);
        return new(RecordKind, item.CommandId, JsonSerializer.Serialize(new Envelope(previous, Sha256Digest.ComputeUtf8(previous + body), body), Json));
    }

    private static IEnumerable<DecodedEvent> Decode(IEnumerable<PrivateCapitalStoredRecord> records) =>
        records.Where(static record => record.Kind == RecordKind).Select(static record =>
        {
            Envelope? envelope;
            FundUnitRegisterEvent? item;
            try
            {
                envelope = JsonSerializer.Deserialize<Envelope>(record.Payload, Json);
                item = envelope?.Body is null ? null : JsonSerializer.Deserialize<FundUnitRegisterEvent>(envelope.Body, Json);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("A retained unit register event could not be read.", exception);
            }
            return item is null || item.CommandId != record.Id
                ? throw new InvalidDataException("A retained unit register event could not be read.") : new DecodedEvent(envelope!, item);
        });

    private static IReadOnlyList<FundUnitRegisterEvent> EventsOf(IReadOnlyList<PrivateCapitalStoredRecord> records, PrivateCapitalScopeDto scope, string classId) =>
        Verify(Decode(records).Where(item => item.Event.Scope == scope && item.Event.ShareClassId == classId));

    private static IReadOnlyList<FundUnitRegisterEvent> Verify(IEnumerable<DecodedEvent> items)
    {
        var ordered = items.OrderBy(static item => item.Event.Revision).ToArray();
        var previous = "";
        for (var index = 0; index < ordered.Length; index++)
        {
            var (envelope, item) = ordered[index];
            if (item.Revision != index + 1 || envelope.PreviousDigest != previous
                || !Sha256Digest.FixedEquals(Sha256Digest.ComputeUtf8(previous + envelope.Body), envelope.Digest))
                throw new InvalidDataException("The retained unit register failed its integrity check; an event was altered or is missing.");
            previous = envelope.Digest;
        }
        return ordered.Select(static item => item.Event).ToArray();
    }

    private static bool IsDealing(string? type) => Same(type, "Subscription") || Same(type, "Redemption");
    private static bool Conflicts(string? value, string expected) => !string.IsNullOrWhiteSpace(value) && !Same(value, expected);
    private static bool Same(string? value, string? expected) => string.Equals(value?.Trim(), expected?.Trim(), StringComparison.OrdinalIgnoreCase);
}
