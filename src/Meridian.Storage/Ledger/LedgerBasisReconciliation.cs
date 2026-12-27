using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Reconciles the retained postings of two ledger books that keep different accounting
/// representations of the same reporting entity (for example a Primary and a GAAP book, or a GAAP
/// and a Cash book). Read-only: it never posts, restates, translates currency or forces the books
/// to agree.
/// </summary>
/// <remarks>
/// <para>
/// Scope is established before any amount is read. The two books must be distinct, belong to the
/// same fund profile and fund-structure node, and share one functional currency. Books of different
/// entities are a consolidation question and books in different currencies would need a translation
/// policy; neither is performed here, and both return <see cref="LedgerBasisReconciliationStatusDto.Incompatible"/>.
/// </para>
/// <para>
/// Each book's postings stay in that book. Per account, the difference (comparison minus primary,
/// in the account's normal-balance sign) is attributed to economic events by their retained identity:
/// the same event posted to the account in both books at different amounts is a
/// <see cref="LedgerBasisDifferenceKindDto.Measurement"/> difference; an event both books posted, but
/// to different accounts, is a <see cref="LedgerBasisDifferenceKindDto.Classification"/> difference;
/// an event only one book carries by the cutoff is settled by the other book's retained
/// event-recognition declaration for the policy in force on the event's date: declared as recognized it
/// is <see cref="LedgerBasisDifferenceKindDto.AwaitingPosting"/>, declared without it
/// <see cref="LedgerBasisDifferenceKindDto.NotRecognized"/>, and with no declaration (or no single
/// retained event type) <see cref="LedgerBasisDifferenceKindDto.RecognitionOrTiming"/>.
/// Postings without an economic-event identity cannot be attributed and remain an explicit residual.
/// </para>
/// <para>
/// Corrections are read through <see cref="LedgerCorrectionLineage"/>: a reversal or rebook belongs to
/// the event it corrects, and a book that reversed its posting no longer carries the event. A book's own
/// closing entries are <see cref="LedgerBasisDifferenceKindDto.PeriodClose"/>, so closing one book while
/// the other stays open is not reported as an unexplained or economic difference.
/// </para>
/// <para>
/// Economic-event identity is resolved in a fixed order: the execution fill the posting recorded,
/// then its retained source event, then its fund-administration event. Trade-fill accounting stamps
/// a book-scoped source event (so a replay in one book cannot suppress the other book's posting);
/// the fill is therefore the identity both books share. A manual journal stamps its own draft id, which
/// no other book shares, and its fund-administration event is not used in its place: one fund event covers
/// every investor and stage of a call, so grouping by it would hide a book that posted only some of them.
/// </para>
/// </remarks>
public static class LedgerBasisReconciliation
{
    private const string UnattributedKey = "";
    private const string PeriodCloseKey = "period-close";

