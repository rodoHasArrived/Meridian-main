using System.Text.Json.Serialization;

namespace Meridian.Application.FundStructure;

/// <summary>A sleeve's analytical capital budget within one parent portfolio or fund account.</summary>
public sealed record SleeveCapitalBudget(string SleeveId, decimal BudgetAmount);

/// <summary>
/// A virtual move of budget from one sleeve to another. It changes how the parent's capital is
/// earmarked; it moves no cash and creates no account.
/// </summary>
public sealed record SleeveCapitalTransfer(string TransferId, string FromSleeveId, string ToSleeveId, decimal Amount);

/// <summary>A sleeve asking to earmark part of the parent's settled cash for a pending use.</summary>
public sealed record SleeveCapitalReservationRequest(string RequestId, string SleeveId, decimal Amount, DateTimeOffset RequestedAt);

/// <summary>
/// The parent's observed cash and the sleeve budgets, transfers and reservation requests to plan.
/// </summary>
/// <param name="ParentScopeId">Portfolio or fund account whose settled cash the sleeves share.</param>
/// <param name="Currency">Currency of the cash, budgets and requests.</param>
/// <param name="SettledCash">
/// Settled cash observed in the parent, or <see langword="null"/> when it is not known. Pending
/// settlements, forecast contributions and uncalled commitments do not belong here.
/// </param>
/// <param name="Budgets">One analytical budget per sleeve.</param>
/// <param name="Transfers">Virtual budget moves between sleeves, applied before any reservation.</param>
/// <param name="ExistingReservations">Reservations already held, which count against cash and budget first.</param>
/// <param name="Requests">New reservation requests to grant or refuse.</param>
public sealed record SleeveCapitalReservationPlanRequest(
    string ParentScopeId,
    string Currency,
    decimal? SettledCash,
    IReadOnlyList<SleeveCapitalBudget> Budgets,
    IReadOnlyList<SleeveCapitalTransfer>? Transfers,
    IReadOnlyList<SleeveCapitalReservationRequest>? ExistingReservations,
    IReadOnlyList<SleeveCapitalReservationRequest> Requests);

[JsonConverter(typeof(JsonStringEnumConverter<SleeveCapitalReservationOutcome>))]
public enum SleeveCapitalReservationOutcome
{
    Granted = 0,
    RefusedSleeveBudget = 1,
    RefusedParentCash = 2,
    RefusedDuplicate = 3,
    RefusedInvalid = 4,
    NotEvaluated = 5,
}

public sealed record SleeveCapitalReservationDecision(
    string RequestId,
    string SleeveId,
    decimal Amount,
    SleeveCapitalReservationOutcome Outcome,
    string Reason);

/// <summary>One sleeve's budget, how transfers changed it, and how much of it is reserved.</summary>
public sealed record SleeveCapitalPosition(
    string SleeveId,
    decimal OpeningBudget,
    decimal TransfersIn,
    decimal TransfersOut,
    decimal Budget,
    decimal Reserved,
    decimal Unreserved,
    decimal? Utilization);

public sealed record SleeveCapitalPlanDiagnostic(string Code, string Message);

/// <summary>
/// Result of planning sleeve reservations against one parent's settled cash. Reservations are
/// analytical earmarks: they move no cash, open no account and authorize no order.
/// </summary>
public sealed record SleeveCapitalReservationPlan(
    string ParentScopeId,
    string Currency,
    string Policy,
    bool IsBlocked,
    decimal? SettledCash,
    decimal TotalBudget,
    decimal TotalReserved,
    decimal? UnreservedCash,
    decimal? BudgetOverCash,
    IReadOnlyList<SleeveCapitalPosition> Sleeves,
    IReadOnlyList<SleeveCapitalReservationDecision> Decisions,
    IReadOnlyList<SleeveCapitalPlanDiagnostic> Diagnostics);

/// <summary>
/// Plans internal strategy-sleeve capital: applies virtual budget transfers, then grants
/// reservations only while both the sleeve's budget and the parent's unreserved settled cash cover
/// them, so two sleeves cannot both spend the same dollar.
/// </summary>
/// <remarks>
/// <para>Policy <c>no-over-reservation-all-or-nothing-v1</c>. Existing reservations are applied
/// first and only reported if they already exceed a limit. New requests are evaluated in
/// (requested-at, request id) order; each is granted in full or refused in full with the limit that
/// refused it. A request identifier seen before is refused as a duplicate.</para>
/// <para>Unknown parent cash blocks every new reservation rather than being treated as zero or as
/// unlimited. Budgets may add up to more than the cash; that is reported, since reservations, not
/// budgets, are what consume cash.</para>
/// </remarks>
public static class SleeveCapitalReservationPlanner
{
    public const string Policy = "no-over-reservation-all-or-nothing-v1";

