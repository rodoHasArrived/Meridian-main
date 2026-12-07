using System.Globalization;
using System.Text;

namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// A deliberate financial inconsistency injected into a world's inputs. Each kind names the
/// relationship it breaks so a detection result can say which control should have noticed.
/// Faults change only test inputs; no production path is altered.
/// </summary>
public enum SyntheticFinancialFaultKind
{
    /// <summary>The first buy is delivered twice with the same fill id (a redelivered execution report).</summary>
    DuplicateFillDelivery,

    /// <summary>The last fill never arrives.</summary>
    DroppedFill,

    /// <summary>The first dividend paid on a held position is delivered twice with the same action id.</summary>
    DuplicateDividendDelivery,

    /// <summary>The first dividend paid on a held position never arrives.</summary>
    MissingDividend,

    /// <summary>The first split of a held position is delivered twice with the same action id.</summary>
    DuplicateSplitDelivery,

    /// <summary>The first non-zero commission arrives with its sign inverted (a rebate instead of a charge).</summary>
    CommissionSignInverted,

    /// <summary>A held symbol is valued at the previous session's close instead of the final one.</summary>
    StaleFinalMark,

    /// <summary>The last buy is booked against a different synthetic instrument at the same price.</summary>
    MisidentifiedInstrument,

    /// <summary>The first financing accrual on a debit balance is applied twice.</summary>
    DuplicateFinancingAccrual,

    /// <summary>The first financing accrual on a debit balance never runs.</summary>
    MissingFinancingAccrual,
}

/// <summary>How a fault was handled when the faulted world ran through the system under test.</summary>
public enum SyntheticFaultOutcome
{
    /// <summary>The production component refused the faulted input.</summary>
    Prevented,

    /// <summary>Accepted, but a production control (ledger integrity, journal balance, ledger/portfolio cash agreement) reported it.</summary>
    DetectedByProductionControl,

    /// <summary>Accepted with every production control clean; only the independent expectation differs.</summary>
    DetectedByIndependentExpectation,

    /// <summary>Accepted, every control clean and the result equals the clean world's expectation.</summary>
    Undetected,
}

/// <summary>A faulted copy of a world together with what was changed.</summary>
/// <param name="Kind">The injected fault.</param>
/// <param name="Clean">The unmodified world; its oracle expectation is the reference.</param>
/// <param name="Faulted">The world with the fault applied. Activity is re-sequenced; identities of duplicated items are kept.</param>
/// <param name="Target">Human-readable description of the item the fault touched.</param>
public sealed record SyntheticFaultedWorld(
    SyntheticFinancialFaultKind Kind,
    SyntheticWorld Clean,
    SyntheticWorld Faulted,
    string Target)
{
    /// <summary>The financial relationship the fault breaks.</summary>
    public string ViolatedRelationship => SyntheticFaultInjector.ViolatedRelationship(Kind);
}

/// <summary>
/// Applies one <see cref="SyntheticFinancialFaultKind"/> to a world. Target selection is
/// deterministic (first or last eligible item in sequence order) and only picks items whose
/// fault has an economic effect, so a clean result can never be explained by a no-op fault.
/// </summary>
public static class SyntheticFaultInjector
{
    public static IReadOnlyList<SyntheticFinancialFaultKind> AllKinds { get; } = Enum.GetValues<SyntheticFinancialFaultKind>();

