namespace Meridian.Storage.Query;

public sealed partial class DuckDbQueryService
{
    // Keep the complete SELECT in the execution record. Only the synthetic input CTEs
    // need replacing. No user input is interpolated into session initialization.
    private static readonly string RecipeCatalogSql = $"""
        CREATE VIEW meridian_recipes AS SELECT * FROM (VALUES
            ('unit_cost', 'Unit cost, six places', {Quote(UnitCostSql)}),
            ('average_price', 'Simple trade average, eight places', {Quote(AdmittedTradesSql + AverageSql)}),
            ('vwap', 'Volume-weighted price (VWAP), six places', {Quote(AdmittedTradesSql + VwapSql)})
        ) AS recipes(recipe, policy, example_sql)
        """;

    private const string UnitCostSql = """
        WITH inputs(amount, units, currency, unit) AS (
            VALUES (10.00, 3, 'USD', 'share')
        ), checked AS (
            SELECT *, TRY_CAST(amount AS DECIMAL(30,8)) AS a, TRY_CAST(units AS DECIMAL(18,0)) AS n
            FROM inputs
        )
        SELECT min(currency) AS currency, min(unit) AS unit,
            CASE WHEN count(*) <> 1 OR count(*) FILTER (WHERE
                regexp_full_match(currency, '[A-Z]{3}') AND unit = 'share'
                AND (typeof(amount) LIKE 'DECIMAL(%' OR typeof(amount) IN ('INTEGER','BIGINT'))
                AND (typeof(units) LIKE 'DECIMAL(%' OR typeof(units) IN ('INTEGER','BIGINT'))
                AND a = amount AND n = units AND n > 0) <> 1
            THEN error('Expected one exact amount, currency and positive whole share count')
            ELSE decimal_division(min(a), nullif(min(n), 0), 6) END AS unit_cost
        FROM checked
        """;

    private const string AdmittedTradesSql = """
        WITH expected(total) AS (VALUES (2)),
        trades(trade_id, symbol, event_type, currency, unit, basis, price, quantity) AS (
            VALUES ('T1','ABC','Trade','USD','share','Raw',99.99,100),
                   ('T2','ABC','Trade','USD','share','Raw',100.01,300)
        ), checked AS (
            SELECT *, TRY_CAST(price AS DECIMAL(18,8)) AS p, TRY_CAST(quantity AS DECIMAL(12,0)) AS q
            FROM trades
        ), population AS (
            SELECT min(symbol) AS symbol, min(currency) AS currency, count(*) AS observations,
                count(*) > 0 AND count(*) IS NOT DISTINCT FROM (SELECT total FROM expected)
                AND count(DISTINCT trade_id) = count(*)
                AND count(DISTINCT symbol) = 1 AND count(DISTINCT currency) = 1
                AND count(*) FILTER (WHERE
                    length(trim(trade_id)) > 0 AND length(trim(symbol)) > 0
                    AND event_type = 'Trade' AND regexp_full_match(currency, '[A-Z]{3}')
                    AND unit = 'share' AND basis = 'Raw'
                    AND (typeof(price) LIKE 'DECIMAL(%' OR typeof(price) IN ('INTEGER','BIGINT'))
                    AND (typeof(quantity) LIKE 'DECIMAL(%' OR typeof(quantity) IN ('INTEGER','BIGINT'))
                    AND p = price AND p > 0 AND q = quantity AND q > 0) = count(*) AS admitted,
                decimal_average(p) AS mean_price, sum(p * q) AS consideration, sum(q) AS volume
            FROM checked
        )
        SELECT symbol, currency, observations,
            CASE WHEN NOT admitted THEN error('Incomplete, mixed or inexact trade population')
        """;

    private const string AverageSql = """

            ELSE mean_price END AS average_price
        FROM population
        """;

    private const string VwapSql = """

            ELSE decimal_division(consideration::DECIMAL(38,8), volume::DECIMAL(18,0), 6) END AS vwap
        FROM population
        """;
}
