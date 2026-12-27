using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk;

/// <summary>Supported account categories used by the simulator and ledger.</summary>
public enum FinancialAccountKind
{
    Brokerage,
    Bank
}

/// <summary>
/// Account-specific financing and trading rules.
/// Brokerage accounts can opt into margin and shorting, while bank accounts typically use
/// only the cash-interest portion of the configuration.
/// </summary>
/// <param name="AnnualShortRebateRate">
/// Annual rate credited on the market value of short positions (ACT/365). The default is 0: most
/// accounts receive no rebate on short-sale proceeds, so crediting one by default flattered every
/// short strategy. A negative rate charges a general borrow fee; per-symbol fees are set with
/// <see cref="BacktestRequest.ShortBorrowFeeRates"/>.
/// </param>
public sealed record FinancialAccountRules(
    bool AllowMargin = true,
    bool AllowShortSelling = true,
    double AnnualMarginRate = 0.05,
    double AnnualShortRebateRate = 0.0,
    double AnnualCashInterestRate = 0.0,
    LotSelectionMethod LotSelection = LotSelectionMethod.Fifo)
{
    private int _settlementDays;

    /// <summary>
    /// When <c>true</c>, a sell fill that nominates a lot (<see cref="FillEvent.TargetLotId"/>) is
    /// refused unless that open lot exists in the account and holds the whole sold quantity. The
    /// default <c>false</c> keeps the specific-identification fallback to FIFO.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireNominatedLot { get; init; }

    /// <summary>
    /// Weekdays after the trade date on which sale proceeds settle (1 = T+1). Exchange holidays
    /// are not modelled. Proceeds are in <see cref="FinancialAccountSnapshot.Cash"/> at once and
    /// in <see cref="FinancialAccountSnapshot.UnsettledProceeds"/> until they settle. The default
    /// 0 settles immediately, the historical simulator behaviour.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SettlementDays
    {
        get => _settlementDays;
        init => _settlementDays = value >= 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(SettlementDays), value, "Settlement days cannot be negative.");
    }

    /// <summary>
    /// When <c>true</c>, a buy fill whose cost plus commission exceeds settled cash
    /// (<see cref="FinancialAccountSnapshot.SettledCash"/>) is refused.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BuysRequireSettledCash { get; init; }
}

/// <summary>
/// Configures a user-owned cash or brokerage account participating in a simulation.
/// </summary>
public sealed record FinancialAccount(
    string AccountId,
    string DisplayName,
    FinancialAccountKind Kind,
    string? Institution = null,
    decimal InitialCash = 0m,
    FinancialAccountRules? Rules = null)
{
    public FinancialAccount Normalize()
    {
        if (string.IsNullOrWhiteSpace(AccountId))
            throw new ArgumentException("Account ID must not be null or whitespace.", nameof(AccountId));

        if (string.IsNullOrWhiteSpace(DisplayName))
            throw new ArgumentException("Display name must not be null or whitespace.", nameof(DisplayName));

        return this with
        {
            AccountId = AccountId.Trim(),
            DisplayName = DisplayName.Trim(),
            Institution = string.IsNullOrWhiteSpace(Institution) ? null : Institution.Trim(),
            Rules = Rules ?? new FinancialAccountRules(),
        };
    }

    public static FinancialAccount CreateDefaultBrokerage(
        decimal initialCash,
        double annualMarginRate,
        double annualShortRebateRate,
        string accountId = BacktestDefaults.DefaultBrokerageAccountId,
        string displayName = "Primary Brokerage",
        string institution = "Simulated Broker")
        => new(
            accountId,
            displayName,
            FinancialAccountKind.Brokerage,
            institution,
            initialCash,
            new FinancialAccountRules(
                AllowMargin: true,
                AllowShortSelling: true,
                AnnualMarginRate: annualMarginRate,
                AnnualShortRebateRate: annualShortRebateRate));
}

/// <summary>Shared defaults for account-aware backtests.</summary>
public static class BacktestDefaults
{
    public const string DefaultBrokerageAccountId = "primary-brokerage";

    /// <summary>
    /// Default share of a bar's traded volume that all orders on the bar may fill together (10 %).
    /// Zero removes the cap; the run's bias disclosure then flags it.
    /// </summary>
    public const decimal MaxParticipationRate = 0.10m;

    /// <summary>
    /// Participation above which the bias disclosure counts a bar as heavily traded, whatever cap
    /// the run used.
    /// </summary>
    public const decimal ParticipationDisclosureThreshold = 0.10m;

    /// <summary>Seed of <see cref="IBacktestContext.Random"/> when a request sets none.</summary>
    public const int RandomSeed = 20_240_117;

    /// <summary>
    /// Default <see cref="BacktestRequest.SlippageVolatilityMultiplier"/>: an empirical calibration
    /// under which a 2% bar range doubles the stated slippage.
    /// </summary>
    public const decimal SlippageVolatilityMultiplier = 50m;
}
