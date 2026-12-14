using System.Globalization;
using Meridian.Core.ReferenceData;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One current holding, as the host's authorized portfolio read gives it.</summary>
/// <param name="Symbol">Symbol the position is held under.</param>
/// <param name="NetQuantity">Signed net quantity across the contributing accounts.</param>
/// <param name="GrossExposure">Absolute exposure at cost basis, summed per contribution.</param>
/// <param name="CostBasisCurrency">Currency evidenced by the contributing position. Missing for unattributed amounts.</param>
public sealed record StrategyBuilderDiscoveryHolding(string Symbol, decimal NetQuantity, decimal GrossExposure, string? CostBasisCurrency = null);

/// <summary>How a candidate was matched to current holdings.</summary>
public enum StrategyBuilderDiscoveryHoldingMatch
{
    /// <summary>No current holding is the candidate's security.</summary>
    NotHeld,

    /// <summary>A holding resolves to the same Security Master security as the candidate.</summary>
    SameSecurity,

    /// <summary>A holding carries the candidate's ticker, but one side has no Security Master identity to confirm it is the same security.</summary>
    TickerOnly
}

/// <summary>Asks how screened candidates relate to what is already held.</summary>
/// <param name="Symbols">Candidates' symbols, as screened.</param>
/// <param name="AsOf">The screen date the candidates' identities were resolved as of; today when omitted.</param>
/// <param name="MaxIssuerShare">Flags a candidate whose issuer already makes up at least this share of gross exposure, as a fraction (0 to 1).</param>
/// <param name="FlagHeldPositions">Flags a candidate that is already held, for example to look only for new names.</param>
public sealed record StrategyBuilderDiscoveryPortfolioRequest(
    IReadOnlyList<string>? Symbols,
    DateOnly? AsOf = null,
    double? MaxIssuerShare = null,
    bool FlagHeldPositions = false);

/// <summary>One candidate against current holdings.</summary>
/// <param name="Symbol">Symbol.</param>
/// <param name="IdentityKey">Canonical identity, resolved as of the screen date like the screen's.</param>
/// <param name="Issuer">Issuer recorded in the Security Master, when known.</param>
/// <param name="Match">How it was matched to holdings.</param>
/// <param name="HeldNetQuantity">Net quantity held of the candidate itself; 0 when not held.</param>
/// <param name="HeldGrossExposure">Gross exposure to the candidate at cost basis when the holdings have comparable denominations.</param>
/// <param name="HeldShareOfGross">That exposure as a share of all gross exposure read; null when there is no comparable gross exposure.</param>
/// <param name="IssuerGrossExposure">Gross exposure to every holding with the same recorded issuer, the candidate included.</param>
/// <param name="IssuerShareOfGross">That exposure as a share of gross; null when the issuer or any holding is unknown.</param>
/// <param name="IssuerHoldings">Symbols held that share the candidate's issuer.</param>
/// <param name="Flags">Limits the candidate would breach. Informational: nothing is ordered, staged or reserved.</param>
/// <param name="Notes">How the match was made and what could not be established.</param>
public sealed record StrategyBuilderDiscoveryPortfolioRow(
    string Symbol,
    string IdentityKey,
    string? Issuer,
    StrategyBuilderDiscoveryHoldingMatch Match,
    decimal HeldNetQuantity,
    decimal? HeldGrossExposure,
    double? HeldShareOfGross,
    decimal? IssuerGrossExposure,
    double? IssuerShareOfGross,
    IReadOnlyList<string> IssuerHoldings,
    IReadOnlyList<string> Flags,
    IReadOnlyList<string> Notes);

/// <summary>Screened candidates against current holdings.</summary>
/// <param name="HoldingsReadAt">When the holdings were read.</param>
/// <param name="GrossExposure">Gross exposure at cost basis, unavailable for mixed or missing denominations.</param>
/// <param name="HoldingsRead">Distinct symbols held.</param>
/// <param name="Rows">One per candidate, in request order.</param>
/// <param name="Limitations">What the comparison cannot say.</param>
/// <param name="Error">Why it could not run.</param>
public sealed record StrategyBuilderDiscoveryPortfolioResponse(
    DateTimeOffset HoldingsReadAt,
    decimal? GrossExposure,
    int HoldingsRead,
    IReadOnlyList<StrategyBuilderDiscoveryPortfolioRow>? Rows = null,
    IReadOnlyList<string>? Limitations = null,
    string? Error = null)
{
    /// <summary>The common cost-basis currency when the monetary totals can be assessed.</summary>
    public string? ExposureCurrency { get; init; }
}

