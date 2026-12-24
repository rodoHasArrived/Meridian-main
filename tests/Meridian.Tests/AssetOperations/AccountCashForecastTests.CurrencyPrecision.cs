using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.AssetOperations;

namespace Meridian.Tests.AssetOperations;

/// <summary>
/// Expected amounts are worked out by hand from the ISO 4217 minor unit (CLF and UYW 4 decimals,
/// KWD 3, USD 2, JPY and the retired BYR 0) with midpoints rounded away from zero. They are literals,
/// not values read back from the shared table, so a wrong table entry cannot make its own test pass.
/// </summary>
public sealed partial class AccountCashForecastTests
{
    // Midpoints sit after an even digit, so banker's rounding would give a different answer.
    [Theory]
    [InlineData("USD", "1.225", "1.23")]
    [InlineData("USD", "-1.225", "-1.23")]
    [InlineData("USD", "1.2249", "1.22")]
    [InlineData("JPY", "100.5", "101")]
    [InlineData("JPY", "-100.5", "-101")]
    [InlineData("JPY", "100.4999", "100")]
    [InlineData("KWD", "1.2345", "1.235")]
    [InlineData("KWD", "-1.2345", "-1.235")]
    [InlineData("KWD", "1.23449", "1.234")]
    [InlineData("CLF", "1.2345", "1.2345")]
    [InlineData("CLF", "1.23445", "1.2345")]
    [InlineData("CLF", "-1.23445", "-1.2345")]
    [InlineData("CLF", "1.234449", "1.2344")]
    [InlineData("UYW", "2.0001", "2.0001")]
    [InlineData("UYW", "2.00005", "2.0001")]
    [InlineData("UYW", "-2.00005", "-2.0001")]
    [InlineData("UYW", "2.000049", "2.0000")]
    [InlineData("BYR", "100.5", "101")]
    [InlineData("BYR", "-100.5", "-101")]
    [InlineData("BYR", "100.4999", "100")]
    public void Build_RoundsProjectedCashToIsoMinorUnitsAwayFromZero(string currency, string projected, string expected)
    {
        foreach (var version in new[] { AccountCashForecastEngine.EngineVersion, AccountCashForecastEngine.NativeEngineVersion })
        {
            var snapshot = AccountCashForecastEngine.Build(CurrencyCase(currency, 100m,
                Flow("coupon", "projection", AccountCashFlowStatus.Expected, Money(projected)),
                version: version));

            var ladder = snapshot.CurrencyLadders?.Single() ?? snapshot.ForecastLadder;
            ladder.Contributions.Single().Amount.Should().Be(Money(expected), "{0} is used by {1}", currency, version);
            snapshot.ForecastLadder.Buckets.Last().CumulativeCash.Should().Be(100m + Money(expected));
            snapshot.Inputs.Flows.Single().Amount.Should().Be(Money(projected), "the source amount is never rounded");
        }
    }

    // 100.00 USD at each declared rate, rounded once in the base currency.
    [Theory]
    [InlineData("KWD", "0.305125", "30.513")]  // 30.5125
    [InlineData("JPY", "150.125", "15013")]    // 15012.5
    [InlineData("CLF", "0.0245645", "2.4565")] // 2.45645
    [InlineData("UYW", "0.2500005", "25.0001")] // 25.00005
    [InlineData("BYR", "200.125", "20013")]    // 20012.5
    public void Build_RoundsConvertedCashToTheBaseCurrencyMinorUnit(string currency, string rate, string expected)
    {
        var request = CurrencyCase(currency, 100m, Flow("coupon", "projection", AccountCashFlowStatus.Expected, 100m), flowCurrency: "USD");
        foreach (var version in new[] { AccountCashForecastEngine.EngineVersion, AccountCashForecastEngine.NativeEngineVersion })
        {
            var snapshot = AccountCashForecastEngine.Build(request with
            {
                CalculationVersion = version,
                FxConversions = [Fx("USD", currency, request.Flows.Single().CashReceiptDate!.Value, Money(rate))]
            });

            snapshot.ForecastLadder.Contributions.Single().BaseAmount.Should().Be(Money(expected), "{0} is used by {1}", currency, version);
        }
    }

    // Observed cash must already be payable: exact at the minor unit, one digit finer is refused.
    [Theory]
    [InlineData("USD", "1.23", "1.234")]
    [InlineData("JPY", "101", "100.5")]
    [InlineData("KWD", "1.234", "1.2345")]
    [InlineData("CLF", "1.2345", "1.23455")]
    [InlineData("UYW", "2.0001", "2.00005")]
    [InlineData("BYR", "101", "100.5")]
    public void Build_AcceptsObservedCashOnlyAtTheIsoMinorUnit(string currency, string payable, string tooFine)
    {
        Codes(CurrencyCase(currency, 100m, Observed(payable))).Should().NotContain("cash-forecast.currency-precision-invalid");
        Codes(CurrencyCase(currency, 100m, Observed(tooFine))).Should().Contain("cash-forecast.currency-precision-invalid");
        Codes(CurrencyCase(currency, Money(payable), Observed(payable))).Should().NotContain("cash-forecast.balance-currency-invalid");
        Codes(CurrencyCase(currency, Money(tooFine), Observed(payable))).Should().Contain("cash-forecast.balance-currency-invalid");

        static AccountCashFlowDto Observed(string amount) => Flow("wire", "receipt", AccountCashFlowStatus.Actual, Money(amount));
        static IEnumerable<string> Codes(AccountCashForecastRequestDto request) =>
            AccountCashForecastEngine.Build(request).Blockers.Select(row => row.Code);
    }

