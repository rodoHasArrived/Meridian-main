using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Ledger;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;
using Parquet;
using Meridian.Storage.Columnar;
using Parquet.Schema;

namespace Meridian.Storage.Export;

/// <summary>
/// Exports one row per immutable journal line, retaining the full audit envelopes. Decimal amounts
/// are invariant decimal text in both formats so Parquet readers cannot truncate monetary precision.
/// Mapping changes only the external account column and never the source journal.
/// </summary>
public static class LedgerJournalExporter
{
    private static readonly string[] Columns =
    [
        "journal_entry_id", "entry_id", "timestamp", "description", "account_name", "external_account",
        "account_type", "symbol", "financial_account_id", "debit", "credit", "strategy_id", "order_id",
        "fill_id", "activity_type", "effective_date", "idempotency_key", "metadata_json", "dimensions_json",
        "currency_json", "posting_metadata_json", "line_memo", "chart_account_node_id", "account_code", "chart_revision"
    ];

    public static byte[] ExportCsv(
        IReadOnlyLedger ledger,
        IReadOnlyDictionary<string, string>? accountMapping = null,
        LedgerQuery? query = null,
        IReadOnlyDictionary<Guid, string>? postingMetadata = null)
    {
        var rows = BuildRows(ledger, accountMapping, query, postingMetadata);
        var result = new StringBuilder();
        result.Append(string.Join(',', Columns)).Append("\r\n");
        foreach (var row in rows)
            result.Append(string.Join(',', row.Select(SpreadsheetFormulaGuard.EscapeCsvCell))).Append("\r\n");
        return Encoding.UTF8.GetBytes(result.ToString());
    }

