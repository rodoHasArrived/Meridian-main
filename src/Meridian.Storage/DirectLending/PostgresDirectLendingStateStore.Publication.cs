using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Tenancy;
using Npgsql;

namespace Meridian.Storage.DirectLending;

public sealed partial class PostgresDirectLendingStateStore
{
    private async Task EnqueueAssetPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid loanId, string kind, Guid runId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            insert into {Qualified("outbox_message")}
                (outbox_message_id, topic, message_key, payload, headers, occurred_at, visible_after, error_count)
            values (@id, 'direct-lending.asset-operations.requested', @key, cast(@payload as jsonb),
                    cast(@headers as jsonb), now(), now(), 0)
            on conflict (topic, message_key) do nothing;
            """;
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("key", $"{loanId:N}/{kind}/{runId:N}");
        command.Parameters.AddWithValue("headers", RetainTenant(null));
        command.Parameters.AddWithValue("payload", JsonSerializer.Serialize(new
        {
            loanId,
            sourceEventId = runId,
            commandId = runId,
            sourceSystem = "meridian.direct-lending"
        }));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the committing caller's tenant to an outbox message's headers, so the worker can act for that
    /// tenant and no other. The tenant comes only from the server-side accessor; a message committed
    /// without one carries none until a later command with a tenant asks for the same loan-wide work.
    /// </summary>
    private string RetainTenant(string? headersJson)
    {
        var headers = (string.IsNullOrWhiteSpace(headersJson) ? null : JsonNode.Parse(headersJson)) as JsonObject ?? new JsonObject();
        headers.Remove(DirectLendingOutboxMessage.TenantHeader);
        var tenant = _tenantAccessor?.ResolveCallerTenant();
        if (TenantReadPredicate.IsResolvedTenant(tenant))
            headers[DirectLendingOutboxMessage.TenantHeader] = tenant!.Trim();
        return headers.Count == 0 ? "null" : headers.ToJsonString();
    }

    public async Task<long> CountPendingOutboxMessagesWithoutTenantAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select count(*) from {Qualified("outbox_message")} where processed_at is null and headers ->> 'tenantId' is null;";
        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
    }
}
