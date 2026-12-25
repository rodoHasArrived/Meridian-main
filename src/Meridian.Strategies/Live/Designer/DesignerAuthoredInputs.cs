using System.Globalization;
using System.Text;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Live.Designer;

/// <summary>
/// Reads the optional cost assumptions and risk limits a Strategy Designer document authors.
/// </summary>
/// <remarks>
/// Every identity that includes these inputs adds them only when they are present, so a document
/// without them keeps the revision hash, strategy version, and artifact id it had before the
/// fields existed.
/// </remarks>
public static class DesignerAuthoredInputs
{
    /// <summary>Run parameter recording that a backtest used the design's own costs, not a preset.</summary>
    public const string CostSourceParameterKey = "designerCostSource";

    /// <summary>Value of <see cref="CostSourceParameterKey"/> for authored costs.</summary>
    public const string AuthoredCostSource = "authored";

    /// <summary>Artifact risk-limit keys.</summary>
    public const string MaxPositionNotionalKey = "maxPositionNotional";
    public const string MaxGrossExposureKey = "maxGrossExposure";
    public const string MaxDailyLossKey = "maxDailyLoss";

    /// <summary>Largest accepted risk limit, in USD. Anything larger is a typing mistake, not a limit.</summary>
    public const decimal MaxRiskLimitValue = 1_000_000_000_000m;

    /// <summary>Largest accepted per-share commission, in USD.</summary>
    public const decimal MaxPerShareCommission = 100m;

    /// <summary>Largest accepted percentage commission, in basis points of notional (100%).</summary>
    public const decimal MaxPercentageCommissionBps = 10_000m;

    /// <summary>
    /// Largest accepted per-order commission minimum or maximum, in USD. A larger floor or cap is
    /// a typing mistake (1000000 for 1.00), and would charge it on every fill of the backtest.
    /// </summary>
    public const decimal MaxCommissionPerOrder = 10_000m;

    /// <summary>Largest accepted market impact coefficient.</summary>
    public const decimal MaxMarketImpactCoefficient = 100m;

    /// <summary>True when the document authors at least one risk limit.</summary>
    public static bool HasRiskLimits(StrategyDesignDocument document) =>
        document.RiskLimits is { } limits &&
        (limits.MaxPositionNotional is not null || limits.MaxGrossExposure is not null || limits.MaxDailyLoss is not null);

    /// <summary>True when the document authors its own cost assumptions.</summary>
    public static bool HasCostAssumptions(StrategyDesignDocument document) => document.CostAssumptions is not null;

    /// <summary>
    /// The authored limits as artifact risk-limit inputs, or null when the document authors none,
    /// which hashes exactly as the earlier artifacts that carried no limits.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ToRiskLimitMap(StrategyDesignDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!HasRiskLimits(document))
            return null;