    public static string ViolatedRelationship(SyntheticFinancialFaultKind kind) => kind switch
    {
        SyntheticFinancialFaultKind.DuplicateFillDelivery => "one execution, one cash and position effect",
        SyntheticFinancialFaultKind.DroppedFill => "every execution reaches cash and position",
        SyntheticFinancialFaultKind.DuplicateDividendDelivery => "one entitlement, one payment",
        SyntheticFinancialFaultKind.MissingDividend => "every entitlement is paid",
        SyntheticFinancialFaultKind.DuplicateSplitDelivery => "one corporate action, one quantity transformation",
        SyntheticFinancialFaultKind.CommissionSignInverted => "commission is a charge, never income",
        SyntheticFinancialFaultKind.StaleFinalMark => "valuation uses the as-of close",
        SyntheticFinancialFaultKind.MisidentifiedInstrument => "a fill is booked to the instrument executed",
        SyntheticFinancialFaultKind.DuplicateFinancingAccrual => "one financing charge per day",
        SyntheticFinancialFaultKind.MissingFinancingAccrual => "every financed day is charged",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Returns the faulted world, or null when the world has nothing the fault could change.</summary>
    public static SyntheticFaultedWorld? TryInject(SyntheticWorld world, SyntheticFinancialFaultKind kind)
    {
        ArgumentNullException.ThrowIfNull(world);
        var ordered = world.Activity.OrderBy(a => a.Sequence).ToList();
        var held = HeldBefore(ordered);

        switch (kind)
        {
            case SyntheticFinancialFaultKind.DuplicateFillDelivery:
                {
                    var index = ordered.FindIndex(a => a is SyntheticTrade { Quantity: > 0 });
                    if (index < 0)
                        return null;
                    ordered.Insert(index + 1, ordered[index]);
                    return Result(kind, world, ordered, Describe(ordered[index]));
                }

            case SyntheticFinancialFaultKind.DroppedFill:
                {
                    var index = ordered.FindLastIndex(a => a is SyntheticTrade);
                    if (index < 0)
                        return null;
                    var target = Describe(ordered[index]);
                    ordered.RemoveAt(index);
                    return Result(kind, world, ordered, target);
                }

            case SyntheticFinancialFaultKind.DuplicateDividendDelivery:
            case SyntheticFinancialFaultKind.MissingDividend:
                {
                    var index = ordered.FindIndex(a => a is SyntheticCashDividend { AmountPerShare: > 0m } d && held[d.Sequence] > 0);
                    if (index < 0)
                        return null;
                    var target = Describe(ordered[index]);
                    if (kind == SyntheticFinancialFaultKind.MissingDividend)
                        ordered.RemoveAt(index);
                    else
                        ordered.Insert(index + 1, ordered[index]);
                    return Result(kind, world, ordered, target);
                }

            case SyntheticFinancialFaultKind.DuplicateSplitDelivery:
                {
                    var index = ordered.FindIndex(a => a is SyntheticSplit { Factor: not 1m } s && held[s.Sequence] > 0);
                    if (index < 0)
                        return null;
                    ordered.Insert(index + 1, ordered[index]);
                    return Result(kind, world, ordered, Describe(ordered[index]));
                }

            case SyntheticFinancialFaultKind.CommissionSignInverted:
                {
                    var index = ordered.FindIndex(a => a is SyntheticTrade { Commission: > 0m });
                    if (index < 0)
                        return null;
                    var trade = (SyntheticTrade)ordered[index];
                    ordered[index] = trade with { Commission = -trade.Commission };
                    return Result(kind, world, ordered, Describe(trade));
                }

            case SyntheticFinancialFaultKind.StaleFinalMark:
                {
                    var oracle = SyntheticPortfolioOracle.Evaluate(world);
                    var symbol = oracle.Quantities.Keys
                        .OrderBy(s => s, StringComparer.Ordinal)
                        .FirstOrDefault(s => world.PriorMark(s) is { } prior && prior != world.FinalMark(s));
                    if (symbol is null)
                        return null;
                    var last = world.Sessions[^1];
                    var stale = world.PriorMark(symbol)!.Value;
                    var closes = world.Closes.ToDictionary(kv => kv.Key, kv => kv.Value);
                    var finalMarks = new Dictionary<string, decimal>(
                        closes.TryGetValue(last, out var existing) ? existing : new Dictionary<string, decimal>(), StringComparer.Ordinal)
                    {
                        [symbol] = stale,
                    };
                    closes[last] = finalMarks;
                    return new SyntheticFaultedWorld(kind, world, world with
                    {
                        Name = world.Name + "+" + kind,
                        Closes = closes,
                    }, string.Create(CultureInfo.InvariantCulture, $"{symbol} final mark {world.FinalMark(symbol)} replaced by {stale}"));
                }

            case SyntheticFinancialFaultKind.MisidentifiedInstrument:
                {
                    var symbols = world.Symbols;
                    if (symbols.Count < 2)
                        return null;
                    var index = ordered.FindLastIndex(a => a is SyntheticTrade { Quantity: > 0 });
                    if (index < 0)
                        return null;
                    var trade = (SyntheticTrade)ordered[index];
                    var substitute = symbols[(IndexOf(symbols, trade.Symbol) + 1) % symbols.Count];
                    ordered[index] = trade with { Symbol = substitute };
                    return Result(kind, world, ordered, Describe(trade) + " booked to " + substitute);
                }

            case SyntheticFinancialFaultKind.DuplicateFinancingAccrual:
            case SyntheticFinancialFaultKind.MissingFinancingAccrual:
                {
                    if (world.DailyFinancingRate == 0m)
                        return null;
                    var index = ordered.FindIndex(a => a is SyntheticFinancingAccrual f
                        && SyntheticPortfolioOracle.Evaluate(world.OpeningCash, ordered.TakeWhile(x => x.Sequence < f.Sequence), _ => 0m,
                            world.DailyFinancingRate).Cash < 0m);
                    if (index < 0)
                        return null;
                    var target = Describe(ordered[index]);
                    if (kind == SyntheticFinancialFaultKind.MissingFinancingAccrual)
                        ordered.RemoveAt(index);
                    else
                        ordered.Insert(index + 1, ordered[index]);
                    return Result(kind, world, ordered, target);
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static SyntheticFaultedWorld Result(SyntheticFinancialFaultKind kind, SyntheticWorld world, List<SyntheticActivity> activity, string target)
        => new(kind, world, world with
        {
            Name = world.Name + "+" + kind,
            Activity = activity.Select((item, i) => item with { Sequence = i }).ToArray(),
        }, target);

    // Whole-share quantity of the activity's symbol held immediately before each item.
    private static Dictionary<int, decimal> HeldBefore(IEnumerable<SyntheticActivity> ordered)
    {
        var quantities = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var before = new Dictionary<int, decimal>();
        foreach (var item in ordered)
        {
            var current = quantities.GetValueOrDefault(item.Symbol);
            before[item.Sequence] = current;
            quantities[item.Symbol] = item switch
            {
                SyntheticTrade trade => current + trade.Quantity,
                SyntheticSplit split => current * split.Factor,
                _ => current,
            };
        }

        return before;
    }

    private static int IndexOf(IReadOnlyList<string> symbols, string symbol)
    {
        for (var i = 0; i < symbols.Count; i++)
        {
            if (string.Equals(symbols[i], symbol, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static string Describe(SyntheticActivity item) => item switch
    {
        SyntheticTrade t => string.Create(CultureInfo.InvariantCulture,
            $"#{t.Sequence} {t.Session:yyyy-MM-dd} {(t.Quantity > 0 ? "buy" : "sell")} {Math.Abs(t.Quantity)} {t.Symbol} @ {t.Price} fee {t.Commission} fill {t.FillId:D}"),
        SyntheticCashDividend d => string.Create(CultureInfo.InvariantCulture,
            $"#{d.Sequence} {d.Session:yyyy-MM-dd} dividend {d.AmountPerShare}/share {d.Symbol} action {d.CorporateActionId:D}"),
        SyntheticSplit s => string.Create(CultureInfo.InvariantCulture,
            $"#{s.Sequence} {s.Session:yyyy-MM-dd} split {s.Factor}:1 {s.Symbol} action {s.CorporateActionId:D}"),
        SyntheticFinancingAccrual f => string.Create(CultureInfo.InvariantCulture, $"#{f.Sequence} {f.Session:yyyy-MM-dd} financing accrual"),
        _ => item.ToString(),
    };
}

/// <summary>The book a system under test reports, reduced to the facts an expectation constrains.</summary>
public sealed record SyntheticObservedBook(
    decimal Cash,
    IReadOnlyDictionary<string, long> Quantities,
    IReadOnlyDictionary<string, decimal> OpenBasis,
    decimal Equity);

/// <summary>Exact comparison of an observed book with an independent expectation.</summary>
public static class SyntheticExpectationComparer
{
    /// <summary>One entry per disagreeing fact (<c>cash</c>, <c>position:SYM</c>, <c>basis:SYM</c>, <c>equity</c>); empty when they agree.</summary>
    public static IReadOnlyList<string> Differences(SyntheticObservedBook observed, SyntheticPortfolioExpectation expected)
    {
        ArgumentNullException.ThrowIfNull(observed);
        ArgumentNullException.ThrowIfNull(expected);
        var invariant = CultureInfo.InvariantCulture;
        var differences = new List<string>();
        if (observed.Cash != expected.Cash)
            differences.Add(string.Create(invariant, $"cash: expected {expected.Cash}, observed {observed.Cash}"));

        foreach (var symbol in observed.Quantities.Keys.Concat(expected.Quantities.Keys).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            var want = expected.Quantities.GetValueOrDefault(symbol);
            var got = observed.Quantities.GetValueOrDefault(symbol);
            if (want != got)
                differences.Add(string.Create(invariant, $"position:{symbol}: expected {want}, observed {got}"));
        }

        foreach (var symbol in observed.OpenBasis.Keys.Concat(expected.OpenBasis.Keys).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            var want = expected.OpenBasis.GetValueOrDefault(symbol);
            var got = observed.OpenBasis.GetValueOrDefault(symbol);
            if (want != got)
                differences.Add(string.Create(invariant, $"basis:{symbol}: expected {want}, observed {got}"));
        }

        if (observed.Equity != expected.Equity)
            differences.Add(string.Create(invariant, $"equity: expected {expected.Equity}, observed {observed.Equity}"));
        return differences;
    }
}

/// <summary>What happened to one injected fault.</summary>
/// <param name="ProductionFindings">Exception or control findings from the system under test.</param>
/// <param name="ExpectationDifferences">Facts that differ from the clean world's independent expectation.</param>
public sealed record SyntheticFaultDetection(
    SyntheticFinancialFaultKind Kind,
    string World,
    string Target,
    SyntheticFaultOutcome Outcome,
    IReadOnlyList<string> ProductionFindings,
    IReadOnlyList<string> ExpectationDifferences)
{
    public static SyntheticFaultDetection Classify(
        SyntheticFaultedWorld faulted,
        Exception? refusal,
        IReadOnlyList<string> productionFindings,
        IReadOnlyList<string> expectationDifferences)
    {
        ArgumentNullException.ThrowIfNull(faulted);
        var findings = refusal is null
            ? productionFindings
            : [refusal.GetType().Name + ": " + refusal.Message, .. productionFindings];
        var outcome = refusal is not null ? SyntheticFaultOutcome.Prevented
            : productionFindings.Count > 0 ? SyntheticFaultOutcome.DetectedByProductionControl
            : expectationDifferences.Count > 0 ? SyntheticFaultOutcome.DetectedByIndependentExpectation
            : SyntheticFaultOutcome.Undetected;
        return new SyntheticFaultDetection(faulted.Kind, faulted.Clean.Name, faulted.Target, outcome, findings, expectationDifferences);
    }
}

/// <summary>Renders detection results as a reviewable Markdown coverage map.</summary>
public static class SyntheticFaultCoverageMap
{
    public static string ToMarkdown(string title, IEnumerable<SyntheticFaultDetection> detections)
    {
        var text = new StringBuilder()
            .AppendLine("<!-- SYNTHETIC DATA - generated for testing; not market, account or investment data. -->")
            .Append("# ").AppendLine(title)
            .AppendLine()
            .AppendLine("| World | Fault | Relationship broken | Outcome | First evidence |")
            .AppendLine("|---|---|---|---|---|");
        foreach (var d in detections)
        {
            var evidence = d.ProductionFindings.Concat(d.ExpectationDifferences).FirstOrDefault() ?? "none";
            text.Append("| ").Append(d.World)
                .Append(" | ").Append(d.Kind)
                .Append(" | ").Append(SyntheticFaultInjector.ViolatedRelationship(d.Kind))
                .Append(" | ").Append(d.Outcome)
                .Append(" | ").Append(evidence.Replace("|", "/", StringComparison.Ordinal))
                .AppendLine(" |");
        }

        return text.ToString();
    }
}
