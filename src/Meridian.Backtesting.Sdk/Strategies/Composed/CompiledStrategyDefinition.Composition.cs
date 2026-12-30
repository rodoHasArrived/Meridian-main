using System.Globalization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Selections, trade stages, parameter rules and unit checks of a compiled definition.</summary>
internal sealed partial class CompiledStrategyDefinition
{
    private StrategyDefinitionExpansion _expansion = null!;

    /// <summary>The definition as it runs, with groups and components written out.</summary>
    public StrategyDefinition Expanded => _definition;

    public CompiledSelection[] Selections { get; private set; } = [];

    // ------------------------------------------------------------------ //
    //  Selections                                                          //
    // ------------------------------------------------------------------ //

    private void CompileSelections()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selections = new List<CompiledSelection>();
        for (var s = 0; s < _expansion.Selections.Count; s++)
        {
            var (rule, members) = _expansion.Selections[s];
            var path = $"selections[{s}]";
            var errorsBefore = ErrorCount;

            Check(!string.IsNullOrWhiteSpace(rule.Name) && names.Add(rule.Name), $"{path}.name", "Every selection needs a unique name.");
            Check(rule.EveryDays >= 0, $"{path}.everyDays", "EveryDays cannot be negative.");
            Check(rule.MinimumMembers >= 1, $"{path}.minimumMembers", "MinimumMembers must be at least 1.");
            Check(rule.Tolerance is >= 0m and < 1m, $"{path}.tolerance", "Tolerance must be at least 0 and below 1.");
            Check(Enum.IsDefined(rule.Prefer), $"{path}.prefer", "Unknown preference.");
            Check(Enum.IsDefined(rule.Unfilled), $"{path}.unfilled", "Unknown choice for unfilled slots.");
            Check(rule.ShortCount is null || _definition.AllowShort, $"{path}.shortCount", "This selection sells short, which the definition does not allow.");
            Check(rule.ShortExposure is null || rule.ShortCount is not null, $"{path}.shortExposure", "A short exposure needs a short count.");
            CheckOrderStyle(rule.Order, $"{path}.order");
            for (var other = 0; other < s; other++)
            {
                Check(!_expansion.Selections[other].Members.Any(existing => members.Any(member => Same(member.Member.Instrument, existing.Member.Instrument))),
                    $"{path}.group", $"Selections '{_expansion.Selections[other].Rule.Name}' and '{rule.Name}' choose from the same instrument, so each would sell what the other bought.");
            }

            StrategyExpression? Required(string? text, string name) => StrategyExpression.TryCompile(text, Scope(false, false), $"{path}.{name}", _diagnostics,
                name is "when" or "eligible" ? StrategyExpressionKind.Condition : StrategyExpressionKind.Number);
            StrategyExpression? Optional(string? text, string name) => text is null ? null : Required(text, name);

            var compiled = new CompiledSelection(rule)
            {
                When = Required(rule.When, "when")!,
                Count = Required(rule.Count, "count")!,
                KeepWithin = Optional(rule.KeepWithin, "keepWithin"),
                ShortCount = Optional(rule.ShortCount, "shortCount"),
                Exposure = Required(rule.Exposure, "exposure")!,
                ShortExposure = Optional(rule.ShortExposure, "shortExposure"),
                MaxWeight = Optional(rule.MaxWeight, "maxWeight"),
                Members =
                [
                    .. members.Where(member => _instrumentIndex.ContainsKey(member.Member.Instrument)).Select(member => new CompiledSelectionMember(
                        _instrumentIndex[member.Member.Instrument],
                        member.Member,
                        Optional(member.Eligible, "eligible"),
                        Required(member.Score, "score")!,
                        Optional(member.WeightBy, "weightBy")))
                ]
            };
            if (ErrorCount == errorsBefore)
                selections.Add(compiled);
        }

