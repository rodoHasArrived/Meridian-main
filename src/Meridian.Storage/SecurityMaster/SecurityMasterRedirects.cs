using System.Collections.Concurrent;
using Meridian.Contracts.SecurityMaster;
using Npgsql;

namespace Meridian.Storage.SecurityMaster;

/// <summary>A retired security and the survivor it was merged into (review C1).</summary>
public sealed record SecurityMasterRedirect(
    Guid RetiredSecurityId,
    Guid SurvivorSecurityId,
    DateTimeOffset MergedAt,
    string MergedBy,
    string Reason);

/// <summary>A single audited retirement edge, including its effective date.</summary>
public interface ISecurityMasterRedirectReader
{
    Task<SecurityMasterRedirect?> GetAsync(Guid retiredSecurityId, CancellationToken ct = default);
}

/// <summary>Durable survivorship redirects (migration 076).</summary>
public interface ISecurityMasterRedirectStore : ISecurityMasterRedirectReader
{
    /// <summary>Records a redirect; idempotent for the same pair, refused for a different survivor.</summary>
    Task AddAsync(SecurityMasterRedirect redirect, CancellationToken ct = default);

    /// <summary>The securities merged directly into <paramref name="survivorSecurityId"/>.</summary>
    Task<IReadOnlyList<SecurityMasterRedirect>> GetMergedIntoAsync(Guid survivorSecurityId, CancellationToken ct = default);

    /// <summary>Follows redirects from <paramref name="securityId"/>; returns it unchanged when none exists.</summary>
    async Task<Guid> ResolveSurvivorAsync(Guid securityId, CancellationToken ct = default)
    {
        var current = securityId;
        for (var depth = 0; depth < MaxRedirectDepth; depth++)
        {
            var redirect = await GetAsync(current, ct).ConfigureAwait(false);
            if (redirect is null)
                return current;
            current = redirect.SurvivorSecurityId;
        }

        throw new InvalidOperationException(
            $"Security '{securityId:D}' redirects through more than {MaxRedirectDepth} merges; the redirect chain must be repaired.");
    }

    /// <summary>Bound on followed merges so a malformed cycle cannot loop.</summary>
    const int MaxRedirectDepth = 8;
}

/// <summary>Process-local redirects for hosts without PostgreSQL.</summary>
public sealed class InMemorySecurityMasterRedirectStore : ISecurityMasterRedirectStore
{
    private readonly ConcurrentDictionary<Guid, SecurityMasterRedirect> _redirects = new();

    public Task AddAsync(SecurityMasterRedirect redirect, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(redirect);
        var stored = _redirects.GetOrAdd(redirect.RetiredSecurityId, redirect);
        if (stored.SurvivorSecurityId != redirect.SurvivorSecurityId)
        {
            throw new InvalidOperationException(
                $"Security '{redirect.RetiredSecurityId:D}' was already merged into '{stored.SurvivorSecurityId:D}'.");
        }

        return Task.CompletedTask;
    }

    public Task<SecurityMasterRedirect?> GetAsync(Guid retiredSecurityId, CancellationToken ct = default)
        => Task.FromResult(_redirects.TryGetValue(retiredSecurityId, out var redirect) ? redirect : null);

    public Task<IReadOnlyList<SecurityMasterRedirect>> GetMergedIntoAsync(Guid survivorSecurityId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityMasterRedirect>>(
            [.. _redirects.Values.Where(redirect => redirect.SurvivorSecurityId == survivorSecurityId)]);
}

/// <summary>PostgreSQL redirects (migration 076).</summary>
public sealed class PostgresSecurityMasterRedirectStore : ISecurityMasterRedirectStore
{
    private readonly SecurityMasterOptions _options;

    public PostgresSecurityMasterRedirectStore(SecurityMasterOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Lock both streams before reading either projection, including for opposing merges.</summary>
    public Task<T> ExecuteMergeAsync<T>(Guid retired, Guid survivor, Func<Task<T>> operation, CancellationToken ct)
        => PostgresSecurityMasterMutation.ExecuteCanonicalAsync(_options, retired, async () =>
        {
            await using (var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false))
            {
                foreach (var id in new[] { retired, survivor }.Order())
                    await PostgresSecurityMasterEventStore.LockStreamAsync(lease.Connection, lease.Transaction!, id, ct).ConfigureAwait(false);
            }
            return await operation().ConfigureAwait(false);
        }, ct);

    private string Table => $"{_options.Schema}.security_master_redirects";

    public async Task AddAsync(SecurityMasterRedirect redirect, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(redirect);
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = lease.Transaction;
        command.CommandText = $"""
            insert into {Table} (retired_security_id, survivor_security_id, merged_at, merged_by, reason)
            values (@retired, @survivor, @merged_at, @merged_by, @reason)
            on conflict (retired_security_id) do nothing
            returning survivor_security_id;
            """;
        command.Parameters.AddWithValue("retired", redirect.RetiredSecurityId);
        command.Parameters.AddWithValue("survivor", redirect.SurvivorSecurityId);
        command.Parameters.AddWithValue("merged_at", redirect.MergedAt.UtcDateTime);
        command.Parameters.AddWithValue("merged_by", redirect.MergedBy);
        command.Parameters.AddWithValue("reason", redirect.Reason);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid)
            return;

        command.CommandText = $"select survivor_security_id from {Table} where retired_security_id = @retired";
        var existing = (Guid?)await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (existing != redirect.SurvivorSecurityId)
        {
            throw new InvalidOperationException(
                $"Security '{redirect.RetiredSecurityId:D}' was already merged into '{existing:D}'.");
        }
    }

    public async Task<SecurityMasterRedirect?> GetAsync(Guid retiredSecurityId, CancellationToken ct = default)
        => (await ReadAsync("retired_security_id", retiredSecurityId, ct).ConfigureAwait(false)).SingleOrDefault();

    public Task<IReadOnlyList<SecurityMasterRedirect>> GetMergedIntoAsync(Guid survivorSecurityId, CancellationToken ct = default)
        => ReadAsync("survivor_security_id", survivorSecurityId, ct);

    private async Task<IReadOnlyList<SecurityMasterRedirect>> ReadAsync(string column, Guid securityId, CancellationToken ct)
    {
        await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_options, ct).ConfigureAwait(false);
        await using var command = lease.Connection.CreateCommand();
        command.Transaction = lease.Transaction;
        command.CommandText = $"""
            select retired_security_id, survivor_security_id, merged_at, merged_by, reason
            from {Table}
            where {column} = @security_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var redirects = new List<SecurityMasterRedirect>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            redirects.Add(new SecurityMasterRedirect(
                reader.GetGuid(0),
                reader.GetGuid(1),
                new DateTimeOffset(reader.GetDateTime(2), TimeSpan.Zero),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return redirects;
    }
}
