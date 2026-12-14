using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// One day of margin financing on a negative cash balance. When cash is below zero at the
/// moment the accrual is applied, the debit grows by <c>cash × daily rate</c>; a non-negative
/// balance accrues nothing. The daily rate is the world's
/// <see cref="SyntheticWorld.DailyFinancingRate"/>; the accrual carries no symbol.
/// </summary>
/// <remarks>
/// Assumption, stated so it cannot be mistaken for a brokerage term: the debit is charged to
/// cash on the accrual day (the next accrual compounds on it), with no grace period, tiering or
/// minimum. This is the convention of Meridian's simulated brokerage account, not a claim about
/// any real lender.
/// </remarks>
public sealed record SyntheticFinancingAccrual(int Sequence, DateOnly Session)
    : SyntheticActivity(Sequence, Session, string.Empty);

/// <summary>
/// The replayable unit every synthetic consumer runs: opening state, an ordered economic event
/// timeline and the marks observed at each session close. A world is either generated from a
/// <see cref="SyntheticScenario"/> (its <see cref="Origin"/> is the scenario digest) or written
/// by hand with expectations worked out in the source (its origin says so).
/// </summary>
/// <param name="Name">Stable world name, used in evidence and fault reports.</param>
/// <param name="Origin">Where the world came from: <c>generated:&lt;scenario digest&gt;</c> or <c>hand-calculated:&lt;name&gt;</c>.</param>
/// <param name="OpeningCash">Settled cash in the single brokerage account before the first session.</param>
/// <param name="DailyFinancingRate">Rate applied by each <see cref="SyntheticFinancingAccrual"/>; zero when the world borrows nothing.</param>
/// <param name="Sessions">Ordered sessions. Activity happens on these dates only.</param>
/// <param name="Activity">Economic event timeline, ordered by <see cref="SyntheticActivity.Sequence"/>.</param>
/// <param name="Closes">Marks published at each session close, by symbol. A symbol absent on a session keeps its previous mark.</param>
public sealed record SyntheticWorld(
    string Name,
    string Origin,
    decimal OpeningCash,
    decimal DailyFinancingRate,
    IReadOnlyList<DateOnly> Sessions,
    IReadOnlyList<SyntheticActivity> Activity,
    IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, decimal>> Closes)
{
    public const string Currency = SyntheticScenarioSpec.Currency;

    /// <summary>Symbols that appear in the activity or the marks, in ordinal order.</summary>
    public IReadOnlyList<string> Symbols => Activity.Select(a => a.Symbol)
        .Concat(Closes.Values.SelectMany(c => c.Keys))
        .Where(s => s.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(s => s, StringComparer.Ordinal)
        .ToArray();

    /// <summary>The valuation mark: the last close published for the symbol up to the final session.</summary>
    public decimal FinalMark(string symbol)
    {
        foreach (var session in Sessions.Reverse())
        {
            if (Closes.TryGetValue(session, out var marks) && marks.TryGetValue(symbol, out var close))
                return close;
        }

        throw new InvalidOperationException($"World '{Name}' publishes no mark for {symbol}.");
    }

    /// <summary>The mark published on the session before the last one that carries a mark for the symbol; null when there is none.</summary>
    public decimal? PriorMark(string symbol)
    {
        var seen = false;
        foreach (var session in Sessions.Reverse())
        {
            if (!Closes.TryGetValue(session, out var marks) || !marks.TryGetValue(symbol, out var close))
                continue;
            if (seen)
                return close;
            seen = true;
        }

        return null;
    }

    /// <summary>
    /// SHA-256 of the canonical, culture-invariant text of the world's financial content (opening
    /// state, timeline and marks). Equal digests mean equal inputs; it does not cover the name.
    /// </summary>
    public string ContentDigest()
    {
        var invariant = CultureInfo.InvariantCulture;
        var text = new StringBuilder()
            .Append("opening=").Append(OpeningCash.ToString(invariant)).Append('\n')
            .Append("dailyFinancingRate=").Append(DailyFinancingRate.ToString(invariant)).Append('\n');
        foreach (var session in Sessions)
            text.Append("session=").Append(session.ToString("yyyy-MM-dd", invariant)).Append('\n');
        foreach (var item in Activity.OrderBy(a => a.Sequence))
        {
            text.Append(item switch
            {
                SyntheticTrade t => string.Join('|', t.Sequence.ToString(invariant), "trade", t.Session.ToString("yyyy-MM-dd", invariant),
                    t.Symbol, t.FillId.ToString("D"), t.OrderId.ToString("D"), t.Quantity.ToString(invariant),
                    t.Price.ToString(invariant), t.Commission.ToString(invariant)),
                SyntheticSplit s => string.Join('|', s.Sequence.ToString(invariant), "split", s.Session.ToString("yyyy-MM-dd", invariant),
                    s.Symbol, s.CorporateActionId.ToString("D"), s.Factor.ToString(invariant)),
                SyntheticCashDividend d => string.Join('|', d.Sequence.ToString(invariant), "dividend", d.Session.ToString("yyyy-MM-dd", invariant),
                    d.Symbol, d.CorporateActionId.ToString("D"), d.AmountPerShare.ToString(invariant)),
                SyntheticFinancingAccrual f => string.Join('|', f.Sequence.ToString(invariant), "financing", f.Session.ToString("yyyy-MM-dd", invariant)),
                _ => throw new NotSupportedException(item.GetType().Name),
            }).Append('\n');
        }

        foreach (var (session, marks) in Closes.OrderBy(kv => kv.Key))
        {
            foreach (var (symbol, close) in marks.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                text.Append("close=").Append(session.ToString("yyyy-MM-dd", invariant)).Append('|').Append(symbol)
                    .Append('|').Append(close.ToString(invariant)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The world a generated scenario describes: its activity and its reference-provider closes.</summary>
    public static SyntheticWorld FromScenario(SyntheticScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var closes = new Dictionary<DateOnly, IReadOnlyDictionary<string, decimal>>();
        for (var i = 0; i < scenario.Sessions.Count; i++)
        {
            closes[scenario.Sessions[i]] = scenario.Instruments.ToDictionary(
                instrument => instrument.Symbol,
                instrument => scenario.ReferenceBars[instrument.Symbol][i].Close,
                StringComparer.Ordinal);
        }

        return new SyntheticWorld(
            scenario.Spec.Name,
            "generated:" + scenario.Manifest.ScenarioDigest,
            scenario.Spec.OpeningCash,
            0m,
            scenario.Sessions,
            scenario.Activity,
            closes);
    }
}

/// <summary>Hand-written worlds whose expected outcomes are worked out in the source, not by any engine.</summary>
public static class SyntheticCanonicalWorlds
{
    public const string LeveragedSymbol = "ZZSYN910";

    /// <summary>1 bp a day: 3.65% a year on a 365-day basis, chosen so each accrual is exact in cents arithmetic.</summary>
    public const decimal LeveragedDailyFinancingRate = 0.0001m;

    public static readonly Guid LeveragedBuyFillId = Guid.Parse("5f1c1a10-0000-4000-8000-000000000001");
    public static readonly Guid LeveragedSellFillId = Guid.Parse("5f1c1a10-0000-4000-8000-000000000002");
    public static readonly Guid LeveragedDividendId = Guid.Parse("5f1c1a10-0000-4000-8000-000000000003");

    /// <summary>
    /// World A — a leveraged equity position financed by the brokerage margin debit.
    /// </summary>
    /// <remarks>
    /// <para>Opening state: USD 100,000 settled cash, no positions, no debit.</para>
    /// <para>Timeline (settlement is immediate; commission is a cash outflow kept out of basis):</para>
    /// <list type="number">
    /// <item>2026-03-02 buy 1,000 @ 120.00, commission 100 → cash 100,000 − 120,000 − 100 = −20,100 (margin debit 20,100).</item>
    /// <item>2026-03-03 cash dividend 0.50 × 1,000 = 500 → cash −19,600.</item>
    /// <item>2026-03-03 one day of financing at 1 bp on 19,600 = 1.96 → cash −19,601.96.</item>
    /// <item>2026-03-04 sell 200 @ 130.00, commission 20 → cash −19,601.96 + 26,000 − 20 = 6,378.04 (debit repaid).</item>
    /// <item>2026-03-04 close at 125.00.</item>
    /// </list>
    /// <para>Expected (see <see cref="LeveragedExpectation"/>): 800 shares, FIFO basis 800 × 120 = 96,000,
    /// market value 800 × 125 = 100,000, equity 6,378.04 + 100,000 = 106,378.04.</para>
    /// <para>Equity bridge: realised 200 × (130 − 120) = 2,000; unrealised 800 × (125 − 120) = 4,000;
    /// dividend 500; commissions −120; financing −1.96; total 6,378.04 = 106,378.04 − 100,000.</para>
    /// <para>Adapted from an explicit-loan formulation: Meridian's simulated brokerage finances
    /// purchases through a negative cash (margin) balance, so "borrowing" and "repayment" are the
    /// debit opening and the sale proceeds closing it, not separate loan records.</para>
    /// </remarks>
    public static SyntheticWorld LeveragedEquity()
    {
        var buyDay = new DateOnly(2026, 3, 2);
        var dividendDay = new DateOnly(2026, 3, 3);
        var sellDay = new DateOnly(2026, 3, 4);
        return new SyntheticWorld(
            "world-a-leveraged-equity",
            "hand-calculated:world-a-leveraged-equity",
            100_000m,
            LeveragedDailyFinancingRate,
            [buyDay, dividendDay, sellDay],
            [
                new SyntheticTrade(0, buyDay, LeveragedSymbol, LeveragedBuyFillId, Guid.Parse("5f1c1a10-0000-4000-8000-0000000000a1"), 1_000, 120m, 100m),
                new SyntheticCashDividend(1, dividendDay, LeveragedSymbol, LeveragedDividendId, 0.50m),
                new SyntheticFinancingAccrual(2, dividendDay),
                new SyntheticTrade(3, sellDay, LeveragedSymbol, LeveragedSellFillId, Guid.Parse("5f1c1a10-0000-4000-8000-0000000000a2"), -200, 130m, 20m),
            ],
            new Dictionary<DateOnly, IReadOnlyDictionary<string, decimal>>
            {
                [buyDay] = new Dictionary<string, decimal>(StringComparer.Ordinal) { [LeveragedSymbol] = 121m },
                [dividendDay] = new Dictionary<string, decimal>(StringComparer.Ordinal) { [LeveragedSymbol] = 127m },
                [sellDay] = new Dictionary<string, decimal>(StringComparer.Ordinal) { [LeveragedSymbol] = 125m },
            });
    }

    /// <summary>The hand-calculated closing state of <see cref="LeveragedEquity"/>; see its remarks for the arithmetic.</summary>
    public static SyntheticPortfolioExpectation LeveragedExpectation { get; } = new(
        OpeningCash: 100_000m,
        Cash: 6_378.04m,
        Quantities: new Dictionary<string, long>(StringComparer.Ordinal) { [LeveragedSymbol] = 800 },
        OpenBasis: new Dictionary<string, decimal>(StringComparer.Ordinal) { [LeveragedSymbol] = 96_000m },
        Marks: new Dictionary<string, decimal>(StringComparer.Ordinal) { [LeveragedSymbol] = 125m },
        TotalCommissions: 120m,
        TotalDividends: 500m,
        RealizedGross: 2_000m,
        TotalFinancing: 1.96m);
}
