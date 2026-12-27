using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>How firmly a cash movement in a capital liquidity ladder is established.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FundLiquidityCertainty>))]
public enum FundLiquidityCertainty
{
    /// <summary>Bank-confirmed cash already in the settled balance.</summary>
    Confirmed = 0,

    /// <summary>Owed under a dealt, declared or called obligation with a due date that has not passed.</summary>
    Contractual = 1,

    /// <summary>Expected but not yet owed: an unconfirmed subscription, an undealt redemption request, or an overdue receivable.</summary>
    Anticipated = 2,

    /// <summary>Capacity that can become cash only after a further action, such as uncalled commitment. Never in a balance.</summary>
    Contingent = 3,
}

/// <summary>The bank-confirmed cash balance in one currency at the close of the as-of date. A <see langword="null"/> amount is unavailable, not zero.</summary>
public sealed record FundSettledCashBalance(string Currency, decimal? Amount, string Source);

/// <summary>One investor's total commitment to the vehicle, in the commitment currency.</summary>
public sealed record FundCapitalCommitmentPosition(string CommitmentId, string InvestorId, string Currency, decimal TotalCommitment);

/// <summary>A capital call issued against one commitment, payable by <see cref="DueDate"/>.</summary>
public sealed record FundCapitalCallNotice(string CallId, string CommitmentId, DateOnly DueDate, decimal CalledAmount);

/// <summary>
/// A bank-confirmed receipt against a capital call, on or before the as-of date. It is already
/// inside the settled cash balance; the ladder only uses it to reduce what is still owed.
/// </summary>
public sealed record FundCapitalCallReceipt(string ReceiptId, string CallId, DateOnly ReceivedDate, decimal Amount);

/// <summary>A subscription whose cash has not been confirmed, expected on <see cref="ExpectedDate"/>.</summary>
public sealed record FundPendingSubscription(string OrderId, string InvestorId, string Currency, DateOnly ExpectedDate, decimal Amount);

[JsonConverter(typeof(JsonStringEnumConverter<FundRedemptionObligationStatus>))]
public enum FundRedemptionObligationStatus
{
    /// <summary>Requested but not yet dealt; the amount is an estimate or unknown.</summary>
    Requested = 0,

    /// <summary>Dealt at a strike: the proceeds are a payable of a known amount.</summary>
    Dealt = 1,
}

/// <summary>
/// Redemption proceeds the vehicle will pay. A dealt redemption carries the struck proceeds; a
/// requested one may carry an estimate, or <see langword="null"/> when it cannot yet be priced.
/// </summary>
public sealed record FundRedemptionObligation(
    string ObligationId,
    string InvestorId,
    string Currency,
    FundRedemptionObligationStatus Status,
    DateOnly PaymentDueDate,
    decimal? Amount);

/// <summary>A declared distribution payable on <see cref="PaymentDate"/>.</summary>
public sealed record FundDistributionPayable(string DistributionId, string Currency, DateOnly PaymentDate, decimal Amount);

/// <summary>
/// Any other dated cash movement the caller knows of, such as an investment settlement or a fee
/// payable. <see cref="Amount"/> is signed: positive in, negative out.
/// </summary>
public sealed record FundScheduledCashflow(
    string CashflowId,
    string Currency,
    DateOnly Date,
    decimal Amount,
    FundLiquidityCertainty Certainty,
    string Category);

/// <summary>Everything one capital liquidity ladder is built from.</summary>
/// <param name="AsOf">Settled cash is the balance at the close of this date; receipts after it are refused.</param>
/// <param name="HorizonEnd">Flows after this date are listed but kept out of the ladder rows.</param>
public sealed record FundCapitalLiquidityRequest(
    string FundId,
    DateOnly AsOf,
    DateOnly HorizonEnd,
    IReadOnlyList<FundSettledCashBalance> SettledCash,
    IReadOnlyList<FundCapitalCommitmentPosition>? Commitments = null,
    IReadOnlyList<FundCapitalCallNotice>? Calls = null,
    IReadOnlyList<FundCapitalCallReceipt>? Receipts = null,
    IReadOnlyList<FundPendingSubscription>? PendingSubscriptions = null,
    IReadOnlyList<FundRedemptionObligation>? Redemptions = null,
    IReadOnlyList<FundDistributionPayable>? Distributions = null,
    IReadOnlyList<FundScheduledCashflow>? OtherCashflows = null);

