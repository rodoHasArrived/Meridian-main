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
    /// account and symbol wait for it instead of relieving the wrong lots.
    /// </summary>
    Task HoldAsync(TradeExecutedEvent fill, CancellationToken ct = default);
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
/// corporate actions other than splits that may have changed quantity or basis.
/// </para>
/// </remarks>
public sealed class BrokerFillLotBook : ITradeFillLotEvidenceSource, IAsyncDisposable
{
    /// <summary>Decimal places the ledger stores for a journal amount.</summary>
    internal const int LedgerScale = 10;

    private const int ShareScale = 9;
    private const string ResolvedRecordType = "BrokerFillLotsResolvedV1";
    private const string HeldRecordType = "BrokerFillLotsHeldV1";

    private readonly IReadOnlyDictionary<string, BrokerAccountOpeningLots> _accounts;
    private readonly ISecurityMasterQueryService _securities;
    private readonly IOperationalTradingCalendar? _calendar;
    private readonly WriteAheadLog _wal;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, ResolvedBrokerFill> _resolved = [];
    private readonly Dictionary<Guid, HeldBrokerFill> _held = [];
    private readonly Dictionary<(string Account, Guid SecurityId), BrokerLotPosition> _positions = [];
    private bool _walInitialized;
    private bool _loaded;

    public BrokerFillLotBook(
        string directory,
        BrokerFillLotOptions options,
        ISecurityMasterQueryService securities,
        IOperationalTradingCalendar? calendar = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(options);
        _accounts = options.Validate();
        _securities = securities ?? throw new ArgumentNullException(nameof(securities));
        _calendar = calendar;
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
                if (retained.Fingerprint != fingerprint || retained.SecurityId != securityId)
                    throw new InvalidDataException($"Fill '{fill.FillId:D}' was already given lots with different economic content.");
                return WithEvidence(fill, retained.Evidence);
            }

