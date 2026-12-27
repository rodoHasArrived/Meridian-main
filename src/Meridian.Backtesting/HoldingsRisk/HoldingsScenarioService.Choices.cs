using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;
using Tokens = Meridian.Contracts.Workstation.HoldingsScenarioTokens;

namespace Meridian.Backtesting.HoldingsRisk;

// Several sets of trades under the same conditions, from one starting point.
public sealed partial class HoldingsScenarioService
{
    public const string ChoicesModelVersion = "holdings-choices/1";
    public const int MaximumConditions = 8;
    public const int MaximumChoices = 5;
    public const int MaximumNameLength = 80;
    private const string DoNothing = "Do nothing";

    /// <summary>Why a comparison cannot be made, or null when it can.</summary>
    public static string? ValidateChoices(HoldingsChoicesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var conditions = request.Conditions ?? [];
        var choices = request.Choices ?? [];
        if (conditions.Count is < 1 or > MaximumConditions)
            return $"Give between one and {MaximumConditions} conditions.";
        if (choices.Count > MaximumChoices)
            return $"Compare at most {MaximumChoices} choices at once.";
        if (NameProblem(conditions.Select(static item => item?.Name), "condition") is { } condition)
            return condition;
        if (NameProblem(choices.Select(static item => item?.Name), "choice") is { } choice)
            return choice;
        if (choices.Any(static item => item.Name.Trim().Equals(DoNothing, StringComparison.OrdinalIgnoreCase)))
            return $"{DoNothing} is always shown. Give your choice another name.";
        if (choices.FirstOrDefault(static item => item.Trades is not { Count: > 0 }) is { } empty)
            return $"{empty.Name.Trim()}: give at least one trade. Doing nothing is always shown.";

        foreach (var item in conditions)
        {
            if (Validate(ScenarioFor(item, request)) is { } invalid)
                return $"{item.Name.Trim()}: {invalid}";
        }

        foreach (var item in choices)
        {
            if (Validate(new HoldingsScenarioRequest(Trades: item.Trades)) is { } invalid)
                return $"{item.Name.Trim()}: {invalid}";
        }

        return null;
    }

    /// <summary>Compares <paramref name="request"/>'s choices on today's <paramref name="book"/>.</summary>
    /// <exception cref="ArgumentException">The request is not valid.</exception>
    public Task<HoldingsChoicesDto> CompareChoicesAsync(HoldingsScenarioBook book, HoldingsChoicesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        return CompareChoicesAsync(ScenarioInputs.Live(book, references, _clock.GetUtcNow()), request, static _ => null, ct);
    }

    /// <summary>The same on kept holdings and prices. A symbol whose price and reference facts were not kept cannot be tried.</summary>
    /// <exception cref="ArgumentException">The request is not valid.</exception>
    public Task<HoldingsChoicesDto> CompareChoicesAsync(HoldingsScenarioBaseline baseline, HoldingsChoicesRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        return CompareChoicesAsync(ScenarioInputs.Kept(baseline), request,
            symbol => baseline.Marks.ContainsKey(symbol) && baseline.References.ContainsKey(symbol) ? null : "Its price and details were not kept. Compare it on today's holdings.", ct);
    }

