using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Sdk;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaBrokerageGateway
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<BrokerageExternalAccountDto>> GetAccountsAsync(CancellationToken ct = default)
    {
        var (account, providerAccountId) = await ReadAccountAsync(null, ct).ConfigureAwait(false);
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["environment"] = CurrentCredentials.Environment,
            ["broker"] = BrokerDisplayName
        };
        // Lets authorized discovery keep showing an account whose link was retained under the UUID.
        if (providerAccountId is not null)
            metadata[BrokerageExternalAccountMetadata.AccountIdAliases] = providerAccountId;
        return
        [
            new BrokerageExternalAccountDto(
                ProviderId: GatewayId,
                AccountId: account.AccountId,
                DisplayName: string.IsNullOrWhiteSpace(account.AccountId) ? BrokerDisplayName : $"{BrokerDisplayName} {account.AccountId}",
                Status: account.Status,
                Currency: account.Currency,
                RetrievedAt: account.RetrievedAt,
                Metadata: metadata)
        ];
    }

    /// <inheritdoc />
    public async Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
        string externalAccountId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);

        var completenessIssues = new List<string>();
        var account = await RequireRequestedAccountAsync(externalAccountId, ct, completenessIssues).ConfigureAwait(false);
        var accountAsOf = DateTimeOffset.UtcNow;
        var positions = await GetPositionsCoreAsync(completenessIssues, ct).ConfigureAwait(false);
        var accountDto = new BrokerageExternalAccountDto(
            ProviderId: GatewayId,
            AccountId: account.AccountId,
            DisplayName: string.IsNullOrWhiteSpace(account.AccountId) ? BrokerDisplayName : $"{BrokerDisplayName} {account.AccountId}",
            Status: account.Status,
            Currency: account.Currency,
            RetrievedAt: account.RetrievedAt,
            Metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["requestedAccountId"] = externalAccountId,
                ["environment"] = CurrentCredentials.Environment
            });

        var retrievedAt = DateTimeOffset.UtcNow;
        var restrictions = BuildAccountRestrictions(account);
        var marginRegime = account.MarginMultiplier switch
        {
            <= 1m => BrokerageMarginRegime.Cash,
            > 1m => BrokerageMarginRegime.RegulationT,
            _ => BrokerageMarginRegime.Unknown
        };

        return new BrokeragePortfolioSnapshotDto(
            Account: accountDto,
            Balance: new BrokerageBalanceSnapshotDto(
                Cash: account.Cash,
                Equity: account.Equity,
                BuyingPower: account.BuyingPower,
                Currency: account.Currency,
                // Missing or malformed cash cannot establish a zero financing debit.
                MarginBalance: account.CashEvidenceComplete == true ? Math.Max(0m, -account.Cash) : null),
            Positions: positions
                .Select(position => new BrokeragePositionSnapshotDto(
                    Symbol: position.Symbol,
                    Quantity: position.Quantity,
                    AverageEntryPrice: position.AverageEntryPrice,
                    MarketPrice: position.MarketPrice,
                    MarketValue: position.MarketValue,
                    UnrealizedPnl: position.UnrealizedPnl,
                    AssetClass: position.AssetClass,
                    Description: position.Description,
                    PositionId: position.PositionId,
                    // Trading API stock/option dollar values are bound at this adapter;
                    // account base currency is not a general position denomination fallback.
                    Currency: string.Equals(account.Currency, "USD", StringComparison.Ordinal)
                        && position.AssetClass is AlpacaAssetClassCodes.UsEquity or AlpacaAssetClassCodes.UsOption ? "USD" : null,
                    Metadata: position.Metadata)
                {
                    AccruedInterest = position.AccruedInterest,
                    ValuationBasis = position.ValuationBasis,
                    UnderlyingSymbol = position.UnderlyingSymbol,
                    Expiration = position.Expiration,
                    Strike = position.Strike,
                    Right = position.Right
                })
                .ToArray(),
            RetrievedAt: retrievedAt,
            AccountSnapshot: new BrokerageAccountSnapshotDto(
                ProviderId: GatewayId,
                AccountId: account.AccountId,
                AsOf: accountAsOf,
                Currency: account.Currency,
                Status: account.Status,
                MarginRegime: marginRegime,
                Cash: account.Cash,
                Equity: account.Equity,
                BuyingPower: account.BuyingPower,
                LongMarketValue: account.LongMarketValue,
                ShortMarketValue: account.ShortMarketValue,
                RegTBuyingPower: account.RegTBuyingPower,
                InitialMargin: account.InitialMargin,
                MaintenanceMargin: account.MaintenanceMargin,
                LastMaintenanceMargin: account.LastMaintenanceMargin,
                ExcessLiquidity: account.MaintenanceMargin.HasValue
                    ? account.Equity - account.MaintenanceMargin.Value
                    : null,
                SpecialMemorandumAccount: account.SpecialMemorandumAccount,
                // An Alpaca account holds one currency, so its cash figure is the whole picture: a debit
                // is the loan, and no debit is a reported zero.
                // Preserve unavailable financing evidence instead of deriving zero from the legacy cash fallback.
                MarginLoan: account.CashEvidenceComplete == true ? Math.Max(0m, -account.Cash) : null,
                Multiplier: account.MarginMultiplier,
                TradingBlocked: account.TradingBlocked,
                TransfersBlocked: account.TransfersBlocked,
                AccountBlocked: account.AccountBlocked,
                ShortingEnabled: account.ShortingEnabled,
                OptionsApprovedLevel: account.OptionsApprovedLevel,
                OptionsTradingLevel: account.OptionsTradingLevel,
                Restrictions: restrictions,
                SourceAttributes: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["environment"] = CurrentCredentials.Environment,
                    ["sourceAuthority"] = "ProviderReported"
                }),
            BorrowPositions: positions
                .Where(static position => position.Quantity < 0m)
                .Select(position => new BrokerageBorrowPositionSnapshotDto(
                    Symbol: position.Symbol,
                    Quantity: position.Quantity,
                    Status: BrokerageBorrowStatus.Unknown,
                    Currency: account.Currency,
                    AccountId: account.AccountId))
                .ToArray(),
            IsComplete: completenessIssues.Count == 0,
            CompletenessIssues: completenessIssues.ToArray());
    }

    private static void RequirePortfolioDecimal(string? value, string field, List<string> issues)
    {
        if (!ParseNullableDecimal(value).HasValue)
            issues.Add($"Broker {field} was missing or invalid.");
    }

    private static void RequireOptionalPortfolioDecimal(string? value, string field, List<string> issues)
    {
        if (value is not null)
            RequirePortfolioDecimal(value, field, issues);
    }
}
