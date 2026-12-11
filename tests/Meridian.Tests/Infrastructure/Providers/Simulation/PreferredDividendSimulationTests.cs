// SYNTHETIC DATA ONLY. Reviewed terms and suspension dates are invented test decisions.
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Explicit reviewed terms -> existing preferred schedule -> actual simulated portfolio
/// and ledger. This certifies the downstream simulation seam, not a provider's dividend coverage,
/// a dividend declaration, an arrears entitlement or authority to post to financial books.</summary>
[Trait("Category", "Unit")]
public sealed class PreferredDividendSimulationTests
{
    private sealed record PaymentCheckpoint(DateOnly Date, decimal Cash, decimal DividendIncome,
        long Shares, decimal Basis, decimal CashDistribution, int DistributionCount);

    [Fact]
    public Task ReviewedPreferredSchedule_SuspensionWithholdsCashAndIncomeUntilResumption()
    {
        const string probe = "preferred-dividend-suspension";
        const string symbol = "ZZSYN-PA";
        var terms = new
        {
            ReviewId = "synthetic-preferred-suspension-v1",
            Symbol = symbol,
            Currency = "USD",
            Dimensions = PreferredDividendDimensions.Resolve(null, "Fixed", "NonCumulative"),
            AnnualCouponPerShare = 1.50m,
            InitialCash = 10_000m,
            HeldShares = 100L,
            PricePerShare = 25m,
            From = new DateOnly(2026, 1, 1),
            To = new DateOnly(2026, 12, 31),
            PaymentMonths = new[] { 2, 5, 8, 11 },
            PaymentDay = 15,
            SuspendedFrom = new DateOnly(2026, 5, 15),
            SuspendedTo = new DateOnly(2026, 8, 15)
        };
        var schedule = PreferredDividendSchedule.Create(terms.Symbol, terms.AnnualCouponPerShare,
            terms.From, terms.To, terms.PaymentMonths, terms.PaymentDay, terms.SuspendedFrom, terms.SuspendedTo);
        schedule.Select(payment => DateOnly.FromDateTime(payment.EffectiveAt.UtcDateTime)).Should().Equal(
            new DateOnly(2026, 2, 15), new DateOnly(2026, 11, 15));
        schedule.Should().OnlyContain(payment => payment.EventType == AssetEventType.Dividend
            && payment.Symbol == symbol && payment.CashPerShare == 0.375m);

        var ledger = new Meridian.Ledger.Ledger(LedgerPolicy.Trading(terms.Currency));
        var opening = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var portfolio = new SimulatedPortfolio(terms.InitialCash, new FixedCommissionModel(0m), 0, 0,
            ledger, opening)
        { FailOnLedgerIntegrityBreak = true };
        portfolio.ProcessFill(new FillEvent(
            Guid.Parse("00000000-0000-0000-0000-000000000731"),
            Guid.Parse("00000000-0000-0000-0000-000000000732"),
            symbol, terms.HeldShares, terms.PricePerShare, 0m, opening.AddHours(1)));
        portfolio.UpdateLastPrice(symbol, terms.PricePerShare);
        portfolio.TakeSnapshot(opening.AddHours(2), terms.From);

        var checkpoints = new List<PaymentCheckpoint>();
        foreach (var date in new[]
        {
            new DateOnly(2026, 2, 15), new DateOnly(2026, 5, 15),
            new DateOnly(2026, 8, 15), new DateOnly(2026, 11, 15)
        })
        {
            foreach (var payment in schedule.Where(payment => DateOnly.FromDateTime(payment.EffectiveAt.UtcDateTime) == date))
                portfolio.ApplyAssetEvent(payment);
            var snapshot = portfolio.TakeSnapshot(new DateTimeOffset(date, new TimeOnly(23, 0), TimeSpan.Zero), date);
            var distributions = snapshot.DayCashFlows.OfType<AssetEventCashFlow>().ToArray();
            snapshot.FunctionalCurrency.Should().Be("USD");
            snapshot.DividendReceivable.Should().Be(0m, "this explicit noncumulative schedule establishes cash payments only");
            distributions.Should().OnlyContain(flow => flow.EventType == AssetEventType.Dividend);
            var position = snapshot.Positions.Should().ContainSingle().Subject.Value;
            checkpoints.Add(new(date, snapshot.Cash,
                ledger.GetBalance(LedgerAccounts.DividendIncomeFor(BacktestDefaults.DefaultBrokerageAccountId)),
                position.Quantity, portfolio.GetOpenLots(symbol).Sum(lot => lot.CostBasis()),
                distributions.Sum(flow => flow.Amount), distributions.Length));
        }

        // Hand-calculated oracle: 100 shares cost 2,500 USD. Each allowed quarter pays
        // 37.50 USD. May and August create no payment/income row; resumption pays one quarter.
        PaymentCheckpoint[] expected =
        [
            new(new(2026, 2, 15), 7_537.50m, 37.50m, 100, 2_500m, 37.50m, 1),
            new(new(2026, 5, 15), 7_537.50m, 37.50m, 100, 2_500m, 0m, 0),
            new(new(2026, 8, 15), 7_537.50m, 37.50m, 100, 2_500m, 0m, 0),
            new(new(2026, 11, 15), 7_575m, 75m, 100, 2_500m, 37.50m, 1)
        ];
        checkpoints.Should().Equal(expected);
        ledger.GetJournalEntries(new LedgerQuery(ActivityType: "asset_event_dividend", Symbol: symbol))
            .Should().HaveCount(2);
        portfolio.LedgerIntegrityBreaks.Should().BeEmpty();
        var expectedBytes = JsonSerializer.SerializeToUtf8Bytes(expected);
        var actualBytes = JsonSerializer.SerializeToUtf8Bytes(checkpoints);
        OfflineProviderCertification.CheckIndependent(probe,
            CertificationReportStore.Digest(JsonSerializer.SerializeToUtf8Bytes(terms)),
            checkpoints.SequenceEqual(expected),
            CertificationReportStore.Digest(expectedBytes), CertificationReportStore.Digest(actualBytes))
            .Outcome.Should().Be(CertificationOutcome.Passed);
        return Task.CompletedTask;
    }
}
