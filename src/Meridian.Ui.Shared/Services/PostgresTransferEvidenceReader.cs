using System.Data;
using Meridian.FSharp.Ledger;
using Npgsql;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Optional capability for a source that can seek a complete, revision-pinned
/// capital projection. Include the selected slice for the independent consistency
/// check. A missing page or a failed query must never be treated as an empty page.
/// </summary>
public interface IScopedTransferEvidenceReader
{
    Task<IReadOnlyList<AccountCapitalFlow>> ReadAsync(Guid[] authorized, Guid[] selected, string currency,
        DateOnly opening, DateOnly closing, CancellationToken ct);
}

/// <summary>
/// An adapter for normalized sources. The source owns the transaction and must
/// use it for the measured histories too. The relation contains one stable,
/// unique row_id per observation, including repeated transaction identities.
/// </summary>
public sealed class PostgresTransferEvidenceReader(
    NpgsqlTransaction snapshot, string schema, string tenant, string company) : IScopedTransferEvidenceReader
{
    // PostgreSQL character classes depend on the database locale. The matcher
    // treats every .NET whitespace-only currency as disputed evidence.
    private static readonly string WhiteSpace = new(Enumerable.Range(0, char.MaxValue + 1)
        .Select(i => (char)i).Where(char.IsWhiteSpace).ToArray());

    private const int PageSize = 512;
    private const int MaxQueries = 4096;

    public async Task<IReadOnlyList<AccountCapitalFlow>> ReadAsync(Guid[] authorized, Guid[] selected, string currency,
        DateOnly opening, DateOnly closing, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(company);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        if (snapshot.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable)
            || snapshot.Connection is not { } connection)
            throw new InvalidOperationException("Transfer discovery requires one consistent snapshot.");
        if (selected.Except(authorized).Any() || authorized.Contains(Guid.Empty))
            throw new UnauthorizedAccessException("The return includes an unauthorized account.");

        var table = new NpgsqlCommandBuilder().QuoteIdentifier(schema) + ".household_capital_flows";
        var rows = new Dictionary<long, AccountCapitalFlow>();
        var identities = new HashSet<(Guid, string)>();
        var journals = new HashSet<Guid>();
        var windows = new HashSet<(decimal, int)>();
        var pending = new Queue<AccountCapitalFlow>();
        var next = new List<AccountCapitalFlow>(PageSize);
        var remaining = MaxQueries;
        var first = true;
        do
        {
            ct.ThrowIfCancellationRequested();
            next.Clear();
            while (next.Count < PageSize && pending.TryDequeue(out var pendingRow))
                next.Add(pendingRow);
            var ids = next.Select(r => (r.AccountId, r.TransactionId)).Where(identities.Add).ToArray();
            var links = next.Select(r => r.TransferJournal.GetValueOrDefault())
                .Where(id => id != Guid.Empty && journals.Add(id)).ToArray();
            var dates = next.Where(TransferEvidenceIndex.Candidate)
                .Select(r => (Amount: Math.Abs(r.Amount), Day: r.Date.DayNumber)).Where(windows.Add).ToArray();
            if (!first && ids.Length + links.Length + dates.Length == 0)
                continue;

            // The subject predicate applies to every search, including identity
            // and journal probes which deliberately have no amount or date bound.
            await using var command = new NpgsqlCommand($"""
                with scoped as not materialized (
                    select * from {table}
                    where tenant_id = @tenant and company_id = @company and account_id = any(@authorized)
                        and (@after is null or row_id > @after)
                ), hits as (
                    select row_id from scoped
                    where account_id = any(@selected) and posted > @opening and posted <= @closing
                    union
                    select f.row_id from scoped f join unnest(@owners, @ids) as i(owner, id)
                        on f.account_id = i.owner and f.transaction_id = i.id
                    union
                    select row_id from scoped where transfer_journal = any(@links)
                    union
                    select f.row_id from scoped f join unnest(@amounts, @starts, @ends) as w(value, lo, hi)
                        on abs(f.amount) = w.value and f.posted between w.lo and w.hi
                    where (f.is_transfer or f.unconfirmed)
                        and (f.transfer_journal is null or f.transfer_journal = @emptyJournal)
                        and (f.currency = @currency or f.currency is null or btrim(f.currency, @whiteSpace) = '')
                )
                select row_id, account_id, transaction_id, posted, amount, currency, is_transfer,
                       unconfirmed, transfer_journal, counterparty, economic_id, revision, other_economic_id, other_revision
                  from scoped join (select row_id from hits order by row_id limit @limit) page using (row_id)
                 order by row_id
                """, connection, snapshot);
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("company", company);
            command.Parameters.AddWithValue("authorized", authorized);
            command.Parameters.AddWithValue("selected", first ? selected : Array.Empty<Guid>());
            command.Parameters.AddWithValue("opening", opening);
            command.Parameters.AddWithValue("closing", closing);
            command.Parameters.AddWithValue("owners", ids.Select(i => i.AccountId).ToArray());
            command.Parameters.AddWithValue("ids", ids.Select(i => i.TransactionId).ToArray());
            command.Parameters.AddWithValue("links", links);
            command.Parameters.AddWithValue("emptyJournal", Guid.Empty);
            command.Parameters.AddWithValue("currency", currency);
            command.Parameters.AddWithValue("whiteSpace", WhiteSpace);
            command.Parameters.AddWithValue("amounts", dates.Select(d => d.Amount).ToArray());
            command.Parameters.AddWithValue("starts", dates.Select(d => DateOnly.FromDayNumber(Math.Max(0, d.Day - TransferMatching.WindowDays))).ToArray());
            command.Parameters.AddWithValue("ends", dates.Select(d => DateOnly.FromDayNumber(Math.Min(DateOnly.MaxValue.DayNumber, d.Day + TransferMatching.WindowDays))).ToArray());
            command.Parameters.AddWithValue("limit", PageSize);
            var cursor = command.Parameters.AddWithValue("after", NpgsqlTypes.NpgsqlDbType.Bigint, DBNull.Value);
            long? last = null;
            while (true)
            {
                if (remaining-- == 0)
                    throw new InvalidDataException("Transfer discovery exceeded its page budget.");
                cursor.Value = (object?)last ?? DBNull.Value;
                var count = 0;
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(0);
                    var row = new AccountCapitalFlow(reader.GetGuid(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3),
                        reader.GetDecimal(4), reader.GetBoolean(6))
                    {
                        Currency = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                        TransferUnconfirmed = reader.GetBoolean(7),
                        TransferJournal = reader.IsDBNull(8) ? null : reader.GetGuid(8),
                        Counterparty = reader.IsDBNull(9) ? null : reader.GetGuid(9),
                        EconomicId = reader.IsDBNull(10) ? null : reader.GetString(10),
                        Revision = reader.IsDBNull(11) ? null : reader.GetString(11),
                        OtherEconomicId = reader.IsDBNull(12) ? null : reader.GetString(12),
                        OtherRevision = reader.IsDBNull(13) ? null : reader.GetString(13)
                    };
                    if (id <= last || (rows.TryGetValue(id, out var prior) && prior != row))
                        throw new InvalidDataException("Transfer evidence has conflicting row identities.");
                    if (rows.TryAdd(id, row))
                        pending.Enqueue(row);
                    last = id;
                    count++;
                }
                if (count < PageSize)
                    break;
            }
            first = false;
        } while (pending.Count > 0);
        return [.. rows.Values];
    }
}
