using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Archival;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Execution.Events;

/// <summary>
/// Supplies the lot accounting evidence a fill was accepted without. The posting consumer asks in
/// acceptance order, so a fill that is held here is retried by the same loop that posts it.
/// </summary>
public interface ITradeFillLotEvidenceSource
{
    /// <summary>
    /// Returns <paramref name="fill"/> with its lot evidence and realized result. The answer is
    /// durable before it is returned, so every retry of the same fill receives the same evidence.
    /// </summary>
    /// <exception cref="InvalidDataException">The basis cannot be established; the fill must stay pending.</exception>
    Task<TradeExecutedEvent> ResolveAsync(TradeExecutedEvent fill, Guid securityId, CancellationToken ct = default);

    /// <summary>
    /// Records that <paramref name="fill"/> could not be resolved yet, so later fills in the same
    /// account and security wait for it instead of relieving the wrong lots.
    /// </summary>
    Task HoldAsync(TradeExecutedEvent fill, CancellationToken ct = default);
}

/// <summary>
/// What every journal line of a broker fill records besides its account and amount: the fund and
/// entity that own the account, and the currency it traded and is kept in.
/// </summary>
public sealed record BrokerFillLedgerScope(string FundId, string EntityId, string Currency)
{
    /// <summary>Version of the Security Master record that was active when the scope was retained.</summary>
    public long SecurityVersion { get; init; }
}

/// <summary>
/// Durable FIFO lots for long USD equity fills reported by a broker. It belongs to one ledger book
/// and outlives accounting periods.
/// </summary>
/// <remarks>
/// <para>
/// Each write-ahead record retains the evidence given to one fill and the lots left after it. A
/// restart reads those facts back and never recomputes them, so a crash between resolving and
/// posting a fill cannot relieve its lots twice or change its basis.
/// </para>
/// <para>
/// Anything that would need a guess is refused: an undeclared account, a sale larger than the known
/// lots, short sales, other asset classes, a fill older than a sale that already took its lots, and
/// corporate actions other than splits that may have changed quantity or basis. Declared tickers are
/// matched to the security that held them at the declaration instant, so a rename keeps its lots.
/// </para>
/// </remarks>
public sealed partial class BrokerFillLotBook : ITradeFillLotEvidenceSource, IAsyncDisposable
{
    /// <summary>Decimal places the ledger stores for a journal amount.</summary>
    internal const int LedgerScale = 10;

    private const int ShareScale = 9;
    private const string ResolvedRecordType = "BrokerFillLotsResolvedV1";
    private const string HeldRecordType = "BrokerFillLotsHeldV1";
    private const string ScopedRecordType = "BrokerFillLedgerScopeV1";

    private readonly IReadOnlyDictionary<string, BrokerAccountOpeningLots> _accounts;
    private readonly ISecurityMasterQueryService _securities;
    private readonly IOperationalTradingCalendar? _calendar;
    private readonly ISecurityMasterRedirectStore? _redirects;
    private readonly WriteAheadLog _wal;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, ResolvedBrokerFill> _resolved = [];
    // Kept in the order fills were first held, which the write-ahead records reproduce after a restart.
    private readonly OrderedDictionary<Guid, HeldBrokerFill> _held = [];
    private readonly Dictionary<(string Account, Guid SecurityId), BrokerLotPosition> _positions = [];
    /// <summary>
    /// Finds the ledger scope of an account's fills. The governed ledger refuses fills without one, so
    /// it is null only for a ledger that has no books. An <see cref="InvalidDataException"/> keeps the fill pending.
    /// </summary>
    public Func<string, CancellationToken, Task<BrokerFillLedgerScope>>? LedgerScopeSource { get; init; }

    /// <summary>
    /// Reads the opening an account has in the ledger, for accounts that settings do not declare. A
    /// posted opening never changes, so it is read once; an account without one is asked for again.
    /// </summary>
    public Func<string, CancellationToken, Task<BrokerAccountOpeningLots?>>? LedgerOpeningSource { get; init; }

