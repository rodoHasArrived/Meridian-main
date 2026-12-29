using System.Text.Json;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.Schwab;

/// <summary>
/// Schwab Trader API snapshots for one US account. The response can omit the unit, so the
/// operator must have confirmed the denomination on this specific connection.
/// </summary>
public sealed class SchwabSnapshotReader : BrokerageSnapshotReader
{
    private string? _accountHash;

    public SchwabSnapshotReader(HttpClient client, string anchor, string accessToken, string confirmedCurrency, TimeProvider? clock = null)
        : base(client, "https://api.schwabapi.com/trader/v1/", "schwab", "Charles Schwab", "live", anchor, accessToken, clock)
    {
        if (confirmedCurrency != "USD")
            throw new ArgumentException("Confirm the USD denomination for this US brokerage account.");
    }

    private protected override async Task<IReadOnlyList<BrokerageExternalAccountDto>> ReadAccountsAsync(CancellationToken ct)
    {
        using var accounts = await ReadAsync("accounts/accountNumbers", ct).ConfigureAwait(false);
        string? selected = null;
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Items(accounts.RootElement))
        {
            var hash = Identifier(Text(row, "hashValue"));
            if (!hashes.Add(hash))
                throw Invalid();
            if (Text(row, "accountNumber") != Anchor)
                continue;
            if (selected is not null)
                throw Invalid();
            selected = hash;
        }

        _accountHash = selected ?? throw Invalid();
        return [Account(Anchor, "USD", metadata: new() { ["currencyBasis"] = "operator-confirmed" })];
    }

    private protected override async Task<BrokeragePortfolioSnapshotDto> ReadPortfolioAsync(
        BrokerageExternalAccountDto account, CancellationToken ct)
    {
        var hash = _accountHash ?? throw Invalid();
        _accountHash = null;
        using var body = await ReadAsync($"accounts/{hash}?fields=positions", ct, account.AccountId).ConfigureAwait(false);
        var row = Field(body.RootElement, "securitiesAccount");
        if (Text(row, "accountNumber") != account.AccountId || Text(row, "type") is not ("CASH" or "MARGIN"))
            throw Invalid();
        var balances = Field(row, "currentBalances");
        CheckDenomination(row);
        CheckDenomination(balances);

        var holdings = new List<BrokeragePositionSnapshotDto>();
        foreach (var holding in Items(Field(row, "positions")))
        {
            var instrument = Field(holding, "instrument");
            CheckDenomination(instrument);
            CheckDenomination(holding);
            if (Text(instrument, "assetType") != "EQUITY")
                throw Invalid();
            var longUnits = Amount(holding, "longQuantity") ?? throw Invalid();
            var shortUnits = Amount(holding, "shortQuantity") ?? throw Invalid();
            if (longUnits < 0m || shortUnits < 0m || (longUnits > 0m && shortUnits > 0m))
                throw Invalid();
            var symbol = Text(instrument, "symbol");
            var id = OptionalText(instrument, "cusip") ?? symbol;
            // A day's profit is not the unrealized profit on the open position.
            holdings.Add(Position(id, symbol, "Equity", account.Currency, longUnits - shortUnits,
                Amount(holding, "averagePrice"), Amount(holding, "marketPrice"), Amount(holding, "marketValue"),
                Amount(holding, longUnits > 0m ? "longOpenProfitLoss" : "shortOpenProfitLoss")));
        }

        return Snapshot(account, Amount(balances, "cashBalance"), Amount(balances, "liquidationValue"),
            Amount(balances, "buyingPower"), holdings, Now);
    }

    private static void CheckDenomination(JsonElement row)
    {
        if (OptionalText(row, "currency") is not (null or "USD") || OptionalText(row, "currencyCode") is not (null or "USD"))
            throw Invalid();
    }
}
