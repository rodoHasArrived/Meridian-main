using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;

namespace Meridian.Reporting;

/// <summary>
/// The accounting facts shared by the persistence projection and the complete replay model.
/// The report validator has no dependency on a journal store or its record type.
/// </summary>
internal interface IRetainedLedgerPopulation
{
    LedgerAmountScopeDto Scope { get; }
    LedgerReportPackRequest Request { get; }
    ImmutableArray<IReadOnlyDictionary<string, string>> DatasetRows { get; }
    int JournalCount { get; }
    bool PlacesFillsByTradeDate { get; }
    (JournalEntry Entry, Guid PeriodId, long GlobalSequence, AccountingBasisKindDto AccountingBasis) GetJournal(int index);
}

/// <summary>Format-independent verification of a certified report's retained ledger population.</summary>
public static class ReportingRetainedLedgerPopulationValidation
{
    private const string EvidencePrefix = "ledger-population:";
    private const string RetainedCheckpointPrefix = "ledger-checkpoint-v2-";

    // Relief projections contain value tuples. Full replay must retain their fields.
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };

    // Persistence verifies the same facts without having to hydrate replay-only schedules.
    internal sealed record Journal(JournalEntry Entry, Guid PeriodId, long GlobalSequence, AccountingBasisKindDto AccountingBasis);
    internal sealed record ValidationPopulation(
        LedgerAmountScopeDto Scope,
        LedgerReportPackRequest Request,
        ImmutableArray<IReadOnlyDictionary<string, string>> DatasetRows,
        ImmutableArray<Journal> Journals) : IRetainedLedgerPopulation
    {
        public bool PlacesFillsByTradeDate { get; init; }
        public int JournalCount => Journals.Length;
        public (JournalEntry, Guid, long, AccountingBasisKindDto) GetJournal(int index)
        {
            var journal = Journals[index] ?? throw Invalid("A retained journal is missing.");
            return (journal.Entry, journal.PeriodId, journal.GlobalSequence, journal.AccountingBasis);
        }
    }

    /// <summary>
    /// Whether a journal belongs to a population certified through <paramref name="cutoffUtc"/>. Populations that
    /// place fills by trade date are cut off by accounting date; earlier ones by the time a journal occurred.
    /// </summary>
    internal static bool IsWithinCutoff(JournalEntry entry, DateTimeOffset cutoffUtc, bool placesFillsByTradeDate)
        => placesFillsByTradeDate
            ? JournalAccountingDate.For(entry) <= DateOnly.FromDateTime(cutoffUtc.UtcDateTime)
            : entry.Timestamp <= cutoffUtc;

    public static string BuildCheckpointId(string hash) => $"{RetainedCheckpointPrefix}{hash[..32]}";

    public static void Validate(ReportingAuthoritativeSourceCheckpoint source,
        ImmutableArray<IReadOnlyDictionary<string, string>> certifiedRows)
        => Read<ValidationPopulation>(source, certifiedRows, out _);

    internal static T? Read<T>(ReportingAuthoritativeSourceCheckpoint source,
        ImmutableArray<IReadOnlyDictionary<string, string>> certifiedRows, out string? certifiedRowsHash)
        where T : class, IRetainedLedgerPopulation
    {
        ArgumentNullException.ThrowIfNull(source);
        certifiedRowsHash = null;
        if (string.IsNullOrWhiteSpace(source.CheckpointId))
            throw Invalid("The authoritative source checkpoint identity is missing.");
        var markers = source.EvidenceIds.IsDefault ? [] : source.EvidenceIds
            .Where(id => id?.StartsWith(EvidencePrefix, StringComparison.Ordinal) == true).ToArray();
        if (source.LedgerPopulation is not { } population)
        {
            // Historic checkpoints did not claim to retain a complete journal population.
            if (markers.Length == 0 && !source.CheckpointId.StartsWith(RetainedCheckpointPrefix, StringComparison.Ordinal))
                return null;
            throw Invalid("A retained ledger population is missing from its certified evidence binding.");
        }
        if (string.IsNullOrWhiteSpace(population.PayloadJson)
            || !Sha256Digest.IsCanonical(population.ContentHashSha256)
            || !Sha256Digest.FixedEquals(population.ContentHashSha256, Sha256Digest.ComputeUtf8(population.PayloadJson))
            || population.SnapshotId != $"ledger-population-{population.ContentHashSha256[..32]}"
            || markers.Length != 1
            || markers[0] != $"{EvidencePrefix}{population.SnapshotId}:{population.ContentHashSha256}"
            || population.HighestGlobalSequence != source.HighestGlobalSequence
            || population.JournalEntryCount < 0 || population.LedgerLineCount < 0)
            throw Invalid("The retained ledger population digest, identity, counts, or evidence binding is invalid.");

        try
        {
            // Check the wire shape, including unknown nested properties and required fields
            // whose absence would otherwise deserialize as a valid default (e.g. Primary).
            using var document = JsonDocument.Parse(population.PayloadJson,
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            var journals = RequiredArray(root, "Journals");
            RequiredArray(root, "TaxLotReliefProjections");
            RequiredArray(root, "ReportAmounts");
            RequiredArray(root, "DatasetRows");
            var periodVersion = Required(root, "PeriodVersion").GetInt64();
            var snapshot = root.Deserialize<T>(JsonOptions)
                ?? throw Invalid("The retained ledger population is missing.");
            var scope = snapshot.Scope ?? throw Invalid("The retained ledger population scope is missing.");
            if (scope.TenantId != source.TenantId || scope.CompanyId != source.CompanyId
                || scope.FundProfileId != source.FundId || scope.LedgerBookId == Guid.Empty || scope.PeriodId == Guid.Empty
                || scope.LedgerBookId.ToString("D") != source.LedgerBookId
                || scope.PeriodId.ToString("D") != source.AccountingPeriodId)
                throw Invalid("The retained ledger population is outside the certified accounting scope.");
            var request = snapshot.Request ?? throw Invalid("The retained ledger population request is missing.");
            if (request.FundId != source.FundId || request.PeriodId != source.AccountingPeriodId
                || request.AsOf != source.CutoffUtc)
                throw Invalid("The retained ledger population request does not match its certified scope and cutoff.");
            var rows = snapshot.DatasetRows;
            if (!ReportingCertifiedManifestValidation.ValidRows(rows) || rows.Length != source.LedgerLineCount
                || !ReportingCertifiedManifestValidation.ValidRows(certifiedRows) || certifiedRows.Length != rows.Length)
                throw Invalid("The report dataset does not reproduce the retained ledger population rows.");

            if (journals.GetArrayLength() != population.JournalEntryCount || snapshot.JournalCount != population.JournalEntryCount)
                throw Invalid("Retained journal population counts do not match their certified declaration.");
            var sequences = new HashSet<long>();
            var journalIds = new HashSet<Guid>();
            var lineIds = new HashSet<Guid>();
            var lineCount = 0;
            long highestSequence = 0;
            var index = 0;
            foreach (var record in journals.EnumerateArray())
            {
                Required(record, "AccountingBasis");
                var (entry, periodId, sequence, basis) = snapshot.GetJournal(index++);
                if (entry is null)
                    throw Invalid("A retained journal is missing its entry.");
                if (sequence <= 0 || !sequences.Add(sequence) || periodId == Guid.Empty
                    || basis.ToString() != source.AccountingBasis || !journalIds.Add(entry.JournalEntryId)
                    || entry.JournalEntryId == Guid.Empty || !IsWithinCutoff(entry, source.CutoffUtc, snapshot.PlacesFillsByTradeDate) || !entry.IsBalanced)
                    throw Invalid("A retained journal has invalid accounting scope, sequence, identity, or balance.");
                foreach (var line in entry.Lines)
                {
                    if (line.EntryId == Guid.Empty || !lineIds.Add(line.EntryId)
                        || line.Dimensions?.FundId != source.FundId || line.Dimensions?.BookId != source.LedgerBookId
                        || line.Dimensions?.OrganizationId != source.OrganizationId)
                        throw Invalid("A retained journal line is ambiguous or outside the certified accounting scope.");
                }
                lineCount = checked(lineCount + entry.Lines.Count);
                highestSequence = Math.Max(highestSequence, sequence);
            }
            if (lineCount != population.LedgerLineCount
                || highestSequence != population.HighestGlobalSequence)
                throw Invalid("Retained journal population counts do not match their certified declaration.");
            var checkpoint = EncodeCheckpoint(source, scope.LedgerBookId, scope.PeriodId, periodVersion, rows);
            certifiedRowsHash = ReportingCertifiedManifestValidation.ComputeCertifiedRowsHash(certifiedRows);
            if (!Sha256Digest.FixedEquals(Sha256Digest.Compute(checkpoint.Rows.Span), certifiedRowsHash))
                throw Invalid("The report dataset does not reproduce the retained ledger population rows.");
            if (!Sha256Digest.FixedEquals(source.CheckpointHash, Sha256Digest.Compute(checkpoint.Payload.Span))
                || source.CheckpointId != BuildCheckpointId(source.CheckpointHash))
                throw Invalid("The retained population does not reproduce its certified source checkpoint digest.");
            return snapshot;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException
            or InvalidOperationException or FormatException or OverflowException or LedgerValidationException)
        {
            throw new InvalidDataException("The retained ledger population is malformed or cannot be verified.", exception);
        }
    }

    public static string ComputeCheckpointHash(ReportingAuthoritativeSourceCheckpoint source,
        Guid ledgerBookId, Guid periodId, long periodVersion,
        ImmutableArray<IReadOnlyDictionary<string, string>> rows)
    {
        return Sha256Digest.Compute(EncodeCheckpoint(source, ledgerBookId, periodId, periodVersion, rows).Payload.Span);
    }

    private static (ReadOnlyMemory<byte> Payload, ReadOnlyMemory<byte> Rows) EncodeCheckpoint(
        ReportingAuthoritativeSourceCheckpoint source, Guid ledgerBookId, Guid periodId, long periodVersion,
        ImmutableArray<IReadOnlyDictionary<string, string>> rows)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("sourceKind", source.SourceKind);
        writer.WriteString("tenantId", source.TenantId);
        writer.WriteString("organizationId", source.OrganizationId);
        writer.WriteString("companyId", source.CompanyId);
        writer.WriteString("fundId", source.FundId);
        writer.WriteString("ledgerBookId", ledgerBookId);
        writer.WriteString("accountingPeriodId", periodId);
        writer.WriteString("accountingBasis", source.AccountingBasis);
        writer.WriteString("asOfDate", source.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        writer.WriteString("cutoffUtc", source.CutoffUtc.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteNumber("periodVersion", periodVersion);
        writer.WriteNumber("highestGlobalSequence", source.HighestGlobalSequence);
        writer.WriteString("ledgerPopulationHash", source.LedgerPopulation!.ContentHashSha256);
        writer.WritePropertyName("rows");

        // The checkpoint embeds exactly the canonical dataset array. Hash this slice
        // directly instead of sorting and encoding the retained rows a second time.
        writer.Flush();
        var start = buffer.WrittenCount;
        ReportingCertifiedManifestValidation.WriteCertifiedRows(writer, rows);
        writer.Flush();
        var length = buffer.WrittenCount - start;
        writer.WriteEndObject();
        writer.Flush();
        return (buffer.WrittenMemory, buffer.WrittenMemory.Slice(start, length));
    }

    private static JsonElement Required(JsonElement element, string name)
    {
        RequireObject(element);
        return element.TryGetProperty(name, out var value) ? value
            : throw Invalid($"The retained ledger population is missing '{name}'.");
    }

    private static JsonElement RequiredArray(JsonElement element, string name)
    {
        var value = Required(element, name);
        RequireArray(value);
        return value;
    }

    private static void RequireObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid("The retained ledger population contains an invalid object.");
    }

    private static void RequireArray(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            throw Invalid("The retained ledger population contains an invalid array.");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