    /// <summary>
    /// Whether the ledger already holds trades of an account and security that were posted from statements.
    /// Those lots live in the ledger, not here, so posting a fill as well would count the trade twice.
    /// </summary>
    public Func<string, Guid, CancellationToken, Task<bool>>? LedgerStatementTradesSource { get; init; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BrokerAccountOpeningLots> _ledgerOpenings = new(StringComparer.OrdinalIgnoreCase);
    private bool _walInitialized;
    private bool _loaded;

    public BrokerFillLotBook(
        string directory,
        BrokerFillLotOptions options,
        ISecurityMasterQueryService securities,
        IOperationalTradingCalendar? calendar = null,
        ISecurityMasterRedirectStore? redirects = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(options);
        _accounts = options.Validate();
        _securities = securities ?? throw new ArgumentNullException(nameof(securities));
        _calendar = calendar;
        _redirects = redirects;
        _wal = new WriteAheadLog(Path.GetFullPath(directory), new WalOptions
        {
            SyncMode = WalSyncMode.EveryWrite,
            CorruptionMode = WalCorruptionMode.Halt,
            ArchiveAfterTruncate = false
        });
    }

    /// <summary>Directory for one ledger book. Periods share it because lots carry across a close.</summary>
    public static string DirectoryFor(string root, Guid ledgerBookId)
        => Path.Combine(root, "broker-lots", ledgerBookId.ToString("N"));

    /// <inheritdoc />
    public async Task<TradeExecutedEvent> ResolveAsync(
        TradeExecutedEvent fill, Guid securityId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fill);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            var fingerprint = Fingerprint(fill);
            if (_resolved.TryGetValue(fill.FillId, out var retained))
            {
                if (retained.SecurityId != securityId)
                    throw new InvalidDataException($"Fill '{fill.FillId:D}' was already given lots of security '{retained.SecurityId:D}', but its ticker now names '{securityId:D}'. " +
                        "If the ledger does not show it, book it manually. If those were the wrong security's lots, also declare the account again as of a time after it.");
                if (retained.Fingerprint != fingerprint)
                    throw new InvalidDataException($"Fill '{fill.FillId:D}' was already given lots with different economic content.");
                await RequireNoStatementTradesAsync(fill, retained.Account, securityId, ct).ConfigureAwait(false);
                if (LedgerScopeSource is not null && retained.LedgerScope is null)
                {
                    // Given lots before scopes were recorded. The governed ledger refused such a fill, so
                    // it has never posted and can take the scope now without changing its lots.
                    var scoped = new ScopedBrokerFill(fill.FillId, await LedgerScopeAsync(fill, retained.Account,
                        await _securities.GetByIdAsync(securityId, ct).ConfigureAwait(false), ct).ConfigureAwait(false));
                    await AppendAsync(JsonSerializer.Serialize(scoped, BrokerFillLotJsonContext.Default.ScopedBrokerFill),
                        ScopedRecordType, ct).ConfigureAwait(false);
                    retained = Apply(scoped);
                }

                return WithEvidence(fill, retained);
            }

            var opening = await RequireOpeningLotsAsync(fill, ct).ConfigureAwait(false);
            ResolvedBrokerFill resolved;
            // The ticker may name another company by now, so a hold records the holder when it filled.
            Guid? holder = null;
            try
            {
                await RequireNoStatementTradesAsync(fill, opening.FinancialAccountId, securityId, ct).ConfigureAwait(false);
                var security = await RequireSupportedAsync(fill, securityId, ct).ConfigureAwait(false);
                var identities = await IdentitiesAsync(securityId, ct).ConfigureAwait(false);
                holder = await TickerOwnerAsync(
                    Ticker(fill.Symbol), fill.OccurredAt, ExchangeTradeDate.For(fill.OccurredAt, _calendar), identities, ct).ConfigureAwait(false);
                RequireSameHolder(fill, holder, identities);
                resolved = await BuildAsync(fill, security, identities, opening, fingerprint, ct).ConfigureAwait(false);
                // Retained with the lots, so a retry posts the same journal after the account changes.
                if (LedgerScopeSource is not null)
                    resolved = resolved with { LedgerScope = await LedgerScopeAsync(fill, resolved.Account, security, ct).ConfigureAwait(false) };
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed lookup holds the fill too: a later sale must not take its lots meanwhile.
                await HoldLockedAsync(fill, holder, ct).ConfigureAwait(false);
                throw;
            }

            await AppendAsync(JsonSerializer.Serialize(resolved, BrokerFillLotJsonContext.Default.ResolvedBrokerFill),
                ResolvedRecordType, ct).ConfigureAwait(false);
            Apply(resolved);
            return WithEvidence(fill, resolved);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task HoldAsync(TradeExecutedEvent fill, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fill);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
            if (!_resolved.ContainsKey(fill.FillId))
                await HoldLockedAsync(fill, securityId: null, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _wal.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>A declaration in settings comes first, because it is how an account is stated again later.</summary>
    private async Task<BrokerAccountOpeningLots?> OpeningLotsAsync(string financialAccountId, CancellationToken ct)
    {
        var account = financialAccountId.Trim();
        if (_accounts.TryGetValue(account, out var declared) || _ledgerOpenings.TryGetValue(account, out declared))
            return declared;
        if (LedgerOpeningSource is null || await LedgerOpeningSource(account, ct).ConfigureAwait(false) is not { } posted)
            return null;
        // The same rules as a declaration: a posted opening that breaks one holds the fills.
        new BrokerFillLotOptions { Accounts = [posted] }.Validate();
        return _ledgerOpenings.GetOrAdd(account, posted);
    }

    private async Task<BrokerAccountOpeningLots> RequireOpeningLotsAsync(TradeExecutedEvent fill, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fill.FinancialAccountId))
            throw new InvalidDataException($"Fill '{fill.FillId:D}' names no financial account, so its lots cannot be identified.");
        if (await OpeningLotsAsync(fill.FinancialAccountId, ct).ConfigureAwait(false) is not { } opening)
            throw new InvalidDataException(
                $"Account '{fill.FinancialAccountId}' has no opening lots; post its opening in the ledger, or declare its lots, before its fills can post.");
        if (fill.OccurredAt <= opening.AsOf)
            throw new InvalidDataException(
                $"Fill '{fill.FillId:D}' is at or before the account's lot declaration ({opening.AsOf:O}), which already includes it; book it manually if the ledger does not.");
        return opening;
    }

