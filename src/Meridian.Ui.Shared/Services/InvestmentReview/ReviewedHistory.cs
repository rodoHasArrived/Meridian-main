using System.Text.Json;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

// History is part of one accepted document, never a writable or cross-account stream.
public sealed record DatedFact<T>(string Id, int Revision, int? Replaces, DateOnly Effective,
    DateTimeOffset Known, bool Reversed, T Value, bool Prospective = false);

public sealed record ShareTrade(DateOnly Settlement, decimal SignedUnits);
public sealed record RateObservation(string Index, DateOnly FixingDate, decimal Rate);
public sealed record PreferredHistory(DatedFact<ShareTrade>[] Trades, DatedFact<RateObservation>[] Observations,
    DatedFact<DividendPeriod>[] Periods, DatedFact<PreferredCall>[] Calls);
public sealed record PreferredCall(string State, decimal Shares, decimal Price, decimal Included, decimal Additional);
public sealed record BookElection(string CostBook, string FairBook, decimal Opening, DateOnly Inception,
    string Policy, string Lot, decimal? RecordedCost, decimal? RecordedFair);
public sealed record LotSale(string Lot, DateOnly Settlement, decimal Units, decimal Clean, decimal Accrued, decimal Fees, int Sequence);
public sealed record BasisChange(string Lot, decimal Return, decimal Impairment);
public sealed record BookHistory(DatedFact<BookElection>[] Elections, DatedFact<LotSale>[] Sales,
    DatedFact<BasisChange>[] Changes);
public sealed record EscrowExpense(string Kind, decimal Amount);
public sealed record LoanHistory(DatedFact<Receipt>[] Payments, DatedFact<EscrowExpense>[] Expenses);
public sealed record InvestorTerms(string Investor, string Agreement, string Tranche, decimal Commitment,
    decimal RecallLimit, DateOnly? TransferredOut);
public sealed record InvestorHistory(DatedFact<InvestorTerms>[] Agreements, DatedFact<Notice>[] Calls,
    DatedFact<CapitalMovement>[] Movements);
public sealed record DeliveryClaim(Claim Claim, DateOnly? Delivered);
public sealed record CustodyHistory(DatedFact<DeliveryClaim>[] Claims, DatedFact<CoverTerms>[] Contracts);
public sealed record CoverTerms(int Shares, bool SingleStock);

/// <summary>Resolve one attested, complete history at the publication and economic dates.</summary>
public sealed class ReviewedHistory(ReviewSnapshot snapshot, CancellationToken ct)
{
    private readonly DateOnly date = snapshot.AsOf;
    private readonly List<JsonElement> proof = [];

    public IReadOnlyList<JsonElement> Evidence => proof;

    private DatedFact<T>[] SelectRows<T>(DatedFact<T>[] rows)
    {
        Require(rows.Length <= 10000 && rows.All(x => x is not null && x.Value is not null &&
            !string.IsNullOrWhiteSpace(x.Id) && x.Known != default && x.Effective != default));
        var selected = new List<DatedFact<T>>();
        foreach (var group in rows.Where(x => x.Known <= snapshot.Known).GroupBy(x => x.Id)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            DatedFact<T>? previous = null, current = null;
            foreach (var versions in group.GroupBy(x => x.Revision).OrderBy(x => x.Key))
            {
                var item = versions.First();
                Require(item.Revision == (previous?.Revision ?? 0) + 1 && item.Replaces == previous?.Revision &&
                    (previous == null ? !item.Reversed : item.Known >= previous.Known) &&
                    versions.Skip(1).All(x => JsonSerializer.Serialize(item) == JsonSerializer.Serialize(x)));
                Require(!item.Prospective || previous != null && item.Effective >= previous.Effective);
                previous = item;
                if (item.Effective > date && item.Prospective)
                    continue;
                // A correction can move the original transaction out of this period. A prospective
                // amendment instead leaves the previous state in force until the new date.
                current = item.Effective <= date ? item : null;
                proof.Add(JsonSerializer.SerializeToElement(new
                {
                    Kind = typeof(T).Name,
                    item.Id,
                    item.Revision,
                    item.Replaces,
                    item.Known,
                    item.Effective,
                    item.Reversed,
                    item.Prospective
                }));
            }
            if (current is { Reversed: false })
            {
                proof.Add(JsonSerializer.SerializeToElement(new { Kind = typeof(T).Name, Selected = current }));
                selected.Add(current);
            }
        }
        return selected.OrderBy(x => x.Effective).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
    }

