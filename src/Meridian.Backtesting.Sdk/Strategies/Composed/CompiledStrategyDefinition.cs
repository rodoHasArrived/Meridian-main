using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// A <see cref="StrategyDefinition"/> checked and bound to a vocabulary: every finding about it,
/// and, when there are no errors, the compiled pieces <see cref="ComposedStrategy"/> runs.
/// </summary>
/// <remarks>
/// Compilation reports every problem it can find rather than stopping at the first, so an
/// author (or a builder UI) can fix a definition in one pass. A compiled definition owns the
/// state of its stateful functions, so each strategy instance compiles its own.
/// </remarks>
internal sealed partial class CompiledStrategyDefinition
{
    private readonly List<StrategyDefinitionDiagnostic> _diagnostics = [];
    private readonly StrategyDefinition _definition;
    private readonly StrategyExtensions _extensions;
    private readonly Dictionary<string, int> _instrumentIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _seriesIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StrategyExpressionKind> _seriesKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _parameters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedParameters = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _undeclaredSeries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly StrategyReferenceData _referenceData;
    private IReadOnlyList<IReadOnlyDictionary<string, double>> _constants = [];
    private IReadOnlyList<StrategyInstrumentReference> _references = [];
    private StrategyExpressionSemantics _semantics;

    private CompiledStrategyDefinition(StrategyDefinition definition, StrategyExtensions extensions, StrategyReferenceData referenceData)
    {
        _definition = definition;
        _extensions = extensions;
        _referenceData = referenceData;
    }

    public IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics => _diagnostics;