    private async Task RequireNoStatementTradesAsync(TradeExecutedEvent fill, string account, Guid securityId, CancellationToken ct)
    {
        if (LedgerStatementTradesSource is not null && await LedgerStatementTradesSource(account, securityId, ct).ConfigureAwait(false))
            throw Refuse(fill, "trades of this security in the account already post from accepted statements; review this one with its statement instead");
    }

    private async Task<BrokerFillLedgerScope> LedgerScopeAsync(
        TradeExecutedEvent fill, string account, SecurityDetailDto? security, CancellationToken ct)
    {
        if (security is not { Status: SecurityStatusDto.Active })
            throw Refuse(fill, "its security is not active in the Security Master");
        return await LedgerScopeSource!(account, ct).ConfigureAwait(false) with { SecurityVersion = security.Version };
    }

    private async Task<SecurityDetailDto> RequireSupportedAsync(TradeExecutedEvent fill, Guid securityId, CancellationToken ct)
    {
        if (fill.UsesFaceValuePercentageOfPar || fill.ContractMultiplier != 1m || fill.SettlesVariationMargin
            || fill.FilledQuantity <= 0m || fill.FillPrice <= 0m || fill.Side is not (OrderSide.Buy or OrderSide.Sell))
            throw Refuse(fill, "broker lots support positive long equity fills only");
        var security = await _securities.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (security is null || security.Currency != "USD"
            || SecurityAssetClassCatalog.ResolveLabel(security.AssetClass, out var descriptor) != SecurityAssetClassLabelResolution.Resolved
            || descriptor is not { SupportsEquityClassification: true })
            throw Refuse(fill, "broker lots support USD equities only");
        return security;
    }

    /// <summary>Refuses a waiting fill whose ticker has moved to another company since it was filled.</summary>
    private void RequireSameHolder(TradeExecutedEvent fill, Guid? holder, IReadOnlyDictionary<Guid, DateTimeOffset?> identities)
    {
        if (holder is null)
            throw Refuse(fill, $"the Security Master does not show which one security held the ticker {Ticker(fill.Symbol)} when it was filled");
        var known = _held.TryGetValue(fill.FillId, out var held) && held.SecurityId is { } heldId ? heldId : holder.Value;
        var other = identities.ContainsKey(holder.Value) ? known : holder.Value;
        if (!identities.ContainsKey(other))
            throw Refuse(fill, $"its ticker {Ticker(fill.Symbol)} belonged to security '{other:D}' when it was filled and now names another one; " +
                "book it manually and declare the account again as of a time after it");
    }

