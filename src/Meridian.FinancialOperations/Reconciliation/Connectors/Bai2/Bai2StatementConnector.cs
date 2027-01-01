using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Core.ReferenceData;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;

/// <summary>
/// BAI2 (Cash Management Balance Reporting) connector. Reads the group as-of date and currency,
/// each account's closing ledger balance (status code 015), and every transaction-detail (16) record,
/// signing amounts by BAI type-code class (100–399 credit, 400–799 debit). Amounts are expressed in
/// the currency's minor units (cents) per the BAI2 convention and scaled to major units. This lets
/// institutional bank cash statements reconcile without hand-conversion to CSV.
/// </summary>
/// <remarks>
/// Parsing is streamed and bounded (PRD-010). The payload is never decoded to one string and split into
/// a whole-file line array; the reader walks the bytes once and decodes a single line at a time, so peak
/// memory tracks the longest line rather than the file. The byte, record, and line-length bounds in
/// <see cref="StatementIngressLimits"/> are enforced during that walk, so a hostile payload is refused
/// partway through rather than after it has already been expanded in memory.
/// </remarks>
public sealed class Bai2StatementConnector : IStatementConnector
{
    public const string ConnectorId = "bai2";
    private const string ClosingLedgerStatusCode = "015";
    internal const string ClosingAvailableStatusCode = "045";
    private const string OpeningLedgerStatusCode = "010";

    private readonly StatementIngressLimits _limits;
    private readonly string _ledgerStatusCode;
    private readonly string? _availableStatusCode;

    public Bai2StatementConnector()
        : this(StatementIngressLimits.Default)
    {
    }

    public Bai2StatementConnector(StatementIngressLimits limits)
        : this(limits, StatementBalanceRole.Closing)
    {
    }