    private static async Task<HoldingsChoicesDto> CompareChoicesAsync(ScenarioInputs inputs, HoldingsChoicesRequest request, Func<string, string?> notKept, CancellationToken ct)
    {
        if (ValidateChoices(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));
        request = request with
        {
            Conditions = [.. request.Conditions.Select(static item => item with { Name = item.Name.Trim(), SymbolMoves = Normalise(item.SymbolMoves) })],
            Choices = [.. (request.Choices ?? []).Select(static item => new HoldingsChoiceDto(item.Name.Trim(), Normalise(item.Trades)))]
        };

        var book = inputs.Book;
        var traded = request.Choices.SelectMany(static choice => choice.Trades).Select(static trade => trade.Symbol).Distinct(StringComparer.Ordinal).ToArray();
        var (lines, included, left, heldCount, problem) = await PrepareAsync(inputs, traded, request.OptionRatePercent, request.OptionDividendYieldPercent, ct, notKept).ConfigureAwait(false);
        HoldingsLeftOutDto[] leftOut = [.. left.Select(static line => new HoldingsLeftOutDto(line.Symbol, line.Excluded!))];
        if (problem is not null)
            return new HoldingsChoicesDto(Tokens.StatusUnavailable, problem, ChoicesModelVersion, inputs.Now, request.RecordId, book.Currency, book.PortfolioValue, book.Cash,
                null, null, null, request, null, [], leftOut, [], [], [], null);

        // One unit of each holding is repriced once per condition; every choice only changes how many there are.
        var checks = HoldingPricing.MarkChecks(included);
        var unitChanges = new decimal[request.Conditions.Count][];
        for (var index = 0; index < unitChanges.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var condition = request.Conditions[index];
            var overrides = Overrides(condition.SymbolMoves);
            var move = Move(condition.PriceChangePercent, condition.VolatilityChangePoints, condition.RateChangeBasisPoints, condition.DaysLater);
            var changes = unitChanges[index] = new decimal[included.Length];
            Parallel.For(0, included.Length, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, i =>
            {
                var line = included[i];
                line.Move = overrides.TryGetValue(line.Underlying!, out var own) ? With(move, own / 100m) : move;
                changes[i] = HoldingScenarios.Change(line.Exposure!, line.UnitNow, line.Move) * line.ValuePerQuote;
            });
            checks.AddRange(MoveChecks(included, overrides, condition.DaysLater).Select(check => $"{condition.Name}: {check}"));
        }

        HoldingsChoiceResultDto Column(string name, IReadOnlyList<HoldingsScenarioTradeDto> trades)
        {
            var refused = trades.Select(trade => lines.First(line => line.Symbol == trade.Symbol)).Where(static line => line.Excluded is not null).ToArray();
            if (refused.Length > 0)
                return new HoldingsChoiceResultDto(name, trades, null, null, null, null, null, string.Join(" ", refused.Select(static line => $"{line.Symbol}: {line.Excluded}")));

            foreach (var line in included)
                line.ProposedQuantity = line.Quantity;
            var cash = 0m;
            foreach (var trade in trades)
            {
                var line = included.First(line => line.Symbol == trade.Symbol);
                line.ProposedQuantity += trade.Quantity;
                cash -= trade.Quantity * line.UnitQuote!.Value * line.ValuePerQuote;
            }

            decimal[] changes = [.. unitChanges.Select(units => Round(units.Select((unit, i) => unit * included[i].ProposedQuantity).Sum()))];
            var worst = Array.IndexOf(changes, changes.Min());
            return new HoldingsChoiceResultDto(name, trades, Round(cash), book.Cash is { } before ? Round(before + cash) : null, changes,
                book.PortfolioValue is > 0m and var value ? [.. changes.Select(change => Math.Round(change / value, 6, MidpointRounding.AwayFromZero))] : null,
                changes[worst] < 0m ? worst : null, null);
        }

        var nothing = Column(DoNothing, []);
        HoldingsChoiceResultDto[] choices = [.. request.Choices.Select(choice => Column(choice.Name, choice.Trades))];
        foreach (var choice in choices.Where(static choice => choice is { CashAfter: < 0m, CashChange: < 0m }))
        {
            var needed = Math.Min(-choice.CashAfter!.Value, -choice.CashChange!.Value);
            checks.Add(string.Create(CultureInfo.InvariantCulture,
                $"{choice.Name} needs {needed:#,##0.00}{(book.Currency is null ? "" : $" {book.Currency}")} more cash than the book has. Borrowing it would add interest and could change margin; neither is in the figures."));
        }

        var (pricesFrom, pricesTo) = MarkTimes(included);
        return new HoldingsChoicesDto(
            left.Length == 0 ? Tokens.StatusEvaluated : Tokens.StatusPartial,
            SummarizeChoices(request, nothing, choices, book.Currency, heldCount, left.Length),
            ChoicesModelVersion, inputs.Now, request.RecordId, book.Currency, book.PortfolioValue, book.Cash, pricesFrom, pricesTo,
            CoveredGrossShare(lines), request, nothing, choices, leftOut, checks,
            ChoicesMethodology(included.Any(static line => line.IsOption), request),
            [
                "This is a what-if on assumptions you chose. It does not rank the choices or recommend one, and no order or risk limit reads it.",
                "Fees, spread, taxes, financing cost and margin are left out. A choice that needs borrowing looks better here than it would be.",
                "Cash is the book's own figure. It is not buying power, and open orders and unsettled trades are not taken off it. A broker may hold back cash from a short sale or a sold option.",
                .. included.Any(static line => !line.Held && line.IsOption) ? new[] { "An option that is not held is taken to cover 100 units." } : []
            ],
            ChoicesDigest(lines, request, inputs));
    }