    [Theory]
    [InlineData("USD", "1.225", "1.23", "0.01")]
    [InlineData("JPY", "100.5", "101", "1")]
    [InlineData("KWD", "1.2345", "1.235", "0.001")]
    [InlineData("CLF", "1.23445", "1.2345", "0.0001")]
    [InlineData("UYW", "2.00005", "2.0001", "0.0001")]
    [InlineData("BYR", "100.5", "101", "1")]
    public void ReceiptStress_WithholdsTheRoundedReceiptAndTakesAReserveInMinorUnits(
        string currency, string projected, string expected, string minorUnit)
    {
        // Opening 1,000 with a payment of 1,000: the balance is exactly the receipt, and nothing without it.
        var input = StressCurrencyCase(currency, 1000m, Money(minorUnit),
            Flow("credit", "credit-v1", AccountCashFlowStatus.Expected, Money(projected)),
            Flow("debit", "debit-v1", AccountCashFlowStatus.Expected, -1000m));

        var result = AccountCashForecastEngine.StressReceipts(AccountCashForecastEngine.Build(input)).Currencies.Single();

        result.Receipts.Single().Amount.Should().Be(Money(expected));
        result.Baseline.MinimumCash.Should().Be(Money(expected));
        result.Joint.MinimumCash.Should().Be(0m);
        result.WithheldAtJointMinimum.Should().Be(Money(expected));
        result.JointIncrease.Should().Be(Money(minorUnit), "only the one-minor-unit reserve is then missing");

        var tooFine = AccountCashForecastEngine.Build(input with { MinimumCashThreshold = Money(minorUnit) / 10m });
        FluentActions.Invoking(() => AccountCashForecastEngine.StressReceipts(tooFine)).Should().Throw<ArgumentException>()
            .WithMessage("Amounts or reserve exceed supported native currency precision.");
    }

    // decimal.MaxValue is about 7.9228e28. Below MaxValue / 10^digits every minor unit is still held
    // exactly; above it, additions drop the last digit silently. The limits are therefore about
    // 7.9e28 (JPY, BYR), 7.9e26 (USD), 7.9e25 (KWD) and 7.9e24 (CLF, UYW).
    [Theory]
    [InlineData("JPY", "70000000000000000000000000000", "79228162514264337593543950335")]
    [InlineData("BYR", "70000000000000000000000000000", "79228162514264337593543950335")]
    [InlineData("USD", "700000000000000000000000000", "800000000000000000000000000")]
    [InlineData("KWD", "70000000000000000000000000", "80000000000000000000000000")]
    [InlineData("CLF", "7000000000000000000000000", "8000000000000000000000000")]
    [InlineData("UYW", "7000000000000000000000000", "8000000000000000000000000")]
    public void ReceiptStress_RefusesAmountsTooLargeToHoldTheCurrencyMinorUnit(string currency, string held, string tooLarge)
    {
        var credit = Flow("credit", "credit-v1", AccountCashFlowStatus.Expected, 0m);
        var accepted = AccountCashForecastEngine.Build(StressCurrencyCase(currency, Money(held), 0m, credit));
        AccountCashForecastEngine.StressReceipts(accepted).Currencies.Single().Joint.MinimumCash.Should().Be(Money(held));

        var refused = AccountCashForecastEngine.Build(StressCurrencyCase(currency, Money(tooLarge), 0m, credit));
        FluentActions.Invoking(() => AccountCashForecastEngine.StressReceipts(refused)).Should().Throw<ArgumentException>()
            .WithMessage("Amounts or reserve exceed supported native currency precision.");
    }

