using Meridian.Contracts.Treasury;
using NpgsqlTypes;

namespace Meridian.Storage.SecurityMaster;

/// <summary>Typed money market terms and current lifecycle status from the same database snapshot.</summary>
public interface IMoneyMarketFundProjectionReader
{
    Task<IReadOnlyList<MmfDetailDto>> ReadMoneyMarketFundRowsAsync(Guid? securityId, CancellationToken ct);
}

public sealed partial class PostgresSecurityMasterStore : IMoneyMarketFundProjectionReader
{
    public async Task<IReadOnlyList<MmfDetailDto>> ReadMoneyMarketFundRowsAsync(Guid? securityId, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"""
            select s.security_id, s.display_name, s.currency, m.fund_family, m.sweep_eligible,
                m.weighted_average_maturity_days, m.liquidity_fee_eligible,
                s.status, s.version, s.effective_from, s.effective_to
            from {Qualified("securities")} s
            join {Qualified("money_market_fund_projection")} m on m.security_id = s.security_id
            where s.asset_class = 'MoneyMarketFund' and (@id is null or s.security_id = @id)
                and (s.status <> 'Active' or s.version = m.version);
            """;
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)securityId ?? DBNull.Value);
        var rows = new List<MmfDetailDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3).Trim().ToUpperInvariant(),
                reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.GetBoolean(6),
                reader.GetString(7), reader.GetInt64(8), reader.GetFieldValue<DateTimeOffset>(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10)));
        }
        return rows;
    }
}
