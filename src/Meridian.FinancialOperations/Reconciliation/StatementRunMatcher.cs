using Meridian.Contracts.SecurityMaster;
using Meridian.Domain.Reconciliation;
using Meridian.FSharp.Ledger;
using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Bridges an imported statement to <see cref="StatementMatchingEngine"/>: it maps canonical
/// statement rows into the engine's position/cash/transaction shapes (FX-normalized to the run's
/// base currency), runs the engine against the supplied internal book, and turns every non-matched
/// engine result into a <see cref="ReconciliationBreakRecord"/>. This is what wires the real
/// two-sided matcher into the live statement-run workflow, replacing the previous self-referential
/// row matcher that could never compare a statement against Meridian's own records.
/// </summary>
internal static class StatementRunMatcher
{
    public const string DefaultBaseCurrency = "USD";

    public static StatementRunMatchResult Match(
        CanonicalStatementImport import,
        IReadOnlyList<CanonicalStatementRow> rows,
        InternalReconciliationPopulations populations,
        StatementToleranceProfile toleranceProfile,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency,
        DateTimeOffset createdAtUtc,
        StatementMatcherRevision revision = StatementMatcherRevision.Current)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(populations);
        ArgumentNullException.ThrowIfNull(toleranceProfile);
        ArgumentNullException.ThrowIfNull(fxRateProvider);

        // Earlier revisions upper-cased every code, so GBp matched as GBP. Their retained runs replay
        // that way; a new run keeps the unit each source stated.
        if (revision >= StatementMatcherRevision.V8 && StatesMinorUnit(rows, populations))
        {
            rows = rows.Select(static row => row with { Currency = UnitLabel(row.Currency) }).ToArray();
            populations = populations with
            {
                CashBalances = populations.CashBalances
                    .Select(static cash => cash with { Currency = UnitLabel(cash.Currency)! }).ToArray(),
                LedgerTransactions = populations.LedgerTransactions
                    .Select(static transaction => transaction with { Currency = UnitLabel(transaction.Currency)! }).ToArray()
            };
        }

        // A bank statement settles in its native currency. An FX conversion must
        // never create eligible automatic or manual allocations in another currency.
        var normalizedBase = populations.BankActivity?.Currency ?? (string.IsNullOrWhiteSpace(baseCurrency)
            ? DefaultBaseCurrency
            : baseCurrency.Trim().ToUpperInvariant());

        var statementPositions = new List<NormalizedStatementPosition>();
        var statementCash = new List<NormalizedStatementCashBalance>();
        var statementTransactions = new List<NormalizedStatementTransaction>();
        var rowByEvidence = new Dictionary<string, CanonicalStatementRow>(StringComparer.OrdinalIgnoreCase);
        var statementPeriodEnd = import.StatementPeriodEnd == default
            ? import.StatementDate
            : import.StatementPeriodEnd;

        // A statement run reconciles a single custodian account. Before replacing the source-row
        // account with the run-level key, reject any populated source account that names a different
        // custodian account. Otherwise a statement for account B could be normalized to account A and
        // falsely reconcile against A's internal book. Account aliases must be resolved before this
        // boundary; this matcher never silently treats distinct account identifiers as equivalent.
        var canonicalAccount = string.IsNullOrWhiteSpace(import.ExternalAccountId)
            ? import.FundAccountId.Trim()
            : import.ExternalAccountId.Trim();
        ValidateStatementAccounts(rows, canonicalAccount);

        foreach (var row in rows)
        {
            var evidence = $"{import.ImportId}:{row.SourceRowNumber}";
            rowByEvidence[evidence] = row;
            switch (Classify(row.ActivityType))
            {
                case StatementRowKind.Position:
                    statementPositions.Add(MapPosition(row, canonicalAccount, evidence, fxRateProvider, normalizedBase));
                    break;
                case StatementRowKind.CashBalance:
                    statementCash.Add(MapCash(row, canonicalAccount, evidence, statementPeriodEnd, fxRateProvider, normalizedBase));
                    break;
                default:
                    statementTransactions.Add(MapTransaction(row, canonicalAccount, evidence, fxRateProvider, normalizedBase));
                    break;
            }
        }