    private async Task<ResolvedBrokerFill> BuildAsync(
        TradeExecutedEvent fill, SecurityDetailDto security, IReadOnlyDictionary<Guid, DateTimeOffset?> identities,
        BrokerAccountOpeningLots opening, string fingerprint, CancellationToken ct)
    {
        var securityId = security.SecurityId;
        var account = opening.FinancialAccountId.Trim();
        var symbol = fill.Symbol.Trim();
        RequireOneIdentitySinceDeclaration(fill, account, securityId, identities, opening);
        var knownTickers = Tickers(security).Select(static ticker => ticker.Value).Append(Ticker(symbol)).ToHashSet(StringComparer.Ordinal);
        foreach (var other in identities.Keys.Where(id => id != securityId))
        {
            if (await _securities.GetByIdAsync(other, ct).ConfigureAwait(false) is { } known)
                knownTickers.UnionWith(Tickers(known).Select(static ticker => ticker.Value));
        }

        var heldAt = _held.IndexOf(fill.FillId);
        // A declaration that already covers the held fill no longer needs it resolved first. Fills at
        // the same instant go in the order they were held, so they never wait for each other.
        var earlier = _held.Values.Where((held, index) => held.FillId != fill.FillId
            && (held.OccurredAt < fill.OccurredAt || (held.OccurredAt == fill.OccurredAt && (heldAt < 0 || index < heldAt)))
            && held.OccurredAt > opening.AsOf
            && string.Equals(held.Account, account, StringComparison.OrdinalIgnoreCase));
        foreach (var held in earlier)
        {
            if (await MayBelongAsync(held, identities, knownTickers, ct).ConfigureAwait(false))
                throw Refuse(fill, $"earlier fill '{held.FillId:D}' in {held.Symbol} is still unresolved");
        }

        var declared = await DeclaredLotsAsync(fill, identities, knownTickers, opening, ct).ConfigureAwait(false);
        var position = CurrentPosition(account, symbol, securityId, opening, declared);
        if (position.LastSoldAt is { } soldAt && soldAt > fill.OccurredAt)
            throw Refuse(fill, $"a later sale at {soldAt:O} has already been given its lots");

        var tradeDate = ExchangeTradeDate.For(fill.OccurredAt, _calendar);
        var lots = await ApplySplitsAsync(reason => Refuse(fill, reason), fill.OccurredAt, securityId, identities.Keys, position, tradeDate, ct).ConfigureAwait(false);
        // Journal amounts are stored at this scale; a fractional-share value beyond it would not
        // read back equal to what was posted.
        var gross = decimal.Round(fill.FilledQuantity * fill.FillPrice, LedgerScale, MidpointRounding.AwayFromZero);
        if (gross <= 0m)
            throw Refuse(fill, "its value is below the ledger's precision");

        SecurityTradePosting? openingLeg = null, closingLeg = null;
        if (fill.Side == OrderSide.Buy)
        {
            openingLeg = new SecurityTradePosting(SecurityTradePostingKind.OpenLong, fill.FilledQuantity, gross);
            lots.Add(new BrokerLot(fill.OccurredAt, tradeDate, fill.FilledQuantity, gross));
        }
        else
        {
            (lots, var basis) = Relieve(fill, lots);
            closingLeg = new SecurityTradePosting(SecurityTradePostingKind.CloseLong, fill.FilledQuantity, gross, basis);
        }

        var evidence = new TradeFillAccountingEvidence(closingLeg, openingLeg, FinancialAccountId: fill.FinancialAccountId)
        {
            QuantityUnit = SecurityLotUnitKind.Shares,
            LotMultiplier = 1m
        };
        return new ResolvedBrokerFill(fill.FillId, fingerprint, account, securityId, evidence, position with
        {
            Lots = lots,
            LastFillAt = position.LastFillAt is { } last && last > fill.OccurredAt ? last : fill.OccurredAt,
            LastSoldAt = closingLeg is null ? position.LastSoldAt : fill.OccurredAt
        });
    }

    /// <summary>
    /// Whether a held fill may be one of this security's. Its recorded holder can be wrong when a
    /// ticker change was recorded late, so the current record of its own trade date counts as well.
    /// </summary>
    private async Task<bool> MayBelongAsync(
        HeldBrokerFill held, IReadOnlyDictionary<Guid, DateTimeOffset?> identities, HashSet<string> knownTickers, CancellationToken ct)
    {
        var ticker = Ticker(held.Symbol);
        if (held.SecurityId is { } recorded ? identities.ContainsKey(recorded) : knownTickers.Contains(ticker))
            return true;
        var holder = await TickerOwnerAsync(
            ticker, held.OccurredAt, ExchangeTradeDate.For(held.OccurredAt, _calendar), identities, ct).ConfigureAwait(false);
        return holder is { } known ? identities.ContainsKey(known) : knownTickers.Contains(ticker);
    }

    /// <summary>
    /// The lots declared for the security, whatever ticker it had then. A declared ticker that cannot
    /// be placed holds the fill when it may name this security, because its lots would be missed.
    /// </summary>
    private async Task<List<BrokerLot>> DeclaredLotsAsync(
        TradeExecutedEvent fill, IReadOnlyDictionary<Guid, DateTimeOffset?> identities, HashSet<string> knownTickers, BrokerAccountOpeningLots opening, CancellationToken ct)
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        var unplaced = new List<string>();
        var declaredOn = ExchangeTradeDate.CalendarDate(opening.AsOf);
        // The ticker this security gave up first after the declaration: it held it then, whoever has it now.
        var changes = await TickerChangesAsync(identities.Keys, declaredOn, ct).ConfigureAwait(false);
        var givenUp = changes.OrderBy(static change => change.On).Select(static change => change.From).FirstOrDefault();
        var givenUpUnnamed = changes.Count > 0 && givenUp is null;
        foreach (var ticker in opening.Lots.Where(static lot => lot.SecurityId is null).Select(static lot => Ticker(lot.Symbol)).Distinct(StringComparer.Ordinal))
        {
            var owner = await TickerOwnerAsync(ticker, opening.AsOf, declaredOn, fillIdentities: null, ct).ConfigureAwait(false);
            if (owner is { } id && identities.ContainsKey(id))
                owned.Add(ticker);
            else if (owner is null || ticker == givenUp || givenUpUnnamed)
                unplaced.Add(ticker);
        }

        if (unplaced.FirstOrDefault(ticker => owned.Count == 0 || knownTickers.Contains(ticker) || ticker == givenUp) is { } unknown)
            throw Refuse(fill, $"the Security Master does not show which one security held the declared ticker {unknown} at {opening.AsOf:O}, " +
                "so its lots may belong to this one; correct the Security Master, then declare the account again under current tickers, as of a time after its last fill, " +
                "after every ticker change, merge, retirement, split or similar event involved, and after those corrections");