    public static LedgerBasisReconciliationDto Reconcile(
        LedgerBookRecord primary,
        IReadOnlyList<LedgerJournalEntryRecord> primaryRecords,
        LedgerBookRecord comparison,
        IReadOnlyList<LedgerJournalEntryRecord> comparisonRecords,
        DateTimeOffset asOf,
        LedgerEventRecognitionRequirements? declarations = null)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(primaryRecords);
        ArgumentNullException.ThrowIfNull(comparisonRecords);
        if (primary.LedgerBookId == Guid.Empty || comparison.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Both ledger books require an identity.");
        if (primary.LedgerBookId == comparison.LedgerBookId)
            throw new ArgumentException("A basis reconciliation compares two different ledger books.");
        if (!Enum.IsDefined(primary.AccountingBasis) || !Enum.IsDefined(comparison.AccountingBasis))
            throw new ArgumentException("Both ledger books require a supported accounting basis.");

        if (!string.Equals(primary.FundProfileId?.Trim(), comparison.FundProfileId?.Trim(), StringComparison.Ordinal)
            || primary.FundStructureNodeId != comparison.FundStructureNodeId)
        {
            return Incompatible(primary, comparison, asOf,
                "The books belong to different reporting entities. Comparing separate entities is consolidation, which this reconciliation does not perform.");
        }

        if (LedgerEconomicEventCoverage.IsConsolidationBook(primary) || LedgerEconomicEventCoverage.IsConsolidationBook(comparison))
        {
            return Incompatible(primary, comparison, asOf,
                "One of the books is a consolidation book. It holds eliminations, not an accounting basis of this entity, so its balances are not compared.");
        }

        if (!string.Equals(primary.BaseCurrency?.Trim(), comparison.BaseCurrency?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Incompatible(primary, comparison, asOf,
                $"The books keep different functional currencies ({primary.BaseCurrency} and {comparison.BaseCurrency}). No currency translation is applied, so their balances are not compared.");
        }

        var currency = (primary.BaseCurrency ?? string.Empty).Trim().ToUpperInvariant();
        if (currency.Length == 0)
            throw new ArgumentException("Both ledger books require a functional currency.");
        var primarySide = Side.Build(primary, primaryRecords, asOf, currency);
        var comparisonSide = Side.Build(comparison, comparisonRecords, asOf, currency);

        var accounts = primarySide.Accounts.Keys
            .Concat(comparisonSide.Accounts.Keys)
            .Distinct()
            .OrderBy(static account => account.AccountType)
            .ThenBy(static account => account.Name, StringComparer.Ordinal)
            .ThenBy(static account => account.FinancialAccountId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static account => account.SecurityId)
            .ThenBy(static account => account.Symbol, StringComparer.Ordinal)
            .ToArray();

        var lines = accounts.Select(account => BuildLine(account, primarySide, comparisonSide, declarations)).ToArray();
        var events = BuildLineage(primarySide, comparisonSide);
        var status = lines.Any(static line => line.UnexplainedResidual != 0m)
            ? LedgerBasisReconciliationStatusDto.UnexplainedResidual
            : LedgerBasisReconciliationStatusDto.Explained;
        var primaryDto = primarySide.ToDto();
        var comparisonDto = comparisonSide.ToDto();
        var result = new LedgerBasisReconciliationDto(status, null, asOf, currency, primaryDto, comparisonDto, lines, events, null)
        {
            Bridge = BuildBridge(lines)
        };
        return result with { Reason = Explain(result), ContentHash = ComputeContentHash(result) };
    }

    private static string? Explain(LedgerBasisReconciliationDto result)
    {
        var reasons = new List<string>(2);
        if (result.Status == LedgerBasisReconciliationStatusDto.UnexplainedResidual)
            reasons.Add("Some differences come from postings without an economic-event identity. They are shown as an unexplained residual.");
        if (result.EventsAwaitingPosting is > 0 and var awaiting)
            reasons.Add($"{awaiting} economic event(s) that a book's own policy declaration requires are not posted in that book.");
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
    }

    /// <summary>
    /// Sums the account lines into statement sections. Each line already satisfies
    /// <c>Difference = Explained + UnexplainedResidual</c> with the explained part split by
    /// attribution kind, so every section satisfies
    /// <c>Primary + every attributed step + Residual = Comparison</c>
    /// exactly. Net assets is assets less liabilities; nothing else is combined across signs.
    /// </summary>
    internal static IReadOnlyList<LedgerBasisBridgeSectionDto> BuildBridge(IReadOnlyList<LedgerBasisReconciliationLineDto> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var sections = new List<LedgerBasisBridgeSectionDto>();
        foreach (var (type, section) in SectionTypes)
        {
            var typed = lines.Where(line => string.Equals(line.AccountType, type.ToString(), StringComparison.Ordinal)).ToArray();
            if (typed.Length == 0)
                continue;
            sections.Add(new LedgerBasisBridgeSectionDto(section, typed.Length,
                typed.Sum(static line => line.PrimaryBalance),
                SumKind(typed, LedgerBasisDifferenceKindDto.Measurement),
                SumKind(typed, LedgerBasisDifferenceKindDto.Classification),
                SumKind(typed, LedgerBasisDifferenceKindDto.RecognitionOrTiming),
                typed.Sum(static line => line.UnexplainedResidual),
                typed.Sum(static line => line.ComparisonBalance))
            {
                NotRecognized = SumKind(typed, LedgerBasisDifferenceKindDto.NotRecognized),
                AwaitingPosting = SumKind(typed, LedgerBasisDifferenceKindDto.AwaitingPosting),
                PeriodClose = SumKind(typed, LedgerBasisDifferenceKindDto.PeriodClose)
            });
        }

        if (lines.Any(static line => !SectionTypes.Any(pair => string.Equals(pair.Type.ToString(), line.AccountType, StringComparison.Ordinal))))
            throw new InvalidDataException("A reconciled account has no supported account type, so it cannot be placed in a statement section.");

        var assets = sections.FirstOrDefault(static s => s.Section == LedgerBasisBridgeSectionKindDto.Assets);
        var liabilities = sections.FirstOrDefault(static s => s.Section == LedgerBasisBridgeSectionKindDto.Liabilities);
        if (assets is not null || liabilities is not null)
        {
            decimal Net(Func<LedgerBasisBridgeSectionDto, decimal> pick)
                => (assets is null ? 0m : pick(assets)) - (liabilities is null ? 0m : pick(liabilities));
            sections.Add(new LedgerBasisBridgeSectionDto(LedgerBasisBridgeSectionKindDto.NetAssets,
                (assets?.AccountCount ?? 0) + (liabilities?.AccountCount ?? 0),
                Net(static s => s.PrimaryTotal), Net(static s => s.Measurement), Net(static s => s.Classification),
                Net(static s => s.RecognitionOrTiming), Net(static s => s.UnexplainedResidual), Net(static s => s.ComparisonTotal))
            {
                NotRecognized = Net(static s => s.NotRecognized),
                AwaitingPosting = Net(static s => s.AwaitingPosting),
                PeriodClose = Net(static s => s.PeriodClose)
            });
        }

        foreach (var section in sections)
        {
            if (section.PrimaryTotal + section.Measurement + section.Classification + section.RecognitionOrTiming
                + section.NotRecognized + section.AwaitingPosting + section.PeriodClose + section.UnexplainedResidual != section.ComparisonTotal)
            {
                throw new InvalidDataException($"The {section.Section} bridge does not reconcile; the account lines are inconsistent.");
            }
        }

        return sections;
    }

    private static readonly (LedgerAccountType Type, LedgerBasisBridgeSectionKindDto Section)[] SectionTypes =
    [
        (LedgerAccountType.Asset, LedgerBasisBridgeSectionKindDto.Assets),
        (LedgerAccountType.Liability, LedgerBasisBridgeSectionKindDto.Liabilities),
        (LedgerAccountType.Equity, LedgerBasisBridgeSectionKindDto.Equity),
        (LedgerAccountType.Revenue, LedgerBasisBridgeSectionKindDto.Revenue),
        (LedgerAccountType.Expense, LedgerBasisBridgeSectionKindDto.Expenses)
    ];

    private static decimal SumKind(IEnumerable<LedgerBasisReconciliationLineDto> lines, LedgerBasisDifferenceKindDto kind)
        => lines.SelectMany(static line => line.Attributions)
            .Where(attribution => attribution.Kind == kind)
            .Sum(static attribution => attribution.Difference);

    private static LedgerBasisReconciliationLineDto BuildLine(
        LedgerAccount account, Side primary, Side comparison, LedgerEventRecognitionRequirements? declarations)
    {
        primary.Accounts.TryGetValue(account, out var primaryBuckets);
        comparison.Accounts.TryGetValue(account, out var comparisonBuckets);
        primaryBuckets ??= [];
        comparisonBuckets ??= [];

        var primaryBalance = primaryBuckets.Values.Sum(bucket => bucket.Balance(account));
        var comparisonBalance = comparisonBuckets.Values.Sum(bucket => bucket.Balance(account));
        var difference = comparisonBalance - primaryBalance;

        var attributions = new List<LedgerBasisDifferenceAttributionDto>();
        var keys = primaryBuckets.Keys.Concat(comparisonBuckets.Keys)
            .Where(static key => key is not (UnattributedKey or PeriodCloseKey))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            primaryBuckets.TryGetValue(key, out var p);
            comparisonBuckets.TryGetValue(key, out var c);
            var primaryAmount = p?.Balance(account) ?? 0m;
            var comparisonAmount = c?.Balance(account) ?? 0m;
            var eventDifference = comparisonAmount - primaryAmount;
            if (eventDifference == 0m)
                continue;

            var (keyKind, keyValue) = SplitKey(key);
            var attribution = new LedgerBasisDifferenceAttributionDto(LedgerBasisDifferenceKindDto.RecognitionOrTiming,
                keyKind, keyValue, primaryAmount, comparisonAmount, eventDifference, JournalIds(p), JournalIds(c));
            var primaryCarries = primary.EffectiveEvents.Contains(key);
            var comparisonCarries = comparison.EffectiveEvents.Contains(key);
            attributions.Add((primaryCarries, comparisonCarries) switch
            {
                // Both books carry the event. It is measured differently here only if both still carry an
                // amount here: one rebooked to another account leaves zero, which is a classification.
                (true, true) => attribution with
                {
                    Kind = primaryAmount != 0m && comparisonAmount != 0m
                        ? LedgerBasisDifferenceKindDto.Measurement
                        : LedgerBasisDifferenceKindDto.Classification
                },
                (true, false) => SettleOneSided(attribution, key, comparison, comparisonAmount, primary, declarations),
                (false, true) => SettleOneSided(attribution, key, primary, primaryAmount, comparison, declarations),
                _ => attribution with { UnsettledReason = "Both books reversed the event, but a reversal left a balance on this account." }
            });
        }

        AddWhole(PeriodCloseKey, LedgerBasisDifferenceKindDto.PeriodClose);
        AddWhole(UnattributedKey, LedgerBasisDifferenceKindDto.Unattributed);

        void AddWhole(string key, LedgerBasisDifferenceKindDto kind)
        {
            primaryBuckets.TryGetValue(key, out var p);
            comparisonBuckets.TryGetValue(key, out var c);
            var primaryAmount = p?.Balance(account) ?? 0m;
            var comparisonAmount = c?.Balance(account) ?? 0m;
            if (comparisonAmount != primaryAmount)
            {
                attributions.Add(new LedgerBasisDifferenceAttributionDto(kind, null, null, primaryAmount, comparisonAmount,
                    comparisonAmount - primaryAmount, JournalIds(p), JournalIds(c)));
            }
        }

        var explained = attributions
            .Where(static attribution => attribution.Kind != LedgerBasisDifferenceKindDto.Unattributed)
            .Sum(static attribution => attribution.Difference);
        var residual = difference - explained;

        return new LedgerBasisReconciliationLineDto(account.Name, account.AccountType.ToString(), account.Symbol,
            account.SecurityId, account.FinancialAccountId, primaryBuckets.Count > 0, comparisonBuckets.Count > 0,
            primaryBalance, comparisonBalance, difference, explained, residual, attributions);
    }

