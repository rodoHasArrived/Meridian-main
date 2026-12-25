using System.Globalization;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerTaxLotRecord>> ListTaxLotStatesAsOfAsync(
        Guid ledgerBookId, IReadOnlyList<Guid> taxLotRecordIds, DateOnly effectiveDate, CancellationToken ct = default)
    {
        RequireWriteTenant();
        if (taxLotRecordIds.Count == 0)
            return [];
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await EnsureBookWriteAuthorityAsync(connection, null, ledgerBookId, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select m.tax_lot_record_id, j.metadata ->> 'effectiveDate',
                   m.lot_snapshot_before::text, m.lot_snapshot_after::text
            from {Qualified("tax_lot_mutations")} m
            join {Qualified("tax_lots")} l on l.tax_lot_record_id = m.tax_lot_record_id
            left join {Qualified("journal_entries")} j on j.journal_entry_id = m.journal_entry_id
            where l.ledger_book_id = @book and m.tax_lot_record_id = any(@lots)
            order by m.tax_lot_record_id, m.result_version;
            """;
        command.Parameters.AddWithValue("book", ledgerBookId);
        command.Parameters.AddWithValue("lots", taxLotRecordIds.ToArray());

        var rows = new List<(Guid LotId, DateOnly? Date, string? Before, string After)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            DateOnly? date = !reader.IsDBNull(1) && DateOnly.TryParseExact(reader.GetString(1), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            rows.Add((reader.GetGuid(0), date, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
        }

        var states = new List<LedgerTaxLotRecord>();
        foreach (var history in rows.GroupBy(static row => row.LotId))
        {
            var versions = history.ToArray();
            // A back-dated change was applied on top of a later-dated one, so no snapshot holds the
            // state between them. Such a lot, or one with an undated change, is left out.
            var applied = versions.TakeWhile(version => version.Date <= effectiveDate).Count();
            if (versions.Skip(applied).Any(version => version.Date is null || version.Date <= effectiveDate))
                continue;
            var snapshot = applied > 0 ? versions[applied - 1].After : versions[0].Before;
            if (snapshot is not null)
                states.Add(DeserializeTaxLotSnapshot(snapshot));
        }

        return states;
    }
}
