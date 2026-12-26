using System.Globalization;
using System.Text;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>A series as it is evaluated after groups and components are expanded.</summary>
/// <param name="Name">Name in the journal and results, for example <c>XLK__momentum</c>.</param>
/// <param name="Expression">Expression in the core vocabulary.</param>
public sealed record ExpandedSeries(string Name, string Expression);

/// <summary>
/// Lowers the authoring constructs of a definition (groups, per-member series, components) to the
/// core model the engine runs: plain instruments, plain series and plain expressions.
/// </summary>
/// <remarks>
/// Lowering is textual and deterministic, so a per-member series behaves exactly like the same
/// series written out by hand, and every tool that reads series sees nothing new. A definition
/// that uses none of these constructs is returned unchanged.
/// </remarks>
internal sealed class StrategyDefinitionExpansion
{
    /// <summary>The name a per-member expression reads its instrument by.</summary>
    public const string MemberName = "member";

    /// <summary>Longest expression expansion may produce, so nested components cannot exhaust memory.</summary>
    private const int MaxExpressionLength = 200_000;

    /// <summary>Most series one definition may expand to.</summary>
    private const int MaxSeries = 5_000;

    private readonly StrategyExtensions _extensions;
    private readonly List<StrategyDefinitionDiagnostic> _diagnostics = [];
    private readonly Dictionary<string, InstrumentGroup> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ExpressionComponent Component, int Order)> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedComponents = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _memberSeriesGroup = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(int Index, bool PerMember)> _seriesOrigins = [];

    private StrategyDefinitionExpansion(StrategyDefinition source, StrategyExtensions extensions)
    {
        _extensions = extensions;
        Definition = source;
    }

    /// <summary>The definition in core form. Its selections are in <see cref="Selections"/> instead.</summary>
    public StrategyDefinition Definition { get; private set; }

    /// <summary>Selections with each per-member expression written out for each member.</summary>
    public IReadOnlyList<ExpandedSelection> Selections { get; private set; } = [];

    /// <summary>Findings about the authoring constructs, at paths in the author's document.</summary>
    public IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics => _diagnostics;

    /// <summary>True when the definition uses a construct that had to be lowered.</summary>
    public bool Changed { get; private set; }

    public static StrategyDefinitionExpansion Expand(StrategyDefinition definition, StrategyExtensions extensions)
    {
        var expansion = new StrategyDefinitionExpansion(definition, extensions);
        if (definition.Groups is { Count: > 0 } || definition.Components is { Count: > 0 } || definition.Selections is { Count: > 0 }
            || definition.Series.Any(series => !string.IsNullOrWhiteSpace(series.ForEach)))
        {
            expansion.Changed = true;
            expansion.Run(definition);
        }

        return expansion;
    }

    /// <summary>Turns a path into the expanded definition back into the author's, and says whether it is a per-member series.</summary>
    public (string Path, bool PerMember) MapPath(string path)
    {
        const string prefix = "series[";
        if (!Changed || !path.StartsWith(prefix, StringComparison.Ordinal))
            return (path, false);
        var end = path.IndexOf(']', StringComparison.Ordinal);
        if (end < 0 || !int.TryParse(path.AsSpan(prefix.Length, end - prefix.Length), CultureInfo.InvariantCulture, out var index) || index >= _seriesOrigins.Count)
            return (path, false);
        var origin = _seriesOrigins[index];
        return ($"{prefix}{origin.Index.ToString(CultureInfo.InvariantCulture)}{path[end..]}", origin.PerMember);
    }

    // ------------------------------------------------------------------ //
    //  Definition                                                          //
    // ------------------------------------------------------------------ //

    private void Run(StrategyDefinition source)
    {
        foreach (var instrument in source.Instruments)
            _aliases.Add(instrument.Alias ?? "");
        var names = new HashSet<string>(
            source.Instruments.Select(instrument => instrument.Alias ?? "").Concat(source.Parameters.Keys).Concat(source.Series.Select(series => series.Name ?? "")),
            StringComparer.OrdinalIgnoreCase);
        ReadGroups(source, names);
        ReadComponents(source, names);
        ReadMemberSeries(source);

        var series = ExpandSeries(source);
        Definition = source with
        {
            Groups = null,
            Components = null,
            Selections = null,
            Series = series,
            Rules = [.. source.Rules.Select((rule, i) => ExpandRule(rule, $"rules[{i}]"))],
            Rebalances =
            [
                .. source.Rebalances.Select((rebalance, i) => rebalance with
                {
                    When = Text(rebalance.When, $"rebalances[{i}].when"),
                    Targets = [.. rebalance.Targets.Select((target, t) => target with { Weight = Text(target.Weight, $"rebalances[{i}].targets[{t}].weight") })]
                })
            ],
            Halts = [.. source.Halts.Select((halt, i) => halt with { When = Text(halt.When, $"halts[{i}].when") })]
        };
        Selections = [.. (source.Selections ?? []).Select(ExpandSelection)];

        if (_diagnostics.Count > 0)
            return;
        for (var i = 0; i < (source.Components?.Count ?? 0); i++)
        {
            if (!_usedComponents.Contains(source.Components![i].Name))
                Report(StrategyDiagnosticSeverity.Warning, $"components[{i}].name", $"Component '{source.Components[i].Name}' is never used.");
        }
    }

    private void ReadGroups(StrategyDefinition source, HashSet<string> names)
    {
        if (source.Groups is { Count: > 0 } && names.Contains(MemberName))
            Error("groups", $"'{MemberName}' names the instrument in per-member expressions, so with groups it cannot also be an instrument, parameter or series.");

        for (var g = 0; g < (source.Groups?.Count ?? 0); g++)
        {
            var group = source.Groups![g];
            var path = $"groups[{g}]";
            var ok = NameIsFree(group.Name, $"{path}.name", "group", names);
            if (group.Members.Count is 0 or > InstrumentGroup.MaxMembers)
            {
                Error($"{path}.members", $"Group '{group.Name}' needs between 1 and {InstrumentGroup.MaxMembers} members.");
                ok = false;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var m = 0; m < group.Members.Count; m++)
            {
                var member = group.Members[m];
                var memberPath = $"{path}.members[{m}]";
                if (!_aliases.Contains(member.Instrument ?? ""))
                {
                    Error($"{memberPath}.instrument", $"Unknown instrument '{member.Instrument}'.");
                    ok = false;
                }
                else if (!seen.Add(member.Instrument!))
                {
                    Error($"{memberPath}.instrument", $"Instrument '{member.Instrument}' is in group '{group.Name}' more than once; use one entry with the dates it belongs.");
                    ok = false;
                }

                if (member is { From: { } from, To: { } to } && to < from)
                {
                    Error($"{memberPath}.to", $"'{member.Instrument}' leaves group '{group.Name}' before it joins.");
                    ok = false;
                }
            }

            // A group with a problem still takes its name, so its uses are not reported as well.
            if (ok || StrategyExtensions.IsName(group.Name))
                _groups.TryAdd(group.Name, group);
        }
    }

    private void ReadComponents(StrategyDefinition source, HashSet<string> names)
    {
        for (var c = 0; c < (source.Components?.Count ?? 0); c++)
        {
            var component = source.Components![c];
            var path = $"components[{c}]";
            var ok = NameIsFree(component.Name, $"{path}.name", "component", names);
            if (ok && _extensions.TryGetFunction(component.Name, out _))
            {
                Error($"{path}.name", $"'{component.Name}' is already a built-in function; choose another name.");
                ok = false;
            }

            var arguments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var p = 0; p < component.Parameters.Count; p++)
            {
                var name = component.Parameters[p];
                if (!StrategyExtensions.IsName(name) || StrategyExtensions.ReservedNames.Contains(name)
                    || name.Equals(MemberName, StringComparison.OrdinalIgnoreCase) || !arguments.Add(name))
                {
                    Error($"{path}.parameters", $"Component '{component.Name}' needs distinct argument names of letters, digits, or underscores that are not reserved; '{name}' is not.");
                }
            }

            if (string.IsNullOrWhiteSpace(component.Expression))
                Error($"{path}.expression", "The expression is empty.");
            if (ok)
                _components[component.Name] = (component, c);
        }
    }

    private void ReadMemberSeries(StrategyDefinition source)
    {
        for (var i = 0; i < source.Series.Count; i++)
        {
            var series = source.Series[i];
            if (string.IsNullOrWhiteSpace(series.ForEach))
                continue;
            var path = $"series[{i}]";
            if (!_groups.TryGetValue(series.ForEach, out var group))
            {
                Error($"{path}.forEach", $"Unknown group '{series.ForEach}'.");
                continue;
            }

            if (series.EconomicInput is not null)
                Error($"{path}.forEach", "An economic input is one series for the whole strategy and cannot be calculated per member.");
            if (!StrategyExtensions.IsName(series.Name))
                continue; // reported when the series is compiled
            if (_extensions.TryGetField(series.Name, out _)
                || source.Instruments.Any(instrument => instrument.Constants.Keys.Contains(series.Name, StringComparer.OrdinalIgnoreCase)))
            {
                Error($"{path}.name", $"'{series.Name}' is already a field or constant of an instrument, so '{MemberName}.{series.Name}' would be ambiguous; choose another name.");
            }

            _memberSeriesGroup[series.Name] = group.Name;
        }
    }

    private List<SeriesDefinition> ExpandSeries(StrategyDefinition source)
    {
        var expanded = new List<SeriesDefinition>();
        for (var i = 0; i < source.Series.Count; i++)
        {
            var series = source.Series[i];
            var path = $"series[{i}].expression";
            if (string.IsNullOrWhiteSpace(series.ForEach) || !_groups.TryGetValue(series.ForEach, out var group))
            {
                // With an unknown group the expression has no member to read, which is not a second mistake.
                var text = series.EconomicInput is not null ? series.Expression : string.IsNullOrWhiteSpace(series.ForEach) ? Text(series.Expression, path) : "0";
                expanded.Add(series with { ForEach = null, Expression = text });
                _seriesOrigins.Add((i, false));
                continue;
            }

            if (expanded.Count + group.Members.Count > MaxSeries)
            {
                Error($"series[{i}].forEach", $"The definition would calculate more than {MaxSeries} series a day.");
                break;
            }

            foreach (var member in group.Members)
            {
                expanded.Add(new SeriesDefinition
                {
                    Name = StrategyExtensions.IsName(series.Name) ? SeriesName(member.Instrument, series.Name) : series.Name,
                    Expression = Text(series.Expression, path, member.Instrument)
                });
                _seriesOrigins.Add((i, true));
            }
        }

        return expanded;
    }

    private TradeRule ExpandRule(TradeRule rule, string path) => rule with
    {
        Entry = Text(rule.Entry, $"{path}.entry"),
        Notional = Text(rule.Notional, $"{path}.notional"),
        Filters = [.. rule.Filters.Select((filter, i) => filter with { Require = Text(filter.Require, $"{path}.filters[{i}].require") })],
        Exits = [.. rule.Exits.Select((exit, i) => exit with { When = Text(exit.When, $"{path}.exits[{i}].when") })],
        ScaleIns = rule.ScaleIns is null ? null :
        [
            .. rule.ScaleIns.Select((stage, i) => stage with
            {
                When = Text(stage.When, $"{path}.scaleIns[{i}].when"),
                Notional = Text(stage.Notional, $"{path}.scaleIns[{i}].notional")
            })
        ],
        ScaleOuts = rule.ScaleOuts is null ? null :
        [
            .. rule.ScaleOuts.Select((stage, i) => stage with
            {
                When = Text(stage.When, $"{path}.scaleOuts[{i}].when"),
                Fraction = Text(stage.Fraction, $"{path}.scaleOuts[{i}].fraction")
            })
        ]
    };

    private ExpandedSelection ExpandSelection(SelectionRule rule, int index)
    {
        var path = $"selections[{index}]";
        string? Optional(string? text, string name) => string.IsNullOrWhiteSpace(text) ? null : Text(text, $"{path}.{name}");
        string? PerMember(string? text, string name, string alias) => string.IsNullOrWhiteSpace(text) ? null : Text(text, $"{path}.{name}", alias);

        IReadOnlyList<GroupMember> members = [];
        if (_groups.TryGetValue(rule.Group ?? "", out var group))
            members = group.Members;
        else
            Error($"{path}.group", $"Unknown group '{rule.Group}'.");

        return new ExpandedSelection(
            rule with
            {
                When = Text(rule.When, $"{path}.when"),
                Count = Text(rule.Count, $"{path}.count"),
                KeepWithin = Optional(rule.KeepWithin, "keepWithin"),
                ShortCount = Optional(rule.ShortCount, "shortCount"),
                Exposure = Text(rule.Exposure, $"{path}.exposure"),
                ShortExposure = Optional(rule.ShortExposure, "shortExposure"),
                MaxWeight = Optional(rule.MaxWeight, "maxWeight")
            },
            [
                .. members.Select(member => new ExpandedSelectionMember(
                    member,
                    PerMember(rule.Eligible, "eligible", member.Instrument),
                    Text(rule.Score, $"{path}.score", member.Instrument),
                    PerMember(rule.WeightBy, "weightBy", member.Instrument)))
            ]);
    }

    internal static string SeriesName(string alias, string name) => $"{alias}__{name}";

    private bool NameIsFree(string? name, string path, string kind, HashSet<string> names)
    {
        if (!StrategyExtensions.IsName(name))
        {
            Error(path, $"A {kind} name must be letters, digits, or underscores, starting with a letter: '{name}'.");
            return false;
        }

        if (StrategyExtensions.ReservedNames.Contains(name!) || name!.Equals(MemberName, StringComparison.OrdinalIgnoreCase) || (_extensions.TryGetVariable(name, out var variable) && !variable.YieldsToDeclaredName))
        {
            Error(path, $"The name '{name}' is already a built-in name; choose another.");
            return false;
        }

        if (names.Add(name))
            return true;
        Error(path, $"The name '{name}' is used more than once.");
        return false;
    }

    // ------------------------------------------------------------------ //
    //  Expressions                                                         //
    // ------------------------------------------------------------------ //

    /// <summary>Expands one expression, reporting one error at <paramref name="path"/> when it cannot be.</summary>
    private string Text(string? text, string path, string? member = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text ?? "";
        try
        {
            return Render(Tokenize(text), new Bindings(member, null, int.MaxValue));
        }
        catch (FormatException ex)
        {
            // Every member repeats the same mistake; it is one finding for the author.
            if (!_diagnostics.Any(existing => existing.Path == path && existing.Severity == StrategyDiagnosticSeverity.Error))
                Error(path, ex.Message);
            return "0"; // the definition already has an error; this only avoids a second one
        }
    }

    /// <param name="Member">Instrument <c>member</c> stands for; null outside per-member expressions.</param>
    /// <param name="Arguments">Component arguments already expanded; null outside a component.</param>
    /// <param name="ComponentsBefore">Only components declared before this position may be called.</param>
    private sealed record Bindings(string? Member, IReadOnlyDictionary<string, string>? Arguments, int ComponentsBefore);

    private string Render(IReadOnlyList<string> tokens, Bindings bindings)
    {
        var output = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!IsIdentifier(token))
            {
                output.Append(token);
            }
            else if (NextSolid(tokens, i + 1) is var open && open < tokens.Count && tokens[open] == "(")
            {
                if (_components.TryGetValue(token, out var component))
                {
                    var arguments = Arguments(tokens, open, token, out i);
                    output.Append(Instantiate(component.Component, component.Order, arguments, bindings));
                }
                else if (_extensions.TryGetFunction(token, out var function) && function is CrossSectionalStrategyFunction crossSection
                    && Arguments(tokens, open, token, out var close) is { Count: > 0 } arguments
                    && _groups.TryGetValue(string.Concat(arguments[0]).Trim(), out var group))
                {
                    output.Append(AcrossGroup(crossSection, group, arguments, bindings));
                    i = close;
                }
                else
                {
                    output.Append(token);
                }
            }
            else
            {
                output.Append(Name(token, bindings));
            }

            if (output.Length > MaxExpressionLength)
                throw new FormatException($"The expression expands to more than {MaxExpressionLength} characters; use fewer nested components or a smaller group.");
        }

        return output.ToString();
    }

    private string Instantiate(ExpressionComponent component, int order, List<IReadOnlyList<string>> arguments, Bindings bindings)
    {
        if (order >= bindings.ComponentsBefore)
            throw new FormatException($"Component '{component.Name}' is used before it is defined; a component may call only the ones above it.");
        if (arguments.Count != component.Parameters.Count)
        {
            throw new FormatException(
                $"Component '{component.Name}({string.Join(", ", component.Parameters)})' was given {arguments.Count} argument(s).");
        }

        _usedComponents.Add(component.Name);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < arguments.Count; i++)
            values[component.Parameters[i]] = Render(arguments[i], bindings).Trim();
        return $"({Render(Tokenize(component.Expression), new Bindings(bindings.Member, values, order))})";
    }

    /// <summary>Writes a cross-sectional call out with one argument per member of the group.</summary>
    private string AcrossGroup(CrossSectionalStrategyFunction function, InstrumentGroup group, List<IReadOnlyList<string>> arguments, Bindings bindings)
    {
        if (arguments.Count != 2)
            throw new FormatException($"'{function.Name}' over a group takes the group and one value, as in {function.Name}({group.Name}, {MemberName}.close).");

        string Value(GroupMember member) => Gate(member, Render(arguments[1], bindings with { Member = member.Instrument }).Trim());

        var values = group.Members.Select(Value).ToList();
        if (function.ComparesOne)
        {
            if (bindings.Member is null)
                throw new FormatException($"'{function.Name}' places one member within its group, so it can only be used where '{MemberName}' can: a series calculated for each member, or a selection's per-member expressions.");
            if (group.Members.FirstOrDefault(member => member.Instrument.Equals(bindings.Member, StringComparison.OrdinalIgnoreCase)) is not { } self)
                throw new FormatException($"'{bindings.Member}' is not in group '{group.Name}', so it has no place in '{function.Name}({group.Name}, ...)'.");
            values.Insert(0, Value(self));
        }

        return $"{function.Name}({string.Join(", ", values)})";
    }

    /// <summary>Makes a member's value missing outside the dates it belongs to the group.</summary>
    private static string Gate(GroupMember member, string value)
    {
        static string Number(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var from = member.From is { } first ? $"calendar_date >= {Number(first)}" : null;
        var to = member.To is { } last ? $"calendar_date <= {Number(last)}" : null;
        var condition = string.Join(" && ", new[] { from, to }.Where(part => part is not null));
        return condition.Length == 0 ? value : $"if({condition}, {value}, 0 / 0)";
    }

    private string Name(string token, Bindings bindings)
    {
        var dot = token.IndexOf('.', StringComparison.Ordinal);
        var head = dot < 0 ? token : token[..dot];
        var rest = dot < 0 ? "" : token[dot..];
        if (bindings.Arguments is { } arguments && arguments.TryGetValue(head, out var argument))
        {
            if (rest.Length == 0)
                return IsIdentifier(argument) || double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number >= 0d ? argument : $"({argument})";
            if (!_aliases.Contains(argument))
                throw new FormatException($"'{token}' reads a field, so argument '{head}' must be an instrument, not \"{argument}\".");
            head = argument;
        }
        else if (head.Equals(MemberName, StringComparison.OrdinalIgnoreCase))
        {
            if (bindings.Member is null)
            {
                // Without groups the word has no special meaning and may be an ordinary name.
                if (_groups.Count == 0)
                    return token;
                throw new FormatException($"'{token}' is only available per member: in a series calculated for each member of a group, a selection's eligibility, score or weight, or inside a cross-sectional function.");
            }

            head = bindings.Member;
        }

        if (rest.Length > 1 && _memberSeriesGroup.TryGetValue(rest[1..], out var groupName))
        {
            if (_groups[groupName].Members.Any(member => member.Instrument.Equals(head, StringComparison.OrdinalIgnoreCase)))
                return SeriesName(_groups[groupName].Members.First(member => member.Instrument.Equals(head, StringComparison.OrdinalIgnoreCase)).Instrument, rest[1..]);
            throw new FormatException($"'{rest[1..]}' is calculated for the members of '{groupName}', and '{head}' is not one of them.");
        }

        if (rest.Length == 0 && _memberSeriesGroup.TryGetValue(head, out var owner))
            throw new FormatException($"'{head}' has a value for each member of '{owner}'; write {MemberName}.{head} or an alias, as in {_groups[owner].Members.FirstOrDefault()?.Instrument}.{head}.");
        return head + rest;
    }

    /// <summary>Splits a call's arguments at its top-level commas; <paramref name="close"/> is the closing parenthesis.</summary>
    private static List<IReadOnlyList<string>> Arguments(IReadOnlyList<string> tokens, int open, string name, out int close)
    {
        var arguments = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        var depth = 0;
        for (var i = open; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "(" && depth++ == 0)
                continue;
            if (token == ")" && --depth == 0)
            {
                if (arguments.Count > 0 || current.Exists(part => !string.IsNullOrWhiteSpace(part)))
                    arguments.Add(current);
                close = i;
                return arguments.Exists(argument => argument.All(string.IsNullOrWhiteSpace))
                    ? throw new FormatException($"An argument of '{name}' is empty.")
                    : arguments;
            }

            if (token == "," && depth == 1)
            {
                arguments.Add(current);
                current = [];
                continue;
            }

            current.Add(token);
        }

        throw new FormatException($"The call to '{name}' is missing its closing ')'.");
    }

    private static int NextSolid(IReadOnlyList<string> tokens, int index)
    {
        while (index < tokens.Count && string.IsNullOrWhiteSpace(tokens[index]))
            index++;
        return index;
    }

    private static bool IsIdentifier(string token) => token.Length > 0 && (char.IsAsciiLetter(token[0]) || token[0] == '_') && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.');

    /// <summary>Splits text into identifiers, numbers, runs of spaces and single symbols; joined, they are the text.</summary>
    internal static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            if (char.IsAsciiLetter(text[i]) || text[i] == '_')
            {
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '_' or '.'))
                    i++;
            }
            else if (char.IsAsciiDigit(text[i]) || text[i] == '.')
            {
                while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.'))
                    i++;
                if (i < text.Length && text[i] is 'e' or 'E')
                {
                    i++;
                    if (i < text.Length && text[i] is '+' or '-')
                        i++;
                    while (i < text.Length && char.IsAsciiDigit(text[i]))
                        i++;
                }
            }
            else if (char.IsWhiteSpace(text[i]))
            {
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                    i++;
            }
            else
            {
                i++;
            }

            tokens.Add(text[start..i]);
        }

        return tokens;
    }

    private void Error(string path, string message) => Report(StrategyDiagnosticSeverity.Error, path, message);

    private void Report(StrategyDiagnosticSeverity severity, string path, string message) =>
        _diagnostics.Add(new StrategyDefinitionDiagnostic(severity, path, message));
}

/// <summary>A selection whose per-member expressions have been written out.</summary>
internal sealed record ExpandedSelection(SelectionRule Rule, IReadOnlyList<ExpandedSelectionMember> Members);

/// <summary>One member's expressions in a selection.</summary>
internal sealed record ExpandedSelectionMember(GroupMember Member, string? Eligible, string Score, string? WeightBy);