    public JsonElement Resolve(JsonElement history)
    {
        ValidateFacts(snapshot);
        Require(history.ValueKind == JsonValueKind.Object && snapshot.Known != default);
        object result = snapshot.Scope.Family switch
        {
            "E" => Dividends(snapshot.Facts.Deserialize<Preferred>(Json)!, history.Deserialize<PreferredHistory>(Json)!),
            "F" => Books(snapshot.Facts.Deserialize<Bullet>(Json)!, history.Deserialize<BookHistory>(Json)!),
            "G" => Service(snapshot.Facts.Deserialize<Mortgage>(Json)!, history.Deserialize<LoanHistory>(Json)!),
            "H" => Capital(snapshot.Facts.Deserialize<Interest>(Json)!, history.Deserialize<InvestorHistory>(Json)!),
            "K" => Capacity(snapshot.Facts.Deserialize<Inventory>(Json)!, history.Deserialize<CustodyHistory>(Json)!),
            _ => throw new InvalidDataException()
        };
        return JsonSerializer.SerializeToElement(result);
    }

    private Preferred Dividends(Preferred p, PreferredHistory history)
    {
        var trades = SelectRows(history.Trades);
        var fixes = SelectRows(history.Observations);
        Require(fixes.All(x => x.Effective == x.Value.FixingDate && DateOnly.FromDateTime(x.Known.UtcDateTime) >= x.Effective));
        var observations = fixes.Select(x => x.Value).ToArray();
        var periods = SelectRows(history.Periods);
        Require(p.History.Length == 0 && p.NextFixing == null && p.CallState == "none" &&
            p.CalledShares == 0 && p.Price == 0 && p.IncludedArrears == 0 && p.AdditionalArrears == 0);
        Require(p.UnitsPerShare > 0 && trades.All(x => x.Effective <= x.Value.Settlement) &&
            observations.All(x => x.Index == p.Index && x.FixingDate <= date) && periods.Length <= 400);
        decimal? Fixing(DateOnly start) => observations.SingleOrDefault(x =>
            x.FixingDate == (p.Transition > start ? p.Transition : start))?.Rate;
        var resolved = new List<DividendPeriod>();
        for (var i = 0; i < periods.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = periods[i];
            var period = source.Value;
            var start = p.Start.AddMonths(3 * i);
            Require(source.Id == period.Id && source.Effective == p.Start.AddMonths(3 * (i + 1)) &&
                period.ExDate >= start && period.RecordDate <= source.Effective);
            // Regular-way cash profile. The buyer must trade before ex and settle by record.
            var eligible = trades.Where(t => t.Effective < period.ExDate && t.Value.Settlement <= period.RecordDate).ToArray();
            var shares = eligible.Sum(t => t.Value.SignedUnits) / p.UnitsPerShare;
            Require(shares == period.EntitledShares);
            resolved.Add(period with
            {
                Settlement = eligible.Max(t => (DateOnly?)t.Value.Settlement),
                Fixing = Fixing(start)
            });
        }
        // A missing ended quarter is not evidence of an omission.
        var next = p.Start.AddMonths(3 * periods.Length);
        Require(next.AddMonths(3) > date || next.AddMonths(3) > p.End);
        var call = SelectRows(history.Calls).SingleOrDefault()?.Value;
        return p with
        {
            Units = trades.Where(t => t.Value.Settlement <= date).Sum(t => t.Value.SignedUnits),
            History = resolved.ToArray(),
            NextFixing = Fixing(next),
            CallState = call?.State ?? "none",
            CalledShares = call?.Shares ?? 0,
            Price = call?.Price ?? 0,
            IncludedArrears = call?.Included ?? 0,
            AdditionalArrears = call?.Additional ?? 0
        };
    }