        var limits = document.RiskLimits!;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (limits.MaxPositionNotional is { } position)
            map[MaxPositionNotionalKey] = Canonical(position);
        if (limits.MaxGrossExposure is { } gross)
            map[MaxGrossExposureKey] = Canonical(gross);
        if (limits.MaxDailyLoss is { } loss)
            map[MaxDailyLossKey] = Canonical(loss);
        return map;
    }

    /// <summary>
    /// The authored cost and fill settings, or null when the document authors none. Call only for
    /// a document that passed validation; an unknown enum name throws.
    /// </summary>
    public static CostAndFillSettings? ResolveCostSettings(StrategyDesignDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.CostAssumptions is not { } costs)
            return null;
        if (!TryParse(costs, out var settings))
            throw new InvalidOperationException("The design's cost assumptions name an unknown commission type or fill rule.");
        return settings;
    }

    /// <summary>
    /// Applies authored cost and fill settings to a retained realism descriptor, for comparing a
    /// draft against a run under the run's other execution assumptions.
    /// </summary>
    public static ExecutionRealismDescriptor ApplyTo(ExecutionRealismDescriptor realism, CostAndFillSettings settings)
    {
        ArgumentNullException.ThrowIfNull(realism);
        ArgumentNullException.ThrowIfNull(settings);
        return realism with
        {
            CommissionKind = settings.CommissionKind,
            CommissionRate = settings.CommissionRate,
            CommissionMinimum = settings.CommissionMinimum,
            CommissionMaximum = settings.CommissionMaximum ?? decimal.MaxValue,
            SlippageBasisPoints = settings.SlippageBasisPoints,
            MarketImpactCoefficient = settings.MarketImpactCoefficient,
            MaxParticipationRate = settings.MaxParticipationRate,
            FillTiming = settings.FillTiming,
            FillConservatism = settings.FillConservatism,
            CommissionScheduleId = settings.CommissionScheduleId,
            CommissionScheduleVersion = settings.CommissionScheduleVersion
        };
    }

    /// <summary>True when <paramref name="realism"/> already carries exactly these cost settings.</summary>
    public static bool Matches(ExecutionRealismDescriptor realism, CostAndFillSettings settings) =>
        realism.CommissionKind == settings.CommissionKind &&
        realism.CommissionRate == settings.CommissionRate &&
        realism.CommissionMinimum == settings.CommissionMinimum &&
        realism.CommissionMaximum == (settings.CommissionMaximum ?? decimal.MaxValue) &&
        realism.SlippageBasisPoints == settings.SlippageBasisPoints &&
        realism.MarketImpactCoefficient == settings.MarketImpactCoefficient &&
        realism.MaxParticipationRate == settings.MaxParticipationRate &&
        realism.FillTiming == settings.FillTiming &&
        realism.FillConservatism == settings.FillConservatism &&
        string.Equals(realism.CommissionScheduleId, settings.CommissionScheduleId, StringComparison.Ordinal) &&
        string.Equals(realism.CommissionScheduleVersion, settings.CommissionScheduleVersion, StringComparison.Ordinal);

    /// <summary>
    /// Canonical, field-named description of the authored costs, one entry per setting, for the
    /// revision hash and the version diff. Empty when the document authors none.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> DescribeCosts(StrategyDesignDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.CostAssumptions is not { } costs)
            return [];

        var fields = new List<KeyValuePair<string, string>>
        {
            new(nameof(costs.CommissionKind), costs.CommissionKind ?? string.Empty),
            new(nameof(costs.CommissionRate), Canonical(costs.CommissionRate)),
            new(nameof(costs.CommissionMinimum), Canonical(costs.CommissionMinimum)),
            new(nameof(costs.CommissionMaximum), costs.CommissionMaximum is { } maximum ? Canonical(maximum) : "uncapped"),
            new(nameof(costs.SlippageBasisPoints), Canonical(costs.SlippageBasisPoints)),
            new(nameof(costs.MarketImpactCoefficient), Canonical(costs.MarketImpactCoefficient)),
            new(nameof(costs.MaxParticipationRate), Canonical(costs.MaxParticipationRate)),
            new(nameof(costs.FillTiming), costs.FillTiming ?? string.Empty),
            new(nameof(costs.FillConservatism), costs.FillConservatism ?? string.Empty)
        };
        if (costs.CommissionScheduleId is not null)
            fields.Add(new(nameof(costs.CommissionScheduleId), costs.CommissionScheduleId));
        if (costs.CommissionScheduleVersion is not null)
            fields.Add(new(nameof(costs.CommissionScheduleVersion), costs.CommissionScheduleVersion));
        return fields;
    }

    /// <summary>
    /// Appends the authored inputs to a revision hash builder, length-prefixed. Appends nothing
    /// for a document that authors none, so its earlier hash is unchanged.
    /// </summary>
    internal static void AppendCanonical(StringBuilder builder, StrategyDesignDocument document)
    {
        var costs = DescribeCosts(document);
        if (costs.Count > 0)
        {
            Append(builder, "authored-costs.v1");
            foreach (var (key, value) in costs)
            {
                Append(builder, key);
                Append(builder, value);
            }
            builder.Append('\u001e');
        }

        if (ToRiskLimitMap(document) is { } limits)
        {
            Append(builder, "authored-risk-limits.v1");
            foreach (var pair in limits.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                Append(builder, pair.Key);
                Append(builder, pair.Value);
            }
            builder.Append('\u001e');
        }
    }

    /// <summary>Canonicalizes the authored inputs: enum names, trimmed schedule ids, and no empty limit set.</summary>
    public static StrategyDesignDocument Normalize(StrategyDesignDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var costs = document.CostAssumptions;
        if (costs is not null)
        {
            costs = costs with
            {
                CommissionKind = CanonicalName<BacktestCommissionKind>(costs.CommissionKind),
                FillTiming = CanonicalName<FillTiming>(costs.FillTiming),
                FillConservatism = CanonicalName<FillConservatism>(costs.FillConservatism),
                CommissionScheduleId = string.IsNullOrWhiteSpace(costs.CommissionScheduleId) ? null : costs.CommissionScheduleId.Trim(),
                CommissionScheduleVersion = string.IsNullOrWhiteSpace(costs.CommissionScheduleVersion) ? null : costs.CommissionScheduleVersion.Trim()
            };
        }

        return document with
        {
            CostAssumptions = costs,
            RiskLimits = HasRiskLimits(document) ? document.RiskLimits : null
        };
    }

    /// <summary>Problems with the authored inputs, each phrased for the operator. Empty when valid or absent.</summary>
    public static IReadOnlyList<(string Code, string Severity, string Message)> Validate(StrategyDesignDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var problems = new List<(string Code, string Severity, string Message)>();

        if (document.CostAssumptions is { } costs)
        {
            if (!TryParse(costs, out var settings))
            {
                problems.Add(("CostAssumptionsInvalid", "error",
                    "Cost assumptions need a known commission type (PerShare, Percentage, Free, BrokerSchedule), " +
                    "fill timing, and limit and stop fill rule."));
            }
            else
            {
                foreach (var problem in settings.Validate())
                    problems.Add(("CostAssumptionsInvalid", "error", "Cost assumptions: " + problem));
                if (settings.CommissionKind == BacktestCommissionKind.PerShare && settings.CommissionRate > MaxPerShareCommission)
                    problems.Add(("CostAssumptionsInvalid", "error",
                        $"Cost assumptions: a per-share commission above ${Canonical(MaxPerShareCommission)} is not a realistic rate."));
                if (settings.CommissionKind == BacktestCommissionKind.Percentage && settings.CommissionRate > MaxPercentageCommissionBps)
                    problems.Add(("CostAssumptionsInvalid", "error",
                        $"Cost assumptions: a percentage commission cannot exceed {Canonical(MaxPercentageCommissionBps)} bps (100% of notional)."));
                if (settings.CommissionMinimum > MaxCommissionPerOrder)
                    problems.Add(("CostAssumptionsInvalid", "error",
                        $"Cost assumptions: a minimum commission above ${Canonical(MaxCommissionPerOrder)} per order is not a realistic value."));
                if (settings.CommissionMaximum is { } commissionCap && commissionCap > MaxCommissionPerOrder)
                    problems.Add(("CostAssumptionsInvalid", "error",
                        $"Cost assumptions: a maximum commission above ${Canonical(MaxCommissionPerOrder)} per order is not a realistic cap. Leave it blank for no cap."));
                if (settings.MarketImpactCoefficient > MaxMarketImpactCoefficient)
                    problems.Add(("CostAssumptionsInvalid", "error",
                        $"Cost assumptions: a market impact coefficient above {Canonical(MaxMarketImpactCoefficient)} is not a realistic value."));
            }
        }

        if (document.RiskLimits is { } limits)
        {
            ValidateLimit(problems, "Max position notional", limits.MaxPositionNotional);
            ValidateLimit(problems, "Max gross exposure", limits.MaxGrossExposure);
            ValidateLimit(problems, "Max daily loss", limits.MaxDailyLoss);
            if (limits.MaxPositionNotional is { } position && limits.MaxGrossExposure is { } gross &&
                gross > 0m && position > gross)
            {
                problems.Add(("RiskLimitRedundant", "warning",
                    "Max position notional is above max gross exposure, so the gross exposure limit binds first."));
            }
        }

        return problems;
    }

    private static void ValidateLimit(List<(string Code, string Severity, string Message)> problems, string label, decimal? value)
    {
        if (value is not { } limit)
            return;
        if (limit <= 0m)
            problems.Add(("RiskLimitInvalid", "error", $"{label} must be greater than zero. Leave it blank for no limit."));
        else if (limit > MaxRiskLimitValue)
            problems.Add(("RiskLimitInvalid", "error",
                $"{label} cannot exceed {MaxRiskLimitValue.ToString("N0", CultureInfo.InvariantCulture)} USD."));
    }

    private static bool TryParse(CostAndFillSettingsDto costs, out CostAndFillSettings settings)
    {
        settings = null!;
        if (!TryParseName<BacktestCommissionKind>(costs.CommissionKind, out var kind) ||
            !TryParseName<FillTiming>(costs.FillTiming, out var timing) ||
            !TryParseName<FillConservatism>(costs.FillConservatism, out var conservatism))
            return false;

        settings = new CostAndFillSettings(kind, costs.CommissionRate, costs.CommissionMinimum, costs.CommissionMaximum,
            costs.SlippageBasisPoints, costs.MarketImpactCoefficient, costs.MaxParticipationRate, timing, conservatism,
            costs.CommissionScheduleId, costs.CommissionScheduleVersion);
        return true;
    }

    // Names only: Enum.TryParse also accepts numbers, which would let "7" pass as a commission type.
    private static bool TryParseName<TEnum>(string? value, out TEnum parsed) where TEnum : struct, Enum
    {
        parsed = default;
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || !char.IsAsciiLetter(name[0]))
            return false;
        return Enum.TryParse(name, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);
    }

    private static string CanonicalName<TEnum>(string? value) where TEnum : struct, Enum =>
        TryParseName<TEnum>(value, out var parsed) ? parsed.ToString() : value?.Trim() ?? string.Empty;

    private static string Canonical(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static void Append(StringBuilder builder, string value) =>
        builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
}