    internal HashSet<string> EvaluatedReferenceConstants { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The expression rules the definition was compiled under.</summary>
    public StrategyExpressionSemantics Semantics => _semantics;

    public bool HasErrors => ErrorCount > 0 || _expansion.Diagnostics.Any(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error);

    public StrategyInstrumentSnapshot[] Instruments { get; private set; } = [];

    public CompiledSeries[] Series { get; private set; } = [];

    public (int Instrument, decimal Weight)[] BaseAllocations { get; private set; } = [];

    public CompiledTradeRule[] Rules { get; private set; } = [];

    public CompiledRebalance[] Rebalances { get; private set; } = [];

    public CompiledHalt[] Halts { get; private set; } = [];

    public static CompiledStrategyDefinition Compile(
        StrategyDefinition definition, StrategyExtensions extensions, StrategyReferenceData? referenceData = null)
    {
        var expansion = StrategyDefinitionExpansion.Expand(definition, extensions);
        var compiled = new CompiledStrategyDefinition(expansion.Definition, extensions, referenceData ?? StrategyReferenceData.Empty)
        {
            _expansion = expansion
        };
        compiled.CompileHeader();
        compiled.CompileInstruments();
        compiled.CompileParameters();
        compiled.CompileSeries();
        compiled.CompileBaseAllocations();
        compiled.CompileRules();
        compiled.CompileRebalances();
        compiled.CompileHalts();
        compiled.CompileSelections();
        compiled.CompileParameterRules();
        compiled.CheckUnits();
        compiled.AddWarnings();
        compiled.PlaceDiagnostics();
        return compiled;
    }

    // ------------------------------------------------------------------ //
    //  Sections                                                            //
    // ------------------------------------------------------------------ //

    private void CompileHeader()
    {
        Check(!string.IsNullOrWhiteSpace(_definition.Name), "name", "The strategy needs a name.");
        Check(_definition.MaxOpenTrades >= 1, "maxOpenTrades", "MaxOpenTrades must be at least 1.");
        Check(_definition.Data.MaxStaleDays >= 0, "data.maxStaleDays", "MaxStaleDays cannot be negative.");
        Check(_definition.Instruments.Count > 0, "instruments", "The strategy needs at least one instrument.");
        if (StrategyExpressionSemanticsVersion.TryParse(_definition.ExpressionSemantics, out var semantics))
            _semantics = semantics;
        else
            Error("expressionSemantics",
                $"Unknown expression semantics '{_definition.ExpressionSemantics}'; use '{StrategyExpressionSemanticsVersion.BuilderV1}' or '{StrategyExpressionSemanticsVersion.AlignedV2}'.");
    }

    private void CompileInstruments()
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instruments = new List<StrategyInstrumentSnapshot>();
        var constants = new List<IReadOnlyDictionary<string, double>>();
        var references = new List<StrategyInstrumentReference>();
        for (var i = 0; i < _definition.Instruments.Count; i++)
        {
            var instrument = _definition.Instruments[i];
            var path = $"instruments[{i}]";
            var symbol = (instrument.Symbol ?? "").Trim().ToUpperInvariant();
            var ok = Check(StrategyExtensions.IsName(instrument.Alias), $"{path}.alias",
                $"Instrument alias '{instrument.Alias}' must be letters, digits, or underscores, starting with a letter.");
            ok &= Check(symbol.Length > 0, $"{path}.symbol", $"Instrument '{instrument.Alias}' needs a symbol.");
            ok = ok && ClaimName(instrument.Alias, $"{path}.alias");
            ok = ok && Check(symbols.Add(symbol), $"{path}.symbol", $"Symbol '{symbol}' is declared more than once.");

            var instrumentConstants = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in instrument.Constants)
            {
                var constantPath = $"{path}.constants.{name}";
                if (Check(StrategyExtensions.IsName(name), constantPath, $"Constant name '{name}' must be letters, digits, or underscores, starting with a letter.")
                    && Check(!_extensions.TryGetField(name, out _), constantPath, $"Constant '{name}' hides the built-in field of the same name.")
                    && Check(double.IsFinite(value), constantPath, $"Constant '{name}' must be a finite number."))
                {
                    instrumentConstants[name] = value;
                }
            }

            if (!ok)
                continue;
            _instrumentIndex[instrument.Alias] = instruments.Count;
            var reference = _referenceData.For(instrument.Alias);
            instruments.Add(new StrategyInstrumentSnapshot(instrument.Alias, symbol, Math.Max(0, _definition.Data.MaxStaleDays), _definition.Data.RequireFreshPrices)
            {
                Reference = reference
            });
            constants.Add(instrumentConstants);
            references.Add(reference);

            foreach (var (name, value) in instrumentConstants)
            {
                if (reference.Constants.TryGetValue(name, out var recorded) && Math.Abs(recorded - value) > 1e-9 * Math.Max(1d, Math.Abs(recorded)))
                {
                    Warn($"{path}.constants.{name}",
                        $"Constant '{instrument.Alias}.{name}' is {value.ToString(System.Globalization.CultureInfo.InvariantCulture)} here but {recorded.ToString(System.Globalization.CultureInfo.InvariantCulture)} in reference data; the value here is used.");
                }
            }
        }

