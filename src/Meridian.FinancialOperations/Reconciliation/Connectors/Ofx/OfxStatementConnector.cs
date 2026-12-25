using System.Text;
using System.Xml;
using Meridian.Contracts.Integrity;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;

/// <summary>
/// OFX statement connector covering bank statements (cash transactions + ledger balance)
/// and investment statements (buys/sells + positions), OFX 1.x SGML and 2.x XML alike.
/// Entries are flattened to tag pseudo-columns and mapped through the same declarative
/// profiles as CSV, so operators can remap or reclassify OFX activity without a release.
/// </summary>
public sealed class OfxStatementConnector(
    StatementMappingProfileCatalog catalog,
    StatementIngressLimits? ingressLimits = null) : IStatementConnector
{
    private readonly StatementIngressLimits _limits = ingressLimits ?? StatementIngressLimits.Default;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public const string ConnectorId = "ofx";

    public StatementConnectorDescriptor Descriptor { get; } = new(
        ConnectorId,
        "OFX / QFX statement",
        [".ofx", ".qfx"],
        SupportsFileImport: true,
        SupportsRemoteFetch: false,
        RequiresMappingProfile: true,
        DefaultProfileId: StatementBuiltInProfiles.OfxBankV1ProfileId);

    public bool CanHandle(StatementSourceDocument document)
    {
        var extension = Path.GetExtension(document.FileName);
        if (Descriptor.FileExtensions.Any(candidate => string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Sniffing may end in the middle of a UTF-8 sequence. Latin-1 maps bytes losslessly;
        // it is only used to recognize ASCII OFX markers, never to decode statement values.
        return OfxDocumentParser.LooksLikeOfx(Encoding.Latin1.GetString(SniffSpan(document)));
    }

    public async Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
    {
        var issues = new List<StatementParseIssue>();
        var profileId = string.IsNullOrWhiteSpace(document.MappingProfileId)
            ? Descriptor.DefaultProfileId!
            : document.MappingProfileId.Trim();
        // Refuse before decoding, as camt.053, BAI2 and IB Flex already do. StatementImportService
        // checks this cap too, but ParseAsync is public connector API reached directly by in-process
        // callers and by these tests, and the decode below materializes the whole payload as a UTF-16
        // string: a document whose single leaf is enormous stays under the node, entry and depth bounds
        // while allocating twice its byte size. The bound has to be checked where the allocation is.
        if (document.Content.Length > _limits.MaxDocumentBytes)
        {
            issues.Add(_limits.DocumentTooLarge(document.Content.Length));
            return EmptyResult(profileId, issues);
        }

        var profile = await catalog.FindAsync(profileId, ct).ConfigureAwait(false);
        if (profile is null)
        {
            issues.Add(StatementParseIssue.Error("PROFILE_NOT_FOUND", $"Mapping profile '{profileId}' is not registered."));
            return EmptyResult(profileId, issues);
        }

        if (!string.Equals(profile.Format, StatementMappingProfileDocument.OfxFormat, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(StatementParseIssue.Error(
                "PROFILE_FORMAT_MISMATCH",
                $"Mapping profile '{profile.ProfileId}' targets format '{profile.Format}', not OFX."));
            return EmptyResult(profileId, issues);
        }

        string content;
        try
        {
            content = StrictUtf8.GetString(document.Content.Span);
        }
        catch (DecoderFallbackException)
        {
            issues.Add(StatementParseIssue.Error("OFX_INVALID_UTF8",
                "The OFX statement contains invalid UTF-8 bytes; legacy encodings are not supported. Obtain a UTF-8 export."));
            return EmptyResult(profileId, issues);
        }

        if (EncodingDeclarationIssue(content) is { } encodingIssue)
        {
            issues.Add(encodingIssue);
            return EmptyResult(profileId, issues);
        }

        if (!OfxDocumentParser.LooksLikeOfx(content))
        {
            issues.Add(StatementParseIssue.Error("NOT_OFX", "The file does not look like an OFX 1.x or 2.x statement."));
            return EmptyResult(profileId, issues);
        }

        // Bounded here rather than after the parse returns: the node tree and the flattened entry
        // dictionaries are both built by Parse, so a check on the result would run after the allocation
        // it exists to prevent. An entry-heavy OFX file fits well inside the 20 MiB document cap.
        //
        // The aggregate budget is MaxDocumentEntries, not MaxRecords. Parse flattens one dictionary per
        // aggregate and StatementRecordMapper then rejects some of them, so aggregates and retained
        // records are different counts - passing MaxRecords here refused a document whose canonical rows
        // sat inside the operator's allowance because its rejected aggregates did not. The record cap is
        // charged where a record is appended, below.
        var ofx = OfxDocumentParser.Parse(
            content,
            _limits.MaxDocumentEntries,
            _limits.MaxNestingDepth,
            _limits.MaxParseNodes,
            out var bound);
        if (bound != OfxParseBound.None)
        {
            issues.Add(bound switch
            {
                OfxParseBound.NestingTooDeep => _limits.NestingTooDeep(),
                OfxParseBound.TooManyNodes => _limits.TooManyNodes(),
                _ => _limits.TooManyEntries(),
            });
            return EmptyResult(profileId, issues);
        }

        if (ofx.Entries.Count == 0)
        {
            issues.Add(StatementParseIssue.Warning(
                "NO_RECORDS",
                "The OFX file contains no bank transactions, balances, investment activity, or positions."));
        }

        // The "columns" of an OFX statement are the union of tags across flattened entries.
        var detectedColumns = ofx.Entries
            .SelectMany(static entry => entry.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var columnMappings = StatementColumnConfidenceScorer.MapColumns(detectedColumns, profile);
        var fingerprint = new StatementFormatFingerprint(
            Sha256Digest.Compute(document.Content.Span),
            detectedColumns.Select(static tag => tag.ToLowerInvariant()).ToArray(),
            "ofx");

        var fieldByColumn = new Dictionary<string, StatementCanonicalField>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in columnMappings)
        {
            if (mapping.CanonicalField is { } canonical)
            {
                fieldByColumn[mapping.SourceColumn] = canonical;
            }
        }

        var activityCodeMap = StatementRecordMapper.BuildActivityCodeMap(profile);
        var reportedUnknownCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<StatementCanonicalRecord>();
        var bankIdentities = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicates = new Dictionary<int, int>();
        for (var index = 0; index < ofx.Entries.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = ofx.Entries[index];
            var mappedValues = new Dictionary<StatementCanonicalField, string>();
            foreach (var (tag, value) in entry)
            {
                if (fieldByColumn.TryGetValue(tag, out var canonical))
                {
                    mappedValues.TryAdd(canonical, value);
                }
            }

            var record = StatementRecordMapper.MapRecord(
                mappedValues, profile, activityCodeMap, index + 1, issues, reportedUnknownCodes, requireInvariantNumbers: true,
                retainedReplay: document.RetainedReplay);
            if (record is not null)
            {
                // Charged on the append, on what the entry actually produced. MapRecord returns null for
                // an entry it rejects, so an aggregate count could only ever over-charge.
                if (records.Count + duplicates.Count >= _limits.MaxRecords)
                {
                    issues.Add(_limits.TooManyRecords());
                    return EmptyResult(profileId, issues);
                }

                // An OFX bank FITID identifies a movement within this statement's one account.
                // Other aggregate types (including related investment legs) need their own rules.
                if (entry[OfxDocumentParser.AggregateColumn].Equals("STMTTRN", StringComparison.OrdinalIgnoreCase) &&
                    entry.TryGetValue("FITID", out var fitId) && !string.IsNullOrWhiteSpace(fitId) &&
                    !bankIdentities.TryAdd(fitId.Trim(), index))
                {
                    var first = bankIdentities[fitId.Trim()];
                    var prior = ofx.Entries[first];
                    if (record.ExternalTransactionId != fitId.Trim() || entry.Count != prior.Count ||
                        entry.Any(pair => !prior.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    {
                        issues.Add(StatementParseIssue.Error("OFX_CONFLICTING_FITID",
                            "A repeated bank transaction identifier has inconsistent evidence. Verify the original statement.",
                            index + 1, "FITID"));
                        return EmptyResult(profileId, issues);
                    }
                    duplicates.Add(index + 1, first + 1);
                    continue;
                }
                records.Add(record);
            }

            // Entry count is bounded by MaxDocumentEntries inside OfxDocumentParser.Parse, so this loop
            // runs a bounded number of times - but each pass can retain up to two diagnostics for a row
            // that produces no record, so the issue list is bounded at a multiple of that allowance
            // rather than by it. Diagnostics are retained evidence and get their own ceiling.
            if (issues.Count > _limits.MaxDiagnostics)
            {
                issues.Add(_limits.TooManyDiagnostics());
                break;
            }
        }

        if (ofx.StatementCount > 1)
        {
            issues.Add(StatementParseIssue.Error(
                "OFX_MULTIPLE_STATEMENTS", "An OFX import must contain one statement section; split statements before importing."));
        }

        if (records.Select(static record => record.Account.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
        {
            issues.Add(StatementParseIssue.Error(
                "OFX_MULTIPLE_ACCOUNTS", "An OFX import must contain one authoritative account; split statements by account before importing."));
        }

        return new StatementParseResult(
            ConnectorId,
            profile.ProfileId,
            detectedColumns,
            columnMappings,
            records,
            issues,
            fingerprint)
        {
            BankDuplicates = duplicates,
            ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForProfile(ConnectorId, profile)
        };
    }

    private static ReadOnlySpan<byte> SniffSpan(StatementSourceDocument document)
    {
        var span = document.Content.Span;
        return span.Length > 512 ? span[..512] : span;
    }

    private static StatementParseIssue? EncodingDeclarationIssue(string content)
    {
        static StatementParseIssue Unsupported(string detail) =>
            StatementParseIssue.Error("OFX_UNSUPPORTED_ENCODING", detail);

        if (content.Contains('\0'))
            return Unsupported("The OFX statement contains NUL characters and cannot be interpreted as a supported text encoding.");

        var firstTag = content.IndexOf('<');
        var header = firstTag < 0 ? content : content[..firstTag];
        string? encoding = null;
        string? charset = null;
        using (var lines = new StringReader(header))
        {
            while (lines.ReadLine() is { } line)
            {
                var separator = line.IndexOf(':');
                var key = (separator < 0 ? line : line[..separator]).Trim();
                if (!key.Equals("ENCODING", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = separator < 0 ? string.Empty : line[(separator + 1)..].Trim();
                if (key.Equals("ENCODING", StringComparison.OrdinalIgnoreCase))
                {
                    if (encoding is not null)
                        return Unsupported("Duplicate OFX ENCODING declarations cannot be interpreted safely.");
                    encoding = value;
                }
                else
                {
                    if (charset is not null)
                        return Unsupported("Duplicate OFX CHARSET declarations cannot be interpreted safely.");
                    charset = value;
                }
            }
        }

        if (encoding is not null || charset is not null)
        {
            if (!string.Equals(encoding, "USASCII", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(charset, "1252", StringComparison.OrdinalIgnoreCase))
                return Unsupported("Unsupported or incomplete OFX ENCODING/CHARSET declaration; obtain a UTF-8 export.");

            if (content.Any(static character => character > '\x7f'))
                return Unsupported("OFX USASCII/1252 declarations are supported only for ASCII-only content; legacy decoding is not supported.");
        }

        // Inspect every processing instruction, not just the first one: the tolerant OFX parser
        // ignores them, including misplaced or duplicate XML declarations. Skip comments, CDATA,
        // quoted tag attributes and PI data so their text cannot impersonate a declaration.
        var index = firstTag;
        while (index >= 0 && index < content.Length)
        {
            if (content.AsSpan(index).StartsWith("<!--", StringComparison.Ordinal)
                || content.AsSpan(index).StartsWith("<![CDATA[", StringComparison.Ordinal))
            {
                var terminator = content.AsSpan(index).StartsWith("<!--", StringComparison.Ordinal) ? "-->" : "]]>";
                var end = content.IndexOf(terminator, index + 4, StringComparison.Ordinal);
                if (end < 0)
                    return Unsupported("Unterminated OFX comment or CDATA prevents safe encoding admission.");
                index = content.IndexOf('<', end + terminator.Length);
                continue;
            }

            if (content.AsSpan(index).StartsWith("<?", StringComparison.Ordinal))
            {
                var end = content.IndexOf("?>", index + 2, StringComparison.Ordinal);
                if (end < 0)
                    return Unsupported("An OFX processing instruction is incomplete.");

                var isXmlTarget = false;
                if (content.AsSpan(index).StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
                {
                    var next = index + 5;
                    isXmlTarget = next == end || content[next] is ' ' or '\t' or '\r' or '\n' or '?';
                    // A name continuation makes this another PI, not the reserved "xml" target.
                    // Do not validate its remaining characters: the OFX parser ignores other PIs.
                    // An invalid immediate delimiter is ambiguous, so refuse instead of guessing.
                    if (!isXmlTarget && !IsXmlNameChar(content, next))
                        return Unsupported("The XML processing instruction target is malformed.");
                }
                if (isXmlTarget)
                {
                    if (index != (content.StartsWith('\uFEFF') ? 1 : 0))
                        return Unsupported("An XML declaration must appear once at the beginning of the OFX document.");
                    if (encoding is not null || charset is not null)
                        return Unsupported("Combined OFX and XML encoding declarations cannot be interpreted safely.");
                    if (end - index > 4096)
                        return Unsupported("The XML encoding declaration is too long.");

                    try
                    {
                        using var reader = XmlReader.Create(new StringReader(content[index..(end + 2)] + "<root/>"),
                            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                        if (!reader.Read() || reader.NodeType != XmlNodeType.XmlDeclaration)
                            return Unsupported("The XML encoding declaration is malformed.");
                        var xmlEncoding = reader.GetAttribute("encoding");
                        if (xmlEncoding is not null && !string.Equals(xmlEncoding, "UTF-8", StringComparison.OrdinalIgnoreCase))
                            return Unsupported("The XML declaration specifies an unsupported encoding; obtain a UTF-8 export.");
                    }
                    catch (XmlException)
                    {
                        return Unsupported("The XML encoding declaration is malformed.");
                    }
                }

                index = content.IndexOf('<', end + 2);
                continue;
            }

            var cursor = index + 1;
            char quote = '\0';
            for (; cursor < content.Length; cursor++)
            {
                var character = content[cursor];
                if (quote != '\0')
                {
                    if (character == quote)
                        quote = '\0';
                }
                else if (character is '\'' or '"')
                    quote = character;
                else if (character == '>')
                    break;
                else if (character == '<')
                    return Unsupported("Malformed OFX markup prevents safe encoding admission.");
            }

            index = cursor < content.Length ? content.IndexOf('<', cursor + 1) : -1;
        }

        return null;
    }

    // XML 1.0 NameChar, including the supplementary-plane range through U+EFFFF.
    // XmlConvert.VerifyName on this runtime rejects valid supplementary-plane names.
    private static bool IsXmlNameChar(string content, int index)
    {
        if (!Rune.TryGetRuneAt(content, index, out var rune))
            return false;
        var value = rune.Value;
        return value is ':' or '_' or '-' or '.'
            or >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z'
            or 0xB7 or >= 0xC0 and <= 0xD6 or >= 0xD8 and <= 0xF6
            or >= 0xF8 and <= 0x2FF or >= 0x300 and <= 0x36F
            or >= 0x370 and <= 0x37D or >= 0x37F and <= 0x1FFF
            or >= 0x200C and <= 0x200D or >= 0x203F and <= 0x2040
            or >= 0x2070 and <= 0x218F or >= 0x2C00 and <= 0x2FEF
            or >= 0x3001 and <= 0xD7FF or >= 0xF900 and <= 0xFDCF
            or >= 0xFDF0 and <= 0xFFFD or >= 0x10000 and <= 0xEFFFF;
    }

    private static StatementParseResult EmptyResult(string? profileId, IReadOnlyList<StatementParseIssue> issues)
        => new(ConnectorId, profileId, [], [], [], issues, new StatementFormatFingerprint(string.Empty, [], "ofx"));
}
