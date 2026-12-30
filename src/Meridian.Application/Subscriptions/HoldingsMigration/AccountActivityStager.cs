using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.FileExchange;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Export;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>The account's retained activity as it stood when a file was previewed.</summary>
public sealed record AccountActivityRegisterSnapshot(string HeadHash, IReadOnlyList<AccountActivityRegisterEntry> Entries)
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    public static AccountActivityRegisterSnapshot Empty { get; } = new(GenesisHash, []);

    /// <summary>The latest retained observation of each source transaction.</summary>
    public IReadOnlyDictionary<string, AccountActivityRegisterEntry> Latest()
        => Entries.GroupBy(e => e.SourceTransactionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Sequence)!, StringComparer.Ordinal);

    /// <summary>The latest observation of each transaction the source has not cancelled.</summary>
    public IReadOnlyList<AccountActivityRegisterEntry> Effective()
        => Latest().Values.Where(e => e.Cancellation is null).OrderBy(e => e.Sequence).ToArray();
}

/// <summary>
/// Interprets one untrusted transaction file through one profile revision and classifies it against
/// the account's retained activity. Pure and deterministic: identical bytes, profile revision and
/// register head always produce the same rows, diagnostics, totals and stage hash. Nothing here
/// mutates financial state, and no activity is ever deduplicated by amount, date or instrument alone.
/// </summary>
public static class AccountActivityStager
{
    public const int MaxRows = 200_000;
    private const int MaxRevision = 1_000_000;
    private const decimal MaxSplitTerm = 1_000_000m;
    private const decimal MinSplitTerm = 0.000001m;

    /// <summary>
    /// Largest accepted magnitude for any quantity, price or amount. Products of two such values and
    /// totals over the row limit stay well inside the decimal range, so no check can overflow.
    /// </summary>
    public const decimal MaxMagnitude = 100_000_000_000_000m;

