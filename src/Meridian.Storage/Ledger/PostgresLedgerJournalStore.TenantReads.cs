using Meridian.Contracts.Tenancy;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    // SEC-005 slice 4c-ii: the caller's tenant for the current ambient scope, or null (fail-open).
    private string? ResolveCallerTenant() => _tenantAccessor?.ResolveCallerTenant();

    // SEC-005 slice 4c-ii, tightened for W9-GOV-008 criterion 2: append the tenant predicate (and bind
    // its parameter) to a read command. Under the deployment-boundary posture a tenantless caller adds
    // nothing, so every row passes — identical behavior under one-company-per-deployment. Under the
    // fail-closed posture that caller is refused instead, and the clause itself no longer serves
    // unattributed rows. The column expression is table-qualified by the caller.
    private void ApplyTenantReadFilter(NpgsqlCommand command, string tenantColumnExpression, string? callerTenantId)
    {
        RejectUnscopedRead(callerTenantId, "ledger records");

        if (!TenantReadPredicate.ShouldFilter(callerTenantId))
        {
            return;
        }

        command.CommandText += TenantReadPredicate.FilterClause(tenantColumnExpression, _tenantScope.Mode);
        command.Parameters.AddWithValue(
            TenantReadPredicate.ParameterName,
            TenantReadPredicate.NormalizeParameter(callerTenantId!));
    }

    // A legacy stamp may disagree with the current book or fund. In strict
    // mode neither a stale stamp nor a known identifier confers authority.
    // Use an IN subquery so an unqualified outer ledger_book_id cannot
    // accidentally bind to the inner book. All expressions are store constants.
    private string RetainedBookOwnership(string bookIdExpression) => $"""
        {bookIdExpression} in (
            select owned_book.ledger_book_id
            from {Qualified("ledger_books")} owned_book
            join {Qualified("fund_profile_tenancy")} owner_fund
              on owner_fund.fund_profile_id = lower(trim(owned_book.fund_profile_id))
            where lower(trim(owned_book.tenant_id)) = lower(trim(@{TenantReadPredicate.ParameterName}))
              and lower(trim(owner_fund.tenant_id)) = lower(trim(@{TenantReadPredicate.ParameterName})))
        """;

    private void ApplyBookScopedReadFilter(NpgsqlCommand command, string? alias, string? callerTenantId)
    {
        var prefix = alias is null ? string.Empty : alias + ".";
        ApplyTenantReadFilter(command, prefix + "tenant_id", callerTenantId);
        if (_tenantScope.IsFailClosed)
            command.CommandText += " and " + RetainedBookOwnership(prefix + "ledger_book_id");
    }

    // SEC-005 slice 4c-ii: scope a journal-entry read (which has no period join in its main query) by
    // the tenant stamped on the entry's accounting period, via an EXISTS subquery.
    private void ApplyTenantPeriodReadFilter(NpgsqlCommand command, string periodIdColumnExpression, string? callerTenantId)
    {
        RejectUnscopedRead(callerTenantId, "ledger journal entries");
        if (_tenantScope.IsFailClosed)
        {
            command.CommandText += $" and exists (select 1 from {Qualified("accounting_periods")} tenant_period"
                + $" where tenant_period.period_id = {periodIdColumnExpression}";
            ApplyBookScopedReadFilter(command, "tenant_period", callerTenantId);
            command.CommandText += ")";
            return;
        }

        if (!TenantReadPredicate.ShouldFilter(callerTenantId))
        {
            return;
        }

        command.CommandText += TenantReadPredicate.PeriodExistsClause(
            Qualified("accounting_periods"), periodIdColumnExpression, _tenantScope.Mode);
        command.Parameters.AddWithValue(
            TenantReadPredicate.ParameterName,
            TenantReadPredicate.NormalizeParameter(callerTenantId!));
    }

    // Rejected, not emptied: an empty result set is indistinguishable from a genuinely empty ledger,
    // both to the caller and to whoever reads the support ticket it produces. A background job that
    // holds retained authority declares it through FundScopeTenantAuthority rather than being exempt.
    private void RejectUnscopedRead(string? callerTenantId, string readDescription)
    {
        if (TenantReadPredicate.ShouldRejectRead(callerTenantId, _tenantScope.Mode))
        {
            throw new TenantScopeRejectedException(readDescription);
        }
    }
}
