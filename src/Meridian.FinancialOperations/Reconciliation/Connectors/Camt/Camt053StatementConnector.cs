using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;

namespace Meridian.FinancialOperations.Reconciliation.Connectors.Camt;

/// <summary>
/// ISO 20022 camt.053 (Bank-to-Customer Statement) connector. Ingests the closing booked balance
/// and every booked entry from each <c>Stmt</c>, signing amounts by <c>CdtDbtInd</c>, so institutional
/// bank cash statements reconcile without hand-conversion to CSV. The format carries fixed semantics,
/// so it maps directly to canonical records rather than through a column mapping profile. XML is read
/// with DTD processing prohibited and no external resolver to avoid XXE.
/// </summary>
/// <remarks>
/// Parsing is streamed and bounded (PRD-010). The document is never decoded to a string or loaded
/// into a whole-document <c>XDocument</c>: a reader walks it once and materializes only the small
/// <c>Acct</c>, <c>Bal</c>, and <c>Ntry</c> subtrees it needs, one at a time, so peak memory tracks a
/// single entry rather than a parse tree many times the payload. The byte, record, and nesting bounds
/// in <see cref="StatementIngressLimits"/> are enforced during that walk, so a hostile document is
/// refused partway through rather than after it has already been expanded in memory.
/// </remarks>
public sealed class Camt053StatementConnector : IStatementConnector
{
    public const string ConnectorId = "camt053";
    internal const string BalanceBadCurrencyCode = "CAMT_BALANCE_BAD_CURRENCY";

    private readonly StatementIngressLimits _limits;
    private readonly string _balanceCode;

    public Camt053StatementConnector()
        : this(StatementIngressLimits.Default)
    {
    }

    public Camt053StatementConnector(StatementIngressLimits limits)
        : this(limits, StatementBalanceRole.Closing)
    {
    }