    public static AccountActivityStage Stage(
        byte[] content, string fileName, AccountActivityProfileRecord profileRecord,
        AccountActivityRegisterSnapshot register, string tenantId, string companyId, string actor, DateTimeOffset stagedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(profileRecord);
        ArgumentNullException.ThrowIfNull(register);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (content.Length > HoldingsSnapshotStager.MaxSourceBytes)
            throw new ArgumentException($"Activity files are limited to {HoldingsSnapshotStager.MaxSourceBytes} bytes.");
        var profile = profileRecord.Profile;
        if (profile.CashSign is not { } cashSign || !Enum.IsDefined(cashSign))
            throw new ArgumentException("The profile does not state a supported net cash sign convention.");
        var sourceHash = Sha256Digest.Compute(content);
        var diagnostics = new List<HoldingsDiagnostic>();
        var rows = new List<StagedActivityRow>();
        var headers = new List<string>();
        var unmapped = new List<string>();
        var fileBlocked = false;

        AccountActivityStage Finish()
        {
            ApplyInFileIdentityRules(rows, diagnostics);
            var accounts = rows.Where(r => r.Disposition != ActivityRowDisposition.Rejected && r.AccountId is not null)
                .Select(r => r.AccountId!).Distinct(StringComparer.Ordinal).ToArray();
            if (accounts.Length > 1)
            {
                fileBlocked = true;
                diagnostics.Add(new(null, AccountActivitySchema.AccountId, "MultipleAccounts", HoldingsDiagnosticSeverity.Blocking,
                    $"The file holds {accounts.Length} external accounts; stage one account per file."));
            }
            var accountId = accounts.Length == 1 ? accounts[0] : null;
            // A register belongs to one source account; a snapshot for another account is never applied.
            var applicable = accountId is not null && register.Entries.All(e => e.Row.AccountId == accountId) ? register : AccountActivityRegisterSnapshot.Empty;
            Classify(rows, diagnostics, applicable);
            if (!rows.Any(r => r.Disposition == ActivityRowDisposition.Accepted) && !fileBlocked)
            {
                fileBlocked = true;
                diagnostics.Add(new(null, null, "EmptyPopulation", HoldingsDiagnosticSeverity.Blocking, "The file holds no interpretable activity rows."));
            }
            var effective = rows.Where(r => r.IsEffective).ToArray();
            var notInFile = fileBlocked ? [] : FindRetainedNotInFile(rows, applicable, diagnostics);
            var excluded = rows.Any(r => r.Disposition == ActivityRowDisposition.Rejected || r.Classification == ActivityRegisterClassification.Conflict);
            var status = fileBlocked ? ActivityStageStatus.Blocked : excluded ? ActivityStageStatus.ReadyWithExclusions : ActivityStageStatus.Ready;
            // Classification must precede draft eligibility. Keep the original measurements even on review.
            for (var i = 0; i < rows.Count; i++)
            {
                var item = rows[i];
                if (item.JournalPreview is not { } preview)
                    continue;
                if (item.Classification == ActivityRegisterClassification.New && !fileBlocked
                    && item.Disposition == ActivityRowDisposition.Accepted)
                    continue;
                var reason = item.Classification switch
                {
                    ActivityRegisterClassification.Revision => "Adjustment required. Review reversal and rebook against the original evidence.",
                    ActivityRegisterClassification.Unchanged => "Already retained.",
                    _ => preview.ReviewReason ?? "Excluded from import. Review row and file diagnostics."
                };
                rows[i] = item with { JournalPreview = preview with { JournalLines = [], ReviewReason = reason } };
            }
            var stageHash = Sha256Digest.ComputeUtf8(string.Join('\n', AccountActivitySchema.SchemaId,
                AccountActivitySchema.SchemaVersion.ToString(CultureInfo.InvariantCulture), sourceHash, profile.ProfileId,
                profileRecord.Revision.ToString(CultureInfo.InvariantCulture), profileRecord.ProfileHash, applicable.HeadHash)
                // A file staged before these readings existed must not return its earlier, narrower preview.
                + (rows.Any(r => r.JournalPreview is not null) ? "\nmeasured-activity-v1" : string.Empty)
                + (rows.Any(r => r.ActivityType == AccountActivityType.CorporateAction) ? "\ncorporate-action-v1" : string.Empty)
                + (notInFile.Count > 0 ? "\nnot-in-file-v1" : string.Empty));
            var stageId = Sha256Digest.ComputeUtf8(tenantId + "\n" + companyId + "\n" + stageHash)[..32];
            var tradeDates = effective.Where(r => r.TradeDate is not null).Select(r => r.TradeDate!.Value).ToArray();
            return new AccountActivityStage(
                stageId, stageHash, tenantId, companyId, AccountActivitySchema.SchemaId, AccountActivitySchema.SchemaVersion,
                profile.ProfileId, profileRecord.Revision, profileRecord.ProfileHash, profile.SourceSystem,
                HoldingsSnapshotStager.SafeFileName(fileName, "activity.csv"), sourceHash, content.Length,
                accountId, tradeDates.Length == 0 ? null : tradeDates.Min(), tradeDates.Length == 0 ? null : tradeDates.Max(),
                applicable.HeadHash, applicable.Entries.Count, actor, stagedAtUtc, status, AccountActivitySchema.HistoryClaim,
                headers, unmapped, rows,
                diagnostics.OrderBy(d => d.RowNumber ?? 0).ThenBy(d => d.Field, StringComparer.Ordinal).ThenBy(d => d.Code, StringComparer.Ordinal).ToArray(),
                rows.Where(r => r.Classification is not null)
                    .GroupBy(r => r.Classification!.Value.ToString(), StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                ComputeControlTotals(effective))
            { NotInFile = notInFile.Count == 0 ? null : notInFile };
        }

        var conventions = new ExchangeCellConventions(profile.DateFormat, profile.DecimalConvention == HoldingsDecimalConvention.Comma)
            .WithWholeNumberColumns(profile.Columns, AccountActivitySchema.SchemaVersionField, AccountActivitySchema.SourceRevision);
        var isOfx = OfxActivityReader.IsOfx(content);
        if (isOfx && (profile.ActivityTypeValues is not { Count: > 0 } || cashSign != ActivityCashSignConvention.InflowPositive))
        {
            fileBlocked = true;
            diagnostics.Add(new(null, null, "ProfileNotForOfx", HoldingsDiagnosticSeverity.Blocking,
                $"The file is OFX. Use '{AccountActivitySchema.OfxProfileId}', or a profile that maps OFX transaction codes and states InflowPositive cash."));
            return Finish();
        }
        var table = isOfx ? OfxActivityReader.Read(content, conventions, MaxRows)
            : ExchangeTableReader.Read(content, profile.Delimiter, conventions, MaxRows, "Activity files");
        ExchangeTableReader.AddNotes(table, diagnostics);
        if (table.FileIssue is { } fileIssue)
        {
            fileBlocked = true;
            diagnostics.Add(new(fileIssue.RowNumber, fileIssue.Column, fileIssue.Code, HoldingsDiagnosticSeverity.Blocking, fileIssue.Message));
            return Finish();
        }
        headers.AddRange(table.Headers);
        // The original v1 headers and profile hash remain valid. Custom mappings still enforce schema drift.
        var bindings = new Dictionary<string, string>(profile.Columns, StringComparer.Ordinal);
        if (profile.ProfileId == AccountActivitySchema.CanonicalProfileId)
        {
            foreach (var field in AccountActivitySchema.ComponentFields.Keys.Concat(AccountActivitySchema.SplitFields))
                if (headers.Contains(field, StringComparer.OrdinalIgnoreCase))
                    bindings[field] = field;
        }
        var indexes = ExchangeTableReader.BindColumns(table, bindings, profile.ProfileId, profileRecord.Revision, diagnostics, unmapped);
        if (diagnostics.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking))
        {
            fileBlocked = true;
            return Finish();
        }

        foreach (var row in table.Rows)
        {
            if (ExchangeTableReader.TryRejectUnreadableRow(row, headers.Count, diagnostics))
            {
                rows.Add(RejectedRow(row.RowNumber, row.Values));
                continue;
            }
            rows.Add(InterpretRow(row.RowNumber, row.Values, indexes, profile, cashSign, diagnostics));
        }
        if (table.RowLimitExceededAtRow is { } limitRow)
        {
            fileBlocked = true;
            diagnostics.Add(new(limitRow, null, "RowLimitExceeded", HoldingsDiagnosticSeverity.Blocking,
                $"Activity files are limited to {MaxRows} data rows; split the file by period."));
        }
        return Finish();
    }

    private static StagedActivityRow RejectedRow(int rowNumber, IReadOnlyList<string> values)
        => new(rowNumber, ActivityRowDisposition.Rejected, null, null, null, null, null, null, null, null, null, null, null, null,
            null, null, 1, null, null, values.ToArray());

