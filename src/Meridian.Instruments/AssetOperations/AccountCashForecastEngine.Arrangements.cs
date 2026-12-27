using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.CashFlows.Arrangements;

namespace Meridian.Instruments.AssetOperations;

public static partial class AccountCashForecastEngine
{
    public const string ArrangementOverlayMethod = "arrangement-cash-overlay-v1";

    /// <summary>
    /// Lays hypothetical arrangement cash over a retained forecast, currency by currency, and compares
    /// liquidity from the day it was recorded, before and after. The forecast is replayed and verified first and is never changed or
    /// saved. An arrangement in a currency the account does not forecast is reported, never converted.
    /// </summary>
    public static ArrangementCashOverlay OverlayArrangements(AccountCashForecastSnapshotDto snapshot, FinancialArrangementObligationLadder arrangements, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(arrangements);
        ct.ThrowIfCancellationRequested();
        var input = snapshot.Inputs;
        if (snapshot.EngineVersion != NativeEngineVersion || input.CalculationVersion != NativeEngineVersion)
            throw new ArgumentException("Prepare a v4 forecast before laying arrangements over it.");
        var retained = Build(input);
        if (retained.SnapshotId != snapshot.SnapshotId || retained.EvidenceHash != snapshot.EvidenceHash)
            throw new InvalidDataException("The forecast inputs no longer match the retained forecast.");
        if (arrangements.AsOfDate != OverlayAsOf(snapshot))
            throw new ArgumentException("Arrangement cash must be projected as of the day the forecast was recorded.");
        if (retained.CurrencyLadders is not { Count: > 0 } ladders || ladders.Any(l => !l.IsDecisionReady || l.Liquidity is null))
            throw new ArgumentException("Resolve the forecast's own blockers before laying arrangements over it.");

        var diagnostics = arrangements.Diagnostics.ToList();
        foreach (var currency in arrangements.Lines.Select(l => l.Currency).Distinct().Where(c => ladders.All(l => l.BaseCurrency != c)))
            diagnostics.Add(new("CurrencyNotForecast", ArrangementDiagnosticSeverity.Warning, "arrangements",
                $"The account has no {currency} forecast, so {currency} arrangement cash is not included. It is never converted."));
        try
        {
            var currencies = ladders.Select(ladder =>
            {
                ct.ThrowIfCancellationRequested();
                var lines = arrangements.Lines.Where(l => l.Currency == ladder.BaseCurrency && l.Date >= arrangements.AsOfDate && l.Date <= input.PeriodEnd).ToArray();
                var added = lines.Select((l, i) => new PortfolioCashLadderContributionDto(Guid.Empty, $"arrangement:{l.ArrangementIndex}:{i}", "HypotheticalArrangement", null, null, null, null,
                    "FinancialArrangement", $"arrangement:{l.ArrangementIndex}:{i}", l.Component.ToString(), "Hypothetical arrangements", l.Date,
                    Round(l.CashAmount, l.Currency), l.Currency, Round(l.CashAmount, l.Currency), l.Certainty.ToString())).ToArray();
                // Start from cash already observed, as the receipt stress does: an earlier shortage must not mask a new one.
                var observed = ladder.Contributions.Where(row => row.DisplayName.StartsWith("receipt:", StringComparison.Ordinal)).ToArray();
                var future = ladder.Contributions.Except(observed).ToArray();
                if (future.Any(row => row.DueDate < arrangements.AsOfDate || !row.DisplayName.StartsWith("residual:", StringComparison.Ordinal)))
                    throw new InvalidDataException("Native cash has unrecognized receipt semantics.");
                var forecast = Liquidity([]);
                var with = Liquidity(added);
                return new ArrangementCurrencyOverlay(ladder.BaseCurrency, ladder.MinimumCashThreshold, added.Where(a => a.Amount > 0).Sum(a => a.Amount), -added.Where(a => a.Amount < 0).Sum(a => a.Amount),
                    forecast, with, with.AdditionalFundingRequired - forecast.AdditionalFundingRequired, lines);

                PortfolioCashLiquidityDto Liquidity(IReadOnlyList<PortfolioCashLadderContributionDto> extra) =>
                    PortfolioCashLadderEngine.BuildFromRetainedContributions(arrangements.AsOfDate!.Value, input.PeriodEnd, ladder.BaseCurrency, ladder.OpeningCash + observed.Sum(row => row.Amount),
                        [.. future, .. extra], ladder.MinimumCashThreshold, input.PeriodEnd.DayNumber - arrangements.AsOfDate.Value.DayNumber + 1, input.RecordedAtUtc, [], daily: true).Liquidity!;
            }).ToArray();
            return new(ArrangementOverlayMethod, retained.SnapshotId, arrangements.AsOfDate!.Value, input.PeriodEnd, currencies, arrangements.Sources, diagnostics);
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Hypothetical cash exceeds supported decimal arithmetic.", ex);
        }
    }

    /// <summary>The first day hypothetical cash can fall on: the day the forecast was recorded, inside its period.</summary>
    public static DateOnly OverlayAsOf(AccountCashForecastSnapshotDto snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var recorded = DateOnly.FromDateTime(snapshot.Inputs.RecordedAtUtc.UtcDateTime);
        return recorded > snapshot.Inputs.PeriodEnd
            ? throw new ArgumentException("The forecast period has already ended; prepare a current forecast.")
            : recorded < snapshot.Inputs.PeriodStart ? snapshot.Inputs.PeriodStart : recorded;
    }
}
