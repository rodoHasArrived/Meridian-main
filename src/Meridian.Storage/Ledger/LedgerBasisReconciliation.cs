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
/// an event only one book has posted by the cutoff is <see cref="LedgerBasisDifferenceKindDto.RecognitionOrTiming"/>.
/// Postings without an economic-event identity cannot be attributed and remain an explicit residual.
/// </para>
/// <para>
/// Economic-event identity is resolved in a fixed order: the execution fill the posting recorded,
/// then its retained source event, then its fund-administration event. Trade-fill accounting stamps
/// a book-scoped source event (so a replay in one book cannot suppress the other book's posting);
/// the fill is therefore the identity both books share.
/// </para>
/// </remarks>
public static class LedgerBasisReconciliation
{
    private const string UnattributedKey = "";

    public static LedgerBasisReconciliationDto Reconcile(
        LedgerBookRecord primary,
        IReadOnlyList<LedgerJournalEntryRecord> primaryRecords,
        LedgerBookRecord comparison,
        IReadOnlyList<LedgerJournalEntryRecord> comparisonRecords,
        DateTimeOffset asOf)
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

        var lines = accounts.Select(account => BuildLine(account, primarySide, comparisonSide)).ToArray();
        var events = BuildLineage(primarySide, comparisonSide);
        var status = lines.Any(static line => line.UnexplainedResidual != 0m)
            ? LedgerBasisReconciliationStatusDto.UnexplainedResidual
            : LedgerBasisReconciliationStatusDto.Explained;
        var reason = status == LedgerBasisReconciliationStatusDto.UnexplainedResidual
            ? "Some differences come from postings without an economic-event identity. They are shown as an unexplained residual."
            : null;

        var primaryDto = primarySide.ToDto();
        var comparisonDto = comparisonSide.ToDto();
        var result = new LedgerBasisReconciliationDto(status, reason, asOf, currency, primaryDto, comparisonDto, lines, events, null)
        {
            Bridge = BuildBridge(lines)
        };
        return result with { ContentHash = ComputeContentHash(result) };
    }

    /// <summary>
    /// Sums the account lines into statement sections. Each line already satisfies
    /// <c>Difference = Explained + UnexplainedResidual</c> with the explained part split by
    /// attribution kind, so every section satisfies
    /// <c>Primary + Measurement + Classification + RecognitionOrTiming + Residual = Comparison</c>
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
                typed.Sum(static line => line.ComparisonBalance)));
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
                Net(static s => s.RecognitionOrTiming), Net(static s => s.UnexplainedResidual), Net(static s => s.ComparisonTotal)));
        }

        foreach (var section in sections)
        {
            if (section.PrimaryTotal + section.Measurement + section.Classification + section.RecognitionOrTiming
                + section.UnexplainedResidual != section.ComparisonTotal)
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

    private static LedgerBasisReconciliationLineDto BuildLine(LedgerAccount account, Side primary, Side comparison)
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
            .Where(static key => key.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var inPrimary = primaryBuckets.TryGetValue(key, out var p);
            var inComparison = comparisonBuckets.TryGetValue(key, out var c);
            var primaryAmount = p?.Balance(account) ?? 0m;
            var comparisonAmount = c?.Balance(account) ?? 0m;
            var eventDifference = comparisonAmount - primaryAmount;
            if (eventDifference == 0m)
                continue;

            var kind = inPrimary && inComparison
                ? LedgerBasisDifferenceKindDto.Measurement
                : primary.EventKeys.Contains(key) && comparison.EventKeys.Contains(key)
                    ? LedgerBasisDifferenceKindDto.Classification
                    : LedgerBasisDifferenceKindDto.RecognitionOrTiming;
            var (keyKind, keyValue) = SplitKey(key);
            attributions.Add(new LedgerBasisDifferenceAttributionDto(kind, keyKind, keyValue,
                primaryAmount, comparisonAmount, eventDifference,
                p?.JournalIds.Order().ToArray() ?? [], c?.JournalIds.Order().ToArray() ?? []));
        }

        primaryBuckets.TryGetValue(UnattributedKey, out var primaryUnattributed);
        comparisonBuckets.TryGetValue(UnattributedKey, out var comparisonUnattributed);
        var primaryResidualAmount = primaryUnattributed?.Balance(account) ?? 0m;
        var comparisonResidualAmount = comparisonUnattributed?.Balance(account) ?? 0m;
        if (comparisonResidualAmount - primaryResidualAmount != 0m)
        {
            attributions.Add(new LedgerBasisDifferenceAttributionDto(LedgerBasisDifferenceKindDto.Unattributed, null, null,
                primaryResidualAmount, comparisonResidualAmount, comparisonResidualAmount - primaryResidualAmount,
                primaryUnattributed?.JournalIds.Order().ToArray() ?? [],
                comparisonUnattributed?.JournalIds.Order().ToArray() ?? []));
        }

        var explained = attributions
            .Where(static attribution => attribution.Kind != LedgerBasisDifferenceKindDto.Unattributed)
            .Sum(static attribution => attribution.Difference);
        var residual = difference - explained;

        return new LedgerBasisReconciliationLineDto(account.Name, account.AccountType.ToString(), account.Symbol,
            account.SecurityId, account.FinancialAccountId, primaryBuckets.Count > 0, comparisonBuckets.Count > 0,
            primaryBalance, comparisonBalance, difference, explained, residual, attributions);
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
                return new LedgerEconomicEventLineageDto(kind!.Value, value!, primary.EventKeys.Contains(key),
                    comparison.EventKeys.Contains(key), postings);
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
            foreach (var posting in economicEvent.Postings)
            {
                Field(posting.LedgerBookId);
                Field(posting.JournalEntryId);
                Field(posting.SourceEventId);
                Field(posting.PostingKind);
                Field(posting.AccountingPolicyId);
                Field(posting.AccountingPolicyVersion);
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
        public HashSet<string> EventKeys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<LedgerEconomicEventBookPostingDto>> EventPostings { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<(string PolicyId, string PolicyVersion), HashSet<Guid>> _policies = [];
        private readonly HashSet<Guid> _journals = [];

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
                if (!side._journals.Add(record.Entry.JournalEntryId))
                    throw new InvalidDataException($"Journal '{record.Entry.JournalEntryId}' was read twice for ledger book '{book.LedgerBookId}'.");

                var policyKey = (record.AccountingPolicyId.Trim(), record.AccountingPolicyVersion.Trim());
                if (!side._policies.TryGetValue(policyKey, out var policyJournals))
                    side._policies[policyKey] = policyJournals = [];
                policyJournals.Add(record.Entry.JournalEntryId);

                var economic = ResolveEconomicEvent(record);
                var key = economic is { } resolved ? ComposeKey(resolved.Kind, resolved.Value) : UnattributedKey;
                if (economic is not null)
                {
                    side.EventKeys.Add(key);
                    if (!side.EventPostings.TryGetValue(key, out var postings))
                        side.EventPostings[key] = postings = [];
                    postings.Add(new LedgerEconomicEventBookPostingDto(book.LedgerBookId, book.AccountingBasis,
                        record.Entry.JournalEntryId, record.SourceEventId, record.PostingKind,
                        record.AccountingPolicyId.Trim(), record.AccountingPolicyVersion.Trim()));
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