[JsonConverter(typeof(JsonStringEnumConverter<FundLiquidityLadderStatus>))]
public enum FundLiquidityLadderStatus
{
    /// <summary>Settled cash and every flow amount are known.</summary>
    Complete = 0,

    /// <summary>Settled cash is known but an anticipated amount is not, so the anticipated balance is not stated.</summary>
    Incomplete = 1,

    /// <summary>Settled cash is unavailable, so no balance is stated; flows are still listed.</summary>
    Blocked = 2,
}

/// <summary>One dated movement in the ladder, with the source it came from.</summary>
/// <param name="ScheduledDate">The date the source names.</param>
/// <param name="LadderDate">The as-of date for anything already due, otherwise the scheduled date.</param>
/// <param name="Amount">Signed: positive in, negative out. <see langword="null"/> when unknown.</param>
/// <param name="Overdue">The scheduled date is on or before the as-of date and the movement is still open.</param>
public sealed record FundLiquidityFlow(
    string SourceKind,
    string SourceId,
    string? InvestorId,
    DateOnly ScheduledDate,
    DateOnly LadderDate,
    FundLiquidityCertainty Certainty,
    decimal? Amount,
    bool Overdue,
    bool WithinHorizon,
    string Note);

/// <summary>
/// One ladder date. Balances are cumulative from settled cash:
/// <c>ConfirmedOnly</c> = settled − contractual outflows (nobody pays in);
/// <c>Contractual</c> = ConfirmedOnly + contractual inflows;
/// <c>Anticipated</c> = Contractual + anticipated inflows − anticipated outflows.
/// </summary>
public sealed record FundLiquidityLadderRow(
    DateOnly Date,
    decimal ContractualInflows,
    decimal ContractualOutflows,
    decimal AnticipatedInflows,
    decimal AnticipatedOutflows,
    decimal? ConfirmedOnlyBalance,
    decimal? ContractualBalance,
    decimal? AnticipatedBalance);

/// <summary>Where one commitment stands: called, funded, uncalled, owed and unfunded.</summary>
/// <param name="CalledUnpaid">Called − funded, never below zero; excess receipts are reported, not netted.</param>
/// <param name="Unfunded">Uncalled plus called-unpaid. An over-funded call's excess is not netted against it.</param>
public sealed record FundCommitmentFundingLine(
    string CommitmentId,
    string InvestorId,
    decimal TotalCommitment,
    decimal Called,
    decimal Funded,
    decimal Uncalled,
    decimal CalledUnpaid,
    decimal OverdueCalledUnpaid,
    decimal Unfunded);

/// <summary>A balance measure that falls below zero inside the horizon.</summary>
/// <param name="Measure"><c>confirmed-only</c>, <c>contractual</c> or <c>anticipated</c>.</param>
/// <param name="Shortfall">The deepest negative balance, as a positive amount.</param>
public sealed record FundLiquidityGap(string Measure, DateOnly FirstShortfallDate, DateOnly DeepestShortfallDate, decimal Shortfall);

/// <summary>The ladder for one currency. No amount is ever converted between currencies.</summary>
/// <param name="Uncalled">
/// Contingent capacity only: it is not cash and is in no balance. The sum of each commitment's
/// uncalled amount floored at zero, so one investor's over-call never nets against another's capacity.
/// </param>
public sealed record FundCurrencyLiquidityLadder(
    string Currency,
    FundLiquidityLadderStatus Status,
    decimal? SettledCash,
    string? SettledCashSource,
    decimal TotalCommitment,
    decimal Called,
    decimal Funded,
    decimal Uncalled,
    decimal CalledUnpaid,
    decimal Unfunded,
    IReadOnlyList<FundCommitmentFundingLine> Commitments,
    IReadOnlyList<FundLiquidityFlow> Flows,
    IReadOnlyList<FundLiquidityLadderRow> Rows,
    IReadOnlyList<FundLiquidityGap> Gaps,
    IReadOnlyList<FundDealingDiagnostic> Diagnostics);

/// <summary>A native-currency capital liquidity ladder for one vehicle.</summary>
/// <param name="InputDigest">SHA-256 of the canonical inputs, so a retained ladder can be matched to what built it.</param>
public sealed record FundCapitalLiquidityLadder(
    string FundId,
    DateOnly AsOf,
    DateOnly HorizonEnd,
    string Method,
    IReadOnlyList<FundCurrencyLiquidityLadder> Currencies,
    string InputDigest);

