namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// Financial unit of a value, as powers of money, shares and days. A price is money per share,
/// so a price times a share count is money and a price over a price is a plain ratio.
/// </summary>
/// <param name="Money">Power of money.</param>
/// <param name="Shares">Power of shares.</param>
/// <param name="Days">Power of days.</param>
public readonly record struct StrategyUnit(int Money, int Shares, int Days)
{
    /// <summary>No unit: a ratio, rate, score, count, or condition.</summary>
    public static StrategyUnit Ratio { get; } = new(0, 0, 0);

    /// <summary>An amount of money.</summary>
    public static StrategyUnit Cash { get; } = new(1, 0, 0);

    /// <summary>A number of shares.</summary>
    public static StrategyUnit ShareCount { get; } = new(0, 1, 0);

    /// <summary>Money per share.</summary>
    public static StrategyUnit Price { get; } = new(1, -1, 0);

    /// <summary>A number of days.</summary>
    public static StrategyUnit DayCount { get; } = new(0, 0, 1);

    private static readonly (string Name, StrategyUnit Unit, string Phrase)[] Named =
    [
        ("ratio", Ratio, "a ratio"),
        ("money", Cash, "an amount of money"),
        ("shares", ShareCount, "a number of shares"),
        ("price", Price, "a price per share"),
        ("days", DayCount, "a number of days")
    ];

    /// <summary>Names a unit can be declared by.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Named.Select(named => named.Name)];

    /// <summary>The declared name of this unit, or <c>null</c> when it is a combination without one.</summary>
    public string? Name
    {
        get
        {
            var unit = this;
            return Named.FirstOrDefault(named => named.Unit == unit).Name;
        }
    }

    /// <summary>Reads a declared unit name.</summary>
    public static bool TryParse(string? name, out StrategyUnit unit)
    {
        foreach (var named in Named)
        {
            if (named.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                unit = named.Unit;
                return true;
            }
        }

        unit = Ratio;
        return false;
    }

    /// <summary>The unit in words, for messages.</summary>
    public string Describe()
    {
        var unit = this;
        if (Named.FirstOrDefault(named => named.Unit == unit).Phrase is { } phrase)
            return phrase;
        var parts = new[] { ("money", Money), ("shares", Shares), ("days", Days) }
            .Where(part => part.Item2 != 0)
            .Select(part => part.Item2 == 1 ? part.Item1 : $"{part.Item1}^{part.Item2}");
        return $"a value in {string.Join(" × ", parts)}";
    }

    internal StrategyUnit Times(StrategyUnit other) => new(Money + other.Money, Shares + other.Shares, Days + other.Days);

    internal StrategyUnit Over(StrategyUnit other) => new(Money - other.Money, Shares - other.Shares, Days - other.Days);
}

/// <summary>How a function treats the units of its arguments.</summary>
/// <param name="Result">
/// Unit of the result given each argument's unit; <c>null</c>, for an argument or the result, means unknown.
/// </param>
/// <param name="AgreeingArguments">Leading arguments that must share one unit, such as a value and the level it crosses.</param>
public sealed record StrategyFunctionUnits(Func<IReadOnlyList<StrategyUnit?>, StrategyUnit?> Result, int AgreeingArguments = 0);

/// <summary>
/// Works out the unit of an expression that has already compiled and collects places where it
/// mixes units that cannot be mixed.
/// </summary>
/// <remarks>
/// Only what is known is judged. A constant, an undeclared parameter, or a function that does not
/// say what it returns has an unknown unit, and anything combined with it is accepted. A plain
/// number may stand for any unit when added or compared (<c>A.close &gt; 50</c>). When it scales a
/// value it could be a share count as easily as a multiplier, so the product is unknown unless
/// the definition asks for strict units, where a number that scales carries none.
/// </remarks>
internal sealed class StrategyUnitAnalysis
{
    private readonly List<string> _tokens;
    private readonly Func<string, StrategyUnit?> _unitOf;
    private readonly Func<string, StrategyFunction?> _function;
    private readonly bool _strict;
    private readonly List<string> _findings = [];
    private int _position;

    private StrategyUnitAnalysis(string text, Func<string, StrategyUnit?> unitOf, Func<string, StrategyFunction?> function, bool strict)
    {
        _tokens = [.. StrategyDefinitionExpansion.Tokenize(text).Where(token => !string.IsNullOrWhiteSpace(token))];
        _unitOf = unitOf;
        _function = function;
        _strict = strict;
    }

    /// <summary>A value's unit, and whether it is a plain number that can take on the unit it meets.</summary>
    internal readonly record struct Quantity(StrategyUnit? Unit, bool IsNumber = false);

    /// <summary>Unit of <paramref name="text"/> and what is wrong with it; unknown when the text is not understood.</summary>
    public static (Quantity Result, IReadOnlyList<string> Findings, bool Understood) Analyze(
        string text, Func<string, StrategyUnit?> unitOf, Func<string, StrategyFunction?> function, bool strict)
    {
        var analysis = new StrategyUnitAnalysis(text, unitOf, function, strict);
        try
        {
            var result = analysis.Or();
            return analysis._position == analysis._tokens.Count
                ? (result, [.. analysis._findings.Distinct(StringComparer.Ordinal)], true)
                : (default, [], false);
        }
        catch (FormatException)
        {
            return (default, [], false);
        }
    }