    public static SleeveCapitalReservationPlan Plan(SleeveCapitalReservationPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ParentScopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Currency);
        var currency = request.Currency.Trim().ToUpperInvariant();
        if (request.SettledCash is < 0m)
            throw new ArgumentException("Settled cash cannot be negative; an overdraft is a financing question, not a sleeve budget.", nameof(request));

        if ((request.Transfers ?? []).Any(static item => item is null)
            || (request.ExistingReservations ?? []).Any(static item => item is null)
            || (request.Requests ?? []).Any(static item => item is null))
            throw new ArgumentException("A transfer or reservation in the request is empty.", nameof(request));

        var opening = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var item in request.Budgets ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.SleeveId))
                throw new ArgumentException("Every budget needs a sleeve.", nameof(request));
            if (item.BudgetAmount < 0m)
                throw new ArgumentException($"Sleeve '{item.SleeveId.Trim()}' has a negative budget.", nameof(request));
            if (!opening.TryAdd(item.SleeveId.Trim(), item.BudgetAmount))
                throw new ArgumentException($"Sleeve '{item.SleeveId.Trim()}' has more than one budget.", nameof(request));
        }
        if (opening.Count == 0)
            throw new ArgumentException("A reservation plan needs at least one sleeve budget.", nameof(request));

        var diagnostics = new List<SleeveCapitalPlanDiagnostic>();
        var budget = new Dictionary<string, decimal>(opening, StringComparer.Ordinal);
        var transfersIn = opening.Keys.ToDictionary(static id => id, static _ => 0m, StringComparer.Ordinal);
        var transfersOut = opening.Keys.ToDictionary(static id => id, static _ => 0m, StringComparer.Ordinal);
        var transferIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transfer in (request.Transfers ?? []).OrderBy(static transfer => transfer.TransferId?.Trim(), StringComparer.Ordinal))
        {
            var id = transfer.TransferId?.Trim() ?? string.Empty;
            var from = transfer.FromSleeveId?.Trim() ?? string.Empty;
            var to = transfer.ToSleeveId?.Trim() ?? string.Empty;
            if (id.Length == 0 || !transferIds.Add(id))
                throw new ArgumentException($"Transfer '{id}' is missing an identifier or appears more than once.", nameof(request));
            if (!budget.ContainsKey(from) || !budget.ContainsKey(to) || from == to)
                throw new ArgumentException($"Transfer '{id}' must move budget between two different budgeted sleeves.", nameof(request));
            if (transfer.Amount <= 0m)
                throw new ArgumentException($"Transfer '{id}' must move a positive amount.", nameof(request));
            if (transfer.Amount > budget[from])
                throw new ArgumentException($"Transfer '{id}' moves {transfer.Amount} but sleeve '{from}' has a budget of {budget[from]}.", nameof(request));
            budget[from] -= transfer.Amount;
            budget[to] += transfer.Amount;
            transfersOut[from] += transfer.Amount;
            transfersIn[to] += transfer.Amount;
        }

        var reserved = opening.Keys.ToDictionary(static id => id, static _ => 0m, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in request.ExistingReservations ?? [])
        {
            var id = existing.RequestId?.Trim() ?? string.Empty;
            var sleeve = existing.SleeveId?.Trim() ?? string.Empty;
            if (id.Length == 0 || !seen.Add(id))
                throw new ArgumentException($"Existing reservation '{id}' is missing an identifier or appears more than once.", nameof(request));
            if (!reserved.ContainsKey(sleeve) || existing.Amount <= 0m)
                throw new ArgumentException($"Existing reservation '{id}' must hold a positive amount for a budgeted sleeve.", nameof(request));
            reserved[sleeve] += existing.Amount;
        }

        foreach (var sleeve in reserved.Where(pair => pair.Value > budget[pair.Key]).Select(static pair => pair.Key).Order(StringComparer.Ordinal))
            diagnostics.Add(new("sleeve.capital.budget-exceeded",
                $"Sleeve '{sleeve}' already reserves {reserved[sleeve]} against a budget of {budget[sleeve]}; it can reserve nothing more."));
        var totalExisting = reserved.Values.Sum();
        if (request.SettledCash is { } cashKnown && totalExisting > cashKnown)
            diagnostics.Add(new("sleeve.capital.cash-over-reserved",
                $"Existing reservations of {totalExisting} exceed settled cash of {cashKnown}; no new reservation can be granted."));

        var decisions = new List<SleeveCapitalReservationDecision>();
        var isBlocked = request.SettledCash is null;
        if (isBlocked)
            diagnostics.Add(new("sleeve.capital.cash-unknown",
                "The parent's settled cash is not known, so no reservation was evaluated. Unknown cash is neither zero nor unlimited."));

        foreach (var candidate in (request.Requests ?? [])
            .OrderBy(static candidate => candidate.RequestedAt)
            .ThenBy(static candidate => candidate.RequestId?.Trim(), StringComparer.Ordinal))
        {
            var id = candidate.RequestId?.Trim() ?? string.Empty;
            var sleeve = candidate.SleeveId?.Trim() ?? string.Empty;
            SleeveCapitalReservationDecision Decide(SleeveCapitalReservationOutcome outcome, string reason) =>
                new(id, sleeve, candidate.Amount, outcome, reason);

            if (id.Length == 0 || !reserved.ContainsKey(sleeve) || candidate.Amount <= 0m)
            {
                decisions.Add(Decide(SleeveCapitalReservationOutcome.RefusedInvalid,
                    "A reservation needs an identifier, a budgeted sleeve and a positive amount."));
                continue;
            }
            if (!seen.Add(id))
            {
                decisions.Add(Decide(SleeveCapitalReservationOutcome.RefusedDuplicate,
                    "This reservation identifier is already held or appears earlier; it was counted once."));
                continue;
            }
            if (isBlocked)
            {
                decisions.Add(Decide(SleeveCapitalReservationOutcome.NotEvaluated, "Parent settled cash is unknown."));
                continue;
            }

            var sleeveRoom = budget[sleeve] - reserved[sleeve];
            var cashRoom = request.SettledCash!.Value - reserved.Values.Sum();
            if (candidate.Amount > sleeveRoom)
            {
                decisions.Add(Decide(SleeveCapitalReservationOutcome.RefusedSleeveBudget,
                    $"Sleeve '{sleeve}' has {Math.Max(sleeveRoom, 0m)} of budget unreserved; {candidate.Amount} was requested."));
                continue;
            }
            if (candidate.Amount > cashRoom)
            {
                decisions.Add(Decide(SleeveCapitalReservationOutcome.RefusedParentCash,
                    $"The parent has {Math.Max(cashRoom, 0m)} of settled cash unreserved; {candidate.Amount} was requested. Granting it would spend cash another sleeve already holds."));
                continue;
            }

            reserved[sleeve] += candidate.Amount;
            decisions.Add(Decide(SleeveCapitalReservationOutcome.Granted,
                "Reserved within the sleeve budget and the parent's unreserved settled cash. No cash moved and no order is authorized."));
        }

        var totalBudget = budget.Values.Sum();
        var totalReserved = reserved.Values.Sum();
        decimal? overCash = request.SettledCash is { } cash && totalBudget > cash ? totalBudget - cash : null;
        if (overCash is { } over)
            diagnostics.Add(new("sleeve.capital.budgets-exceed-cash",
                $"Sleeve budgets total {totalBudget}, {over} more than settled cash. Reservations are capped by cash, so not every budget can be used at once."));

        var positions = opening.Keys.Order(StringComparer.Ordinal).Select(id => new SleeveCapitalPosition(
            id, opening[id], transfersIn[id], transfersOut[id], budget[id], reserved[id], budget[id] - reserved[id],
            budget[id] > 0m ? Math.Round(reserved[id] / budget[id], 6, MidpointRounding.ToEven) : null)).ToArray();

        return new SleeveCapitalReservationPlan(request.ParentScopeId.Trim(), currency, Policy, isBlocked,
            request.SettledCash, totalBudget, totalReserved,
            request.SettledCash is { } settled ? settled - totalReserved : null,
            overCash, positions, decisions, diagnostics);
    }
}