    /// <summary>
    /// Creates a connector that emits the closing booked balance (CLBD, the default used by every
    /// reconciliation run) or, only when explicitly requested, the opening booked balance (OPBD).
    /// </summary>
    public Camt053StatementConnector(StatementIngressLimits limits, StatementBalanceRole balanceRole)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
        _balanceCode = balanceRole switch
        {
            StatementBalanceRole.Closing => "CLBD",
            StatementBalanceRole.Opening => "OPBD",
            _ => throw new ArgumentOutOfRangeException(nameof(balanceRole))
        };
    }

    public StatementConnectorDescriptor Descriptor { get; } = new(
        ConnectorId,
        "ISO 20022 camt.053 bank statement",
        [".xml", ".camt", ".053"],
        SupportsFileImport: true,
        SupportsRemoteFetch: false,
        RequiresMappingProfile: false,
        DefaultProfileId: null);

    public StatementDocumentMatch Match(StatementSourceDocument document) =>
        CanHandle(document) ? StatementDocumentMatch.Structure : StatementDocumentMatch.None;

    public bool CanHandle(StatementSourceDocument document)
    {
        var prefix = StatementXmlEnvelope.Prefix(document);
        return prefix.Content.Span.Contains((byte)'<') && HasStatementEnvelope(prefix);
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

        // Scan identity and period metadata before returning choices or interpreting financial rows.
        if (!TryScanStatements(document, ct, out var scan, out var scanIssue))
        {
            issues.Add(scanIssue!);
            return Task.FromResult(EmptyResult(issues));
        }

        if (scan.StatementCount == 0)
        {
            issues.Add(StatementParseIssue.Error(
                "CAMT_NO_STATEMENT",
                "No camt.053 statement was found (expected a BkToCstmrStmt/Stmt element)."));
            return Task.FromResult(EmptyResult(issues));
        }

        if (scan.AmbiguousAccount || scan.InvalidMetadata)
            document.ClosingCash?.Refuse("ambiguous-account-or-metadata");

        var selectedIndex = 0;
        StatementChoiceDto? selection = null;
        if (scan.StatementCount == 1 && document.StatementSelector is not null)
        {
            issues.Add(StatementParseIssue.Error("CAMT_INVALID_SELECTOR", "Single-statement deliveries do not use a selector."));
            return Task.FromResult(EmptyResult(issues));
        }

        if (scan.StatementCount > 1)
        {
            if (scan.AmbiguousAccount || scan.DistinctAccounts.Count != 1
                || (document.ExternalAccountId is not null && !scan.DistinctAccounts.Contains(document.ExternalAccountId.Trim())))
            {
                var mixed = scan.DistinctAccounts.Count > 1;
                issues.Add(StatementParseIssue.Error(mixed ? "CAMT_MULTIPLE_ACCOUNTS" : "CAMT_MULTIPLE_STATEMENTS",
                    mixed ? "The camt.053 document contains statements for more than one account. Split it by account before importing."
                        : $"The camt.053 document contains {scan.StatementCount} statements without a single verified matching account."));
                return Task.FromResult(EmptyResult(issues));
            }

            if (scan.InvalidMetadata)
            {
                issues.Add(StatementParseIssue.Error("CAMT_AMBIGUOUS_STATEMENT_METADATA",
                    "A statement contains ambiguous or invalid identifying metadata. Repair or split the delivery before importing."));
                return Task.FromResult(EmptyResult(issues));
            }

            if (scan.StatementCount > MaxSelectableStatements || document.StatementSelector is null)
            {
                var choices = scan.StatementCount <= MaxSelectableStatements ? scan.Choices : [];
                issues.Add(StatementParseIssue.Error("CAMT_MULTIPLE_STATEMENTS",
                    $"The camt.053 document contains {scan.StatementCount} statements for one account. "
                    + (choices.Count > 0 ? "Select one statement before importing." : "Split the document before importing.")));
                return Task.FromResult(EmptyResult(issues) with { StatementChoices = choices });
            }

            selectedIndex = scan.Choices.FindIndex(choice => string.Equals(choice.Selector, document.StatementSelector, StringComparison.Ordinal));
            if (selectedIndex < 0)
            {
                issues.Add(StatementParseIssue.Error("CAMT_INVALID_SELECTOR", "This selection does not identify a statement in this delivery."));
                return Task.FromResult(EmptyResult(issues));
            }

            selection = scan.Choices[selectedIndex];
        }

        // Balances and entries accumulate separately and are concatenated balance-first below. The
        // element-axis parser this replaced ran Elements(statement, "Bal") to completion before iterating
        // any Ntry, so canonical record order was balance-first regardless of document order. Streaming in
        // source order silently changed that for a document whose Ntry precedes its Bal - and record order
        // feeds RenderCanonicalArtifact, whose hash is half of the retained-evidence uploadId, so the same
        // source bytes would have produced a different identity after this upgrade and opened a duplicate
        // reconciliation run on re-import.
        var balanceRecords = new List<StatementCanonicalRecord>();
        var entryRecords = new List<StatementCanonicalRecord>();
        var rowNumber = 0;

        // Seeded from pass one rather than discovered in document order. A well-formed-but-malformed
        // statement can place Bal or Ntry before its own Acct, and pass two would then emit those rows
        // with an empty account and only learn the identity afterwards - so ValidateAsync reported the
        // document valid while CommitAsync rejected the blank-account rows at EnsureParsedAccountAuthority.
        // The element-axis parser this replaced resolved Acct first regardless of document order; seeding
        // restores that. accountSeen stays false so the duplicate-Acct refusal still fires on the element
        // itself when pass two reaches it.
        var account = scan.FirstAccount;
        var accountSeen = false;
        // One budget for every candidate canonical row, Bal and Ntry alike, rather than a counter per
        // case. Both kinds have skip branches that warn and continue without reaching the record cap, so
        // bounding only the one that was reported would leave the other open - which is exactly how this
        // shape survived from BAI2 to Ntry to Bal across three rounds.
        // Seed alongside identity so a Bal or Ntry before Acct can inherit explicit account
        // currency when Amt omits Ccy. Absence of all currency evidence stays invalid.
        var accountCurrency = scan.Choices[selectedIndex].Currency ?? string.Empty;

        try
        {
            using var stream = AsStream(document);
            using var reader = XmlReader.Create(stream, SecureSettings());
            var statementDepth = -1;
            var messageDepth = -1;
            var parseNodes = 0;

            var statementIndex = -1;

            // Pass two walks the single statement once, materializing one Acct, Bal, or Ntry subtree at a
            // time. Only direct children of Stmt are significant, mirroring the element-axis navigation
            // this connector used before it streamed — a nested Acct inside an entry's related parties is
            // not the statement's account.
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                // MaxParseNodes was defined for this connector's benefit and only OFX ever charged it.
                // Depth bounds how deep the document goes and MaxSubtreeNodes bounds one materialized
                // subtree, but neither bounds how many nodes the scan itself walks: hundreds of thousands
                // of uniquely named shallow elements outside the statement are read by both passes, and
                // the reader's name table retains every distinct name string even though no XElement is
                // built. This is the bound that was declared, documented, and never wired.
                // Attributes are never their own Read(), so an element carrying hundreds of thousands of
                // them advances this budget by exactly one. TryReadBoundedSubtree already charges them for
                // the subtree it copies, but the walk that decides which subtrees to copy is the one that
                // reads every element in the document - including all the ones it never materializes. Left
                // uncharged here, the attribute axis stays unbounded on the majority of the document.
                parseNodes += 1 + reader.AttributeCount;
                if (parseNodes > _limits.MaxParseNodes)
                {
                    issues.Add(_limits.TooManyNodes());
                    return Task.FromResult(EmptyResult(issues));
                }

                if (reader.Depth > _limits.MaxNestingDepth)
                {
                    issues.Add(_limits.NestingTooDeep());
                    return Task.FromResult(EmptyResult(issues));
                }

                // Leaving the statement closes its subtree. Without this the depth test below would keep
                // matching a later sibling's Acct, Bal, or Ntry children, and a wrapper placed after the
                // statement could contribute canonical rows that were never inside it - which the element-axis
                // traversal this replaced could not do.
                if (reader.NodeType == XmlNodeType.EndElement
                    && statementDepth >= 0
                    && reader.Depth == statementDepth
                    && string.Equals(reader.LocalName, "Stmt", StringComparison.Ordinal))
                {
                    statementDepth = -1;
                    continue;
                }

                var beginsStatement = IsStatementStart(reader, ref messageDepth);
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (beginsStatement)
                {
                    // An empty <Stmt/> raises no end element, so it never opens a subtree to read.
                    statementIndex++;
                    statementDepth = !reader.IsEmptyElement && statementIndex == selectedIndex ? reader.Depth : -1;
                    continue;
                }

                if (statementDepth < 0 || reader.Depth != statementDepth + 1)
                {
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "Acct":
                        {
                            if (!TryReadBoundedSubtree(reader, statementDepth, ref parseNodes, out var accountElement, out var accountRefusal))
                            {
                                issues.Add(accountRefusal!);
                                return Task.FromResult(EmptyResult(issues));
                            }

                            // camt.053 allows one Acct per Stmt. Pass one deliberately keeps the first, and
                            // the element-axis traversal this replaced took the first too, so overwriting here
                            // let a second Acct silently restate the statement's identity: a document whose
                            // first account is unauthorized and whose second matches the requested account
                            // would emit every row under the authorized identity and satisfy the import
                            // service's account-authority check. Refuse the document instead of picking.
                            if (accountSeen)
                            {
                                issues.Add(StatementParseIssue.Error(
                                    "CAMT_DUPLICATE_ACCOUNT",
                                    "The camt.053 statement carries more than one Acct element; a statement identifies exactly one account. Repair the file so the statement carries a single account id before importing."));
                                return Task.FromResult(EmptyResult(issues));
                            }

                            accountSeen = true;
                            account = ResolveAccount(accountElement);
                            if (string.IsNullOrWhiteSpace(account))
                            {
                                // A statement with no IBAN or other account identifier cannot be tied to the account being
                                // reconciled. StatementRunMatcher normalizes every row to the operator-supplied run
                                // account, so an unidentifiable statement could reconcile against the selected Meridian
                                // account; reject it rather than continue with an "unknown-account" placeholder.
                                issues.Add(StatementParseIssue.Error(
                                    "CAMT_MISSING_ACCOUNT_ID",
                                    "The camt.053 statement has no IBAN or other account identifier; a statement run must reconcile a single, identified account. Repair the file so the statement carries its account id before importing."));
                                return Task.FromResult(EmptyResult(issues));
                            }

                            accountCurrency = Value(accountElement, "Ccy") ?? string.Empty;
                            break;
                        }

                    case "Bal":
                        {
                            if (!TryReadBoundedSubtree(reader, statementDepth, ref parseNodes, out var balance, out var balanceRefusal))
                            {
                                issues.Add(balanceRefusal!);
                                return Task.FromResult(EmptyResult(issues));
                            }

                            if (document.ClosingCash is { } cash)
                                CaptureClosingCash(cash, balance, accountCurrency, scan.Choices[selectedIndex]);

                            // Only one booked balance is emitted: the closing balance (CLBD) for reconciliation runs,
                            // or the opening balance (OPBD) when onboarding opts in. Other balances are informational
                            // and would otherwise double-count against the ledger.
                            if (!string.Equals(BalanceCode(balance), _balanceCode, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            // Checked once per closing balance, before the branches below that can each
                            // retain a warning and no record. Bounding diagnostics here bounds all of them
                            // without depending on an enumeration of the warning branches staying complete
                            // as branches are added.
                            if (issues.Count > _limits.MaxDiagnostics)
                            {
                                issues.Add(_limits.TooManyDiagnostics());
                                return Task.FromResult(EmptyResult(issues));
                            }

                            var balanceAmount = TrySignedAmount(balance, accountCurrency, document.RetainedReplay, out var balanceValue, out var balanceCurrency);
                            rowNumber++;
                            if (balanceAmount != CamtAmountResult.Ok)
                            {
                                var (code, message) = balanceAmount == CamtAmountResult.BadCurrency
                                    ? (BalanceBadCurrencyCode, "Closing balance requires explicit recognized amount or account currency. A minor unit such as GBp is not converted.")
                                    : balanceAmount == CamtAmountResult.BadDirection
                                    ? ("CAMT_BALANCE_BAD_DIRECTION",
                                        "Closing balance has a missing or unrecognized CdtDbtInd (credit/debit direction); the statement cannot be reconciled.")
                                    : ("CAMT_BALANCE_BAD_AMOUNT",
                                        "Closing balance requires a non-negative decimal Amt without grouping separators; the statement cannot be reconciled.");
                                issues.Add(StatementParseIssue.Error(code, message, rowNumber));
                                continue;
                            }

                            var date = BalanceDate(balance);
                            if (date is null)
                            {
                                issues.Add(StatementParseIssue.Warning("CAMT_BALANCE_NO_DATE", "Closing balance has no parseable date; skipped.", rowNumber));
                                continue;
                            }

                            if (balanceRecords.Count + entryRecords.Count >= _limits.MaxRecords)
                            {
                                issues.Add(_limits.TooManyRecords());
                                return Task.FromResult(EmptyResult(issues));
                            }

                            balanceRecords.Add(new StatementCanonicalRecord(
                                StatementRecordKind.CashBalance,
                                account ?? string.Empty,
                                Symbol: string.Empty,
                                Quantity: 0m,
                                Price: 0m,
                                CashAmount: balanceValue,
                                ActivityType: "cashbalance",
                                TradeDate: date.Value,
                                SettlementDate: null,
                                Currency: balanceCurrency,
                                FeesCommission: null,
                                ExternalTransactionId: null));
                            break;
                        }

                    case "Ntry":
                        {
                            // Checked once per entry, before the branches below that can each retain a
                            // warning and no record - a pending or undated entry is exactly that. This is
                            // what bounds a document of them: they cost diagnostics, so the diagnostic
                            // ceiling is the bound that owns them. The record cap is charged where the
                            // record is appended, and MaxParseNodes bounds the walk itself.
                            if (issues.Count > _limits.MaxDiagnostics)
                            {
                                issues.Add(_limits.TooManyDiagnostics());
                                return Task.FromResult(EmptyResult(issues));
                            }

                            if (!TryReadBoundedSubtree(reader, statementDepth, ref parseNodes, out var entry, out var entryRefusal))
                            {
                                issues.Add(entryRefusal!);
                                return Task.FromResult(EmptyResult(issues));
                            }

                            // Only booked (BOOK) entries contribute to the closing booked balance the run
                            // reconciles against. Pending (PDNG) and informational entries are not yet booked, so
                            // importing them as ledger transactions would open false cases and double-count the
                            // movement once it posts. Entries with no explicit status are treated as booked.
                            var status = EntryStatus(entry);
                            if (status is not null && !string.Equals(status, "BOOK", StringComparison.OrdinalIgnoreCase))
                            {
                                issues.Add(StatementParseIssue.Warning(
                                    "CAMT_ENTRY_NOT_BOOKED",
                                    $"Entry status '{status}' is not booked; skipped so only booked movements reconcile against the closing balance.",
                                    rowNumber + 1));
                                continue;
                            }

                            var entryAmount = TrySignedAmount(entry, accountCurrency, document.RetainedReplay, out var entryValue, out var entryCurrency);
                            rowNumber++;
                            if (entryAmount != CamtAmountResult.Ok)
                            {
                                var (code, message) = entryAmount == CamtAmountResult.BadCurrency
                                    ? ("CAMT_ENTRY_BAD_CURRENCY", "Entry requires explicit recognized amount or account currency. A minor unit such as GBp is not converted.")
                                    : entryAmount == CamtAmountResult.BadDirection
                                    ? ("CAMT_ENTRY_BAD_DIRECTION",
                                        "Entry has a missing or unrecognized CdtDbtInd (credit/debit direction); the statement cannot be reconciled.")
                                    : ("CAMT_ENTRY_BAD_AMOUNT",
                                        "Entry requires a non-negative decimal Amt without grouping separators; the statement cannot be reconciled.");
                                issues.Add(StatementParseIssue.Error(code, message, rowNumber));
                                continue;
                            }

                            var bookingDate = EntryDate(entry, "BookgDt");
                            var valueDate = EntryDate(entry, "ValDt");
                            var tradeDate = bookingDate ?? valueDate;
                            if (tradeDate is null)
                            {
                                issues.Add(StatementParseIssue.Warning("CAMT_ENTRY_NO_DATE", "Entry has no parseable booking or value date; skipped.", rowNumber));
                                continue;
                            }

                            if (balanceRecords.Count + entryRecords.Count >= _limits.MaxRecords)
                            {
                                issues.Add(_limits.TooManyRecords());
                                return Task.FromResult(EmptyResult(issues));
                            }

                            entryRecords.Add(new StatementCanonicalRecord(
                                StatementRecordKind.Transaction,
                                account ?? string.Empty,
                                Symbol: string.Empty,
                                Quantity: 0m,
                                Price: 0m,
                                CashAmount: entryValue,
                                ActivityType: "transaction",
                                TradeDate: tradeDate.Value,
                                SettlementDate: valueDate,
                                Currency: entryCurrency,
                                FeesCommission: null,
                                ExternalTransactionId: EntryReference(entry)));
                            break;
                        }
                }
            }
        }
        catch (XmlException ex)
        {
            issues.Add(StatementParseIssue.Error("CAMT_MALFORMED", $"camt.053 document is not well-formed XML: {ex.Message}"));
            return Task.FromResult(EmptyResult(issues));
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

        // The statement's Acct element is mandatory in camt.053, and pass one only reports a statement it
        // actually saw. A statement that carried no Acct at all reaches here with no account resolved, and
        // is rejected for the same reason a blank identifier is.
        if (string.IsNullOrWhiteSpace(account))
        {
            issues.Add(StatementParseIssue.Error(
                "CAMT_MISSING_ACCOUNT_ID",
                "The camt.053 statement has no IBAN or other account identifier; a statement run must reconcile a single, identified account. Repair the file so the statement carries its account id before importing."));
            return Task.FromResult(EmptyResult(issues));
        }

        var records = new List<StatementCanonicalRecord>(balanceRecords.Count + entryRecords.Count);
        records.AddRange(balanceRecords);
        records.AddRange(entryRecords);

        if (records.Count == 0)
        {
            issues.Add(StatementParseIssue.Warning("CAMT_NO_RECORDS", "The camt.053 statement produced no closing balance or entries."));
        }

        var detectedColumns = new[] { "Bal/CLBD/Amt", "Ntry/Amt", "Ntry/CdtDbtInd", "Ntry/Refs" };
        var fingerprint = new StatementFormatFingerprint(
            scan.SourceHash,
            detectedColumns.Select(static column => column.ToLowerInvariant()).ToArray(),
            "camt053");

        return Task.FromResult(new StatementParseResult(
            ConnectorId,
            ProfileId: null,
            detectedColumns,
            ColumnMappings: [],
            records,
            issues,
            fingerprint)
        { ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForBuiltIn(ConnectorId), SelectedStatement = selection });
    }

    // Count every statement for diagnostics while retaining at most one inventory page.
    private bool TryScanStatements(
        StatementSourceDocument document,
        CancellationToken ct,
        out StatementScan scan,
        out StatementParseIssue? issue)
    {
        var statementCount = 0;
        var distinctAccounts = new HashSet<string>(StringComparer.Ordinal);
        string? firstAccount = null;
        var choices = new List<StatementChoiceDto>();
        var ambiguousAccount = false;
        string? firstAccountIdKind = null;
        var invalidMetadata = false;
        ct.ThrowIfCancellationRequested();
        var sourceHash = Sha256Digest.Compute(document.Content.Span);
        scan = default;
        issue = null;

        try
        {
            using var stream = AsStream(document);
            using var reader = XmlReader.Create(stream, SecureSettings());
            var statementDepth = -1;
            var messageDepth = -1;
            var parseNodes = 0;
            var accountSeenForStatement = false;
            var statementOpen = false;
            var periodSeen = false;
            var idSeen = false;

            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                // MaxParseNodes was defined for this connector's benefit and only OFX ever charged it.
                // Depth bounds how deep the document goes and MaxSubtreeNodes bounds one materialized
                // subtree, but neither bounds how many nodes the scan itself walks: hundreds of thousands
                // of uniquely named shallow elements outside the statement are read by both passes, and
                // the reader's name table retains every distinct name string even though no XElement is
                // built. This is the bound that was declared, documented, and never wired.
                // Attributes are never their own Read(), so an element carrying hundreds of thousands of
                // them advances this budget by exactly one. TryReadBoundedSubtree already charges them for
                // the subtree it copies, but the walk that decides which subtrees to copy is the one that
                // reads every element in the document - including all the ones it never materializes. Left
                // uncharged here, the attribute axis stays unbounded on the majority of the document.
                parseNodes += 1 + reader.AttributeCount;
                if (parseNodes > _limits.MaxParseNodes)
                {
                    issue = _limits.TooManyNodes();
                    return false;
                }

                if (reader.Depth > _limits.MaxNestingDepth)
                {
                    issue = _limits.NestingTooDeep();
                    return false;
                }

                // Same subtree scoping as the second pass: once the statement closes, a later sibling's
                // Acct must not be attributed to it.
                if (reader.NodeType == XmlNodeType.EndElement
                    && statementDepth >= 0
                    && reader.Depth == statementDepth
                    && string.Equals(reader.LocalName, "Stmt", StringComparison.Ordinal))
                {
                    statementDepth = -1;
                    continue;
                }

                var beginsStatement = IsStatementStart(reader, ref messageDepth);
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (beginsStatement)
                {
                    // A statement that closed without an Acct of its own contributes the unknown-account
                    // placeholder, matching the null entry the previous per-statement list carried.
                    if (statementOpen && !accountSeenForStatement)
                    {
                        ambiguousAccount = true;
                        AddDistinctAccount(distinctAccounts, UnknownAccount);
                    }

                    // An empty <Stmt/> raises no end element, so it never opens a subtree to read.
                    statementDepth = reader.IsEmptyElement ? -1 : reader.Depth;
                    accountSeenForStatement = false;
                    statementOpen = true;
                    periodSeen = false;
                    idSeen = false;
                    statementCount++;
                    if (statementCount <= MaxSelectableStatements)
                    {
                        choices.Add(new StatementChoiceDto(FormattableString.Invariant($"{sourceHash}:{statementCount}"), null, null, null, null));
                    }

                    continue;
                }

                if (statementDepth < 0 || reader.Depth != statementDepth + 1)
                {
                    continue;
                }

                var name = reader.LocalName;
                if (name != "Acct" && !(statementCount <= MaxSelectableStatements && name is ("Id" or "FrToDt")))
                {
                    continue;
                }

                if (!TryReadBoundedSubtree(reader, statementDepth, ref parseNodes, out var element, out var scanRefusal))
                {
                    issue = scanRefusal;
                    return false;
                }

                if (name != "Acct")
                {
                    var current = choices[^1];
                    if (name == "Id")
                    {
                        var statementId = element.Value.Trim();
                        invalidMetadata |= idSeen || element.HasElements || statementId.Length is 0 or > 140;
                        idSeen = true;
                        choices[^1] = current with { StatementId = statementId.Length <= 140 ? statementId : null };
                    }
                    else
                    {
                        var validStart = TryPeriodDate(element, "Fr", out var start);
                        var validEnd = TryPeriodDate(element, "To", out var end);
                        invalidMetadata |= periodSeen || !validStart || !validEnd || end < start;
                        periodSeen = true;
                        choices[^1] = current with { PeriodStart = start, PeriodEnd = end };
                    }

                    continue;
                }

                if (accountSeenForStatement)
                {
                    ambiguousAccount = true;
                    continue;
                }

                accountSeenForStatement = true;
                var resolvedAccount = ResolveAccount(element);
                // The account contract identifies an unqualified account string. A scheme- or
                // issuer-qualified Othr cannot safely be equated to the same literal elsewhere.
                var ids = element.Elements().Where(child => child.Name.LocalName == "Id").Take(2).ToArray();
                var id = ids.Length == 1 ? ids[0] : null;
                var iban = Element(id, "IBAN");
                var other = Element(id, "Othr");
                var kind = iban is null ? "Othr" : "IBAN";
                firstAccountIdKind ??= kind;
                ambiguousAccount |= string.IsNullOrWhiteSpace(resolvedAccount) || firstAccountIdKind != kind
                    || id is null || id.Elements().Count() != 1 || (iban?.HasElements ?? false)
                    || (other is not null && (other.Elements().Count() != 1 || Element(other, "Id") is not { HasElements: false }));
                if (statementCount == 1)
                {
                    firstAccount = resolvedAccount;
                }

                if (statementCount <= MaxSelectableStatements)
                {
                    var currency = Value(element, "Ccy");
                    invalidMetadata |= currency is not null && (currency.Length != 3
                        || !StatementCurrencyReading.TryMajor(currency, document.RetainedReplay, out var major, out _)
                        || !CurrencyCodeCatalog.IsRecognized(major));
                    invalidMetadata |= element.Elements().Count(child => child.Name.LocalName == "Ccy") > 1;
                    choices[^1] = choices[^1] with { Currency = currency };
                }

                AddDistinctAccount(distinctAccounts, resolvedAccount ?? UnknownAccount);
            }

            if (statementOpen && !accountSeenForStatement)
            {
                ambiguousAccount = true;
                AddDistinctAccount(distinctAccounts, UnknownAccount);
            }
        }
        catch (XmlException ex)
        {
            issue = StatementParseIssue.Error("CAMT_MALFORMED", $"camt.053 document is not well-formed XML: {ex.Message}");
            return false;
        }

        scan = new StatementScan(statementCount, distinctAccounts, firstAccount, choices, ambiguousAccount, invalidMetadata, sourceHash);
        return true;
    }

    /// <summary>Placeholder identity for a statement whose account could not be resolved.</summary>
    private const string UnknownAccount = "unknown-account";

    /// <summary>
    /// Retains at most the two distinct identifiers needed to choose between the multi-statement and
    /// multi-account diagnostics. An uncapped set still grew with the document - a payload giving every
    /// statement its own short account id retained a string and a hash entry per statement, which is the
    /// allocation the per-statement list was replaced to avoid. The exact statement count is still
    /// reported because counting is free; the account count is not, so that message no longer quotes a
    /// number it cannot substantiate under the cap.
    /// </summary>
    private static void AddDistinctAccount(HashSet<string> distinctAccounts, string account)
    {
        if (distinctAccounts.Count < 2)
        {
            distinctAccounts.Add(account);
        }
    }

    // Both passes use the same document-order boundaries. A Stmt-like element inside an entry,
    // account or extension must never change the identity of a selected sibling.
    private static bool IsStatementStart(XmlReader reader, ref int messageDepth)
    {
        if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == messageDepth)
        {
            messageDepth = -1;
        }
        else if (reader.NodeType == XmlNodeType.Element)
        {
            if (messageDepth < 0 && reader.LocalName == "BkToCstmrStmt" && reader.Depth <= 1)
            {
                messageDepth = reader.IsEmptyElement ? -1 : reader.Depth;
            }

            return messageDepth >= 0 && reader.Depth == messageDepth + 1 && reader.LocalName == "Stmt";
        }

        return false;
    }

    private const int MaxSelectableStatements = 64;

    // Periods are local civil dates reported by the institution. Converting an offset timestamp
    // to UTC here could move the displayed period boundary into the adjacent day.
    private static bool TryPeriodDate(XElement period, string prefix, out DateOnly? date)
    {
        date = null;
        var fields = period.Elements().Where(child => child.Name.LocalName == prefix + "Dt" || child.Name.LocalName == prefix + "DtTm").Take(2).ToArray();
        if (fields.Length != 1 || fields[0].HasElements)
        {
            return false;
        }

        var value = fields[0].Value.Trim();
        if (fields[0].Name.LocalName == prefix + "Dt")
        {
            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return false;
            }

            date = parsed;
            return true;
        }

        if (value.Length < 19 || value[10] != 'T')
        {
            return false;
        }

        try
        {
            date = DateOnly.FromDateTime(XmlConvert.ToDateTimeOffset(value).DateTime);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private readonly record struct StatementScan(
        int StatementCount,
        HashSet<string> DistinctAccounts,
        string? FirstAccount,
        List<StatementChoiceDto> Choices,
        bool AmbiguousAccount,
        bool InvalidMetadata,
        string SourceHash);

    // Materializes the element the reader is positioned on, and nothing else, enforcing the nesting bound
    // as it goes. XElement.Load over a subtree reader would copy the subtree without checking depth, so a
    // document nested deeply enough to exhaust the stack would fault inside the copy rather than be
    // refused; building the element node by node keeps the bound enforceable.
    /// <param name="documentNodes">
    /// The caller's whole-document node budget, charged here as well. ReadSubtree consumes the whole
    /// subtree while the outer reader advances straight to its end element, so the outer loop only ever
    /// charged one node per subtree: N subtrees each just inside MaxSubtreeNodes walked N times that many
    /// nodes while every per-subtree check passed and the document bound never fired. Per-subtree and
    /// whole-document bounds answer different questions and both have to be charged here.
    /// </param>
    private bool TryReadBoundedSubtree(
        XmlReader reader,
        int baseDepth,
        ref int documentNodes,
        [NotNullWhen(true)] out XElement? element,
        out StatementParseIssue? refusal)
    {
        element = null;
        refusal = null;
        var open = new Stack<XElement>();
        XElement? root = null;
        var nodes = 0;

        // ReadSubtree's first Read() lands on the element the outer walk is already standing on, and that
        // walk has already charged it - one node plus its attributes - to the document budget. Charging it
        // again here bills every subtree root twice, so a document whose real node total sits inside
        // MaxParseNodes could be refused. The per-subtree budget below still counts the root, because the
        // subtree genuinely contains it; only the shared document budget must not be double-billed.
        var isSubtreeRoot = true;

        using var subtree = reader.ReadSubtree();
        while (subtree.Read())
        {
            // ReadSubtree restarts Depth at 0 for the subtree root, so the bound is checked against the
            // absolute document depth: the subtree root sits one level below the element it hangs off.
            if (baseDepth + 1 + subtree.Depth > _limits.MaxNestingDepth)
            {
                refusal = _limits.NestingTooDeep();
                return false;
            }

            // Depth alone does not bound the copy. One shallow element with millions of siblings stays
            // inside the nesting bound while expanding, as an object graph, far past its own byte size -
            // the resource-exhaustion case this connector exists to close. Count the nodes as well.
            if (++nodes > _limits.MaxSubtreeNodes)
            {
                refusal = _limits.SubtreeTooLarge();
                return false;
            }

            if (!isSubtreeRoot && ++documentNodes > _limits.MaxParseNodes)
            {
                refusal = _limits.TooManyNodes();
                return false;
            }

            switch (subtree.NodeType)
            {
                case XmlNodeType.Element:
                    {
                        var current = new XElement(XName.Get(subtree.LocalName, subtree.NamespaceURI));
                        if (subtree.HasAttributes)
                        {
                            // Attributes are not their own Read() and so were not counted above, but each one
                            // becomes an XAttribute and a name-table entry. An element carrying hundreds of
                            // thousands of them would otherwise pass the budget on a single node. Charge them
                            // before the copy, so an over-budget element is refused rather than allocated.
                            nodes += subtree.AttributeCount;
                            if (nodes > _limits.MaxSubtreeNodes)
                            {
                                refusal = _limits.SubtreeTooLarge();
                                return false;
                            }

                            if (!isSubtreeRoot)
                            {
                                documentNodes += subtree.AttributeCount;
                                if (documentNodes > _limits.MaxParseNodes)
                                {
                                    refusal = _limits.TooManyNodes();
                                    return false;
                                }
                            }

                            for (var index = 0; index < subtree.AttributeCount; index++)
                            {
                                subtree.MoveToAttribute(index);
                                // Namespace declarations are not data here; the connector navigates by local
                                // name, and copying them as attributes would corrupt the element name table.
                                if (string.Equals(subtree.Prefix, "xmlns", StringComparison.Ordinal)
                                    || string.Equals(subtree.LocalName, "xmlns", StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                current.SetAttributeValue(XName.Get(subtree.LocalName, subtree.NamespaceURI), subtree.Value);
                            }

                            subtree.MoveToElement();
                        }

                        var isEmpty = subtree.IsEmptyElement;
                        if (open.Count == 0)
                        {
                            root ??= current;
                        }
                        else
                        {
                            open.Peek().Add(current);
                        }

                        if (!isEmpty)
                        {
                            open.Push(current);
                        }

                        break;
                    }

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                    {
                        if (open.Count > 0)
                        {
                            open.Peek().Add(subtree.Value);
                        }

                        break;
                    }

                case XmlNodeType.EndElement:
                    {
                        if (open.Count > 0)
                        {
                            open.Pop();
                        }

                        break;
                    }
            }

            isSubtreeRoot = false;
        }

        element = root;
        return root is not null;
    }

    // Retention authority cannot rely on the short UTF-8 discovery hint: an XML prolog,
    // comment, or UTF-16 encoding can move the message name outside that prefix.
    internal static bool HasStatementEnvelope(StatementSourceDocument document)
    {
        if (document.Content.Length > StatementConnectorLimits.MaxFileBytes)
            throw new InvalidDataException("Statement exceeds the retention size limit.");
        try
        {
            using var reader = XmlReader.Create(AsStream(document), SecureSettings());
            if (reader.MoveToContent() != XmlNodeType.Element)
                return false;
            if (reader.LocalName == "BkToCstmrStmt" || reader.NamespaceURI.Contains(":camt.053.", StringComparison.Ordinal))
                return true;
            if (reader.LocalName != "Document" || reader.IsEmptyElement)
                return false;
            reader.Read();
            return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "BkToCstmrStmt";
        }
        catch (XmlException)
        {
            // Other supported statement formats include delimited text and SGML.
            return false;
        }
    }

    private static Stream AsStream(StatementSourceDocument document)
        => System.Runtime.InteropServices.MemoryMarshal.TryGetArray(document.Content, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(document.Content.ToArray(), writable: false);

    private static XmlReaderSettings SecureSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        CloseInput = true,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    // Why a signed amount could not be resolved, so the caller can report the specific defect rather
    // than a single ambiguous "bad amount" for both a malformed number and an unusable direction.
    private enum CamtAmountResult
    {
        Ok,
        BadAmount,
        BadDirection,
        BadCurrency,
    }

    // Resolves the signed monetary amount and currency. Returns a non-Ok result when the Amt element is
    // missing or non-numeric (BadAmount) or the credit/debit direction is missing or unrecognized
    // (BadDirection), or currency evidence is missing/invalid (BadCurrency). A manufactured amount or wrong-signed value could exact-match an internal
    // balance or transaction and leave a malformed statement apparently reconciled, so the caller must
    // reject the record instead.
    private static CamtAmountResult TrySignedAmount(XElement element, string fallbackCurrency, bool retainedReplay, out decimal signed, out string currency)
    {
        signed = 0m;
        var amountElement = Element(element, "Amt");
        var currencyAttribute = amountElement?.Attribute("Ccy");
        // ISO 20022 requires an ISO 4217 code here, so a minor unit such as GBp is invalid evidence.
        var majorUnit = StatementCurrencyReading.TryMajor(
            currencyAttribute is null ? fallbackCurrency : currencyAttribute.Value, retainedReplay, out var stated, out _);
        currency = stated ?? string.Empty;
        // Amt is an unsigned magnitude; CdtDbtInd owns its direction. NumberStyles.Number
        // accepts grouping commas (even "1,25" as 125) and negative values that invert a debit.
        if (amountElement is null
            || !decimal.TryParse(amountElement.Value.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var magnitude)
            || magnitude < 0m)
        {
            return CamtAmountResult.BadAmount;
        }

        if (!TryResolveDirection(element, out var negative))
        {
            return CamtAmountResult.BadDirection;
        }

        if (!majorUnit || !CurrencyCodeCatalog.IsRecognized(currency))
        {
            return CamtAmountResult.BadCurrency;
        }

        signed = negative ? -magnitude : magnitude;
        return CamtAmountResult.Ok;
    }

    // Resolves the sign from the credit/debit indicator. Only recognized codes are honored: CRDT is a
    // credit (positive) and DBIT a debit (negative); the reversal codes some banks emit in place of a
    // separate flag invert the base direction — a reversal of a credit (RCRD) behaves as a debit and a
    // reversal of a debit (RDBT) as a credit. A separate reversal flag (RvslInd) flips a standard
    // CRDT/DBIT entry. A missing or unrecognized indicator is rejected rather than assumed to be a
    // positive credit: assuming credit would give a malformed debit the opposite sign and let it
    // exact-match an internal positive balance or transaction.
    private static bool TryResolveDirection(XElement element, out bool negative)
    {
        negative = false;
        var indicator = Value(element, "CdtDbtInd");
        if (string.IsNullOrWhiteSpace(indicator))
        {
            return false;
        }

        var isCredit = string.Equals(indicator, "CRDT", StringComparison.OrdinalIgnoreCase);
        var isDebit = string.Equals(indicator, "DBIT", StringComparison.OrdinalIgnoreCase);
        var isReversalOfCredit = string.Equals(indicator, "RCRD", StringComparison.OrdinalIgnoreCase);
        var isReversalOfDebit = string.Equals(indicator, "RDBT", StringComparison.OrdinalIgnoreCase);
        if (!isCredit && !isDebit && !isReversalOfCredit && !isReversalOfDebit)
        {
            return false;
        }

        negative = isDebit || isReversalOfCredit;
        // The reversal codes already encode the inversion; only a standard CRDT/DBIT entry is flipped by
        // a standalone RvslInd flag.
        if ((isCredit || isDebit) && IsReversal(Value(element, "RvslInd")))
        {
            negative = !negative;
        }

        return true;
    }

    private static bool IsReversal(string? reversalIndicator)
        => string.Equals(reversalIndicator, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(reversalIndicator, "1", StringComparison.Ordinal);

    // Returns the statement's account identifier (IBAN, else Othr/Id), or null when neither is present.
    private static string? ResolveAccount(XElement? accountElement)
    {
        var idElement = Element(accountElement, "Id");
        var iban = Value(idElement, "IBAN");
        if (!string.IsNullOrWhiteSpace(iban))
        {
            return iban.Trim();
        }

        var other = Value(Element(idElement, "Othr"), "Id");
        return string.IsNullOrWhiteSpace(other) ? null : other.Trim();
    }

    // Compare only unqualified, date-only closes. A timestamp needs a bank cutoff policy.
    // Keep this stricter than historical import so a refused comparison cannot change replay.
    private static void CaptureClosingCash(ClosingCashCapture cash, XElement balance, string accountCurrency, StatementChoiceDto period)
    {
        var type = Element(balance, "Tp");
        var choice = Element(type, "CdOrPrtry");
        var code = Value(choice, "Cd")?.ToUpperInvariant();
        if (code is not ("CLBD" or "CLAV"))
            return;

        var amount = Element(balance, "Amt");
        var date = Element(balance, "Dt");
        var raw = amount?.Value.Trim();
        // At most 28 digits (including fractional digits) always fit decimal without rounding.
        if (Elements(balance, "Tp").Count() != 1 || type!.Elements().Count() != 1
            || choice!.Elements().Count() != 1 || Element(balance, "CdtLine") is not null
            || Elements(balance, "Amt").Count() != 1 || amount!.HasElements
            || raw is null || raw.Length > 29 || raw.Count(char.IsAsciiDigit) > 28
            || Elements(balance, "CdtDbtInd").Count() != 1 || Value(balance, "CdtDbtInd") is not ("CRDT" or "DBIT")
            || Element(balance, "RvslInd") is not null
            || Elements(balance, "Dt").Count() != 1 || date!.Elements().Count() != 1
            || !DateOnly.TryParseExact(Value(date, "Dt"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asOf)
            || TrySignedAmount(balance, accountCurrency, false, out var signed, out var currency) != CamtAmountResult.Ok)
        {
            cash.Refuse("invalid-or-unsupported-closing-balance");
            return;
        }

        if (asOf < period.PeriodStart || asOf > period.PeriodEnd
            || (!string.IsNullOrWhiteSpace(accountCurrency) && !string.Equals(accountCurrency, currency, StringComparison.OrdinalIgnoreCase)))
            cash.Refuse("incompatible-date-or-currency");
        else
            cash.Observe(asOf, currency, signed, available: code == "CLAV");
    }

    private static string? BalanceCode(XElement balance)
        => Value(Element(Element(balance, "Tp"), "CdOrPrtry"), "Cd");

    // camt.053.001.02 carries the entry status as a simple <Sts> code (BOOK/PDNG/INFO); later
    // versions nest it under <Sts><Cd>. Resolve either shape and normalize to an upper-case code.
    private static string? EntryStatus(XElement entry)
    {
        var status = Element(entry, "Sts");
        if (status is null)
        {
            return null;
        }

        var code = Value(status, "Cd") ?? status.Value?.Trim();
        return string.IsNullOrWhiteSpace(code) ? null : code.ToUpperInvariant();
    }

    private static DateOnly? BalanceDate(XElement balance) => ResolveDate(Element(balance, "Dt"));

    private static DateOnly? EntryDate(XElement entry, string tag) => ResolveDate(Element(entry, tag));

    private static DateOnly? ResolveDate(XElement? dateContainer)
    {
        if (dateContainer is null)
        {
            return null;
        }

        var raw = Value(dateContainer, "Dt") ?? Value(dateContainer, "DtTm");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            ? DateOnly.FromDateTime(timestamp.UtcDateTime)
            : null;
    }

    private static string? EntryReference(XElement entry)
    {
        var accountServicerReference = Value(entry, "AcctSvcrRef");
        if (!string.IsNullOrWhiteSpace(accountServicerReference))
        {
            return accountServicerReference.Trim();
        }

        var references = Descendants(entry, "Refs").FirstOrDefault();
        var endToEnd = Value(references, "EndToEndId");
        return string.IsNullOrWhiteSpace(endToEnd) || string.Equals(endToEnd, "NOTPROVIDED", StringComparison.OrdinalIgnoreCase)
            ? null
            : endToEnd.Trim();
    }

    // Namespace-agnostic navigation: camt.053 ships in several versions (001.02, 001.08, ...) under
    // different namespaces, so elements are matched by local name.
    private static IEnumerable<XElement> Elements(XElement? parent, string localName)
        => parent is null ? [] : parent.Elements().Where(element => string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal));

    private static IEnumerable<XElement> Descendants(XElement? root, string localName)
        => root is null ? [] : root.Descendants().Where(element => string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal));

    private static XElement? Element(XElement? parent, string localName) => Elements(parent, localName).FirstOrDefault();

    private static string? Value(XElement? parent, string localName) => Element(parent, localName)?.Value?.Trim();

    private static StatementParseResult EmptyResult(IReadOnlyList<StatementParseIssue> issues)
        => new(ConnectorId, null, [], [], [], issues, new StatementFormatFingerprint(string.Empty, [], "camt053"));
}