    private static StagedActivityRow InterpretRow(
        int rowNumber, IReadOnlyList<string> values, IReadOnlyDictionary<string, int> indexes,
        AccountActivityProfile profile, ActivityCashSignConvention cashSign, List<HoldingsDiagnostic> diagnostics)
    {
        var row = new List<HoldingsDiagnostic>();
        void Block(string? field, string code, string message) => row.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Blocking, message));
        void Warn(string? field, string code, string message) => row.Add(new(rowNumber, field, code, HoldingsDiagnosticSeverity.Warning, message));

        string? FromColumn(string field)
        {
            if (!indexes.TryGetValue(field, out var index))
                return null;
            var value = values[index].Trim();
            return value.Length == 0 ? null : value;
        }
        string? Raw(string field)
        {
            var value = FromColumn(field);
            if (value is null && profile.Constants is not null && profile.Constants.TryGetValue(field, out var constant))
                value = string.IsNullOrWhiteSpace(constant) ? null : constant.Trim();
            return value;
        }
        string? Text(string field, bool required)
        {
            var value = Raw(field);
            if (value is null)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required.");
                return null;
            }
            if (value.Length > HoldingsSnapshotStager.MaxFieldLength)
            {
                Block(field, "FieldTooLong", $"'{field}' exceeds {HoldingsSnapshotStager.MaxFieldLength} characters.");
                return null;
            }
            if (HoldingsSnapshotStager.LooksLikeFormula(value) || !SurvivesCsvExport(value))
            {
                Block(field, "UntrustedFormulaText", $"'{field}' looks like spreadsheet formula text and is not imported.");
                return null;
            }
            return value;
        }
        decimal? Number(string field, bool required)
        {
            var value = Raw(field);
            if (value is null)
            {
                if (required)
                    Block(field, "MissingField", $"'{field}' is required; a missing value is not treated as zero.");
                return null;
            }
            if (HoldingsSnapshotStager.TryParseDecimal(value, profile.DecimalConvention, out var number))
            {
                if (Math.Abs(number) <= MaxMagnitude)
                    return number;
                Block(field, "NumberOutOfRange", $"'{field}' exceeds {MaxMagnitude.ToString("N0", CultureInfo.InvariantCulture)} in magnitude; such values cannot be checked or totalled safely.");
                return null;
            }
            Block(field, "InvalidNumber",
                $"'{field}' value is not a plain {(profile.DecimalConvention == HoldingsDecimalConvention.Point ? "point" : "comma")}-decimal number; grouping separators, currency symbols, percent signs and parentheses are not interpreted.");
            return null;
        }
        decimal? Magnitude(string field, bool required)
        {
            var value = Number(field, required);
            if (value is < 0m)
            {
                Block(field, "NegativeMagnitude", $"'{field}' is a magnitude in v1; the activity type and net cash amount carry direction.");
                return null;
            }
            return value;
        }
        DateOnly? Date(string field, bool required)
        {
            var raw = Text(field, required);
            if (raw is null)
                return null;
            if (DateOnly.TryParseExact(raw, profile.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return parsed;
            Block(field, "InvalidDate", $"'{raw}' does not match the profile date format '{profile.DateFormat}'.");
            return null;
        }
        void NotApplicable(string field, string typeCode)
        {
            if (FromColumn(field) is not null)
                Block(field, "FieldNotApplicable", $"A {typeCode} row carries '{field}'; its meaning is ambiguous.");
        }
        void Ignored(string field, string typeCode, string reason)
        {
            if (FromColumn(field) is not null)
                Warn(field, "FieldIgnored", $"'{field}' on a {typeCode} row is not imported ({reason}); it is retained only in the source evidence.");
        }

        (decimal?, decimal?) SplitRatio()
        {
            var from = Number(AccountActivitySchema.SplitFrom, required: false);
            var to = Number(AccountActivitySchema.SplitTo, required: false);
            if (from is null && to is null)
                return (null, null);
            if (from is null || to is null)
                Block(AccountActivitySchema.SplitFrom, "IncompleteSplitRatio", "State both split_from and split_to, or neither.");
            else if (from is < MinSplitTerm or > MaxSplitTerm || to is < MinSplitTerm or > MaxSplitTerm || from == to)
                Block(AccountActivitySchema.SplitFrom, "InvalidSplitRatio",
                    $"A split ratio needs two different numbers from {MinSplitTerm.ToString(CultureInfo.InvariantCulture)} to {MaxSplitTerm.ToString("N0", CultureInfo.InvariantCulture)}.");
            else
                return (from, to);
            return (null, null);
        }

        var version = FromColumn(AccountActivitySchema.SchemaVersionField);
        if (version is not null && version != AccountActivitySchema.SchemaVersion.ToString(CultureInfo.InvariantCulture))
            Block(AccountActivitySchema.SchemaVersionField, "UnsupportedSchemaVersion",
                $"Row declares {AccountActivitySchema.SchemaId} version '{version}'; only version {AccountActivitySchema.SchemaVersion} is supported and other versions are not reinterpreted.");

        AccountActivityType? type = null;
        var rawType = Text(AccountActivitySchema.ActivityType, required: true);
        if (rawType is not null)
        {
            var code = profile.ActivityTypeValues is { Count: > 0 }
                ? profile.ActivityTypeValues.FirstOrDefault(p => string.Equals(p.Key.Trim(), rawType, StringComparison.OrdinalIgnoreCase)).Value
                : rawType.ToLowerInvariant();
            if (code is not null && AccountActivitySchema.Vocabulary.TryGetValue(code, out var mapped))
                type = mapped;
            else
                Block(AccountActivitySchema.ActivityType, "UnsupportedActivityType",
                    $"Activity type '{rawType}' is not mapped to a supported v1 activity; it is not guessed from its name.");
        }

        var accountId = Text(AccountActivitySchema.AccountId, required: true);
        var tradeDate = Date(AccountActivitySchema.TradeDate, required: true);
        var settlementDate = Date(AccountActivitySchema.SettlementDate, required: false);
        if (tradeDate is not null && settlementDate is not null && settlementDate < tradeDate)
            Block(AccountActivitySchema.SettlementDate, "SettlementBeforeTrade", "The settlement date precedes the trade date.");
        string? currency = null;
        var rawCurrency = Text(AccountActivitySchema.Currency, required: true);
        if (rawCurrency is not null)
        {
            if (!ProviderCurrencyCodes.TryNormalizeMajorUnit(rawCurrency, out var upper, out var refusal))
                Block(AccountActivitySchema.Currency, "MinorUnitCurrency", refusal!);
            else if (upper is { Length: 3 } && upper.All(c => c is >= 'A' and <= 'Z'))
                currency = upper;
            else
                Block(AccountActivitySchema.Currency, "InvalidCurrency", $"'{rawCurrency}' is not an ISO 4217 alphabetic currency code.");
        }
        var transactionId = Text(AccountActivitySchema.SourceTransactionId, required: true);
        var revision = 1;
        if (Text(AccountActivitySchema.SourceRevision, required: false) is { } rawRevision)
        {
            if (!int.TryParse(rawRevision, NumberStyles.None, CultureInfo.InvariantCulture, out revision) || revision is < 1 or > MaxRevision)
            {
                Block(AccountActivitySchema.SourceRevision, "InvalidRevision", $"Source revision '{rawRevision}' must be a whole number from 1 to {MaxRevision}.");
                revision = 1;
            }
        }

        string? idType = null, instrumentId = null;
        decimal? quantity = null, price = null, gross = null, fees = null, net = null, splitFrom = null, splitTo = null;
        var measured = type == AccountActivityType.LoanRepayment
            || AccountActivitySchema.ComponentFields.Keys.Any(field => FromColumn(field) is not null);
        if (type is { } t)
        {
            var typeCode = AccountActivitySchema.Code(t);
            var isTrade = t is AccountActivityType.Buy or AccountActivityType.Sell;
            var isTransfer = t is AccountActivityType.TransferIn or AccountActivityType.TransferOut;
            var isExternalCash = t is AccountActivityType.Deposit or AccountActivityType.Withdrawal;
            var isCorporateAction = t == AccountActivityType.CorporateAction;
            var instrumentRequired = isTrade || isTransfer || isCorporateAction || t == AccountActivityType.Dividend;

            if (isExternalCash)
            {
                NotApplicable(AccountActivitySchema.InstrumentId, typeCode);
                NotApplicable(AccountActivitySchema.Quantity, typeCode);
            }
            else
            {
                instrumentId = Text(AccountActivitySchema.InstrumentId, instrumentRequired)?.ToUpperInvariant();
                // An optional instrument (interest, fee) is identified only when the row names one.
                if (instrumentId is not null || instrumentRequired)
                    idType = Text(AccountActivitySchema.InstrumentIdType, required: true)?.ToUpperInvariant();
            }

            if (isTrade || isTransfer)
            {
                var signed = Number(AccountActivitySchema.Quantity, required: true);
                if (signed == 0m)
                    Block(AccountActivitySchema.Quantity, "ZeroQuantity", $"A {typeCode} of zero units changes nothing; its meaning is ambiguous.");
                else if (signed < 0m && t is AccountActivityType.Buy or AccountActivityType.TransferIn)
                    Block(AccountActivitySchema.Quantity, "QuantityDirectionConflict", $"A {typeCode} states a negative quantity.");
                else if (signed is { } q)
                    quantity = Math.Abs(q);
            }
            else if (!isCorporateAction)
            {
                Ignored(AccountActivitySchema.Quantity, typeCode, "it is not a change in units held");
            }

            if (isCorporateAction)
            {
                quantity = Number(AccountActivitySchema.Quantity, required: false);
                if (Number(AccountActivitySchema.NetCashAmount, required: false) is { } cash)
                {
                    if (cash != 0m && cashSign == ActivityCashSignConvention.UnsignedByActivityType)
                        Block(AccountActivitySchema.NetCashAmount, "AmbiguousCashDirection",
                            "A corporate action can pay or charge cash, so an unsigned amount does not state its direction. State the cash as its own row.");
                    else
                        net = Normalize(t, cash, cashSign, Block);
                }
                if (quantity is null or 0m && net is null or 0m)
                    Block(AccountActivitySchema.Quantity, "EmptyCorporateAction",
                        "A corporate action must state the signed change in units held, the cash it moved, or both.");
                (splitFrom, splitTo) = SplitRatio();
                if (splitFrom is not null && FromColumn(AccountActivitySchema.Quantity) is null)
                    Block(AccountActivitySchema.Quantity, "SplitWithoutUnits",
                        "A row that states a ratio must state the change in units it caused; write 0 when none were delivered. State cash in lieu as its own row, without a ratio.");
                foreach (var field in new[] { AccountActivitySchema.Price, AccountActivitySchema.GrossAmount, AccountActivitySchema.Fees })
                    Ignored(field, typeCode, "only the change in units and the net cash are read");
            }
            else
            {
                foreach (var field in AccountActivitySchema.SplitFields)
                    Ignored(field, typeCode, "only a corporate_action states a ratio");
            }

            if (isTransfer)
            {
                foreach (var field in new[] { AccountActivitySchema.Price, AccountActivitySchema.GrossAmount, AccountActivitySchema.Fees, AccountActivitySchema.NetCashAmount })
                    NotApplicable(field, typeCode + " (a security transfer moves no cash; state any cash as its own row)");
            }
            else if (!isCorporateAction)
            {
                if (isTrade)
                {
                    price = Number(AccountActivitySchema.Price, required: false);
                    if (price is <= 0m)
                    {
                        Block(AccountActivitySchema.Price, "InvalidPrice", "A trade price must be positive.");
                        price = null;
                    }
                }
                else
                {
                    Ignored(AccountActivitySchema.Price, typeCode, "only trades carry a price");
                }
                var grossRequired = (isTrade && !measured) || t is AccountActivityType.Dividend or AccountActivityType.Interest;
                if (isExternalCash)
                    Ignored(AccountActivitySchema.GrossAmount, typeCode, "an external cash movement is stated by its net amount");
                else
                    gross = Magnitude(AccountActivitySchema.GrossAmount, grossRequired);
                if (isTrade || t is AccountActivityType.LoanRepayment or AccountActivityType.Dividend or AccountActivityType.Interest)
                    fees = Magnitude(AccountActivitySchema.Fees, required: false);
                else
                    Ignored(AccountActivitySchema.Fees, typeCode, "a fee or external cash row is its own amount");

                var stated = Number(AccountActivitySchema.NetCashAmount, required: true);
                if (stated is { } amount)
                    net = Normalize(t, amount, cashSign, Block);
                if (!measured && net is { } n)
                    CheckCashSemantics(t, typeCode, n, gross, fees, Block, Warn);
                if (isTrade && quantity is { } units && price is { } unitPrice && gross is { } g)
                {
                    var scale = (decimal.GetBits(g)[3] >> 16) & 0xFF;
                    if (Math.Round(units * unitPrice, scale, MidpointRounding.AwayFromZero) != g)
                        Warn(AccountActivitySchema.Price, "GrossPriceDifference",
                            $"Quantity x price ({(units * unitPrice).ToString(CultureInfo.InvariantCulture)}) differs from the gross amount ({g.ToString(CultureInfo.InvariantCulture)}). This can reflect a contract multiplier, accrued interest or a price basis v1 does not carry; the gross amount is used and the price is an observation.");
                }
            }
        }

        ActivityJournalPreview? preview = null;
        if (measured)
        {
            ActivityComponent Part(string id, string field, decimal? amount)
                => new(id, amount, currency, profile.Columns.GetValueOrDefault(field, field), transactionId, revision);
            var components = AccountActivitySchema.ComponentFields
                .Where(pair => indexes.ContainsKey(pair.Key) && (FromColumn(pair.Key) is not null
                    || pair.Value == AccountingEconomicComponents.Principal
                    || (type == AccountActivityType.Buy && pair.Value is AccountingEconomicComponents.AccruedInterest or AccountingEconomicComponents.Commission)))
                .Select(pair => Part(pair.Value, pair.Key, Magnitude(pair.Key, false))).ToArray();
            var classification = type switch
            {
                AccountActivityType.Buy => MeasuredActivityJournal.Purchase,
                AccountActivityType.LoanRepayment => MeasuredActivityJournal.Repayment,
                _ => "unclassified"
            };
            preview = MeasuredActivityJournal.Preview(classification,
                Part("cash", AccountActivitySchema.NetCashAmount, net), components, gross, fees);
            if (preview.ReviewReason is { } reason)
                Block(AccountActivitySchema.NetCashAmount, "ComponentReview", reason);
        }
        diagnostics.AddRange(row);
        var rejected = row.Any(d => d.Severity == HoldingsDiagnosticSeverity.Blocking);
        var staged = new StagedActivityRow(rowNumber, rejected ? ActivityRowDisposition.Rejected : ActivityRowDisposition.Accepted, null,
            type, accountId, tradeDate, settlementDate, idType, instrumentId, quantity, price, gross, fees, net, currency,
            transactionId, revision, null, null, values.ToArray())
        { JournalPreview = preview, SplitFrom = splitFrom, SplitTo = splitTo };
        return rejected ? staged : staged with { ContentHash = ContentHash(staged) };
    }

    /// <summary>
    /// Whether canonical export writes the text back unchanged. The export guard neutralizes every
    /// semicolon-separated segment that a spreadsheet could evaluate, so such text would come back
    /// as a different identity on reimport; it is refused at staging instead.
    /// </summary>
    internal static bool SurvivesCsvExport(string value)
        => string.Equals(string.Join(';', value.Split(';').Select(SpreadsheetFormulaGuard.Neutralize)), value, StringComparison.Ordinal);

    /// <summary>Converts a stated amount to inflow-positive under the profile's declared convention.</summary>
    private static decimal? Normalize(AccountActivityType type, decimal amount, ActivityCashSignConvention convention, Action<string?, string, string> block)
    {
        switch (convention)
        {
            case ActivityCashSignConvention.InflowPositive:
                return amount;
            case ActivityCashSignConvention.OutflowPositive:
                return -amount;
            case ActivityCashSignConvention.UnsignedByActivityType:
                if (amount < 0m)
                {
                    block(AccountActivitySchema.NetCashAmount, "SignedAmountUnderUnsignedConvention",
                        "The profile states unsigned amounts, but this amount is negative; its direction is ambiguous.");
                    return null;
                }
                return type is AccountActivityType.Buy or AccountActivityType.Fee or AccountActivityType.Withdrawal ? -amount : amount;
            default:
                throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unsupported net cash sign convention.");
        }
    }

    /// <summary>
    /// Cash settlement arithmetic in inflow-positive terms: a buy pays gross plus fees, a sale or
    /// income receipt receives gross less fees. Unknown fees are never treated as zero; the
    /// unexplained difference is reported instead. This checks cash mechanics only; it does not
    /// decide how fees are recognised in cost basis or expense.
    /// </summary>
    private static void CheckCashSemantics(
        AccountActivityType type, string typeCode, decimal net, decimal? gross, decimal? fees,
        Action<string?, string, string> block, Action<string?, string, string> warn)
    {
        string F(decimal value) => value.ToString(CultureInfo.InvariantCulture);
        var outflow = type is AccountActivityType.Buy or AccountActivityType.Fee or AccountActivityType.Withdrawal;
        if (type == AccountActivityType.Fee)
        {
            if (net >= 0m)
                block(AccountActivitySchema.NetCashAmount, "CashDirectionConflict", "A fee must take cash out of the account.");
            else if (gross is { } feeGross && feeGross != -net)
                block(AccountActivitySchema.NetCashAmount, "CashArithmeticMismatch", $"The fee's gross amount {F(feeGross)} differs from its net cash {F(-net)}.");
            return;
        }
        if (gross is null || type is AccountActivityType.Deposit or AccountActivityType.Withdrawal)
        {
            if (outflow ? net >= 0m : net <= 0m)
                block(AccountActivitySchema.NetCashAmount, "CashDirectionConflict",
                    $"A {typeCode} must {(outflow ? "take cash out of" : "bring cash into")} the account under the profile's sign convention.");
            return;
        }
        var g = gross.Value;
        var expected = type == AccountActivityType.Buy ? -(g + (fees ?? 0m)) : g - (fees ?? 0m);
        if (fees is not null)
        {
            if (net != expected)
                block(AccountActivitySchema.NetCashAmount, "CashArithmeticMismatch",
                    $"Net cash {F(net)} does not equal {(type == AccountActivityType.Buy ? "-(gross + fees)" : "gross - fees")} = {F(expected)}.");
            return;
        }
        // Fees unknown: the direction must still hold, and the gap between gross and net is the implied charge.
        if (outflow ? net >= 0m : net <= 0m)
        {
            block(AccountActivitySchema.NetCashAmount, "CashDirectionConflict",
                $"A {typeCode} with no stated fees must {(outflow ? "take cash out of" : "bring cash into")} the account under the profile's sign convention.");
            return;
        }
        var implied = type == AccountActivityType.Buy ? -net - g : g - net;
        if (implied < 0m)
            block(AccountActivitySchema.NetCashAmount, "CashArithmeticMismatch",
                $"Net cash {F(net)} {(type == AccountActivityType.Buy ? "pays less than" : "receives more than")} the gross amount {F(g)}; no charge explains that.");
        else
            warn(AccountActivitySchema.Fees, "UnknownFees", implied == 0m
                ? "Fees are not stated; they are recorded as unknown, not zero."
                : $"Fees are not stated; {F(implied)} of net cash is unattributed and recorded as unknown charges, not zero.");
    }

    /// <summary>In-file identity: exact repeats are duplicates, later revisions supersede earlier ones, reused identities are rejected.</summary>
    private static void ApplyInFileIdentityRules(List<StagedActivityRow> rows, List<HoldingsDiagnostic> diagnostics)
    {
        var accepted = rows.Where(r => r.Disposition == ActivityRowDisposition.Accepted).ToArray();
        var updates = new Dictionary<int, ActivityRowDisposition>();
        foreach (var group in accepted.GroupBy(r => r.SourceTransactionId!, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var revisions = group.GroupBy(r => r.SourceRevision).OrderBy(g => g.Key).ToArray();
            if (revisions.Any(r => r.Select(x => x.ContentHash).Distinct(StringComparer.Ordinal).Count() > 1))
            {
                foreach (var conflicting in group)
                {
                    updates[conflicting.RowNumber] = ActivityRowDisposition.Rejected;
                    diagnostics.Add(new(conflicting.RowNumber, AccountActivitySchema.SourceTransactionId, "ConflictingRowsInFile", HoldingsDiagnosticSeverity.Blocking,
                        $"Source transaction '{group.Key}' appears with different content under the same revision; neither observation is chosen."));
                }
                continue;
            }
            foreach (var revision in revisions)
            {
                foreach (var repeat in revision.Skip(1))
                {
                    updates[repeat.RowNumber] = ActivityRowDisposition.Duplicate;
                    diagnostics.Add(new(repeat.RowNumber, AccountActivitySchema.SourceTransactionId, "RepeatedRow", HoldingsDiagnosticSeverity.Warning,
                        $"Row repeats source transaction '{group.Key}' revision {revision.Key} exactly (row {revision.First().RowNumber}); it is counted once."));
                }
            }
            foreach (var older in revisions[..^1])
            {
                var first = older.First();
                updates[first.RowNumber] = ActivityRowDisposition.Superseded;
                diagnostics.Add(new(first.RowNumber, AccountActivitySchema.SourceRevision, "SupersededInFile", HoldingsDiagnosticSeverity.Warning,
                    $"Revision {older.Key} of '{group.Key}' is superseded by revision {revisions[^1].Key} in the same file; it is retained as evidence only."));
            }
        }
        for (var i = 0; i < rows.Count; i++)
        {
            if (updates.TryGetValue(rows[i].RowNumber, out var disposition))
                rows[i] = rows[i] with { Disposition = disposition };
        }
    }

    /// <summary>Classifies each effective row against the latest retained observation of the same source transaction.</summary>
    private static void Classify(List<StagedActivityRow> rows, List<HoldingsDiagnostic> diagnostics, AccountActivityRegisterSnapshot register)
    {
        var latest = register.Latest();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Disposition != ActivityRowDisposition.Accepted)
                continue;
            if (!latest.TryGetValue(row.SourceTransactionId!, out var retained))
            {
                rows[i] = row with { Classification = ActivityRegisterClassification.New };
                continue;
            }
            if (retained.Cancellation is { } cancellation)
            {
                var raises = row.SourceRevision > retained.SourceRevision;
                rows[i] = raises
                    ? row with { Classification = ActivityRegisterClassification.Revision, SupersedesContentHash = retained.ContentHash }
                    : row with { Classification = ActivityRegisterClassification.Cancelled };
                diagnostics.Add(raises
                    ? new(row.RowNumber, AccountActivitySchema.SourceRevision, "ReinstatesCancelledActivity", HoldingsDiagnosticSeverity.Warning,
                        $"Revision {row.SourceRevision} of '{row.SourceTransactionId}' reinstates a transaction retained as cancelled ({cancellation.Reason}). Both records stay in the register.")
                    : new(row.RowNumber, AccountActivitySchema.SourceRevision, "RetainedAsCancelled", HoldingsDiagnosticSeverity.Warning,
                        $"'{row.SourceTransactionId}' is retained as cancelled ({cancellation.Reason}). It is not retained again; raise its source revision to reinstate it."));
                continue;
            }
            if (retained.ContentHash == row.ContentHash)
            {
                // A higher revision with the same content still advances the acknowledged revision,
                // so an older observation arriving later cannot replace it.
                rows[i] = row.SourceRevision > retained.SourceRevision
                    ? row with { Classification = ActivityRegisterClassification.Unchanged, SupersedesContentHash = retained.ContentHash }
                    : row with { Classification = ActivityRegisterClassification.Unchanged };
                continue;
            }
            if (row.SourceRevision > retained.SourceRevision)
            {
                rows[i] = row with { Classification = ActivityRegisterClassification.Revision, SupersedesContentHash = retained.ContentHash };
                diagnostics.Add(new(row.RowNumber, AccountActivitySchema.SourceRevision, "CorrectionOfRetainedActivity", HoldingsDiagnosticSeverity.Warning,
                    $"Revision {row.SourceRevision} corrects retained revision {retained.SourceRevision} of '{row.SourceTransactionId}' ({Describe(retained.Row, row)}). The original observation stays retained; nothing already posted is changed."));
            }
            else if (row.SourceRevision == retained.SourceRevision)
            {
                rows[i] = row with { Classification = ActivityRegisterClassification.Conflict };
                diagnostics.Add(new(row.RowNumber, AccountActivitySchema.SourceTransactionId, "ConflictingRevision", HoldingsDiagnosticSeverity.Blocking,
                    $"'{row.SourceTransactionId}' revision {row.SourceRevision} was retained with different content ({Describe(retained.Row, row)}). A correction needs a higher source revision; it is never treated as a new transaction or applied over the original."));
            }
            else
            {
                rows[i] = row with { Classification = ActivityRegisterClassification.Stale };
                diagnostics.Add(new(row.RowNumber, AccountActivitySchema.SourceRevision, "StaleRevision", HoldingsDiagnosticSeverity.Warning,
                    $"Revision {row.SourceRevision} of '{row.SourceTransactionId}' is older than retained revision {retained.SourceRevision}; it is not retained."));
            }
        }
    }

    /// <summary>
    /// Retained transactions the source leaves out of a file that covers their trade date. Absence is reported,
    /// never interpreted: a filtered export leaves transactions out as well.
    /// </summary>
    private static IReadOnlyList<RetainedActivityNotInFile> FindRetainedNotInFile(
        List<StagedActivityRow> rows, AccountActivityRegisterSnapshot register, List<HoldingsDiagnostic> diagnostics)
    {
        var dates = rows.Where(r => r.Disposition != ActivityRowDisposition.Rejected).Select(r => r.TradeDate!.Value).ToArray();
        if (dates.Length == 0 || register.Entries.Count == 0)
            return [];
        var (first, last) = (dates.Min(), dates.Max());
        // A rejected row still shows that the source lists its transaction.
        var listed = rows.Select(r => r.SourceTransactionId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var missing = register.Effective().Where(e => e.Row.TradeDate >= first && e.Row.TradeDate <= last && !listed.Contains(e.SourceTransactionId))
            .OrderBy(e => e.Row.TradeDate).ThenBy(e => e.SourceTransactionId, StringComparer.Ordinal)
            .Select(e => new RetainedActivityNotInFile(e.SourceTransactionId, e.SourceRevision, e.ContentHash, e.Row.ActivityType!.Value, e.Row.TradeDate!.Value,
                e.Row.InstrumentIdType, e.Row.InstrumentId, e.Row.Quantity, e.Row.NetCashAmount, e.Row.Currency!)).ToArray();
        if (missing.Length == 0)
            return [];
        var unreadable = rows.Count(r => r.SourceTransactionId is null);
        if (unreadable > 0)
        {
            diagnostics.Add(new(null, AccountActivitySchema.SourceTransactionId, "AbsenceNotChecked", HoldingsDiagnosticSeverity.Warning,
                $"{unreadable} rows have no readable transaction id, so whether the file leaves out retained transactions cannot be told. Correct those rows and restage."));
            return [];
        }
        diagnostics.Add(new(null, AccountActivitySchema.SourceTransactionId, "RetainedActivityNotInFile", HoldingsDiagnosticSeverity.Warning,
            $"{missing.Length} retained transactions dated {first:yyyy-MM-dd} to {last:yyyy-MM-dd} are not in this file. The source may have cancelled them, or the file may be a filtered export. They stay in the register unless you cancel them."));
        return missing;
    }

    private static string Describe(StagedActivityRow before, StagedActivityRow after)
    {
        var changes = new List<string>();
        void Compare(string field, object? left, object? right)
        {
            var l = Canonical(left);
            var r = Canonical(right);
            if (l != r)
                changes.Add($"{field} {(l.Length == 0 ? "empty" : l)} -> {(r.Length == 0 ? "empty" : r)}");
        }
        Compare(AccountActivitySchema.ActivityType, before.ActivityType, after.ActivityType);
        Compare(AccountActivitySchema.TradeDate, before.TradeDate, after.TradeDate);
        Compare(AccountActivitySchema.SettlementDate, before.SettlementDate, after.SettlementDate);
        Compare(AccountActivitySchema.InstrumentId, $"{before.InstrumentIdType}:{before.InstrumentId}", $"{after.InstrumentIdType}:{after.InstrumentId}");
        Compare(AccountActivitySchema.Quantity, before.Quantity, after.Quantity);
        Compare(AccountActivitySchema.Price, before.Price, after.Price);
        Compare(AccountActivitySchema.GrossAmount, before.GrossAmount, after.GrossAmount);
        Compare(AccountActivitySchema.Fees, before.Fees, after.Fees);
        Compare(AccountActivitySchema.NetCashAmount, before.NetCashAmount, after.NetCashAmount);
        Compare(AccountActivitySchema.Currency, before.Currency, after.Currency);
        Compare(AccountActivitySchema.SplitFrom, before.SplitFrom, after.SplitFrom);
        Compare(AccountActivitySchema.SplitTo, before.SplitTo, after.SplitTo);
        foreach (var (field, id) in AccountActivitySchema.ComponentFields)
            Compare(field, before.JournalPreview?.Components.SingleOrDefault(c => c.ComponentId == id)?.Amount,
                after.JournalPreview?.Components.SingleOrDefault(c => c.ComponentId == id)?.Amount);
        return changes.Count == 0 ? "no economic field differs" : string.Join("; ", changes);
    }

    /// <summary>
    /// Hash of a row's economic content and identity, independent of revision number and of how
    /// a number was written (<c>1000.10</c> and <c>1000.1</c> are the same amount).
    /// </summary>
    public static string ContentHash(StagedActivityRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var content = string.Join('\n',
            AccountActivitySchema.SchemaId, Canonical(row.SourceTransactionId), Canonical(row.ActivityType), Canonical(row.AccountId),
            Canonical(row.TradeDate), Canonical(row.SettlementDate), Canonical(row.InstrumentIdType), Canonical(row.InstrumentId),
            Canonical(row.Quantity), Canonical(row.Price), Canonical(row.GrossAmount), Canonical(row.Fees),
            Canonical(row.NetCashAmount), Canonical(row.Currency));
        if (row.JournalPreview is { } preview)
            content += "\n" + string.Join("\n", preview.Components.Select(c => c.ComponentId + "=" + Canonical(c.Amount)));
        // Appended only when stated, so every hash retained before ratios existed stays valid.
        if (row.SplitFrom is not null)
            content += $"\nsplit={Canonical(row.SplitFrom)}:{Canonical(row.SplitTo)}";
        return Sha256Digest.ComputeUtf8(content);
    }

    /// <summary>Invariant, scale-independent text for a decimal (no trailing fractional zeros).</summary>
    public static string Canonical(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (text.Contains('.', StringComparison.Ordinal))
            text = text.TrimEnd('0').TrimEnd('.');
        return text == "-0" ? "0" : text;
    }

    private static string Canonical(object? value) => value switch
    {
        null => string.Empty,
        decimal d => Canonical(d),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        AccountActivityType type => AccountActivitySchema.Code(type),
        _ => value.ToString() ?? string.Empty
    };

    public static ActivityControlTotals ComputeControlTotals(IReadOnlyCollection<StagedActivityRow> effective)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var cashRows = effective.Where(r => r.NetCashAmount is not null).ToArray();
        var currencies = cashRows.GroupBy(r => r.Currency!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ActivityCurrencyTotals(
                g.Key,
                g.Count(),
                g.Where(r => r.NetCashAmount > 0m).Sum(r => r.NetCashAmount!.Value),
                g.Where(r => r.NetCashAmount < 0m).Sum(r => -r.NetCashAmount!.Value),
                g.Sum(r => r.NetCashAmount!.Value),
                g.Sum(r => r.Fees ?? 0m),
                g.Count(r => r.Fees is null && r.ActivityType is AccountActivityType.Buy or AccountActivityType.Sell
                    or AccountActivityType.Dividend or AccountActivityType.Interest or AccountActivityType.LoanRepayment)))
            .ToArray();
        var instruments = effective.Where(r => r.PositionDelta is not null)
            .GroupBy(InstrumentKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ActivityInstrumentTotal(g.Key,
                g.Where(r => r.PositionDelta > 0m).Sum(r => r.PositionDelta!.Value),
                g.Where(r => r.PositionDelta < 0m).Sum(r => -r.PositionDelta!.Value),
                g.Sum(r => r.PositionDelta!.Value)))
            .ToArray();
        var byType = effective.Where(r => r.ActivityType is not null)
            .GroupBy(r => AccountActivitySchema.Code(r.ActivityType!.Value), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new ActivityControlTotals(effective.Count, byType, currencies, instruments);
    }

    /// <summary>The holdings instrument key (<c>type:id:currency</c>) a position-changing row affects.</summary>
    public static string InstrumentKey(StagedActivityRow row) => $"{row.InstrumentIdType}:{row.InstrumentId}:{row.Currency}";
}
