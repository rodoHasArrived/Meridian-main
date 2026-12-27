using System.Globalization;
using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Describes how one revision of a strategy definition differs from another, so a reviewer can
/// see why research on the earlier revision does not carry over.
/// </summary>
public static class StrategyDefinitionChanges
{
    /// <summary>
    /// Lists the differences going from <paramref name="earlier"/> to <paramref name="current"/>.
    /// Changes to the name, description or version label are marked as not economic: they do not
    /// alter what the strategy trades.
    /// </summary>
    public static IReadOnlyList<StrategyDefinitionChange> Between(StrategyDefinition earlier, StrategyDefinition current)
    {
        ArgumentNullException.ThrowIfNull(earlier);
        ArgumentNullException.ThrowIfNull(current);
        var changes = new List<StrategyDefinitionChange>();

        Label(changes, "name", earlier.Name, current.Name);
        Label(changes, "description", earlier.Description, current.Description);
        Label(changes, "version label", earlier.Version, current.Version);

        Keyed(changes, "parameters",
            earlier.Parameters.ToDictionary(pair => pair.Key, pair => Number(pair.Value), StringComparer.Ordinal),
            current.Parameters.ToDictionary(pair => pair.Key, pair => Number(pair.Value), StringComparer.Ordinal),
            showValues: true);
        Keyed(changes, "instruments", ByName(earlier.Instruments, item => item.Alias), ByName(current.Instruments, item => item.Alias));
        Keyed(changes, "series", ByName(earlier.Series, item => item.Name), ByName(current.Series, item => item.Name));
        Keyed(changes, "base allocations", ByName(earlier.BaseAllocations, item => item.Instrument), ByName(current.BaseAllocations, item => item.Instrument));
        Keyed(changes, "trade rules", ByName(earlier.Rules, item => item.Name), ByName(current.Rules, item => item.Name));
        Keyed(changes, "rebalances", ByName(earlier.Rebalances, item => item.Name), ByName(current.Rebalances, item => item.Name));
        Keyed(changes, "selections", ByName(earlier.Selections ?? [], item => item.Name), ByName(current.Selections ?? [], item => item.Name));
        Keyed(changes, "groups", ByName(earlier.Groups ?? [], item => item.Name), ByName(current.Groups ?? [], item => item.Name));
        Keyed(changes, "components", ByName(earlier.Components ?? [], item => item.Name), ByName(current.Components ?? [], item => item.Name));
        Keyed(changes, "parameter rules", Specifications(earlier), Specifications(current));
        Keyed(changes, "parameter rules", ByName(earlier.ParameterConstraints ?? [], item => item.Reason), ByName(current.ParameterConstraints ?? [], item => item.Reason));
        Keyed(changes, "halts", ByName(earlier.Halts, item => item.Reason), ByName(current.Halts, item => item.Reason));

        if (earlier.AllowShort != current.AllowShort)
            changes.Add(new("settings", $"Short selling {(current.AllowShort ? "is now allowed" : "is no longer allowed")}."));
        if (earlier.StrictUnits != current.StrictUnits)
            changes.Add(new("settings", $"Strict unit checking changed from {YesNo(earlier.StrictUnits)} to {YesNo(current.StrictUnits)}."));
        if (earlier.MaxOpenTrades != current.MaxOpenTrades)
            changes.Add(new("settings", $"Most open trades changed from {earlier.MaxOpenTrades} to {current.MaxOpenTrades}."));
        if (earlier.Data.MaxStaleDays != current.Data.MaxStaleDays)
            changes.Add(new("data policy", $"Stale-price limit changed from {earlier.Data.MaxStaleDays} to {current.Data.MaxStaleDays} days."));
        if (earlier.Data.ResetWindowsOnGap != current.Data.ResetWindowsOnGap)
            changes.Add(new("data policy", $"Resetting windows on a gap changed from {YesNo(earlier.Data.ResetWindowsOnGap)} to {YesNo(current.Data.ResetWindowsOnGap)}."));
        if (earlier.Data.RequireFreshPrices != current.Data.RequireFreshPrices)
            changes.Add(new("data policy", $"Requiring fresh prices changed from {YesNo(earlier.Data.RequireFreshPrices)} to {YesNo(current.Data.RequireFreshPrices)}."));
        // A setting added to the policy later still counts as a change, even before it has wording here.
        if (earlier.Data != current.Data && changes.TrueForAll(change => change.Area != "data policy"))
            changes.Add(new("data policy", "The data policy changed."));

        return changes;
    }

    private static void Label(List<StrategyDefinitionChange> changes, string what, string before, string after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
            changes.Add(new("labels", $"The {what} changed.", Economic: false));
    }

    private static void Keyed(
        List<StrategyDefinitionChange> changes,
        string area,
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after,
        bool showValues = false)
    {
        foreach (var (key, value) in after)
        {
            if (!before.TryGetValue(key, out var previous))
                changes.Add(new(area, showValues ? $"{key} added with value {value}." : $"{key} added."));
            else if (!string.Equals(previous, value, StringComparison.Ordinal))
                changes.Add(new(area, showValues ? $"{key} changed from {previous} to {value}." : $"{key} changed."));
        }

        foreach (var key in before.Keys.Where(key => !after.ContainsKey(key)))
            changes.Add(new(area, $"{key} removed."));

        // Order decides which rule fires first and which series may read which, so it is a change too.
        if (!showValues && before.Count == after.Count && before.Keys.All(after.ContainsKey) && !before.Keys.SequenceEqual(after.Keys, StringComparer.Ordinal))
            changes.Add(new(area, "The order changed."));
    }

    /// <summary>
    /// Maps each item to its canonical JSON under its name. Items sharing a name (which the
    /// validator reports) are told apart by position so none is lost.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ByName<T>(IReadOnlyList<T> items, Func<T, string> name)
    {
        var map = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++)
        {
            var key = name(items[index]) is { Length: > 0 } text ? text : $"(unnamed {index + 1})";
            if (map.ContainsKey(key))
                key = $"{key} (#{index + 1})";
            map[key] = JsonSerializer.Serialize(items[index], typeof(T), StrategyBuilderJsonContext.Default);
        }

        return map;
    }

    /// <summary>What each parameter is allowed to be, by parameter; the order they are written in means nothing.</summary>
    private static IReadOnlyDictionary<string, string> Specifications(StrategyDefinition definition) =>
        (definition.ParameterSpecifications ?? new Dictionary<string, ParameterSpecification>())
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => JsonSerializer.Serialize(pair.Value, StrategyBuilderJsonContext.Default.ParameterSpecification),
                StringComparer.Ordinal);

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string YesNo(bool value) => value ? "on" : "off";
}
