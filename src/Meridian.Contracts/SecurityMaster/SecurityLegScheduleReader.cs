using System.Text.Json;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Reads swap-leg rows and their dated notional and reset schedules without repairing them. A
/// selected container, row or member that cannot be typed is reported with its source path, using
/// the diagnostic codes <see cref="SecurityEconomicScheduleParser"/> uses for record-level schedules.
/// </summary>
/// <remarks>
/// An absent or null container is still absent, an empty leg container still falls through to the
/// next alias or source, and a reset row may still omit its fixing. Notional steps must be positive
/// because the write path refuses any other value.
/// </remarks>
internal sealed class SecurityLegScheduleReader
{
    private readonly List<SecurityScheduleDiagnostic> _diagnostics = [];

    /// <summary>Refuses once every malformed row has been collected, so none is hidden by the first.</summary>
    public void ThrowIfInvalid()
    {
        if (_diagnostics.Count > 0)
        {
            throw new SecurityScheduleValidationException(_diagnostics);
        }
    }

    /// <summary>The objects of the first declared container, or null when no alias declares one.</summary>
    public IReadOnlyList<(JsonElement Row, string Path)>? ReadRows(JsonElement source, string[] aliases, string sourcePath)
    {
        foreach (var alias in aliases)
        {
            if (!SecurityTermReader.TryGetProperty(source, alias, out var container)
                || container.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            var path = sourcePath.Length == 0 ? alias : $"{sourcePath}.{alias}";
            if (container.ValueKind != JsonValueKind.Array)
            {
                Report("SM_SCHEDULE_CONTAINER_INVALID", path, "A schedule must be an array.");
                return [];
            }

            var rows = new List<(JsonElement, string)>();
            var index = 0;
            foreach (var item in container.EnumerateArray())
            {
                var rowPath = $"{path}[{index++}]";
                if (item.ValueKind == JsonValueKind.Object)
                {
                    rows.Add((item, rowPath));
                }
                else
                {
                    Report("SM_SCHEDULE_ROW_INVALID", rowPath, "Each schedule row must be an object.");
                }
            }

            return rows;
        }

        return null;
    }

    public StructuredCashFlowNotionalStep[] ReadNotionalSteps(
        JsonElement leg, string legPath, string[] containers, string[] dates, string[] amounts,
        DateOnly? first = null, DateOnly? last = null)
    {
        var steps = new List<StructuredCashFlowNotionalStep>();
        foreach (var (row, path) in ReadDatedRows(leg, legPath, containers, dates, out var parsedDates))
        {
            var notional = ReadValue(row, path, amounts, required: true);
            if (notional is <= 0m)
            {
                Report("SM_SCHEDULE_RANGE_INVALID", $"{path}.{amounts[0]}", "Notional steps must be greater than zero.");
            }

            if (parsedDates.TryGetValue(path, out var date) && (date < first || date > last))
            {
                Report("SM_SCHEDULE_RANGE_INVALID", path, "Notional steps must fall within the swap's effective and maturity dates.");
            }
            else if (notional is > 0m and { } amount && parsedDates.ContainsKey(path))
            {
                steps.Add(new StructuredCashFlowNotionalStep(date, amount));
            }
        }

        return [.. steps];
    }

    /// <summary>A leg's own number. Null when no alias declares it; a value that is not a number is reported.</summary>
    public decimal? ReadOptionalDecimal(JsonElement leg, string legPath, string[] aliases, bool mustBePositive = false)
    {
        var value = ReadValue(leg, legPath, aliases, required: false);
        if (mustBePositive && value is <= 0m)
        {
            Report("SM_SCHEDULE_RANGE_INVALID", $"{legPath}.{aliases[0]}", "A leg notional must be greater than zero.");
        }

        return value;
    }

    /// <summary>A leg's own flag. False when no alias declares it; a value that is not a boolean is reported.</summary>
    public bool ReadOptionalBoolean(JsonElement leg, string legPath, string[] aliases)
    {
        if (FindDeclared(leg, aliases, out var member) is not { } declared)
        {
            return false;
        }

        if (declared.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return declared.GetBoolean();
        }

        if (declared.ValueKind == JsonValueKind.String && bool.TryParse(declared.GetString(), out var parsed))
        {
            return parsed;
        }

        Report("SM_SCHEDULE_VALUE_INVALID", $"{legPath}.{member}", "The leg value must be a boolean or boolean string.");
        return false;
    }

    public StructuredCashFlowResetFixing[] ReadResets(
        JsonElement leg, string legPath, string[] containers, string[] dates, string[] fixings)
    {
        var resets = new List<StructuredCashFlowResetFixing>();
        foreach (var (row, path) in ReadDatedRows(leg, legPath, containers, dates, out var parsedDates))
        {
            var fixing = ReadValue(row, path, fixings, required: false);
            if (parsedDates.TryGetValue(path, out var date))
            {
                resets.Add(new StructuredCashFlowResetFixing(date, fixing));
            }
        }

        return [.. resets];
    }

    private IReadOnlyList<(JsonElement Row, string Path)> ReadDatedRows(
        JsonElement leg, string legPath, string[] containers, string[] dateAliases, out Dictionary<string, DateOnly> dates)
    {
        dates = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var rows = ReadRows(leg, containers, legPath) ?? [];
        var seen = new HashSet<DateOnly>();
        foreach (var (row, path) in rows)
        {
            var declared = FindDeclared(row, dateAliases, out var member);
            var memberPath = $"{path}.{member}";
            if (declared is null)
            {
                Report("SM_SCHEDULE_DATE_REQUIRED", memberPath, "A schedule row requires a date.");
            }
            else if (SecurityTermReader.ReadDate(row, member) is not { } date)
            {
                Report("SM_SCHEDULE_DATE_INVALID", memberPath, "The schedule date must be a parseable date or timestamp.");
            }
            else if (!seen.Add(date))
            {
                Report("SM_SCHEDULE_DUPLICATE_DATE", memberPath,
                    "Schedule dates must be unique; same-date leg rows cannot be resolved by input order.");
            }
            else
            {
                dates.Add(path, date);
            }
        }

        return rows;
    }

    private decimal? ReadValue(JsonElement row, string path, string[] aliases, bool required)
    {
        if (FindDeclared(row, aliases, out var member) is not { } declared)
        {
            if (required)
            {
                Report("SM_SCHEDULE_VALUE_REQUIRED", $"{path}.{member}", "A schedule row requires a numeric value.");
            }

            return null;
        }

        if (SecurityScheduleDecimal.TryRead(declared, out var value))
        {
            return value;
        }

        Report("SM_SCHEDULE_VALUE_INVALID", $"{path}.{member}",
            "The schedule value must be a number or invariant decimal string exactly representable as a decimal.");
        return null;
    }

    // Selects the first populated alias. A malformed higher-priority member is reported rather than
    // bypassed for a lower-priority spelling.
    private static JsonElement? FindDeclared(JsonElement row, string[] aliases, out string member)
    {
        foreach (var alias in aliases)
        {
            if (SecurityTermReader.TryGetProperty(row, alias, out var value)
                && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                member = alias;
                return value;
            }
        }

        member = aliases[0];
        return null;
    }

    public void CheckSwapBounds(JsonElement leg, string path)
    {
        foreach (var property in leg.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Null
                && (property.Name.Equals("capRate", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("floorRate", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("rateUnit", StringComparison.OrdinalIgnoreCase)))
                Report("SM_SCHEDULE_TERM_UNSUPPORTED", $"{path}.{property.Name}",
                    "Generic swap legs do not support rate bounds or leg-specific rate units.");
        }
    }

    private void Report(string code, string path, string message) => _diagnostics.Add(new(code, path, message));
}
