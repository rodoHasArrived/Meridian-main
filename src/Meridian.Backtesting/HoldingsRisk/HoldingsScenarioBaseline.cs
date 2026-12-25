using System.Collections.Concurrent;
using Meridian.Backtesting.StrategyBuilder;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>What a study needs to know about an instrument from the Security Master.</summary>
public sealed record HoldingReference(string? AssetClass, string? Currency);

/// <summary>Reads an instrument's reference facts; null when the Security Master does not hold it.</summary>
internal delegate Task<HoldingReference?> ReadHoldingReference(string symbol, DateOnly asOf, CancellationToken ct);

/// <summary>
/// Everything a scenario read, so it can be repriced later without the portfolio, the live marks or
/// the Security Master. A null mark or reference records that there was none, which is not the same
/// as never having asked.
/// </summary>
/// <param name="AsOf">When it was read. Option time to expiry is measured from here.</param>
public sealed record HoldingsScenarioBaseline(
    DateTimeOffset AsOf,
    string? Currency,
    decimal? PortfolioValue,
    decimal? Cash,
    IReadOnlyList<HoldingsScenarioPosition> Positions,
    IReadOnlyDictionary<string, ScenarioMark?> Marks,
    IReadOnlyDictionary<string, HoldingReference?> References);

/// <summary>
/// The book, marks, reference facts and time one evaluation uses. Each mark and reference is read
/// once and then reused, so an evaluation is consistent while quotes arrive, and
/// <see cref="Capture"/> returns exactly what was used.
/// </summary>
internal sealed class ScenarioInputs
{
    private readonly Dictionary<string, ScenarioMark?> _marks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<HoldingReference?>>> _references = new(StringComparer.Ordinal);

    private ScenarioInputs(HoldingsScenarioBook book, ReadHoldingReference references, DateTimeOffset now)
    {
        // Marks are read on one thread, before holdings are admitted in parallel.
        Book = book with
        {
            ResolveMark = symbol => _marks.TryGetValue(symbol, out var known) ? known : _marks[symbol] = book.ResolveMark(symbol)
        };
        // Holdings are admitted in parallel and one symbol can be on two lines; both get one answer.
        References = (symbol, asOf, ct) => _references.GetOrAdd(symbol, key => new(() => references(key, asOf, ct))).Value;
        Now = now;
    }

    public HoldingsScenarioBook Book { get; }
    public ReadHoldingReference References { get; }
    public DateTimeOffset Now { get; }

    public static ScenarioInputs Live(HoldingsScenarioBook book, StrategyBuilderDiscoveryService references, DateTimeOffset now) =>
        new(book, FromSecurityMaster(references), now);

    public static ScenarioInputs Kept(HoldingsScenarioBaseline baseline) =>
        new(new HoldingsScenarioBook(baseline.Positions, baseline.Currency, baseline.PortfolioValue, symbol => baseline.Marks.GetValueOrDefault(symbol), baseline.Cash),
            (symbol, _, _) => Task.FromResult(baseline.References.GetValueOrDefault(symbol)),
            baseline.AsOf);

    public static ReadHoldingReference FromSecurityMaster(StrategyBuilderDiscoveryService references) =>
        async (symbol, asOf, ct) => await references.ResolveAsync(symbol, asOf, ct).ConfigureAwait(false) is { } card
            ? new HoldingReference(card.AssetClass, card.Currency)
            : null;

    /// <summary>What was read. Call it only after the evaluation finished.</summary>
    public HoldingsScenarioBaseline Capture() => new(
        Now, Book.Currency, Book.PortfolioValue, Book.Cash, [.. Book.Positions],
        new SortedDictionary<string, ScenarioMark?>(_marks, StringComparer.Ordinal),
        new SortedDictionary<string, HoldingReference?>(_references.ToDictionary(static item => item.Key, static item => item.Value.Value.GetAwaiter().GetResult()), StringComparer.Ordinal));
}