        var internalCash = populations.CashBalances
            .Select(cash => NormalizeInternalCash(cash, fxRateProvider, normalizedBase, statementPeriodEnd))
            .ToArray();
        var internalTransactions = populations.LedgerTransactions
            .Select(transaction => populations.BankActivity is null
                ? NormalizeInternalTransaction(transaction, fxRateProvider, normalizedBase) : transaction)
            .ToArray();

        // Revisions before v7 measured every window in calendar days and had no candidate-window or
        // absorbed-difference settings; replaying them keeps those rules. Statement runs use the
        // weekends-only calendar so a later holiday-file edit cannot change a retained run's replay.
        var earlierRevision = revision < StatementMatcherRevision.V7;
        if (earlierRevision)
            toleranceProfile = toleranceProfile with
            {
                CandidateDateWindowDays = StatementToleranceProfile.DefaultCandidateDateWindowDays,
                AbsorbedVarianceCap = null
            };
        // Bank feed corroboration measures its window on the same calendar as the ledger match it confirms.
        IAccountingCalendar? calendar = earlierRevision ? null : BusinessDayAccountingCalendar.Default;
        var engineResult = new StatementMatchingEngine(calendar, calendarDayWindows: earlierRevision).Run(new StatementMatchingRequest(
            statementPositions,
            statementCash,
            statementTransactions,
            populations.Positions,
            internalCash,
            internalTransactions,
            ToEngineTolerance(toleranceProfile))
        {
            StatementPeriodStart = import.StatementPeriodStart == default ? null : import.StatementPeriodStart,
            StatementPeriodEnd = statementPeriodEnd == default ? null : statementPeriodEnd,
            Revision = revision
        });

        if (populations.BankActivity is { } bank)
            engineResult = BankActivityEvidenceMatcher.Apply(import, statementTransactions, rowByEvidence,
                populations.LedgerTransactions, bank, toleranceProfile, engineResult, calendar);

        var breaks = new List<StatementRunBreak>();
        var matchGroups = new List<StatementRunMatchGroupRecord>();
        var groupAllocations = new Dictionary<string, RetainedStatementMatchEvidence>(StringComparer.Ordinal);
        var retainFxConversion = revision != StatementMatcherRevision.V4;
        var matchEvidence = new StatementMatchEvidenceBuilder(normalizedBase, retainFxConversion: retainFxConversion);
        var matchCount = 0;
        var breakOrdinal = 0;
        // With no retained internal ledger transactions, every statement movement is structurally
        // unmatched — the breaks are real evidence but carry no comparison. Classify them so the
        // governed queue publishes them as informational instead of close blockers.
        var internalTransactionsUnavailable = populations.BankActivity is null && populations.LedgerTransactions.Count == 0;
        var accruedTolerance = Math.Max(
            ToEngineTolerance(toleranceProfile).PositionMarketValue,
            StatementAccruedInterestReconciliation.MinimumTolerance);
        foreach (var result in engineResult.Results)
        {
            if (result.MatchTier is StatementMatchTier.Exact or StatementMatchTier.Tolerance)
            {
                matchCount++;
                var group = BuildMatchGroup(import.ImportId, result);
                matchGroups.Add(group);
                groupAllocations.TryAdd(group.MatchGroupId, matchEvidence.Build(result));
                // A holding can agree on quantity and value yet disagree on accrued interest (a bond
                // bought between coupons). That is a distinct break on the matched position.
                if (result.Kind == StatementMatchKind.Position
                    && TryBuildAccruedInterestBreak(import.ImportId, result, rowByEvidence,
                        accruedTolerance, fxRateProvider, normalizedBase, createdAtUtc, retainFxConversion, ref breakOrdinal) is { } accruedBreak)
                {
                    breaks.Add(accruedBreak);
                }

                continue;
            }

            CanonicalStatementRow? statementRow = null;
            if (result.BrokerEvidenceReference is { } brokerEvidence)
            {
                rowByEvidence.TryGetValue(brokerEvidence, out statementRow);
            }

            var sourceReference = result.BrokerEvidenceReference
                ?? result.InternalEvidenceReference
                ?? $"{import.ImportId}:unmatched";
            var toleranceBreached = IsToleranceBreached(result);
            var breakCode = BuildBreakCode(result);
            var delta = result.Variance.LargestAbsoluteAmount;
            if (result.BankActivity is { Status: "AmountConflict", Residual: { } residual })
            {
                delta = Math.Abs(decimal.Parse(residual, CultureInfo.InvariantCulture));
                toleranceBreached = true;
            }

            var record = new ReconciliationBreakRecord(
                BreakId: BuildBreakId(import.ImportId, breakOrdinal++, sourceReference, breakCode),
                RunId: import.ImportId,
                ImportId: import.ImportId,
                SourceReference: sourceReference,
                BreakCode: breakCode,
                Category: statementRow?.ActivityType ?? result.Kind.ToString().ToLowerInvariant(),
                Delta: delta,
                Tolerance: result.BankActivity?.Status == "AmountConflict" ? 0m : ResolveToleranceAmount(result.Tolerance),
                ToleranceBreached: toleranceBreached,
                CreatedAtUtc: createdAtUtc,
                Status: "Open")
            {
                Classification = internalTransactionsUnavailable && result.Kind == StatementMatchKind.Transaction
                    ? ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable
                    : null
            };

            breaks.Add(new StatementRunBreak(record, result, statementRow, matchEvidence.Build(result)));

            // Only the market value kept this holding from matching, so its accrued interest is still
            // checked. v5 skipped that check.
            if (revision != StatementMatcherRevision.V5
                && result.BreakCode == StatementMatchingEngine.PositionValueUnavailableBreakCode
                && TryBuildAccruedInterestBreak(import.ImportId, result, rowByEvidence,
                    accruedTolerance, fxRateProvider, normalizedBase, createdAtUtc, retainFxConversion, ref breakOrdinal) is { } accrued)
            {
                breaks.Add(accrued);
            }
        }