        Selections = [.. selections];
    }

    // ------------------------------------------------------------------ //
    //  Trade stages                                                        //
    // ------------------------------------------------------------------ //

    private CompiledStage[] CompileScaleIns(TradeRule rule, string path)
    {
        var stages = new List<CompiledStage>();
        for (var i = 0; i < (rule.ScaleIns?.Count ?? 0); i++)
        {
            var stage = rule.ScaleIns![i];
            if (CompileStage(stage.Reason, stage.When, stage.Notional, $"{path}.scaleIns[{i}]", "notional") is { } compiled)
                stages.Add(compiled);
        }

        return [.. stages];
    }

    private CompiledStage[] CompileScaleOuts(TradeRule rule, string path)
    {
        var stages = new List<CompiledStage>();
        for (var i = 0; i < (rule.ScaleOuts?.Count ?? 0); i++)
        {
            var stage = rule.ScaleOuts![i];
            if (double.TryParse(stage.Fraction, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction))
                Check(fraction is > 0d and < 1d, $"{path}.scaleOuts[{i}].fraction", "The fraction to close must be above 0 and below 1; use an exit to close the whole trade.");
            if (CompileStage(stage.Reason, stage.When, stage.Fraction, $"{path}.scaleOuts[{i}]", "fraction") is { } compiled)
                stages.Add(compiled);
        }

        return [.. stages];
    }

    private CompiledStage? CompileStage(string reason, string when, string size, string path, string sizeName)
    {
        var ok = Check(!string.IsNullOrWhiteSpace(reason), $"{path}.reason", "Every stage needs a reason.");
        var condition = StrategyExpression.TryCompile(when, Scope(false, true), $"{path}.when", _diagnostics, StrategyExpressionKind.Condition);
        var amount = StrategyExpression.TryCompile(size, Scope(false, true), $"{path}.{sizeName}", _diagnostics, StrategyExpressionKind.Number);
        return ok && condition is not null && amount is not null ? new CompiledStage(reason, condition, amount) : null;
    }

    // ------------------------------------------------------------------ //
    //  Parameters                                                          //
    // ------------------------------------------------------------------ //

    private void CompileParameterRules()
    {
        foreach (var (name, specification) in _definition.ParameterSpecifications ?? new Dictionary<string, ParameterSpecification>())
        {
            var path = $"parameterSpecifications.{name}";
            if (!Check(_definition.Parameters.Keys.Contains(name, StringComparer.OrdinalIgnoreCase), path, $"'{name}' is not a parameter of the definition."))
                continue;
            Check(specification.Unit is null || StrategyUnit.TryParse(specification.Unit, out _), path,
                $"Unknown unit '{specification.Unit}' for parameter '{name}'; use {string.Join(", ", StrategyUnit.Names)}.");
            Check(!(specification.Min > specification.Max), path, $"The smallest value of parameter '{name}' is above its largest.");
            if (!_parameters.TryGetValue(name, out var value))
                continue;
            var valuePath = $"parameters.{name}";
            Check(!(value < specification.Min), valuePath, $"Parameter '{name}' is {Text(value)}, below its smallest allowed value {Text(specification.Min)}.");
            Check(!(value > specification.Max), valuePath, $"Parameter '{name}' is {Text(value)}, above its largest allowed value {Text(specification.Max)}.");
            Check(!specification.WholeNumber || value == Math.Floor(value), valuePath, $"Parameter '{name}' is {Text(value)}, but must be a whole number.");
        }

        if (_definition.ParameterConstraints is not { Count: > 0 } constraints)
            return;

        // A constraint decides whether a set of values makes sense before any market is seen, so
        // it may read nothing that changes from day to day.
        var arithmetic = new StrategyExtensions();
        foreach (var function in _extensions.Functions.OfType<ScalarStrategyFunction>())
            arithmetic.Register(function);
        var nothing = new StrategyEvaluationContext([], 0);
        for (var i = 0; i < constraints.Count; i++)
        {
            var path = $"parameterConstraints[{i}]";
            Check(!string.IsNullOrWhiteSpace(constraints[i].Reason), $"{path}.reason", "Every parameter constraint needs a reason.");
            var scope = new ExpressionScope
            {
                Extensions = arithmetic,
                Semantics = _semantics,
                Parameters = _parameters,
                Instruments = new Dictionary<string, int>(),
                InstrumentConstants = [],
                References = [],
                Series = new Dictionary<string, int>(),
                DeclaredLater = new HashSet<string>(),
                UsedParameters = [], // being constrained is not being used
                EvaluatedReferenceConstants = []
            };
            if (StrategyExpression.TryCompile(constraints[i].Require, scope, $"{path}.require", _diagnostics, StrategyExpressionKind.Condition) is { } require)
                Check(require.IsTrue(nothing), $"{path}.require", $"The parameters break a constraint: {constraints[i].Reason} ({constraints[i].Require}).");
        }
    }

    private static string Text(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";

    // ------------------------------------------------------------------ //
    //  Units                                                               //
    // ------------------------------------------------------------------ //

    /// <summary>Checks every expression for mixed financial units, once everything has compiled.</summary>
    private void CheckUnits()
    {
        if (HasErrors)
            return;

        var declared = new Dictionary<string, StrategyUnit>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, specification) in _definition.ParameterSpecifications ?? new Dictionary<string, ParameterSpecification>())
        {
            if (StrategyUnit.TryParse(specification.Unit, out var unit))
                declared[name] = unit;
        }

        StrategyUnit? UnitOf(string name)
        {
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
            {
                if (declared.TryGetValue(name, out var unit))
                    return unit;
                return _names.Contains(name) || !_extensions.TryGetVariable(name, out var variable) ? null : variable.Unit;
            }

            var field = name[(dot + 1)..];
            if (!_instrumentIndex.TryGetValue(name[..dot], out var index) || _constants[index].ContainsKey(field))
                return null;
            if (field.StartsWith("days_to_", StringComparison.OrdinalIgnoreCase))
                return StrategyUnit.DayCount;
            if (field.ToLowerInvariant() is "annual_dividend" or "redemption_price" or "conversion_price")
                return StrategyUnit.Price;
            return _extensions.TryGetField(field, out var known) ? known.Unit : null;
        }

        void Judge(string? text, string path, StrategyUnit? expected, string role)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            var (result, findings, _) = StrategyUnitAnalysis.Analyze(
                text, UnitOf, name => _extensions.TryGetFunction(name, out var function) ? function : null, _definition.StrictUnits);
            foreach (var finding in findings)
                Unit(path, $"The expression {finding}.");
            if (expected is { } wanted && result.Unit is { } actual && actual != wanted)
                Unit(path, $"{role} should be {(role == Condition ? "true or false" : wanted.Describe())}, but this is {actual.Describe()}.");
            if (path.StartsWith("series[", StringComparison.Ordinal) && result.Unit is { } seriesUnit)
                declared[Series[int.Parse(path["series[".Length..path.IndexOf(']', StringComparison.Ordinal)], CultureInfo.InvariantCulture)].Name] = seriesUnit;
        }

        for (var i = 0; i < Series.Length; i++)
            Judge(Series[i].Expression?.Text, $"series[{i}].expression", null, "The series");
        for (var r = 0; r < _definition.Rules.Count; r++)
        {
            var rule = _definition.Rules[r];
            Judge(rule.Entry, $"rules[{r}].entry", StrategyUnit.Ratio, Condition);
            Judge(rule.Notional, $"rules[{r}].notional", StrategyUnit.Cash, "The trade size");
            for (var i = 0; i < rule.Filters.Count; i++)
                Judge(rule.Filters[i].Require, $"rules[{r}].filters[{i}].require", StrategyUnit.Ratio, Condition);
            for (var i = 0; i < rule.Exits.Count; i++)
                Judge(rule.Exits[i].When, $"rules[{r}].exits[{i}].when", StrategyUnit.Ratio, Condition);
            for (var i = 0; i < (rule.ScaleIns?.Count ?? 0); i++)
            {
                Judge(rule.ScaleIns![i].When, $"rules[{r}].scaleIns[{i}].when", StrategyUnit.Ratio, Condition);
                Judge(rule.ScaleIns[i].Notional, $"rules[{r}].scaleIns[{i}].notional", StrategyUnit.Cash, "The amount added");
            }

            for (var i = 0; i < (rule.ScaleOuts?.Count ?? 0); i++)
            {
                Judge(rule.ScaleOuts![i].When, $"rules[{r}].scaleOuts[{i}].when", StrategyUnit.Ratio, Condition);
                Judge(rule.ScaleOuts[i].Fraction, $"rules[{r}].scaleOuts[{i}].fraction", StrategyUnit.Ratio, "The fraction closed");
            }
        }

        for (var r = 0; r < _definition.Rebalances.Count; r++)
        {
            Judge(_definition.Rebalances[r].When, $"rebalances[{r}].when", StrategyUnit.Ratio, Condition);
            for (var i = 0; i < _definition.Rebalances[r].Targets.Count; i++)
                Judge(_definition.Rebalances[r].Targets[i].Weight, $"rebalances[{r}].targets[{i}].weight", StrategyUnit.Ratio, "A target weight");
        }

        for (var h = 0; h < _definition.Halts.Count; h++)
            Judge(_definition.Halts[h].When, $"halts[{h}].when", StrategyUnit.Ratio, Condition);
        for (var s = 0; s < _expansion.Selections.Count; s++)
        {
            var (rule, members) = _expansion.Selections[s];
            var path = $"selections[{s}]";
            Judge(rule.When, $"{path}.when", StrategyUnit.Ratio, Condition);
            Judge(rule.Count, $"{path}.count", StrategyUnit.Ratio, "The number held");
            Judge(rule.KeepWithin, $"{path}.keepWithin", StrategyUnit.Ratio, "The rank kept");
            Judge(rule.ShortCount, $"{path}.shortCount", StrategyUnit.Ratio, "The number sold short");
            Judge(rule.Exposure, $"{path}.exposure", StrategyUnit.Ratio, "The exposure");
            Judge(rule.ShortExposure, $"{path}.shortExposure", StrategyUnit.Ratio, "The short exposure");
            Judge(rule.MaxWeight, $"{path}.maxWeight", StrategyUnit.Ratio, "The largest weight");
            foreach (var member in members)
            {
                Judge(member.Eligible, $"{path}.eligible", StrategyUnit.Ratio, Condition);
                Judge(member.Score, $"{path}.score", null, "The score");
                Judge(member.WeightBy, $"{path}.weightBy", null, "The weight");
            }
        }
    }

    private const string Condition = "A condition";

    private void Unit(string path, string message)
    {
        if (_definition.StrictUnits)
            Error(path, message);
        else
            Warn(path, message);
    }

    // ------------------------------------------------------------------ //
    //  Warnings and locations                                              //
    // ------------------------------------------------------------------ //

    /// <summary>Points out instruments a selection shares with something else that sets their position.</summary>
    private void WarnSharedPositions()
    {
        foreach (var (selection, s) in Selections.Select((selection, s) => (selection, s)))
        {
            var owned = selection.Members.Select(member => member.Instrument).ToHashSet();
            var shared = Rebalances.Where(rebalance => rebalance.Targets.Any(target => owned.Contains(target.Instrument))).Select(rebalance => rebalance.Name)
                .Concat(Rules.Where(rule => rule.Legs.Any(leg => owned.Contains(leg.Instrument))).Select(rule => rule.Name))
                .Concat(BaseAllocations.Any(allocation => owned.Contains(allocation.Instrument)) ? ["the base allocation"] : [])
                .ToArray();
            if (shared.Length > 0)
            {
                Warn($"selections[{s}].group",
                    $"Selection '{selection.Rule.Name}' sets the whole position in each member of its group, including what {string.Join(", ", shared)} buys there.");
            }
        }
    }

    /// <summary>
    /// Moves findings about the expanded definition to where the author wrote them. A mistake in a
    /// per-member expression is found once for each member and reported once.
    /// </summary>
    private void PlaceDiagnostics()
    {
        var placed = new List<StrategyDefinitionDiagnostic>(_expansion.Diagnostics);
        var seen = new HashSet<(string, StrategyDiagnosticSeverity)>();
        foreach (var diagnostic in _diagnostics)
        {
            var (path, perMember) = _expansion.MapPath(diagnostic.Path);
            perMember |= path.StartsWith("selections[", StringComparison.Ordinal)
                && (path.EndsWith("].eligible", StringComparison.Ordinal) || path.EndsWith("].score", StringComparison.Ordinal) || path.EndsWith("].weightBy", StringComparison.Ordinal));
            if (!perMember || seen.Add((path, diagnostic.Severity)))
                placed.Add(diagnostic with { Path = path });
        }

        _diagnostics.Clear();
        _diagnostics.AddRange(placed);
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A stage of an open trade: its condition and its size (dollars added, or fraction closed).</summary>
internal sealed record CompiledStage(string Reason, StrategyExpression When, StrategyExpression Size);

internal sealed record CompiledSelection(SelectionRule Rule)
{
    public required StrategyExpression When { get; init; }
    public required StrategyExpression Count { get; init; }
    public StrategyExpression? KeepWithin { get; init; }
    public StrategyExpression? ShortCount { get; init; }
    public required StrategyExpression Exposure { get; init; }
    public StrategyExpression? ShortExposure { get; init; }
    public StrategyExpression? MaxWeight { get; init; }
    public required CompiledSelectionMember[] Members { get; init; }
}

internal sealed record CompiledSelectionMember(
    int Instrument, GroupMember Membership, StrategyExpression? Eligible, StrategyExpression Score, StrategyExpression? WeightBy);
