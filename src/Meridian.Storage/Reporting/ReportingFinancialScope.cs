using Npgsql;

namespace Meridian.Storage.Reporting;

/// <summary>
/// Adds database-side defense in depth to the trusted repository predicates. Bind once per
/// operation in its transaction. A connection can return to the pool without a tenant binding.
/// </summary>
internal static class ReportingFinancialScope
{
    internal static async ValueTask BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string tenantId, string? companyId, string? seriesId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (string.IsNullOrWhiteSpace(companyId) == string.IsNullOrWhiteSpace(seriesId))
            throw new ArgumentException("A financial operation needs exactly one company or report series.");
        await using var scope = new NpgsqlCommand("""
            select set_config('meridian.reporting_tenant_id', @tenant, true),
                   set_config('meridian.reporting_company_id', @company, true),
                   set_config('meridian.reporting_series_id', @series, true)
            """, connection, transaction);
        scope.Parameters.AddWithValue("tenant", tenantId);
        scope.Parameters.AddWithValue("company", companyId ?? string.Empty);
        scope.Parameters.AddWithValue("series", seriesId ?? string.Empty);
        await scope.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
