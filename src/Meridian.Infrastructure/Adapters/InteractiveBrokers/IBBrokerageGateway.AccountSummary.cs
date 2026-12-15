using System.Collections.Concurrent;
using System.Globalization;
using Meridian.Execution.Sdk;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>Collecting the TWS account summary and turning it into account evidence.</summary>
public sealed partial class IBBrokerageGateway
{
    /// <summary>
    /// Account evidence as the account summary reported it. Only what TWS carries is set. The
    /// summary has no account status, margin type, block flags, short-selling permission or options
    /// level, so those stay empty or null: not reported, which is not the same as not permitted.
    /// </summary>
    private BrokerageAccountSnapshotDto BuildAccountSnapshot(IbAccountSummary summary, decimal cash, decimal equity, decimal buyingPower, string currency)
        => new(
            ProviderId: ProviderId,
            AccountId: summary.Info.AccountId,
            AsOf: summary.Info.RetrievedAt,
            Currency: currency,
            // AccountInfo.Status is this gateway's paper/live setting, not something TWS said.
            Status: string.Empty,
            MarginRegime: BrokerageMarginRegime.Unknown,
            Cash: cash,
            Equity: equity,
            BuyingPower: buyingPower,
            SettledCash: summary.SettledCash,
            InitialMargin: summary.InitialMargin,
            MaintenanceMargin: summary.MaintenanceMargin,
            ExcessLiquidity: summary.ExcessLiquidity,
            SpecialMemorandumAccount: summary.SpecialMemorandumAccount,
            // TotalCashValue is one net figure in base currency. A net debit is borrowed money. A net
            // credit can still hide a debit in another currency, so it does not show there is no loan.
            MarginLoan: cash < 0m ? -cash : null,
            TradingBlocked: null,
            SourceAttributes: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["sourceAuthority"] = "ProviderReported",
                ["source"] = "TWS account summary",
                // The account summary has no account or transfer block flags.
                ["blocksReported"] = "false"
            });

    private sealed class AccountSummaryCollector
    {
        private readonly ConcurrentDictionary<string, AccountSummaryState> _accounts =
            new(StringComparer.Ordinal);
        private readonly bool _paper;

        public AccountSummaryCollector(bool paper)
        {
            _paper = paper;
            Completion = new TaskCompletionSource<IReadOnlyList<IbAccountSummary>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public TaskCompletionSource<IReadOnlyList<IbAccountSummary>> Completion { get; }

        public void Apply(IBAccountSummaryUpdate update)
        {
            if (string.IsNullOrWhiteSpace(update.Account))
                return;

            var accountId = update.Account.Trim();
            _accounts
                .GetOrAdd(accountId, id => new AccountSummaryState(id, _paper))
                .Apply(update);
        }

        public void TryComplete()
        {
            Completion.TrySetResult(
                _accounts.Values
                    .Select(static account => account.ToSummary())
                    .OrderBy(static account => account.Info.AccountId, StringComparer.OrdinalIgnoreCase)
                    .ToArray());
        }
    }

    private sealed class AccountSummaryState
    {
        private readonly object _sync = new();
        private readonly string _accountId;
        private readonly bool _paper;
        private decimal? _equity;
        private decimal? _cash;
        private decimal? _buyingPower;
        private string? _currency;
        private bool _currencyConflict;
        private decimal? _settledCash;
        private decimal? _initialMargin;
        private decimal? _maintenanceMargin;
        private decimal? _excessLiquidity;
        private decimal? _sma;
        private DateTimeOffset _retrievedAt;

        public AccountSummaryState(string accountId, bool paper)
        {
            _accountId = accountId;
            _paper = paper;
        }

        public void Apply(IBAccountSummaryUpdate update)
        {
            lock (_sync)
            {
                if (update.ReceivedAt > _retrievedAt)
                    _retrievedAt = update.ReceivedAt;

                // A single summary cannot denominate different figures in different currencies.
                // A later callback must not silently relabel all the preceding amounts.
                var currencyTag = string.Equals(update.Tag, "Currency", StringComparison.OrdinalIgnoreCase);
                var currency = (currencyTag ? update.Value : update.Currency)?.Trim();
                if (!string.IsNullOrEmpty(currency))
                {
                    _currency ??= currency;
                    _currencyConflict |= !string.Equals(_currency, currency, StringComparison.OrdinalIgnoreCase);
                }
                if (currencyTag)
                    return;

                // A comma may be a decimal separator. Reject ambiguous input instead of
                // interpreting it as a grouping separator and changing the amount.
                decimal? numericValue = decimal.TryParse(update.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
                if (string.Equals(update.Tag, "NetLiquidation", StringComparison.OrdinalIgnoreCase))
                    _equity = numericValue;
                else if (string.Equals(update.Tag, "TotalCashValue", StringComparison.OrdinalIgnoreCase))
                    _cash = numericValue;
                else if (string.Equals(update.Tag, "BuyingPower", StringComparison.OrdinalIgnoreCase))
                    _buyingPower = numericValue;
                else if (string.Equals(update.Tag, "SettledCash", StringComparison.OrdinalIgnoreCase))
                    _settledCash = numericValue;
                else if (string.Equals(update.Tag, "InitMarginReq", StringComparison.OrdinalIgnoreCase))
                    _initialMargin = numericValue;
                else if (string.Equals(update.Tag, "MaintMarginReq", StringComparison.OrdinalIgnoreCase))
                    _maintenanceMargin = numericValue;
                else if (string.Equals(update.Tag, "ExcessLiquidity", StringComparison.OrdinalIgnoreCase))
                    _excessLiquidity = numericValue;
                else if (string.Equals(update.Tag, "SMA", StringComparison.OrdinalIgnoreCase))
                    _sma = numericValue;
            }
        }

        public IbAccountSummary ToSummary()
        {
            lock (_sync)
            {
                var currency = _currencyConflict ? null : _currency;
                var info = new AccountInfo
                {
                    AccountId = _accountId,
                    Gaps = BrokerageBalanceSnapshotDto.IdentifyGaps(_cash, _equity, _buyingPower, currency),
                    Equity = _equity ?? 0m,
                    Cash = _cash ?? 0m,
                    BuyingPower = _buyingPower ?? 0m,
                    Currency = currency ?? string.Empty,
                    Status = _paper ? "paper" : "active",
                    RetrievedAt = _retrievedAt == default ? DateTimeOffset.UtcNow : _retrievedAt
                };
                return new IbAccountSummary(info, _cash, _equity, _buyingPower, currency,
                    _settledCash, _initialMargin, _maintenanceMargin, _excessLiquidity, _sma);
            }
        }
    }

    /// <summary>
    /// One account's summary. <see cref="Info"/> is the legacy shape, where an unreported figure is
    /// zero; the nullable members say what TWS actually reported.
    /// </summary>
    private sealed record IbAccountSummary(
        AccountInfo Info,
        decimal? Cash,
        decimal? Equity,
        decimal? BuyingPower,
        string? Currency,
        decimal? SettledCash,
        decimal? InitialMargin,
        decimal? MaintenanceMargin,
        decimal? ExcessLiquidity,
        decimal? SpecialMemorandumAccount);
}
