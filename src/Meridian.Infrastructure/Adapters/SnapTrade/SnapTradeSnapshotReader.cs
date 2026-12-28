using System.Globalization;
using System.Text.Json;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.SnapTrade;

/// <summary>SnapTrade OAuth account data with the read scope. Only non-paper investment accounts qualify.</summary>
public sealed class SnapTradeSnapshotReader(
    HttpClient client, string anchor, string accessToken, TimeProvider? clock = null)
    : BrokerageSnapshotReader(client, "https://api.snaptrade.com/", "snaptrade", "SnapTrade", "live", anchor, accessToken, clock)
{
    private protected override async Task<IReadOnlyList<BrokerageExternalAccountDto>> ReadAccountsAsync(CancellationToken ct)
    {
        using var body = await ReadAsync("accounts/all", ct).ConfigureAwait(false);
        var accounts = new List<BrokerageExternalAccountDto>();
        foreach (var row in Items(Field(body.RootElement, "results")))
        {
            if (Text(row, "kind") != "investment" || Field(row, "is_paper").ValueKind != JsonValueKind.False)
                continue;
            var status = OptionalText(row, "status");
            if (status is not (null or "open"))
                continue;
            var id = Text(row, "id");
            if (!Guid.TryParseExact(id, "D", out var accountId) || accountId == Guid.Empty)
                throw Invalid();
            var value = Field(row, "net_value");
            var currency = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : OptionalText(value, "currency");
            accounts.Add(Account(id, currency is null ? null : Currency(currency), status, OptionalText(row, "display_name")));
        }

        return accounts;
    }

    private protected override async Task<BrokeragePortfolioSnapshotDto> ReadPortfolioAsync(
        BrokerageExternalAccountDto account, CancellationToken ct)
    {
        using var balances = await ReadAsync($"accounts/{account.AccountId}/balances/v2", ct, account.AccountId).ConfigureAwait(false);
        var row = balances.RootElement;
        if (Text(row, "account_id") != account.AccountId)
            throw Invalid();
        var net = Field(row, "net_value");
        var currency = net.ValueKind == JsonValueKind.Null ? Currency(account.Currency) : Currency(Text(net, "currency"));
        if (account.Currency.Length > 0 && account.Currency != currency)
            throw Invalid();
        var cash = SingleCurrencyAmount(Field(row, "cash"), currency);
        var power = SingleCurrencyAmount(Field(row, "buying_power"), currency);
        var equity = net.ValueKind == JsonValueKind.Null ? null : Amount(net, "amount");
        var balanceTime = Observed(row);

        using var positions = await ReadAsync($"accounts/{account.AccountId}/positions/all", ct, account.AccountId).ConfigureAwait(false);
        var response = positions.RootElement;
        if (OptionalText(response, "account_id") is { } id && id != account.AccountId)
            throw Invalid();
        var positionTime = Observed(response);
        var holdings = new List<BrokeragePositionSnapshotDto>();
        foreach (var holding in Items(Field(response, "results")))
        {
            var instrument = Field(holding, "instrument");
            if (Text(instrument, "kind") is not ("stock" or "etf")
                || Amount(holding, "granted_units") is not (null or 0m))
                throw Invalid();
            var unit = OptionalText(holding, "currency");
            if (unit is not null && Currency(unit) != currency)
                throw Invalid();

            // The position response reports a price and a cost basis per share. It does not
            // report a total market value or unrealized P&L. Neither is a provider observation.
            holdings.Add(Position(Identifier(Text(instrument, "id")), Text(instrument, "symbol"), "Equity",
                unit is null ? null : currency, Amount(holding, "units") ?? throw Invalid(),
                Amount(holding, "cost_basis"), Amount(holding, "price"), null, null));
        }

        var metadata = new Dictionary<string, string>
        {
            ["environment"] = SyncEnvironment,
            ["balancesAsOf"] = balanceTime.ToString("O", CultureInfo.InvariantCulture),
            ["positionsAsOf"] = positionTime.ToString("O", CultureInfo.InvariantCulture)
        };
        // The combined observation is no fresher than the older broker retrieval.
        return Snapshot(account with { Currency = currency, Metadata = metadata }, cash, equity, power, holdings,
            balanceTime < positionTime ? balanceTime : positionTime);
    }

    private DateTimeOffset Observed(JsonElement body)
    {
        var asOf = Text(Field(body, "data_freshness"), "as_of");
        if (!DateTimeOffset.TryParseExact(asOf, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var time)
            || (!asOf.EndsWith('Z') && (asOf.Length < 6 || asOf[^6] is not ('+' or '-')))
            || time == default || time > Now.AddMinutes(5))
            throw Invalid();
        return time;
    }

    private static decimal? SingleCurrencyAmount(JsonElement rows, string currency)
    {
        if (rows.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 1)
            throw Invalid();
        if (rows.GetArrayLength() == 0)
            return null;
        return Currency(Text(rows[0], "currency")) == currency ? Amount(rows[0], "amount") : throw Invalid();
    }
}
