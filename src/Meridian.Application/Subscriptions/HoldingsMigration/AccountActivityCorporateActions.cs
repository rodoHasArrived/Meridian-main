using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// Relates imported dividends and corporate actions to the Security Master's own record of them. A
/// corporate action reaches the ledger through its corporate-action case, so an imported row never
/// posts one; and a dividend that a case already covers in the same book is not posted a second time.
/// </summary>
internal sealed class AccountActivityCorporateActions(
    ISecurityCorporateActionsQueryService? actions, ICorporateActionOperationsStore? cases,
    string tenantId, string companyId, Guid ledgerBookId)
{
    private const int MaxCases = 500;
    /// <summary>Brokers book an action on or a few days after its ex- or pay-date.</summary>
    private const int BookingLagDays = 10;

    private static readonly HashSet<string> CashDividends = new(StringComparer.OrdinalIgnoreCase)
    {
        CorporateActionEventTypes.Dividend, CorporateActionEventTypes.SpecialDividend, CorporateActionEventTypes.ReturnOfCapital
    };

    private readonly Dictionary<Guid, IReadOnlyList<CorporateActionDto>> _actions = [];
    private readonly Dictionary<Guid, IReadOnlyList<CorporateActionProcessingCaseDto>> _cases = [];

    /// <summary>The recorded action a dividend matches, and why the dividend must not be journaled here (or null).</summary>
    public async Task<(Guid? CorporateActionId, ActivityJournalFinding? Held)> CheckDividendAsync(StagedActivityRow row, Guid? securityId, CancellationToken ct)
    {
        if (securityId is not { } security)
            return (null, cases is null ? null : new("CorporateActionNotChecked",
                "The instrument is not matched to a security, so it cannot be shown that no corporate-action case already accounts for this dividend. Preview on a Security Master identity basis."));
        var matches = (await ActionsAsync(security, ct)).Where(a => CashDividends.Contains(a.EventType) && Covers(a, row)).ToArray();
        if (matches.Length > 0)
        {
            var open = await CasesAsync(security, ct);
            var owner = open.FirstOrDefault(c => matches.Any(a => a.CorpActId == c.CorporateActionId)
                && Guid.TryParse(c.Scope.LedgerBookId, out var book) && book == ledgerBookId
                && c.State is not (CorporateActionCaseStates.Cancelled or CorporateActionCaseStates.Superseded));
            if (owner is not null)
                return (owner.CorporateActionId, new("CorporateActionCaseOwnsPosting",
                    $"Corporate-action case {owner.CaseId:D} ({owner.State}) already accounts for this dividend in the same book. Posting the import too would count the cash twice."));
            if (open.Count >= MaxCases)
                return (null, new("CorporateActionCasesIncomplete",
                    $"The security has at least {MaxCases} corporate-action cases, so it cannot be shown that none of them covers this dividend."));
        }
        return (matches.Length == 1 ? matches[0].CorpActId : null, null);
    }

    /// <summary>Why a corporate-action row is held, and the recorded action it matches (if one does).</summary>
    public async Task<(Guid? CorporateActionId, ActivityJournalFinding Held)> CheckActionAsync(StagedActivityRow row, Guid? securityId, CancellationToken ct)
    {
        if (securityId is not { } security || actions is null)
            return (null, new("CorporateActionNotChecked",
                "The instrument is not matched to a security, so the action cannot be compared with the Security Master. Record it there and post it through its corporate-action case."));
        var matches = (await ActionsAsync(security, ct)).Where(a => (!CashDividends.Contains(a.EventType) || a.EventType == CorporateActionEventTypes.ReturnOfCapital) && Covers(a, row)).ToArray();
        if (matches.Length == 0)
            return (null, new("CorporateActionNotRecorded",
                "The Security Master records no corporate action for this security around this date. Record it there, then post it through its corporate-action case."));
        if (matches.Length > 1)
            return (null, new("CorporateActionAmbiguous",
                $"{matches.Length} recorded corporate actions fall around this date; decide which one applies in the corporate-action workbench."));
        var action = matches[0];
        if (row is { SplitFrom: { } from, SplitTo: { } to } && action.SplitRatio is { } ratio && ratio * from != to)
            return (action.CorpActId, new("CorporateActionTermsDiffer", string.Create(CultureInfo.InvariantCulture,
                $"The source states {to} for {from}; the Security Master records a ratio of {ratio} for {action.EventType} {action.CorpActId:D} (ex-date {action.ExDate:yyyy-MM-dd}).")));
        return (action.CorpActId, new("CorporateActionCaseRequired", string.Create(CultureInfo.InvariantCulture,
            $"Recorded as {action.EventType} {action.CorpActId:D} (ex-date {action.ExDate:yyyy-MM-dd}). Its effect on lots and cost is posted through the corporate-action case, not from this file.")));
    }

    private static bool Covers(CorporateActionDto action, StagedActivityRow row)
    {
        var last = (action.PayDate > action.ExDate ? action.PayDate.Value : action.ExDate).AddDays(BookingLagDays);
        bool In(DateOnly? date) => date >= action.ExDate && date <= last;
        return In(row.TradeDate) || In(row.SettlementDate);
    }

    private async Task<IReadOnlyList<CorporateActionDto>> ActionsAsync(Guid security, CancellationToken ct)
    {
        if (actions is null)
            return [];
        if (!_actions.TryGetValue(security, out var known))
            _actions[security] = known = await actions.GetEffectiveCorporateActionsAsync(security, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        return known;
    }

    private async Task<IReadOnlyList<CorporateActionProcessingCaseDto>> CasesAsync(Guid security, CancellationToken ct)
    {
        if (cases is null)
            return [];
        if (!_cases.TryGetValue(security, out var known))
            _cases[security] = known = await cases.ListCasesAsync(tenantId, companyId, security, null, MaxCases, ct).ConfigureAwait(false);
        return known;
    }
}