    public static async Task<byte[]> ExportParquetAsync(
        IReadOnlyLedger ledger,
        IReadOnlyDictionary<string, string>? accountMapping = null,
        LedgerQuery? query = null,
        CancellationToken ct = default,
        IReadOnlyDictionary<Guid, string>? postingMetadata = null)
    {
        ct.ThrowIfCancellationRequested();
        var rows = BuildRows(ledger, accountMapping, query, postingMetadata);
        var fields = Columns.Select(static name => new DataField<string>(name)).ToArray();
        using var output = new MemoryStream();
        await using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(fields), output, cancellationToken: ct).ConfigureAwait(false))
        {
            if (rows.Count > 0)
            {
                using var group = writer.CreateRowGroup();
                for (var column = 0; column < fields.Length; column++)
                {
                    ct.ThrowIfCancellationRequested();
                    var values = rows.Select(row => row[column]).ToArray();
                    await group.WriteColumnAsync(new ParquetDataColumn(fields[column], values), ct).ConfigureAwait(false);
                }
            }
        }
        return output.ToArray();
    }

    /// <summary>Preserves governed posting metadata (book, period, source event, rules and approval).</summary>
    public static byte[] ExportCsv(IReadOnlyList<LedgerJournalEntryRecord> records, IReadOnlyDictionary<string, string>? accountMapping = null, Guid? ledgerBookId = null)
    {
        var (ledger, metadata) = BuildPostedSnapshot(records, ledgerBookId);
        return ExportCsv(ledger, accountMapping, postingMetadata: metadata);
    }

    public static Task<byte[]> ExportParquetAsync(IReadOnlyList<LedgerJournalEntryRecord> records,
        IReadOnlyDictionary<string, string>? accountMapping = null, CancellationToken ct = default, Guid? ledgerBookId = null)
    {
        var (ledger, metadata) = BuildPostedSnapshot(records, ledgerBookId);
        return ExportParquetAsync(ledger, accountMapping, ct: ct, postingMetadata: metadata);
    }

    internal static string ComputeSourceSha256(IReadOnlyList<LedgerJournalEntryRecord> records)
    {
        // Hash original values, not formula-escaped CSV cells, which are deliberately not invertible.
        var source = JsonSerializer.SerializeToElement(records.ToArray(), LedgerJournalExportJsonContext.Default.LedgerJournalEntryRecordArray);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(source, writer);
        return Sha256Digest.Compute(stream.ToArray());

        static void WriteCanonical(JsonElement element, Utf8JsonWriter writer)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(property.Value, writer);
                }
                writer.WriteEndObject();
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(item, writer);
                writer.WriteEndArray();
            }
            else
                element.WriteTo(writer);
        }
    }

    private static (IReadOnlyLedger Ledger, IReadOnlyDictionary<Guid, string> Metadata) BuildPostedSnapshot(IReadOnlyList<LedgerJournalEntryRecord> records, Guid? ledgerBookId)
    {
        ArgumentNullException.ThrowIfNull(records);
        var ledger = new Meridian.Ledger.Ledger();
        var metadata = new Dictionary<Guid, string>();
        foreach (var record in records)
        {
            ledger.Post(record.Entry);
            metadata.Add(record.Entry.JournalEntryId, JsonSerializer.Serialize(
                LedgerJournalPostingExportMetadata.FromRecord(record, ledgerBookId),
                LedgerJournalExportJsonContext.Default.LedgerJournalPostingExportMetadata));
        }
        return (ledger, metadata);
    }

    private static List<string[]> BuildRows(
        IReadOnlyLedger ledger,
        IReadOnlyDictionary<string, string>? accountMapping,
        LedgerQuery? query,
        IReadOnlyDictionary<Guid, string>? postingMetadata)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var rows = new List<string[]>();
        foreach (var journal in ledger.GetJournalEntries(query ?? new LedgerQuery()))
        {
            var metadata = journal.Metadata;
            var metadataJson = JsonSerializer.Serialize(metadata, LedgerJournalExportJsonContext.Default.JournalEntryMetadata);
            foreach (var line in journal.Lines)
            {
                var chartAccount = line.ChartAccount ??
                    (ledger as Meridian.Ledger.Ledger)?.Policy?.Chart.GetPostingReference(line.Account);
                var externalAccount = line.Account.Name;
                if (accountMapping is not null &&
                    (!accountMapping.TryGetValue(line.Account.Name, out externalAccount) || string.IsNullOrWhiteSpace(externalAccount)))
                    throw new ArgumentException($"No external account mapping was supplied for '{line.Account.Name}'.", nameof(accountMapping));
                rows.Add(
                [
                    journal.JournalEntryId.ToString("D"), line.EntryId.ToString("D"),
                    journal.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    journal.Description, line.Account.Name, externalAccount!, line.Account.AccountType.ToString(),
                    line.Account.Symbol ?? metadata.Symbol ?? string.Empty,
                    line.Account.FinancialAccountId ?? metadata.FinancialAccountId ?? string.Empty,
                    line.Debit.ToString(CultureInfo.InvariantCulture), line.Credit.ToString(CultureInfo.InvariantCulture),
                    metadata.StrategyId ?? string.Empty, metadata.OrderId?.ToString("D") ?? string.Empty,
                    metadata.FillId?.ToString("D") ?? string.Empty, metadata.ActivityType ?? string.Empty,
                    metadata.EffectiveDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                    metadata.IdempotencyKey ?? string.Empty, metadataJson,
                    JsonSerializer.Serialize(line.Dimensions, LedgerJournalExportJsonContext.Default.LedgerLineDimensionSet),
                    JsonSerializer.Serialize(line.Currency, LedgerJournalExportJsonContext.Default.LedgerEntryCurrency),
                    postingMetadata?.GetValueOrDefault(journal.JournalEntryId) ?? "null",
                    line.Memo ?? string.Empty,
                    chartAccount?.NodeId ?? string.Empty,
                    chartAccount?.AccountCode ?? string.Empty,
                    chartAccount?.Revision ?? string.Empty
                ]);
            }
        }
        return rows;
    }
}
