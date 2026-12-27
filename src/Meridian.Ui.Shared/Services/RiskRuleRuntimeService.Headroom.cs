using Meridian.Contracts.Workstation;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Meridian.Risk;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Room left before each risk limit, measured from the same thresholds, portfolio state and exposure
/// snapshot the enforced rules and the rule statuses read. Advisory: nothing here changes a decision.
/// </summary>
public sealed partial class RiskRuleRuntimeService
{
    /// <summary>Symbol rows kept per symbol-level rule. The remainder is counted, not silently dropped.</summary>
    private const int MaxHeadroomSymbolRows = 10;

    /// <summary>Builds the headroom board, nearest limit first.</summary>
    /// <param name="hideSymbols">
    /// True for a caller entitled to only part of the book: each symbol-level rule then reports its single
    /// tightest reading without the symbol name, and no count of the other holdings.
    /// </param>
    /// <param name="ct">Cancels the audit read.</param>
    public async Task<RiskHeadroomBoardDto> GetHeadroomAsync(bool hideSymbols, CancellationToken ct = default)
    {
        var asOf = DateTimeOffset.UtcNow;
        var auditEntries = await GetAuditEntriesAsync(asOf, ct).ConfigureAwait(false);
        var portfolio = Resolve<IPortfolioState>();
        // A live brokerage book is measured per account; the unscoped snapshot is always incomplete there.
        var brokerage = portfolio as BrokeragePortfolioState;
        var exposure = Resolve<IPortfolioExposureProvider>()?.GetSnapshot(brokerage?.FundAccountId);
        var positionGap = portfolio switch
        {
            null => "Portfolio positions are not available.",
            BrokeragePortfolioState { HasSnapshot: false } => "No brokerage snapshot has been read yet.",
            BrokeragePortfolioState when exposure is not { IsComplete: true } => "The brokerage snapshot is not current or complete.",
            _ => null
        };

        var omitted = 0;
        var limits = new List<RiskHeadroomLimitDto>
        {
            BuildGrossExposureHeadroom(exposure),
            BuildDrawdownHeadroom(portfolio, positionGap),
            BuildOrderRateHeadroom(auditEntries, asOf)
        };
        limits.AddRange(NearestSymbols(BuildConcentrationHeadroom(exposure), hideSymbols, ref omitted));
        limits.AddRange(NearestSymbols(BuildPositionLimitHeadroom(portfolio, positionGap), hideSymbols, ref omitted));
        limits.AddRange(BuildPerOrderHeadroom());

        var notices = BuildStatuses(auditEntries, asOf)
            .Where(static status => string.Equals(status.State, "Constrained", StringComparison.Ordinal))
            .Select(static status => new RiskHeadroomNoticeDto(status.RuleName, status.Summary))
            .ToArray();

        return new RiskHeadroomBoardDto(
            asOf,
            string.IsNullOrWhiteSpace(exposure?.Currency) ? null : exposure.Currency,
            hideSymbols,
            limits
                .OrderBy(static limit => StatusRank(limit.Status))
                // Raw usage over limit, not the clamped percentage: two limits past 999.99% still rank.
                .ThenByDescending(static limit => limit is { UsedValue: { } used, LimitValue: > 0m } ? used / limit.LimitValue.Value : 0m)
                .ThenBy(static limit => limit.RuleName, StringComparer.Ordinal)
                .ThenBy(static limit => limit.Subject, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            hideSymbols ? 0 : omitted,
            notices);
    }

    private static int StatusRank(string status) => status switch
    {
        RiskHeadroomTokens.Measured => 0,
        RiskHeadroomTokens.Unavailable => 1,
        RiskHeadroomTokens.PerOrder => 2,
        _ => 3
    };

    private static List<RiskHeadroomLimitDto> NearestSymbols(
        IEnumerable<RiskHeadroomLimitDto> rows,
        bool hideSymbols,
        ref int omitted)
    {
        var ordered = rows
            .OrderByDescending(static row => row is { UsedValue: { } used, LimitValue: > 0m } ? used / row.LimitValue.Value : 0m)
            .ThenBy(static row => row.Subject, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (hideSymbols)
        {
            return ordered.Take(1).Select(static row => row with { Subject = null }).ToList();
        }

        omitted += Math.Max(0, ordered.Count - MaxHeadroomSymbolRows);
        return ordered.Take(MaxHeadroomSymbolRows).ToList();
    }

    private RiskHeadroomLimitDto BuildGrossExposureHeadroom(PortfolioExposureSnapshot? exposure)
    {
        const string Rule = "GrossExposure";
        const string Measure = "Gross exposure";
        const string Severity = "Critical";
        var limit = MaxGrossExposure;
        if (limit is not > 0m)
        {
            return NotConfigured(Rule, Measure, RiskHeadroomTokens.UnitMoney, Severity);
        }

        return ExposureGap(exposure) is { } gap
            ? Unavailable(Rule, Measure, RiskHeadroomTokens.UnitMoney, limit, Severity, gap)
            : Measured(Rule, Measure, null, RiskHeadroomTokens.UnitMoney, limit.Value, exposure!.GrossExposure,
                atLimit: exposure.GrossExposure > limit.Value, Severity);
    }

    private IEnumerable<RiskHeadroomLimitDto> BuildConcentrationHeadroom(PortfolioExposureSnapshot? exposure)
    {
        const string Rule = "SymbolConcentration";
        const string Measure = "Share of portfolio value in one symbol";
        const string Severity = "Error";
        var limit = MaxSymbolConcentrationPercent;
        if (limit is not > 0m)
        {
            return [NotConfigured(Rule, Measure, RiskHeadroomTokens.UnitPercent, Severity)];
        }

        var gap = ExposureGap(exposure)
            ?? (exposure!.PortfolioValue > 0m ? null : "Portfolio value is not positive, so a share of it cannot be measured.");
        if (gap is not null)
        {
            return [Unavailable(Rule, Measure, RiskHeadroomTokens.UnitPercent, limit, Severity, gap)];
        }

        var held = exposure!.SymbolExposures.Values.Where(static symbol => symbol.GrossExposure != 0m).ToArray();
        if (held.Length == 0)
        {
            return [Measured(Rule, Measure, null, RiskHeadroomTokens.UnitPercent, limit.Value, 0m, atLimit: false, Severity,
                remainingMoney: limit.Value / 100m * exposure.PortfolioValue, note: "Nothing is held or on order.")];
        }

        return held.Select(symbol =>
        {
            var share = symbol.GrossExposure / exposure.PortfolioValue * 100m;
            return Measured(Rule, Measure, symbol.Symbol, RiskHeadroomTokens.UnitPercent, limit.Value, share,
                atLimit: share > limit.Value, Severity,
                // Room at today's portfolio value: a purchase moves cash into the symbol, not the total.
                remainingMoney: limit.Value / 100m * exposure.PortfolioValue - symbol.GrossExposure);
        });
    }

    private IEnumerable<RiskHeadroomLimitDto> BuildPositionLimitHeadroom(IPortfolioState? portfolio, string? positionGap)
    {
        const string Rule = "PositionLimit";
        const string Measure = "Position size";
        const string Severity = "Error";
        var controls = Resolve<ExecutionOperatorControlService>()?.GetSnapshot();
        if (controls is null || (controls.DefaultMaxPositionSize is null && controls.SymbolPositionLimits.Count == 0))
        {
            return [NotConfigured(Rule, Measure, RiskHeadroomTokens.UnitQuantity, Severity)];
        }

        if (positionGap is not null)
        {
            return [Unavailable(Rule, Measure, RiskHeadroomTokens.UnitQuantity, controls.DefaultMaxPositionSize, Severity, positionGap)];
        }

        // Two gates enforce position size. The operator controls use the symbol's own limit when it has
        // one; the risk rule, composed whenever a position tracker exists, applies the default to every
        // symbol. An order must pass both, so the lower limit is the one that leaves room.
        var defaultAppliesToAll = Resolve<Meridian.Execution.Sdk.IPositionTracker>() is not null;

        var rows = new List<RiskHeadroomLimitDto>();
        foreach (var position in portfolio!.Positions.Values)
        {
            var hasOwnLimit = controls.SymbolPositionLimits.TryGetValue(position.Symbol, out var ownLimit);
            var isCappedByDefault = hasOwnLimit && defaultAppliesToAll && controls.DefaultMaxPositionSize < ownLimit;
            decimal? limit = hasOwnLimit && !isCappedByDefault ? ownLimit : controls.DefaultMaxPositionSize;
            var quantity = Math.Abs(position.ExactQuantity);
            if (limit is > 0m && quantity > 0m)
            {
                rows.Add(Measured(Rule, Measure, position.Symbol, RiskHeadroomTokens.UnitQuantity, limit.Value, quantity,
                    atLimit: quantity > limit.Value, Severity,
                    note: isCappedByDefault ? "The symbol has a higher limit of its own, but the default limit also applies to every order." : null));
            }
        }

        if (rows.Count > 0)
        {
            return rows;
        }

        return controls.DefaultMaxPositionSize is > 0m
            ? [Measured(Rule, Measure, null, RiskHeadroomTokens.UnitQuantity, controls.DefaultMaxPositionSize.Value, 0m,
                atLimit: false, Severity, note: "No positions are held.")]
            : [NotConfigured(Rule, Measure, RiskHeadroomTokens.UnitQuantity, Severity,
                "Limits are set for particular symbols only, and none of them is held.")];
    }

    private RiskHeadroomLimitDto BuildDrawdownHeadroom(IPortfolioState? portfolio, string? positionGap)
    {
        const string Rule = "DrawdownCircuitBreaker";
        const string Measure = "Fall from peak equity";
        const string Severity = "Critical";
        var limit = GetMaxDrawdownPercent();
        if (portfolio is null)
        {
            return Unavailable(Rule, Measure, RiskHeadroomTokens.UnitPercent, limit, Severity,
                "Portfolio state is not available, so orders are refused until it can be read.");
        }

        // An unread account has no equity to compare with the peak; reading it as zero would show a total loss.
        if (positionGap is not null)
        {
            return Unavailable(Rule, Measure, RiskHeadroomTokens.UnitPercent, limit, Severity, positionGap);
        }

        var (portfolioValue, totalPnl) = ReadDrawdownInputs(portfolio);
        var baseline = portfolioValue - totalPnl;
        if (baseline <= 0m)
        {
            return Unavailable(Rule, Measure, RiskHeadroomTokens.UnitPercent, limit, Severity,
                "The book has no starting value to measure a fall from.");
        }

        var peakPnl = ObserveHighWaterMark(portfolioValue, totalPnl);
        var fall = Math.Max(0m, -ComputeDrawdownPercent(portfolioValue, totalPnl, peakPnl));
        var peakEquity = baseline + Math.Max(peakPnl, 0m);
        return Measured(Rule, Measure, null, RiskHeadroomTokens.UnitPercent, limit, fall,
            // An exhausted book is refused outright, whatever percentage is configured.
            atLimit: fall >= limit || portfolioValue <= 0m, Severity,
            remainingMoney: portfolioValue - peakEquity * (1m - limit / 100m));
    }

    private RiskHeadroomLimitDto BuildOrderRateHeadroom(IReadOnlyList<ExecutionAuditEntry> auditEntries, DateTimeOffset asOf)
    {
        var limit = GetMaxOrdersPerMinute();
        var used = CountRecentOrders(auditEntries, asOf);
        return Measured("OrderRateThrottle", "Orders in the last minute", null, RiskHeadroomTokens.UnitOrdersPerMinute,
            limit, used, atLimit: used >= limit, severity: "Error");
    }

    private IEnumerable<RiskHeadroomLimitDto> BuildPerOrderHeadroom()
    {
        var fatFinger = FatFingerThresholds;
        yield return PerOrder("OrderNotional", "Value of one order, refused above", RiskHeadroomTokens.UnitMoney, MaxOrderNotional, "Error");
        yield return PerOrder("OrderNotional", "Value of one order, needs approval above", RiskHeadroomTokens.UnitMoney, EscalateOrderNotional, "Escalate");
        yield return PerOrder("FatFinger", "Quantity of one order, refused above", RiskHeadroomTokens.UnitQuantity, fatFinger.MaxOrderQuantity, "Error");
        yield return PerOrder("FatFinger", "Order price through the market, refused above", RiskHeadroomTokens.UnitPercent, fatFinger.MaxPriceDeviationPercent, "Error");
        yield return PerOrder("PriceCollar", "Order price through the market, needs approval above", RiskHeadroomTokens.UnitPercent, PriceCollarThresholds.CollarPercent, "Escalate");
    }

    /// <summary>Why the exposure snapshot cannot support a reading, or null when it can.</summary>
    private static string? ExposureGap(PortfolioExposureSnapshot? exposure) => exposure switch
    {
        null => "Portfolio exposure is not available.",
        { IsComplete: false } => "Portfolio exposure is incomplete, so the usage would be understated.",
        _ => null
    };

    private static RiskHeadroomLimitDto Measured(
        string rule, string measure, string? subject, string unit, decimal limit, decimal used, bool atLimit,
        string severity, decimal? remainingMoney = null, string? note = null) =>
        new(rule, measure, subject, RiskHeadroomTokens.Measured, unit, limit, used, limit - used,
            ComputeUtilization(used, limit), remainingMoney, atLimit, severity, note);

    private static RiskHeadroomLimitDto NotConfigured(
        string rule, string measure, string unit, string severity, string note = "No limit is set.") =>
        new(rule, measure, null, RiskHeadroomTokens.NotConfigured, unit, null, null, null, null, null, false, severity, note);

    private static RiskHeadroomLimitDto Unavailable(
        string rule, string measure, string unit, decimal? limit, string severity, string note) =>
        new(rule, measure, null, RiskHeadroomTokens.Unavailable, unit, limit, null, null, null, null, false, severity, note);

    private static RiskHeadroomLimitDto PerOrder(string rule, string measure, string unit, decimal? limit, string severity) =>
        limit is > 0m
            ? new(rule, measure, null, RiskHeadroomTokens.PerOrder, unit, limit, null, null, null, null, false, severity, null)
            : NotConfigured(rule, measure, unit, severity);
}