    private static Guid[] JournalIds(Bucket? bucket) => bucket?.JournalIds.Order().ToArray() ?? [];

    /// <summary>
    /// Settles an event only <paramref name="carrying"/> still carries, from the declaration of the
    /// <paramref name="absent"/> book. Anything the retained evidence does not settle stays
    /// <see cref="LedgerBasisDifferenceKindDto.RecognitionOrTiming"/> with the reason.
    /// </summary>
    private static LedgerBasisDifferenceAttributionDto SettleOneSided(
        LedgerBasisDifferenceAttributionDto attribution, string key, Side absent, decimal absentAmount, Side carrying,
        LedgerEventRecognitionRequirements? declarations)
    {
        var types = absent.EventTypes.GetValueOrDefault(key, []).Concat(carrying.EventTypes.GetValueOrDefault(key, []))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var dates = new[] { absent, carrying }
            .Where(side => side.EventDates.ContainsKey(key)).Select(side => side.EventDates[key]).ToArray();
        attribution = attribution with
        {
            EventType = types.Length == 1 ? types[0] : null,
            AccountingDate = dates.Length == 0 ? null : dates.Min()
        };
        if (absentAmount != 0m)
            return attribution with { UnsettledReason = $"'{absent.Book.DisplayName}' reversed the event, but the reversal left a balance on this account." };
        if (declarations is null)
            return attribution with { UnsettledReason = "This ledger source retains no event-recognition declarations." };
        if (types.Length != 1 || attribution.AccountingDate is not { } date)
        {
            return attribution with
            {
                UnsettledReason = types.Length > 1
                    ? $"The event's postings retained conflicting source event types ({string.Join(", ", types)})."
                    : "No source event type was retained on the event's postings, so no declaration can apply to it."
            };
        }

        return declarations.Decide(absent.Book, types[0], date) switch
        {
            LedgerEventRequirementDecision.Required => attribution with { Kind = LedgerBasisDifferenceKindDto.AwaitingPosting },
            LedgerEventRequirementDecision.NotRequired => attribution with { Kind = LedgerBasisDifferenceKindDto.NotRecognized },
            _ => attribution with
            {
                UnsettledReason = $"'{absent.Book.DisplayName}' has no event-recognition declaration for its policy in force on {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}."
            }
        };
    }

