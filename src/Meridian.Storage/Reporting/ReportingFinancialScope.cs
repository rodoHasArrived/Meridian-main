using Npgsql;

namespace Meridian.Storage.Reporting;

/// <summary>
/// Adds database-side defense in depth to the trusted repository predicates. Bind once per
/// operation in its transaction. A connection can return to the pool without a tenant binding.
/// </summary>
internal static class ReportingFinancialScope
{
    // If a restore omitted the policy, PostgreSQL would return an empty history even
    // for an exact series. Refuse that state for both readiness and the release decision.
    internal const string ImpactPolicyPresent = """
        exists (
            select 1
            from pg_catalog.pg_policy p
            join pg_catalog.pg_class c on c.oid = p.polrelid
            join pg_catalog.pg_namespace n on n.oid = c.relnamespace
            where n.nspname = @schema and c.relname = 'reporting_financial_impact_revisions'
              and c.relrowsecurity and c.relforcerowsecurity
              and p.polname = 'reporting_financial_impact_revisions_scope'
              and p.polcmd = '*' and p.polpermissive and p.polqual is not null
              and 0 = any(p.polroles)
        )
        """;

    internal static async ValueTask BindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string schema, string tenantId, string? companyId, string? seriesId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (string.IsNullOrWhiteSpace(companyId) == string.IsNullOrWhiteSpace(seriesId))
            throw new ArgumentException("A financial operation needs exactly one company or report series.");
        var guard = seriesId is null ? "true" : ImpactPolicyPresent;
        await using var scope = new NpgsqlCommand($"""
            select {guard},
                   set_config('meridian.reporting_tenant_id', @tenant, true),
                   set_config('meridian.reporting_company_id', @company, true),
                   set_config('meridian.reporting_series_id', @series, true)
            """, connection, transaction);
        if (seriesId is not null)
            scope.Parameters.AddWithValue("schema", schema);
        scope.Parameters.AddWithValue("tenant", tenantId);
        scope.Parameters.AddWithValue("company", companyId ?? string.Empty);
        scope.Parameters.AddWithValue("series", seriesId ?? string.Empty);
        if (await scope.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            throw new Meridian.Reporting.ReportingGovernanceException(
                "The financial impact register scope policy is unavailable. Verify the reporting schema before release.");
    }
}
