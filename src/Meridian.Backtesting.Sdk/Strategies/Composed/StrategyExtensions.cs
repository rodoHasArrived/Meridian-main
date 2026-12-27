namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// The vocabulary strategy definitions are written in: the functions, instrument fields, and
/// variables an expression may use. Start from <see cref="CreateDefault"/> and register more to
/// extend the language without changing the engine.
/// </summary>
/// <remarks>
/// A definition is only meaningful together with the vocabulary it was written against, so the
/// same instance must be used to validate, describe (<see cref="StrategyBuilderCatalog"/>), and
/// run it.
/// </remarks>
public sealed class StrategyExtensions
{
    private readonly Dictionary<string, StrategyFunction> _functions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StrategyInstrumentField> _fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StrategyVariable> _variables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names the grammar itself owns; nothing may be registered under them.</summary>
    internal static readonly IReadOnlySet<string> ReservedNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "true", "false", "if", "coalesce", "is_null" };

    /// <summary>Creates a vocabulary holding every built-in function, field, and variable.</summary>
    public static StrategyExtensions CreateDefault()
    {
        var extensions = new StrategyExtensions();
        BuiltInStrategyVocabulary.Register(extensions);
        return extensions;
    }

    /// <summary>Registered functions, by name.</summary>
    public IReadOnlyCollection<StrategyFunction> Functions => _functions.Values;

    /// <summary>Registered instrument fields, by name.</summary>
    public IReadOnlyCollection<StrategyInstrumentField> Fields => _fields.Values;

    /// <summary>Registered variables, by name.</summary>
    public IReadOnlyCollection<StrategyVariable> Variables => _variables.Values;

    /// <summary>Adds a function.</summary>
    /// <exception cref="ArgumentException">The name is invalid, reserved, or already taken.</exception>
    public StrategyExtensions Register(StrategyFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        RequireFreeName(function.Name, _functions.ContainsKey(function.Name), "function");
        _functions.Add(function.Name, function);
        return this;
    }

    /// <summary>Adds an instrument field, read as <c>Alias.name</c>.</summary>
    /// <exception cref="ArgumentException">The name is invalid, reserved, or already taken.</exception>
    public StrategyExtensions Register(StrategyInstrumentField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        RequireFreeName(field.Name, _fields.ContainsKey(field.Name), "field");
        _fields.Add(field.Name, field);
        return this;
    }

    /// <summary>Adds a variable, read by its bare name.</summary>
    /// <exception cref="ArgumentException">The name is invalid, reserved, or already taken.</exception>
    public StrategyExtensions Register(StrategyVariable variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        RequireFreeName(variable.Name, _variables.ContainsKey(variable.Name), "variable");
        _variables.Add(variable.Name, variable);
        return this;
    }

    internal bool TryGetFunction(string name, out StrategyFunction function) => _functions.TryGetValue(name, out function!);

    internal bool TryGetField(string name, out StrategyInstrumentField field) => _fields.TryGetValue(name, out field!);

    internal bool TryGetVariable(string name, out StrategyVariable variable) => _variables.TryGetValue(name, out variable!);

    internal static bool IsName(string? name) =>
        !string.IsNullOrEmpty(name)
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static void RequireFreeName(string name, bool taken, string kind)
    {
        if (!IsName(name))
            throw new ArgumentException($"A {kind} name must be letters, digits, or underscores, starting with a letter: '{name}'.");
        if (ReservedNames.Contains(name))
            throw new ArgumentException($"'{name}' is reserved by the expression grammar.");
        if (taken)
            throw new ArgumentException($"A {kind} named '{name}' is already registered.");
    }
}

/// <summary>One argument of a <see cref="StrategyFunction"/>, for validation messages and builder UIs.</summary>
/// <param name="Name">Argument name.</param>
/// <param name="Description">What it means.</param>
/// <param name="Optional">True when it may be left out.</param>
/// <param name="Constant">
/// True when it must be a number or a parameter rather than a value that changes day to day
/// (a window length, for example).
/// </param>
/// <param name="Condition">
/// True when the argument is a true/false condition rather than a number. Only
/// <c>aligned-v2</c> definitions check it; <c>builder-v1</c> passes any value as a number.
/// </param>
public sealed record StrategyFunctionParameter(string Name, string Description, bool Optional = false, bool Constant = false, bool Condition = false);