        // Every within-tolerance match was small enough on its own; their total may not be. The limit is
        // in the base currency, so it can judge only the differences stated in that currency. A bank run
        // compares in the account's currency instead, so its total is restated in the ledger book's base
        // currency, and only at a rate whose date is known.
        var limitCurrency = populations.BankActivity is null ? normalizedBase
            : string.IsNullOrWhiteSpace(populations.BookBaseCurrency) ? null
            : populations.BookBaseCurrency.Trim().ToUpperInvariant();
        var absorbed = StatementToleranceAbsorption.Summarize(matchGroups, groupAllocations);
        IReadOnlyList<string> conversions = [];
        if (populations.BankActivity is not null && limitCurrency is not null)
            (absorbed, conversions) = StatementToleranceAbsorption.RestateIn(absorbed, limitCurrency, statementPeriodEnd, fxRateProvider);
        var aggregate = StatementVariancePolicy.Evaluate(StatementVariancePolicy.ScopeOf(import), toleranceProfile,
            absorbed, limitCurrency);
        if (aggregate.Outcome == Meridian.Contracts.Reconciliation.StatementVarianceOutcome.Blocked)
            throw new InvalidDataException($"Cannot assess the statement variance limit. {aggregate.Reason}.");
        if (aggregate.BreakCode is { } absorbedBreakCode)
            breaks.Add(BuildAbsorbedVarianceBreak(import.ImportId, absorbedBreakCode, matchGroups, absorbed, conversions,
                toleranceProfile.AbsorbedVarianceCap!.Value, limitCurrency, createdAtUtc, matchEvidence, ref breakOrdinal));