/// <summary>
/// Lays dated capital activity beside settled cash so a treasurer can see when outflows owed to
/// investors outrun the cash that is actually there.
/// </summary>
/// <remarks>
/// <para>Method <c>capital-activity-liquidity-ladder-v1</c>. Each currency is laddered on its own;
/// nothing is converted. Settled cash is the confirmed balance at the close of the as-of date and
/// already includes every confirmed capital-call receipt, so receipts only reduce what is still owed
/// on a call and are never added to cash a second time.</para>
/// <para>Certainty tiers. Contractual: dealt redemption proceeds, declared distributions, called
/// capital not yet received whose due date is still ahead, and caller-supplied contractual flows.
/// Anticipated: unconfirmed subscriptions, undealt redemption requests, and any inflow whose date
/// has already passed (it is owed but its collection is not established). Overdue outflows stay
/// contractual at the as-of date because they are still owed. Contingent: uncalled commitment,
/// reported per commitment and never added to a balance; calling it needs a notice the ladder does
/// not issue.</para>
/// <para>The ladder fails closed. A currency with flows but no settled balance, or a balance of
/// unknown amount, is blocked: flows are listed and no balance is stated. An undealt redemption with
/// no estimate leaves the anticipated balance unstated. Duplicated identifiers, receipts for unknown
/// calls, calls on unknown commitments, receipts after the as-of date and amounts beyond currency
/// precision are refused. The result is a preview; it issues no call, posts no payable and moves no cash.</para>
/// </remarks>
public static class FundCapitalLiquidityLadderBuilder
{
    public const string Method = "capital-activity-liquidity-ladder-v1";

    public static FundCapitalLiquidityLadder Build(FundCapitalLiquidityRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FundId);
        if (request.HorizonEnd < request.AsOf)
            throw new ArgumentException("The horizon must end on or after the as-of date.", nameof(request));

        var fundId = request.FundId.Trim();
        var cash = NormalizeCash(request.SettledCash);
        var commitments = NormalizeCommitments(request.Commitments);
        var calls = NormalizeCalls(request.Calls, commitments);
        var receipts = NormalizeReceipts(request.Receipts, calls, commitments, request.AsOf);
        var subscriptions = NormalizePendingSubscriptions(request.PendingSubscriptions);
        var redemptions = NormalizeRedemptions(request.Redemptions);
        var distributions = NormalizeDistributions(request.Distributions);
        var others = NormalizeOthers(request.OtherCashflows);
        var digest = ComputeDigest(fundId, request, cash, commitments, calls, receipts, subscriptions, redemptions, distributions, others);

        var flows = new List<(string Currency, FundLiquidityFlow Flow)>();
        var fundingLines = new List<(string Currency, FundCommitmentFundingLine Line)>();
        var diagnostics = new Dictionary<string, List<FundDealingDiagnostic>>(StringComparer.Ordinal);
        void Diagnose(string currency, string code, string message)
        {
            if (!diagnostics.TryGetValue(currency, out var list))
                diagnostics[currency] = list = [];
            list.Add(new FundDealingDiagnostic(code, message));
        }

        foreach (var commitment in commitments.Values.OrderBy(static item => item.CommitmentId, StringComparer.Ordinal))
        {
            var own = calls.Values.Where(call => call.CommitmentId == commitment.CommitmentId)
                .OrderBy(static call => call.DueDate).ThenBy(static call => call.CallId, StringComparer.Ordinal).ToArray();
            var called = 0m;
            var funded = 0m;
            var calledUnpaid = 0m;
            var overdueUnpaid = 0m;
            foreach (var call in own)
            {
                var received = receipts.Where(receipt => receipt.CallId == call.CallId).Sum(static receipt => receipt.Amount);
                called += call.CalledAmount;
                funded += received;
                if (received > call.CalledAmount)
                    Diagnose(commitment.Currency, "fund.liquidity.call-overfunded",
                        $"Call '{call.CallId}' received {received} against {call.CalledAmount} called; the {received - call.CalledAmount} excess is in settled cash but is not owed back or forward by this ladder.");
                var open = Math.Max(0m, call.CalledAmount - received);
                if (open == 0m)
                    continue;
                calledUnpaid += open;
                var overdue = call.DueDate <= request.AsOf;
                if (overdue)
                {
                    overdueUnpaid += open;
                    Diagnose(commitment.Currency, "fund.liquidity.call-overdue",
                        $"Call '{call.CallId}' has {open} unpaid at the close of its due date {call.DueDate:yyyy-MM-dd}; it is shown as anticipated because its collection is not established.");
                }

                flows.Add((commitment.Currency, Flow("capital-call", call.CallId, commitment.InvestorId, call.DueDate, open,
                    overdue ? FundLiquidityCertainty.Anticipated : FundLiquidityCertainty.Contractual,
                    overdue ? "Called and unpaid at the close of the due date." : "Called and not yet received.")));
            }

            if (called > commitment.TotalCommitment)
                Diagnose(commitment.Currency, "fund.liquidity.commitment-overcalled",
                    $"Commitment '{commitment.CommitmentId}' has {called} called against a {commitment.TotalCommitment} commitment; uncalled is shown as {commitment.TotalCommitment - called}.");

            fundingLines.Add((commitment.Currency, new FundCommitmentFundingLine(
                commitment.CommitmentId,
                commitment.InvestorId,
                commitment.TotalCommitment,
                called,
                funded,
                commitment.TotalCommitment - called,
                calledUnpaid,
                overdueUnpaid,
                commitment.TotalCommitment - called + calledUnpaid)));
        }