        return opening.Lots
            .Where(lot => lot.SecurityId is { } id ? identities.ContainsKey(id) : owned.Contains(Ticker(lot.Symbol)))
            .OrderBy(static lot => lot.AcquiredAt)
            .Select(lot => new BrokerLot(lot.AcquiredAt, declaredOn, lot.Quantity, lot.CostBasis))
            .ToList();
    }

    /// <summary>
    /// The one security that held <paramref name="ticker"/> at an instant on an exchange date, or null
    /// when that is uncertain. <paramref name="fillIdentities"/> is what a fill's ticker resolves to now:
    /// a merged duplicate of it that alone carries the ticker still names it.
    /// </summary>
    private async Task<Guid?> TickerOwnerAsync(string ticker, DateTimeOffset asOf, DateOnly exchangeDate,
        IReadOnlyDictionary<Guid, DateTimeOffset?>? fillIdentities, CancellationToken ct)
    {
        // Ticker windows change at 00:00 UTC, some hours before the exchange date they belong to.
        var dayEnd = new DateTimeOffset(exchangeDate.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero).AddSeconds(-1);
        var tickersAt = asOf < dayEnd ? asOf : dayEnd;
        if (await OwnersAsync(ticker, tickersAt, tickersAt, asOf, ct).ConfigureAwait(false) is not var (owners, retired))
            return null;
        if (owners.Count == 0 && retired.Count > 0 && fillIdentities is not null && retired.All(fillIdentities.ContainsKey))
            return retired.First();
        DateOnly? enteredOn = null;
        if (owners.Count == 0)
        {
            // A ticker's recorded start is often when it was entered, not when it was assigned. With no
            // owner at the time, accept the only one ever on record if this was its first ticker. A
            // retired company counts: the ticker may have been its own until it was reused.
            if (await OwnersAsync(ticker, DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow, asOf, ct).ConfigureAwait(false) is not var (ever, retiredEver))
                return null;
            owners = ever;
            if (owners.Count != 1 || !retiredEver.IsSubsetOf(owners) || await _securities.GetByIdAsync(owners.Single(), ct).ConfigureAwait(false) is not { } security)
                return null;
            var first = Tickers(security).OrderBy(static known => known.From).ThenBy(known => known.Value != ticker).FirstOrDefault();
            if (first.Value != ticker || first.From <= tickersAt)
                return null;
            enteredOn = DateOnly.FromDateTime(first.From.UtcDateTime);
        }

        if (owners.Count != 1)
            return null;

        // A ticker change after that date that led to this ticker means another security held it then.
        var owner = owners.Single();
        var identities = await IdentitiesAsync(owner, ct).ConfigureAwait(false);
        var changes = await TickerChangesAsync(identities.Keys, exchangeDate, ct).ConfigureAwait(false);
        return changes.Any(change => change.On <= enteredOn || change.To == ticker) ? null : owner;
    }

    /// <summary>
    /// Securities that claim the ticker in the range, with merged ones counted as their survivor. A
    /// security retired by <paramref name="asOf"/> keeps its open ticker window but no longer held the
    /// ticker, so it is listed apart. One retired later did hold it, even if an active one claims it now.
    /// </summary>
    private async Task<(HashSet<Guid> Owners, HashSet<Guid> Retired)?> OwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, DateTimeOffset asOf, CancellationToken ct)
    {
        if (await _securities.FindTickerOwnersAsync(ticker, from, through, ct).ConfigureAwait(false) is not { } claims)
            return null;
        var (owners, retired) = (new HashSet<Guid>(), new HashSet<Guid>());
        foreach (var claim in claims)
        {
            var survivor = _redirects is null ? claim.SecurityId : await _redirects.ResolveSurvivorAsync(claim.SecurityId, ct).ConfigureAwait(false);
            if (!claim.IsActive && await _securities.GetByIdAsync(claim.SecurityId, ct).ConfigureAwait(false)
                    is { EffectiveTo: { } retiredAt } && retiredAt <= asOf)
                retired.Add(survivor);
            else
                owners.Add(survivor);
        }

        return (owners, retired);
    }

    /// <summary>The security, its survivor and every duplicate merged into it, with when each was merged.</summary>
    private async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> IdentitiesAsync(Guid securityId, CancellationToken ct)
    {
        var identities = new Dictionary<Guid, DateTimeOffset?>();
        if (_redirects is null)
        {
            identities.Add(securityId, null);
            return identities;
        }

        var survivor = await _redirects.ResolveSurvivorAsync(securityId, ct).ConfigureAwait(false);
        identities.Add(survivor, null);
        var pending = new Queue<Guid>([survivor]);
        while (pending.TryDequeue(out var current))
        {
            foreach (var merge in await _redirects.GetMergedIntoAsync(current, ct).ConfigureAwait(false))
            {
                if (identities.TryAdd(merge.RetiredSecurityId, merge.MergedAt))
                    pending.Enqueue(merge.RetiredSecurityId);
            }
        }

        return identities;
    }

    /// <summary>
    /// Holds a security that was merged after the declaration: its lots, fills and corporate actions
    /// may be recorded under either identity, and a new declaration settles them all.
    /// </summary>
    private void RequireOneIdentitySinceDeclaration(TradeExecutedEvent fill, string account, Guid securityId,
        IReadOnlyDictionary<Guid, DateTimeOffset?> identities, BrokerAccountOpeningLots opening)
    {
        foreach (var (other, mergedAt) in identities)
        {
            if (mergedAt > opening.AsOf)
                throw Refuse(fill, $"security '{other:D}' was merged as a duplicate at {mergedAt:O}; " +
                    "declare the account again as of a time after that and after its last fill");
            if (other != securityId && _positions.TryGetValue(Key(account, other), out var position) && position.LastFillAt >= opening.AsOf)
                throw Refuse(fill, $"earlier fills used the lots of merged security '{other:D}'; " +
                    $"declare the account again as of a time after {position.LastFillAt:O}");
        }
    }

    /// <summary>Ticker changes after a date. Providers record them as either a symbol or a name change.</summary>
    private async Task<List<(DateOnly On, string? From, string? To)>> TickerChangesAsync(
        IEnumerable<Guid> identities, DateOnly after, CancellationToken ct)
    {
        var changes = new List<(DateOnly On, string? From, string? To)>();
        foreach (var identity in identities)
        {
            foreach (var action in await _securities.GetEffectiveCorporateActionsAsync(identity, DateTimeOffset.UtcNow, ct).ConfigureAwait(false))
            {
                if (action.ExDate <= after || CorporateActionTerms.From(action) is not ReferenceChangeCorporateActionTerms terms)
                    continue;
                var from = Read(action, CorporateActionPayloads.SourceSymbol);
                var to = Read(action, CorporateActionPayloads.SuccessorSymbol);
                // A name change that states no new ticker, or the same one, leaves the ticker alone.
                if (terms.EventType == CorporateActionEventTypes.SymbolChange ? to is null || to != from
                    : terms.EventType == CorporateActionEventTypes.NameChange && to is not null && to != from)
                    changes.Add((action.ExDate, from, to));
            }
        }

        return changes;

        static string? Read(CorporateActionDto action, string key)
            => CorporateActionPayloads.ReadString(action.Payload, key) is { } value && !string.IsNullOrWhiteSpace(value) ? Ticker(value) : null;
    }

    private static string Ticker(string symbol) => SecurityIdentifierNormalizer.NormalizeValue(SecurityIdentifierKind.Ticker, symbol);

    private static IEnumerable<(string Value, DateTimeOffset From)> Tickers(SecurityDetailDto security)
        => security.Identifiers.Where(static identifier => identifier.Kind == SecurityIdentifierKind.Ticker)
            .Select(static identifier => (Ticker(identifier.Value), identifier.ValidFrom))
            .Concat(security.Aliases
                .Where(static alias => alias.IsEnabled && alias.AliasKind == nameof(SecurityIdentifierKind.Ticker))
                .Select(static alias => (Ticker(alias.AliasValue), alias.ValidFrom)));

    private BrokerLotPosition CurrentPosition(
        string account, string symbol, Guid securityId, BrokerAccountOpeningLots opening, List<BrokerLot> declared)
    {
        if (!_positions.TryGetValue(Key(account, securityId), out var position) || opening.AsOf > position.LastFillAt)
            return new BrokerLotPosition(opening.AsOf, declared, declared, null, null);
        if (position.DeclaredAsOf != opening.AsOf || !position.DeclaredLots.SequenceEqual(declared))
            throw new InvalidDataException(
                $"The lot declaration for {symbol} in account '{account}' changed after fills used it, or the Security Master now assigns its tickers differently. " +
                $"To correct the lots, declare the account again as of a time after {position.LastFillAt:O}.");
        return position;
    }

    private async Task<List<BrokerLot>> ApplySplitsAsync(
        Func<string, Exception> refuse, DateTimeOffset asOf, Guid securityId, IEnumerable<Guid> identities, BrokerLotPosition position, DateOnly tradeDate, CancellationToken ct)
    {
        var lots = position.Lots.ToList();
        if (lots.Count == 0)
            return lots;
        if (lots.Any(lot => lot.QuantityAsOf > tradeDate && lot.AcquiredAt <= asOf))
            throw refuse("its lots were already restated for a later split");

        // Which record of a merged security is complete is unknown, so its actions are never combined.
        foreach (var other in identities.Where(id => id != securityId))
        {
            var recorded = await _securities.GetEffectiveCorporateActionsAsync(other, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            if (recorded.FirstOrDefault(action => action.ExDate > ExchangeTradeDate.CalendarDate(position.DeclaredAsOf)
                    && action.ExDate <= tradeDate && !CorporateActionTerms.LeavesLotsUnchanged(action)) is { } split)
                throw refuse($"{split.EventType} on {split.ExDate:yyyy-MM-dd} is recorded on merged security '{other:D}'; declare the account again after that date");
        }

        var actions = await _securities.GetEffectiveCorporateActionsAsync(securityId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        foreach (var action in actions.Where(action => action.ExDate <= tradeDate).OrderBy(static action => action.ExDate))
        {
            var affected = Enumerable.Range(0, lots.Count).Where(index => lots[index].QuantityAsOf < action.ExDate).ToArray();
            if (affected.Length == 0 || CorporateActionTerms.LeavesLotsUnchanged(action))
                continue;
            if (CorporateActionTerms.From(action) is not SplitCorporateActionTerms { Ratio: > 0m } split)
                throw refuse($"{action.EventType} on {action.ExDate:yyyy-MM-dd} may have changed its lots; declare the account again after that date");
            if (position.LastSoldAt is { } soldAt && ExchangeTradeDate.For(soldAt, _calendar) >= action.ExDate)
                throw refuse($"the {action.ExDate:yyyy-MM-dd} split was learned after a later sale was given its lots");

            var before = affected.Sum(index => lots[index].Quantity);
            var after = decimal.Round(before * split.Ratio.Value, ShareScale, MidpointRounding.AwayFromZero);
            if (decimal.Truncate(before) == before && decimal.Truncate(after) != after)
                throw refuse($"the {action.ExDate:yyyy-MM-dd} split leaves a fraction the broker may have paid in cash; declare the account again after that date");
            var remaining = after;
            foreach (var index in affected)
            {
                var quantity = index == affected[^1]
                    ? remaining
                    : decimal.Round(lots[index].Quantity * split.Ratio.Value, ShareScale, MidpointRounding.AwayFromZero);
                if (quantity <= 0m)
                    throw refuse($"the {action.ExDate:yyyy-MM-dd} split leaves a lot with no shares");
                remaining -= quantity;
                lots[index] = lots[index] with { Quantity = quantity, QuantityAsOf = action.ExDate };
            }
        }

        return lots;
    }

    private static (List<BrokerLot> Remaining, decimal Basis) Relieve(TradeExecutedEvent fill, List<BrokerLot> lots)
    {
        // Lots are identified by position so two identical purchases stay distinct.
        var ordered = LotReliefOrdering.ByOpeningTime(
            Enumerable.Range(0, lots.Count).Where(index => lots[index].AcquiredAt <= fill.OccurredAt),
            LotReliefOrder.Fifo, index => lots[index].AcquiredAt, index => lots[index].CostBasis / lots[index].Quantity);
        var consumed = LotConsumption.Consume(ordered, fill.FilledQuantity, index => lots[index].Quantity);
        if (!consumed.FullyConsumed)
            throw Refuse(fill, $"it sells {Text(consumed.Shortfall)} more shares than the known lots hold; short sales and undeclared holdings are not supported");

        var remaining = lots.ToList();
        var basis = 0m;
        foreach (var slice in LotBasisRelief.Allocate(consumed.Slices, index => lots[index].Quantity, index => lots[index].CostBasis))
        {
            // The part left on the lot absorbs the rounding, so total cost is conserved.
            var relieved = slice.ClosesLot ? slice.CostBasis : decimal.Round(slice.CostBasis, LedgerScale, MidpointRounding.AwayFromZero);
            basis += relieved;
            var lot = lots[slice.Lot];
            remaining[slice.Lot] = lot with { Quantity = lot.Quantity - slice.Quantity, CostBasis = lot.CostBasis - relieved };
        }

        remaining.RemoveAll(static lot => lot.Quantity == 0m);
        return (remaining, basis);
    }

    private async Task HoldLockedAsync(TradeExecutedEvent fill, Guid? securityId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fill.FinancialAccountId)
            || (_held.TryGetValue(fill.FillId, out var existing) && (securityId is null || existing.SecurityId is not null)))
            return;
        var held = new HeldBrokerFill(fill.FillId, fill.FinancialAccountId.Trim(), fill.Symbol.Trim(), fill.OccurredAt, securityId);
        await AppendAsync(JsonSerializer.Serialize(held, BrokerFillLotJsonContext.Default.HeldBrokerFill), HeldRecordType, ct)
            .ConfigureAwait(false);
        // Learning the security of a fill that is already held keeps its place in the order. Once
        // known it never changes, whatever the ticker names later.
        _held[held.FillId] = held;
    }

    private async Task AppendAsync(string payload, string recordType, CancellationToken ct)
    {
        try
        {
            await _wal.AppendAsync(payload, recordType, ct).ConfigureAwait(false);
        }
        catch
        {
            // Whether the record reached disk is unknown, so rebuild from disk before the next answer.
            _loaded = false;
            throw;
        }
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
            return;
        _resolved.Clear();
        _held.Clear();
        _positions.Clear();
        _history.Clear();
        if (!_walInitialized)
        {
            await _wal.InitializeAsync(ct).ConfigureAwait(false);
            _walInitialized = true;
        }

        await foreach (var record in _wal.GetUncommittedRecordsAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var json = record.DeserializePayload<string>() ?? throw new InvalidDataException("The record is empty.");
                if (record.RecordType == ResolvedRecordType)
                    Apply(JsonSerializer.Deserialize(json, BrokerFillLotJsonContext.Default.ResolvedBrokerFill)
                        ?? throw new InvalidDataException("The record is empty."));
                else if (record.RecordType == HeldRecordType)
                {
                    var held = JsonSerializer.Deserialize(json, BrokerFillLotJsonContext.Default.HeldBrokerFill)
                        ?? throw new InvalidDataException("The record is empty.");
                    _held[held.FillId] = held;
                }
                else if (record.RecordType == ScopedRecordType)
                    Apply(JsonSerializer.Deserialize(json, BrokerFillLotJsonContext.Default.ScopedBrokerFill)
                        ?? throw new InvalidDataException("The record is empty."));
                else
                    throw new InvalidDataException($"Unknown record type '{record.RecordType}'.");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new InvalidDataException($"Broker lot record {record.Sequence} is unreadable: {ex.Message}", ex);
            }
        }

        _loaded = true;
    }

    private void Apply(ResolvedBrokerFill resolved)
    {
        if (!_resolved.TryAdd(resolved.FillId, resolved))
            throw new InvalidDataException($"Fill '{resolved.FillId:D}' was given lots twice.");
        _held.Remove(resolved.FillId);
        _history.Add(resolved);
        _positions[Key(resolved.Account, resolved.SecurityId)] = resolved.PositionAfter;
    }

    private ResolvedBrokerFill Apply(ScopedBrokerFill scoped)
    {
        if (!_resolved.TryGetValue(scoped.FillId, out var resolved) || resolved.LedgerScope is not null)
            throw new InvalidDataException($"Fill '{scoped.FillId:D}' was given a ledger scope twice or before its lots.");
        return _resolved[scoped.FillId] = resolved with { LedgerScope = scoped.LedgerScope };
    }

    private static (string, Guid) Key(string account, Guid securityId) => (account.ToUpperInvariant(), securityId);

    private static TradeExecutedEvent WithEvidence(TradeExecutedEvent fill, ResolvedBrokerFill resolved)
        => fill with
        {
            AccountingEvidence = resolved.Evidence,
            RealizedPnl = resolved.Evidence.RealizedPnl,
            LedgerScope = resolved.LedgerScope
        };

    private static InvalidDataException Refuse(TradeExecutedEvent fill, string reason)
        => new($"Fill '{fill.FillId:D}' has no authoritative lot accounting evidence and remains pending: {reason}.");

    private static string Fingerprint(TradeExecutedEvent fill) => Sha256Digest.ComputeUtf8(string.Join('|',
        fill.FillId.ToString("D"), fill.FinancialAccountId?.Trim().ToUpperInvariant(), fill.Symbol.Trim().ToUpperInvariant(),
        fill.Side, Text(fill.FilledQuantity), Text(fill.FillPrice), fill.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));

    private static string Text(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
}

