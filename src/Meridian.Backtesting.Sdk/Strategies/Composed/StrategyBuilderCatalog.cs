using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// Everything a strategy author can write, described as data: what a builder UI needs to offer
/// pickers, autocomplete, and inline help, and what an author needs as a reference.
/// </summary>
/// <param name="Functions">Callable functions, including the three that are part of the grammar.</param>
/// <param name="Fields">Per-instrument fields, read as <c>Alias.name</c>.</param>
/// <param name="Variables">Strategy-wide values, read by bare name.</param>
/// <param name="Operators">Operators in precedence order, loosest first.</param>
/// <param name="ReferenceFields">
/// Per-instrument values that come from reference data such as the Security Master, read as
/// <c>Alias.name</c>. Each is available only for instruments that have it on record.
/// </param>
public sealed record StrategyBuilderCatalog(
    IReadOnlyList<StrategyCatalogFunction> Functions,
    IReadOnlyList<StrategyCatalogName> Fields,
    IReadOnlyList<StrategyCatalogName> Variables,
    IReadOnlyList<StrategyCatalogName> Operators,
    IReadOnlyList<StrategyCatalogName> ReferenceFields)
{
    /// <summary>Describes <paramref name="extensions"/>, or the built-in vocabulary when omitted.</summary>
    public static StrategyBuilderCatalog Describe(StrategyExtensions? extensions = null)
    {
        extensions ??= StrategyExtensions.CreateDefault();

        StrategyCatalogFunction Intrinsic(string signature, string description) =>
            new(signature[..signature.IndexOf('(')], "Logic", signature, description, [], SeriesOnly: false);

        var functions = extensions.Functions
            .Select(function => new StrategyCatalogFunction(
                function.Name,
                function.Category,
                function.Signature,
                function.Description,
                [.. function.Parameters.Select(p => new StrategyCatalogParameter(p.Name, p.Description, p.Optional, p.Constant))],
                SeriesOnly: function is StatefulStrategyFunction))
            .Concat(
            [
                Intrinsic("if(condition, when_true, when_false)", "One of two values, chosen by a condition; missing when the condition is missing."),
                Intrinsic("coalesce(value, fallback)", "The value, or the fallback when the value is missing."),
                Intrinsic("is_null(value)", "1 when the value is missing, otherwise 0.")
            ])
            .OrderBy(function => function.Category, StringComparer.Ordinal)
            .ThenBy(function => function.Name, StringComparer.Ordinal)
            .ToArray();

        return new StrategyBuilderCatalog(
            functions,
            [.. extensions.Fields.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => new StrategyCatalogName(f.Name, f.Description, f.Unit?.Name))],
            [.. extensions.Variables.OrderBy(v => v.Name, StringComparer.Ordinal).Select(v => new StrategyCatalogName(
                v.Name,
                v.Scope == StrategyVariableScope.ExitConditions ? $"{v.Description} Exit conditions only." : v.Description,
                v.Unit?.Name))],
            [
                new("||", "Either condition holds."),
                new("&&", "Both conditions hold."),
                new("< <= > >= == !=", "Comparison; the result is 1 or 0."),
                new("+ -", "Addition and subtraction."),
                new("* /", "Multiplication and division; dividing by zero is missing."),
                new("- !", "Negation and logical not.")
            ],
            [.. StrategyReferenceData.WellKnownNames.Select(known => new StrategyCatalogName(known.Name, known.Description))]);
    }
}

/// <summary>A function a strategy expression can call.</summary>
/// <param name="Name">Name used in expressions.</param>
/// <param name="Category">Grouping, for example <c>Math</c>, <c>Rolling</c>, <c>Indicator</c>.</param>
/// <param name="Signature">Call form with argument names.</param>
/// <param name="Description">One-line description.</param>
/// <param name="Parameters">Arguments in call order.</param>
/// <param name="SeriesOnly">True when the function remembers earlier days and may only be used in a series.</param>
public sealed record StrategyCatalogFunction(
    string Name,
    string Category,
    string Signature,
    string Description,
    IReadOnlyList<StrategyCatalogParameter> Parameters,
    bool SeriesOnly);

/// <summary>An argument of a catalogued function.</summary>
/// <param name="Name">Argument name.</param>
/// <param name="Description">What it means.</param>
/// <param name="Optional">True when it may be left out.</param>
/// <param name="Constant">True when it must be a number or a parameter.</param>
public sealed record StrategyCatalogParameter(string Name, string Description, bool Optional, bool Constant);

/// <summary>A named item with its description.</summary>
/// <param name="Name">Name as written in an expression.</param>
/// <param name="Description">One-line description.</param>
/// <param name="Unit">Its financial unit, when it has a known one: ratio, money, shares, price, or days.</param>
public sealed record StrategyCatalogName(
    string Name,
    string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit = null);