        foreach (var subscription in subscriptions)
            flows.Add((subscription.Currency, Flow("pending-subscription", subscription.OrderId, subscription.InvestorId,
                subscription.ExpectedDate, subscription.Amount, FundLiquidityCertainty.Anticipated,
                "Subscription cash not confirmed; no units are issued on it.")));

        foreach (var redemption in redemptions)
        {
            var dealt = redemption.Status == FundRedemptionObligationStatus.Dealt;
            flows.Add((redemption.Currency, Flow(dealt ? "redemption-payable" : "redemption-request", redemption.ObligationId,
                redemption.InvestorId, redemption.PaymentDueDate, -redemption.Amount,
                dealt ? FundLiquidityCertainty.Contractual : FundLiquidityCertainty.Anticipated,
                dealt ? "Dealt redemption proceeds owed." : "Requested, not dealt; the amount is an estimate.")));
        }

        foreach (var distribution in distributions)
            flows.Add((distribution.Currency, Flow("distribution-payable", distribution.DistributionId, null,
                distribution.PaymentDate, -distribution.Amount, FundLiquidityCertainty.Contractual, "Declared distribution payable.")));

        foreach (var other in others)
            flows.Add((other.Currency, Flow("scheduled-" + other.Category, other.CashflowId, null, other.Date, other.Amount,
                other.Amount > 0m && other.Date <= request.AsOf ? FundLiquidityCertainty.Anticipated : other.Certainty,
                other.Amount > 0m && other.Date <= request.AsOf ? "Inflow already due and not confirmed." : "Caller-supplied scheduled cash flow.")));