/// <summary>A function callable from strategy expressions.</summary>
public abstract class StrategyFunction
{
    /// <param name="name">Name used in expressions.</param>
    /// <param name="category">Grouping for builder UIs, for example <c>Math</c> or <c>Rolling</c>.</param>
    /// <param name="description">One-line description.</param>
    /// <param name="parameters">Arguments in call order; optional ones last.</param>
    private protected StrategyFunction(string name, string category, string description, IReadOnlyList<StrategyFunctionParameter> parameters)
    {
        Name = name;
        Category = category;
        Description = description;
        Parameters = parameters;

        var seenOptional = false;
        foreach (var parameter in parameters)
        {
            if (seenOptional && !parameter.Optional)
                throw new ArgumentException($"Function '{name}': a required argument cannot follow an optional one.");
            seenOptional |= parameter.Optional;
        }
    }

    /// <summary>Name used in expressions.</summary>
    public string Name { get; }

    /// <summary>Grouping for builder UIs.</summary>
    public string Category { get; }

    /// <summary>One-line description.</summary>
    public string Description { get; }

    /// <summary>Arguments in call order.</summary>
    public IReadOnlyList<StrategyFunctionParameter> Parameters { get; }

    /// <summary>How the function treats financial units; <c>null</c> when it does not say.</summary>
    public StrategyFunctionUnits? Units { get; set; }

    /// <summary>True when the last argument may be repeated (as in <c>min(a, b, c, ...)</c>).</summary>
    public bool Variadic { get; protected init; }

    /// <summary>Call form, for example <c>zscore(value, window, [min_observations])</c>.</summary>
    public string Signature =>
        $"{Name}({string.Join(", ", Parameters.Select(p => p.Optional ? $"[{p.Name}]" : p.Name))}{(Variadic ? ", ..." : "")})";
}

/// <summary>
/// A function of today's values only. It is called with every argument present; a missing
/// argument makes the result missing without calling it.
/// </summary>
public sealed class ScalarStrategyFunction : StrategyFunction
{
    private readonly Func<double[], double> _evaluate;

    /// <param name="name">Name used in expressions.</param>
    /// <param name="category">Grouping for builder UIs.</param>
    /// <param name="description">One-line description.</param>
    /// <param name="parameters">Arguments in call order.</param>
    /// <param name="evaluate">Computes the result. A non-finite result is treated as missing.</param>
    /// <param name="variadic">True when the last argument may be repeated.</param>
    public ScalarStrategyFunction(
        string name,
        string category,
        string description,
        IReadOnlyList<StrategyFunctionParameter> parameters,
        Func<double[], double> evaluate,
        bool variadic = false)
        : base(name, category, description, parameters)
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        if (parameters.Any(parameter => parameter.Constant))
            throw new ArgumentException($"Function '{name}': scalar functions do not take constant-only arguments.");
        _evaluate = evaluate;
        Variadic = variadic;
    }

    internal double? Invoke(double[] arguments)
    {
        var result = _evaluate(arguments);
        return double.IsFinite(result) ? result : null;
    }
}

/// <summary>
/// A function of today's values across several instruments. Unlike a scalar function it works on
/// whichever values are present, so one member without data does not blank the whole group.
/// </summary>
/// <remarks>
/// Written with a group, as in <c>cs_mean(sectors, member.close)</c>, it is expanded to one
/// argument per member before it is compiled; it can also be called with the values listed.
/// </remarks>
public sealed class CrossSectionalStrategyFunction : StrategyFunction
{
    private readonly Func<double, double[], double> _evaluate;

    /// <param name="name">Name used in expressions.</param>
    /// <param name="description">One-line description.</param>
    /// <param name="comparesOne">True when it places one member's value among the others, as a rank does.</param>
    /// <param name="evaluate">
    /// Computes the result from the member's own value (zero unless <paramref name="comparesOne"/>)
    /// and the values present, of which there is at least one. A non-finite result is missing.
    /// </param>
    public CrossSectionalStrategyFunction(string name, string description, bool comparesOne, Func<double, double[], double> evaluate)
        : base(name, "Cross-section", description, [new("group", "Group to range over."), new("value", "Value of each member, which it reads as member.")])
    {
        ArgumentNullException.ThrowIfNull(evaluate);
        ComparesOne = comparesOne;
        _evaluate = evaluate;
    }

    /// <summary>True when it places one member's value among the others.</summary>
    public bool ComparesOne { get; }

    /// <summary>Evaluates over listed values, the member's own first when it compares one.</summary>
    internal double? Invoke(ReadOnlySpan<double?> arguments)
    {
        var self = 0d;
        if (ComparesOne)
        {
            if (arguments[0] is not { } own)
                return null;
            self = own;
            arguments = arguments[1..];
        }

        var present = new List<double>(arguments.Length);
        foreach (var argument in arguments)
        {
            if (argument is { } value)
                present.Add(value);
        }

        if (present.Count == 0)
            return null;
        var result = _evaluate(self, [.. present]);
        return double.IsFinite(result) ? result : null;
    }
}

