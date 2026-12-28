using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>
/// The operator signs in to Client Portal on this machine. Only the account assigned to
/// this connection is disclosed. The TWS session and brokerage session endpoints are separate.
/// </summary>
public sealed class ClientPortalSnapshotReader(HttpClient client, string anchor, TimeProvider? clock = null)
    : BrokerageSnapshotReader(client, ApiEndpointDefaults.IbClientPortalBaseUrl + "/v1/api/",
        "ibkr-web", "Interactive Brokers Client Portal", "gateway", anchor, null, clock)
{
    private protected override async Task<IReadOnlyList<BrokerageExternalAccountDto>> ReadAccountsAsync(CancellationToken ct)
    {
        using var accounts = await ReadAsync("portfolio/accounts", ct).ConfigureAwait(false);
        var matches = new List<BrokerageExternalAccountDto>();
        foreach (var row in Items(accounts.RootElement))
        {
            var id = Text(row, "accountId");
            if (id != Anchor)
                continue;
            if (OptionalText(row, "id") is { } other && other != id)
                throw Invalid();
            // Gateway sessions can expose demonstration and paper accounts alongside investment accounts.
            var kind = Text(row, "type");
            if (kind is not ("INDIVIDUAL" or "IRA" or "TRUST" or "COMPANY" or "UTMA")
                || id.StartsWith("DU", StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            matches.Add(Account(id, Currency(Text(row, "currency")), label: OptionalText(row, "displayName"),
                metadata: new() { ["accountType"] = kind }));
        }
        return matches;
    }

    private protected override async Task<BrokeragePortfolioSnapshotDto> ReadPortfolioAsync(
        BrokerageExternalAccountDto account, CancellationToken ct)
    {
        // This unpaginated endpoint requires /portfolio/accounts first. The base reader has
        // already matched this account there. Recheck the gateway identity on the final ledger.
        using var positions = await ReadAsync($"portfolio2/{account.AccountId}/positions", ct, account.AccountId).ConfigureAwait(false);
        var holdings = new List<BrokeragePositionSnapshotDto>();
        var observed = Now;
        foreach (var row in Items(positions.RootElement))
        {
            if (OptionalText(row, "accountId") is { } accountId && accountId != account.AccountId)
                throw Invalid();
            observed = EarliestObservation(row, observed);
            var conid = Field(row, "conid");
            if (conid.ValueKind != JsonValueKind.Number || !conid.TryGetInt64(out var id) || id <= 0
                || Text(row, "assetClass") != "STK" || OptionalText(row, "secType") is not (null or "STK")
                || Currency(Text(row, "currency")) != account.Currency)
                throw Invalid();
            holdings.Add(Position(id.ToString(CultureInfo.InvariantCulture), Text(row, "description"), "Equity",
                account.Currency, Amount(row, "position") ?? throw Invalid(), Amount(row, "avgPrice"),
                Amount(row, "marketPrice"), Amount(row, "marketValue"), Amount(row, "unrealizedPnl")));
        }

        using var ledger = await ReadAsync($"portfolio/{account.AccountId}/ledger", ct, account.AccountId).ConfigureAwait(false);
        var summary = Field(ledger.RootElement, "BASE");
        if (Text(summary, "acctcode") != account.AccountId || Text(summary, "currency") != "BASE")
            throw Invalid();

        observed = EarliestObservation(summary, observed);

        // BASE already consolidates currency subledgers. Adding any of them again would double count.
        return Snapshot(account, Amount(summary, "cashbalance"), Amount(summary, "netliquidationvalue"),
            power: null, holdings, observed);
    }

    // A new ledger read must not refresh older holdings. With no provider time use the local read time.
    private DateTimeOffset EarliestObservation(JsonElement row, DateTimeOffset earliest)
    {
        var timestamp = Field(row, "timestamp");
        if (timestamp.ValueKind == JsonValueKind.Undefined)
            return earliest;
        if (timestamp.ValueKind != JsonValueKind.Number || !timestamp.TryGetInt64(out var seconds)
            || seconds <= 0 || seconds > Now.AddMinutes(5).ToUnixTimeSeconds())
            throw Invalid();
        var reported = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return reported < earliest ? reported : earliest;
    }
}
