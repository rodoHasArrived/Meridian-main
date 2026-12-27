using System.Globalization;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Request to settle posted dividend accruals whose pay date falls inside the window and is
/// not after <paramref name="AsOf"/>.
/// </summary>
public sealed record DividendSettlementRequest(
    string FundProfileId,
    string Currency,
    DateOnly WindowStart,
    DateOnly WindowEnd,
    DateTimeOffset AsOf,
    Guid? LedgerBookId = null,
    string? EntityId = null,
    string? TenantId = null,
    string? CompanyId = null);

/// <summary>
/// Produces pay-date settlement events for dividend receivables that were actually booked.
/// The source is the workbench's posted <see cref="AutomatedJournalEventKind.DividendDeclared"/>
/// accruals, not a recomputation from positions: the cash draft relieves exactly the receivable
/// the books carry, and a dividend that was never accrued is never settled. An accrual whose action
/// was amended or cancelled after it posted is not settled either: a person corrects it first.
/// Withholding accrued
/// with the dividend is treated as retained at source, so cash is received net and the payable is
/// cleared against the receivable. Everything that cannot settle surfaces as a skip.
/// </summary>
public sealed class DividendSettlementEventProducer
{
    internal const string AccrualKeyPrefix = DividendJournalKeys.Accrual;
    internal const string PaidKeyPrefix = DividendJournalKeys.Paid;
    internal const string WithholdingSettledKeyPrefix = DividendJournalKeys.WithholdingSettled;

    private readonly IManualJournalEntryDraftStore _drafts;
    private readonly ISecurityMasterQueryService _securityMaster;

    public DividendSettlementEventProducer(
        IManualJournalEntryDraftStore drafts,
        ISecurityMasterQueryService securityMaster)
    {
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _securityMaster = securityMaster ?? throw new ArgumentNullException(nameof(securityMaster));
    }

    /// <summary>The settlement leg needs the Security Master; hosts without one run accruals only.</summary>
    public static DividendSettlementEventProducer? CreateOrNull(
        IManualJournalEntryDraftStore drafts,
        ISecurityMasterQueryService? securityMaster)
        => securityMaster is null ? null : new DividendSettlementEventProducer(drafts, securityMaster);

    public Task<AutomatedJournalEventProduction> ProduceAsync(
        DividendSettlementRequest request,
        CancellationToken ct = default) => EvaluateAsync(request, null, ct);

    // Recheck one unposted draft without mistaking the draft itself for a prior settlement.
    internal async Task<AutomatedJournalEventProduction> EvaluateAsync(
        DividendSettlementRequest request, Guid? revalidatingDraftId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundProfileId);
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw new ArgumentException("Dividend accounting currency is required.", nameof(request));
        if (request.WindowEnd < request.WindowStart)
            throw new ArgumentException("Dividend window end must not precede its start.", nameof(request));