        return new StatementRunMatchResult(breaks, matchCount, matchGroups, groupAllocations)
        { Aggregate = earlierRevision ? null : aggregate };
    }

    /// <summary>True when upper-casing a compared currency would turn a minor unit into its major currency.</summary>
    internal static bool StatesMinorUnit(IReadOnlyList<CanonicalStatementRow> rows, InternalReconciliationPopulations populations)
        => rows.Any(static row => ProviderCurrencyCodes.FoldsToMajorUnit(row.Currency))
            || populations.CashBalances.Any(static cash => ProviderCurrencyCodes.FoldsToMajorUnit(cash.Currency))
            || populations.LedgerTransactions.Any(static transaction => ProviderCurrencyCodes.FoldsToMajorUnit(transaction.Currency));

    /// <summary>
    /// A label that survives upper-casing without becoming the major currency. Pence is GBX. Other
    /// minor units have no accepted code, so theirs has no FX rate and the line stays an open break.
    /// </summary>
    private static string? UnitLabel(string? currency)
        => !ProviderCurrencyCodes.FoldsToMajorUnit(currency) ? currency
            : ProviderCurrencyCodes.TryNormalize(currency, out var code, out _) ? code
            : $"MINOR-UNIT:{currency!.Trim().ToUpperInvariant()}";

    /// <summary>
    /// One review break for a run whose total accepted inside tolerance exceeds the profile's limit, or
    /// cannot be checked against it. Its amount is the part stated in the limit's currency. It
    /// cites every absorbed match on both sides and changes none of them: the matches stay matched, and
    /// nothing posts.
    /// </summary>
    private static StatementRunBreak BuildAbsorbedVarianceBreak(
        string importId,
        string breakCode,
        IReadOnlyList<StatementRunMatchGroupRecord> matchGroups,
        StatementToleranceAbsorptionSummary absorbed,
        IReadOnlyList<string> conversions,
        decimal cap,
        string? currency,
        DateTimeOffset createdAtUtc,
        StatementMatchEvidenceBuilder matchEvidence,
        ref int breakOrdinal)
    {
        var absorbing = matchGroups
            .Where(group => group.MatchTier == nameof(StatementMatchTier.Tolerance)
                && (StatementToleranceAbsorption.MonetaryVariance(group) ?? 0m) != 0m)
            .ToArray();
        var statementReferences = absorbing.SelectMany(static group => group.StatementEvidenceReferences)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var internalReferences = absorbing.SelectMany(static group => group.InternalEvidenceReferences)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var sourceReference = $"{importId}:{StatementToleranceAbsorption.AggregateCategory}";
        var comparable = currency is null ? 0m : absorbed.In(currency).Total;
        var result = new StatementMatchResult(
            StatementMatchKind.Transaction,
            StatementMatchTier.Candidate,
            0m,
            [StatementToleranceAbsorption.AggregateRuleId],
            null,
            null,
            new StatementMatchVariance(Amount: comparable),
            new StatementMatchTolerance(Amount: cap),
            StatementToleranceAbsorption.Describe(absorbed, cap, currency, conversions))
        {
            BreakCode = breakCode,
            BrokerEvidenceReferences = statementReferences,
            InternalEvidenceReferences = internalReferences
        };
        var record = new ReconciliationBreakRecord(
            BreakId: BuildBreakId(importId, breakOrdinal++, sourceReference, breakCode),
            RunId: importId,
            ImportId: importId,
            SourceReference: sourceReference,
            BreakCode: breakCode,
            Category: StatementToleranceAbsorption.AggregateCategory,
            Delta: comparable,
            Tolerance: cap,
            ToleranceBreached: true,
            CreatedAtUtc: createdAtUtc,
            Status: "Open");
        return new StatementRunBreak(record, result, null, matchEvidence.Build(result));
    }

    /// <summary>
    /// Retains one matched engine result as a durable group record. Member references are sorted so
    /// the group — and the deterministic id derived from its full membership — depends only on which
    /// records reconciled together, never on enumeration order.
    /// </summary>
    private static StatementRunMatchGroupRecord BuildMatchGroup(string importId, StatementMatchResult result)
    {
        var statementReferences = result.AllBrokerEvidenceReferences
            .OrderBy(static reference => reference, StringComparer.Ordinal)
            .ToArray();
        var internalReferences = result.AllInternalEvidenceReferences
            .OrderBy(static reference => reference, StringComparer.Ordinal)
            .ToArray();
        var groupId = ReconciliationMatchKernel.CreateDeterministicId(
            "match-group",
            [
                importId,
                result.Kind.ToString(),
                result.MatchTier.ToString(),
                .. result.RuleIds,
                "statement",
                .. statementReferences,
                "internal",
                .. internalReferences
            ]);
        return new StatementRunMatchGroupRecord(
            groupId,
            result.Kind.ToString(),
            result.MatchTier.ToString(),
            result.RuleIds.ToArray(),
            statementReferences,
            internalReferences,
            result.Confidence)
        {
            QuantityVariance = result.Variance.Quantity,
            MarketValueVariance = result.Variance.MarketValue,
            AmountVariance = result.Variance.Amount
        };
    }

    /// <summary>
    /// Derives a break identity from the break's own material instead of minting a random one. The
    /// statement run's recovery design rebuilds the match artifact when a replay resumes an
    /// interrupted run and refuses to adopt an artifact that differs from the retained one, so a
    /// random id would make every replay conflict with the evidence it is trying to recover. The
    /// enumeration ordinal is part of the material because two unmatched results can legitimately
    /// share a source reference; the engine's result order is deterministic for a given input.
    /// </summary>
    private static string BuildBreakId(
        string importId,
        int ordinal,
        string sourceReference,
        string breakCode)
    {
        var material = string.Join(
            '|',
            importId,
            ordinal.ToString(CultureInfo.InvariantCulture),
            sourceReference,
            breakCode);
        // 32 hex characters keeps the shape callers already store and index on.
        return Sha256Digest.ComputeUtf8(material)[..32];
    }

    private static void ValidateStatementAccounts(
        IReadOnlyList<CanonicalStatementRow> rows,
        string canonicalAccount)
    {
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Account))
            {
                continue;
            }

            var sourceAccount = row.Account.Trim();
            if (!string.Equals(sourceAccount, canonicalAccount, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Statement row {row.SourceRowNumber} identifies account '{sourceAccount}', " +
                    $"which does not match the requested external account '{canonicalAccount}'.");
            }
        }
    }

    private static StatementRunBreak? TryBuildAccruedInterestBreak(
        string importId,
        StatementMatchResult result,
        IReadOnlyDictionary<string, CanonicalStatementRow> rowByEvidence,
        decimal tolerance,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency,
        DateTimeOffset createdAtUtc,
        bool retainFxConversion,
        ref int breakOrdinal)
    {
        if (result.BrokerEvidenceReference is not { } brokerEvidence
            || result.InternalEvidenceReference is not { } internalEvidence
            || !rowByEvidence.TryGetValue(brokerEvidence, out var row)
            || row.AccruedInterest is not { } statedAccrued
            || result.InternalRecords is not [InternalPortfolioPosition internalPosition])
        {
            return null;
        }

        string breakCode;
        decimal delta;
        string explanation;
        var sourceCurrency = NormalizeCurrency(row.Currency, baseCurrency);
        var converted = fxRateProvider.TryConvert(statedAccrued, sourceCurrency, baseCurrency,
            row.TradeDate, out var custodianAccrued);
        if (!converted)
        {
            breakCode = StatementAccruedInterestReconciliation.UnavailableBreakCode;
            delta = Math.Abs(statedAccrued);
            explanation = $"Custodian accrued interest in {row.Currency} cannot be converted to {baseCurrency}; it is not compared.";
        }
        else if (internalPosition.AccruedInterest is not { } bookedAccrued)
        {
            breakCode = StatementAccruedInterestReconciliation.UnavailableBreakCode;
            delta = Math.Abs(custodianAccrued);
            explanation = "Custodian states accrued interest on this holding, but the internal book carries none.";
        }
        else
        {
            delta = custodianAccrued - bookedAccrued;
            if (Math.Abs(delta) <= tolerance)
                return null;
            breakCode = StatementAccruedInterestReconciliation.VarianceBreakCode;
            explanation = $"Custodian accrued interest {custodianAccrued} differs from booked accrued interest {bookedAccrued} by {delta}.";
        }

        var engineResult = new StatementMatchResult(
            StatementMatchKind.Position,
            StatementMatchTier.Candidate,
            result.Confidence,
            [StatementAccruedInterestReconciliation.RuleId],
            brokerEvidence,
            internalEvidence,
            new StatementMatchVariance(Amount: delta),
            new StatementMatchTolerance(Amount: tolerance),
            explanation);
        var record = new ReconciliationBreakRecord(
            BreakId: BuildBreakId(importId, breakOrdinal++, brokerEvidence, breakCode),
            RunId: importId,
            ImportId: importId,
            SourceReference: brokerEvidence,
            BreakCode: breakCode,
            Category: row.ActivityType,
            Delta: Math.Abs(delta),
            Tolerance: tolerance,
            ToleranceBreached: true,
            CreatedAtUtc: createdAtUtc,
            Status: "Open");
        var evidence = StatementMatchEvidenceBuilder.AccruedInterest(engineResult, row, internalPosition,
            converted ? custodianAccrued : statedAccrued, converted ? baseCurrency : sourceCurrency,
            baseCurrency, breakCode == StatementAccruedInterestReconciliation.VarianceBreakCode,
            retainFxConversion && converted
                ? DescribeConversion(statedAccrued, sourceCurrency, baseCurrency, row.TradeDate, fxRateProvider)
                : null);
        return new StatementRunBreak(record, engineResult, row, evidence);
    }

    private static NormalizedStatementPosition MapPosition(
        CanonicalStatementRow row,
        string account,
        string evidence,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency)
    {
        // A stated market value is authoritative: a bond's quantity is face and its price is per
        // 100 face, so quantity x price would overstate value a hundredfold.
        // Broker connectors carry the stated value of a position in CashAmount, because their canonical
        // artifact has no market-value column. It is taken unless it contradicts the position's sign.
        var quotedValue = row.Price * row.Quantity;
        var statedValue = row.MarketValue
            ?? (row.CashAmount != 0m && (row.Quantity == 0m || Math.Sign(row.CashAmount) == Math.Sign(row.Quantity))
                ? row.CashAmount
                : null);
        var marketValueSource = statedValue ?? quotedValue;
        // When the stated value is quantity x price, the quoted price is per unit and stays comparable.
        var isUnitPrice = row.MarketValue is null
            && (statedValue is null || quotedValue == 0m || Math.Abs(statedValue.Value - quotedValue) <= 0.01m);

        // Market value can only be compared in the base currency. When the row is foreign and no FX
        // rate is available, drop the market value to null rather than compare incomparable-currency
        // amounts, and say why, so the engine offers the pair for review when the book states a value.
        decimal? marketValue = fxRateProvider.TryConvert(marketValueSource, row.Currency, baseCurrency, row.TradeDate, out var convertedMarketValue)
            ? convertedMarketValue
            : null;

        return new NormalizedStatementPosition(
            evidence,
            account,
            row.Symbol,
            row.TradeDate,
            row.Quantity,
            marketValue,
            evidence)
        {
            MarketValueNotCompared = marketValue is null
                ? DescribeMissingRate(row.Currency, baseCurrency, row.TradeDate)
                : null,
            FxConversion = marketValue is null
                ? null
                : DescribeConversion(marketValueSource, row.Currency, baseCurrency, row.TradeDate, fxRateProvider),
            // With a stated market value the quoted price may be per 100 face rather than per unit,
            // so the engine derives the comparable unit price from value and quantity instead.
            Price = marketValue is null || !isUnitPrice
                ? null
                : NormalizePrice(row.Price, row.Currency, baseCurrency, row.TradeDate, fxRateProvider)
        };
    }

    private static string DescribeMissingRate(string? currency, string baseCurrency, DateOnly asOf)
        => string.IsNullOrWhiteSpace(currency)
            ? $"Market value not compared: the statement row states no currency to convert to {baseCurrency}."
            : string.Create(CultureInfo.InvariantCulture,
                $"Market value not compared: no {currency.Trim().ToUpperInvariant()}\u2192{baseCurrency} rate for {asOf:yyyy-MM-dd}.");

    private static NormalizedStatementCashBalance MapCash(
        CanonicalStatementRow row,
        string account,
        string evidence,
        DateOnly statementPeriodEnd,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency)
    {
        var sourceCurrency = NormalizeCurrency(row.Currency, baseCurrency);
        var (comparisonCurrency, amount, conversion) = ToBaseCurrency(row.CashAmount, sourceCurrency, baseCurrency, row.TradeDate, fxRateProvider);
        // A cash balance is a closing balance only when it is dated at the run's closing period. Keep the
        // source as-of date for evidence and mark an out-of-period row ineligible for matching. This
        // prevents a stale cash row from reconciling if a faulty internal source happens to return the
        // same stale snapshot instead of the requested period-end snapshot.
        return new NormalizedStatementCashBalance(
            evidence,
            account,
            sourceCurrency,
            amount,
            evidence,
            row.TradeDate,
            IsForStatementPeriodEnd: row.TradeDate == statementPeriodEnd)
        { ComparisonCurrency = comparisonCurrency, FxConversion = conversion };
    }

    private static NormalizedStatementTransaction MapTransaction(
        CanonicalStatementRow row,
        string account,
        string evidence,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency)
    {
        var netAmountSource = row.CashAmount != 0m ? row.CashAmount : row.Price * row.Quantity;
        // The statement can show gross cash with a separate fee column. A posted
        // statement journal always uses cash after costs, including sales.
        if (row.FeesCommission is { } fee && fee != 0m && row.Quantity != 0m &&
            StatementTradeRules.Supported(row.Quantity, row.TradeDate, row.SettlementDate, row.ReportedRealizedGain, [row.ActivityType]) &&
            StatementTradeRules.Consideration(row.Quantity, row.Price, row.CashAmount, fee) is { } terms)
            netAmountSource = row.Quantity > 0m ? -terms.Net : terms.Net;
        var (currency, amount, conversion) = ToBaseCurrency(netAmountSource, row.Currency, baseCurrency, row.TradeDate, fxRateProvider);
        return new NormalizedStatementTransaction(
            evidence,
            string.IsNullOrWhiteSpace(row.ExternalTransactionId) ? null : row.ExternalTransactionId,
            account,
            string.IsNullOrWhiteSpace(row.Symbol) ? null : row.Symbol,
            currency,
            row.TradeDate,
            row.SettlementDate ?? row.TradeDate,
            row.ActivityType,
            row.Quantity,
            amount,
            evidence)
        {
            Price = NormalizePrice(row.Price, row.Currency, baseCurrency, row.TradeDate, fxRateProvider),
            FxConversion = conversion
        };
    }

    private static InternalCashBalance NormalizeInternalCash(
        InternalCashBalance cash,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency,
        DateOnly asOf)
    {
        var sourceCurrency = NormalizeCurrency(cash.Currency, baseCurrency);
        var (comparisonCurrency, amount, conversion) = ToBaseCurrency(cash.Balance, sourceCurrency, baseCurrency, asOf, fxRateProvider);
        return cash with { Currency = sourceCurrency, Balance = amount, ComparisonCurrency = comparisonCurrency, FxConversion = conversion };
    }

    private static InternalLedgerTransaction NormalizeInternalTransaction(
        InternalLedgerTransaction transaction,
        IReconciliationFxRateProvider fxRateProvider,
        string baseCurrency)
    {
        var (currency, amount, conversion) = ToBaseCurrency(transaction.NetAmount, transaction.Currency, baseCurrency, transaction.TradeDate, fxRateProvider);
        return transaction with
        {
            Currency = currency,
            NetAmount = amount,
            FxConversion = conversion,
            Price = transaction.Price is { } price
                ? NormalizePrice(price, transaction.Currency, baseCurrency, transaction.TradeDate, fxRateProvider)
                : null
        };
    }

    /// <summary>
    /// Converts <paramref name="amount"/> to <paramref name="baseCurrency"/>. On success the line is
    /// re-denominated in the base currency; when no rate is available it stays in its original
    /// currency so the engine's currency-identity check surfaces it as a break instead of matching
    /// across incompatible currencies.
    /// </summary>
    private static (string Currency, decimal Amount, StatementFxConversion? Conversion) ToBaseCurrency(
        decimal amount,
        string? currency,
        string baseCurrency,
        DateOnly asOf,
        IReconciliationFxRateProvider fxRateProvider)
    {
        var from = string.IsNullOrWhiteSpace(currency) ? baseCurrency : currency.Trim().ToUpperInvariant();
        return fxRateProvider.TryConvert(amount, from, baseCurrency, asOf, out var converted)
            ? (baseCurrency, converted, DescribeConversion(amount, from, baseCurrency, asOf, fxRateProvider))
            : (from, amount, null);
    }

    /// <summary>Retains the rate behind a conversion so a reviewer can recompute it; null when nothing was converted.</summary>
    private static StatementFxConversion? DescribeConversion(decimal amount, string? currency, string baseCurrency,
        DateOnly asOf, IReconciliationFxRateProvider fxRateProvider)
    {
        var from = NormalizeCurrency(currency, baseCurrency);
        if (string.Equals(from, baseCurrency, StringComparison.Ordinal)
            || !fxRateProvider.TryGetRate(from, baseCurrency, asOf, out var rate))
        {
            return null;
        }

        // Never attach the date or source of a rate other than the one the amount was converted at.
        var resolved = fxRateProvider.TryResolveRate(from, baseCurrency, asOf, out var resolution) && resolution.Rate == rate
            ? resolution
            : null;
        return new StatementFxConversion(from, baseCurrency, amount.ToString(CultureInfo.InvariantCulture),
            rate.ToString(CultureInfo.InvariantCulture), resolved?.RateDate, resolved?.Method, resolved?.Source);
    }

    private static decimal? NormalizePrice(decimal price, string? currency, string baseCurrency,
        DateOnly asOf, IReconciliationFxRateProvider fxRateProvider)
        => price == 0m ? null : ToBaseCurrency(price, currency, baseCurrency, asOf, fxRateProvider).Amount;

    private static string NormalizeCurrency(string? currency, string baseCurrency) =>
        string.IsNullOrWhiteSpace(currency) ? baseCurrency : currency.Trim().ToUpperInvariant();

    private static StatementMatchingToleranceProfile ToEngineTolerance(StatementToleranceProfile profile)
        => StatementMatchingToleranceProfile.FromProfile(profile);

    private static decimal ResolveToleranceAmount(StatementMatchTolerance tolerance) =>
        Math.Max(tolerance.Quantity ?? 0m, tolerance.Amount ?? 0m);

    private static bool IsToleranceBreached(StatementMatchResult result)
    {
        // An unavailable comparison cannot be shown to be inside tolerance, so it is not reported as such.
        if (result.BreakCode == StatementMatchingEngine.PositionValueUnavailableBreakCode)
        {
            return true;
        }

        if (result.Variance.Quantity is { } quantityVariance
            && Math.Abs(quantityVariance) > (result.Tolerance.Quantity ?? 0m))
        {
            return true;
        }

        var amountTolerance = result.Tolerance.Amount ?? 0m;
        return (result.Variance.MarketValue is { } marketValueVariance
                && Math.Abs(marketValueVariance) > amountTolerance)
            || (result.Variance.Amount is { } amountVariance
                && Math.Abs(amountVariance) > amountTolerance);
    }

    private static string BuildBreakCode(StatementMatchResult result)
    {
        if (result.BreakCode is { } code)
        {
            return code;
        }

        var tier = result.MatchTier == StatementMatchTier.Candidate ? "CANDIDATE" : "UNMATCHED";
        return $"{result.Kind.ToString().ToUpperInvariant()}_{tier}";
    }

    private static StatementRowKind Classify(string activityType)
    {
        if (activityType.Equals("position", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRowKind.Position;
        }

        if (activityType.Equals("cash", StringComparison.OrdinalIgnoreCase)
            || activityType.Equals("cashbalance", StringComparison.OrdinalIgnoreCase))
        {
            return StatementRowKind.CashBalance;
        }

        // Trades, fees, dividends, and any other activity reconcile against ledger transactions.
        return StatementRowKind.Transaction;
    }
}

