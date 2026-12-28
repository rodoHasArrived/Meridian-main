using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation.Financing;

/// <summary>
/// Who retained financing evidence belongs to: the fund account its statement was imported for
/// (null when the evidence predates that record) and the snapshot's provider and external account.
/// </summary>
public sealed record FinancingEvidenceOwner(string? FundAccountId, string ProviderId, string AccountId);

/// <summary>
/// Reads provider-reported financing charges and credits (margin interest, stock borrow fees,
/// credit interest and borrow rebates) out of retained statement evidence, one row per external
/// account and currency.
/// <para>
/// This is a read of external observations. It posts nothing, accrues nothing and infers no rate:
/// the ledger keeps ownership of financing expense, and the amounts here are what a reconciliation
/// of that expense would be compared against.
/// </para>
/// <para>
/// <b>Counted once.</b> Statement periods overlap, so the same provider event is usually retained
/// in more than one import. Events are identified by provider, account and the provider's event id
/// and the copy in the most recently retained evidence is the one counted.
/// </para>
/// <para>
/// <b>Accrued is not charged.</b> A provider can report interest as it accrues and again when it
/// is charged. Only charged events enter the charged totals; accruals and events whose basis the
/// evidence does not state are reported beside them and never added in.
/// </para>
/// </summary>
public sealed partial class FinancingCostReadService(StatementCanonicalEvidenceReader evidenceReader)
{
    /// <param name="fromDate">First event date to include (UTC date of the event), inclusive.</param>
    /// <param name="toDate">Last event date to include, inclusive.</param>
    /// <param name="isAccountVisible">
    /// Restricts the read to accounts the caller may see. It receives the fund account the evidence
    /// was imported for with the snapshot's provider and external account id. <c>null</c> shows
    /// every retained account and is for trusted in-process callers only.
    /// </param>
    public Task<FinancingCostCenterDto> GetAsync(
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        Func<FinancingEvidenceOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
        => GetAsync(false, fromDate, toDate, isAccountVisible, ct);

    /// <summary>Optionally include bounded event evidence alongside each currency's full totals.</summary>
    public Task<FinancingCostCenterDto> GetAsync(
        bool includeEvents,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        Func<FinancingEvidenceOwner, bool>? isAccountVisible = null,
        CancellationToken ct = default)
        => ReadAsync(includeEvents, fromDate, toDate, isAccountVisible, null, null, ct);

    private async Task<FinancingCostCenterDto> ReadAsync(bool includeEvents, DateOnly? fromDate, DateOnly? toDate,
        Func<FinancingEvidenceOwner, bool>? isAccountVisible, BrokerageAccountLinkRecordDto? link,
        IReadOnlyList<StatementCanonicalEvidenceEnvelope>? committed, CancellationToken ct)
    {
        if (fromDate.HasValue && toDate.HasValue && fromDate.Value > toDate.Value)
            throw new ArgumentException("The start date must not be after the end date.", nameof(fromDate));

        ct.ThrowIfCancellationRequested();
        // Newest retained evidence first, so the first copy of an event seen is the one kept.
        var artifacts = committed ?? await evidenceReader.ListAsync(ct).ConfigureAwait(false);
        var accounts = new Dictionary<AccountKey, AccountAccumulator>();
        var seenEvents = new HashSet<EventKey>();
        var duplicates = 0;
        var unattributed = 0;
        var contributingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First, every account a retained statement carries a snapshot for. The most recently
        // retained snapshot supplies the principal context and the borrow positions.
        foreach (var envelope in artifacts)
        {
            ct.ThrowIfCancellationRequested();
            var artifact = envelope.Artifact;
            var snapshots = artifact.AccountSnapshots ?? [];
            foreach (var snapshot in snapshots)
            {
                if (string.IsNullOrWhiteSpace(snapshot.ProviderId) || string.IsNullOrWhiteSpace(snapshot.AccountId) ||
                    !IsVisible(isAccountVisible, artifact.FundAccountId, snapshot.ProviderId, snapshot.AccountId))
                {
                    continue;
                }

                var accountId = snapshot.AccountId.Trim();
                var key = AccountKey.For(snapshot.ProviderId, accountId);
                if (accounts.ContainsKey(key))
                    continue;

                var accumulator = new AccountAccumulator(snapshot.ProviderId.Trim(), accountId, artifact.FundAccountId, snapshot);
                accounts[key] = accumulator;
                foreach (var borrow in artifact.BorrowPositions ?? [])
                {
                    if (BelongsTo(borrow.AccountId, accountId, snapshots.Count))
                        accumulator.BorrowPositions.Add(borrow);
                }

                accumulator.NoteSource(envelope.RelativePath, artifact.ActivityCursors);
                contributingFiles.Add(envelope.RelativePath);
            }
        }

        // Then the events, newest statement first.
        foreach (var envelope in artifacts)
        {
            ct.ThrowIfCancellationRequested();
            var artifact = envelope.Artifact;
            var delivery = ResolveDeliveryAccounts(artifact, accounts, isAccountVisible, link?.ProviderId);

            foreach (var (visibleAccount, visibleProvider) in delivery.VisibleProviders)
            {
                if (accounts.TryGetValue(AccountKey.For(visibleProvider, visibleAccount), out var spokenFor))
                    spokenFor.NoteLatestPaging(artifact.ActivityCursors);
            }

            // Keys first seen in this statement. They join the seen set only once the statement is
            // done, so two rows inside one statement are never taken for a re-import of each other.
            var firstSeenHere = new HashSet<EventKey>();
            foreach (var activity in artifact.ActivityEvents ?? [])
            {
                ct.ThrowIfCancellationRequested();
                if (!IsFinancing(activity.Subtype))
                    continue;

                // The event's own account when the delivery names it; otherwise the delivery's only
                // account. A delivery covering several accounts that does not say which one an event
                // belongs to is not guessed at.
                var eventAccount = activity.Metadata is not null &&
                                   activity.Metadata.TryGetValue(BrokerageActivityMetadataKeys.AccountId, out var named) &&
                                   !string.IsNullOrWhiteSpace(named)
                    ? named.Trim()
                    : delivery.OnlyAccount;
                if (link is not null && eventAccount != link.ExternalAccountId)
                    continue;
                if (string.IsNullOrEmpty(eventAccount) || !delivery.Known.Contains(eventAccount))
                {
                    // Reported only for a delivery the caller can see part of (or to a trusted
                    // caller). A delivery that is wholly someone else's contributes nothing, not
                    // even a count.
                    if ((delivery.VisibleProviders.Count > 0 || isAccountVisible is null) && InWindow(activity, fromDate, toDate))
                        unattributed++;
                    continue;
                }

                // Named, but for an account this caller may not see: not theirs to count or to know of.
                if (!delivery.VisibleProviders.TryGetValue(eventAccount, out var providerId))
                    continue;

                // Superseded before it is dated. An event restated with a different date in a newer
                // statement must not also be counted, at its old date, from the older one.
                var eventKey = EventKey.For(providerId, eventAccount, activity, ResolveBasis(activity));
                // A correction can move an event to before the current link. It still supersedes its older copy.
                var inWindow = (link is null || activity.EffectiveAt >= link.EffectiveFrom) &&
                    InWindow(activity, fromDate, toDate);
                // Do not let an invalid unit cancel a genuine unlabelled event or a major-unit charge.
                var unsupportedUnit = UnsupportedUnit(activity.Currency);
                if (!unsupportedUnit && IsSuperseded(seenEvents, eventKey))
                {
                    if (inWindow)
                        duplicates++;
                    continue;
                }

                if (!unsupportedUnit)
                    firstSeenHere.Add(eventKey);
                if (!inWindow)
                    continue;

                var accountKey = AccountKey.For(providerId, eventAccount);
                if (!accounts.TryGetValue(accountKey, out var account))
                {
                    // A statement with activity but no account section, for an account no retained
                    // statement carries a snapshot of: the charges are real, the principal is unknown.
                    account = new AccountAccumulator(providerId, eventAccount, artifact.FundAccountId, latestSnapshot: null);
                    accounts[accountKey] = account;
                }

                if (unsupportedUnit)
                    account.WithheldCurrency = true;
                else
                    account.Add(activity, eventKey.Basis, includeEvents ? envelope : null);
                if (account.NoteSource(envelope.RelativePath, artifact.ActivityCursors))
                    contributingFiles.Add(envelope.RelativePath);
            }

            seenEvents.UnionWith(firstSeenHere);
        }

        var accountDtos = accounts.Values
            .Select(static account => account.ToDto())
            .OrderBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static account => account.AccountId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var totals = accountDtos
            .SelectMany(static account => account.Currencies)
            .Where(static row => row.ChargedEventCount > 0)
            .GroupBy(static row => row.Currency, StringComparer.OrdinalIgnoreCase)
            .Select(static group => new FinancingCostCurrencyTotalDto(
                Currency: group.Key,
                AccountCount: group.Count(),
                MarginInterest: SumReported(group.Select(static row => row.MarginInterest)),
                BorrowFees: SumReported(group.Select(static row => row.BorrowFees)),
                CreditInterest: SumReported(group.Select(static row => row.CreditInterest)),
                BorrowRebates: SumReported(group.Select(static row => row.BorrowRebates)),
                ChargedNet: SumReported(group.Select(static row => row.ChargedNet))))
            .OrderBy(static total => total.Currency ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var anyEvents = accountDtos.Any(static account => account.Currencies.Count > 0);
        return new FinancingCostCenterDto(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            FromDate: fromDate,
            ToDate: toDate,
            Accounts: accountDtos,
            CurrencyTotals: totals,
            AccountCount: accountDtos.Length,
            EvidenceFileCount: contributingFiles.Count,
            DuplicateEventsSuppressed: duplicates,
            UnattributedEventCount: unattributed,
            AuthorityNote: "Amounts are provider-reported financing events from retained statements, signed as reported (negative is cash out) and kept in the reported currency. They are not ledger balances and Meridian infers no interest rate from them.",
            NextAction: accountDtos.Length == 0
                ? "Import or schedule an Alpaca or IB Flex statement that includes the account section and the interest and borrow-fee sections."
                : !anyEvents
                    ? "No financing events are retained for these accounts in the selected dates. Import a statement covering the period, or widen the dates."
                    : unattributed > 0
                        ? "Some financing events could not be tied to an account. Re-import those statements with their account section so every event is attributed."
                        : "Compare charged financing by account, then reconcile each account's charges to the financing expense posted in the ledger.");
    }

    private static bool IsVisible(
        Func<FinancingEvidenceOwner, bool>? isAccountVisible, string? fundAccountId, string providerId, string accountId)
        => isAccountVisible is null || isAccountVisible(new FinancingEvidenceOwner(fundAccountId, providerId, accountId));

    /// <summary>
    /// The accounts one retained statement speaks for, and which of them the caller may see.
    /// <para>
    /// A statement with an account section names its accounts there. A statement fetched for
    /// activity only has no account section; it speaks for the single account its canonical rows
    /// name, which the import checked against the account the statement was imported for. Its
    /// provider is the one a retained snapshot already gives that account under the same fund
    /// account, so the charges join the account's principal; failing that, the statement's connector.
    /// </para>
    /// </summary>
    private static DeliveryAccounts ResolveDeliveryAccounts(
        StatementCanonicalEvidenceArtifact artifact,
        Dictionary<AccountKey, AccountAccumulator> accounts,
        Func<FinancingEvidenceOwner, bool>? isAccountVisible, string? directProvider)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var snapshots = artifact.AccountSnapshots ?? [];
        if (snapshots.Count > 0)
        {
            foreach (var snapshot in snapshots)
            {
                if (string.IsNullOrWhiteSpace(snapshot.AccountId))
                    continue;
                var accountId = snapshot.AccountId.Trim();
                known.Add(accountId);
                if (!string.IsNullOrWhiteSpace(snapshot.ProviderId) &&
                    IsVisible(isAccountVisible, artifact.FundAccountId, snapshot.ProviderId, accountId))
                {
                    visible.TryAdd(accountId, snapshot.ProviderId.Trim());
                }
            }

            return new DeliveryAccounts(known, visible, snapshots.Count == 1 && known.Count == 1 ? known.First() : null);
        }

        foreach (var record in artifact.Records ?? [])
        {
            if (!string.IsNullOrWhiteSpace(record.Account))
                known.Add(record.Account.Trim());
        }

        // Rows naming more than one account, with no account section to say which is which, speak
        // for none of them.
        if (known.Count != 1)
            return new DeliveryAccounts([], visible, null);

        var only = known.First();
        var providers = accounts.Values
            .Where(account => string.Equals(account.AccountId, only, StringComparison.OrdinalIgnoreCase) &&
                              string.Equals(account.FundAccountId, artifact.FundAccountId, StringComparison.OrdinalIgnoreCase))
            .Select(static account => account.ProviderId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var provider = directProvider ?? (providers.Length == 1 ? providers[0] : artifact.ConnectorId?.Trim());
        if (!string.IsNullOrWhiteSpace(provider) && IsVisible(isAccountVisible, artifact.FundAccountId, provider, only))
            visible[only] = provider;
        return new DeliveryAccounts(known, visible, only);
    }

    /// <param name="Known">Every account the statement speaks for, visible to the caller or not.</param>
    /// <param name="VisibleProviders">The provider of each account the caller may see.</param>
    /// <param name="OnlyAccount">The statement's account when it speaks for exactly one.</param>
    private sealed record DeliveryAccounts(
        HashSet<string> Known,
        Dictionary<string, string> VisibleProviders,
        string? OnlyAccount);

    /// <summary>
    /// Whether a newer statement already supplied this event. A copy with no stated basis is also
    /// superseded by a newer copy that states one: it is the same provider event retained before
    /// statements recorded their section, and counting it beside its classified copy would show
    /// one charge twice. A classified accrual and a classified charge still never supersede each
    /// other.
    /// </summary>
    private static bool IsSuperseded(HashSet<EventKey> seen, EventKey key)
        => seen.Contains(key)
           || (key.Basis == FinancingBasis.Unclassified
               && (seen.Contains(key with { Basis = FinancingBasis.Charged })
                   || seen.Contains(key with { Basis = FinancingBasis.Accrued })));

    private static bool InWindow(BrokerageActivityEventDto activity, DateOnly? fromDate, DateOnly? toDate)
    {
        var eventDate = DateOnly.FromDateTime(activity.EffectiveAt.UtcDateTime);
        return (!fromDate.HasValue || eventDate >= fromDate.Value) && (!toDate.HasValue || eventDate <= toDate.Value);
    }

    private static bool IsFinancing(BrokerageActivitySubtype subtype)
        => subtype is BrokerageActivitySubtype.MarginInterest
            or BrokerageActivitySubtype.BorrowFee
            or BrokerageActivitySubtype.CreditInterest
            or BrokerageActivitySubtype.BorrowRebate;

    private static bool SameAccount(string? left, string right)
        => string.Equals(left?.Trim(), right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A row with no account of its own belongs to the delivery's account only when the delivery has
    /// exactly one; in a multi-account delivery an unnamed row is nobody's.
    /// </summary>
    private static bool BelongsTo(string? rowAccountId, string accountId, int snapshotCount)
        => string.IsNullOrWhiteSpace(rowAccountId)
            ? snapshotCount == 1
            : SameAccount(rowAccountId, accountId);

    private static decimal? SumReported(IEnumerable<decimal?> values)
    {
        decimal? total = null;
        foreach (var value in values)
        {
            if (value.HasValue)
                total = (total ?? 0m) + value.Value;
        }

        return total;
    }

    private static string? NormalizeCurrency(string? currency)
        => ProviderCurrencyCodes.TryNormalizeMajorUnit(currency, out var code, out _) &&
            CurrencyCodeCatalog.IsRecognized(code) ? code : null;

    private static bool UnsupportedUnit(string? currency) =>
        !string.IsNullOrWhiteSpace(currency) && NormalizeCurrency(currency) is null;

    /// <summary>
    /// Whether the provider reported the amount as charged, as an accrual, or without saying.
    /// </summary>
    private static FinancingBasis ResolveBasis(BrokerageActivityEventDto activity)
    {
        var metadata = activity.Metadata;
        if (metadata is not null &&
            metadata.TryGetValue(BrokerageActivityMetadataKeys.SourceSection, out var section) &&
            !string.IsNullOrWhiteSpace(section))
        {
            return section.Contains("Accrual", StringComparison.OrdinalIgnoreCase)
                ? FinancingBasis.Accrued
                : FinancingBasis.Charged;
        }

        // A cash activity feed reports movements that happened.
        if (metadata is not null &&
            metadata.TryGetValue(BrokerageActivityMetadataKeys.ProviderActivityCode, out var code) &&
            !string.IsNullOrWhiteSpace(code))
        {
            return FinancingBasis.Charged;
        }

        // Borrow fees and rebates are only ever read from charge rows. Interest is the one kind a
        // provider reports on both bases, so interest with no stated section stays unclassified.
        return activity.Subtype is BrokerageActivitySubtype.BorrowFee or BrokerageActivitySubtype.BorrowRebate
            ? FinancingBasis.Charged
            : FinancingBasis.Unclassified;
    }

    private enum FinancingBasis
    {
        Charged,
        Accrued,
        Unclassified
    }

    private readonly record struct AccountKey(string ProviderId, string AccountId)
    {
        public static AccountKey For(string providerId, string accountId)
            => new(providerId.Trim().ToUpperInvariant(), accountId.Trim().ToUpperInvariant());
    }

    /// <summary>
    /// What makes two retained rows the same provider event: the account, the provider's event id,
    /// the currency and the basis. Currency and basis are part of it because a provider id is not
    /// always unique across them: a connector that has to synthesise an id for a row with none can
    /// give an accrual and a charge, or a USD row and a EUR row, the same one.
    /// </summary>
    private readonly record struct EventKey(AccountKey Account, string Identity, string? Currency, FinancingBasis Basis)
    {
        public static EventKey For(string providerId, string accountId, BrokerageActivityEventDto activity, FinancingBasis basis)
        {
            // Without a provider event id the event is identified by everything it says, which is
            // the safer way to be wrong: a re-imported charge reads as one rather than as two.
            var identity = string.IsNullOrWhiteSpace(activity.EventId)
                ? $"\u001f{activity.Subtype}\u001f{activity.EffectiveAt.UtcDateTime:O}\u001f{activity.NetAmount:G29}\u001f{activity.Symbol?.Trim().ToUpperInvariant()}"
                : activity.EventId.Trim().ToUpperInvariant();
            return new EventKey(AccountKey.For(providerId, accountId), identity, NormalizeCurrency(activity.Currency), basis);
        }
    }

    private sealed class AccountAccumulator(
        string providerId,
        string accountId,
        string? fundAccountId,
        BrokerageAccountSnapshotDto? latestSnapshot)
    {
        public string ProviderId => providerId;

        public string AccountId => accountId;

        public string? FundAccountId => fundAccountId;

        private readonly Dictionary<string, CurrencyAccumulator> _currencies = new(StringComparer.OrdinalIgnoreCase);

        public List<BrokerageBorrowPositionSnapshotDto> BorrowPositions { get; } = [];
        public bool WithheldCurrency { get; set; }

        public SortedSet<string> EvidencePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether provider activity paging completed in every statement that supplied this account's
        /// figures and in the newest statement that speaks for it; <c>null</c> when none recorded a
        /// cursor.
        /// </summary>
        public bool? ActivityComplete
            => _contributingComplete == false || _latestComplete == false
                ? false
                : _contributingComplete ?? _latestComplete;

        private bool? _contributingComplete;
        private bool? _latestComplete;

        /// <summary>
        /// Records paging completeness for the most recently retained statement that speaks for this
        /// account, whether or not it supplied a figure: a statement cut short may be missing exactly
        /// the charges it would have supplied. Only the newest statement with a cursor is recorded,
        /// so an old incomplete fetch that a later complete one replaced does not warn for ever.
        /// </summary>
        public void NoteLatestPaging(IReadOnlyList<BrokerageActivityCursorDto>? cursors)
        {
            if (_latestComplete is null && cursors is { Count: > 0 })
                _latestComplete = cursors.All(static cursor => cursor.IsComplete);
        }

        /// <summary>Records a statement as a source for this account. Returns false if already recorded.</summary>
        public bool NoteSource(string evidencePath, IReadOnlyList<BrokerageActivityCursorDto>? cursors)
        {
            if (!EvidencePaths.Add(evidencePath))
                return false;
            if (cursors is { Count: > 0 })
                _contributingComplete = (_contributingComplete ?? true) && cursors.All(static cursor => cursor.IsComplete);
            return true;
        }

        private readonly BorrowFeeChecker _borrowFees = new();

        public void Add(BrokerageActivityEventDto activity, FinancingBasis basis, StatementCanonicalEvidenceEnvelope? source)
        {
            var eventDate = DateOnly.FromDateTime(activity.EffectiveAt.UtcDateTime);
            var currency = NormalizeCurrency(activity.Currency);
            if (activity.Subtype == BrokerageActivitySubtype.BorrowFee && basis == FinancingBasis.Charged)
                _borrowFees.AddChargedFee(activity.Symbol, currency, eventDate, activity.NetAmount);
            var key = currency ?? string.Empty;
            if (!_currencies.TryGetValue(key, out var row))
            {
                row = new CurrencyAccumulator(currency);
                _currencies[key] = row;
            }

            row.Add(activity, eventDate, basis, source);
        }

        public FinancingCostAccountDto ToDto()
        {
            var currencies = _currencies.Values
                .Select(static row => row.ToDto())
                .OrderBy(static row => row.Currency ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var notes = new List<string>();
            var principalCurrency = NormalizeCurrency(latestSnapshot?.ReportedCurrency);
            if (WithheldCurrency)
                notes.Add("Financing events with ambiguous or unsupported currency units were excluded. Check the source statement.");
            if (BorrowPositions.Any(position => NormalizeCurrency(position.Currency) is null))
                notes.Add("Some borrow positions lack a verified currency. Daily cost, collateral and fee comparisons are unavailable for those positions.");
            if (latestSnapshot is null)
                notes.Add("No retained statement includes this account's balances, so its margin loan is not known.");
            else if (principalCurrency is null)
                notes.Add("The latest margin balance has no verified major currency. Its amount is withheld.");
            else if (!latestSnapshot.MarginLoan.HasValue)
                notes.Add("The provider did not report a margin loan balance in the latest statement.");
            if (currencies.Any(static row => row.Currency is null))
                notes.Add("Some financing events carry no currency and are listed on their own row.");
            if (currencies.Any(static row => row.AccruedEventCount > 0))
                notes.Add("Accrued interest is shown separately and is not part of the charged totals.");
            if (currencies.Any(static row => row.UnclassifiedEventCount > 0))
                notes.Add("Some interest events do not state whether they were accrued or charged; they are excluded from the charged totals. Re-import the statement to classify them.");
            if (ActivityComplete == false)
                notes.Add("Provider activity paging did not complete for the latest statement or one that supplied these figures; charges may be missing.");

            return new FinancingCostAccountDto(
                ProviderId: providerId,
                AccountId: accountId,
                FundAccountId: fundAccountId,
                PrincipalAsOf: latestSnapshot?.AsOf,
                PrincipalCurrency: principalCurrency,
                ReportedMarginLoan: principalCurrency is null ? null : latestSnapshot?.MarginLoan,
                ActivityComplete: ActivityComplete,
                Currencies: currencies,
                BorrowPositions: BorrowPositions
                    .OrderBy(static position => position.Symbol, StringComparer.OrdinalIgnoreCase)
                    .Select(static position => new FinancingBorrowPositionDto(
                        Symbol: position.Symbol,
                        Quantity: position.Quantity,
                        Status: position.Status.ToString(),
                        Currency: NormalizeCurrency(position.Currency),
                        BorrowRate: position.BorrowRate,
                        DailyCost: NormalizeCurrency(position.Currency) is null ? null : position.DailyCost,
                        Collateral: NormalizeCurrency(position.Currency) is null ? null : position.Collateral,
                        RecallDate: position.RecallDate))
                    .ToArray(),
                EvidencePaths: EvidencePaths.ToArray(),
                Notes: notes,
                BorrowFeeChecks: _borrowFees.Check(
                    BorrowPositions.Where(position => NormalizeCurrency(position.Currency) is not null).ToArray(),
                    latestSnapshot is null ? null : DateOnly.FromDateTime(latestSnapshot.AsOf.UtcDateTime),
                    NormalizeCurrency));
        }
    }

    private sealed class CurrencyAccumulator(string? currency)
    {
        private decimal? _marginInterest;
        private decimal? _borrowFees;
        private decimal? _creditInterest;
        private decimal? _borrowRebates;
        private decimal? _accrued;
        private decimal? _unclassified;
        private int _chargedCount;
        private int _accruedCount;
        private int _unclassifiedCount;
        private DateOnly? _first;
        private DateOnly? _last;

        private const int EventLimit = 50;
        private PriorityQueue<(BrokerageActivityEventDto Activity, FinancingBasis Basis, StatementCanonicalEvidenceEnvelope Source),
            (DateTimeOffset EffectiveAt, long ReverseOrder)>? _events;
        private long _order;

        public void Add(BrokerageActivityEventDto activity, DateOnly eventDate, FinancingBasis basis, StatementCanonicalEvidenceEnvelope? source)
        {
            if (source is not null)
            {
                // Keep the latest effective events. Ties prefer earlier input rows (newest
                // statement first). Defer formatting until we know which rows survived.
                _events ??= new();
                _events.Enqueue((activity, basis, source), (activity.EffectiveAt, -_order++));
                if (_events.Count > EventLimit)
                    _events.Dequeue();
            }

            _first = _first is null || eventDate < _first ? eventDate : _first;
            _last = _last is null || eventDate > _last ? eventDate : _last;
            switch (basis)
            {
                case FinancingBasis.Accrued:
                    _accrued = (_accrued ?? 0m) + activity.NetAmount;
                    _accruedCount++;
                    return;
                case FinancingBasis.Unclassified:
                    _unclassified = (_unclassified ?? 0m) + activity.NetAmount;
                    _unclassifiedCount++;
                    return;
            }

            _chargedCount++;
            switch (activity.Subtype)
            {
                case BrokerageActivitySubtype.MarginInterest:
                    _marginInterest = (_marginInterest ?? 0m) + activity.NetAmount;
                    break;
                case BrokerageActivitySubtype.BorrowFee:
                    _borrowFees = (_borrowFees ?? 0m) + activity.NetAmount;
                    break;
                case BrokerageActivitySubtype.CreditInterest:
                    _creditInterest = (_creditInterest ?? 0m) + activity.NetAmount;
                    break;
                case BrokerageActivitySubtype.BorrowRebate:
                    _borrowRebates = (_borrowRebates ?? 0m) + activity.NetAmount;
                    break;
            }
        }

        public FinancingCostCurrencyDto ToDto()
        {
            var chargedNet = SumReported([_marginInterest, _borrowFees, _creditInterest, _borrowRebates]);
            return new FinancingCostCurrencyDto(
                Currency: currency,
                MarginInterest: _marginInterest,
                BorrowFees: _borrowFees,
                CreditInterest: _creditInterest,
                BorrowRebates: _borrowRebates,
                ChargedNet: chargedNet,
                ChargedEventCount: _chargedCount,
                AccruedNotCharged: _accrued,
                AccruedEventCount: _accruedCount,
                UnclassifiedBasis: _unclassified,
                UnclassifiedEventCount: _unclassifiedCount,
                FirstEventDate: _first,
                LastEventDate: _last)
            {
                Evidence = _events is null ? null : new FinancingEventEvidenceDto(
                    chargedNet?.ToString(CultureInfo.InvariantCulture),
                    _accrued?.ToString(CultureInfo.InvariantCulture),
                    _unclassified?.ToString(CultureInfo.InvariantCulture),
                    _events.UnorderedItems.OrderByDescending(static item => item.Priority)
                        .Select(static item => ToEvent(item.Element.Activity, item.Element.Basis, item.Element.Source))
                        .ToArray())
            };
        }

        private static FinancingEventDto ToEvent(BrokerageActivityEventDto activity, FinancingBasis basis, StatementCanonicalEvidenceEnvelope source)
            => new(
                string.IsNullOrWhiteSpace(activity.EventId) ? null : activity.EventId,
                activity.Subtype.ToString(),
                basis.ToString(),
                string.IsNullOrWhiteSpace(activity.Symbol) ? null : activity.Symbol.Trim(),
                activity.NetAmount.ToString(CultureInfo.InvariantCulture),
                activity.EffectiveAt.ToUniversalTime(),
                source.Artifact.RetainedAtUtc.ToUniversalTime(),
                source.RelativePath);
    }
}
