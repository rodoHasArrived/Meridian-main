using Meridian.Contracts.Ledger;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Diagnostics;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;
using Meridian.Domain.Reconciliation;
using Meridian.Core.IO;

namespace Meridian.DataIntegration.Reconciliation;

internal sealed record BrokerStatementFileSnapshot(string Path, byte[] Content, string Sha256);

internal sealed record BrokerStatementSourceSnapshots(
    BrokerStatementFileSnapshot Source,
    BrokerStatementFileSnapshot ParseArtifact);

internal static class BrokerStatementSourceSnapshot
{
    public static async Task<BrokerStatementSourceSnapshots> CaptureAsync(
        BrokerStatementImportRequest request,
        long maximumBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = await CaptureFileAsync(request.SourcePath, maximumBytes, ct).ConfigureAwait(false);
        BrokerStatementFileSnapshot parseArtifact;
        if (PathsEqual(request.SourcePath, request.EffectiveParsePath))
        {
            parseArtifact = source;
        }
        else
        {
            parseArtifact = await CaptureFileAsync(request.EffectiveParsePath, maximumBytes, ct).ConfigureAwait(false);
        }

        AssertHash(request.SourceFileHash, source.Sha256, "Source file");
        AssertHash(request.CanonicalArtifactHash, parseArtifact.Sha256, "Canonical artifact");
        return new BrokerStatementSourceSnapshots(source, parseArtifact);
    }

    private static async Task<BrokerStatementFileSnapshot> CaptureFileAsync(
        string path,
        long maximumBytes,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > maximumBytes)
        {
            throw new InvalidDataException($"Statement file exceeds the {maximumBytes}-byte limit.");
        }

