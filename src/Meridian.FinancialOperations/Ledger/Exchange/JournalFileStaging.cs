using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Export;

namespace Meridian.FinancialOperations.Ledger.Exchange;

/// <summary>One parsed source row kept verbatim so a rejected journal can be handed back for correction.</summary>
public sealed record JournalFileSourceRow(int RowNumber, IReadOnlyList<string> Cells);

/// <summary>A journal grouped from source rows and interpreted under one profile, before any comparison with Meridian.</summary>
public sealed record StagedJournalFileJournal(
    string ExternalJournalId,
    DateOnly? AccountingDate,
    string? Currency,
    string? Memo,
    IReadOnlyList<JournalFileImportLineDto> Lines,
    IReadOnlyList<JournalFileImportIssueDto> Issues,
    decimal? TotalDebits,
    decimal? TotalCredits,
    string ContentSha256,
    IReadOnlyList<JournalFileSourceRow> SourceRows)
{
    public bool IsValid => Issues.Count == 0;
}

public sealed record JournalFileStagingResult(
    string FileSha256,
    bool SchemaCompatible,
    int DataRowCount,
    IReadOnlyList<string> Headers,
    IReadOnlyList<StagedJournalFileJournal> Journals,
    IReadOnlyList<JournalFileImportIssueDto> FileIssues,
    IReadOnlyList<JournalFileSourceRow> UnattributedRejectedRows,
    IReadOnlyList<string> UnmappedAccounts,
    IReadOnlyList<string> NotCarriedColumns);

/// <summary>
/// Reads a journal-line file under an explicit <see cref="JournalFileImportProfileDto"/> without
/// touching any Meridian state. Interpretation is deliberately narrow: no thousands separators,
/// no parenthesised negatives, no currency symbols, no default currency, date or side. Anything
/// the profile does not state is rejected with a row- or journal-level diagnostic instead of guessed.
/// </summary>
public static class JournalFileStaging
{
    public const int MaxFileBytes = 10 * 1024 * 1024;
    public const int MaxDataRows = 100_000;
    public const int MaxColumns = 256;
    public const int MaxCellCharacters = 4_000;
    public const int MaxExternalIdLength = 200;
    public const int MaxJournals = 2_000;
    public const int MaxSignificantDigits = 28;
    public const string IdentityPrefix = "journal-import:";
    public const string GeneralLedgerV1ProfileId = "meridian.general-ledger.v1";
    public const string IssueColumnCodes = "meridian_issue_codes";
    public const string IssueColumnMessages = "meridian_issue_messages";