/// <summary>
/// Portfolio-aware discovery: joins screened candidates to current holdings by Security Master
/// identity, and shows existing exposure to each candidate and to its issuer.
/// </summary>
/// <remarks>
/// A holding counts toward a candidate only when both resolve to the same security; a ticker that
/// now names another security is reported, not counted. Results are informational: a flag means a
/// stated limit would be breached, not that anything may or may not be traded.
/// </remarks>
public static class StrategyBuilderDiscoveryPortfolioContext
{
    private const int MaxSymbols = StrategyBuilderDiscoveryService.MaxSymbols;

    /// <summary>Relates <paramref name="request"/>'s candidates to <paramref name="holdings"/>.</summary>
    /// <exception cref="OperationCanceledException">The assessment was cancelled; no partial result is returned.</exception>
    public static async Task<StrategyBuilderDiscoveryPortfolioResponse> AssessAsync(
        StrategyBuilderDiscoveryService discovery,
        StrategyBuilderDiscoveryPortfolioRequest request,
        IReadOnlyList<StrategyBuilderDiscoveryHolding> holdings,
        DateTimeOffset readAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(holdings);

        var symbols = (request.Symbols ?? [])
            .Select(symbol => (symbol ?? "").Trim().ToUpperInvariant())
            .Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (symbols.Length == 0 || symbols.Length > MaxSymbols)
            return new StrategyBuilderDiscoveryPortfolioResponse(readAt, 0m, 0, Error: $"List between 1 and {MaxSymbols} candidate symbols.");
        if (request.MaxIssuerShare is { } limit && (!double.IsFinite(limit) || limit <= 0d || limit > 1d))
            return new StrategyBuilderDiscoveryPortfolioResponse(readAt, 0m, 0, Error: "The issuer limit must be a share of gross exposure above 0 and at most 1.");

        var today = DateOnly.FromDateTime(readAt.UtcDateTime);
        var asOf = request.AsOf ?? today;

        // Holdings are current, so they resolve as of today; candidates as of the screen date.
        var active = holdings.Where(holding => !string.IsNullOrWhiteSpace(holding.Symbol) &&
            (holding.NetQuantity != 0m || holding.GrossExposure != 0m)).ToArray();
        var currencies = active.Where(holding => holding.GrossExposure != 0m)
            .Select(holding => holding.CostBasisCurrency?.Trim().ToUpperInvariant()).Distinct().ToArray();
        var currency = currencies.Length == 1 && CurrencyCodeCatalog.IsRecognized(currencies[0]) ? currencies[0] : null;
        var comparable = currencies.Length == 0 || currency is not null;
        var held = new List<Held>();
        foreach (var group in active.GroupBy(holding => holding.Symbol.Trim().ToUpperInvariant())
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var card = await discovery.ResolveAsync(group.Key, today, ct).ConfigureAwait(false);
            var groupGross = comparable ? group.Sum(h => Math.Abs(h.GrossExposure)) : (decimal?)null;
            held.Add(new Held(group.Key, group.Sum(h => h.NetQuantity), groupGross, card?.SecurityId, card?.Issuer));
        }

        var gross = comparable ? held.Sum(h => h.Gross) : null;
        var unknownIssuers = held.Where(h => h.Issuer is null).Select(h => h.Symbol).ToArray();
        var rows = new List<StrategyBuilderDiscoveryPortfolioRow>(symbols.Length);
        foreach (var symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            var card = await discovery.ResolveAsync(symbol, asOf, ct).ConfigureAwait(false);
            rows.Add(Assess(symbol, card, held, gross, unknownIssuers, request, asOf));
        }

        var limitations = new List<string>
        {
            $"Holdings are the current positions in accounts you are authorized to see, read at {readAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC; they are not positions as of the screen date.",
            "Issuer exposure groups holdings by the issuer name recorded in the Security Master.",
            "Informational only: nothing is ordered, staged, reserved or changed in any portfolio."
        };
        if (!comparable)
            limitations.Add("Exposure amounts and shares are unavailable because cost-basis currencies are mixed or missing. No exchange rate was assumed.");
        if (held.Count == 0)
            limitations.Add("No holdings were read, so no candidate is held and no issuer concentration exists.");

        return new StrategyBuilderDiscoveryPortfolioResponse(readAt, gross, held.Count, rows, limitations) { ExposureCurrency = currency };
    }