    private static IReadOnlyList<LedgerEconomicEventLineageDto> BuildLineage(Side primary, Side comparison)
        => primary.EventPostings.Keys.Concat(comparison.EventPostings.Keys)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key =>
            {
                var postings = (primary.EventPostings.GetValueOrDefault(key) ?? [])
                    .Concat(comparison.EventPostings.GetValueOrDefault(key) ?? [])
                    .OrderBy(static posting => posting.LedgerBookId)
                    .ThenBy(static posting => posting.JournalEntryId)
                    .ToArray();
                var (kind, value) = SplitKey(key);
                return new LedgerEconomicEventLineageDto(kind!.Value, value!, primary.EffectiveEvents.Contains(key),
                    comparison.EffectiveEvents.Contains(key), postings);
            })
            .ToArray();

    /// <summary>The shared economic identity of a posting, or null when it retained none.</summary>
    internal static (LedgerEconomicEventKeyKindDto Kind, string Value)? ResolveEconomicEvent(LedgerJournalEntryRecord record)
    {
        var metadata = record.Entry.Metadata;
        if (metadata.FillId is { } fill && fill != Guid.Empty)
            return (LedgerEconomicEventKeyKindDto.Fill, fill.ToString("D"));
        if (record.SourceEventId is { } source && source != Guid.Empty)
            return (LedgerEconomicEventKeyKindDto.SourceEvent, source.ToString("D"));
        if (!string.IsNullOrWhiteSpace(metadata.FundEventId))
            return (LedgerEconomicEventKeyKindDto.FundEvent, metadata.FundEventId.Trim());
        return null;
    }

    private static string ComposeKey(LedgerEconomicEventKeyKindDto kind, string value)
        => string.Concat(kind.ToString(), ":", value);

    private static (LedgerEconomicEventKeyKindDto? Kind, string? Value) SplitKey(string key)
    {
        var separator = key.IndexOf(':', StringComparison.Ordinal);
        return (Enum.Parse<LedgerEconomicEventKeyKindDto>(key[..separator]), key[(separator + 1)..]);
    }

    private static LedgerBasisReconciliationDto Incompatible(
        LedgerBookRecord primary, LedgerBookRecord comparison, DateTimeOffset asOf, string reason)
        => new(LedgerBasisReconciliationStatusDto.Incompatible, reason, asOf, null,
            Side.Empty(primary), Side.Empty(comparison), [], [], null);

    /// <summary>
    /// Deterministic hash of the result's financial content, built field by field so it does not
    /// depend on serializer settings. Retained results can be re-derived and compared exactly.
    /// </summary>
    private static string ComputeContentHash(LedgerBasisReconciliationDto result)
    {
        var builder = new StringBuilder();
        void Field(object? value) => builder.Append(value switch
        {
            null => "~",
            decimal amount => amount.ToString(CultureInfo.InvariantCulture),
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset at => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Guid id => id.ToString("D"),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()!.Replace("|", "\\|", StringComparison.Ordinal)
        }).Append('|');

        Field(result.Methodology);
        Field(result.AsOf);
        Field(result.FunctionalCurrency);
        foreach (var book in new[] { result.Primary, result.Comparison })
        {
            Field(book.LedgerBookId);
            Field(book.AccountingBasis);
            Field(book.AccountingPolicyId);
            Field(book.AccountingPolicyVersion);
            Field(book.JournalCount);
            foreach (var policy in book.PostedPolicies)
            {
                Field(policy.AccountingPolicyId);
                Field(policy.AccountingPolicyVersion);
                Field(policy.JournalCount);
            }
            builder.Append('\n');
        }

        foreach (var line in result.Lines)
        {
            Field(line.AccountName);
            Field(line.AccountType);
            Field(line.Symbol);
            Field(line.SecurityId);
            Field(line.FinancialAccountId);
            Field(line.PrimaryBalance);
            Field(line.ComparisonBalance);
            Field(line.Difference);
            Field(line.Explained);
            Field(line.UnexplainedResidual);
            foreach (var attribution in line.Attributions)
            {
                Field(attribution.Kind);
                Field(attribution.EventKeyKind);
                Field(attribution.EventKey);
                Field(attribution.PrimaryAmount);
                Field(attribution.ComparisonAmount);
                Field(attribution.Difference);
                Field(attribution.EventType);
                Field(attribution.AccountingDate);
                foreach (var id in attribution.PrimaryJournalEntryIds)
                    Field(id);
                builder.Append(';');
                foreach (var id in attribution.ComparisonJournalEntryIds)
                    Field(id);
            }
            builder.Append('\n');
        }

        foreach (var economicEvent in result.EconomicEvents)
        {
            Field(economicEvent.EventKeyKind);
            Field(economicEvent.EventKey);
            Field(economicEvent.PostedInPrimary);
            Field(economicEvent.PostedInComparison);
            foreach (var posting in economicEvent.Postings)
            {
                Field(posting.LedgerBookId);
                Field(posting.JournalEntryId);
                Field(posting.SourceEventId);
                Field(posting.PostingKind);
                Field(posting.AccountingPolicyId);
                Field(posting.AccountingPolicyVersion);
                Field(posting.ReversalOfJournalEntryId);
                Field(posting.ReversedByJournalEntryId);
            }
            builder.Append('\n');
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }

    private sealed class Bucket
    {
        public decimal Debits { get; set; }
        public decimal Credits { get; set; }
        public HashSet<Guid> JournalIds { get; } = [];

        public decimal Balance(LedgerAccount account) => global::Meridian.Ledger.Ledger.CalculateNetBalance(account, Debits, Credits);
    }

    private sealed class Side
    {
        private Side(LedgerBookRecord book) => Book = book;

        public LedgerBookRecord Book { get; }
        public Dictionary<LedgerAccount, Dictionary<string, Bucket>> Accounts { get; } = [];

        /// <summary>Events of which this book still carries an effective posting at the cutoff.</summary>
        public HashSet<string> EffectiveEvents { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> EventTypes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateOnly> EventDates { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<LedgerEconomicEventBookPostingDto>> EventPostings { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<(string PolicyId, string PolicyVersion), HashSet<Guid>> _policies = [];
        private readonly Dictionary<Guid, LedgerJournalEntryRecord> _journals = [];

        public static Side Build(LedgerBookRecord book, IReadOnlyList<LedgerJournalEntryRecord> records, DateTimeOffset asOf, string currency)
        {
            var side = new Side(book);
            foreach (var record in records)
            {
                ArgumentNullException.ThrowIfNull(record);
                if (record.Entry.Timestamp > asOf)
                    continue;
                if (record.AccountingBasis != book.AccountingBasis)
                {
                    throw new InvalidDataException(
                        $"Journal '{record.Entry.JournalEntryId}' carries basis '{record.AccountingBasis}' but was read for ledger book '{book.LedgerBookId}' kept on basis '{book.AccountingBasis}'.");
                }
                if (string.IsNullOrWhiteSpace(record.AccountingPolicyId) || string.IsNullOrWhiteSpace(record.AccountingPolicyVersion))
                    throw new InvalidDataException($"Journal '{record.Entry.JournalEntryId}' has no retained accounting policy attribution.");
                if (!side._journals.TryAdd(record.Entry.JournalEntryId, record))
                    throw new InvalidDataException($"Journal '{record.Entry.JournalEntryId}' was read twice for ledger book '{book.LedgerBookId}'.");

                var policyKey = (record.AccountingPolicyId.Trim(), record.AccountingPolicyVersion.Trim());
                if (!side._policies.TryGetValue(policyKey, out var policyJournals))
                    side._policies[policyKey] = policyJournals = [];
                policyJournals.Add(record.Entry.JournalEntryId);

            }

            var lineage = LedgerCorrectionLineage.Build(book.LedgerBookId, side._journals);
            foreach (var (id, record) in side._journals)
            {
                var effective = lineage.IsEffectivePosting(id);
                string key;
                if (lineage.IsPeriodClose(id) && MovesOnlyTemporaryBalancesToEquity(record))
                {
                    key = PeriodCloseKey;
                }
                else if (lineage.EconomicEvent(id) is not { } resolved)
                {
                    key = UnattributedKey;
                }
                else
                {
                    key = ComposeKey(resolved.Kind, resolved.Value);
                    side.AddEventPosting(key, record, lineage, effective);
                }

                foreach (var line in record.Entry.Lines)
                {
                    if (line.Currency is { } lineCurrency
                        && !string.Equals(lineCurrency.FunctionalCurrency, currency, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Journal '{record.Entry.JournalEntryId}' states a functional amount in '{lineCurrency.FunctionalCurrency}', not the book currency '{currency}'.");
                    }

                    if (!side.Accounts.TryGetValue(line.Account, out var buckets))
                        side.Accounts[line.Account] = buckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
                    if (!buckets.TryGetValue(key, out var bucket))
                        buckets[key] = bucket = new Bucket();
                    bucket.Debits += line.Debit;
                    bucket.Credits += line.Credit;
                    bucket.JournalIds.Add(record.Entry.JournalEntryId);
                }
            }

            return side;
        }

        private void AddEventPosting(string key, LedgerJournalEntryRecord record, LedgerCorrectionLineage lineage, bool effective)
        {
            var id = record.Entry.JournalEntryId;
            var reversalOf = lineage.ReversalOf(id);
            if (effective)
                EffectiveEvents.Add(key);
            if (reversalOf is null)
            {
                if (LedgerCorrectionLineage.SourceEventType(record) is { } type)
                {
                    if (!EventTypes.TryGetValue(key, out var types))
                        EventTypes[key] = types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    types.Add(type);
                }
                var date = DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);
                EventDates[key] = EventDates.TryGetValue(key, out var earlier) && earlier < date ? earlier : date;
            }

            if (!EventPostings.TryGetValue(key, out var postings))
                EventPostings[key] = postings = [];
            postings.Add(new LedgerEconomicEventBookPostingDto(Book.LedgerBookId, Book.AccountingBasis, id,
                record.SourceEventId, record.PostingKind, record.AccountingPolicyId.Trim(), record.AccountingPolicyVersion.Trim())
            {
                ReversalOfJournalEntryId = reversalOf,
                ReversedByJournalEntryId = lineage.ReversedBy(id)
            });
        }

        /// <summary>
        /// A closing entry rolls temporary balances into equity and nothing else. One that touches an
        /// asset or liability, or only reclassifies within income or within equity, did something else, so
        /// it is attributed like any other posting. Whether the amount closed was right is not judged here.
        /// </summary>
        private static bool MovesOnlyTemporaryBalancesToEquity(LedgerJournalEntryRecord record)
        {
            var types = record.Entry.Lines.Select(static line => line.Account.AccountType).ToHashSet();
            return types.Contains(LedgerAccountType.Equity)
                && (types.Contains(LedgerAccountType.Revenue) || types.Contains(LedgerAccountType.Expense))
                && !types.Contains(LedgerAccountType.Asset) && !types.Contains(LedgerAccountType.Liability);
        }

        public static LedgerBasisReconciliationBookDto Empty(LedgerBookRecord book)
            => new(book.LedgerBookId, book.DisplayName, book.AccountingBasis, book.AccountingPolicyId,
                book.AccountingPolicyVersion, book.BaseCurrency, 0, []);

        public LedgerBasisReconciliationBookDto ToDto()
            => new(Book.LedgerBookId, Book.DisplayName, Book.AccountingBasis, Book.AccountingPolicyId,
                Book.AccountingPolicyVersion, Book.BaseCurrency, _journals.Count,
                _policies
                    .OrderBy(static pair => pair.Key.PolicyId, StringComparer.Ordinal)
                    .ThenBy(static pair => pair.Key.PolicyVersion, StringComparer.Ordinal)
                    .Select(static pair => new LedgerBasisPolicyAttributionDto(pair.Key.PolicyId, pair.Key.PolicyVersion, pair.Value.Count))
                    .ToArray());
    }
}