/// <summary>
/// A function that remembers earlier days: a rolling statistic or an indicator. Its value
/// arguments come first and are evaluated every trading day; its constant arguments follow and
/// are fixed when the definition is compiled.
/// </summary>
/// <remarks>
/// The engine creates one instance per place the function is written, advances it exactly once
/// per trading day, and resets it after a data gap. Stateful functions are only allowed in
/// series, which is what guarantees that once-a-day cadence.
/// </remarks>
public sealed class StatefulStrategyFunction : StrategyFunction
{
    private readonly Func<IReadOnlyList<double?>, IStatefulStrategyFunctionInstance> _create;

    /// <param name="name">Name used in expressions.</param>
    /// <param name="category">Grouping for builder UIs.</param>
    /// <param name="description">One-line description.</param>
    /// <param name="parameters">Value arguments first, then constant arguments.</param>
    /// <param name="create">
    /// Builds an instance from the constant arguments, in declared order, with <c>null</c> for an
    /// optional one left out. Throw <see cref="ArgumentException"/> to reject them; the message
    /// is shown to the strategy author.
    /// </param>
    public StatefulStrategyFunction(
        string name,
        string category,
        string description,
        IReadOnlyList<StrategyFunctionParameter> parameters,
        Func<IReadOnlyList<double?>, IStatefulStrategyFunctionInstance> create)
        : base(name, category, description, parameters)
    {
        ArgumentNullException.ThrowIfNull(create);
        var constantSeen = false;
        foreach (var parameter in parameters)
        {
            if (constantSeen && !parameter.Constant)
                throw new ArgumentException($"Function '{name}': value arguments must come before constant arguments.");
            constantSeen |= parameter.Constant;
        }

        if (parameters.Count == 0 || parameters[0].Constant || parameters.Any(p => !p.Constant && p.Optional))
            throw new ArgumentException($"Function '{name}': a stateful function needs at least one required value argument.");
        _create = create;
    }

    /// <summary>Number of leading arguments evaluated every day.</summary>
    public int ValueArgumentCount => Parameters.Count(parameter => !parameter.Constant);

    internal IStatefulStrategyFunctionInstance Create(IReadOnlyList<double?> constants) => _create(constants);
}

/// <summary>The state of one use of a <see cref="StatefulStrategyFunction"/>.</summary>
public interface IStatefulStrategyFunctionInstance
{
    /// <summary>
    /// Takes today's inputs and returns today's value, or <c>null</c> when it cannot be computed
    /// yet. Called once per trading day; an input is <c>null</c> when it is missing that day.
    /// </summary>
    double? Advance(ReadOnlySpan<double?> inputs);

    /// <summary>Forgets everything, as if no day had been seen.</summary>
    void Reset();
}

/// <summary>A per-instrument value read as <c>Alias.name</c>.</summary>
/// <param name="Name">Field name.</param>
/// <param name="Description">One-line description.</param>
/// <param name="Read">Reads the field; <c>null</c> when it is unavailable.</param>
public sealed record StrategyInstrumentField(
    string Name,
    string Description,
    Func<StrategyInstrumentSnapshot, StrategyEvaluationContext, double?> Read)
{
    /// <summary>Financial unit of the field; <c>null</c> when unknown.</summary>
    public StrategyUnit? Unit { get; set; }
}

/// <summary>Where a <see cref="StrategyVariable"/> may be used.</summary>
public enum StrategyVariableScope
{
    /// <summary>Any expression.</summary>
    Anywhere,

    /// <summary>Only the exit conditions of a trade rule, where there is an open trade to describe.</summary>
    ExitConditions
}

/// <summary>A strategy-wide value read by its bare name.</summary>
/// <param name="Name">Variable name.</param>
/// <param name="Description">One-line description.</param>
/// <param name="Read">Reads the variable; <c>null</c> when it is unavailable.</param>
/// <param name="Scope">Where it may be used.</param>
public sealed record StrategyVariable(
    string Name,
    string Description,
    Func<StrategyEvaluationContext, double?> Read,
    StrategyVariableScope Scope = StrategyVariableScope.Anywhere)
{
    /// <summary>Financial unit of the variable; <c>null</c> when unknown.</summary>
    public StrategyUnit? Unit { get; set; }

    /// <summary>
    /// True when a definition may use the name for its own series or parameter, which then takes
    /// its place. Set it on a variable added to a vocabulary that definitions already use.
    /// </summary>
    public bool YieldsToDeclaredName { get; init; }
}

/// <summary>Market state of one instrument on the current trading day.</summary>
public sealed class StrategyInstrumentSnapshot
{
    private readonly int _maxStaleDays;
    private readonly bool _requireFreshPrices;