    /// <summary>
    /// Creates a connector that emits the closing ledger balance (015, falling back to 045; the default used
    /// by every reconciliation run) or, only when explicitly requested, the opening ledger balance (010).
    /// Opening available cash (040) cannot establish the opening booked balance.
    /// </summary>
    public Bai2StatementConnector(StatementIngressLimits limits, StatementBalanceRole balanceRole)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
        (_ledgerStatusCode, _availableStatusCode) = balanceRole switch
        {
            StatementBalanceRole.Closing => (ClosingLedgerStatusCode, ClosingAvailableStatusCode),
            StatementBalanceRole.Opening => (OpeningLedgerStatusCode, null),
            _ => throw new ArgumentOutOfRangeException(nameof(balanceRole))
        };
    }

    public StatementConnectorDescriptor Descriptor { get; } = new(
        ConnectorId,
        "BAI2 cash management statement",
        [".bai", ".bai2"],
        SupportsFileImport: true,
        SupportsRemoteFetch: false,
        RequiresMappingProfile: false,
        DefaultProfileId: null);

    public StatementDocumentMatch Match(StatementSourceDocument document) =>
        CanHandle(document) ? StatementDocumentMatch.Structure : StatementDocumentMatch.None;

    public bool CanHandle(StatementSourceDocument document)
    {
        // BAI2 files begin with a "01," File Header record. Content-sniff so a .txt export is routed
        // here rather than to the CSV catch-all.
        var text = Sniff(document).TrimStart();
        return text.StartsWith("01,", StringComparison.Ordinal);
    }

    public Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
    {
        var issues = new List<StatementParseIssue>();

        // Byte cap before anything else. The workstation upload endpoint and the CLI each cap their own
        // input, but a StatementSourceDocument also reaches this connector from a scheduled fetch and from
        // in-process callers, so the connector cannot assume an earlier gate ran.
        if (document.Content.Length > _limits.MaxDocumentBytes)
        {
            issues.Add(_limits.DocumentTooLarge(document.Content.Length));
            return Task.FromResult(EmptyResult(issues));
        }

        var records = new List<StatementCanonicalRecord>();

        var groupCurrency = string.Empty;
        DateOnly? asOfDate = null;
        string? account = null;
        var accountCurrency = groupCurrency;
        var rowNumber = 0;
        // Its own bound, not a MaxRecords derivation. This was MaxRecords * 2 + 4, copied from
        // CsvStatementConnector where it is correct - a CSV's envelope is one header row, so 2R+4 always
        // clears R+1. BAI2's envelope is six lines before any record exists (01/02/03/49/98/99) and grows
        // by two per extra account and two per extra group, so that formula refused legal documents, and
        // the gap widened with MaxRecords. No multiplier fixes it: a legal file may hold any number of
        // record-free account sections, so lines-per-record has no upper bound.
        var rawLineCap = _limits.MaxDocumentLines;
        var rawLines = 0;

        // Trailer bookkeeping. A truncated file drops its 49/98/99 trailers, so every opener must be
        // matched by its trailer and the file trailer's declared group count must agree; otherwise the
        // file is incomplete and must not be accepted as a reconciled statement.
        var groupCount = 0;
        var accountCount = 0;
        var groupTrailerCount = 0;
        var accountTrailerCount = 0;
        var fileTrailerCount = 0;
        int? declaredFileGroupCount = null;
        var hasBlankAccountId = false;
        var inAccountSection = false;
        var transactionOutsideAccount = false;

        // One pass over the bytes, decoding a single line at a time. The previous implementation decoded
        // the whole payload and then split it into a line array, so a caller-supplied document sized the
        // allocation; here the longest line does.
        var payload = document.Content.Span;
        var lineStart = 0;
        var lineIndex = 0;
        for (var cursor = 0; cursor <= payload.Length; cursor++)
        {
            if (cursor < payload.Length && payload[cursor] != (byte)'\n')
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            var rawLine = payload[lineStart..cursor];
            lineStart = cursor + 1;
            lineIndex++;

            // The CR of a CRLF break is part of the delimiter, not the line. Measuring it made the byte
            // ceiling depend on newline convention: a record of exactly MaxLineBytes was accepted with LF
            // endings and refused with CRLF. The decode below already trims it as whitespace.
            if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
            {
                rawLine = rawLine[..^1];
            }

            if (rawLine.Length > _limits.MaxLineBytes)
            {
                issues.Add(_limits.LineTooLong(lineIndex));
                return Task.FromResult(EmptyResult(issues));
            }

            // Exactly one zero-length segment is synthetic: the cursor walk visits a final empty slice when
            // the payload ends with a newline, which every conventional BAI2 file does. Charging that one
            // made acceptance depend on the trailing newline and refused a minimal valid file whose
            // substantive records exactly filled the cap, so it stays exempt - identified precisely, at
            // the end of the payload, rather than by exempting every empty line.
            //
            // Every other empty line is real padding and is charged. Skipping them all let a document of
            // newlines walk past MaxDocumentLines entirely: each one costs an iteration to discover, and
            // the byte cap alone permits twenty million of them. CsvStatementConnector already counts
            // blank lines against this same limit, with a test pinning it, so exempting them here made
            // one shared bound mean two different things in two connectors.
            var isSyntheticTrailingSegment = cursor == payload.Length && rawLine.Length == 0;

            // Charged before the decode and the split, and independently of the record cap. An unknown
            // record type falls through the switch below and appends nothing, so a file of compact
            // unknown lines allocated one string and one string[] per line with no bound firing at all.
            // This is the budget that owns work producing no record; the record cap owns retained rows.
            if (!isSyntheticTrailingSegment)
            {
                rawLines++;
                if (rawLines > rawLineCap)
                {
                    issues.Add(_limits.TooManyLines(rawLineCap));
                    return Task.FromResult(EmptyResult(issues));
                }
            }

            if (rawLine.Length == 0)
            {
                continue;
            }

            var line = Encoding.UTF8.GetString(rawLine).Trim().TrimEnd('/').Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split(',');
            // Continuations may carry additional status tuples outside this connector's 03 parser.
            if (fields[0] == "88")
                document.ClosingCash?.Refuse("unsupported-continuation");

            switch (fields[0])
            {
                case "02":
                    groupCount++;
                    asOfDate = ParseBaiDate(FieldAt(fields, 4)) ?? asOfDate;
                    groupCurrency = NormalizeCurrency(FieldAt(fields, 6), string.Empty, document.RetainedReplay);
                    accountCurrency = groupCurrency;
                    break;

                case "03":
                    accountCount++;
                    if (accountCount > 1)
                        document.ClosingCash?.Refuse("multiple-account-sections");
                    inAccountSection = true;
                    var accountId = FieldAt(fields, 1);
                    // A blank 03 account number cannot identify the account being reconciled. Flag it so
                    // the file is rejected below rather than sharing an "unknown-account" placeholder: two
                    // blank sections would otherwise collapse to one distinct account and slip past the
                    // multi-account guard, letting one section reconcile against the selected account.
                    if (string.IsNullOrWhiteSpace(accountId))
                    {
                        hasBlankAccountId = true;
                    }

                    account = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim();
                    accountCurrency = NormalizeCurrency(FieldAt(fields, 2), groupCurrency, document.RetainedReplay);
                    // BAI2 amounts are integers in the currency's own minor unit. A code that is itself a
                    // minor unit does not say whether they are pence or hundredths of a penny.
                    if (!StatementCurrencyReading.TryMajor(accountCurrency, document.RetainedReplay, out _, out var refusal))
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_INVALID_CURRENCY", refusal!));
                        return Task.FromResult(EmptyResult(issues));
                    }
                    if (!CurrencyCodeCatalog.IsRecognized(accountCurrency))
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_INVALID_CURRENCY",
                            "Account or containing group must supply explicit recognized currency before minor-unit conversion."));
                        return Task.FromResult(EmptyResult(issues));
                    }
                    if (accountCurrency is "XAG" or "XAU" or "XBA" or "XBB" or "XBC" or "XBD"
                        or "XDR" or "XPD" or "XPT" or "XSU" or "XUA")
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_UNSUPPORTED_MINOR_UNITS",
                            $"Currency {accountCurrency} has no defined ISO 4217 minor-unit scale for BAI2 integer amounts."));
                        return Task.FromResult(EmptyResult(issues));
                    }
                    // A present but malformed closing balance is evidence of an invalid statement,
                    // not an absent balance that may be skipped or replaced by closing-available.
                    if (issues.Count > _limits.MaxDiagnostics)
                    {
                        issues.Add(_limits.TooManyDiagnostics());
                        return Task.FromResult(EmptyResult(issues));
                    }

                    var balanceResult = ResolveClosingBalance(fields, _ledgerStatusCode, _availableStatusCode,
                        out var balanceMinorUnits, out var availableOnly, out var availableMinorUnits);
                    if (balanceResult == Bai2BalanceResult.BadAmount)
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_BAD_BALANCE_AMOUNT",
                            "Closing balance requires an integer minor-unit amount within the supported range; the statement cannot be reconciled.", lineIndex));
                        break;
                    }
                    if (balanceResult == Bai2BalanceResult.BadLayout)
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_INVALID_BALANCE_FIELDS",
                            "Account status fields or funds availability are malformed; closing balance evidence cannot be resolved.", lineIndex));
                        break;
                    }

                    if (account is { } identifiedAccount &&
                        balanceResult == Bai2BalanceResult.Ok &&
                        asOfDate is { } balanceDate)
                    {
                        if (document.ClosingCash is { } cash)
                        {
                            if (!availableOnly)
                                cash.Observe(balanceDate, accountCurrency, ToMajorUnits(balanceMinorUnits, accountCurrency), available: false);
                            if (availableMinorUnits is long reported)
                                cash.Observe(balanceDate, accountCurrency, ToMajorUnits(reported, accountCurrency), available: true);
                        }

                        // Charged on the append, against rows actually retained, and shared with the 16
                        // detail branch below because both append to this one list.
                        if (records.Count >= _limits.MaxRecords)
                        {
                            issues.Add(_limits.TooManyRecords());
                            return Task.FromResult(EmptyResult(issues));
                        }

                        rowNumber++;
                        records.Add(new StatementCanonicalRecord(
                            StatementRecordKind.CashBalance,
                            identifiedAccount,
                            Symbol: string.Empty,
                            Quantity: 0m,
                            Price: 0m,
                            CashAmount: ToMajorUnits(balanceMinorUnits, accountCurrency),
                            ActivityType: "cashbalance",
                            TradeDate: balanceDate,
                            SettlementDate: null,
                            Currency: accountCurrency,
                            FeesCommission: null,
                            ExternalTransactionId: null,
                            ProviderActivityCode: availableOnly ? _availableStatusCode : null));
                    }

                    break;

                case "16":
                    // A transaction must belong to an identified account section (03..49). One appearing
                    // outside a section would be emitted under the initial "unknown-account" and normalized
                    // to the run's account, so flag it for rejection rather than reconcile it.
                    if (!inAccountSection)
                    {
                        transactionOutsideAccount = true;
                        break;
                    }

                    // Do not construct canonical rows under a shared placeholder account. The parse
                    // result is rejected below, but keeping malformed sections out of records also
                    // prevents a future validation-path change from accidentally exposing them.
                    // Checked once per detail line, before the validation branches below that can each
                    // retain a warning and no record. A file of malformed 16 records is bounded here, by
                    // the ceiling that owns diagnostics - not by the record cap, which such a file never
                    // approaches. MaxDocumentLines already bounded the raw lines before the decode.
                    if (issues.Count > _limits.MaxDiagnostics)
                    {
                        issues.Add(_limits.TooManyDiagnostics());
                        return Task.FromResult(EmptyResult(issues));
                    }

                    if (account is not { } identifiedTransactionAccount)
                    {
                        hasBlankAccountId = true;
                        break;
                    }

                    var typeCode = FieldAt(fields, 1);
                    if (!TryParseMinorUnits(FieldAt(fields, 2), out var amountMinorUnits) || amountMinorUnits < 0)
                    {
                        issues.Add(StatementParseIssue.Error("BAI2_BAD_AMOUNT",
                            "Transaction detail requires a non-negative integer minor-unit amount within the supported range; the statement cannot be reconciled.", lineIndex));
                        break;
                    }
                    if (!TrySkipFundsType(fields, 3, out _))
                    {
                        // A comma embedded in an amount becomes an extra field. Validate the funds
                        // boundary so such a split cannot quietly restate the transaction magnitude.
                        issues.Add(StatementParseIssue.Error("BAI2_INVALID_FUNDS_TYPE",
                            "Transaction detail funds availability is malformed; the statement cannot be reconciled.", lineIndex));
                        break;
                    }

                    if (asOfDate is not { } transactionDate)
                    {
                        issues.Add(StatementParseIssue.Warning("BAI2_NO_ASOF_DATE", "Transaction detail appeared before a group as-of date; skipped.", rowNumber + 1));
                        break;
                    }

                    // The 16 branch had no record check of its own - the candidate charge above was
                    // standing in for one, and it charged rows this branch rejects. Charged here instead,
                    // on the append, sharing the one list with the 03 balance branch.
                    if (records.Count >= _limits.MaxRecords)
                    {
                        issues.Add(_limits.TooManyRecords());
                        return Task.FromResult(EmptyResult(issues));
                    }

                    rowNumber++;
                    var signedAmount = SignByTypeCode(ToMajorUnits(amountMinorUnits, accountCurrency), typeCode);
                    records.Add(new StatementCanonicalRecord(
                        StatementRecordKind.Transaction,
                        identifiedTransactionAccount,
                        Symbol: string.Empty,
                        Quantity: 0m,
                        Price: 0m,
                        CashAmount: signedAmount,
                        ActivityType: "transaction",
                        TradeDate: transactionDate,
                        SettlementDate: null,
                        Currency: accountCurrency,
                        FeesCommission: null,
                        ExternalTransactionId: ResolveReference(fields)));
                    break;

                case "49":
                    accountTrailerCount++;
                    inAccountSection = false;
                    break;

                case "98":
                    groupTrailerCount++;
                    break;

                case "99":
                    fileTrailerCount++;
                    // 99,<file control total>,<number of groups>,<number of records>
                    if (int.TryParse(FieldAt(fields, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fileGroups))
                    {
                        declaredFileGroupCount = fileGroups;
                    }

                    break;
            }
        }

        var detectedColumns = new[] { "03/015", "16/TypeCode", "16/Amount", "16/CustomerRef" };
        var fingerprint = new StatementFormatFingerprint(
            Sha256Digest.Compute(document.Content.Span),
            detectedColumns.Select(static column => column.ToLowerInvariant()).ToArray(),
            "bai2");

        // Every transaction must belong to an account section. A 16 record outside one (no preceding 03,
        // or after the 49 that closed the section) would be emitted under the "unknown-account" placeholder
        // and normalized to the run's account, so reject the file rather than reconcile an unidentifiable
        // statement against the selected Meridian account.
        if (transactionOutsideAccount)
        {
            issues.Add(StatementParseIssue.Error(
                "BAI2_TRANSACTION_WITHOUT_ACCOUNT",
                "A BAI2 transaction (16) record appears outside an account section (no preceding 03 account identifier); every transaction must belong to an identified account. Repair the file before importing."));
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        // A structurally complete file with a group but no account section cannot be associated with
        // the account selected for the run. Do not accept it merely because it has no 16 records: it
        // is still an unidentifiable statement, and accepting it would report a misleading successful
        // import with no usable account evidence.
        if (accountCount == 0)
        {
            issues.Add(StatementParseIssue.Error(
                "BAI2_MISSING_ACCOUNT_SECTION",
                "The BAI2 file has no 03 account identifier record; a statement run must contain at least one identified account section. Repair the file before importing."));
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        // Every 03 account-identifier record must carry its account number. A blank one cannot identify
        // the account being reconciled and would share the "unknown-account" placeholder with any other
        // blank section, so reject the file rather than reconcile an unidentifiable account.
        if (hasBlankAccountId)
        {
            issues.Add(StatementParseIssue.Error(
                "BAI2_MISSING_ACCOUNT_ID",
                "A BAI2 account identifier (03) record has no account number; a statement run must reconcile a single, identified account. Repair the file so every 03 record carries its account number before importing."));
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        // The in-loop guard sits at the candidate charge, which runs before that row's own diagnostic, so
        // a file whose LAST row takes the count to MaxDiagnostics + 1 ends the loop with no later
        // iteration to catch it - and that result would be returned and accepted, because the import
        // service bounds retained rows and does not count issues. The two checks do different jobs: the
        // in-loop one stops the parser walking a whole hostile file, and this one guarantees the returned
        // result never carries an over-budget per-row diagnostic population.
        if (issues.Count > _limits.MaxDiagnostics)
        {
            issues.Add(_limits.TooManyDiagnostics());
            return Task.FromResult(EmptyResult(issues));
        }

        // A BAI2 file can carry several 03 account-identifier records, but a statement run reconciles a
        // single account and the matcher normalizes every imported row to the run's one external account.
        // Committing a multi-account file would compare (and coincidentally match) one account's balances
        // and entries against another account's Meridian records, so reject it: the operator must split
        // the file into one document per account before importing.
        var distinctAccounts = records
            .Select(static record => record.Account)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctAccounts.Length > 1)
        {
            issues.Add(StatementParseIssue.Error(
                "BAI2_MULTIPLE_ACCOUNTS",
                $"The BAI2 file contains records for {distinctAccounts.Length} different accounts, but a statement run reconciles a single account. Split the file into one document per account before importing."));
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        // A BAI2 statement import must carry exactly one 02 group. Multiple groups usually represent
        // distinct statement dates, while no group has no authoritative as-of date or currency. Either
        // case would let rows be normalized into one operator-supplied run without a single statement
        // boundary, so reject the file rather than reconcile a mixed or unscoped population.
        if (groupCount != 1)
        {
            var groupIssue = groupCount > 1 ? "BAI2_MULTIPLE_GROUPS" : "BAI2_INVALID_GROUP_COUNT";
            var groupMessage = groupCount > 1
                ? $"The BAI2 file contains {groupCount} statement groups (02) for one account, but a statement run reconciles a single statement period. Split the file into one document per group before importing."
                : "The BAI2 file contains no statement group (02); a statement run requires exactly one group with an as-of date and currency.";
            issues.Add(StatementParseIssue.Error(groupIssue, groupMessage));
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        // Validate the file's trailer structure so a truncated or corrupt file (valid 03/16 records but
        // missing or mismatched 49/98/99 trailers) is rejected rather than reconciled as a complete
        // statement. Structural counts are used, not the trailer control totals whose composition varies
        // by bank and would risk false rejections of otherwise valid files.
        var trailerErrors = new List<StatementParseIssue>();
        if (fileTrailerCount == 0)
        {
            trailerErrors.Add(StatementParseIssue.Error(
                "BAI2_MISSING_FILE_TRAILER",
                "The BAI2 file has no 99 file trailer; it may be truncated or incomplete."));
        }

        if (accountTrailerCount != accountCount)
        {
            trailerErrors.Add(StatementParseIssue.Error(
                "BAI2_ACCOUNT_TRAILER_MISMATCH",
                $"The BAI2 file has {accountCount} account identifier(s) (03) but {accountTrailerCount} account trailer(s) (49); it may be truncated or corrupt."));
        }

        if (groupTrailerCount != groupCount)
        {
            trailerErrors.Add(StatementParseIssue.Error(
                "BAI2_GROUP_TRAILER_MISMATCH",
                $"The BAI2 file has {groupCount} group header(s) (02) but {groupTrailerCount} group trailer(s) (98); it may be truncated or corrupt."));
        }

        if (declaredFileGroupCount is { } declaredGroups && declaredGroups != groupCount)
        {
            trailerErrors.Add(StatementParseIssue.Error(
                "BAI2_FILE_TRAILER_GROUP_COUNT",
                $"The BAI2 file trailer declares {declaredGroups} group(s) but {groupCount} were found; the file may be truncated or corrupt."));
        }

        if (trailerErrors.Count > 0)
        {
            issues.AddRange(trailerErrors);
            return Task.FromResult(new StatementParseResult(
                ConnectorId,
                ProfileId: null,
                detectedColumns,
                ColumnMappings: [],
                [],
                issues,
                fingerprint)
            { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
        }

        if (records.Count == 0)
        {
            issues.Add(StatementParseIssue.Warning("BAI2_NO_RECORDS", "The BAI2 file produced no closing balances or transaction details."));
        }

        return Task.FromResult(new StatementParseResult(
            ConnectorId,
            ProfileId: null,
            detectedColumns,
            ColumnMappings: [],
            records,
            issues,
            fingerprint)
        { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId) });
    }

    private enum Bai2BalanceResult
    {
        Missing,
        Ok,
        BadAmount,
        BadLayout,
    }

    private static Bai2BalanceResult ResolveClosingBalance(string[] fields, string ledgerStatusCode, string? availableStatusCode,
        out long minorUnits, out bool availableOnly, out long? available)
    {
        // Walk status/amount/item-count/funds-type tuples. Searching every field for 015/045
        // mistakes an amount, count or availability value for a status code. Funds types S/V/D
        // have variable-width payloads, so a fixed four-field stride is not sufficient either.
        long? ledger = null;
        available = null;
        availableOnly = false;
        minorUnits = 0;
        for (var index = 3; index < fields.Length;)
        {
            var status = fields[index].Trim();
            if (status.Length == 0 && fields.Skip(index).All(string.IsNullOrWhiteSpace))
            {
                break;
            }
            if (status.Length != 3 || !int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return Bai2BalanceResult.BadLayout;
            }
            if (status == ledgerStatusCode || status == availableStatusCode)
            {
                if (!TryParseMinorUnits(FieldAt(fields, index + 1), out var amount))
                {
                    return Bai2BalanceResult.BadAmount;
                }
                if (status == ledgerStatusCode)
                {
                    if (ledger.HasValue && ledger.Value != amount)
                        return Bai2BalanceResult.BadLayout;
                    ledger ??= amount;
                }
                else
                {
                    if (available.HasValue && available.Value != amount)
                        return Bai2BalanceResult.BadLayout;
                    available ??= amount;
                }
            }

            if (!TrySkipFundsType(fields, index + 3, out index))
            {
                return Bai2BalanceResult.BadLayout;
            }
        }

        var selected = ledger ?? available;
        availableOnly = ledger is null && available.HasValue;
        minorUnits = selected ?? 0;
        return selected.HasValue ? Bai2BalanceResult.Ok : Bai2BalanceResult.Missing;
    }

    private static bool TrySkipFundsType(string[] fields, int fundsIndex, out int nextIndex)
    {
        nextIndex = fundsIndex + 1;
        switch (FieldAt(fields, fundsIndex)?.Trim().ToUpperInvariant())
        {
            case null or "" or "0" or "1" or "2" or "Z":
                return true;
            case "S":
                nextIndex += 3;
                return nextIndex <= fields.Length;
            case "V":
                nextIndex += 2;
                return nextIndex <= fields.Length;
            case "D":
                if (!int.TryParse(FieldAt(fields, nextIndex), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    || count < 0 || count > (fields.Length - nextIndex - 1) / 2)
                {
                    return false;
                }
                nextIndex += 1 + 2 * count;
                return true;
            default:
                return false;
        }
    }

    private static decimal SignByTypeCode(decimal amount, string? typeCode)
    {
        // BAI type-code classes: 100–399 are credits (positive), 400–799 are debits (negative).
        if (int.TryParse(typeCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code is >= 400 and <= 799)
        {
            return -Math.Abs(amount);
        }

        return amount;
    }

    private static string? ResolveReference(string[] fields)
    {
        var customerReference = FieldAt(fields, 5);
        if (!string.IsNullOrWhiteSpace(customerReference))
        {
            return customerReference.Trim();
        }

        var bankReference = FieldAt(fields, 4);
        return string.IsNullOrWhiteSpace(bankReference) ? null : bankReference.Trim();
    }

    private static bool TryParseMinorUnits(string? value, out long minorUnits)
        => long.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minorUnits);

    // BAI2 expresses amounts in the currency's minor units, so the scale to major units follows the
    // declared ISO 4217 currency, not an assumed two decimals: JPY and the retired BYR have no minor
    // unit (10000 is 10000 yen, not 100), the Gulf dinars use three decimals, and CLF/UYW use four.
    // Codes with no defined ISO minor-unit scale are rejected before conversion rather than assuming cents.
    private static decimal ToMajorUnits(long minorUnits, string currency)
        => minorUnits / (1m / Meridian.Core.Currency.CurrencyMinorUnits.OneMinorUnit(currency));

    private static DateOnly? ParseBaiDate(string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed is null || trimmed.Length != 6
            || !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        var year = 2000 + int.Parse(trimmed[..2], CultureInfo.InvariantCulture);
        var month = int.Parse(trimmed.Substring(2, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(trimmed.Substring(4, 2), CultureInfo.InvariantCulture);
        if (month is < 1 or > 12 || day is < 1 or > 31)
        {
            return null;
        }

        try
        {
            return new DateOnly(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string NormalizeCurrency(string? value, string fallback, bool retainedReplay)
        => StatementCurrencyReading.Label(value, retainedReplay) ?? fallback;

    private static string? FieldAt(string[] fields, int index) => index < fields.Length ? fields[index] : null;

    private static StatementParseResult EmptyResult(IReadOnlyList<StatementParseIssue> issues)
        => new(ConnectorId, null, [], [], [], issues, new StatementFormatFingerprint(string.Empty, [], "bai2"));

    private static string Sniff(StatementSourceDocument document)
    {
        var span = document.Content.Span;
        return Encoding.UTF8.GetString(span.Length > 256 ? span[..256] : span);
    }
}
