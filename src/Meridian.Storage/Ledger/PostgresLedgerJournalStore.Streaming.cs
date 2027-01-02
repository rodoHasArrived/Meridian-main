using System.Runtime.CompilerServices;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerJournalStreamReader
{
    /// <inheritdoc />
    public IAsyncEnumerable<LedgerJournalEntryRecord> StreamAsync(
        LedgerJournalEntryQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var caller = ResolveCallerTenant();
        RejectUnscopedRead(caller, "ledger journal entries");
        return StreamQueryAsync(query, caller, ct);
    }

    private async IAsyncEnumerable<LedgerJournalEntryRecord> StreamQueryAsync(
        LedgerJournalEntryQuery query, string? caller, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckStreamCaller(caller);
        var lineDimensionsJson = ValidateJournalQuery(query);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        CheckStreamCaller(caller);
        await foreach (var record in ReadMatchingJournalsAsync(connection, null, query, lineDimensionsJson,
                           caller, ct).ConfigureAwait(false))
        {
            // A consumer can resume the same enumerator under a different ambient scope.
            CheckStreamCaller(caller);
            yield return record;
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<LedgerJournalEntryRecord> StreamByAggregateAsync(
        Guid aggregateId, Guid? sourceEventId = null, CancellationToken ct = default)
    {
        var caller = ResolveCallerTenant();
        RejectUnscopedRead(caller, "ledger journal entries");
        return StreamAggregateAsync(aggregateId, sourceEventId, caller, ct);
    }

    private async IAsyncEnumerable<LedgerJournalEntryRecord> StreamAggregateAsync(
        Guid aggregateId, Guid? sourceEventId, string? caller, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckStreamCaller(caller);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = CreateJournalEntryReadCommand(connection);
        CheckStreamCaller(caller);
        BindAggregateRead(command, aggregateId, sourceEventId, caller);
        await foreach (var record in StreamJournalEntriesAsync(command, ct).ConfigureAwait(false))
        {
            CheckStreamCaller(caller);
            yield return record;
        }
    }

    private void BindAggregateRead(NpgsqlCommand command, Guid aggregateId, Guid? sourceEventId, string? caller)
    {
        // Do not introduce QueryAsync's unconditional period join. A retained
        // posting in a legacy database can predate its accounting period.
        command.CommandText += " where je.aggregate_id = @aggregate_id";
        command.Parameters.AddWithValue("aggregate_id", aggregateId);
        if (sourceEventId.HasValue)
        {
            command.CommandText += " and je.source_event_id = @source_event_id";
            command.Parameters.AddWithValue("source_event_id", sourceEventId.Value);
        }
        ApplyTenantPeriodReadFilter(command, "je.period_id", caller);
        command.CommandText += " order by je.occurred_at, je.global_sequence, jl.line_no;";
    }

    private void CheckStreamCaller(string? caller)
    {
        if (!string.Equals(caller?.Trim(), ResolveCallerTenant()?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new TenantScopeRejectedException("ledger journal stream after scope change");
    }

    private static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadJournalEntriesAsync(
        NpgsqlCommand command, CancellationToken ct)
    {
        var results = new List<LedgerJournalEntryRecord>();
        await foreach (var record in StreamJournalEntriesAsync(command, ct).ConfigureAwait(false))
            results.Add(record);
        return results;
    }

    private static async IAsyncEnumerable<LedgerJournalEntryRecord> StreamJournalEntriesAsync(
        NpgsqlCommand command, [EnumeratorCancellation] CancellationToken ct)
    {
        JournalEntryBuilder? current = null;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var journalEntryId = reader.GetGuid(1);
            if (current is null || current.JournalEntryId != journalEntryId)
            {
                if (current is not null)
                {
                    yield return current.Build();
                    ct.ThrowIfCancellationRequested();
                }

                current = new JournalEntryBuilder(
                    GlobalSequence: reader.GetInt64(0),
                    JournalEntryId: journalEntryId,
                    AggregateId: reader.GetGuid(2),
                    PeriodId: reader.GetGuid(3),
                    CommandId: reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    CorrelationId: reader.IsDBNull(5) ? null : reader.GetGuid(5),
                    AccountingBasis: Enum.Parse<AccountingBasisKindDto>(reader.GetString(6), ignoreCase: true),
                    AccountingPolicyId: reader.GetString(7),
                    AccountingPolicyVersion: reader.GetString(8),
                    RuleId: reader.IsDBNull(9) ? null : reader.GetString(9),
                    RuleVersion: reader.IsDBNull(10) ? null : reader.GetString(10),
                    SourceEventId: reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    SourceJournalEntryId: reader.IsDBNull(12) ? null : reader.GetGuid(12),
                    PostingKind: Enum.Parse<LedgerPostingKindDto>(reader.GetString(13), ignoreCase: true),
                    AdjustmentApproval: reader.IsDBNull(14) ? null : DeserializeAdjustmentApproval(reader.GetString(14)),
                    Timestamp: ReadUtcDateTimeOffset(reader, 15),
                    Description: reader.GetString(16),
                    Metadata: DeserializeMetadata(reader.GetString(17)),
                    CreatedAt: ReadUtcDateTimeOffset(reader, 18));
            }

            var accountType = Enum.Parse<LedgerAccountType>(reader.GetString(21), ignoreCase: true);
            var account = new LedgerAccount(
                reader.GetString(20),
                accountType,
                reader.IsDBNull(22) ? null : reader.GetString(22),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.IsDBNull(36) ? null : reader.GetGuid(36));
            current.Lines.Add(new LedgerEntry(
                reader.GetGuid(19),
                journalEntryId,
                ReadUtcDateTimeOffset(reader, 27),
                account,
                reader.ReadLedgerDecimal(24),
                reader.ReadLedgerDecimal(25),
                reader.GetString(26),
                reader.IsDBNull(28) ? null : DeserializeLineDimensions(reader.GetString(28)),
                ReadLegCurrency(reader, 29, 30, 31, 32, 33))
            {
                Memo = reader.IsDBNull(34) ? null : reader.GetString(34),
                ChartAccount = reader.IsDBNull(35) ? null : DeserializeChartAccount(reader.GetString(35))
            });
        }

        ct.ThrowIfCancellationRequested();
        if (current is not null)
            yield return current.Build();
    }
}