    internal StrategyInstrumentSnapshot(string alias, string symbol, int maxStaleDays, bool requireFreshPrices = false)
    {
        Alias = alias;
        Symbol = symbol;
        _maxStaleDays = maxStaleDays;
        _requireFreshPrices = requireFreshPrices;
    }

    /// <summary>Alias used in expressions.</summary>
    public string Alias { get; }

    /// <summary>Market-data symbol.</summary>
    public string Symbol { get; }

    /// <summary>Most recent bar, which may be from an earlier day; <c>null</c> before the first print.</summary>
    public HistoricalBar? LastBar { get; private set; }

    /// <summary>True when the instrument printed a bar today.</summary>
    public bool PrintedToday { get; private set; }

    /// <summary>Trading days since the instrument last printed.</summary>
    public int StaleDays { get; private set; }

    /// <summary>True when <see cref="LastBar"/> is too old to stand in for a current price.</summary>
    public bool IsStale => LastBar is not null && StaleDays > _maxStaleDays;

    /// <summary>Last bar while it is still usable as a current price.</summary>
    public HistoricalBar? CurrentBar => IsStale ? null : LastBar;

    /// <summary>Last close while it is still usable as a current price.</summary>
    public decimal? Close => CurrentBar?.Close;

    /// <summary>
    /// The bar signals may read: <see cref="CurrentBar"/>, or nothing on a day without a bar
    /// when the definition requires fresh prices.
    /// </summary>
    public HistoricalBar? SignalBar => _requireFreshPrices && !PrintedToday ? null : CurrentBar;

    /// <summary>Signed shares held: negative when short.</summary>
    public long Position { get; internal set; }

    /// <summary>Recorded terms and dividend history for the instrument; empty when none was supplied.</summary>
    public StrategyInstrumentReference Reference { get; internal set; } = StrategyInstrumentReference.Empty;

    internal HistoricalBar? PendingBar { get; set; }

    internal DateOnly PendingBarDate { get; set; }

    internal void CloseDay(bool printed)
    {
        PrintedToday = printed;
        if (printed)
        {
            LastBar = PendingBar;
            StaleDays = 0;
        }
        else if (LastBar is not null)
        {
            StaleDays++;
        }
    }
}

/// <summary>Everything an expression can read on one trading day.</summary>
public sealed class StrategyEvaluationContext
{
    internal StrategyEvaluationContext(StrategyInstrumentSnapshot[] instruments, int seriesCount)
    {
        InstrumentArray = instruments;
        SeriesValues = new double?[seriesCount];
    }

    internal StrategyInstrumentSnapshot[] InstrumentArray { get; }

    internal double?[] SeriesValues { get; }

    /// <summary>Instruments in declaration order.</summary>
    public IReadOnlyList<StrategyInstrumentSnapshot> Instruments => InstrumentArray;

    /// <summary>Current trading day.</summary>
    public DateOnly Date { get; internal set; }

    /// <summary>Previous trading day in the data, warm-up included; <c>null</c> on the first.</summary>
    public DateOnly? PreviousDate { get; internal set; }

    /// <summary>Count of trading days seen so far, starting at 1.</summary>
    public int TradingDay { get; internal set; }

    /// <summary>Portfolio value at today's close.</summary>
    public decimal PortfolioValue { get; internal set; }

    /// <summary>Cash at today's close.</summary>
    public decimal Cash { get; internal set; }

    /// <summary>Portfolio value at the previous trading day's close; <c>null</c> on the first day.</summary>
    public decimal? PreviousPortfolioValue { get; internal set; }

    /// <summary>Highest portfolio value seen at any close so far.</summary>
    public decimal PeakPortfolioValue { get; internal set; }

    /// <summary>Trading days the rule's trade has been open; set only while exits are evaluated.</summary>
    public double? HoldingDays { get; internal set; }

    /// <summary>Return of the rule's trade against not having traded; set only while exits are evaluated.</summary>
    public double? TradeReturn { get; internal set; }

    /// <summary>Highest <see cref="TradeReturn"/> since entry, never below zero; set only while an open trade is evaluated.</summary>
    public double? PeakTradeReturn { get; internal set; }

    /// <summary>Additions the open trade has made; set only while an open trade is evaluated.</summary>
    public double? ScaleInsDone { get; internal set; }

    /// <summary>Partial closes the open trade has made; set only while an open trade is evaluated.</summary>
    public double? ScaleOutsDone { get; internal set; }

    /// <summary>Trading days since the rule last closed a trade; <c>null</c> when it never has.</summary>
    public double? DaysSinceExit { get; internal set; }
}