/// <summary>
/// The outcome of a statement run's match pass: the breaks to persist, the match count, and one
/// group record per matched result carrying the evidence membership that formed the match.
/// <see cref="MatchCount"/> counts matched results (equal to <see cref="MatchGroups"/>.Count), not
/// statement rows: a split group covering several rows counts once, so row totals must be derived
/// from group membership rather than from this count.
/// </summary>
internal sealed record StatementRunMatchResult(
    IReadOnlyList<StatementRunBreak> Breaks,
    int MatchCount,
    IReadOnlyList<StatementRunMatchGroupRecord> MatchGroups,
    IReadOnlyDictionary<string, RetainedStatementMatchEvidence> GroupAllocations)
{
    public StatementVarianceDecision? Aggregate { get; init; }
}

/// <summary>
/// A single break produced by the match pass, carrying the persisted record, the originating engine
/// result (confidence, tier, rule ids, explanation), and the statement row when the break is on the
/// broker side (null for internal-only breaks).
/// </summary>
internal sealed record StatementRunBreak(
    ReconciliationBreakRecord Record,
    StatementMatchResult EngineResult,
    CanonicalStatementRow? StatementRow,
    RetainedStatementMatchEvidence MatchEvidence);

/// <summary>
/// Typed break codes and policy for reconciling custodian-stated accrued interest on a matched
/// position against Meridian's booked accrued interest receivable.
/// </summary>
public static class StatementAccruedInterestReconciliation
{
    /// <summary>Booked and custodian accrued interest differ beyond tolerance.</summary>
    public const string VarianceBreakCode = "POSITION_ACCRUED_INTEREST_VARIANCE";

    /// <summary>The custodian states accrued interest but no comparable internal figure exists.</summary>
    public const string UnavailableBreakCode = "POSITION_ACCRUED_INTEREST_UNAVAILABLE";

    public const string RuleId = "statement-position-accrued-interest-v1";

    /// <summary>One minor unit: accrued interest is a rounded cash amount, so sub-cent drift is noise.</summary>
    public const decimal MinimumTolerance = 0.01m;
}