        var retained = await _drafts
            .ListAsync(request.FundProfileId, request.LedgerBookId, ct, request.TenantId, request.CompanyId)
            .ConfigureAwait(false);
        var byKey = new Dictionary<string, ManualJournalEntryDraftDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var draft in retained.Where(draft => InScope(draft, request) &&
            (draft.JournalEntryId != revalidatingDraftId || IsPosted(draft))))
        {
            if (draft.TreasuryContext?.IdempotencyKey?.Trim() is { Length: > 0 } key)
                byKey[key] = draft;
        }

        var events = new List<AutomatedJournalEvent>();
        var skipped = new List<AutomatedJournalEventProductionSkip>();
        var asOfDate = DateOnly.FromDateTime(request.AsOf.UtcDateTime);
        var actionsBySecurity = new Dictionary<Guid, IReadOnlyList<CorporateActionEffectiveState>>();

        foreach (var (key, accrual) in byKey
                     .Where(static pair => pair.Key.StartsWith(AccrualKeyPrefix, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsPosted(accrual))
                continue;

            var identity = key[AccrualKeyPrefix.Length..];
            // A retained settlement in any state is the workbench's to finish, not a new event.
            if (byKey.ContainsKey(PaidKeyPrefix + identity))
                continue;

            var receivable = accrual.Lines.FirstOrDefault(static line =>
                line.Side == AccountingTemplateLineSideDto.Debit && !string.IsNullOrWhiteSpace(line.LedgerAccountSymbol));
            var symbol = receivable?.LedgerAccountSymbol?.Trim().ToUpperInvariant() ?? "(unknown)";
            var parts = identity.Split('|', 2);
            if (parts.Length != 2 ||
                !Guid.TryParseExact(parts[0], "N", out var corpActId) ||
                receivable is null ||
                (receivable.LedgerAccountSecurityId ?? receivable.SecurityId) is not { } securityId)
            {
                skipped.Add(new AutomatedJournalEventProductionSkip(
                    symbol,
                    FormattableString.Invariant(
                        $"Posted dividend accrual {accrual.JournalEntryId:D} does not retain the corporate action, security and receivable needed to settle it.")));
                continue;
            }

            var financialAccountId = parts[1] == "-" ? null : parts[1];
            try
            {
                if (!actionsBySecurity.TryGetValue(securityId, out var states))
                {
                    var actions = await _securityMaster.GetCorporateActionsAsync(securityId, ct).ConfigureAwait(false);
                    states = CorporateActionEffectiveStateProjector.Project(actions, request.AsOf);
                    actionsBySecurity[securityId] = states;
                }

                var state = states.FirstOrDefault(candidate =>
                    candidate.Effective.CorpActId == corpActId ||
                    candidate.Timeline.Any(action => action.CorpActId == corpActId));
                if (state is null)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Corporate action {corpActId:N} behind posted accrual {accrual.JournalEntryId:D} is no longer in the Security Master; review the receivable.")));
                    continue;
                }

                if (state.IsCancelled)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Corporate action {corpActId:N} was cancelled after accrual {accrual.JournalEntryId:D} posted; reverse the accrual instead of settling it.")));
                    continue;
                }

                // The receivable carries the terms it accrued. Once those are replaced, paying it out would
                // book the old amount beside the accrual the replacement produces.
                if (state.Effective.CorpActId != corpActId)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Corporate action {corpActId:N} was replaced by {state.Effective.CorpActId:N} after accrual {accrual.JournalEntryId:D} posted; correct the accrual instead of settling it. Reverse it and accrue the replacement, or post the difference and reject the replacement's accrual.")));
                    continue;
                }

                if (state.Effective.PayDate is not { } payDate)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Corporate action {corpActId:N} has no pay date, so accrual {accrual.JournalEntryId:D} cannot be settled automatically.")));
                    continue;
                }

                // Not due yet: nothing to report until the pay date arrives.
                if (payDate > asOfDate || payDate > request.WindowEnd)
                    continue;
                if (payDate < request.WindowStart)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Accrual {accrual.JournalEntryId:D} was payable on {payDate:yyyy-MM-dd}, before this run's window; run dividend intake for the period containing that date.")));
                    continue;
                }

                var gross = receivable.Amount;
                var withholding = 0m;
                if (byKey.TryGetValue(AutomatedJournalEvent.DividendWithholdingAccrualKeyPrefix + identity, out var withholdingAccrual))
                {
                    if (IsPosted(withholdingAccrual))
                    {
                        withholding = withholdingAccrual.Lines
                            .Where(static line => line.Side == AccountingTemplateLineSideDto.Debit)
                            .Sum(static line => line.Amount);
                    }
                    else if (withholdingAccrual.Status is not (ManualJournalEntryStatusDto.Rejected
                             or ManualJournalEntryStatusDto.Reversed
                             or ManualJournalEntryStatusDto.Rebooked))
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"Withholding accrual {withholdingAccrual.JournalEntryId:D} is {withholdingAccrual.Status} and must post or be rejected before dividend {corpActId:N} can settle.")));
                        continue;
                    }
                }

                var net = gross - withholding;
                if (net <= 0m)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol,
                        FormattableString.Invariant(
                            $"Posted withholding {withholding} leaves no cash to receive on accrual {accrual.JournalEntryId:D} of {gross}.")));
                    continue;
                }

                var timestamp = new DateTimeOffset(payDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var sourceEventId = corpActId.ToString("N");
                var evidence = new[]
                {
                    new JournalEvidenceReference(
                        EvidenceId: FormattableString.Invariant($"corp-act:{corpActId:N}"),
                        Uri: FormattableString.Invariant(
                            $"/api/workstation/security-master/securities/{securityId:D}/corporate-actions/{state.Effective.CorpActId:D}"),
                        Kind: "corporate-action",
                        SourceSystem: "security-master",
                        RetainedAtUtc: request.AsOf,
                        RetainedBy: "automated-journal",
                        SubjectId: symbol),
                    new JournalEvidenceReference(
                        EvidenceId: FormattableString.Invariant($"dividend-accrual:{accrual.JournalEntryId:N}"),
                        Uri: FormattableString.Invariant($"manual-journal://{accrual.JournalEntryId:D}"),
                        Kind: "journal-entry",
                        SourceSystem: "manual-journal-workbench",
                        RetainedAtUtc: request.AsOf,
                        RetainedBy: "automated-journal",
                        SubjectId: symbol)
                };
                var withheldNote = withholding > 0m
                    ? string.Create(CultureInfo.InvariantCulture, $" net of {withholding} withheld at source")
                    : string.Empty;
                events.Add(new AutomatedJournalEvent(
                    AutomatedJournalEventKind.DividendReceived,
                    symbol,
                    net,
                    timestamp,
                    FinancialAccountId: financialAccountId,
                    Description: string.Create(
                        CultureInfo.InvariantCulture,
                        $"Dividend received for {symbol}: {net} {request.Currency.Trim().ToUpperInvariant()}{withheldNote} (paid {payDate:yyyy-MM-dd}, accrued {accrual.AccountingDate:yyyy-MM-dd})"),
                    SecurityId: securityId,
                    SourceEventId: sourceEventId,
                    EffectiveDate: payDate,
                    IdempotencyKey: PaidKeyPrefix + identity,
                    EvidenceReferences: evidence));
                if (withholding > 0m)
                {
                    events.Add(new AutomatedJournalEvent(
                        AutomatedJournalEventKind.DividendWithholdingSettled,
                        symbol,
                        withholding,
                        timestamp,
                        FinancialAccountId: financialAccountId,
                        Description: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Dividend withholding settled at source for {symbol}: {withholding} against gross {gross} (paid {payDate:yyyy-MM-dd})"),
                        SecurityId: securityId,
                        SourceEventId: sourceEventId,
                        EffectiveDate: payDate,
                        IdempotencyKey: WithholdingSettledKeyPrefix + identity,
                        EvidenceReferences: evidence));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                skipped.Add(new AutomatedJournalEventProductionSkip(
                    symbol, $"Security Master lookup failed: {ex.Message}"));
            }
        }

        return new AutomatedJournalEventProduction(events, skipped);
    }

    private static bool IsPosted(ManualJournalEntryDraftDto draft)
        => draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked;

    // Mirrors the identity the intake hashes into a draft id, so a settlement can only pair with
    // an accrual the same run scope could have created.
    private static bool InScope(ManualJournalEntryDraftDto draft, DividendSettlementRequest request)
        => string.Equals(draft.Currency?.Trim(), request.Currency.Trim(), StringComparison.OrdinalIgnoreCase)
           && string.Equals(
               draft.EntityId?.Trim() ?? string.Empty,
               request.EntityId?.Trim() ?? string.Empty,
               StringComparison.OrdinalIgnoreCase)
           && draft.LedgerBookId == request.LedgerBookId;
}
