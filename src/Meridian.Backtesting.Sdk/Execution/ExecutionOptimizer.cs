using Meridian.Backtesting.Sdk.Strategies.AdvancedCarry;

namespace Meridian.Backtesting.Sdk;

/// <summary>Forecast for one reference slice. Available includes remaining shared budget.
/// Costs are per unsigned unit and per squared unit respectively.</summary>
public sealed record ExecutionForecast(DateTimeOffset PlannedAt, long MarketVolume, long Available,
    decimal ExecutablePrice, decimal LinearCost, decimal Impact);

public sealed record ExecutionControls(long Increment, long MaxChild, decimal Participation,
    TimeSpan MaximumAge, decimal InventoryRisk = 0, decimal TrackingPenalty = 0,
    int MaxIterations = 512, bool AllowReferenceFallback = false);

/// <summary>ConfirmedFilled is cumulative absolute quantity. FirstInterval advances only
/// after reconciling previous children, including cancellations, with the OMS.</summary>
public sealed record ExecutionObservation(DateTimeOffset Now, DateTimeOffset ObservedAt,
    DateTimeOffset ExpiresAt, int FirstInterval, long ConfirmedFilled,
    IReadOnlyList<ExecutionForecast> Forecasts, bool HasUnresolvedChild = false, bool Stopped = false);

public enum ExecutionOptimizationStatus
{
    Optimized, ReferenceFallback, Complete, Expired, Stopped, Pending, Stale, Infeasible, SolverLimit
}

public sealed record ExecutionProposal(ExecutionOptimizationStatus Status, long Remaining,
    ExecutionSlice? Next, IReadOnlyList<long> ProjectedQuantities, int Iterations = 0);

/// <summary>Stateless receding-horizon planner. Only Next is eligible for separate OMS admission.</summary>
public static class ExecutionOptimizer
{
    public static ExecutionProposal Replan(ExecutionPlan reference, ExecutionObservation state, ExecutionControls limits)
    {
        if (reference.Algorithm is not (CarryExecutionAlgorithm.Twap or CarryExecutionAlgorithm.Vwap or CarryExecutionAlgorithm.Pov)
            || reference.TotalQuantity is 0 or long.MinValue || string.IsNullOrWhiteSpace(reference.Symbol)
            || limits.Increment <= 0 || limits.MaxChild <= 0 || limits.Participation is <= 0 or > 1
            || limits.InventoryRisk < 0 || limits.TrackingPenalty < 0 || limits.MaxIterations < 0
            || limits.MaximumAge < TimeSpan.Zero)
            throw new ArgumentException("Invalid reference or execution controls.");

        var parent = Math.Abs(reference.TotalQuantity);
        var sign = Math.Sign(reference.TotalQuantity);
        var slices = reference.Slices;
        var start = state.FirstInterval;
        if (state.ConfirmedFilled < 0 || state.ConfirmedFilled > parent || start < 0 || start > slices.Count)
            throw new ArgumentException("Invalid confirmed execution state.");

        var remaining = parent - state.ConfirmedFilled;
        ExecutionProposal Hold(ExecutionOptimizationStatus status) => new(status, remaining, null, []);
        if (state.Stopped)
            return Hold(ExecutionOptimizationStatus.Stopped);
        if (state.HasUnresolvedChild)
            return Hold(ExecutionOptimizationStatus.Pending);
        if (remaining == 0)
            return Hold(ExecutionOptimizationStatus.Complete);
        if (state.Now >= state.ExpiresAt)
            return Hold(ExecutionOptimizationStatus.Expired);
        if (state.ObservedAt > state.Now || state.Now - state.ObservedAt > limits.MaximumAge)
            return Hold(ExecutionOptimizationStatus.Stale);

        var step = limits.Increment;
        var n = slices.Count - start;
        if (remaining % step != 0 || n == 0)
            return Hold(ExecutionOptimizationStatus.Infeasible);
        if (state.Forecasts.Count != n)
            throw new ArgumentException("Expected one forecast per remaining interval.");
        if (start + 1 < slices.Count && slices[start + 1].PlannedAt <= state.Now)
            return Hold(ExecutionOptimizationStatus.Stale);

        var target = new long[n];
        var capacity = new long[n];
        var baseline = new long[n];
        var outstanding = parent;
        var needed = remaining;
        var exactReference = true;
        for (var i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            if (Math.Sign(slice.Quantity) != sign || slice.Quantity == long.MinValue || slice.LimitPrice is <= 0
                || slice.DisplayQuantity <= 0 || (i > 0 && slice.PlannedAt <= slices[i - 1].PlannedAt)
                || Math.Abs(slice.Quantity) > outstanding)
                throw new ArgumentException("Invalid reference schedule.");
            var size = Math.Abs(slice.Quantity);
            if (slice.DisplayQuantity > size)
                throw new ArgumentException("Invalid display quantity.");
            outstanding -= size;
            if (i < start)
                continue;

            var j = i - start;
            var f = state.Forecasts[j];
            if (f.PlannedAt != slice.PlannedAt || f.MarketVolume < 0 || f.Available < 0
                || f.Impact < 0 || f.LinearCost < 0 || f.ExecutablePrice <= 0)
                throw new ArgumentException("Invalid or misaligned interval forecast.");

            target[j] = outstanding;
            var allowed = slice.LimitPrice is not decimal price || (sign > 0 ? f.ExecutablePrice <= price : f.ExecutablePrice >= price);
            var cap = Math.Min(limits.MaxChild, Math.Min(f.Available, (long)decimal.Floor(f.MarketVolume * limits.Participation)));
            capacity[j] = allowed && slice.DisplayQuantity >= step && f.PlannedAt < state.ExpiresAt ? cap / step * step : 0;
            baseline[j] = Math.Min(needed, Math.Min(size / step * step, capacity[j]));
            needed -= baseline[j];
            exactReference &= baseline[j] == size && slice.DisplayQuantity % step == 0;
        }
        if (outstanding != 0)
            throw new ArgumentException("Reference quantities do not conserve parent size.");
        exactReference &= needed == 0;
        // Repair shortfalls before optimization. This working point is never an approved fallback.
        for (var j = 0; j < n && needed > 0; j++)
        {
            var extra = Math.Min(needed, capacity[j] - baseline[j]);
            baseline[j] += extra;
            needed -= extra;
        }
        if (needed > 0)
            return Hold(ExecutionOptimizationStatus.Infeasible);

        var quantities = (long[])baseline.Clone();
        var iterations = 0;
        bool solved;
        try
        {
            solved = Minimize(quantities, capacity, target, state.Forecasts, limits, ref iterations);
        }
        catch (OverflowException)
        {
            solved = false;
        }
        if (!solved)
        {
            if (!exactReference || !limits.AllowReferenceFallback)
                return Hold(ExecutionOptimizationStatus.SolverLimit) with { Iterations = iterations };
            quantities = baseline;
        }
        var first = slices[start];
        var display = Math.Min(first.DisplayQuantity / step * step, quantities[0]);
        var next = quantities[0] > 0 && first.PlannedAt <= state.Now
            ? first with { Quantity = sign * quantities[0], DisplayQuantity = display }
            : null;
        for (var j = 0; j < n; j++)
            quantities[j] *= sign;
        return new(solved ? ExecutionOptimizationStatus.Optimized : ExecutionOptimizationStatus.ReferenceFallback,
            remaining, next, Array.AsReadOnly(quantities), iterations);
    }

