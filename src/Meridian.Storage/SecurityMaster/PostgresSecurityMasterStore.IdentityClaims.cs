using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>Optional interval checks and transaction-level serialization for governed identity writes.</summary>
public interface ISecurityIdentityClaimGuard
{
    Task<IReadOnlyList<SecurityIdentityClaim>> FindOverlappingClaimsAsync(SecurityIdentifierKind kind, string value,
        string? provider, DateTimeOffset from, DateTimeOffset? until, CancellationToken ct);
    Task LockIdentityClaimsAsync(Guid securityId, IReadOnlyList<SecurityIdentifierDto> identifiers, CancellationToken ct);
}

public sealed partial class PostgresSecurityMasterStore : ISecurityIdentityClaimGuard
{
    /// <summary>Hold the parent lock used by standalone alias writers before reading the aliases to restore.</summary>
    public async Task<SecurityProjectionRecord?> LockIdentityProjectionAsync(Guid securityId, CancellationToken ct)
    {
        if (!PostgresSecurityMasterMutation.IsActiveFor(_options, securityId))
            throw new InvalidOperationException("A projection lock requires the canonical write transaction.");
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = $"select security_id from {Qualified("securities")} where security_id = @id for update;";
        command.Parameters.AddWithValue("id", securityId);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
            return null;
        return await GetProjectionCoreAsync(lease.Connection, securityId, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SecurityIdentityClaim>> FindOverlappingClaimsAsync(SecurityIdentifierKind kind, string value,
        string? provider, DateTimeOffset from, DateTimeOffset? until, CancellationToken ct)
    {
        if (until <= from)
            throw new ArgumentException("An identifier's validity interval must have positive duration.", nameof(until));
        return LoadIdentityClaimsAsync(kind, value, provider, from, until ?? DateTimeOffset.MaxValue,
            false, ct, throughExclusive: until.HasValue);
    }

    public async Task LockIdentityClaimsAsync(Guid securityId, IReadOnlyList<SecurityIdentifierDto> identifiers, CancellationToken ct)
    {
        if (!PostgresSecurityMasterMutation.IsActiveFor(_options, securityId))
            throw new InvalidOperationException("Identity reservations require the canonical write transaction.");

        var keys = identifiers.Where(id => !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(id.Kind))
            .Select(id =>
            {
                var scope = SecurityIdentifierNormalizer.IsProviderScoped(id.Kind)
                    ? SecurityIdentifierNormalizer.NormalizeProvider(id.Provider) : string.Empty;
                var value = SecurityIdentifierNormalizer.NormalizeValue(id.Kind, id.Value);
                return $"security-identity/{id.Kind}/{scope.Length}/{scope}/{value}";
            }).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0)
            return;

        // The per-stream fence alone cannot protect two different securities. Lock every
        // normalized namespace in one order before a separate READ COMMITTED ownership check.
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.CommandText = """
            select pg_advisory_xact_lock(claim_key)
            from (select distinct hashtextextended(key, 0) as claim_key from unnest(@keys) as keys(key)
                  order by claim_key) ordered;
            """;
        command.Parameters.AddWithValue("keys", keys);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