    private static readonly Regex NamespacePattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex CurrencyPattern = new("^[A-Z]{3}$", RegexOptions.CultureInvariant);
    private static readonly Regex PointAmount = new("^-?[0-9]+([.][0-9]+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex CommaAmount = new("^-?[0-9]+(,[0-9]+)?$", RegexOptions.CultureInvariant);

    /// <summary>The source identity a journal keeps across repeated, overlapping and corrected deliveries.</summary>
    public static string SourceIdentity(string sourceNamespace, string externalJournalId)
        => $"{IdentityPrefix}{sourceNamespace}:{externalJournalId}";

    /// <summary>True for the posting key of a draft created by journal file import (not its corrections).</summary>
    public static bool IsImportIdentity(string? idempotencyKey)
        => idempotencyKey?.StartsWith(IdentityPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// A reversal or rebook of an imported journal needs its own posting identity; reusing the
    /// imported key would collide with the posted original in the ledger.
    /// </summary>
    public static string CorrectionIdentity(Guid correctedJournalEntryId, Guid correctionJournalEntryId)
        => $"journal-import-correction:{correctedJournalEntryId:D}:{correctionJournalEntryId:D}";

    /// <summary>Returns the profile with every column name trimmed, so lookups and checks agree.</summary>
    public static JournalFileImportProfileDto Normalize(JournalFileImportProfileDto profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile with
        {
            ProfileId = profile.ProfileId?.Trim() ?? "",
            SourceNamespace = profile.SourceNamespace?.Trim() ?? "",
            JournalIdColumn = profile.JournalIdColumn?.Trim() ?? "",
            AccountingDateColumn = profile.AccountingDateColumn?.Trim() ?? "",
            AccountColumn = profile.AccountColumn?.Trim() ?? "",
            DebitColumn = NormalizeOptional(profile.DebitColumn),
            CreditColumn = NormalizeOptional(profile.CreditColumn),
            AmountColumn = NormalizeOptional(profile.AmountColumn),
            CurrencyColumn = NormalizeOptional(profile.CurrencyColumn),
            FixedCurrency = ProviderCurrencyCodes.Canonicalize(profile.FixedCurrency),
            JournalMemoColumn = NormalizeOptional(profile.JournalMemoColumn),
            LineMemoColumn = NormalizeOptional(profile.LineMemoColumn),
            SchemaVersionColumn = NormalizeOptional(profile.SchemaVersionColumn),
            RequiredSchemaVersion = NormalizeOptional(profile.RequiredSchemaVersion),
            DateFormats = profile.DateFormats ?? [],
            AccountMappings = profile.AccountMappings ?? []
        };
    }

    /// <summary>Evidence-link prefix that marks a draft as created from this source identity.</summary>
    public static string EvidenceLinkPrefix(string sourceNamespace, string externalJournalId)
        => $"journal-import://{sourceNamespace}/{Uri.EscapeDataString(externalJournalId)}?";

    public static string EvidenceLink(string sourceNamespace, string externalJournalId, string contentSha256,
        string fileSha256, JournalFileImportProfileDto profile, string profileFingerprint)
        => EvidenceLinkPrefix(sourceNamespace, externalJournalId) +
           $"content-sha256={contentSha256}&file-sha256={fileSha256}&profile={Uri.EscapeDataString(profile.ProfileId)}" +
           $"&revision={profile.Revision.ToString(CultureInfo.InvariantCulture)}&profile-sha256={profileFingerprint}";

    /// <summary>Reads the content hash a retained draft was created from, if it carries one for this identity.</summary>
    public static string? RetainedContentSha256(IEnumerable<string> evidenceLinks, string sourceNamespace, string externalJournalId)
    {
        var prefix = EvidenceLinkPrefix(sourceNamespace, externalJournalId);
        foreach (var link in evidenceLinks)
        {
            if (!link.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            foreach (var part in link[prefix.Length..].Split('&'))
            {
                if (part.StartsWith("content-sha256=", StringComparison.Ordinal))
                    return part["content-sha256=".Length..];
            }
        }
        return null;
    }

    /// <summary>
    /// A deterministic draft identity per scope and source identity, so an interrupted acceptance
    /// resumed later addresses the same draft rather than creating a second one.
    /// </summary>
    public static Guid ProposedJournalEntryId(string? tenantId, string? companyId, string fundProfileId,
        Guid ledgerBookId, string sourceIdentity)
    {
        var bytes = Sha256Digest.ComputeBytesUtf8(string.Join('\u001f',
            "journal-file-import.v1", tenantId ?? "", companyId ?? "", fundProfileId.Trim().ToLowerInvariant(),
            ledgerBookId.ToString("D"), sourceIdentity));
        var guid = bytes.AsSpan(0, 16).ToArray();
        guid[7] = (byte)((guid[7] & 0x0F) | 0x80); // RFC 9562 version 8 (custom, name-derived)
        guid[8] = (byte)((guid[8] & 0x3F) | 0x80);
        return new Guid(guid);
    }

    /// <summary>Rejects a profile that is incomplete or ambiguous. A profile never contains code.</summary>
    public static void ValidateProfile(JournalFileImportProfileDto profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Require(profile.ProfileId, nameof(profile.ProfileId));
        if (profile.Revision < 1)
            throw new ArgumentException("A journal import profile revision must be 1 or greater.");
        if (string.IsNullOrWhiteSpace(profile.SourceNamespace) || !NamespacePattern.IsMatch(profile.SourceNamespace))
            throw new ArgumentException("The source namespace must be 1-64 lowercase letters, digits, '.', '_' or '-'.");
        Require(profile.JournalIdColumn, nameof(profile.JournalIdColumn));
        Require(profile.AccountingDateColumn, nameof(profile.AccountingDateColumn));
        Require(profile.AccountColumn, nameof(profile.AccountColumn));
        if (profile.DateFormats is null || profile.DateFormats.Count == 0 || profile.DateFormats.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("State at least one explicit accounting-date format, for example yyyy-MM-dd.");
        switch (profile.AmountConvention)
        {
            case JournalFileAmountConventionDto.DebitCreditColumns:
                Require(profile.DebitColumn, nameof(profile.DebitColumn));
                Require(profile.CreditColumn, nameof(profile.CreditColumn));
                if (!string.IsNullOrWhiteSpace(profile.AmountColumn))
                    throw new ArgumentException("Debit/credit columns and a signed amount column cannot both be mapped.");
                break;
            case JournalFileAmountConventionDto.SignedAmountDebitPositive:
            case JournalFileAmountConventionDto.SignedAmountCreditPositive:
                Require(profile.AmountColumn, nameof(profile.AmountColumn));
                if (!string.IsNullOrWhiteSpace(profile.DebitColumn) || !string.IsNullOrWhiteSpace(profile.CreditColumn))
                    throw new ArgumentException("A signed amount convention cannot also map debit or credit columns.");
                break;
            default:
                throw new ArgumentException("State the amount sign convention.");
        }
        var hasColumn = !string.IsNullOrWhiteSpace(profile.CurrencyColumn);
        var hasFixed = !string.IsNullOrWhiteSpace(profile.FixedCurrency);
        if (hasColumn == hasFixed)
            throw new ArgumentException("State exactly one of a currency column or a fixed ISO 4217 currency for the file.");
        if (hasFixed && !ProviderCurrencyCodes.TryNormalizeMajorUnit(profile.FixedCurrency, out _, out var refusal))
            throw new ArgumentException(refusal);
        if (hasFixed && !CurrencyPattern.IsMatch(profile.FixedCurrency!.Trim()))
            throw new ArgumentException("The fixed currency must be a three-letter ISO 4217 code.");
        if (profile.Delimiter is not (',' or ';' or '\t' or '|'))
            throw new ArgumentException("The delimiter must be comma, semicolon, tab or pipe.");
        if (profile.DecimalStyle == JournalFileDecimalStyleDto.CommaDecimal && profile.Delimiter == ',')
            throw new ArgumentException("Comma decimals require a delimiter other than comma.");
        if (string.IsNullOrWhiteSpace(profile.SchemaVersionColumn) != string.IsNullOrWhiteSpace(profile.RequiredSchemaVersion))
            throw new ArgumentException("A schema-version column and its required value must be stated together.");
        if (profile.AccountMappings is null)
            throw new ArgumentException("State the account mappings, even when empty.");
        var duplicates = profile.AccountMappings
            .GroupBy(mapping => (mapping.ExternalAccount ?? "").Trim(), StringComparer.Ordinal)
            .Where(group => group.Select(mapping => (mapping.AccountPath ?? "").Trim()).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
            throw new ArgumentException($"External account '{duplicates[0]}' is mapped to more than one Meridian account.");
        if (profile.AccountMappings.Any(mapping => string.IsNullOrWhiteSpace(mapping.ExternalAccount) || string.IsNullOrWhiteSpace(mapping.AccountPath)))
            throw new ArgumentException("Every account mapping needs an external account and a Meridian account path.");
    }

    /// <summary>
    /// A SHA-256 over every field of the profile in a fixed order. Any change, including to one
    /// account mapping, yields a different fingerprint and therefore a different preview.
    /// </summary>
    public static string ProfileFingerprint(JournalFileImportProfileDto profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var builder = new StringBuilder();
        void Field(string? value) => builder.Append((value ?? "\u0000").Length).Append(':').Append(value ?? "\u0000").Append('|');
        Field(JournalFileImportProfileDto.ContractVersion);
        Field(profile.ProfileId);
        Field(profile.Revision.ToString(CultureInfo.InvariantCulture));
        Field(profile.SourceNamespace);
        Field(profile.JournalIdColumn);
        Field(profile.AccountingDateColumn);
        Field(profile.AccountColumn);
        Field(profile.AmountConvention.ToString());
        Field(profile.DebitColumn);
        Field(profile.CreditColumn);
        Field(profile.AmountColumn);
        Field(profile.CurrencyColumn);
        Field(profile.FixedCurrency);
        Field(profile.JournalMemoColumn);
        Field(profile.LineMemoColumn);
        Field(profile.Delimiter.ToString());
        Field(profile.DecimalStyle.ToString());
        Field(profile.SchemaVersionColumn);
        Field(profile.RequiredSchemaVersion);
        foreach (var format in profile.DateFormats ?? [])
            Field("date:" + format);
        foreach (var mapping in (profile.AccountMappings ?? [])
                     .OrderBy(mapping => mapping.ExternalAccount, StringComparer.Ordinal)
                     .ThenBy(mapping => mapping.AccountPath, StringComparer.Ordinal))
            Field("map:" + mapping.ExternalAccount.Trim() + "\u001f" + mapping.AccountPath.Trim());
        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    /// <summary>
    /// The built-in profile that reads Meridian's own <c>general-ledger.v1.csv</c> export back in.
    /// The export names accounts, not chart paths, so the account map is still required and explicit.
    /// Only functional-currency debit/credit amounts are carried; see <see cref="JournalFileStagingResult.NotCarriedColumns"/>.
    /// </summary>
    public static JournalFileImportProfileDto MeridianGeneralLedgerV1(string sourceNamespace,
        IReadOnlyList<JournalFileAccountMappingDto> accountMappings, int revision = 1)
        => new(
            ProfileId: GeneralLedgerV1ProfileId,
            Revision: revision,
            SourceNamespace: sourceNamespace,
            JournalIdColumn: "JournalEntryId",
            AccountingDateColumn: "EffectiveDate",
            AccountColumn: "AccountName",
            AmountConvention: JournalFileAmountConventionDto.DebitCreditColumns,
            DateFormats: ["yyyy-MM-dd"],
            AccountMappings: accountMappings,
            DebitColumn: "Debit",
            CreditColumn: "Credit",
            CurrencyColumn: "FunctionalCurrency",
            LineMemoColumn: "Description",
            SchemaVersionColumn: "SchemaVersion",
            RequiredSchemaVersion: "general-ledger.v1",
            DisplayName: "Meridian general-ledger.v1 export");

    public static JournalFileStagingResult Stage(JournalFileImportProfileDto profile, ReadOnlySpan<byte> content,
        CancellationToken ct = default)
    {
        profile = Normalize(profile);
        ValidateProfile(profile);
        var fileSha256 = Sha256Digest.Compute(content);
        var fileIssues = new List<JournalFileImportIssueDto>();
        if (content.Length > MaxFileBytes)
            return Incompatible(fileSha256, [], [new("file-too-large", $"The file exceeds {MaxFileBytes} bytes.")]);
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return Incompatible(fileSha256, [], [new("file-encoding", "The file is not valid UTF-8 text.")]);
        }
        if (text.Length > 0 && text[0] == '﻿')
            text = text[1..];
        if (text.Contains('\0'))
            return Incompatible(fileSha256, [], [new("file-binary", "The file contains NUL characters and is not delimited text.")]);

        List<JournalFileSourceRow> records;
        try
        {
            records = ReadRecords(text, profile.Delimiter, ct);
        }
        catch (FormatException ex)
        {
            return Incompatible(fileSha256, [], [new("file-malformed", ex.Message)]);
        }
        if (records.Count == 0)
            return Incompatible(fileSha256, [], [new("file-empty", "The file has no header row.")]);

        var headers = records[0].Cells.Select(cell => cell.Trim()).ToArray();
        var duplicateHeaders = headers.GroupBy(header => header, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        foreach (var duplicate in duplicateHeaders)
            fileIssues.Add(new("column-duplicate", $"Column '{duplicate}' appears more than once; the mapping would be ambiguous.", 1, null, duplicate));
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Length; i++)
            index.TryAdd(headers[i], i);
        var required = RequiredColumns(profile).Concat(OptionalColumns(profile)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var column in required.Where(column => !index.ContainsKey(column)))
            fileIssues.Add(new("column-missing", $"The profile maps column '{column}', which the file does not have. The source schema no longer matches this profile revision.", 1, null, column));
        var used = required.ToHashSet(StringComparer.Ordinal);
        var notCarried = headers.Where(header => header.Length > 0 && !used.Contains(header)).Distinct(StringComparer.Ordinal).ToArray();
        if (fileIssues.Count > 0)
            return Incompatible(fileSha256, headers, fileIssues, notCarried, records.Count - 1);

        var mappings = profile.AccountMappings
            .GroupBy(mapping => mapping.ExternalAccount.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().AccountPath.Trim(), StringComparer.Ordinal);
        var unattributed = new List<JournalFileSourceRow>();
        var groups = new Dictionary<string, List<(JournalFileSourceRow Row, ParsedLine? Line, List<JournalFileImportIssueDto> Issues)>>(StringComparer.Ordinal);
        var unmapped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in records.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            if (row.Cells.All(string.IsNullOrWhiteSpace))
                continue;
            var idIndex = index[profile.JournalIdColumn];
            var journalId = idIndex < row.Cells.Count ? row.Cells[idIndex].Trim() : "";
            var validId = journalId.Length > 0 && journalId.Length <= MaxExternalIdLength && !journalId.Any(char.IsControl);
            if (row.Cells.Count != headers.Length)
            {
                var widthIssue = new JournalFileImportIssueDto("row-width",
                    $"Row has {row.Cells.Count} cells; the header has {headers.Length}. Its journal cannot be accepted without this row.",
                    row.RowNumber, validId ? journalId : null);
                if (validId)
                {
                    if (!groups.TryGetValue(journalId, out var widthList))
                        groups[journalId] = widthList = [];
                    widthList.Add((row, null, [widthIssue]));
                }
                else
                {
                    fileIssues.Add(widthIssue);
                    unattributed.Add(row);
                }
                continue;
            }
            string Cell(string column) => row.Cells[index[column]].Trim();
            if (!validId)
            {
                fileIssues.Add(new("journal-id-invalid", "Every row needs a journal identifier of at most 200 printable characters; it is the stable source identity.",
                    row.RowNumber, null, profile.JournalIdColumn));
                unattributed.Add(row);
                continue;
            }
            var issues = new List<JournalFileImportIssueDto>();
            var line = ParseLine(profile, row, Cell, journalId, mappings, issues, unmapped);
            if (!groups.TryGetValue(journalId, out var list))
                groups[journalId] = list = [];
            list.Add((row, line, issues));
        }
        if (records.Count - 1 > MaxDataRows)
            return Incompatible(fileSha256, headers, [new("file-too-many-rows", $"The file has more than {MaxDataRows} data rows; split it by period.")], notCarried, records.Count - 1);

        if (groups.Count > MaxJournals)
            return Incompatible(fileSha256, headers, [new("file-too-many-journals", $"The file has more than {MaxJournals} journals; split it by period so each acceptance stays reviewable.")], notCarried, records.Count - 1);
        var journals = groups.Select(pair => BuildJournal(pair.Key, pair.Value)).ToList();
        // The ledger matches posting keys case-insensitively, so identities that differ only by case
        // would collide at posting. Both journals are rejected instead of one silently shadowing the other.
        foreach (var clash in journals.GroupBy(journal => journal.ExternalJournalId, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).ToArray())
            foreach (var journal in clash.ToArray())
                journals[journals.IndexOf(journal)] = journal with
                {
                    Issues = [.. journal.Issues, new("journal-id-case-collision", $"Journal identifiers {string.Join(", ", clash.Select(j => j.ExternalJournalId))} differ only by letter case and cannot be told apart by the ledger.", null, journal.ExternalJournalId)]
                };
        return new(fileSha256, true, records.Count - 1, headers, journals.ToArray(), fileIssues, unattributed, unmapped.ToArray(), notCarried);
    }

    /// <summary>
    /// The source rows of every rejected journal (and unattributed rejected row), as delimited text
    /// with two appended diagnostic columns. Cells are formula-neutralised because this file is meant
    /// to be opened and corrected in a spreadsheet; only the rejected rows are resubmitted.
    /// </summary>
    public static string BuildRejectedRowsCsv(IReadOnlyList<string> headers,
        IEnumerable<(IReadOnlyList<JournalFileSourceRow> Rows, IReadOnlyList<JournalFileImportIssueDto> Issues)> rejected,
        IReadOnlyList<JournalFileImportIssueDto> fileIssues, IReadOnlyList<JournalFileSourceRow> unattributed, char delimiter = ',')
    {
        var separator = delimiter.ToString();
        string Escape(string? value)
        {
            var escaped = SpreadsheetFormulaGuard.EscapeCsvCell(value);
            return delimiter is '|' && escaped.Contains('|') && !escaped.StartsWith('"')
                ? $"\"{escaped.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : escaped;
        }
        var builder = new StringBuilder();
        builder.Append(string.Join(separator, headers.Append(IssueColumnCodes).Append(IssueColumnMessages).Select(Escape))).Append("\r\n");
        void Write(JournalFileSourceRow row, IEnumerable<JournalFileImportIssueDto> issues)
        {
            var applicable = issues.Where(issue => issue.RowNumber is null || issue.RowNumber == row.RowNumber).ToArray();
            var cells = row.Cells.Concat([
                string.Join(' ', applicable.Select(issue => issue.Code).Distinct(StringComparer.Ordinal)),
                string.Join(" | ", applicable.Select(issue => issue.Message).Distinct(StringComparer.Ordinal))]);
            builder.Append(string.Join(separator, cells.Select(Escape))).Append("\r\n");
        }
        foreach (var row in unattributed.OrderBy(row => row.RowNumber))
            Write(row, fileIssues.Where(issue => issue.RowNumber == row.RowNumber));
        foreach (var (rows, issues) in rejected)
            foreach (var row in rows.OrderBy(row => row.RowNumber))
                Write(row, issues);
        return builder.ToString();
    }

    private sealed record ParsedLine(JournalFileImportLineDto Line, DateOnly? Date, string? Currency, string? JournalMemo);

    private static ParsedLine? ParseLine(JournalFileImportProfileDto profile, JournalFileSourceRow row, Func<string, string> cell,
        string journalId, IReadOnlyDictionary<string, string> mappings, List<JournalFileImportIssueDto> issues, SortedSet<string> unmapped)
    {
        void Issue(string code, string message, string? column) => issues.Add(new(code, message, row.RowNumber, journalId, column));
        if (row.Cells.Any(value => value.Length > MaxCellCharacters))
            Issue("cell-too-long", $"A cell exceeds {MaxCellCharacters} characters.", null);
        foreach (var column in RequiredColumns(profile).Concat(OptionalColumns(profile)).Where(column => cell(column).Any(char.IsControl)))
            Issue("cell-control-character", "The cell contains control characters (for example tabs or line breaks), which are not accepted in mapped fields.", column);
        if (profile.SchemaVersionColumn is { } versionColumn && !string.Equals(cell(versionColumn), profile.RequiredSchemaVersion, StringComparison.Ordinal))
            Issue("schema-version-mismatch", $"Row declares schema '{cell(versionColumn)}'; this profile reads only '{profile.RequiredSchemaVersion}'. Rows are never reinterpreted under a different schema.", versionColumn);

        DateOnly? date = null;
        var rawDate = cell(profile.AccountingDateColumn);
        if (rawDate.Length == 0)
            Issue("accounting-date-missing", "The accounting date is blank; it is never defaulted.", profile.AccountingDateColumn);
        else if (DateOnly.TryParseExact(rawDate, profile.DateFormats.ToArray(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            date = parsedDate;
        else
            Issue("accounting-date-invalid", $"'{rawDate}' does not match the profile's date formats ({string.Join(", ", profile.DateFormats)}).", profile.AccountingDateColumn);

        string? currency = null;
        if (profile.CurrencyColumn is { Length: > 0 } currencyColumn)
        {
            if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(cell(currencyColumn), out var raw, out var refusal))
                Issue("currency-minor-unit", refusal!, currencyColumn);
            else if (raw is null)
                Issue("currency-missing", "The currency is blank; amounts are never assumed to be in any currency.", currencyColumn);
            else if (!CurrencyPattern.IsMatch(raw))
                Issue("currency-invalid", $"'{raw}' is not a three-letter ISO 4217 code.", currencyColumn);
            else
                currency = raw;
        }
        else
            currency = profile.FixedCurrency; // Normalized and checked with the profile.

        var external = cell(profile.AccountColumn);
        string? path = null;
        if (external.Length == 0)
            Issue("account-missing", "The account is blank.", profile.AccountColumn);
        else if (mappings.TryGetValue(external, out var mapped))
            path = mapped;
        else
        {
            unmapped.Add(external);
            Issue("account-unmapped", $"External account '{external}' has no mapping in this profile revision. Accounts are never matched by name similarity.", profile.AccountColumn);
        }

        AccountingTemplateLineSideDto? side = null;
        decimal amount = 0m;
        if (profile.AmountConvention == JournalFileAmountConventionDto.DebitCreditColumns)
        {
            var debit = ParseAmount(profile, cell(profile.DebitColumn!), profile.DebitColumn!, Issue);
            var credit = ParseAmount(profile, cell(profile.CreditColumn!), profile.CreditColumn!, Issue);
            if (debit is < 0m || credit is < 0m)
                Issue("amount-negative-in-side-column", "Debit and credit columns must not hold negative amounts; the side is given by the column.", null);
            else if (debit is null && credit is null && issues.All(issue => !issue.Code.StartsWith("amount-", StringComparison.Ordinal)))
                Issue("amount-missing", "Both the debit and credit cells are blank.", null);
            else if (debit is > 0m && credit is > 0m)
                Issue("amount-both-sides", "A line holds both a debit and a credit; split it into two lines in the source.", null);
            else if (debit is > 0m)
                (side, amount) = (AccountingTemplateLineSideDto.Debit, debit.Value);
            else if (credit is > 0m)
                (side, amount) = (AccountingTemplateLineSideDto.Credit, credit.Value);
            else if (debit is not null || credit is not null)
                Issue("amount-zero", "A zero-amount line has no accounting effect and is not imported.", null);
        }
        else
        {
            var signed = ParseAmount(profile, cell(profile.AmountColumn!), profile.AmountColumn!, Issue);
            if (signed is null && issues.All(issue => !issue.Code.StartsWith("amount-", StringComparison.Ordinal)))
                Issue("amount-missing", "The amount cell is blank; blank is not zero.", profile.AmountColumn);
            else if (signed == 0m)
                Issue("amount-zero", "A zero-amount line has no accounting effect and is not imported.", profile.AmountColumn);
            else if (signed is { } value)
            {
                var positiveIsDebit = profile.AmountConvention == JournalFileAmountConventionDto.SignedAmountDebitPositive;
                side = value > 0m == positiveIsDebit ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit;
                amount = Math.Abs(value);
            }
        }

        var memo = profile.LineMemoColumn is { Length: > 0 } memoColumn ? NullIfBlank(cell(memoColumn)) : null;
        var journalMemo = profile.JournalMemoColumn is { Length: > 0 } journalMemoColumn ? NullIfBlank(cell(journalMemoColumn)) : null;
        return side is null ? null : new(new(row.RowNumber, external, path, side.Value, amount, memo), date, currency, journalMemo);
    }

    private static decimal? ParseAmount(JournalFileImportProfileDto profile, string raw, string column,
        Action<string, string, string?> issue)
    {
        if (raw.Length == 0)
            return null;
        var pattern = profile.DecimalStyle == JournalFileDecimalStyleDto.CommaDecimal ? CommaAmount : PointAmount;
        if (!pattern.IsMatch(raw))
        {
            issue("amount-format", $"'{raw}' is not a plain decimal in the profile's notation (no thousands separators, currency symbols, parentheses or exponents).", column);
            return null;
        }
        if (raw.Count(char.IsAsciiDigit) > MaxSignificantDigits)
        {
            issue("amount-precision", $"'{raw}' has more than {MaxSignificantDigits} digits and cannot be held exactly; it is not rounded.", column);
            return null;
        }
        var normalized = profile.DecimalStyle == JournalFileDecimalStyleDto.CommaDecimal ? raw.Replace(',', '.') : raw;
        if (!decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            issue("amount-range", $"'{raw}' is outside the representable decimal range.", column);
            return null;
        }
        return value;
    }

    private static StagedJournalFileJournal BuildJournal(string journalId,
        List<(JournalFileSourceRow Row, ParsedLine? Line, List<JournalFileImportIssueDto> Issues)> rows)
    {
        var issues = rows.SelectMany(row => row.Issues).ToList();
        var parsed = rows.Where(row => row.Line is not null).Select(row => row.Line!).ToArray();
        var dates = rows.Select(row => row.Line?.Date).Where(date => date is not null).Distinct().ToArray();
        var currencies = parsed.Select(line => line.Currency).Where(currency => currency is not null).Distinct(StringComparer.Ordinal).ToArray();
        // A refused minor-unit line has no accepted currency, so the journal has no single one to total in.
        var oneCurrency = currencies.Length == 1 && !issues.Any(issue => issue.Code == "currency-minor-unit");
        if (dates.Length > 1)
            issues.Add(new("journal-date-mismatch", "Lines of one journal carry different accounting dates.", null, journalId));
        if (currencies.Length > 1)
            issues.Add(new("journal-mixed-currency", $"One journal carries lines in {string.Join(", ", currencies)}; each currency must balance in its own journal and amounts in different currencies are never combined.", null, journalId));
        var lines = parsed.Select(line => line.Line).ToArray();
        // Amounts in different (or unknown) currencies are never added together.
        decimal? debits = oneCurrency ? lines.Where(line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(line => line.Amount) : null;
        decimal? credits = oneCurrency ? lines.Where(line => line.Side == AccountingTemplateLineSideDto.Credit).Sum(line => line.Amount) : null;
        if (issues.Count == 0)
        {
            if (lines.Length < 2)
                issues.Add(new("journal-too-few-lines", "A journal needs at least two lines.", null, journalId));
            else if (debits != credits)
                issues.Add(new("journal-unbalanced", $"Debits {Format(debits!.Value)} do not equal credits {Format(credits!.Value)}; the difference is {Format(debits.Value - credits.Value)}. Unbalanced journals are never accepted or plugged.", null, journalId));
        }
        var date = dates.Length == 1 ? dates[0] : null;
        var currency = oneCurrency ? currencies[0] : null;
        var memos = parsed.Select(line => line.JournalMemo).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var memo = memos.Length == 0 ? null : string.Join(" / ", memos);
        return new(journalId, date, currency, memo, lines, issues, debits, credits,
            ContentHash(journalId, date, currency, memo, lines), rows.Select(row => row.Row).ToArray());
    }

    /// <summary>
    /// Hash of the source economics only: date, currency, memo and each line's external account,
    /// side, amount and memo, independent of row order, file name and the Meridian account mapping.
    /// A changed mapping is therefore not mistaken for a changed source journal.
    /// </summary>
    public static string ContentHash(string journalId, DateOnly? date, string? currency, string? memo,
        IEnumerable<JournalFileImportLineDto> lines)
    {
        var canonical = lines
            .Select(line => string.Join('\u001f', line.ExternalAccount, line.Side.ToString(), Format(line.Amount), line.Memo ?? ""))
            .OrderBy(value => value, StringComparer.Ordinal);
        return Sha256Digest.ComputeUtf8(string.Join('\u001e',
            new[] { "journal-content.v1", journalId, date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", currency ?? "", memo ?? "" }
                .Concat(canonical)));
    }

    /// <summary>Invariant decimal text without insignificant trailing zeros (100.00 and 100 are the same amount).</summary>
    public static string Format(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> RequiredColumns(JournalFileImportProfileDto profile)
        => new[]
            {
                profile.JournalIdColumn, profile.AccountingDateColumn, profile.AccountColumn, profile.DebitColumn,
                profile.CreditColumn, profile.AmountColumn, profile.CurrencyColumn, profile.SchemaVersionColumn
            }
            .Where(column => !string.IsNullOrWhiteSpace(column)).Select(column => column!.Trim())
            .Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> OptionalColumns(JournalFileImportProfileDto profile)
        => new[] { profile.JournalMemoColumn, profile.LineMemoColumn }
            .Where(column => !string.IsNullOrWhiteSpace(column)).Select(column => column!.Trim());

    private static JournalFileStagingResult Incompatible(string fileSha256, IReadOnlyList<string> headers,
        IReadOnlyList<JournalFileImportIssueDto> issues, IReadOnlyList<string>? notCarried = null, int rows = 0)
        => new(fileSha256, false, Math.Max(rows, 0), headers, [], issues, [], [], notCarried ?? []);

    private static string? NullIfBlank(string value) => value.Length == 0 ? null : value;

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"The journal import profile must state {name}.");
    }

    /// <summary>RFC 4180 reader with quoted delimiters, quotes and line breaks, bounded in rows, columns and cell length.</summary>
    private static List<JournalFileSourceRow> ReadRecords(string text, char delimiter, CancellationToken ct)
    {
        var records = new List<JournalFileSourceRow>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var physicalLine = 1;
        var recordStart = 1;
        var fieldStarted = false;
        var afterQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                        afterQuote = true;
                    }
                }
                else
                {
                    if (c == '\n')
                        physicalLine++;
                    cell.Append(c);
                }
            }
            else if (afterQuote && c != delimiter && c is not ('\r' or '\n'))
            {
                throw new FormatException($"Line {physicalLine} has text after a closing quote; the cell cannot be read unambiguously.");
            }
            else if (c == '"' && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
            }
            else if (c == delimiter)
            {
                EndCell();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                EndRecord();
                physicalLine++;
                recordStart = physicalLine;
            }
            else
            {
                cell.Append(c);
                fieldStarted = true;
            }
            if (cell.Length > MaxCellCharacters * 4)
                throw new FormatException($"A cell starting on line {recordStart} is unreasonably long; check for an unterminated quote.");
        }
        if (inQuotes)
            throw new FormatException($"A quoted cell starting on line {recordStart} is never closed.");
        if (cell.Length > 0 || cells.Count > 0)
            EndRecord();
        return records;

        void EndCell()
        {
            cells.Add(cell.ToString());
            cell.Clear();
            fieldStarted = false;
            afterQuote = false;
            if (cells.Count > MaxColumns)
                throw new FormatException($"Line {recordStart} has more than {MaxColumns} columns.");
        }

        void EndRecord()
        {
            EndCell();
            ct.ThrowIfCancellationRequested();
            records.Add(new(recordStart, cells.ToArray()));
            cells.Clear();
            if (records.Count > MaxDataRows + 1)
                throw new FormatException($"The file has more than {MaxDataRows} data rows; split it by period.");
        }
    }
}