    // Each exchange preserves completion and bounds. Moving q from i to j changes cost by
    // q*(g[j]-g[i]) + q²*(eta[i]+eta[j]+(risk+tracking)*|i-j|).
    // The inventory terms are convex functions of nested suffix sums, so unit exchanges
    // give the discrete convex optimality test. Search both directions in linear time.
    private static bool Minimize(long[] u, long[] cap, long[] target, IReadOnlyList<ExecutionForecast> forecasts,
        ExecutionControls limits, ref int iterations)
    {
        var gradient = new decimal[u.Length];
        var step = limits.Increment;
        var penalty = limits.InventoryRisk + limits.TrackingPenalty;
        while (iterations < limits.MaxIterations)
        {
            iterations++;
            var inventory = u.Sum();
            decimal cumulative = 0;
            for (var i = 0; i < u.Length; i++)
            {
                // On the completion hyperplane x[t] = sum(u[k], k > t).
                // Only inventories strictly before i depend on u[i].
                gradient[i] = forecasts[i].LinearCost + 2 * forecasts[i].Impact * u[i] + cumulative;
                inventory -= u[i];
                cumulative += 2 * (limits.InventoryRisk * inventory + limits.TrackingPenalty * (inventory - target[i]));
            }

            decimal best = 0;
            int from = -1, to = -1;
            for (var direction = -1; direction <= 1; direction += 2)
            {
                var source = -1;
                decimal minimum = 0;
                for (var j = direction > 0 ? 0 : u.Length - 1; j >= 0 && j < u.Length; j += direction)
                {
                    var distance = direction * j * penalty;
                    if (source >= 0 && u[j] < cap[j])
                    {
                        var delta = minimum + gradient[j] + step * (forecasts[j].Impact + distance);
                        if (delta < best)
                        {
                            best = delta;
                            from = source;
                            to = j;
                        }
                    }
                    var candidate = step * (forecasts[j].Impact - distance) - gradient[j];
                    if (u[j] > 0 && (source < 0 || candidate < minimum))
                    {
                        minimum = candidate;
                        source = j;
                    }
                }
            }
            if (from < 0)
                return true;
            var curvature = forecasts[from].Impact + forecasts[to].Impact + Math.Abs(from - to) * penalty;
            var maxLots = Math.Min(u[from], cap[to] - u[to]) / step;
            var lots = curvature == 0 ? maxLots : (long)Math.Clamp(
                decimal.Round((gradient[from] - gradient[to]) / (2 * curvature * step)), 1m, maxLots);
            u[from] -= lots * step;
            u[to] += lots * step;
        }
        return false;
    }
}