    /// <summary>
    /// Snapshot identity covers the engine version and inputs, not the outputs, so a snapshot saved while
    /// CLF, UYW and BYR rounded to two decimals keeps its ID but no longer replays. It is left as written
    /// and history for its scope is refused, rather than showing old and new amounts under one identity.
    /// </summary>
    [Theory]
    [InlineData("CLF", "1.2345", "1.23")]
    [InlineData("UYW", "2.0051", "2.01")]
    [InlineData("BYR", "100.5", "100.5")]
    // Replay compares retained text, so a saved whole-rouble "100.00" differs from "100" as well.
    [InlineData("BYR", "100.00", "100.00")]
    // 100 USD at 0.0245: an exact 2.4500 CLF was saved as "2.45", though no input has CLF decimals.
    [InlineData("CLF", "100", "2.45", "0.0245")]
    public async Task SavedForecast_WithTheFormerRoundingIsKeptUnchangedAndRefusedOnReplay(
        string currency, string projected, string saved, string? usdRate = null)
    {
        var request = CurrencyCase(currency, 100m, Flow("coupon", "projection", AccountCashFlowStatus.Expected, Money(projected)),
            flowCurrency: usdRate is null ? null : "USD");
        if (usdRate is not null)
            request = request with { FxConversions = [Fx("USD", currency, request.Flows.Single().CashReceiptDate!.Value, Money(usdRate))] };
        var current = AccountCashForecastEngine.Build(request);
        var retained = current with
        {
            ForecastLadder = PortfolioCashLadderEngine.BuildFromRetainedContributions(request.PeriodStart, request.PeriodEnd,
                currency, 100m, [current.ForecastLadder.Contributions.Single() with { Amount = Money(saved), BaseAmount = Money(saved) }],
                request.MinimumCashThreshold, request.BucketDays, request.RecordedAtUtc, [])
        };
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        await store.AppendAsync(retained);
        var bytes = await File.ReadAllBytesAsync(ScopeStatePath(request.Scope));
        var service = new AccountCashForecastService(store);

        await service.Invoking(row => row.GetHistoryAsync(request.Scope)).Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*deterministic replay validation.");
        await service.Invoking(row => row.CaptureAsync(request)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*already retained with different source content.");

        (await File.ReadAllBytesAsync(ScopeStatePath(request.Scope))).Should().Equal(bytes);
        (await store.GetHistoryAsync(request.Scope)).Single().ForecastLadder.Contributions.Single().Amount.Should().Be(Money(saved));
    }

    /// <summary>
    /// The hashes were taken from the engine as it was before CLF, UYW and BYR were corrected. Matching
    /// them means a snapshot saved then still replays exactly, for v1 and v4. The lower-case codes are
    /// blocked, and must stay blocked for the same reasons.
    /// </summary>
    [Theory]
    [InlineData("USD", "1.225", "fb960a761ea299bb9b887487f3dee91b9d5b7dfbbb428ec5214163bc678c77d8")]
    [InlineData("JPY", "100.5", "0a272c5c66ec002ebb4818bee4336fa2742cab22dc51d007c3c7f943d7e7e9ac")]
    [InlineData("KWD", "1.2345", "483c052d5be4d4bba68d2c28df88f8ddd7ba0fb8573d4b259a1e202eb2f92ade")]
    [InlineData("CLF", "1.23", "ec4f58c94509ac175f0e441220e90f74d7ee2c414a209a326a2ba48e70ae39d9")]
    [InlineData("BYR", "100", "7f0b4556140603f16084579795cec023568e70ab9601c8616b58137766dfeec8")]
    [InlineData("jpy", "100.5", "953dd1b2cae0c6a7b156edbef60c43a7160a401b73fcb46fa42b84f9b4964cf1")]
    [InlineData("kwd", "1.234", "0818522af1e04d4c6f8a7cbb7ccbd811e0b835e8b121fe96fcfe70a08d7a85d0")]
    public void SavedForecast_WhoseAmountsDoNotChangeStillReplaysExactly(string currency, string amount, string formerHash)
    {
        var snapshots = new[] { AccountCashForecastEngine.EngineVersion, AccountCashForecastEngine.NativeEngineVersion }
            .SelectMany(version => new[] { AccountCashFlowStatus.Expected, AccountCashFlowStatus.Actual }
                .Select(status => AccountCashForecastEngine.Build(CurrencyCase(currency.ToUpperInvariant(), 100m,
                    Flow("coupon", "source", status, Money(amount)), version, flowCurrency: currency))))
            .ToArray();

        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(snapshots,
            AccountCashForecastJsonContext.Default.AccountCashForecastSnapshotDtoArray)).Should().Be(formerHash);
    }

    private static decimal Money(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private static AccountCashForecastRequestDto CurrencyCase(string currency, decimal opening, AccountCashFlowDto flow,
        string version = AccountCashForecastEngine.EngineVersion, string? flowCurrency = null)
    {
        var request = Request([], 0m);
        return request with
        {
            Scope = Scope with { BaseCurrency = currency },
            OpeningCash = request.OpeningCash! with { Currency = currency, Amount = opening },
            ClosingCash = null,
            CalculationVersion = version,
            // Expected cash falls on the day after recording: the native engine leaves out overdue expectations.
            PeriodEnd = Start.AddDays(14),
            Flows = [flow with
            {
                Currency = flowCurrency ?? currency,
                CashReceiptDate = flow.Status == AccountCashFlowStatus.Expected ? Start.AddDays(8) : flow.CashReceiptDate
            }]
        };
    }

    private static AccountCashForecastRequestDto StressCurrencyCase(string currency, decimal opening, decimal reserve,
        params AccountCashFlowDto[] flows)
    {
        var request = CurrencyCase(currency, opening, flows[0], AccountCashForecastEngine.NativeEngineVersion);
        return request with
        {
            MinimumCashThreshold = reserve,
            BucketDays = 15,
            Flows = flows.Select(flow => flow with { Currency = currency, CashReceiptDate = Start.AddDays(8) }).ToArray()
        };
    }
}