        var currencies = cash.Keys
            .Concat(flows.Select(static item => item.Currency))
            .Concat(fundingLines.Select(static item => item.Currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        var ladders = new List<FundCurrencyLiquidityLadder>();
        foreach (var currency in currencies)
        {
            var own = flows.Where(item => item.Currency == currency).Select(static item => item.Flow)
                .OrderBy(static flow => flow.LadderDate).ThenBy(static flow => flow.SourceKind, StringComparer.Ordinal)
                .ThenBy(static flow => flow.SourceId, StringComparer.Ordinal).ToArray();
            var lines = fundingLines.Where(item => item.Currency == currency).Select(static item => item.Line).ToArray();
            var currencyDiagnostics = diagnostics.GetValueOrDefault(currency) ?? [];
            cash.TryGetValue(currency, out var balance);

            // A currency that only carries commitments has nothing to ladder; a missing balance there blocks nothing.
            var nothingToLadder = balance is null && own.Length == 0;
            var blocked = balance?.Amount is null && !nothingToLadder;
            if (balance is null && !nothingToLadder)
                currencyDiagnostics.Add(new("fund.liquidity.settled-cash-missing",
                    $"No settled {currency} cash balance was supplied. A missing balance is not zero, so no {currency} balance is stated."));
            else if (balance is { Amount: null })
                currencyDiagnostics.Add(new("fund.liquidity.settled-cash-unavailable",
                    $"The settled {currency} cash balance from '{balance.Source}' is unavailable, so no {currency} balance is stated."));

            var inHorizon = own.Where(static flow => flow.WithinHorizon).ToArray();
            var unpriced = inHorizon.Where(static flow => flow.Amount is null).ToArray();
            var anticipatedUnknown = unpriced.Length > 0;
            foreach (var flow in unpriced)
                currencyDiagnostics.Add(new("fund.liquidity.redemption-unpriced",
                    $"Redemption request '{flow.SourceId}' has no estimated proceeds, so the anticipated {currency} balance is not stated."));
            if (own.Any(static flow => !flow.WithinHorizon))
                currencyDiagnostics.Add(new("fund.liquidity.beyond-horizon",
                    $"{own.Count(static flow => !flow.WithinHorizon)} {currency} flow(s) fall after {request.HorizonEnd:yyyy-MM-dd} and are listed but not laddered."));

            var dates = nothingToLadder ? Array.Empty<DateOnly>() : inHorizon.Select(static flow => flow.LadderDate).Append(request.AsOf).Distinct().Order().ToArray();
            var rows = new List<FundLiquidityLadderRow>();
            decimal confirmedOnly = balance?.Amount ?? 0m, contractual = confirmedOnly, anticipated = confirmedOnly;
            foreach (var date in dates)
            {
                var day = inHorizon.Where(flow => flow.LadderDate == date).ToArray();
                var contractualIn = day.Where(static flow => flow.Certainty == FundLiquidityCertainty.Contractual && flow.Amount > 0m).Sum(static flow => flow.Amount!.Value);
                var contractualOut = -day.Where(static flow => flow.Certainty == FundLiquidityCertainty.Contractual && flow.Amount < 0m).Sum(static flow => flow.Amount!.Value);
                var anticipatedIn = day.Where(static flow => flow.Certainty == FundLiquidityCertainty.Anticipated && flow.Amount > 0m).Sum(static flow => flow.Amount!.Value);
                var anticipatedOut = -day.Where(static flow => flow.Certainty == FundLiquidityCertainty.Anticipated && flow.Amount < 0m).Sum(static flow => flow.Amount!.Value);
                confirmedOnly -= contractualOut;
                contractual += contractualIn - contractualOut;
                anticipated += contractualIn - contractualOut + anticipatedIn - anticipatedOut;
                rows.Add(new FundLiquidityLadderRow(date, contractualIn, contractualOut, anticipatedIn, anticipatedOut,
                    blocked ? null : confirmedOnly,
                    blocked ? null : contractual,
                    blocked || anticipatedUnknown ? null : anticipated));
            }

            var gaps = new List<FundLiquidityGap>();
            var uncalled = lines.Sum(static line => Math.Max(0m, line.Uncalled));
            AddGap("confirmed-only", static row => row.ConfirmedOnlyBalance);
            AddGap("contractual", static row => row.ContractualBalance);
            AddGap("anticipated", static row => row.AnticipatedBalance);

            ladders.Add(new FundCurrencyLiquidityLadder(
                currency,
                blocked ? FundLiquidityLadderStatus.Blocked : anticipatedUnknown ? FundLiquidityLadderStatus.Incomplete : FundLiquidityLadderStatus.Complete,
                balance?.Amount,
                balance?.Source,
                lines.Sum(static line => line.TotalCommitment),
                lines.Sum(static line => line.Called),
                lines.Sum(static line => line.Funded),
                uncalled,
                lines.Sum(static line => line.CalledUnpaid),
                lines.Sum(static line => line.Unfunded),
                lines,
                own,
                rows,
                gaps,
                currencyDiagnostics));

            void AddGap(string measure, Func<FundLiquidityLadderRow, decimal?> select)
            {
                var negative = rows.Where(row => select(row) < 0m).ToArray();
                if (negative.Length == 0)
                    return;
                var deepest = negative.OrderBy(row => select(row)).ThenBy(static row => row.Date).First();
                var shortfall = -select(deepest)!.Value;
                gaps.Add(new FundLiquidityGap(measure, negative[0].Date, deepest.Date, shortfall));
                currencyDiagnostics.Add(new("fund.liquidity.shortfall",
                    $"The {measure} {currency} balance falls below zero on {negative[0].Date:yyyy-MM-dd} and reaches −{shortfall} on {deepest.Date:yyyy-MM-dd}. "
                    + $"Uncalled commitment of {uncalled} is contingent capacity, not cash; calling it needs a notice this ladder does not issue."));
            }
        }

        return new FundCapitalLiquidityLadder(fundId, request.AsOf, request.HorizonEnd, Method, ladders, digest);

        FundLiquidityFlow Flow(string kind, string id, string? investor, DateOnly scheduled, decimal? amount, FundLiquidityCertainty certainty, string note)
        {
            var overdue = scheduled <= request.AsOf;
            var ladderDate = overdue ? request.AsOf : scheduled;
            return new FundLiquidityFlow(kind, id, investor, scheduled, ladderDate, certainty, amount, overdue,
                ladderDate <= request.HorizonEnd, note);
        }
    }

    private static Dictionary<string, FundSettledCashBalance> NormalizeCash(IReadOnlyList<FundSettledCashBalance>? balances)
    {
        var result = new Dictionary<string, FundSettledCashBalance>(StringComparer.Ordinal);
        foreach (var balance in balances ?? [])
        {
            if (balance is null)
                throw new ArgumentException("A settled cash balance cannot be empty.", nameof(balances));
            var currency = InvestorCommitment.NormalizeCurrency(balance.Currency, nameof(balances));
            if (result.ContainsKey(currency))
                throw new ArgumentException($"Settled {currency} cash is supplied more than once; one balance per currency.", nameof(balances));
            if (balance.Amount is { } amount && LedgerCurrencyRounding.RoundCurrency(amount, currency) != amount)
                throw new ArgumentException($"Settled {currency} cash has more precision than {currency} allows.", nameof(balances));
            result[currency] = balance with { Currency = currency, Source = (balance.Source ?? string.Empty).Trim() };
        }

        return result;
    }

    private static Dictionary<string, FundCapitalCommitmentPosition> NormalizeCommitments(IReadOnlyList<FundCapitalCommitmentPosition>? commitments)
    {
        var result = new Dictionary<string, FundCapitalCommitmentPosition>(StringComparer.Ordinal);
        foreach (var commitment in commitments ?? [])
        {
            if (commitment is null || string.IsNullOrWhiteSpace(commitment.CommitmentId) || string.IsNullOrWhiteSpace(commitment.InvestorId))
                throw new ArgumentException("Every commitment needs a commitment and an investor.", nameof(commitments));
            var id = commitment.CommitmentId.Trim();
            var currency = InvestorCommitment.NormalizeCurrency(commitment.Currency, nameof(commitments));
            RequirePositive(commitment.TotalCommitment, currency, $"Commitment '{id}'", nameof(commitments));
            if (!result.TryAdd(id, commitment with { CommitmentId = id, InvestorId = commitment.InvestorId.Trim(), Currency = currency }))
                throw new ArgumentException($"Commitment '{id}' appears more than once.", nameof(commitments));
        }

        return result;
    }

    private static Dictionary<string, FundCapitalCallNotice> NormalizeCalls(
        IReadOnlyList<FundCapitalCallNotice>? calls, IReadOnlyDictionary<string, FundCapitalCommitmentPosition> commitments)
    {
        var result = new Dictionary<string, FundCapitalCallNotice>(StringComparer.Ordinal);
        foreach (var call in calls ?? [])
        {
            if (call is null || string.IsNullOrWhiteSpace(call.CallId) || string.IsNullOrWhiteSpace(call.CommitmentId))
                throw new ArgumentException("Every capital call needs a call and a commitment.", nameof(calls));
            var id = call.CallId.Trim();
            var commitmentId = call.CommitmentId.Trim();
            if (!commitments.TryGetValue(commitmentId, out var commitment))
                throw new ArgumentException($"Call '{id}' is on commitment '{commitmentId}', which was not supplied.", nameof(calls));
            RequirePositive(call.CalledAmount, commitment.Currency, $"Call '{id}'", nameof(calls));
            if (!result.TryAdd(id, call with { CallId = id, CommitmentId = commitmentId }))
                throw new ArgumentException($"Call '{id}' appears more than once; a repeated call would be owed twice.", nameof(calls));
        }

        return result;
    }

    private static IReadOnlyList<FundCapitalCallReceipt> NormalizeReceipts(
        IReadOnlyList<FundCapitalCallReceipt>? receipts,
        IReadOnlyDictionary<string, FundCapitalCallNotice> calls,
        IReadOnlyDictionary<string, FundCapitalCommitmentPosition> commitments,
        DateOnly asOf)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FundCapitalCallReceipt>();
        foreach (var receipt in receipts ?? [])
        {
            if (receipt is null || string.IsNullOrWhiteSpace(receipt.ReceiptId) || string.IsNullOrWhiteSpace(receipt.CallId))
                throw new ArgumentException("Every receipt needs a receipt and a call.", nameof(receipts));
            var id = receipt.ReceiptId.Trim();
            var callId = receipt.CallId.Trim();
            if (!ids.Add(id))
                throw new ArgumentException($"Receipt '{id}' appears more than once; a repeated receipt would fund the call twice.", nameof(receipts));
            if (!calls.TryGetValue(callId, out var call))
                throw new ArgumentException($"Receipt '{id}' is against call '{callId}', which was not supplied.", nameof(receipts));
            if (receipt.ReceivedDate > asOf)
                throw new ArgumentException($"Receipt '{id}' is dated after the as-of date; settled cash cannot include it, so record it as expected rather than received.", nameof(receipts));
            RequirePositive(receipt.Amount, commitments[call.CommitmentId].Currency, $"Receipt '{id}'", nameof(receipts));
            result.Add(receipt with { ReceiptId = id, CallId = callId });
        }

        return result.OrderBy(static receipt => receipt.ReceiptId, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<FundPendingSubscription> NormalizePendingSubscriptions(IReadOnlyList<FundPendingSubscription>? subscriptions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FundPendingSubscription>();
        foreach (var subscription in subscriptions ?? [])
        {
            if (subscription is null || string.IsNullOrWhiteSpace(subscription.OrderId) || string.IsNullOrWhiteSpace(subscription.InvestorId))
                throw new ArgumentException("Every pending subscription needs an order and an investor.", nameof(subscriptions));
            var id = subscription.OrderId.Trim();
            var currency = InvestorCommitment.NormalizeCurrency(subscription.Currency, nameof(subscriptions));
            if (!ids.Add(id))
                throw new ArgumentException($"Pending subscription '{id}' appears more than once.", nameof(subscriptions));
            RequirePositive(subscription.Amount, currency, $"Pending subscription '{id}'", nameof(subscriptions));
            result.Add(subscription with { OrderId = id, InvestorId = subscription.InvestorId.Trim(), Currency = currency });
        }

        return result.OrderBy(static item => item.OrderId, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<FundRedemptionObligation> NormalizeRedemptions(IReadOnlyList<FundRedemptionObligation>? redemptions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FundRedemptionObligation>();
        foreach (var redemption in redemptions ?? [])
        {
            if (redemption is null || string.IsNullOrWhiteSpace(redemption.ObligationId) || string.IsNullOrWhiteSpace(redemption.InvestorId))
                throw new ArgumentException("Every redemption needs an obligation and an investor.", nameof(redemptions));
            var id = redemption.ObligationId.Trim();
            var currency = InvestorCommitment.NormalizeCurrency(redemption.Currency, nameof(redemptions));
            if (!Enum.IsDefined(redemption.Status))
                throw new ArgumentException($"Redemption '{id}' is neither requested nor dealt.", nameof(redemptions));
            if (!ids.Add(id))
                throw new ArgumentException($"Redemption '{id}' appears more than once; a repeated payable would be paid twice.", nameof(redemptions));
            if (redemption.Amount is { } amount)
                RequirePositive(amount, currency, $"Redemption '{id}'", nameof(redemptions));
            else if (redemption.Status == FundRedemptionObligationStatus.Dealt)
                throw new ArgumentException($"Dealt redemption '{id}' needs its struck proceeds.", nameof(redemptions));
            result.Add(redemption with { ObligationId = id, InvestorId = redemption.InvestorId.Trim(), Currency = currency });
        }

        return result.OrderBy(static item => item.ObligationId, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<FundDistributionPayable> NormalizeDistributions(IReadOnlyList<FundDistributionPayable>? distributions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FundDistributionPayable>();
        foreach (var distribution in distributions ?? [])
        {
            if (distribution is null || string.IsNullOrWhiteSpace(distribution.DistributionId))
                throw new ArgumentException("Every distribution payable needs a distribution.", nameof(distributions));
            var id = distribution.DistributionId.Trim();
            var currency = InvestorCommitment.NormalizeCurrency(distribution.Currency, nameof(distributions));
            if (!ids.Add(id))
                throw new ArgumentException($"Distribution '{id}' appears more than once; it would be paid twice.", nameof(distributions));
            RequirePositive(distribution.Amount, currency, $"Distribution '{id}'", nameof(distributions));
            result.Add(distribution with { DistributionId = id, Currency = currency });
        }

        return result.OrderBy(static item => item.DistributionId, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<FundScheduledCashflow> NormalizeOthers(IReadOnlyList<FundScheduledCashflow>? cashflows)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<FundScheduledCashflow>();
        foreach (var cashflow in cashflows ?? [])
        {
            if (cashflow is null || string.IsNullOrWhiteSpace(cashflow.CashflowId) || string.IsNullOrWhiteSpace(cashflow.Category))
                throw new ArgumentException("Every scheduled cash flow needs an identifier and a category.", nameof(cashflows));
            var id = cashflow.CashflowId.Trim();
            var currency = InvestorCommitment.NormalizeCurrency(cashflow.Currency, nameof(cashflows));
            if (!ids.Add(id))
                throw new ArgumentException($"Scheduled cash flow '{id}' appears more than once.", nameof(cashflows));
            if (cashflow.Certainty is not (FundLiquidityCertainty.Contractual or FundLiquidityCertainty.Anticipated))
                throw new ArgumentException($"Scheduled cash flow '{id}' must be contractual or anticipated; confirmed cash belongs in the settled balance and contingent capacity in no balance.", nameof(cashflows));
            if (cashflow.Amount == 0m || LedgerCurrencyRounding.RoundCurrency(cashflow.Amount, currency) != cashflow.Amount)
                throw new ArgumentException($"Scheduled cash flow '{id}' must be a non-zero {currency} amount at currency precision.", nameof(cashflows));
            result.Add(cashflow with { CashflowId = id, Currency = currency, Category = cashflow.Category.Trim().ToLowerInvariant() });
        }

        return result.OrderBy(static item => item.CashflowId, StringComparer.Ordinal).ToArray();
    }

    private static void RequirePositive(decimal amount, string currency, string label, string parameter)
    {
        if (amount <= 0m || LedgerCurrencyRounding.RoundCurrency(amount, currency) != amount)
            throw new ArgumentException($"{label} must be a positive {currency} amount at currency precision.", parameter);
    }

    private static string ComputeDigest(
        string fundId,
        FundCapitalLiquidityRequest request,
        IReadOnlyDictionary<string, FundSettledCashBalance> cash,
        IReadOnlyDictionary<string, FundCapitalCommitmentPosition> commitments,
        IReadOnlyDictionary<string, FundCapitalCallNotice> calls,
        IReadOnlyList<FundCapitalCallReceipt> receipts,
        IReadOnlyList<FundPendingSubscription> subscriptions,
        IReadOnlyList<FundRedemptionObligation> redemptions,
        IReadOnlyList<FundDistributionPayable> distributions,
        IReadOnlyList<FundScheduledCashflow> others)
    {
        static string C(decimal value) => FundUnitMovementRegister.Canonical(value);
        static string D(DateOnly date) => date.ToString("O");
        var builder = new System.Text.StringBuilder();
        builder.Field(Method).Field(fundId).Field(D(request.AsOf)).Field(D(request.HorizonEnd));
        foreach (var balance in cash.Values.OrderBy(static item => item.Currency, StringComparer.Ordinal))
            builder.Field("cash").Field(balance.Currency).Field(balance.Amount is { } amount ? C(amount) : "unavailable").Field(balance.Source);
        foreach (var commitment in commitments.Values.OrderBy(static item => item.CommitmentId, StringComparer.Ordinal))
            builder.Field("commitment").Field(commitment.CommitmentId).Field(commitment.InvestorId).Field(commitment.Currency).Field(C(commitment.TotalCommitment));
        foreach (var call in calls.Values.OrderBy(static item => item.CallId, StringComparer.Ordinal))
            builder.Field("call").Field(call.CallId).Field(call.CommitmentId).Field(D(call.DueDate)).Field(C(call.CalledAmount));
        foreach (var receipt in receipts)
            builder.Field("receipt").Field(receipt.ReceiptId).Field(receipt.CallId).Field(D(receipt.ReceivedDate)).Field(C(receipt.Amount));
        foreach (var subscription in subscriptions)
            builder.Field("subscription").Field(subscription.OrderId).Field(subscription.InvestorId).Field(subscription.Currency).Field(D(subscription.ExpectedDate)).Field(C(subscription.Amount));
        foreach (var redemption in redemptions)
            builder.Field("redemption").Field(redemption.ObligationId).Field(redemption.InvestorId).Field(redemption.Currency)
                .Field(redemption.Status.ToString()).Field(D(redemption.PaymentDueDate)).Field(redemption.Amount is { } amount ? C(amount) : "unpriced");
        foreach (var distribution in distributions)
            builder.Field("distribution").Field(distribution.DistributionId).Field(distribution.Currency).Field(D(distribution.PaymentDate)).Field(C(distribution.Amount));
        foreach (var other in others)
            builder.Field("other").Field(other.CashflowId).Field(other.Currency).Field(D(other.Date)).Field(C(other.Amount))
                .Field(other.Certainty.ToString()).Field(other.Category);
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
