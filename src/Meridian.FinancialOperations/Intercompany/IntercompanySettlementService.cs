using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Settlement of confirmed reciprocal intercompany balances and multi-entity netting (ADR-039, W12-ICSETTLE-001). An
/// instruction pins the exact confirmed balance it settles and is approved by each side, or by one caller who holds both
/// books, never by its proposer. Each side is acted on only by a caller whose scope holds that side's book. Netting runs
/// need a reviewed netting permission per profile and refuse the whole run when any pair is unconfirmed or has moved.
/// Nothing here prepares or posts a journal; <see cref="IntercompanySettlementDraftService"/> prepares drafts after approval.
/// </summary>
public sealed class IntercompanySettlementService(IIntercompanySettlementStore store, IntercompanyBalanceConfirmationService confirmations,
    IIntercompanyBalanceConfirmationStore confirmationStore, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IntercompanySettlementInstructionDto?> GetAsync(string tenant, string? company, Guid instructionId, CancellationToken ct = default)
    {
        var current = await store.GetInstructionAsync(instructionId, company, ct).ConfigureAwait(false);
        return current is null || current.TenantId != tenant || !current.IsVisibleTo(company) ? null : current;
    }

    public async Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListAsync(string tenant, string? company, Guid arrangementId,
        CancellationToken ct = default)
        => (await store.ListInstructionsAsync(arrangementId, company, ct).ConfigureAwait(false))
            .Where(item => item.TenantId == tenant && item.IsVisibleTo(company)).ToArray();

    /// <summary>Proposes settling part or all of the confirmed balance the caller saw.</summary>
    public async Task<IntercompanySettlementInstructionDto> ProposeAsync(string tenant, string? company, string actor,
        ProposeIntercompanySettlementRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A settlement request identity is required.");
        var confirmation = await confirmations.GetAsync(tenant, company, request.ConfirmationId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The balance confirmation is unavailable in this scope.");
        var existing = await ListAsync(tenant, company, confirmation.AccountingArrangementId, ct).ConfigureAwait(false);
        if (existing.FirstOrDefault(item => item.Events.Any(step => step.RequestId == request.RequestId)) is { } replay)
        {
            if (replay.Events.First(step => step.RequestId == request.RequestId).Action != IntercompanySettlementActionDto.Propose)
                throw new InvalidOperationException("This request identity already recorded a different settlement step.");
            IntercompanySettlementRules.RequireSameProposal(replay, request);
            return replay;
        }
        // Reading today's balances also proves the caller holds at least one side's book.
        var current = await confirmations.CurrentBalancesAsync(tenant, company, confirmation.AccountingArrangementId, confirmation.AsOf, ct)
            .ConfigureAwait(false);
        var next = IntercompanySettlementRules.Propose(confirmation, current.Digest, request, existing,
            IntercompanySettlementRules.ProposedInstructionId(tenant, confirmation.ConfirmationId, request.RequestId), tenant, company,
            actor, _clock.GetUtcNow());
        return await store.AppendInstructionAsync(next, 0, Reflected(confirmation, existing), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves, rejects or cancels the exact retained version. A side is approved only through its own book; a null
    /// party approves both and needs both books. The final approval re-reads the confirmed balances and is refused if
    /// they moved. An approved instruction is cancelled through <see cref="IntercompanySettlementDraftService.CancelAsync"/>,
    /// which checks its journals and sets <paramref name="draftsReleased"/>.
    /// </summary>
    public async Task<IntercompanySettlementInstructionDto> ActAsync(string tenant, string? company, string actor, Guid instructionId,
        IntercompanySettlementActionRequest request, CancellationToken ct = default, bool draftsReleased = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var current = await GetAsync(tenant, company, instructionId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The settlement instruction is unavailable in this scope.");
        if (IntercompanySettlementRules.IsReplay(current, request.RequestId, request.Action, request.Party))
            return current;
        if (request.Action == IntercompanySettlementActionDto.Approve)
        {
            var books = request.Party switch
            {
                IntercompanyBalanceConfirmationPartyDto.PartyOne => new[] { current.PartyOne.LedgerBookId },
                IntercompanyBalanceConfirmationPartyDto.PartyTwo => [current.PartyTwo.LedgerBookId],
                _ => [current.PartyOne.LedgerBookId, current.PartyTwo.LedgerBookId]
            };
            foreach (var book in books)
                await confirmations.RequireBookAsync(tenant, company, book, ct).ConfigureAwait(false);
        }
        else
            await RequireEitherBookAsync(tenant, company, current.PartyOne.LedgerBookId, current.PartyTwo.LedgerBookId, ct).ConfigureAwait(false);

        var next = IntercompanySettlementRules.Apply(current, request, actor, _clock.GetUtcNow(), draftsReleased);
        if (next.Status == IntercompanySettlementStatusDto.Approved)
        {
            var balances = await confirmations.CurrentBalancesAsync(tenant, company, current.AccountingArrangementId, current.AsOf, ct)
                .ConfigureAwait(false);
            if (!string.Equals(balances.Digest, current.ConfirmationBalanceDigest, StringComparison.Ordinal))
                throw new InvalidOperationException("Posted balances moved since they were confirmed. Reject this settlement and settle the confirmed current balances.");
        }
        return await store.AppendInstructionAsync(next, current.Version, ct: ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<IntercompanyNettingPermissionDto>> ListPermissionsAsync(string tenant, Guid arrangementId, CancellationToken ct = default)
        => (await store.ListNettingPermissionsAsync(arrangementId, ct).ConfigureAwait(false)).Where(item => item.TenantId == tenant).ToArray();

    /// <summary>Proposes the reviewed opt-in that lets a profile take part in netting runs.</summary>
    public async Task<IntercompanyNettingPermissionDto> ProposePermissionAsync(string tenant, string? company, string actor,
        ProposeIntercompanyNettingPermissionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var history = await ListPermissionsAsync(tenant, request.AccountingArrangementId, ct).ConfigureAwait(false);
        if (history.FirstOrDefault(item => item.Events.Any(step => step.RequestId == request.RequestId)) is { } replay)
            return replay.Events.First(step => step.RequestId == request.RequestId).Action == IntercompanyNettingPermissionActionDto.Propose
                ? replay : throw new InvalidOperationException("This request identity already recorded a different netting permission step.");
        await RequireProfileBookAsync(tenant, company, request.AccountingArrangementId, ct).ConfigureAwait(false);
        var standing = history.LastOrDefault(item => item.Status is IntercompanyNettingPermissionStatusDto.Proposed or IntercompanyNettingPermissionStatusDto.Active);
        var next = IntercompanySettlementRules.ProposePermission(tenant, company, actor, request, standing, _clock.GetUtcNow());
        return await store.AppendNettingPermissionAsync(next, 0, ct).ConfigureAwait(false);
    }

    public async Task<IntercompanyNettingPermissionDto> DecidePermissionAsync(string tenant, string? company, string actor, Guid permissionId,
        IntercompanyNettingPermissionActionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var current = await store.GetNettingPermissionAsync(permissionId, ct).ConfigureAwait(false);
        if (current is null || current.TenantId != tenant)
            throw new KeyNotFoundException("The netting permission is unavailable in this scope.");
        if (current.Events.FirstOrDefault(step => step.RequestId == request.RequestId) is { } replay)
            return replay.Action == request.Action ? current
                : throw new InvalidOperationException("This request identity already recorded a different netting permission step.");
        await RequireProfileBookAsync(tenant, company, current.AccountingArrangementId, ct).ConfigureAwait(false);
        var next = IntercompanySettlementRules.DecidePermission(current, actor, request, _clock.GetUtcNow());
        return await store.AppendNettingPermissionAsync(next, current.Version, ct).ConfigureAwait(false);
    }

    public async Task<IntercompanyNettingRunDto?> GetRunAsync(string tenant, string? company, Guid runId, CancellationToken ct = default)
    {
        var run = await store.GetNettingRunAsync(runId, company, ct).ConfigureAwait(false);
        return run is null || run.TenantId != tenant ? null : run;
    }

    /// <summary>Computes the run without retaining it or proposing anything.</summary>
    public async Task<IntercompanyNettingRunDto> PreviewNettingAsync(string tenant, string? company, string actor,
        RunIntercompanyNettingRequest request, CancellationToken ct = default)
        => (await PlanAsync(tenant, company, actor, request, ct).ConfigureAwait(false)).Run;

    /// <summary>
    /// Retains the run and proposes one settlement instruction per pair, clearing each pair against each book's clearing
    /// account. A retry of the same request returns the retained run and never proposes twice.
    /// </summary>
    public async Task<IntercompanyNettingRunDto> RunNettingAsync(string tenant, string? company, string actor,
        RunIntercompanyNettingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GetRunAsync(tenant, company, IntercompanySettlementRules.NettingRunId(tenant, request.RequestId), ct).ConfigureAwait(false) is { } retained)
        {
            await RequireSameRunAsync(retained, company, request, ct).ConfigureAwait(false);
            return retained;
        }
        var plan = await PlanAsync(tenant, company, actor, request, ct).ConfigureAwait(false);
        // An interrupted run may already have proposed some pairs; one left out here would settle outside the run record.
        var planned = plan.Pairs.Select(item => item.InstructionId).ToHashSet();
        if ((await store.ListNettingRunInstructionsAsync(plan.Run.RunId, company, ct).ConfigureAwait(false))
            .Any(item => item.IsActive && !planned.Contains(item.InstructionId)))
            throw new InvalidOperationException("This netting run was interrupted after proposing settlements for other profiles. Retry it with the same profiles, or close those settlements and start a new run.");
        // Every instruction is built and checked before the first is retained, so a rule refusal leaves nothing behind.
        var clearing = request.ClearingAccounts.ToDictionary(item => item.LedgerBookId, item => item.AccountNodeId);
        var proposals = new List<(IntercompanySettlementInstructionDto Instruction, IReadOnlyCollection<Guid> Reflected)>();
        foreach (var (pair, confirmation, instructionId, existing) in plan.Pairs)
        {
            var proposal = new ProposeIntercompanySettlementRequest(request.RequestId, confirmation.ConfirmationId, confirmation.Version,
                confirmation.BalanceDigest, pair.Amount, plan.Run.Currency, request.SettlementDate,
                clearing[confirmation.PartyOne.LedgerBookId], clearing[confirmation.PartyTwo.LedgerBookId],
                FormattableString.Invariant($"Netting run {plan.Run.RunId:D}"));
            if (existing.FirstOrDefault(item => item.InstructionId == instructionId) is { } earlier)
            {
                // An interrupted run already retained this one; the retry must be the same run.
                if (!earlier.IsActive)
                    throw new InvalidOperationException("A settlement this netting run proposed was closed before the run completed. Start a new run.");
                IntercompanySettlementRules.RequireSameProposal(earlier, proposal);
                continue;
            }
            var next = IntercompanySettlementRules.Propose(confirmation, confirmation.BalanceDigest, proposal, existing, instructionId, tenant, company,
                actor, plan.Run.RecordedAt, plan.Run.RunId);
            proposals.Add((next, Reflected(confirmation, existing)));
        }
        foreach (var (instruction, reflected) in proposals)
            await store.AppendInstructionAsync(instruction, 0, reflected, ct).ConfigureAwait(false);
        return await store.SaveNettingRunAsync(plan.Run, ct).ConfigureAwait(false);
    }

    private async Task<NettingPlan> PlanAsync(string tenant, string? company, string actor, RunIntercompanyNettingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A netting run request identity is required.");
        var arrangements = (request.AccountingArrangementIds ?? []).Distinct().Order().ToArray();
        if (arrangements.Length < 2 || arrangements.Length != request.AccountingArrangementIds!.Count)
            throw new ArgumentException("Name at least two distinct accounting profiles to net.");
        if (request.SettlementDate < request.AsOf)
            throw new ArgumentException("A settlement date cannot precede the netting as-of date.");
        var clearing = new Dictionary<Guid, string>();
        foreach (var account in request.ClearingAccounts ?? [])
            if (account.LedgerBookId == Guid.Empty || string.IsNullOrWhiteSpace(account.AccountNodeId)
                || !clearing.TryAdd(account.LedgerBookId, account.AccountNodeId.Trim()))
                throw new ArgumentException("Name exactly one clearing account for each book.");

        var runId = IntercompanySettlementRules.NettingRunId(tenant, request.RequestId);
        var pairs = new List<(IntercompanyNettingPairDto Pair, IntercompanyBalanceConfirmationDto Confirmation, Guid InstructionId,
            IReadOnlyList<IntercompanySettlementInstructionDto> Existing)>();
        string? currency = null;
        foreach (var arrangement in arrangements)
        {
            var permissions = await ListPermissionsAsync(tenant, arrangement, ct).ConfigureAwait(false);
            if (!permissions.Any(item => item.Status == IntercompanyNettingPermissionStatusDto.Active))
                throw new InvalidOperationException($"Netting is not permitted for accounting profile {arrangement:D}. Propose and approve a netting permission first.");
            var confirmation = await confirmationStore.FindAsync(arrangement, request.AsOf, company, ct).ConfigureAwait(false);
            if (confirmation is null || confirmation.TenantId != tenant || confirmation.Status != IntercompanyBalanceConfirmationStatusDto.Confirmed)
                throw new InvalidOperationException($"Accounting profile {arrangement:D} has no confirmed balance at {request.AsOf:yyyy-MM-dd}; the run is refused.");
            var current = await confirmations.CurrentBalancesAsync(tenant, company, arrangement, request.AsOf, ct).ConfigureAwait(false);
            if (!string.Equals(current.Digest, confirmation.BalanceDigest, StringComparison.Ordinal))
                throw new InvalidOperationException($"Posted balances of accounting profile {arrangement:D} moved since they were confirmed; the run is refused.");
            var instructionId = IntercompanySettlementRules.NettingInstructionId(tenant, request.RequestId, arrangement);
            var existing = await ListAsync(tenant, company, arrangement, ct).ConfigureAwait(false);
            if (IntercompanySettlementRules.Outstanding(confirmation, existing, instructionId).Count > 0)
                throw new InvalidOperationException($"Accounting profile {arrangement:D} already has an active settlement that is not in this confirmed balance; the run is refused.");
            var pairCurrency = confirmation.PartyOne.TransactionCurrency;
            if (currency is not null && pairCurrency != currency)
                throw new InvalidOperationException("A netting run nets balances in one currency; cross-currency netting is not supported.");
            currency = pairCurrency;
            if (confirmation.PartyOne.FunctionalCurrency != pairCurrency || confirmation.PartyTwo.FunctionalCurrency != pairCurrency)
                throw new InvalidOperationException($"Accounting profile {arrangement:D} has a book that is not kept in {pairCurrency}; cross-currency netting is not supported.");
            foreach (var book in new[] { confirmation.PartyOne.LedgerBookId, confirmation.PartyTwo.LedgerBookId })
                if (!clearing.ContainsKey(book))
                    throw new ArgumentException($"Name a clearing account for book {book:D}.");
            var amount = Math.Abs(confirmation.PartyOne.TransactionSignedBalance);
            if (amount == 0m)
                throw new InvalidOperationException($"Accounting profile {arrangement:D} has a zero confirmed balance; leave it out of the run.");
            var (receivable, payable) = confirmation.PartyOne.TransactionSignedBalance > 0m
                ? (confirmation.PartyOne.EntityId, confirmation.PartyTwo.EntityId) : (confirmation.PartyTwo.EntityId, confirmation.PartyOne.EntityId);
            pairs.Add((new(arrangement, confirmation.ConfirmationId, confirmation.Version, confirmation.BalanceDigest, receivable, payable, amount),
                confirmation, instructionId, existing));
        }
        var pinned = pairs.Select(item => item.Pair).ToArray();
        var (positions, transfers) = IntercompanySettlementRules.Net(pinned);
        var digest = IntercompanySettlementRules.RunDigest(request.AsOf, request.SettlementDate, currency!, pinned, positions, transfers);
        var run = new IntercompanyNettingRunDto(runId, request.RequestId, tenant, company, request.AsOf, request.SettlementDate, currency!,
            pinned, positions, transfers, pairs.Select(item => item.InstructionId).ToArray(), actor, _clock.GetUtcNow(), digest);
        return new(run, pairs);
    }

    private static IReadOnlyCollection<Guid> Reflected(IntercompanyBalanceConfirmationDto confirmation,
        IReadOnlyList<IntercompanySettlementInstructionDto> profileInstructions)
        => profileInstructions.Where(item => IntercompanySettlementRules.IsReflected(item, confirmation)).Select(item => item.InstructionId).ToArray();

    /// <summary>Refuses a reused run request identity whose dates, profiles or clearing accounts differ from the retained run.</summary>
    private async Task RequireSameRunAsync(IntercompanyNettingRunDto retained, string? company, RunIntercompanyNettingRequest request, CancellationToken ct)
    {
        const string different = "This request identity already ran a netting run with different inputs.";
        if (retained.AsOf != request.AsOf || retained.SettlementDate != request.SettlementDate
            || !retained.Pairs.Select(item => item.AccountingArrangementId).Order().SequenceEqual((request.AccountingArrangementIds ?? []).Order()))
            throw new InvalidOperationException(different);
        var clearing = (request.ClearingAccounts ?? []).DistinctBy(item => item.LedgerBookId)
            .ToDictionary(item => item.LedgerBookId, item => item.AccountNodeId?.Trim());
        foreach (var id in retained.InstructionIds)
            if (await store.GetInstructionAsync(id, company, ct).ConfigureAwait(false) is { } instruction
                && new[] { instruction.PartyOne, instruction.PartyTwo }.Any(side => clearing.GetValueOrDefault(side.LedgerBookId) != side.OffsetAccountNodeId))
                throw new InvalidOperationException(different);
    }

    private async Task RequireProfileBookAsync(string tenant, string? company, Guid arrangementId, CancellationToken ct)
    {
        var profile = await confirmations.EffectiveProfileAsync(tenant, arrangementId, DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime), ct)
            .ConfigureAwait(false) ?? throw new InvalidOperationException("No approved accounting profile revision is in effect today.");
        var books = profile.PartyMappings.Select(item => item.LedgerBookId).Distinct().ToArray();
        if (books.Length != 2)
            throw new InvalidOperationException("The approved profile does not map a ledger book for each party.");
        await RequireEitherBookAsync(tenant, company, books[0], books[1], ct).ConfigureAwait(false);
    }

    private async Task RequireEitherBookAsync(string tenant, string? company, Guid one, Guid two, CancellationToken ct)
    {
        try
        { await confirmations.RequireBookAsync(tenant, company, one, ct).ConfigureAwait(false); }
        catch (UnauthorizedAccessException)
        { await confirmations.RequireBookAsync(tenant, company, two, ct).ConfigureAwait(false); }
    }

    private sealed record NettingPlan(IntercompanyNettingRunDto Run,
        IReadOnlyList<(IntercompanyNettingPairDto Pair, IntercompanyBalanceConfirmationDto Confirmation, Guid InstructionId,
            IReadOnlyList<IntercompanySettlementInstructionDto> Existing)> Pairs);
}