        using var buffer = new MemoryStream(stream.Length > int.MaxValue ? 0 : (int)stream.Length);
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new InvalidDataException($"Statement file exceeds the {maximumBytes}-byte limit.");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        var content = buffer.ToArray();
        // Canonical lowercase is safe here: caller assertions verify via AssertHash (decoded
        // bytes, case-insensitive) and duplicate keys normalize their hash inputs to uppercase
        // before deriving the key, so previously persisted imports still match (#2691).
        return new BrokerStatementFileSnapshot(
            path,
            content,
            Sha256Digest.Compute(content));
    }

    private static void AssertHash(string? assertion, string authoritativeHash, string label)
    {
        if (string.IsNullOrWhiteSpace(assertion))
        {
            return;
        }

        var normalized = assertion.Trim();
        if (normalized.Length != 64 || normalized.Any(static character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException($"{label} SHA-256 assertion must contain exactly 64 hexadecimal characters.");
        }

        var assertedBytes = Convert.FromHexString(normalized);
        var authoritativeBytes = Convert.FromHexString(authoritativeHash);
        if (!CryptographicOperations.FixedTimeEquals(assertedBytes, authoritativeBytes))
        {
            throw new InvalidDataException($"{label} SHA-256 assertion does not match the captured bytes.");
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
    }
}

/// <summary>
/// Retains canonical statement imports and rows and supports checksum and duplicate-key lookup.
/// </summary>
public interface ICanonicalStatementStore
{
    Task<bool> ImportExistsByChecksumAsync(string checksum, CancellationToken ct = default);
    Task<bool> ImportExistsByDuplicateKeyAsync(string duplicateKey, CancellationToken ct = default);

    /// <summary>Returns the first of <paramref name="duplicateKeys"/>, in the given order, that a retained import carries.</summary>
    async Task<string?> FindRetainedDuplicateKeyAsync(IReadOnlyList<string> duplicateKeys, CancellationToken ct = default)
    {
        foreach (var candidate in duplicateKeys)
        {
            if (await ImportExistsByDuplicateKeyAsync(candidate, ct).ConfigureAwait(false))
                return candidate;
        }

        return null;
    }

    Task SaveImportAsync(CanonicalStatementImport import, IReadOnlyList<CanonicalStatementRow> rows, CancellationToken ct = default);
    Task<bool> TrySaveImportAsync(CanonicalStatementImport import, IReadOnlyList<CanonicalStatementRow> rows, CancellationToken ct = default);
    Task<BrokerStatementImportResult?> GetImportAsync(string importId, CancellationToken ct = default);
    Task<IReadOnlyList<CanonicalStatementImport>> ListImportsAsync(CancellationToken ct = default);

    /// <summary>Publishes an import only after its exact captured source and parser input are durable.</summary>
    Task<bool> TrySaveImportWithSourceAsync(
        CanonicalStatementImport import,
        IReadOnlyList<CanonicalStatementRow> rows,
        ReadOnlyMemory<byte> source,
        ReadOnlyMemory<byte> parserInput,
        CancellationToken ct = default)
        => throw new NotSupportedException("The statement store cannot retain replayable source evidence.");

    Task<CanonicalStatementSourceEvidence> ReadSourceEvidenceAsync(string importId, CancellationToken ct = default)
        => throw new NotSupportedException("The statement store cannot read replayable source evidence.");
}

public sealed record CanonicalStatementSourceEvidence(byte[] Source, byte[] ParserInput);

/// <summary>
/// Maps record identifiers onto safe file names for the per-record JSON stores. The identifiers
/// are system-generated today, but they flow through DTOs, so path separators, traversal
/// sequences, and characters invalid in file names are neutralized before touching the disk.
/// </summary>
internal static class ReconciliationRecordFileName
{
    // Longer sanitized names fall back to a hash so the result stays within
    // path-component limits on every supported file system.
    private const int MaxNameLength = 128;

    private static readonly char[] InvalidChars =
        [.. Path.GetInvalidFileNameChars(), '/', '\\'];

    public static string For(string? recordId)
    {
        if (string.IsNullOrEmpty(recordId))
        {
            return Hash(string.Empty);
        }

        var name = string.Join('_', recordId.Split(InvalidChars))
            .Replace("..", "_", StringComparison.Ordinal)
            .Trim('.', ' ');

        return string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength
            ? Hash(recordId)
            : name;
    }

    private static string Hash(string value)
        => Sha256Digest.ComputeUtf8(value);
}

/// <summary>
/// Persists canonical statement imports and rows as JSON files under the data root.
/// </summary>
public sealed partial class JsonCanonicalStatementStore : ICanonicalStatementStore
{
    private readonly IAtomicFileWriter _atomicFileWriter;
    private readonly string _folder;

    public JsonCanonicalStatementStore(string dataRoot, IAtomicFileWriter atomicFileWriter)
    {
        _atomicFileWriter = atomicFileWriter ?? throw new ArgumentNullException(nameof(atomicFileWriter));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _folder = Path.Combine(dataRoot, "reconciliation", "statement-imports");
    }

    public Task<bool> ImportExistsByChecksumAsync(string checksum, CancellationToken ct = default)
        => Task.FromResult(Directory.Exists(_folder) && Directory.EnumerateFiles(_folder, "*.json").Any(path => File.ReadAllText(path).Contains(checksum, StringComparison.Ordinal)));

    public Task<bool> ImportExistsByDuplicateKeyAsync(string duplicateKey, CancellationToken ct = default)
    {
        if (!Directory.Exists(_folder))
            return Task.FromResult(false);

        var exists = Directory.EnumerateFiles(_folder, "*.json")
            .Select(path => JsonSerializer.Deserialize<ImportEnvelope>(File.ReadAllText(path))?.import)
            .Any(import => string.Equals(import?.DuplicateKey, duplicateKey, StringComparison.Ordinal));

        return Task.FromResult(exists);
    }

    /// <inheritdoc />
    public async Task<string?> FindRetainedDuplicateKeyAsync(IReadOnlyList<string> duplicateKeys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(duplicateKeys);
        if (duplicateKeys.Count == 0 || !Directory.Exists(_folder))
            return null;

        // Parse each retained import once, however many compatible keys are checked.
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var key = JsonSerializer.Deserialize<ImportEnvelope>(
                await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))?.import?.DuplicateKey;
            if (key is null)
                continue;
            // No later import can outrank the first candidate.
            if (string.Equals(key, duplicateKeys[0], StringComparison.Ordinal))
                return key;
            retained.Add(key);
        }

        return duplicateKeys.FirstOrDefault(retained.Contains);
    }

    public async Task SaveImportAsync(CanonicalStatementImport import, IReadOnlyList<CanonicalStatementRow> rows, CancellationToken ct = default)
    {
        if (!await TrySaveImportAsync(import, rows, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Statement already imported (atomic duplicate-key claim already exists).");
        }
    }

    public Task<bool> TrySaveImportAsync(
        CanonicalStatementImport import,
        IReadOnlyList<CanonicalStatementRow> rows,
        CancellationToken ct = default)
        => PublishImportAsync(import, rows, sourceEvidenceVersion: 0, ct);

    private async Task<bool> PublishImportAsync(
        CanonicalStatementImport import,
        IReadOnlyList<CanonicalStatementRow> rows,
        int sourceEvidenceVersion,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fileName = ReconciliationRecordFileName.For(import.ImportId);
        var targetPath = Path.Combine(_folder, $"{fileName}.json");
        Directory.CreateDirectory(_folder);
        var temporaryPath = Path.Combine(_folder, $".{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, new { import, rows, sourceEvidenceVersion }, cancellationToken: ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            // Unix no-overwrite moves can check destination absence before an ordinary rename.
            // Serialize publication across processes, retaining the lock inode for future writers.
            await using var publicationClaim = await AcquirePublicationClaimAsync(targetPath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (File.Exists(targetPath))
                return false;
            // Publish the scoped locator before the immutable import. An orphan cannot become
            // authoritative because every discovery candidate is verified against the import.
            if (sourceEvidenceVersion == 1)
                await IndexForDiscoveryAsync(import, ct).ConfigureAwait(false);
            try
            {
                File.Move(temporaryPath, targetPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                return false;
            }
            // Caller cancellation cannot turn a published import into a cancellation response.
            // Best effort: the create-once move is the commit. A retry would find the target and
            // report this import as a duplicate, so a throw here cannot be retried safely.
            await _atomicFileWriter.SyncDirectoryAsync(_folder, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<FileStream> AcquirePublicationClaimAsync(string targetPath, CancellationToken ct)
    {
        var lockPath = targetPath + ".lock";
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(lockPath)
                && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<IReadOnlyList<CanonicalStatementImport>> ListImportsAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_folder))
            return [];
        var imports = new List<CanonicalStatementImport>();
        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var envelope = JsonSerializer.Deserialize<ImportEnvelope>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
                ?? throw new InvalidDataException("Canonical statement import retained a null envelope.");
            await VerifySourceEvidenceAsync(envelope, ct).ConfigureAwait(false);
            imports.Add(envelope.import);
        }
        return imports.OrderByDescending(import => import.ImportedAtUtc).ToList();
    }

    public Task<BrokerStatementImportResult?> GetImportAsync(string importId, CancellationToken ct = default)
        => ReadImportAsync(importId, null, ct);

    /// <summary>Require retained source bytes and check authority before opening the source files.</summary>
    public Task<BrokerStatementImportResult?> GetVerifiedImportAsync(string importId,
        Func<CanonicalStatementImport, bool> authorized, CancellationToken ct)
        => ReadImportAsync(importId, authorized ?? throw new ArgumentNullException(nameof(authorized)), ct);

    private async Task<BrokerStatementImportResult?> ReadImportAsync(string importId,
        Func<CanonicalStatementImport, bool>? authorized, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(importId);
        var path = Path.Combine(_folder, $"{ReconciliationRecordFileName.For(importId.Trim())}.json");
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (authorized is not null && stream.Length > 8 * 1024 * 1024)
            return null;
        var envelope = await JsonSerializer.DeserializeAsync<ImportEnvelope>(stream, cancellationToken: ct)
            .ConfigureAwait(false);
        if (envelope?.import is null)
        {
            throw new InvalidDataException($"Canonical statement import '{importId}' retained a null import payload.");
        }

        if (!string.Equals(envelope.import.ImportId, importId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Canonical statement import '{importId}' retained mismatched identity '{envelope.import.ImportId}'.");
        }

        if (authorized is not null && (envelope.sourceEvidenceVersion != 1 || !authorized(envelope.import)))
            return null;
        await VerifySourceEvidenceAsync(envelope, ct).ConfigureAwait(false);

        return new BrokerStatementImportResult(envelope.import, envelope.rows ?? []);
    }

    private sealed record ImportEnvelope(
        CanonicalStatementImport import,
        IReadOnlyList<CanonicalStatementRow>? rows = null,
        int sourceEvidenceVersion = 0);
}

/// <summary>
/// Validates and imports bounded CSV broker statements into canonical statement records.
/// </summary>
public sealed class CsvBrokerStatementService(ICanonicalStatementStore store) : IBrokerStatementService
{
    private const long MaximumStatementBytes = 32L * 1024 * 1024;
    private const int MaximumRows = 100_000;
    private const int MaximumLineCharacters = 64 * 1024;
    private const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
    private static readonly string[] ExpectedColumns =
        ["account", "symbol", "quantity", "price", "cashAmount", "activityType", "tradeDate"];
    // The canonical artifact written by StatementImportService is this parser's own input, so the
    // accepted optional suffix must stay a prefix-compatible superset of what that writer emits, in
    // the same order. Widening here keeps narrower artifacts written before a column was added
    // structurally recognizable. Financial rows nevertheless require explicit currency evidence;
    // a legacy prefix without currency is refused instead of defaulting to USD. Receipt linkage
    // and explicit allocation metadata are retained on the canonical row, alongside monetary
    // evidence. New metadata columns append to the existing suffix; absent values are omitted
    // from serialized rows so retained legacy import hashes do not change.
    private static readonly string[] OptionalCanonicalColumns =
    [
        "settlementDate", "currency", "feesCommission", "externalTransactionId", "activityCategory",
        "activitySubtype", "providerActivityCode", "relatedTransactionId", "orderId", "description",
        "marketValue", "accruedInterest", "securityId", "receiptAllocations", "obligationKey", "projectedCashFlowId", "statementSelector", "purchaseComponents"
    ];
    private const int MarketValueColumnIndex = 17;
    private const int AccruedInterestColumnIndex = 18;

    public async Task<BrokerStatementValidationResult> ValidateAsync(BrokerStatementImportRequest request, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (!File.Exists(request.SourcePath))
            errors.Add("Source file not found.");
        if (!File.Exists(request.EffectiveParsePath))
            errors.Add("Canonical statement artifact not found.");
        if (!IsSupportedStatementSource(request.Broker))
            errors.Add("Unsupported broker or custodian statement source.");
        if (errors.Count > 0)
            return new BrokerStatementValidationResult(false, errors, 0);

        try
        {
            var snapshots = await BrokerStatementSourceSnapshot
                .CaptureAsync(request, MaximumStatementBytes, ct)
                .ConfigureAwait(false);
            var rows = await ParseFileAsync(
                    snapshots.ParseArtifact.Content,
                    request,
                    importId: "validation",
                    ct)
                .ConfigureAwait(false);
            ValidateRowAccounts(rows, request.ExternalAccountId);
            return new BrokerStatementValidationResult(true, errors, rows.Count);
        }
        catch (InvalidDataException ex)
        {
            errors.Add(ex.Message);
            return new BrokerStatementValidationResult(false, errors, 0);
        }
    }

    public async Task<BrokerStatementImportResult> ImportAsync(BrokerStatementImportRequest request, CancellationToken ct = default)
    {
        var snapshots = await BrokerStatementSourceSnapshot
            .CaptureAsync(request, MaximumStatementBytes, ct)
            .ConfigureAwait(false);
        var sourceFileHash = snapshots.Source.Sha256;
        var canonicalArtifactHash = snapshots.ParseArtifact.Sha256;
        var compatibleDuplicateKeys = request.AccountingScope is null
            ? StatementDuplicateKey.CreateCompatibleKeys(
                request.FundAccountId,
                request.StatementPeriodStart,
                request.StatementPeriodEnd,
                sourceFileHash,
                canonicalArtifactHash)
            : StatementDuplicateKey.CreateCompatibleKeys(
                request.FundAccountId,
                request.StatementPeriodStart,
                request.StatementPeriodEnd,
                sourceFileHash,
                canonicalArtifactHash,
                request.AccountingScope);
        var duplicateKey = compatibleDuplicateKeys[0];

        if (await store.FindRetainedDuplicateKeyAsync(compatibleDuplicateKeys, ct).ConfigureAwait(false) is { } retainedKey)
        {
            throw new StatementAlreadyImportedException(retainedKey);
        }

        var importId = duplicateKey;
        var normalizedRequest = request with
        {
            SourceFileHash = sourceFileHash,
            CanonicalArtifactHash = canonicalArtifactHash
        };
        var rows = await ParseFileAsync(
                snapshots.ParseArtifact.Content,
                normalizedRequest,
                importId,
                ct)
            .ConfigureAwait(false);
        ValidateRowAccounts(rows, normalizedRequest.ExternalAccountId);
        var import = new CanonicalStatementImport(
            importId,
            normalizedRequest.Broker,
            normalizedRequest.StatementPeriodEnd,
            DateTimeOffset.UtcNow,
            normalizedRequest.SourcePath,
            sourceFileHash,
            rows.Count,
            rows.Count)
        {
            SourceInstitution = normalizedRequest.SourceInstitution,
            FundAccountId = normalizedRequest.FundAccountId,
            ExternalAccountId = normalizedRequest.ExternalAccountId,
            StatementPeriodStart = normalizedRequest.StatementPeriodStart,
            StatementPeriodEnd = normalizedRequest.StatementPeriodEnd,
            OriginalFileName = normalizedRequest.OriginalFileName,
            MappingProfileId = normalizedRequest.MappingProfileId,
            ToleranceProfileId = normalizedRequest.ToleranceProfileId,
            ImportedBy = normalizedRequest.ImportedBy,
            SourceFileHash = sourceFileHash,
            CanonicalArtifactHash = canonicalArtifactHash,
            DuplicateKey = duplicateKey,
            ExecutedMappingFingerprint = StatementExecutedMappingEvidence.Capture(normalizedRequest, StatementExecutedMappingEvidence.CanonicalCsvParserRevision),
            ExpectedBankStatementReceiptId = normalizedRequest.ExpectedBankStatementReceiptId,
            BankReportWorkflowId = normalizedRequest.BankReportWorkflowId,
            AccountingScope = normalizedRequest.AccountingScope
        };
        if (!await store.TrySaveImportWithSourceAsync(import, rows,
            snapshots.Source.Content, snapshots.ParseArtifact.Content, ct).ConfigureAwait(false))
        {
            throw new StatementAlreadyImportedException(duplicateKey);
        }

        return new BrokerStatementImportResult(import, rows);
    }

    private static async Task<IReadOnlyList<CanonicalStatementRow>> ParseFileAsync(
        byte[] content,
        BrokerStatementImportRequest request,
        string importId,
        CancellationToken ct)
    {
        var rows = new List<CanonicalStatementRow>();
        await using var stream = new MemoryStream(content, writable: false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        var headerRecord = await ReadCsvRecordAsync(reader, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Statement CSV is empty.");
        var header = ParseCsvLine(headerRecord.Text, rowNumber: 1);
        var optionalColumnCount = header.Count - ExpectedColumns.Length;
        if (optionalColumnCount < 0 ||
            optionalColumnCount > OptionalCanonicalColumns.Length ||
            !header.Take(ExpectedColumns.Length).SequenceEqual(ExpectedColumns, StringComparer.OrdinalIgnoreCase) ||
            !header.Skip(ExpectedColumns.Length).SequenceEqual(
                OptionalCanonicalColumns.Take(optionalColumnCount),
                StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Invalid statement CSV header. Expected the canonical prefix {string.Join(',', ExpectedColumns)} " +
                $"followed only by the optional columns {string.Join(',', OptionalCanonicalColumns)} in order.");
        }

        var sourceRowNumber = headerRecord.PhysicalLineCount;
        if (header.Count <= 8)
        {
            throw new InvalidDataException("Statement CSV header requires an explicit currency column.");
        }

        while (await ReadCsvRecordAsync(reader, ct).ConfigureAwait(false) is { } record)
        {
            var recordStartLine = sourceRowNumber + 1;
            sourceRowNumber += record.PhysicalLineCount;
            var line = record.Text;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (rows.Count >= MaximumRows)
            {
                throw new InvalidDataException($"Statement CSV exceeds the {MaximumRows}-row limit.");
            }

            var fields = ParseCsvLine(line, recordStartLine);
            if (fields.Count != header.Count)
            {
                throw new InvalidDataException(
                    $"Statement CSV row {recordStartLine} has {fields.Count} columns; expected {header.Count} from the validated header.");
            }

            if (!decimal.TryParse(fields[2].Trim(), DecimalStyles, CultureInfo.InvariantCulture, out var quantity) ||
                !decimal.TryParse(fields[3].Trim(), DecimalStyles, CultureInfo.InvariantCulture, out var price) ||
                !decimal.TryParse(fields[4].Trim(), DecimalStyles, CultureInfo.InvariantCulture, out var cashAmount) ||
                !DateOnly.TryParse(fields[6], CultureInfo.InvariantCulture, DateTimeStyles.None, out var tradeDate))
            {
                throw new InvalidDataException($"Statement CSV row {recordStartLine} contains an invalid numeric or date value.");
            }

            // Capture canonical evidence columns (settlementDate, currency, feesCommission,
            // externalTransactionId) that the header validation already guaranteed are present in
            // order. These flow into currency-aware, external-id-based matching downstream instead
            // of being discarded at the canonical-row boundary.
            DateOnly? settlementDate = null;
            if (fields.Count <= 8 || string.IsNullOrWhiteSpace(fields[8]))
                throw new InvalidDataException($"Statement CSV row {recordStartLine} requires explicit currency evidence.");
            if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(fields[8], out var currency, out var refusal))
                throw new InvalidDataException($"Statement CSV row {recordStartLine} currency is not usable. {refusal}");
            if (!CurrencyCodeCatalog.IsRecognized(currency))
                throw new InvalidDataException($"Statement CSV row {recordStartLine} requires a recognized currency code.");
            decimal? feesCommission = null;
            string? externalTransactionId = null;
            if (fields.Count > 7 && !string.IsNullOrWhiteSpace(fields[7]))
            {
                // A blank optional settlement date is legitimately absent, but a nonblank malformed value
                // must not be silently dropped to null: the matcher substitutes TradeDate for a null
                // settlement date, so a bad source date could exact-match a same-day ledger transaction.
                if (!DateOnly.TryParse(fields[7], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedSettlement))
                {
                    throw new InvalidDataException(
                        $"Statement CSV row {recordStartLine} has an invalid optional settlement date '{fields[7]}'.");
                }

                settlementDate = parsedSettlement;
            }

            if (fields.Count > 9 && !string.IsNullOrWhiteSpace(fields[9]))
            {
                if (!decimal.TryParse(fields[9].Trim(), DecimalStyles, CultureInfo.InvariantCulture, out var parsedFees))
                    throw new InvalidDataException($"Statement CSV row {recordStartLine} contains an invalid feesCommission value.");
                feesCommission = parsedFees;
            }

            if (fields.Count > 10 && !string.IsNullOrWhiteSpace(fields[10]))
            {
                externalTransactionId = fields[10].Trim();
            }

            var marketValue = ParseOptionalAmount(fields, MarketValueColumnIndex, "marketValue", recordStartLine);
            var accruedInterest = ParseOptionalAmount(fields, AccruedInterestColumnIndex, "accruedInterest", recordStartLine);
            var relatedTransactionId = OptionalText(fields, 14);
            var securityId = ParseOptionalIdentity(fields, 19, "securityId", recordStartLine);
            var receiptAllocations = OptionalText(fields, 20);
            var obligationKey = OptionalText(fields, 21);
            var projectedCashFlowId = ParseOptionalIdentity(fields, 22, "projectedCashFlowId", recordStartLine);
            if ((receiptAllocations is not null && (obligationKey is not null || projectedCashFlowId.HasValue))
                || (obligationKey is not null && projectedCashFlowId.HasValue))
                throw new InvalidDataException($"Statement CSV row {recordStartLine} contains ambiguous receipt allocation identities.");
            ValidateReceiptAllocations(receiptAllocations, cashAmount, recordStartLine);

            rows.Add(new CanonicalStatementRow(
                importId,
                recordStartLine,
                fields[0],
                fields[1],
                quantity,
                price,
                cashAmount,
                fields[5],
                tradeDate,
                Hash(line))
            {
                Currency = currency,
                SettlementDate = settlementDate,
                FeesCommission = feesCommission,
                ExternalTransactionId = externalTransactionId,
                MarketValue = marketValue,
                AccruedInterest = accruedInterest,
                RelatedTransactionId = relatedTransactionId,
                SecurityId = securityId,
                ReceiptAllocations = receiptAllocations,
                ObligationKey = obligationKey,
                ProjectedCashFlowId = projectedCashFlowId,
                Components = ParsePurchaseComponents(OptionalText(fields, 24), externalTransactionId, currency, cashAmount, recordStartLine)
            });
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException("Statement CSV contains no data rows.");
        }

        return rows;
    }

    // A blank optional amount is absent; a nonblank malformed value is refused rather than dropped,
    // so a bad custodian figure can never silently fall back to a derived amount.
    private static decimal? ParseOptionalAmount(IReadOnlyList<string> fields, int index, string column, int recordStartLine)
    {
        if (fields.Count <= index || string.IsNullOrWhiteSpace(fields[index]))
            return null;
        if (!decimal.TryParse(fields[index].Trim(), DecimalStyles, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"Statement CSV row {recordStartLine} contains an invalid {column} value.");
        return value;
    }

    private static string? OptionalText(IReadOnlyList<string> fields, int index)
        => fields.Count <= index || string.IsNullOrWhiteSpace(fields[index]) ? null : fields[index].Trim();

    private static ActivityComponent[]? ParsePurchaseComponents(
        string? json, string? transactionId, string currency, decimal cash, int row)
    {
        if (json is null)
            return null;
        try
        {
            var parts = JsonSerializer.Deserialize<ActivityComponent[]>(json);
            if (parts is { Length: > 0 and <= 5 } && !string.IsNullOrWhiteSpace(transactionId)
                && parts.All(c => c is not null && !string.IsNullOrWhiteSpace(c.SourceField)
                    && c.SourceRevision == 1 && c.SourceTransactionId == transactionId && c.Currency == currency
                    && c.Amount is >= 0m and <= 100_000_000_000_000m
                    && LedgerCurrencyRounding.RoundCurrency(c.Amount.Value, currency) == c.Amount
                    && AccountingEconomicComponents.Canonicalize(c.ComponentId) == c.ComponentId
                    && c.ComponentId is not (null or AccountingEconomicComponents.Interest)))
            {
                var ids = parts.Select(c => c.ComponentId).ToHashSet(StringComparer.Ordinal);
                if (ids.Count == parts.Length && ids.Contains(AccountingEconomicComponents.Principal)
                    && ids.Contains(AccountingEconomicComponents.AccruedInterest)
                    && ids.Contains(AccountingEconomicComponents.Commission)
                    && cash < 0 && parts.Sum(c => c.Amount) == -cash)
                    return parts;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid purchase components on row {row}.", ex);
        }
        throw new InvalidDataException($"Purchase components on row {row} do not reconcile to source evidence.");
    }

    private static Guid? ParseOptionalIdentity(IReadOnlyList<string> fields, int index, string column, int recordStartLine)
    {
        var value = OptionalText(fields, index);
        if (value is null)
            return null;
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            throw new InvalidDataException($"Statement CSV row {recordStartLine} contains an invalid {column} identity.");
        return id;
    }

    private static void ValidateReceiptAllocations(string? json, decimal cashAmount, int recordStartLine)
    {
        if (json is null)
            return;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
                throw new InvalidDataException("Receipt allocations require a nonempty array.");
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var total = 0m;
            foreach (var leg in document.RootElement.EnumerateArray())
            {
                if (leg.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Receipt allocation legs require objects.");
                var properties = leg.EnumerateObject().ToArray();
                if (properties.Select(static property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length
                    || properties.Any(static property => property.Name is not ("obligationKey" or "projectedCashFlowId" or "amount")))
                    throw new InvalidDataException("Receipt allocation properties are duplicated or unsupported.");
                var hasKey = leg.TryGetProperty("obligationKey", out var key);
                var hasFlow = leg.TryGetProperty("projectedCashFlowId", out var flow);
                if (hasKey == hasFlow || !leg.TryGetProperty("amount", out var amount)
                    || amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var value) || value <= 0m)
                    throw new InvalidDataException("Receipt allocation requires one identity and a positive exact amount.");
                string identity;
                if (hasKey)
                {
                    if (key.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(key.GetString()))
                        throw new InvalidDataException("Receipt obligation identity is invalid.");
                    identity = "obligation:" + key.GetString()!.Trim();
                }
                else
                {
                    if (flow.ValueKind != JsonValueKind.String || !Guid.TryParse(flow.GetString(), out var id) || id == Guid.Empty)
                        throw new InvalidDataException("Receipt projected flow identity is invalid.");
                    identity = "flow:" + id.ToString("D");
                }
                if (!identities.Add(identity))
                    throw new InvalidDataException("Receipt allocation identity is duplicated.");
                total += value;
            }
            if (total != Math.Abs(cashAmount))
                throw new InvalidDataException("Receipt allocations must conserve the entire source payment.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or OverflowException)
        {
            throw new InvalidDataException($"Statement CSV row {recordStartLine} contains invalid receipt allocation evidence.", exception);
        }
    }

    private static async Task<CsvRecord?> ReadCsvRecordAsync(StreamReader reader, CancellationToken ct)
    {
        var firstLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (firstLine is null)
        {
            return null;
        }

        var builder = new StringBuilder(firstLine);
        var physicalLineCount = 1;
        while (HasUnclosedQuotedField(builder))
        {
            var continuation = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (continuation is null)
            {
                throw new InvalidDataException("Statement CSV contains an unterminated quoted field.");
            }

            builder.Append('\n').Append(continuation);
            physicalLineCount++;
            if (builder.Length > MaximumLineCharacters)
            {
                throw new InvalidDataException("Statement CSV record exceeds the line limit.");
            }
        }

        return new CsvRecord(builder.ToString(), physicalLineCount);
    }

    private static bool HasUnclosedQuotedField(StringBuilder value)
    {
        var quoted = false;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '"')
            {
                continue;
            }

            if (quoted && index + 1 < value.Length && value[index + 1] == '"')
            {
                index++;
                continue;
            }

            quoted = !quoted;
        }

        return quoted;
    }

    private sealed record CsvRecord(string Text, int PhysicalLineCount);

    private static void ValidateRowAccounts(
        IReadOnlyList<CanonicalStatementRow> rows,
        string externalAccountId)
    {
        var expectedAccount = externalAccountId.Trim();
        foreach (var row in rows)
        {
            var sourceAccount = row.Account.Trim();
            if (!string.Equals(sourceAccount, expectedAccount, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Statement row {row.SourceRowNumber} identifies account '{sourceAccount}', " +
                    $"which does not match the requested external account '{expectedAccount}'.");
            }
        }
    }

    private static IReadOnlyList<string> ParseCsvLine(string line, int rowNumber)
    {
        if (line.Length > MaximumLineCharacters || line.Contains("\0", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Statement CSV row {rowNumber} exceeds the line limit or contains a null byte.");
        }

        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var closedQuote = false;
        for (var index = 0; index < line.Length; index++)
        {
            var current = line[index];
            if (current == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    field.Append('"');
                    index++;
                }
                else
                {
                    if (!quoted && (field.Length != 0 || closedQuote))
                        throw new InvalidDataException($"Statement CSV row {rowNumber} contains a quote inside an unquoted field.");
                    closedQuote = quoted;
                    quoted = !quoted;
                }
            }
            else if (current == ',' && !quoted)
            {
                fields.Add(field.ToString().Trim());
                field.Clear();
                closedQuote = false;
            }
            else
            {
                if (closedQuote)
                    throw new InvalidDataException($"Statement CSV row {rowNumber} contains data after a closing quote.");
                field.Append(current);
            }
        }

        if (quoted)
        {
            throw new InvalidDataException($"Statement CSV row {rowNumber} contains an unterminated quoted field.");
        }

        fields.Add(field.ToString().Trim());
        return fields;
    }

    private static string Hash(string input)
        => HashBytes(Encoding.UTF8.GetBytes(input));

    // Preserve uppercase persisted per-row identities while sharing digest computation.
    private static string HashBytes(byte[] input)
    {
        ArgumentNullException.ThrowIfNull(input, "source");
        return Convert.ToHexString(Sha256Digest.ComputeBytes(input));
    }

    private static bool IsSupportedStatementSource(string source) =>
        string.Equals(source, "samplebroker", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "broker", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "custodian", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Retains reconciliation breaks and materializes their run and casework projections.
/// </summary>
public interface IReconciliationBreakStore
{
    Task WriteAsync(IReadOnlyList<ReconciliationBreakRecord> records, CancellationToken ct = default);
    Task<IReadOnlyList<ReconciliationBreakRecord>> ListOpenAsync(CancellationToken ct = default);

    Task<ReconciliationBreakRecord?> GetAsync(string breakId, CancellationToken ct = default)
        => Task.FromResult<ReconciliationBreakRecord?>(null);

    Task<ReconciliationBreakRecord> ApplyCaseworkAsync(
        StatementBreakCaseworkUpdate update,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            "Direct statement-break casework mutation is unavailable; prepare an immutable statement casework commit first.");

    Task MaterializeRunProjectionAsync(
        ReconciliationBreakRecord initialRecord,
        StatementRunProjectionAudit audit,
        IReadOnlyList<ReconciliationBreakRecord> authorizedImages,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            "This reconciliation break store does not support verified statement-run projection.");

    Task<StatementRunProjectionAudit?> GetRunProjectionAuditAsync(
        string runId,
        string breakId,
        CancellationToken ct = default)
        => Task.FromResult<StatementRunProjectionAudit?>(null);

    Task MaterializeCaseworkBreakAsync(
        IStatementCaseworkCommitStore commitStore,
        string commandId,
        string inputHashSha256,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            "This reconciliation break store does not support source-commit break projection.");

    Task MaterializeCaseworkAuditAsync(
        IStatementCaseworkCommitStore commitStore,
        string commandId,
        string inputHashSha256,
        CancellationToken ct = default)
        => throw new NotSupportedException(
            "This reconciliation break store does not support source-commit audit projection.");

    Task<StatementBreakCaseworkAuditEvent?> GetCaseworkAuditAsync(
        string breakId,
        string commandId,
        CancellationToken ct = default)
        => Task.FromResult<StatementBreakCaseworkAuditEvent?>(null);
}

public sealed record StatementBreakCaseworkUpdate(
    string BreakId,
    string ImportId,
    string Status,
    string Actor,
    string Action,
    string CommandId,
    string CorrelationId,
    string? Reason,
    string? Disposition,
    string? ApprovalActor,
    string? ApprovalReference,
    string? SupersedingBreakId,
    IReadOnlyList<string> EvidenceLinks,
    DateTimeOffset OccurredAtUtc);

public sealed record StatementBreakCaseworkAuditEvent(
    string EventId,
    string BreakId,
    string ImportId,
    string PreviousStatus,
    string NewStatus,
    string Actor,
    string Action,
    string CommandId,
    string CorrelationId,
    string? Reason,
    string? Disposition,
    string? ApprovalActor,
    string? ApprovalReference,
    string? SupersedingBreakId,
    IReadOnlyList<string> EvidenceLinks,
    DateTimeOffset OccurredAtUtc,
    string InputHashSha256);

/// <summary>
/// Persists reconciliation breaks and casework projections in JSON files.
/// </summary>
public sealed class JsonReconciliationBreakStore : IReconciliationBreakStore
{
    private readonly IAtomicFileWriter _atomicFileWriter;
    private readonly string _folder;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonReconciliationBreakStore(string dataRoot, IAtomicFileWriter atomicFileWriter)
    {
        _atomicFileWriter = atomicFileWriter ?? throw new ArgumentNullException(nameof(atomicFileWriter));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _folder = Path.Combine(dataRoot, "reconciliation", "statement-breaks");
    }

    public async Task WriteAsync(IReadOnlyList<ReconciliationBreakRecord> records, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var record in records)
            {
                ArgumentNullException.ThrowIfNull(record);
                await _atomicFileWriter
                    .WriteAsync(
                        BreakPath(record.BreakId),
                        JsonSerializer.Serialize(
                            record,
                            StatementDurabilityJsonContext.Default.ReconciliationBreakRecord),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ReconciliationBreakRecord>> ListOpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(_folder))
            return [];

        var items = new List<ReconciliationBreakRecord>();
        foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var record = await JsonSerializer.DeserializeAsync(
                    stream,
                    StatementDurabilityJsonContext.Default.ReconciliationBreakRecord,
                    ct)
                .ConfigureAwait(false)
                ?? throw new InvalidDataException(
                    $"Reconciliation break artifact '{path}' retained a null payload.");
            if (record is not null && string.Equals(record.Status, "Open", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(record);
            }
        }

        return items
            .OrderByDescending(static item => item.CreatedAtUtc)
            .ToArray();
    }

    public async Task<ReconciliationBreakRecord?> GetAsync(string breakId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadBreakCoreAsync(breakId, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ReconciliationBreakRecord> ApplyCaseworkAsync(
        StatementBreakCaseworkUpdate update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ValidateCaseworkUpdate(update);
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException(
            "Direct statement-break casework mutation is unavailable; use the immutable statement casework commit protocol.");
    }

    public async Task MaterializeRunProjectionAsync(
        ReconciliationBreakRecord initialRecord,
        StatementRunProjectionAudit audit,
        IReadOnlyList<ReconciliationBreakRecord> authorizedImages,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(initialRecord);
        ValidateRunProjectionAudit(initialRecord, audit);
        ValidateAuthorizedBreakImages(initialRecord, authorizedImages);
        var authoritativeRecord = authorizedImages[^1];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var retained = await ReadBreakCoreAsync(initialRecord.BreakId, ct).ConfigureAwait(false);
            var auditPath = RunProjectionAuditPath(initialRecord.RunId, initialRecord.BreakId);
            var retainedAudit = await ReadRunProjectionAuditCoreAsync(auditPath, ct).ConfigureAwait(false);
            if (retained is not null && !authorizedImages.Any(image => SameArtifact(retained, image)))
            {
                throw new InvalidOperationException(
                    $"Statement break '{initialRecord.BreakId}' is outside its immutable match/source-commit authority chain.");
            }

            if (retainedAudit is not null && !SameArtifact(retainedAudit, audit))
            {
                throw new InvalidOperationException(
                    $"Statement break '{initialRecord.BreakId}' retains a conflicting run-projection audit.");
            }

            if (retained is null || !SameArtifact(retained, authoritativeRecord))
            {
                await _atomicFileWriter
                    .WriteAsync(
                        BreakPath(initialRecord.BreakId),
                        JsonSerializer.Serialize(
                            authoritativeRecord,
                            StatementDurabilityJsonContext.Default.ReconciliationBreakRecord),
                        ct)
                    .ConfigureAwait(false);
            }

            if (retainedAudit is null)
            {
                await _atomicFileWriter
                    .WriteAsync(
                        auditPath,
                        JsonSerializer.Serialize(
                            audit,
                            StatementDurabilityJsonContext.Default.StatementRunProjectionAudit),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StatementRunProjectionAudit?> GetRunProjectionAuditAsync(
        string runId,
        string breakId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadRunProjectionAuditCoreAsync(
                    RunProjectionAuditPath(runId, breakId),
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MaterializeCaseworkBreakAsync(
        IStatementCaseworkCommitStore commitStore,
        string commandId,
        string inputHashSha256,
        CancellationToken ct = default)
    {
        var envelope = await RequirePreparedCommitAsync(
                commitStore,
                commandId,
                inputHashSha256,
                ct)
            .ConfigureAwait(false);
        var original = envelope.OriginalBreak;
        var next = envelope.NextBreak;
        if (!string.Equals(original.BreakId, next.BreakId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(original.ImportId, next.ImportId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Statement source-commit break images must identify the same retained break.", nameof(next));
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadBreakCoreAsync(next.BreakId, ct).ConfigureAwait(false);
            if (current is not null && SameArtifact(current, next))
            {
                return;
            }

            if (current is not null && !SameArtifact(current, original))
            {
                throw new InvalidOperationException(
                    $"Source statement break '{next.BreakId}' no longer matches either retained source-commit image.");
            }

            await _atomicFileWriter
                .WriteAsync(
                    BreakPath(next.BreakId),
                    JsonSerializer.Serialize(
                        next,
                        StatementDurabilityJsonContext.Default.ReconciliationBreakRecord),
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MaterializeCaseworkAuditAsync(
        IStatementCaseworkCommitStore commitStore,
        string commandId,
        string inputHashSha256,
        CancellationToken ct = default)
    {
        var envelope = await RequirePreparedCommitAsync(
                commitStore,
                commandId,
                inputHashSha256,
                ct)
            .ConfigureAwait(false);
        var audit = envelope.BreakAudit;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = CaseworkAuditPath(audit.BreakId, audit.CommandId);
            var current = File.Exists(path)
                ? await ReadJsonAsync(
                        path,
                        StatementDurabilityJsonContext.Default.StatementBreakCaseworkAuditEvent,
                        ct)
                    .ConfigureAwait(false)
                : null;
            if (current is not null)
            {
                if (!SameArtifact(current, audit))
                {
                    throw new InvalidOperationException(
                        $"Statement break audit for command '{audit.CommandId}' conflicts with the retained source commit.");
                }

                return;
            }

            await _atomicFileWriter
                .WriteAsync(
                    path,
                    JsonSerializer.Serialize(
                        audit,
                        StatementDurabilityJsonContext.Default.StatementBreakCaseworkAuditEvent),
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StatementBreakCaseworkAuditEvent?> GetCaseworkAuditAsync(
        string breakId,
        string commandId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(breakId);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = CaseworkAuditPath(breakId, commandId);
            return File.Exists(path)
                ? await ReadJsonAsync(
                        path,
                        StatementDurabilityJsonContext.Default.StatementBreakCaseworkAuditEvent,
                        ct)
                    .ConfigureAwait(false)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ReconciliationBreakRecord?> ReadBreakCoreAsync(
        string breakId,
        CancellationToken ct)
    {
        var path = BreakPath(breakId);
        return File.Exists(path)
            ? await ReadJsonAsync(
                    path,
                    StatementDurabilityJsonContext.Default.ReconciliationBreakRecord,
                    ct)
                .ConfigureAwait(false)
            : null;
    }

    private static async Task<T?> ReadJsonAsync<T>(
        string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
        where T : class
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Statement durability artifact '{path}' retained a null payload.");
    }

    private static async Task<StatementCaseworkCommitEnvelope> RequirePreparedCommitAsync(
        IStatementCaseworkCommitStore commitStore,
        string commandId,
        string inputHashSha256,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commitStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputHashSha256);
        var envelope = await commitStore.GetAsync(commandId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Statement casework command '{commandId}' cannot project before its immutable commit is prepared.");
        if (!StatementDurabilityHashing.FixedTimeEquals(envelope.InputHashSha256, inputHashSha256))
        {
            throw new InvalidOperationException(
                $"Statement casework command '{commandId}' is bound to different prepared input.");
        }

        return envelope;
    }

    private async Task<StatementRunProjectionAudit?> ReadRunProjectionAuditCoreAsync(
        string path,
        CancellationToken ct)
        => File.Exists(path)
            ? await ReadJsonAsync(
                    path,
                    StatementDurabilityJsonContext.Default.StatementRunProjectionAudit,
                    ct)
                .ConfigureAwait(false)
            : null;

    private string BreakPath(string breakId)
        => Path.Combine(_folder, $"{ReconciliationRecordFileName.For(breakId)}.json");

    private string CaseworkAuditPath(string breakId, string commandId)
        => Path.Combine(
            _folder,
            "_casework",
            "audit",
            ReconciliationRecordFileName.For(breakId),
            $"{CaseworkCommandFileName(commandId)}.json");

    private string RunProjectionAuditPath(string runId, string breakId)
        => Path.Combine(
            _folder,
            "_run-projections",
            ReconciliationRecordFileName.For(runId),
            $"{ReconciliationRecordFileName.For(breakId)}.json");

    private static string CaseworkCommandFileName(string commandId)
        => Sha256Digest.ComputeUtf8(commandId.Trim());

    private static void ValidateCaseworkUpdate(StatementBreakCaseworkUpdate update)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(update.BreakId);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.ImportId);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Status);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.Action);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.CommandId);
        ArgumentException.ThrowIfNullOrWhiteSpace(update.CorrelationId);
        if (update.OccurredAtUtc == default)
        {
            throw new ArgumentException("Statement casework occurrence time is required.", nameof(update));
        }
    }

    private static void ValidateRunProjectionAudit(
        ReconciliationBreakRecord record,
        StatementRunProjectionAudit audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        if (audit.SchemaVersion != StatementRunProjectionAudit.CurrentSchemaVersion ||
            !string.Equals(audit.RunId, record.RunId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(audit.ImportId, record.ImportId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(audit.ProjectionKind, StatementRunProjectionAudit.BreakKind, StringComparison.Ordinal) ||
            !string.Equals(audit.ProjectionId, record.BreakId, StringComparison.OrdinalIgnoreCase) ||
            !StatementDurabilityHashing.FixedTimeEquals(
                audit.ArtifactSha256,
                StatementDurabilityHashing.Hash(record)))
        {
            throw new InvalidDataException(
                $"Statement break '{record.BreakId}' run-projection audit does not bind the supplied immutable artifact.");
        }
    }

    private static void ValidateAuthorizedBreakImages(
        ReconciliationBreakRecord initialRecord,
        IReadOnlyList<ReconciliationBreakRecord> authorizedImages)
    {
        ArgumentNullException.ThrowIfNull(authorizedImages);
        if (authorizedImages.Count == 0 || !SameArtifact(authorizedImages[0], initialRecord) ||
            authorizedImages.Any(image =>
                image is null ||
                !string.Equals(image.BreakId, initialRecord.BreakId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(image.RunId, initialRecord.RunId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(image.ImportId, initialRecord.ImportId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                $"Statement break '{initialRecord.BreakId}' received an invalid immutable authority chain.");
        }
    }

    private static bool SameArtifact(ReconciliationBreakRecord left, ReconciliationBreakRecord right)
        => StatementDurabilityHashing.FixedTimeEquals(
            StatementDurabilityHashing.Hash(left),
            StatementDurabilityHashing.Hash(right));

    private static bool SameArtifact(StatementBreakCaseworkAuditEvent left, StatementBreakCaseworkAuditEvent right)
        => StatementDurabilityHashing.FixedTimeEquals(
            StatementDurabilityHashing.Hash(left),
            StatementDurabilityHashing.Hash(right));

    private static bool SameArtifact(StatementRunProjectionAudit left, StatementRunProjectionAudit right)
        => StatementDurabilityHashing.FixedTimeEquals(
            StatementDurabilityHashing.Hash(
                left,
                StatementDurabilityJsonContext.Default.StatementRunProjectionAudit),
            StatementDurabilityHashing.Hash(
                right,
                StatementDurabilityJsonContext.Default.StatementRunProjectionAudit));
}