    private static HoldingsScenarioRequest ScenarioFor(HoldingsConditionDto condition, HoldingsChoicesRequest request) => new(
        condition.PriceChangePercent, condition.SymbolMoves, condition.VolatilityChangePoints, condition.RateChangeBasisPoints, condition.DaysLater,
        request.OptionRatePercent, request.OptionDividendYieldPercent);

    private static string? NameProblem(IEnumerable<string?> names, string what)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaximumNameLength)
                return $"Each {what} needs a name of at most {MaximumNameLength} characters.";
            if (!seen.Add(name.Trim()))
                return $"Two {what}s are called {name.Trim()}. Give each its own name.";
        }

        return null;
    }

    private static string SummarizeChoices(HoldingsChoicesRequest request, HoldingsChoiceResultDto nothing, IReadOnlyList<HoldingsChoiceResultDto> choices, string? currency, int held, int left)
    {
        var money = currency is null ? "(currency not stated)" : currency;
        string Worst(HoldingsChoiceResultDto column) => column.WorstCondition is { } index
            ? string.Create(CultureInfo.InvariantCulture, $"loses most, {-column.Changes![index]:#,##0.00} {money}, in \"{request.Conditions[index].Name}\"")
            : "loses in none of these conditions";
        var start = held == 0 ? "There are no holdings, so doing nothing changes nothing."
            : $"Doing nothing {Worst(nothing)}{(left == 0 ? "" : $", counting {held - left} of {held} holdings")}.";
        return string.Join(" ", new[] { start }.Concat(choices.Select(choice => choice.Changes is null ? $"{choice.Name} could not be measured." : $"{choice.Name} {Worst(choice)}.")));
    }

    private static string[] ChoicesMethodology(bool hasOptions, HoldingsChoicesRequest request)
    {
        var method = Methodology(hasOptions, new HoldingsScenarioRequest(OptionRatePercent: request.OptionRatePercent, OptionDividendYieldPercent: request.OptionDividendYieldPercent, Trades: []));
        return
        [
            // The effects, grid and loss search belong to the single scenario only.
            .. method.Where(static line => !line.StartsWith("Each effect", StringComparison.Ordinal) && !line.StartsWith("The grid", StringComparison.Ordinal)),
            "Every column starts from the same holdings and prices and goes through the same conditions, so columns differ only by their trades.",
            "Trades happen at the starting prices, so on their own they change no value."
        ];
    }

    private static string ChoicesDigest(IReadOnlyList<PricedHolding> lines, HoldingsChoicesRequest request, ScenarioInputs inputs)
    {
        var text = new StringBuilder(ChoicesModelVersion).Append('\n').Append(CultureInfo.InvariantCulture,
            $"{inputs.Book.Currency}|{Plain(inputs.Book.PortfolioValue)}|{Plain(inputs.Book.Cash)}|{Plain(request.OptionRatePercent)}|{Plain(request.OptionDividendYieldPercent)}\n");
        foreach (var condition in request.Conditions)
        {
            text.Append(CultureInfo.InvariantCulture, $"condition|{condition.Name}|{Plain(condition.PriceChangePercent)}|{Plain(condition.VolatilityChangePoints)}|{Plain(condition.RateChangeBasisPoints)}|{condition.DaysLater}\n");
            foreach (var move in condition.SymbolMoves!.OrderBy(static move => move.Symbol, StringComparer.Ordinal))
                text.Append(CultureInfo.InvariantCulture, $"move|{move.Symbol}|{Plain(move.PriceChangePercent)}\n");
        }

        foreach (var choice in request.Choices)
        {
            text.Append(CultureInfo.InvariantCulture, $"choice|{choice.Name}\n");
            foreach (var trade in choice.Trades.OrderBy(static trade => trade.Symbol, StringComparer.Ordinal))
                text.Append(CultureInfo.InvariantCulture, $"trade|{trade.Symbol}|{Plain(trade.Quantity)}\n");
        }

        return Sha256Digest.ComputeUtf8(AppendLines(text, lines).ToString());
    }
}