            var opening = RequireDeclaredAccount(fill);
            ResolvedBrokerFill resolved;
            try
            {
                resolved = await BuildAsync(fill, securityId, opening, fingerprint, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed lookup holds the fill too: a later sale must not take its lots meanwhile.
                await HoldLockedAsync(fill, ct).ConfigureAwait(false);
                throw;
            }

            await AppendAsync(JsonSerializer.Serialize(resolved, BrokerFillLotJsonContext.Default.ResolvedBrokerFill),
                ResolvedRecordType, ct).ConfigureAwait(false);
            Apply(resolved);
            return WithEvidence(fill, resolved.Evidence);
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
                await HoldLockedAsync(fill, ct).ConfigureAwait(false);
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

    private BrokerAccountOpeningLots RequireDeclaredAccount(TradeExecutedEvent fill)
    {
        if (string.IsNullOrWhiteSpace(fill.FinancialAccountId))
            throw new InvalidDataException($"Fill '{fill.FillId:D}' names no financial account, so its lots cannot be identified.");
        if (!_accounts.TryGetValue(fill.FinancialAccountId.Trim(), out var opening))
            throw new InvalidDataException(
                $"Account '{fill.FinancialAccountId}' has no broker lot declaration; declare its opening lots before its fills can post.");
        if (fill.OccurredAt <= opening.AsOf)
            throw new InvalidDataException(
                $"Fill '{fill.FillId:D}' is at or before the account's lot declaration ({opening.AsOf:O}), which already includes it; book it manually if the ledger does not.");
        return opening;
    }

    private async Task<ResolvedBrokerFill> BuildAsync(
        TradeExecutedEvent fill, Guid securityId, BrokerAccountOpeningLots opening, string fingerprint, CancellationToken ct)
    {
        if (fill.UsesFaceValuePercentageOfPar || fill.ContractMultiplier != 1m || fill.SettlesVariationMargin
            || fill.FilledQuantity <= 0m || fill.FillPrice <= 0m || fill.Side is not (OrderSide.Buy or OrderSide.Sell))
            throw Refuse(fill, "broker lots support positive long equity fills only");
        var security = await _securities.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (security is null || security.Currency != "USD"
            || SecurityAssetClassCatalog.ResolveLabel(security.AssetClass, out var descriptor) != SecurityAssetClassLabelResolution.Resolved
            || descriptor is not { SupportsEquityClassification: true })
            throw Refuse(fill, "broker lots support USD equities only");

        var account = opening.FinancialAccountId.Trim();
        var symbol = fill.Symbol.Trim();
        // A declaration that already covers the held fill no longer needs it resolved first.
        var blocker = _held.Values.FirstOrDefault(held => held.FillId != fill.FillId
            && held.OccurredAt <= fill.OccurredAt && held.OccurredAt > opening.AsOf
            && string.Equals(held.Account, account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(held.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
        if (blocker is not null)
            throw Refuse(fill, $"earlier fill '{blocker.FillId:D}' in {symbol} is still unresolved");

        var position = CurrentPosition(account, symbol, securityId, opening);
        if (position.LastSoldAt is { } soldAt && soldAt > fill.OccurredAt)
            throw Refuse(fill, $"a later sale at {soldAt:O} has already been given its lots");

        var tradeDate = ExchangeTradeDate.For(fill.OccurredAt, _calendar);
        var lots = await ApplySplitsAsync(fill, securityId, position, tradeDate, ct).ConfigureAwait(false);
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

    private BrokerLotPosition CurrentPosition(
        string account, string symbol, Guid securityId, BrokerAccountOpeningLots opening)
    {
        var declaredOn = ExchangeTradeDate.CalendarDate(opening.AsOf);
        var declared = opening.Lots
            .Where(lot => string.Equals(lot.Symbol.Trim(), symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static lot => lot.AcquiredAt)
            .Select(lot => new BrokerLot(lot.AcquiredAt, declaredOn, lot.Quantity, lot.CostBasis))
            .ToList();
        if (!_positions.TryGetValue(Key(account, securityId), out var position) || opening.AsOf > position.LastFillAt)
            return new BrokerLotPosition(opening.AsOf, declared, declared, null, null);
        if (position.DeclaredAsOf != opening.AsOf || !position.DeclaredLots.SequenceEqual(declared))
            throw new InvalidDataException(
                $"The lot declaration for {symbol} in account '{account}' changed after fills used it. " +
                $"To correct the lots, declare the account again as of a time after {position.LastFillAt:O}.");
        return position;
    }

    private async Task<List<BrokerLot>> ApplySplitsAsync(
        TradeExecutedEvent fill, Guid securityId, BrokerLotPosition position, DateOnly tradeDate, CancellationToken ct)
    {
        var lots = position.Lots.ToList();
        if (lots.Count == 0)
            return lots;
        if (lots.Any(lot => lot.QuantityAsOf > tradeDate && lot.AcquiredAt <= fill.OccurredAt))
            throw Refuse(fill, "its lots were already restated for a later split");

        var actions = await _securities.GetEffectiveCorporateActionsAsync(securityId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        foreach (var action in actions.Where(action => action.ExDate <= tradeDate).OrderBy(static action => action.ExDate))
        {
            var affected = Enumerable.Range(0, lots.Count).Where(index => lots[index].QuantityAsOf < action.ExDate).ToArray();
            if (affected.Length == 0 || LeavesLotsUnchanged(action))
                continue;
            if (CorporateActionTerms.From(action) is not SplitCorporateActionTerms { Ratio: > 0m } split)
                throw Refuse(fill, $"{action.EventType} on {action.ExDate:yyyy-MM-dd} may have changed its lots; declare the account again after that date");
            if (position.LastSoldAt is { } soldAt && ExchangeTradeDate.For(soldAt, _calendar) >= action.ExDate)
                throw Refuse(fill, $"the {action.ExDate:yyyy-MM-dd} split was learned after a later sale was given its lots");

            var before = affected.Sum(index => lots[index].Quantity);
            var after = decimal.Round(before * split.Ratio.Value, ShareScale, MidpointRounding.AwayFromZero);
            if (decimal.Truncate(before) == before && decimal.Truncate(after) != after)
                throw Refuse(fill, $"the {action.ExDate:yyyy-MM-dd} split leaves a fraction the broker may have paid in cash; declare the account again after that date");
            var remaining = after;
            foreach (var index in affected)
            {
                var quantity = index == affected[^1]
                    ? remaining
                    : decimal.Round(lots[index].Quantity * split.Ratio.Value, ShareScale, MidpointRounding.AwayFromZero);
                if (quantity <= 0m)
                    throw Refuse(fill, $"the {action.ExDate:yyyy-MM-dd} split leaves a lot with no shares");
                remaining -= quantity;
                lots[index] = lots[index] with { Quantity = quantity, QuantityAsOf = action.ExDate };
            }
        }

        return lots;
    }

    private static bool LeavesLotsUnchanged(CorporateActionDto action) => CorporateActionTerms.From(action) switch
    {
        CashDistributionCorporateActionTerms cash => cash.Component == SecurityIncomeComponent.Income,
        ReferenceChangeCorporateActionTerms change => change.EventType
            is CorporateActionEventTypes.SymbolChange or CorporateActionEventTypes.NameChange,
        { EventType: CorporateActionEventTypes.CapitalGainsDistribution or CorporateActionEventTypes.ConsentSolicitation } => true,
        _ => false
    };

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

    private async Task HoldLockedAsync(TradeExecutedEvent fill, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fill.FinancialAccountId) || _held.ContainsKey(fill.FillId))
            return;
        var held = new HeldBrokerFill(fill.FillId, fill.FinancialAccountId.Trim(), fill.Symbol.Trim(), fill.OccurredAt);
        await AppendAsync(JsonSerializer.Serialize(held, BrokerFillLotJsonContext.Default.HeldBrokerFill), HeldRecordType, ct)
            .ConfigureAwait(false);
        _held.Add(held.FillId, held);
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
        _positions[Key(resolved.Account, resolved.SecurityId)] = resolved.PositionAfter;
    }

    private static (string, Guid) Key(string account, Guid securityId) => (account.ToUpperInvariant(), securityId);

    private static TradeExecutedEvent WithEvidence(TradeExecutedEvent fill, TradeFillAccountingEvidence evidence)
        => fill with { AccountingEvidence = evidence, RealizedPnl = evidence.RealizedPnl };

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
    BrokerLotPosition PositionAfter);

internal sealed record HeldBrokerFill(Guid FillId, string Account, string Symbol, DateTimeOffset OccurredAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ResolvedBrokerFill))]
[JsonSerializable(typeof(HeldBrokerFill))]
internal sealed partial class BrokerFillLotJsonContext : JsonSerializerContext
{
}