/// <param name="AcquiredAt">When the lot was bought; relief takes the oldest first.</param>
/// <param name="QuantityAsOf">Date whose share count <paramref name="Quantity"/> is stated in; later splits still apply.</param>
/// <param name="CostBasis">Total remaining cost.</param>
internal sealed record BrokerLot(DateTimeOffset AcquiredAt, DateOnly QuantityAsOf, decimal Quantity, decimal CostBasis);

internal sealed record BrokerLotPosition(
    DateTimeOffset DeclaredAsOf,
    IReadOnlyList<BrokerLot> DeclaredLots,
    IReadOnlyList<BrokerLot> Lots,
    DateTimeOffset? LastFillAt,
    DateTimeOffset? LastSoldAt);

internal sealed record ResolvedBrokerFill(
    Guid FillId,
    string Fingerprint,
    string Account,
    Guid SecurityId,
    TradeFillAccountingEvidence Evidence,
    BrokerLotPosition PositionAfter)
{
    /// <summary>Absent for a ledger without books, and on fills resolved before it was recorded.</summary>
    public BrokerFillLedgerScope? LedgerScope { get; init; }
}

/// <summary>Adds the ledger scope to a fill whose lots were retained without one.</summary>
internal sealed record ScopedBrokerFill(Guid FillId, BrokerFillLedgerScope LedgerScope);

/// <param name="SecurityId">Absent when the ticker had not resolved, and in records written before it was retained.</param>
internal sealed record HeldBrokerFill(Guid FillId, string Account, string Symbol, DateTimeOffset OccurredAt, Guid? SecurityId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ResolvedBrokerFill))]
[JsonSerializable(typeof(HeldBrokerFill))]
[JsonSerializable(typeof(ScopedBrokerFill))]
internal sealed partial class BrokerFillLotJsonContext : JsonSerializerContext
{
}