    private Quantity Or()
    {
        var left = And();
        while (Take("|", "|"))
        {
            And();
            left = new(StrategyUnit.Ratio);
        }

        return left;
    }

    private Quantity And()
    {
        var left = Comparison();
        while (Take("&", "&"))
        {
            Comparison();
            left = new(StrategyUnit.Ratio);
        }

        return left;
    }

    private Quantity Comparison()
    {
        var left = Sum();
        if (Take("<", "=") || Take(">", "=") || Take("=", "=") || Take("!", "=") || Take("<") || Take(">"))
        {
            Agree(left, Sum(), "compares");
            return new(StrategyUnit.Ratio);
        }

        return left;
    }

    private Quantity Sum()
    {
        var left = Product();
        while (true)
        {
            if (Take("+"))
                left = Agree(left, Product(), "adds");
            else if (Take("-"))
                left = Agree(left, Product(), "subtracts");
            else
                return left;
        }
    }

    private Quantity Product()
    {
        var left = Unary();
        while (true)
        {
            if (Take("*"))
                left = Scale(left, Unary(), divide: false);
            else if (Take("/"))
                left = Scale(left, Unary(), divide: true);
            else
                return left;
        }
    }

    private Quantity Scale(Quantity left, Quantity right, bool divide)
    {
        if (left.IsNumber && right.IsNumber)
            return left;
        if (_strict)
        {
            left = left.IsNumber ? new(StrategyUnit.Ratio) : left;
            right = right.IsNumber ? new(StrategyUnit.Ratio) : right;
        }

        return left.Unit is { } a && right.Unit is { } b && !left.IsNumber && !right.IsNumber
            ? new(divide ? a.Over(b) : a.Times(b))
            : default;
    }

    private Quantity Unary()
    {
        if (Take("-"))
            return Unary();
        if (_position < _tokens.Count && _tokens[_position] == "!" && !(Peek(1) == "="))
        {
            _position++;
            Unary();
            return new(StrategyUnit.Ratio);
        }

        return Primary();
    }

    private Quantity Primary()
    {
        var token = _position < _tokens.Count ? _tokens[_position++] : throw new FormatException();
        if (token == "(")
        {
            var inner = Or();
            Expect(")");
            return inner;
        }

        if (char.IsAsciiDigit(token[0]) || token[0] == '.')
            return new(null, IsNumber: true);
        if (!char.IsAsciiLetter(token[0]) && token[0] != '_')
            throw new FormatException();
        if (Peek(0) != "(")
        {
            return token.Equals("true", StringComparison.OrdinalIgnoreCase) || token.Equals("false", StringComparison.OrdinalIgnoreCase)
                ? new(StrategyUnit.Ratio)
                : new(_unitOf(token));
        }

        _position++;
        var arguments = new List<Quantity>();
        if (Peek(0) == ")")
        {
            _position++;
        }
        else
        {
            do
            {
                arguments.Add(Or());
            }
            while (Take(","));
            Expect(")");
        }

        return Call(token, arguments);
    }

    private Quantity Call(string name, List<Quantity> arguments)
    {
        if (name.Equals("if", StringComparison.OrdinalIgnoreCase) && arguments.Count == 3)
            return Agree(arguments[1], arguments[2], $"'{name}' chooses between");
        if (name.Equals("coalesce", StringComparison.OrdinalIgnoreCase) && arguments.Count == 2)
            return Agree(arguments[0], arguments[1], $"'{name}' chooses between");
        if (name.Equals("is_null", StringComparison.OrdinalIgnoreCase))
            return new(StrategyUnit.Ratio);
        if (_function(name)?.Units is not { } units)
            return default;

        var agreed = arguments.Count > 0 ? arguments[0] : default;
        foreach (var argument in arguments.Take(Math.Min(units.AgreeingArguments, arguments.Count)).Skip(1))
            agreed = Agree(agreed, argument, $"'{name}' combines");
        var inputs = arguments.Select(argument => argument.Unit).ToList();
        if (units.AgreeingArguments > 1 && inputs.Count > 0)
            inputs[0] = agreed.Unit;
        return new(units.Result(inputs), arguments.Count > 0 && units.AgreeingArguments == arguments.Count && arguments.TrueForAll(argument => argument.IsNumber));
    }

    /// <summary>Combines two values that have to be in the same unit, noting it when they are not.</summary>
    private Quantity Agree(Quantity left, Quantity right, string verb)
    {
        if (left.Unit is { } a && right.Unit is { } b)
        {
            if (a != b)
            {
                _findings.Add($"{verb} {a.Describe()} with {b.Describe()}");
                return default;
            }

            return left;
        }

        if (left.IsNumber)
            return right;
        // One known side is enough: the other has to match it to mean anything.
        return left.Unit is null && !right.IsNumber ? right : left;
    }

    private string? Peek(int ahead) => _position + ahead < _tokens.Count ? _tokens[_position + ahead] : null;

    private bool Take(string first, string? second = null)
    {
        if (Peek(0) != first || (second is not null && Peek(1) != second))
            return false;
        _position += second is null ? 1 : 2;
        return true;
    }

    private void Expect(string token)
    {
        if (!Take(token))
            throw new FormatException();
    }
}