    private sealed record Held(string Symbol, decimal Net, decimal? Gross, Guid? SecurityId, string? Issuer);

    private static StrategyBuilderDiscoveryPortfolioRow Assess(
        string symbol,
        StrategyBuilderInstrumentCard? card,
        IReadOnlyList<Held> held,
        decimal? gross,
        IReadOnlyList<string> unknownIssuers,
        StrategyBuilderDiscoveryPortfolioRequest request,
        DateOnly asOf)
    {
        var notes = new List<string>();
        var flags = new List<string>();
        var match = StrategyBuilderDiscoveryHoldingMatch.NotHeld;
        var matched = new List<Held>();

        foreach (var holding in held)
        {
            if (card?.SecurityId is { } id && holding.SecurityId == id)
            {
                matched.Add(holding);
                match = StrategyBuilderDiscoveryHoldingMatch.SameSecurity;
                if (holding.Symbol != symbol)
                    notes.Add($"Held under {holding.Symbol}, which names the same security today.");
                continue;
            }

            if (holding.Symbol != symbol)
                continue;

            if (card?.SecurityId is not null && holding.SecurityId is not null)
            {
                notes.Add($"{symbol} is held, but today it names a different security from the candidate as of {asOf:yyyy-MM-dd}; that holding is not counted.");
                continue;
            }

            matched.Add(holding);
            if (match == StrategyBuilderDiscoveryHoldingMatch.NotHeld)
                match = StrategyBuilderDiscoveryHoldingMatch.TickerOnly;
            notes.Add(card?.SecurityId is null
                ? $"Matched to the {symbol} holding by ticker only: the Security Master does not identify the candidate as of {asOf:yyyy-MM-dd}."
                : $"Matched to the {symbol} holding by ticker only: the Security Master does not identify the holding today.");
        }

        var heldNet = matched.Sum(h => h.Net);
        var heldGross = gross.HasValue ? matched.Sum(h => h.Gross) : null;
        if (heldNet < 0m)
            notes.Add("Held short.");

        var issuer = card?.Issuer;
        decimal? issuerGross = null;
        double? issuerShare = null;
        IReadOnlyList<string> issuerHoldings = [];
        if (issuer is null)
        {
            notes.Add("No issuer is recorded for the candidate, so issuer concentration cannot be assessed.");
        }
        else
        {
            var sameIssuer = held.Where(h => issuer.Equals(h.Issuer, StringComparison.OrdinalIgnoreCase)).ToArray();
            issuerGross = gross.HasValue ? sameIssuer.Sum(h => h.Gross) : null;
            issuerHoldings = [.. sameIssuer.Select(h => h.Symbol)];
            if (unknownIssuers.Count > 0)
                notes.Add($"No issuer is recorded for {string.Join(", ", unknownIssuers)}, so the issuer share may be understated.");
            else if (gross > 0m)
                issuerShare = (double?)(issuerGross / gross);
        }

        if (request.FlagHeldPositions && match != StrategyBuilderDiscoveryHoldingMatch.NotHeld)
            flags.Add($"Already held: net {Quantity(heldNet)}.");
        if (request.MaxIssuerShare is { } limit)
        {
            if (issuer is null)
                flags.Add("The issuer is not recorded, so the issuer limit cannot be confirmed.");
            else if (issuerShare is { } share && share >= limit)
                flags.Add($"Issuer {issuer} is already {Percent(share)} of gross exposure, at or above the {Percent(limit)} limit.");
            else if (gross is null)
                flags.Add("Cost-basis currencies are mixed or missing, so the issuer limit cannot be confirmed.");
            else if (issuerShare is null && gross > 0m)
                flags.Add("Some holdings have no recorded issuer, so the issuer limit cannot be confirmed.");
        }

        return new StrategyBuilderDiscoveryPortfolioRow(
            symbol,
            StrategyBuilderDiscoveryService.IdentityKey(symbol, card),
            issuer,
            match,
            heldNet,
            heldGross,
            gross > 0m && match != StrategyBuilderDiscoveryHoldingMatch.NotHeld ? (double?)(heldGross / gross) : null,
            issuerGross,
            issuerShare,
            issuerHoldings,
            flags,
            notes);
    }

    private static string Quantity(decimal value) => value.ToString("#,##0.####", CultureInfo.InvariantCulture);

    private static string Percent(double share) => (share * 100d).ToString("0.##", CultureInfo.InvariantCulture) + "%";
}