        Instruments = [.. instruments];
        _constants = constants;
        _references = references;
    }

    private void CompileParameters()
    {
        foreach (var (name, value) in _definition.Parameters)
        {
            var path = $"parameters.{name}";
            if (Check(StrategyExtensions.IsName(name), path, $"Parameter name '{name}' must be letters, digits, or underscores, starting with a letter.")
                && ClaimName(name, path)
                && Check(double.IsFinite(value), path, $"Parameter '{name}' must be a finite number."))
            {
                _parameters[name] = value;
            }
        }
    }

    private void CompileSeries()
    {
        foreach (var series in _definition.Series)
        {
            if (StrategyExtensions.IsName(series.Name))
                _undeclaredSeries.Add(series.Name);
        }

        var compiled = new List<CompiledSeries>();
        for (var i = 0; i < _definition.Series.Count; i++)
        {
            var series = _definition.Series[i];
            var path = $"series[{i}]";
            var named = Check(StrategyExtensions.IsName(series.Name), $"{path}.name",
                    $"Series name '{series.Name}' must be letters, digits, or underscores, starting with a letter.")
                && ClaimName(series.Name, $"{path}.name");

            var scope = Scope(stateful: true, tradeVariables: false);
            StrategyExpression? expression = null;
            if (series.EconomicInput is { } economic)
            {
                Check(string.IsNullOrWhiteSpace(series.Expression), $"{path}.expression", "An economic input cannot also define an expression.");
                Check(Sha256Digest.IsCanonical(economic.ReceiptSha256), $"{path}.economicInput.receiptSha256",
                    "Select an immutable retained economic dataset receipt.");
                Check(!string.IsNullOrWhiteSpace(economic.NativeUnits) && economic.NativeUnits.Length <= 256,
                    $"{path}.economicInput.nativeUnits", "Declare the exact native units from the retained dataset.");
                Check(economic.MaxObservationAgeDays is >= 0 and <= 36500,
                    $"{path}.economicInput.maxObservationAgeDays", "Declare a nonnegative maximum economic observation age.");
            }
            else
                expression = StrategyExpression.TryCompile(series.Expression, scope, $"{path}.expression", _diagnostics);
            if (!named)
                continue;

            // A series whose expression failed still takes its name, so every later reference to
            // it is not reported as a second, misleading "unknown name".
            _undeclaredSeries.Remove(series.Name);
            _seriesIndex[series.Name] = compiled.Count;
            if (expression?.ResultKind == StrategyExpressionKind.Condition)
                _seriesKinds[series.Name] = StrategyExpressionKind.Condition;
            compiled.Add(new CompiledSeries(series.Name, expression, [.. scope.StatefulCalls], series.EconomicInput));
        }

        Series = [.. compiled];
    }

    private void CompileBaseAllocations()
    {
        var allocations = new List<(int, decimal)>();
        for (var i = 0; i < _definition.BaseAllocations.Count; i++)
        {
            var allocation = _definition.BaseAllocations[i];
            var path = $"baseAllocations[{i}]";
            var instrument = InstrumentOf(allocation.Instrument, $"{path}.instrument");
            var weightOk = Check(allocation.Weight is > 0m and <= 1m, $"{path}.weight",
                $"Base allocation weight for '{allocation.Instrument}' must be between 0 and 1.");
            if (instrument is { } index && weightOk
                && Check(allocations.All(existing => existing.Item1 != index), $"{path}.instrument",
                    $"Instrument '{allocation.Instrument}' appears in the base allocation more than once."))
            {
                allocations.Add((index, allocation.Weight));
            }
        }

        Check(allocations.Sum(allocation => allocation.Item2) <= 1m, "baseAllocations", "Base allocation weights cannot sum to more than 1.");
        BaseAllocations = [.. allocations];
    }

    private void CompileRules()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rules = new List<CompiledTradeRule>();
        for (var r = 0; r < _definition.Rules.Count; r++)
        {
            var rule = _definition.Rules[r];
            var path = $"rules[{r}]";
            var errorsBefore = ErrorCount;

            Check(!string.IsNullOrWhiteSpace(rule.Name) && names.Add(rule.Name), $"{path}.name", "Every rule needs a unique name.");
            Check(rule.EntryOrderWorkingDays >= 0, $"{path}.entryOrderWorkingDays", "EntryOrderWorkingDays cannot be negative.");
            Check(rule.CooldownDays >= 0, $"{path}.cooldownDays", "CooldownDays cannot be negative.");
            CheckOrderStyle(rule.EntryOrder, $"{path}.entryOrder");
            CheckOrderStyle(rule.ExitOrder, $"{path}.exitOrder");

            var entry = StrategyExpression.TryCompile(rule.Entry, Scope(false, false), $"{path}.entry", _diagnostics, StrategyExpressionKind.Condition);
            var notional = StrategyExpression.TryCompile(rule.Notional, Scope(false, false), $"{path}.notional", _diagnostics, StrategyExpressionKind.Number);

            var filters = new List<(string, StrategyExpression)>();
            for (var i = 0; i < rule.Filters.Count; i++)
            {
                var filter = rule.Filters[i];
                Check(!string.IsNullOrWhiteSpace(filter.Reason), $"{path}.filters[{i}].reason", "Every filter needs a reason.");
                if (StrategyExpression.TryCompile(filter.Require, Scope(false, false), $"{path}.filters[{i}].require", _diagnostics, StrategyExpressionKind.Condition) is { } require)
                    filters.Add((filter.Reason, require));
            }

            Check(rule.Exits.Count > 0, $"{path}.exits", $"Rule '{rule.Name}' needs at least one exit condition.");
            var exits = new List<(string, StrategyExpression)>();
            for (var i = 0; i < rule.Exits.Count; i++)
            {
                var exit = rule.Exits[i];
                Check(!string.IsNullOrWhiteSpace(exit.Reason), $"{path}.exits[{i}].reason", "Every exit needs a reason.");
                if (StrategyExpression.TryCompile(exit.When, Scope(false, true), $"{path}.exits[{i}].when", _diagnostics, StrategyExpressionKind.Condition) is { } when)
                {
                    WarnMissingLeftOfOr(when, $"{path}.exits[{i}].when", "exit");
                    exits.Add((exit.Reason, when));
                }
            }

            Check(rule.Legs.Count > 0, $"{path}.legs", $"Rule '{rule.Name}' needs at least one leg.");
            var legs = new List<CompiledLeg>();
            for (var i = 0; i < rule.Legs.Count; i++)
            {
                var leg = rule.Legs[i];
                var legPath = $"{path}.legs[{i}]";
                var instrument = InstrumentOf(leg.Instrument, $"{legPath}.instrument");
                Check(leg.Weight > 0m, $"{legPath}.weight", "Leg weights must be positive.");
                Check(Enum.IsDefined(leg.Side), $"{legPath}.side", "Unknown leg side.");
                if (instrument is { } index
                    && Check(legs.All(existing => existing.Instrument != index), $"{legPath}.instrument",
                        $"Rule '{rule.Name}' uses instrument '{leg.Instrument}' in more than one leg."))
                {
                    legs.Add(new CompiledLeg(index, leg.Side, leg.Weight));
                }
            }

            var scaleIns = CompileScaleIns(rule, path);
            var scaleOuts = CompileScaleOuts(rule, path);
            if (ErrorCount == errorsBefore)
            {
                rules.Add(new CompiledTradeRule(
                    rule.Name, entry!, [.. filters], notional!, [.. legs], [.. exits],
                    rule.EntryOrderWorkingDays, rule.CooldownDays, rule.EntryOrder, rule.ExitOrder, rule.BalanceLegs)
                {
                    ScaleIns = scaleIns,
                    ScaleOuts = scaleOuts
                });
            }
        }

        Rules = [.. rules];
    }

    private void CompileRebalances()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rebalances = new List<CompiledRebalance>();
        for (var r = 0; r < _definition.Rebalances.Count; r++)
        {
            var rebalance = _definition.Rebalances[r];
            var path = $"rebalances[{r}]";
            var errorsBefore = ErrorCount;

            Check(!string.IsNullOrWhiteSpace(rebalance.Name) && names.Add(rebalance.Name), $"{path}.name", "Every rebalance needs a unique name.");
            Check(rebalance.EveryDays >= 0, $"{path}.everyDays", "EveryDays cannot be negative.");
            Check(rebalance.Tolerance is >= 0m and < 1m, $"{path}.tolerance", "Tolerance must be at least 0 and below 1.");
            Check(rebalance.Targets.Count > 0, $"{path}.targets", $"Rebalance '{rebalance.Name}' needs at least one target.");
            CheckOrderStyle(rebalance.Order, $"{path}.order");

            // The default gate, "true" (every eligible day), is what the builder writes when the
            // author wrote nothing, so it is not reported as builder-only grammar.
            var when = StrategyExpression.TryCompile(rebalance.When, Scope(false, false), $"{path}.when", _diagnostics, StrategyExpressionKind.Condition,
                reportPortability: !string.Equals(rebalance.When?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
            var targets = new List<(int, StrategyExpression)>();
            for (var i = 0; i < rebalance.Targets.Count; i++)
            {
                var target = rebalance.Targets[i];
                var instrument = InstrumentOf(target.Instrument, $"{path}.targets[{i}].instrument");
                var weight = StrategyExpression.TryCompile(target.Weight, Scope(false, false), $"{path}.targets[{i}].weight", _diagnostics, StrategyExpressionKind.Number);
                if (instrument is { } index && weight is not null
                    && Check(targets.All(existing => existing.Item1 != index), $"{path}.targets[{i}].instrument",
                        $"Rebalance '{rebalance.Name}' targets instrument '{target.Instrument}' more than once."))
                {
                    targets.Add((index, weight));
                }
            }

            if (ErrorCount == errorsBefore)
                rebalances.Add(new CompiledRebalance(rebalance.Name, when!, rebalance.EveryDays, [.. targets], rebalance.Tolerance, rebalance.Order));
        }

        Rebalances = [.. rebalances];
    }

    private void CompileHalts()
    {
        var halts = new List<CompiledHalt>();
        for (var i = 0; i < _definition.Halts.Count; i++)
        {
            var halt = _definition.Halts[i];
            var path = $"halts[{i}]";
            var ok = Check(!string.IsNullOrWhiteSpace(halt.Reason), $"{path}.reason", "Every halt needs a reason.");
            ok &= Check(halt.ResumeAfterDays >= 0, $"{path}.resumeAfterDays", "ResumeAfterDays cannot be negative.");
            var when = StrategyExpression.TryCompile(halt.When, Scope(false, false), $"{path}.when", _diagnostics, StrategyExpressionKind.Condition);
            if (when is not null)
                WarnMissingLeftOfOr(when, $"{path}.when", "halt");
            if (ok && when is not null)
                halts.Add(new CompiledHalt(halt.Reason, when, halt.ResumeAfterDays, halt.CloseOpenTrades));
        }

        Halts = [.. halts];
    }

    private void AddWarnings()
    {
        if (HasErrors)
            return; // usage is only known once everything compiled

        foreach (var name in _parameters.Keys.Where(name => !_usedParameters.Contains(name)))
            Warn($"parameters.{name}", $"Parameter '{name}' is never used.");

        if (_definition.Rules.Count == 0 && _definition.Rebalances.Count == 0 && _definition.BaseAllocations.Count == 0 && Selections.Length == 0)
            Warn("", "The strategy has no base allocation, rules, or rebalances, so it will never trade.");
        WarnSharedPositions();

        if (!_definition.AllowShort)
        {
            for (var r = 0; r < Rules.Length; r++)
            {
                if (Rules[r].Legs.All(leg => leg.Side == TradeLegSide.Sell)
                    && _definition.BaseAllocations.Count == 0 && _definition.Rebalances.Count == 0 && Selections.Length == 0)
                {
                    Warn($"rules[{r}].legs", $"Rule '{Rules[r].Name}' only sells, but nothing in the strategy buys and short selling is off, so it can never trade.");
                }
            }
        }
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    private int ErrorCount => _diagnostics.Count(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error);

    private ExpressionScope Scope(bool stateful, bool tradeVariables) => new()
    {
        Extensions = _extensions,
        Parameters = _parameters,
        Instruments = _instrumentIndex,
        InstrumentConstants = _constants,
        References = _references,
        Series = _seriesIndex,
        DeclaredLater = _undeclaredSeries,
        UsedParameters = _usedParameters,
        EvaluatedReferenceConstants = EvaluatedReferenceConstants,
        AllowStateful = stateful,
        AllowTradeVariables = tradeVariables,
        Semantics = _semantics,
        SeriesKinds = _seriesKinds
    };

    /// <summary>Reserves <paramref name="name"/>, reporting at <paramref name="path"/> why it cannot be used.</summary>
    private bool ClaimName(string name, string path)
    {
        if (StrategyExtensions.ReservedNames.Contains(name) || (_extensions.TryGetVariable(name, out var variable) && !variable.YieldsToDeclaredName))
            return Check(false, path, $"The name '{name}' is already a built-in name; choose another.");
        return Check(_names.Add(name), path, $"The name '{name}' is used more than once.");
    }

    private int? InstrumentOf(string? alias, string path)
    {
        if (alias is not null && _instrumentIndex.TryGetValue(alias, out var index))
            return index;
        Error(path, $"Unknown instrument '{alias}'.");
        return null;
    }

    private void CheckOrderStyle(OrderStyle? style, string path)
    {
        if (!Check(style is not null, path, "The order style is missing."))
            return;
        Check(Enum.IsDefined(style!.Type), $"{path}.type", "Unknown order type.");
        Check(style.LimitOffsetBps is > -10_000m and < 10_000m, $"{path}.limitOffsetBps", "LimitOffsetBps must be between -10000 and 10000.");
    }

    private bool Check(bool condition, string path, string message)
    {
        if (!condition)
            Error(path, message);
        return condition;
    }

    private void Error(string path, string message) =>
        _diagnostics.Add(new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Error, path, message));

    private void Warn(string path, string message) =>
        _diagnostics.Add(new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Warning, path, message));

    /// <summary>
    /// Under <c>aligned-v2</c> a risk-reducing gate (a halt or an exit) whose <c>||</c> has a left
    /// side that can be missing does not fire on a day that side is missing, even when the right
    /// side is true; <c>builder-v1</c> would have fired. The strategy journals that day as
    /// <see cref="ComposedStrategyAction.Unavailable"/>; this tells the author before the run.
    /// </summary>
    private void WarnMissingLeftOfOr(StrategyExpression when, string path, string gate)
    {
        foreach (var left in when.MissingLeftOfOr.Distinct(StringComparer.Ordinal))
        {
            Warn(path,
                $"Under aligned-v2, '||' is read left to right: on a day '{left}' is missing, this {gate} is unavailable and does not fire, even if the right side of '||' is true (builder-v1 would have fired). The run journals such days as Unavailable. To fire on the right side alone, write coalesce({left}, false) || ..., or put an operand that is always available first.");
        }
    }
}

internal sealed record CompiledSeries(string Name, StrategyExpression? Expression, StrategyExpression.StatefulCall[] Stateful,
    FredEconomicSeriesBinding? EconomicInput = null);

internal sealed record CompiledLeg(int Instrument, TradeLegSide Side, decimal Weight);

internal sealed record CompiledTradeRule(
    string Name,
    StrategyExpression Entry,
    (string Reason, StrategyExpression Require)[] Filters,
    StrategyExpression Notional,
    CompiledLeg[] Legs,
    (string Reason, StrategyExpression When)[] Exits,
    int EntryOrderWorkingDays,
    int CooldownDays,
    OrderStyle EntryOrder,
    OrderStyle ExitOrder,
    bool BalanceLegs)
{
    public CompiledStage[] ScaleIns { get; init; } = [];

    public CompiledStage[] ScaleOuts { get; init; } = [];
}

internal sealed record CompiledRebalance(
    string Name,
    StrategyExpression When,
    int EveryDays,
    (int Instrument, StrategyExpression Weight)[] Targets,
    decimal Tolerance,
    OrderStyle Order);

internal sealed record CompiledHalt(string Reason, StrategyExpression When, int ResumeAfterDays, bool CloseOpenTrades);
