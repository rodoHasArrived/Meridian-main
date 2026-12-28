using Meridian.Contracts.FixedIncome;
using Meridian.Optimization;
using Meridian.Optimization.CashFlowMatching;

namespace Meridian.Instruments.FixedIncome;

public sealed partial class AssetLiabilityScenarioMatchingService
{
    private static decimal Retained(AlmMatchingScenario path, Guid id) =>
        1m - (path.ReceiptHaircuts?.GetValueOrDefault(id) ?? 0m);

    private static Dictionary<DateOnly, decimal> Payments(AlmMatchingScenario path) =>
        path.Liabilities.Flows.GroupBy(f => f.PaymentDate).ToDictionary(g => g.Key, g => g.Sum(f => f.Amount!.Value));

    private AlmScenarioMatchingResult Solve(AlmScenarioMatchingRequest request, List<MatchingInstrument> instruments,
        List<BondAnalyticsResult> evidence, CancellationToken ct)
    {
        var start = request.Context.SettlementDate!.Value;
        var n = instruments.Count;
        var variables = new DecisionVariable[n + 1];
        var cost = new double[n + 1];
        var funding = new double[n + 1];
        var constraints = new List<LinearConstraint>();
        for (var i = 0; i < n; i++)
        {
            var bond = instruments[i];
            var max = bond.MaxUnits is { } limit ? (double)decimal.Floor(limit / bond.LotSize) : double.PositiveInfinity;
            variables[i] = new(bond.InstrumentId, 0, max, true);
            cost[i] = (double)(bond.PricePerUnit * bond.LotSize);
        }
        variables[n] = new("new-money", 0, request.MaxNewMoney is { } cap ? (double)cap : double.PositiveInfinity);
        funding[n] = 1;
        if (request.MaxPurchaseCost is { } budget)
            constraints.Add(LinearConstraint.AtMost("budget", cost, (double)budget));
        if (request.MaxSecurityCostShare is { } share)
        {
            for (var i = 0; i < n; i++)
            {
                var row = cost.Select(c => -c * (double)share).ToArray();
                row[i] += cost[i];
                constraints.Add(LinearConstraint.AtMost($"share-{i}", row, 0));
            }
        }

        // With zero carry and nonnegative bond receipts only settlement and fixed cash movements
        // can tighten coverage. Each path starts with the same funding and the same purchases.
        foreach (var path in request.Scenarios)
        {
            ct.ThrowIfCancellationRequested();
            var ledger = AssetLiabilityDedicationService.CurrentLedger(start, request.Opening.Amount,
                request.Opening.MinimumReserve, path.CommittedFlows ?? new Dictionary<DateOnly, decimal>(), Payments(path));
            if ((constraints.Count + (long)ledger.Count) * (n + 1) > 4_000_000)
                throw new ArgumentException("Scenario matching exceeds the dense matrix limit.");
            var rows = ledger.Select(_ => new double[n + 1]).ToArray();
            for (var i = 0; i < n; i++)
            {
                var bond = instruments[i];
                var retained = Retained(path, evidence[i].SecurityId);
                using var receipts = bond.CashFlowPerUnit.OrderBy(f => f.Key).GetEnumerator();
                var more = receipts.MoveNext();
                var net = -bond.PricePerUnit;
                for (var t = 0; t < ledger.Count; t++)
                {
                    while (more && receipts.Current.Key <= ledger[t].Date)
                    {
                        net += receipts.Current.Value * retained;
                        more = receipts.MoveNext();
                    }
                    rows[t][i] = (double)(net * bond.LotSize);
                }
            }
            for (var t = 0; t < ledger.Count; t++)
            {
                rows[t][n] = 1;
                constraints.Add(LinearConstraint.AtLeast($"cash-{constraints.Count}", rows[t],
                    (double)(request.Opening.MinimumReserve - ledger[t].ClosingCash)));
            }
        }

        AlmScenarioMatchingResult Refuse(OptimizationResult run, string? reason = null) =>
            new(request, reason is null ? run.Status : OptimizationStatus.VerificationFailed,
                null, null, [], [], evidence, run.Solver, reason is null ? run.Diagnostics : [reason]);

        // Solve lexicographically. A weighted purchase penalty could sacrifice funding on large portfolios.
        var first = engine.Solve(new("alm-funding", variables, funding, constraints), cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (!first.IsUsable)
            return Refuse(first);
        var primary = Replay(request, instruments, evidence, first);
        if (primary is null || Math.Abs(primary.NewMoney!.Value - (decimal)first.Objective!.Value) >= .005m)
            return Refuse(first, "Decimal verification of minimum funding failed.");
        if (primary.PurchaseCost == 0)
            return primary;

        var fixedFunding = (double)primary.NewMoney.Value;
        variables[n] = new("new-money", fixedFunding, fixedFunding);
        var second = engine.Solve(new("alm-purchases", variables, cost, constraints), cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (!second.IsUsable)
            return Refuse(second, "The purchase cost tie-break could not verify the funded portfolio.");
        var final = Replay(request, instruments, evidence, second, minimizeCost: true);
        if (final is null || final.NewMoney != primary.NewMoney || final.PurchaseCost > primary.PurchaseCost
            || Math.Abs(final.PurchaseCost!.Value - (decimal)second.Objective!.Value) >= .005m)
            return Refuse(second, "Decimal verification of the purchase cost tie-break failed.");
        return final;
    }

    private static AlmScenarioMatchingResult? Replay(AlmScenarioMatchingRequest request,
        List<MatchingInstrument> instruments, List<BondAnalyticsResult> evidence, OptimizationResult run, bool minimizeCost = false)
    {
        var start = request.Context.SettlementDate!.Value;
        var purchases = new List<AlmDedicationPurchaseDto>();
        for (var i = 0; i < instruments.Count; i++)
        {
            var lots = decimal.Round((decimal)run.Solution![i]);
            var face = lots * request.LotFace;
            if (lots < 0 || face / 100m > instruments[i].MaxUnits)
                return null;
            if (face > 0)
                purchases.Add(new(evidence[i].SecurityId, null, face, face / 100m * instruments[i].PricePerUnit, 0));
        }
        var total = purchases.Sum(p => p.Cost);
        if (total > request.MaxPurchaseCost || purchases.Any(p => p.Cost > request.MaxSecurityCostShare * total))
            return null;
        purchases = purchases.Select(p => p with { CostShare = p.Cost / total }).ToList();
        var units = purchases.ToDictionary(p => p.SecurityId, p => p.Face / 100m);
        var ledgers = new List<AlmScenarioLedger>();
        decimal required = 0;
        decimal cashOnly = 0;
        foreach (var path in request.Scenarios)
        {
            var payments = Payments(path);
            var committed = path.CommittedFlows ?? new Dictionary<DateOnly, decimal>();
            var end = payments.Keys.Concat(committed.Keys).Max();
            var receipts = new Dictionary<DateOnly, decimal>();
            foreach (var bond in evidence.Where(b => units.ContainsKey(b.SecurityId)))
            {
                foreach (var flow in bond.CashFlows.Where(f => f.PaymentDate <= end))
                    receipts[flow.PaymentDate] = receipts.GetValueOrDefault(flow.PaymentDate)
                        + (flow.Interest + flow.Principal) * units[bond.SecurityId] * Retained(path, bond.SecurityId);
            }
            var rows = new List<AlmDedicationLedgerRowDto>();
            var cash = request.Opening.Amount;
            var uninvested = cash;
            foreach (var date in payments.Keys.Concat(committed.Keys).Concat(receipts.Keys).Append(start).Distinct().Order())
            {
                var expense = date == start ? total : 0m;
                var movement = committed.GetValueOrDefault(date) - payments.GetValueOrDefault(date);
                uninvested += movement;
                cash += movement + receipts.GetValueOrDefault(date) - expense;
                required = Math.Max(required, request.Opening.MinimumReserve - cash);
                cashOnly = Math.Max(cashOnly, request.Opening.MinimumReserve - uninvested);
                rows.Add(new(date, payments.GetValueOrDefault(date), committed.GetValueOrDefault(date),
                    receipts.GetValueOrDefault(date), expense, 0, cash, 0));
            }
            ledgers.Add(new(path.Id, AssetLiabilityEngine.ProfileContentSha256(path.Liabilities), rows));
        }
        if (required > request.MaxNewMoney || required > cashOnly
            || (minimizeCost && required == cashOnly && total > 0)
            || Math.Abs(required - (decimal)run.Solution![instruments.Count]) >= .005m)
            return null;
        var funded = ledgers.Select(l => l with
        {
            Rows = l.Rows.Select(r => r with
            {
                NewMoney = r.Date == start ? required : 0m,
                ClosingCash = r.ClosingCash + required
            }).ToArray()
        }).ToArray();
        if (funded.Any(l => l.Rows.Any(r => r.ClosingCash < request.Opening.MinimumReserve)))
            return null;
        return new(request, OptimizationStatus.Optimal, required, total, purchases, funded, evidence, run.Solver, []);
    }
}
