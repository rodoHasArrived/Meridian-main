using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Optimization;
using Meridian.Optimization.Portfolio;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reads the posted asset table, stamps the host's evaluation time and runs <see cref="WholeUnitAllocator"/>. Browser and
/// desktop send the same table, so there is one reader and one set of refusals.
/// </summary>
public sealed class WholeUnitAllocationPreviewService(OptimizationEngine engine, TimeProvider clock)
{
    /// <summary>A preview holds a request thread, so it gives up sooner than a script would.</summary>
    private static readonly OptimizationTolerances Tolerances = OptimizationTolerances.Default with { TimeLimit = TimeSpan.FromSeconds(10) };

    private static readonly string[] Required = ["asset", "weight", "price"];

    private delegate WholeUnitAsset Setter(WholeUnitAsset asset, string text);

    private static readonly Dictionary<string, Setter> Optional = new(StringComparer.OrdinalIgnoreCase)
    {
        ["held"] = static (a, t) => a with { CurrentQuantity = Number(t) },
        ["bid"] = static (a, t) => a with { Bid = Number(t) },
        ["ask"] = static (a, t) => a with { Ask = Number(t) },
        ["increment"] = static (a, t) => a with { QuantityIncrement = Number(t) },
        ["multiplier"] = static (a, t) => a with { Multiplier = Number(t) },
        ["min"] = static (a, t) => a with { MinQuantity = Number(t) },
        ["max"] = static (a, t) => a with { MaxQuantity = Number(t) },
        ["accrued"] = static (a, t) => a with { AccruedInterestPerUnit = Number(t) },
        ["fee per unit"] = static (a, t) => a with { FeePerUnit = Number(t) },
        ["fee rate"] = static (a, t) => a with { FeeRate = Fraction(t) },
        ["minimum fee"] = static (a, t) => a with { MinimumFee = Number(t) },
        ["order fee"] = static (a, t) => a with { FeePerOrder = Number(t) },
        ["purchase tax"] = static (a, t) => a with { PurchaseTaxRate = Fraction(t) },
        ["gain tax"] = static (a, t) => a with { GainTaxRate = Fraction(t) },
        ["cost"] = static (a, t) => a with { CostPerUnit = Number(t) },
        ["settles"] = static (a, t) => a with { SettlesOn = DateOnly.ParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture) },
        ["price time"] = static (a, t) => a with { PriceAsOf = Instant(t) },
    };

    public WholeUnitAllocationPreviewResult Preview(WholeUnitAllocationPreviewRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var evaluatedAt = clock.GetUtcNow();
        var currency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        var problems = new List<string>();
        var assets = ReadTable(request.AssetTable, currency, problems);
        if (request.MaximumPriceAgeHours is < 0m or > 87_600m)
            problems.Add("The maximum price age must be between 0 and 87,600 hours.");
        if (problems.Count > 0)
            return new(nameof(OptimizationStatus.InvalidProblem), false, currency, 0m, evaluatedAt, null, [], problems, [],
                WholeUnitAllocationResult.CalculationVersion, null);

        var result = new WholeUnitAllocator(engine).Allocate(new WholeUnitAllocationRequest(currency, request.AvailableCash, assets)
        {
            MinimumCash = request.MinimumCash,
            AllowSales = request.AllowSales,
            SaleProceedsFundPurchases = request.SaleProceedsFundPurchases,
            AllowShortPositions = request.AllowShortPositions,
            ShortMarginRate = request.ShortMarginRate,
            MaximumGrossExposure = request.MaximumGrossExposure,
            PricesAsOf = request.PricesAsOf,
            PriceSource = request.PriceSource,
            EvaluatedAt = evaluatedAt,
            MaximumPriceAge = request.MaximumPriceAgeHours is { } hours ? TimeSpan.FromHours((double)hours) : null,
            AcceptUncheckedPrices = request.AcceptUncheckedPrices,
        }, Tolerances, ct);
        return new(result.Status.ToString(), result.IsUsable, result.Currency, result.PortfolioValue, evaluatedAt,
            result.Plan is null ? null : Map(result.Plan), [.. result.Comparison.Select(Map)], result.Diagnostics, result.Assumptions,
            result.ModelVersion, result.Optimization.Solver is { } solver ? $"{solver.Name} {solver.RuntimeVersion}" : null);
    }

    private static WholeUnitAllocationPlanDto Map(WholeUnitPlan plan) => new(plan.Method,
        [.. plan.Lines.Select(static l => new WholeUnitAllocationLineDto(l.AssetId, l.CurrentQuantity, l.TradeQuantity, l.FinalQuantity,
            l.TargetValue, l.FinalValue, l.TargetWeight, l.FinalWeight, l.Fee, l.SpreadCost, l.Tax))],
        plan.PurchaseCash, plan.SaleCash, plan.Fees, plan.SpreadCost, plan.Taxes, plan.EndingCash, plan.TargetCash, plan.ShortMargin,
        plan.GrossExposure, plan.TrackingCost, plan.Breaches);

    private static List<WholeUnitAsset> ReadTable(string? table, string currency, List<string> problems)
    {
        var assets = new List<WholeUnitAsset>();
        var rows = (table ?? string.Empty).ReplaceLineEndings("\n").Split('\n')
            .Select(static (text, index) => (Line: index + 1, Text: text.Trim()))
            .Where(static row => row.Text.Length > 0 && row.Text[0] != '#').ToArray();
        if (rows.Length < 2)
        {
            problems.Add("The asset table needs a header line and at least one asset, for example \"asset, weight, price\" then \"AAPL, 40%, 201.50\".");
            return assets;
        }

        var columns = rows[0].Text.Split(',').Select(static c => c.Trim().ToLowerInvariant()).ToArray();
        problems.AddRange(Required.Except(columns).Select(static name => $"The header is missing the \"{name}\" column."));
        problems.AddRange(columns.Where(static c => !Required.Contains(c) && !Optional.ContainsKey(c))
            .Select(static c => c.Length == 0 ? "The header has an empty column name." : $"\"{c}\" is not a known column."));
        problems.AddRange(columns.GroupBy(static c => c).Where(static g => g.Key.Length > 0 && g.Count() > 1).Select(static g => $"The \"{g.Key}\" column appears more than once."));
        if (problems.Count > 0)
            return assets;
        if (rows.Length - 1 > WholeUnitAllocator.MaxAssets)
        {
            problems.Add($"At most {WholeUnitAllocator.MaxAssets} assets are supported.");
            return assets;
        }

        foreach (var (line, text) in rows.Skip(1))
        {
            var cells = text.Split(',').Select(static c => c.Trim()).ToArray();
            if (cells.Length != columns.Length)
            {
                problems.Add($"Line {line} has {cells.Length} values for {columns.Length} columns. Write numbers without thousands separators.");
                continue;
            }
            var asset = new WholeUnitAsset(string.Empty, currency, 0m, 0m);
            for (var i = 0; i < columns.Length; i++)
            {
                var (column, cell) = (columns[i], cells[i]);
                try
                {
                    asset = column switch
                    {
                        _ when cell.Length == 0 && Required.Contains(column) => throw new FormatException(),
                        "asset" => asset with { AssetId = cell },
                        "weight" => asset with { TargetWeight = Fraction(cell) },
                        "price" => asset with { Price = Number(cell) },
                        _ => cell.Length == 0 ? asset : Optional[column](asset, cell),
                    };
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    problems.Add(cell.Length == 0 ? $"Line {line} has no {column}." : $"Line {line}: \"{cell}\" is not a valid {column}{Hint(column)}.");
                }
            }
            assets.Add(asset);
        }
        return assets;
    }

    private static string Hint(string column) => column switch
    {
        "settles" => " (use YYYY-MM-DD)",
        "price time" => " (use a date and time with an offset, such as 2026-12-22T21:00:00Z)",
        "weight" or "fee rate" or "purchase tax" or "gain tax" => " (use a fraction such as 0.4 or a percentage such as 40%)",
        _ => string.Empty,
    };

    private static decimal Number(string text) =>
        decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private static decimal Fraction(string text) => text.EndsWith('%') ? Number(text[..^1].TrimEnd()) / 100m : Number(text);

    /// <summary>An instant without an offset is ambiguous, and price age depends on it.</summary>
    private static DateTimeOffset Instant(string text)
    {
        var zoned = text.EndsWith('Z') || (text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':');
        return zoned ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.None) : throw new FormatException();
    }
}