    private Bullet Books(Bullet lot, BookHistory history)
    {
        var election = SelectRows(history.Elections).Single();
        var terms = election.Value;
        Require(terms.Lot == snapshot.Scope.Population && terms.Policy == snapshot.Policy &&
            terms.Inception == election.Effective && terms.Inception <= date && lot.Term is > 0 and <= 100);
        Require(date <= terms.Inception.AddYears(lot.Term) && lot.Sold == 0 && lot.Proceeds == 0 &&
            lot.Fees == 0 && lot.SoldAccrued == 0 && lot.BasisReduction == 0 && lot.Impairment == 0 &&
            lot.ApprovedCleanOpening == null && lot.RecordedCost == null && lot.RecordedFair == null &&
            lot.Disposals == null && terms.CostBook == lot.CostBook && terms.FairBook == lot.FairBook);
        var elapsed = Enumerable.Range(1, lot.Term).Count(i => terms.Inception.AddYears(i) <= date);
        var lastCoupon = terms.Inception.AddYears(elapsed);
        var sales = SelectRows(history.Sales).OrderBy(x => x.Effective).ThenBy(x => x.Value.Sequence).ToArray();
        Require(sales.Select(x => (x.Effective, x.Value.Sequence)).Distinct().Count() == sales.Length);
        var changes = SelectRows(history.Changes);
        Require(sales.All(x => x.Value.Lot == terms.Lot && x.Effective >= lastCoupon &&
            x.Effective <= x.Value.Settlement && x.Value.Units > 0 && x.Value.Clean >= 0 &&
            x.Value.Accrued >= 0 && x.Value.Fees >= 0));
        Require(changes.All(x => x.Value.Lot == terms.Lot && x.Effective >= lastCoupon &&
            x.Value.Return >= 0 && x.Value.Impairment >= 0 &&
            (sales.Length == 0 || x.Effective <= sales[0].Effective)));
        return lot with
        {
            ApprovedCleanOpening = terms.Opening,
            CostBook = terms.CostBook,
            FairBook = terms.FairBook,
            RecordedCost = terms.RecordedCost,
            RecordedFair = terms.RecordedFair,
            Elapsed = elapsed,
            Disposals = sales.Select(x => new Disposal(x.Id, x.Value.Units)).ToArray(),
            Sold = sales.Sum(x => x.Value.Units),
            Proceeds = sales.Sum(x => x.Value.Clean),
            SoldAccrued = sales.Sum(x => x.Value.Accrued),
            Fees = sales.Sum(x => x.Value.Fees),
            BasisReduction = changes.Sum(x => x.Value.Return),
            Impairment = changes.Sum(x => x.Value.Impairment)
        };
    }

    private Mortgage Service(Mortgage loan, LoanHistory history)
    {
        Require(loan.Receipts.Length == 0 && loan.Tax == 0 && loan.Insurance == 0);
        var payments = SelectRows(history.Payments);
        var expenses = SelectRows(history.Expenses);
        Require(payments.All(x => x.Value.Day == x.Effective && x.Id == x.Value.Id) &&
            expenses.All(x => x.Value.Kind is "tax" or "insurance" && x.Value.Amount >= 0));
        return loan with
        {
            Receipts = payments.Select(x => x.Value).ToArray(),
            Tax = expenses.Where(x => x.Value.Kind == "tax").Sum(x => x.Value.Amount),
            Insurance = expenses.Where(x => x.Value.Kind == "insurance").Sum(x => x.Value.Amount)
        };
    }

    private Interest Capital(Interest fund, InvestorHistory history)
    {
        Require(fund.Notices.Length == 0 && fund.Movements.Length == 0);
        var agreement = SelectRows(history.Agreements).Single();
        var inception = history.Agreements.First(x => x.Revision == 1 && x.Id == agreement.Id).Effective;
        var terms = agreement.Value;
        var calls = SelectRows(history.Calls);
        var movements = SelectRows(history.Movements);
        Require(terms.Investor == fund.Investor && terms.Investor == snapshot.Scope.Entity &&
            terms.Agreement == fund.Agreement && terms.Tranche == fund.Tranche && !(terms.TransferredOut <= date) &&
            calls.All(x => x.Value.Id == x.Id && x.Value.Issued >= inception && x.Value.Issued <= x.Effective) &&
            movements.All(x => x.Value.Id == x.Id && x.Value.Day == x.Effective && x.Effective >= inception));
        return fund with
        {
            AmendedCommitment = terms.Commitment,
            RecallLimit = terms.RecallLimit,
            Notices = calls.Select(x => x.Value).ToArray(),
            Movements = movements.Select(x => x.Value).ToArray()
        };
    }

    private Inventory Capacity(Inventory pool, CustodyHistory history)
    {
        Require(pool.Claims.Length == 0 && pool.Deliverable == null);
        var claims = SelectRows(history.Claims);
        Require(claims.All(x => x.Value.Claim is not null && x.Id == x.Value.Claim.Transaction &&
            (x.Value.Delivered is null || (x.Value.Claim.Kind == "sale" && x.Value.Delivered >= x.Effective))));
        var contract = SelectRows(history.Contracts).SingleOrDefault()?.Value;
        return pool with
        {
            Claims = claims.Where(x => !(x.Value.Delivered <= date)).Select(x => x.Value.Claim).ToArray(),
            Deliverable = contract?.Shares,
            SingleStock = contract?.SingleStock ?? false
        };
    }
}
