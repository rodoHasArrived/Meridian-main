using System.Globalization;
using System.Text.Json;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>
/// A small reusable USD purchase world. The broker's order, position and cash describe the same
/// cumulative execution. This is fixture serialization, not an alternative execution engine.
/// Tests state their expected quantities and cash independently of these derived payloads.
/// </summary>
internal sealed record SyntheticBrokerageWorld(
    string Symbol = "ZZSYN1", string AccountId = "SYNTHETIC-ACCOUNT-01",
    string ClientOrderId = "synthetic-client-001", string BrokerOrderId = "synthetic-broker-001",
    decimal InitialCash = 1_000m, decimal RequestedQuantity = 10m,
    decimal FilledQuantity = 4m, decimal FillPrice = 100m)
{
    public static DateTimeOffset ObservedAt { get; } = new(2026, 3, 2, 15, 30, 0, TimeSpan.Zero);

    public string AccountJson(bool afterFill = false)
    {
        Validate();
        var cost = afterFill ? FilledQuantity * FillPrice : 0m;
        return JsonSerializer.Serialize(new
        {
            account_number = AccountId,
            status = "active",
            currency = "USD",
            cash = Number(InitialCash - cost),
            equity = Number(InitialCash),
            buying_power = Number(InitialCash - cost),
            multiplier = "1",
            long_market_value = Number(cost),
            short_market_value = "0",
            trading_blocked = false,
            transfers_blocked = false,
            account_blocked = false,
            shorting_enabled = false
        });
    }

    public string OrderJson(string status = "partially_filled", string? clientOrderId = null)
    {
        Validate();
        var filled = status == "accepted" ? 0m : FilledQuantity;
        return JsonSerializer.Serialize(new
        {
            id = BrokerOrderId,
            client_order_id = clientOrderId ?? ClientOrderId,
            symbol = Symbol,
            side = "buy",
            type = "limit",
            qty = Number(RequestedQuantity),
            filled_qty = Number(filled),
            filled_avg_price = filled == 0m ? null : Number(FillPrice),
            limit_price = Number(FillPrice),
            status,
            created_at = ObservedAt,
            updated_at = ObservedAt,
            filled_at = status == "filled" ? ObservedAt : (DateTimeOffset?)null
        });
    }

    public string PositionsJson()
    {
        Validate();
        return JsonSerializer.Serialize(new[] { new
        {
            symbol = Symbol, qty = Number(FilledQuantity), avg_entry_price = Number(FillPrice),
            current_price = Number(FillPrice), market_value = Number(FilledQuantity * FillPrice),
            unrealized_pl = "0", asset_class = "us_equity"
        } });
    }

    public void Validate()
    {
        if (InitialCash < 0m || RequestedQuantity <= 0m || FilledQuantity < 0m
            || FilledQuantity > RequestedQuantity || FillPrice <= 0m
            || FilledQuantity * FillPrice > InitialCash)
            throw new ArgumentException("Synthetic cash-account purchase terms are inconsistent.");
    }

    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
