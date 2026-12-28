using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Strategies.Live;

/// <summary>
/// The double-entry journal of one live or paper run: its opening capital, then one entry per
/// execution fill, posted by the same projector and FIFO lot relief as backtests and the paper book.
/// </summary>
/// <remarks>
/// <para>Each entry's identity comes from the run, the fill and the posting purpose, so posting a
/// fill again is a no-op, before or after a restart. The same fill with different economics is
/// refused. A fill is a single entry, so a crash can never leave half of it booked.</para>
/// <para>With a journal store, entries are appended to the run's hash-chained log (scope: the run
/// id) by <see cref="FlushAsync"/>, and reopening rebuilds the ledger and open lots from it. The
/// journal is evidence about the run; it grants no authority over a governed accounting book.</para>
/// <para>Costs follow <see cref="LiveRunBook"/>: a fill charges its reported commission. Not
/// thread-safe; the session's event loop owns it.</para>
/// </remarks>
internal sealed class LiveRunJournal : IAsyncDisposable
{
    private const string OpeningActivity = "opening_capital";
    private const string FillActivity = "fill";
    private const string FillHashTag = "strategyRun.fillHash";
    private const string SequenceTag = "strategyRun.sequence";

    // Coverage gaps are kept on the entries, so a later activation still reports them.
    private const string StartsAtRecoveryTag = "strategyRun.startsAtRecovery";
    private const string VariationMarginAtNotionalTag = "strategyRun.variationMarginAtNotional";
    private const string ValueFactorTag = "strategyRun.valueFactor";
    private const string NotionalTag = "strategyRun.notional";
    // The commission as reported: absent when the report stated none, and negative for a rebate.
    private const string CommissionTag = "strategyRun.commission";
    private const string OmittedCostsTag = "strategyRun.omittedFeesOrSlippage";

    private readonly string _runId;
    private readonly string _strategyId;
    private readonly string _accountId;
    private readonly bool _recovered;
    private readonly bool _openedEmpty;
    private bool _startsAtRecovery;
    private readonly ILedgerJournalLog? _log;
    private readonly LedgerPolicy _policy;
    private readonly StrategyRunBudgetTracker? _budget;
    private readonly Queue<JournalEntry> _pending = new();
    private readonly Dictionary<Guid, string> _fillHashes = [];
    private readonly Dictionary<string, OpenPosition> _positions = new(StringComparer.OrdinalIgnoreCase);
    private int _untrackedFills;
    private bool _bookedVariationMarginAtNotional;
    private bool _omittedFeesOrSlippage;

    private LiveRunJournal(string runId, string strategyId, string accountId, bool recovered,
        ILedgerJournalLog? log, LedgerPolicy policy, Meridian.Ledger.Ledger ledger, StrategyRunBudgetTracker? budget)
    {
        _runId = runId;
        _strategyId = strategyId;
        _accountId = accountId;
        _recovered = recovered;
        _openedEmpty = ledger.JournalEntryCount == 0;
        _startsAtRecovery = recovered && _openedEmpty;
        _log = log;
        _policy = policy;
        _budget = budget;
        Ledger = ledger;
        // The ledger lists entries by execution time. Lots were relieved in posting order, which
        // differs when the broker reports executions out of order.
        foreach (var entry in ledger.Journal.OrderBy(ReadSequence))
            Restore(entry);

        if (_startsAtRecovery)
            _budget?.MarkIncomplete("the run traded before its fills were recorded.");
        _budget?.MarkRead();
    }

    /// <summary>Every entry posted so far, including entries retained by earlier activations.</summary>
    public Meridian.Ledger.Ledger Ledger { get; }

    /// <summary>The run's metrics cover every activation in this journal, not only the latest.</summary>
    public bool MetricsCoverWholeRun { get; set; }

    /// <summary>What the journal cannot vouch for, or disagrees with the run's metrics about.</summary>
    public IReadOnlyList<string> CoverageWarnings
    {
        get
        {
            var warnings = new List<string>();
            if (_startsAtRecovery)
                warnings.Add("The run journal starts at a recovery: fills and holdings from before it are not included.");
            if (MetricsCoverWholeRun)
                warnings.Add(LiveRunCoverage.ContinuedBookWarning);
            else if (_recovered && !_openedEmpty)
                warnings.Add("The run journal continues across activations, but the metrics start at the latest one; fills executed while the host was down are journaled only if the broker redelivered them.");
            if (_untrackedFills > 0)
                warnings.Add($"The run journal includes {_untrackedFills.ToString(CultureInfo.InvariantCulture)} fill(s) of orders this activation was not tracking; the metrics do not.");
            if (_bookedVariationMarginAtNotional)
                warnings.Add("The run journal books variation-margin fills at full notional value, as the run's own book does; daily settlements are not included.");
            if (_omittedFeesOrSlippage)
                warnings.Add("Fees and slippage reported apart from commission are in neither the run journal nor the run's metrics.");
            return warnings;
        }
    }

    public static async Task<LiveRunJournal> OpenAsync(
        ILedgerJournalLogFactory? journals, string runId, string strategyId, string accountId,
        bool recovered, StrategyRunBudgetTracker? budget = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var policy = LedgerPolicy.Trading();
        if (journals is null)
            return new LiveRunJournal(runId, strategyId, accountId, recovered, null, policy, new Meridian.Ledger.Ledger(policy), budget);

        var log = journals.Open(runId, policy);
        try
        {
            var ledger = await log.LoadLedgerAsync(ct).ConfigureAwait(false);
            return new LiveRunJournal(runId, strategyId, accountId, recovered, log, policy, ledger, budget);
        }
        catch
        {
            await log.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The signed quantity of each symbol the retained journal of <paramref name="runId"/> leaves
    /// open (negative when short). Empty when it is flat; null when the journal cannot say, because
    /// there is none or it starts after the run was already active. Read-only.
    /// </summary>
    /// <param name="bookedByOrder">When given, receives the filled quantity booked for each client order id.</param>
    /// <exception cref="InvalidDataException">The journal fails verification or has no usable position evidence.</exception>
    public static async Task<IReadOnlyDictionary<string, decimal>?> ReadOpenQuantitiesAsync(
        ILedgerJournalLogFactory journals, string runId, CancellationToken ct = default, IDictionary<string, decimal>? bookedByOrder = null)
    {
        ArgumentNullException.ThrowIfNull(journals);
        var open = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (await journals.LoadAsync(runId, ct).ConfigureAwait(false) is not { Journal.Count: > 0 } ledger
            || ledger.Journal.Any(static entry => entry.Metadata.Tags?.ContainsKey(StartsAtRecoveryTag) == true))
            return null;

        foreach (var entry in ledger.Journal)
        {
            if (entry.Metadata.ActivityType == OpeningActivity)
                continue;
            if (entry.Metadata.Symbol is not { } symbol)
                throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{runId}' is not a run posting.");
            if (!SecurityTradePositionEvidence.TryRead(entry, out var effect, out var failure, LedgerPolicy.Trading().Chart))
                throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{runId}' has no usable position evidence: {failure}");
            var change = effect!.LongQuantityChange - effect.ShortQuantityChange;
            open[symbol] = open.GetValueOrDefault(symbol) + change;
            if (bookedByOrder is not null && entry.Metadata.Tags?.GetValueOrDefault("orderId") is { Length: > 0 } orderId)
                bookedByOrder[orderId] = (bookedByOrder.TryGetValue(orderId, out var booked) ? booked : 0m) + Math.Abs(change);
        }

        foreach (var symbol in open.Where(static pair => pair.Value == 0m).Select(static pair => pair.Key).ToArray())
            open.Remove(symbol);
        return open;
    }

    /// <summary>Posts the run's starting capital, unless the journal already holds entries.</summary>
    public void PostOpeningCapital(decimal amount, DateTimeOffset timestamp)
    {
        if (amount <= 0m || Ledger.JournalEntryCount != 0)
            return;

        (LedgerAccount, decimal, decimal)[] lines =
        [
            (_policy.Chart.Resolve(LedgerAccountRole.Cash, _accountId), amount, 0m),
            (_policy.Chart.Resolve(LedgerAccountRole.Capital, _accountId), 0m, amount)
        ];
        Post(BuildEntry(OpeningActivity, OpeningActivity, timestamp, "Initial capital – strategy run", lines, Metadata(OpeningActivity, OpeningActivity)));
    }

    /// <summary>Posts one execution fill. Returns false when this fill is already in the journal.</summary>
    /// <param name="valueFactor">Money per unit of quantity per unit of price; see <see cref="LiveRunBook.ApplyFill"/>.</param>
    /// <param name="untracked">The fill belongs to an order this activation is not tracking.</param>
    /// <exception cref="InvalidDataException">The fill id is already posted with different economics.</exception>
    public bool PostFill(Guid fillId, Guid? orderId, ExecutionSdk.ExecutionReport report, decimal valueFactor, bool untracked = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (fillId == Guid.Empty)
            throw new ArgumentException("A journaled fill requires an identity.", nameof(fillId));
        if (report.FilledQuantity <= 0m || report.FillPrice is not { } price || price <= 0m || valueFactor <= 0m)
            throw new ArgumentException("A journaled fill requires a positive quantity, price and value factor.", nameof(report));
        if (report.Side is not (ExecutionSdk.OrderSide.Buy or ExecutionSdk.OrderSide.Sell))
            throw new ArgumentException("A journaled fill must buy or sell.", nameof(report));

        var commission = Math.Abs(report.Commission ?? 0m);
        var fillHash = HashFill(report, price, valueFactor, commission);
        if (_fillHashes.TryGetValue(fillId, out var posted))
        {
            if (!string.Equals(posted, fillHash, StringComparison.Ordinal))
                throw new InvalidDataException($"Fill '{fillId:D}' is already in the journal of run '{_runId}' with different economics.");
            return false;
        }

        var symbol = report.Symbol.Trim();
        var position = _positions.GetValueOrDefault(symbol)
            ?? new OpenPosition(LedgerSecurityKey.From(report.SecurityId, symbol));
        var execution = report.Side == ExecutionSdk.OrderSide.Buy ? report.FilledQuantity : -report.FilledQuantity;
        var allocation = TradeAccounting.AllocateFill(position.SignedQuantity, execution, commission, CommissionAllocation.ClosingLegFirst);

        // Everything is computed before anything changes, so a refused fill leaves no partial state.
        var postings = new List<SecurityTradePosting>(2);
        var relief = position.PlanRelief(allocation.ClosingQuantity);
        if (allocation.ClosingQuantity > 0m)
        {
            postings.Add(new SecurityTradePosting(
                allocation.CloseLong > 0m ? SecurityTradePostingKind.CloseLong : SecurityTradePostingKind.CoverShort,
                allocation.ClosingQuantity, allocation.ClosingQuantity * price * valueFactor, relief.Sum(static slice => slice.Basis)));
        }
        var opening = Math.Abs(allocation.SignedOpening);
        if (opening > 0m)
        {
            postings.Add(new SecurityTradePosting(
                allocation.OpenLong > 0m ? SecurityTradePostingKind.OpenLong : SecurityTradePostingKind.OpenShort,
                opening, opening * price * valueFactor));
        }

        var lines = new List<(LedgerAccount Account, decimal Debit, decimal Credit)>();
        var activities = new List<(string, LedgerCashFlowCategory?)>();
        foreach (var posting in postings)
        {
            var legLines = SecurityTradePostingProjector.Project(posting, position.Key, _accountId, _policy.Chart);
            lines.AddRange(legLines);
            activities.AddRange(Enumerable.Repeat((posting.Kind.ToString(), (LedgerCashFlowCategory?)LedgerCashFlowCategory.Investing), legLines.Count));
        }
        var commissionLines = SecurityTradePostingProjector.Commission(commission, _accountId, _policy.Chart);
        lines.AddRange(commissionLines);
        activities.AddRange(Enumerable.Repeat(("Commission", (LedgerCashFlowCategory?)null), commissionLines.Count));

        var multiplier = report.LotMultiplier ?? 1m;
        var unit = report.LotUnitKind ?? (report.UsesFaceValuePercentageOfPar ? SecurityLotUnitKind.FaceValue
            : report.OptionContract is not null || multiplier != 1m ? SecurityLotUnitKind.Contracts
            : SecurityLotUnitKind.Shares);
        var tags = new Dictionary<string, string>
        {
            [FillHashTag] = fillHash,
            [ValueFactorTag] = valueFactor.ToString("G29", CultureInfo.InvariantCulture),
            [NotionalTag] = (report.FilledQuantity * price * valueFactor).ToString("G29", CultureInfo.InvariantCulture),
            ["orderId"] = report.ClientOrderId ?? report.OrderId
        };
        if (report.Commission is { } reported)
            tags[CommissionTag] = reported.ToString("G29", CultureInfo.InvariantCulture);
        if (report.BookedVariationMargin == true)
            tags[VariationMarginAtNotionalTag] = "true";
        if (report.Fees is > 0m || report.SlippageCost is > 0m)
            tags[OmittedCostsTag] = "true";
        var metadata = Metadata(FillActivity, fillId.ToString("D"), tags) with
        {
            Symbol = symbol,
            SecurityId = position.Key.SecurityId,
            OrderId = orderId,
            FillId = fillId
        };
        var entry = LedgerCashFlowAttribution.WithActivities(
            BuildEntry(FillActivity, fillId.ToString("D"), report.Timestamp,
                string.Create(CultureInfo.InvariantCulture, $"{report.Side} {report.FilledQuantity} {symbol} @ {price}"),
                lines, SecurityTradePositionEvidence.WithPostings(metadata, postings, unit, multiplier)),
            activities);

        Post(entry);
        _fillHashes.Add(fillId, fillHash);
        position.Relieve(relief);
        if (opening > 0m)
            position.Open(allocation.SignedOpening, opening * price * valueFactor, report.Timestamp);
        SetPosition(symbol, position);
        ApplyToBudget(entry, symbol, execution);
        if (untracked)
            _untrackedFills++;
        ReadCoverage(entry);
        return true;
    }

    /// <summary>
    /// The capital and the fills the journal retains, in posting order, or null and the reason they
    /// cannot stand for the whole run.
    /// </summary>
    public (LiveRunHistory? History, string? Gap) ReadHistory()
    {
        if (_log is null || Ledger.JournalEntryCount == 0)
            return (null, "no journal retains its earlier fills.");
        if (_startsAtRecovery)
            return (null, "its journal starts after it had already been active.");

        var cash = _policy.Chart.Resolve(LedgerAccountRole.Cash, _accountId);
        var entries = Ledger.Journal.OrderBy(ReadSequence).ToArray();
        if (entries[0].Metadata.ActivityType != OpeningActivity)
            return (null, "its journal does not state the capital it began with.");

        var fills = new List<LiveRunRetainedFill>(entries.Length - 1);
        foreach (var entry in entries.Skip(1))
        {
            var tags = entry.Metadata.Tags;
            if (!TryReadFigures(tags, out var valueFactor, out var notional) || valueFactor <= 0m
                || entry.Metadata is not { FillId: { } fillId, OrderId: { } orderId, Symbol: { } symbol }
                || !SecurityTradePositionEvidence.TryRead(entry, out var effect, out _, _policy.Chart))
                return (null, "its journal has a fill without the figures its value needs, or of an order it was no longer tracking.");
            var quantity = effect!.LongQuantityChange - effect.ShortQuantityChange;
            if (quantity == 0m || quantity != decimal.Truncate(quantity) || Math.Abs(quantity) > long.MaxValue)
                return (null, "its journal has a fill of a fractional quantity.");

            // A fill's cash is its notional, paid or received, less its commission.
            var charged = -CashChange(entry) - Math.Sign(quantity) * notional;
            var stated = tags!.GetValueOrDefault(CommissionTag);
            var commission = decimal.TryParse(stated, NumberStyles.Number, CultureInfo.InvariantCulture, out var reported) ? reported : charged;
            fills.Add(new LiveRunRetainedFill(
                new FillEvent(fillId, orderId, symbol, decimal.ToInt64(quantity), notional / (Math.Abs(quantity) * valueFactor),
                    commission, entry.Timestamp, _accountId)
                {
                    ObservedCosts = new(notional, stated is not null || charged != 0m)
                },
                valueFactor));
        }

        return (new LiveRunHistory(CashChange(entries[0]), entries[0].Timestamp, fills), null);

        decimal CashChange(JournalEntry entry) =>
            entry.Lines.Where(line => line.Account == cash).Sum(static line => line.Debit - line.Credit);
    }

    /// <summary>
    /// Appends posted entries to the durable log in posting order. Safe to call again after a
    /// failure: an entry leaves the queue only once stored, and the log ignores an exact repeat.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        while (_pending.TryPeek(out var entry))
        {
            if (_log is not null)
                await _log.AppendAsync(entry, ct).ConfigureAwait(false);
            _pending.Dequeue();
        }
    }

    public ValueTask DisposeAsync() => _log?.DisposeAsync() ?? ValueTask.CompletedTask;

    private void Post(JournalEntry entry)
    {
        Ledger.Post(entry);
        _pending.Enqueue(entry);
    }

    /// <summary>Rebuilds fill identities and open lots from one retained entry.</summary>
    private void Restore(JournalEntry entry)
    {
        ReadCoverage(entry);
        if (entry.Metadata.ActivityType == OpeningActivity)
            return;
        if (entry.Metadata.FillId is not { } fillId || entry.Metadata.Symbol is not { } symbol
            || entry.Metadata.Tags?.GetValueOrDefault(FillHashTag) is not { } fillHash)
            throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{_runId}' is not a run posting.");
        if (!SecurityTradePositionEvidence.TryRead(entry, out var effect, out var failure, _policy.Chart))
            throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{_runId}' has no usable position evidence: {failure}");

        _fillHashes.Add(fillId, fillHash);
        var position = _positions.GetValueOrDefault(symbol)
            ?? new OpenPosition(LedgerSecurityKey.From(entry.Metadata.SecurityId, symbol));
        Close(effect!.LongQuantityChange, effect.LongBasisChange);
        Close(effect.ShortQuantityChange, effect.ShortBasisChange);

        // A reversal closes one side and opens the other, so openings follow every close.
        if (effect.LongQuantityChange > 0m)
            position.Open(effect.LongQuantityChange, effect.LongBasisChange, entry.Timestamp);
        if (effect.ShortQuantityChange > 0m)
            position.Open(-effect.ShortQuantityChange, effect.ShortBasisChange, entry.Timestamp);
        SetPosition(symbol, position);
        ApplyToBudget(entry, symbol, effect.LongQuantityChange - effect.ShortQuantityChange);

        void Close(decimal quantityChange, decimal basisChange)
        {
            if (quantityChange >= 0m)
                return;
            var relief = position.PlanRelief(-quantityChange);
            if (relief.Sum(static slice => slice.Basis) != -basisChange)
                throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{_runId}' relieves a different cost than its open lots hold.");
            position.Relieve(relief);
        }
    }

    private void ApplyToBudget(JournalEntry entry, string symbol, decimal signedQuantity)
    {
        if (_budget is null)
            return;
        var tags = entry.Metadata.Tags;
        var orderId = tags?.GetValueOrDefault("orderId");
        if (string.IsNullOrEmpty(orderId) || !TryReadFigures(tags, out var valueFactor, out var notional))
        {
            _budget.MarkIncomplete("an earlier fill was recorded without the figures a budget needs.", symbol, signedQuantity, orderId);
            return;
        }

        var cash = _policy.Chart.Resolve(LedgerAccountRole.Cash, _accountId);
        _budget.Apply(orderId, symbol, signedQuantity, valueFactor,
            entry.Lines.Where(line => line.Account == cash).Sum(static line => line.Debit - line.Credit), notional);
    }

    private static bool TryReadFigures(IReadOnlyDictionary<string, string>? tags, out decimal valueFactor, out decimal notional)
    {
        notional = 0m;
        return decimal.TryParse(tags?.GetValueOrDefault(ValueFactorTag), NumberStyles.Number, CultureInfo.InvariantCulture, out valueFactor)
            && decimal.TryParse(tags?.GetValueOrDefault(NotionalTag), NumberStyles.Number, CultureInfo.InvariantCulture, out notional);
    }

    private void ReadCoverage(JournalEntry entry)
    {
        var tags = entry.Metadata.Tags;
        _startsAtRecovery |= tags?.ContainsKey(StartsAtRecoveryTag) == true;
        _bookedVariationMarginAtNotional |= tags?.ContainsKey(VariationMarginAtNotionalTag) == true;
        _omittedFeesOrSlippage |= tags?.ContainsKey(OmittedCostsTag) == true;
    }

    private int ReadSequence(JournalEntry entry)
        => int.TryParse(entry.Metadata.Tags?.GetValueOrDefault(SequenceTag), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            ? sequence
            : throw new InvalidDataException($"Journal entry '{entry.JournalEntryId:D}' of run '{_runId}' has no posting sequence.");

    // A flat symbol is forgotten, so its next opening takes the security identity known then.
    private void SetPosition(string symbol, OpenPosition position)
    {
        if (position.SignedQuantity == 0m)
            _positions.Remove(symbol);
        else
            _positions[symbol] = position;
    }

    private JournalEntryMetadata Metadata(string purpose, string sourceId, Dictionary<string, string>? tags = null)
    {
        tags ??= [];
        tags[LedgerQuery.StrategyRunIdTag] = _runId;
        if (_startsAtRecovery && Ledger.JournalEntryCount == 0)
            tags[StartsAtRecoveryTag] = "true";
        tags[SequenceTag] = Ledger.JournalEntryCount.ToString(CultureInfo.InvariantCulture);
        return new JournalEntryMetadata(
            ActivityType: purpose,
            LedgerBook: _runId,
            LedgerView: LedgerViewKind.Historical,
            StrategyId: _strategyId,
            FinancialAccountId: _accountId,
            IdempotencyKey: $"strategy-run:{_runId}:{sourceId}:{purpose}",
            Tags: tags);
    }

    private JournalEntry BuildEntry(string purpose, string sourceId, DateTimeOffset timestamp, string description,
        IReadOnlyList<(LedgerAccount Account, decimal Debit, decimal Credit)> lines, JournalEntryMetadata metadata)
    {
        var journalId = Identity("entry", _runId, sourceId, purpose);
        return new JournalEntry(journalId, timestamp, description, lines.Select((line, index) =>
            new LedgerEntry(
                Identity("line", journalId.ToString("D"), index.ToString(CultureInfo.InvariantCulture)),
                journalId, timestamp, line.Account, line.Debit, line.Credit, description,
                currency: _policy.FunctionalAmount(line.Debit, line.Credit))
            {
                ChartAccount = _policy.Chart.GetPostingReference(line.Account)
            }).ToArray(), metadata);
    }

    // The execution time is left out: a broker may restate it when it redelivers the same execution.
    private static string HashFill(ExecutionSdk.ExecutionReport report, decimal price, decimal valueFactor, decimal commission)
        => Sha256Digest.ComputeUtf8(string.Create(CultureInfo.InvariantCulture,
            $"{report.Symbol.Trim().ToUpperInvariant()}|{report.Side}|{report.FilledQuantity:G29}|{price:G29}|{valueFactor:G29}|{commission:G29}"));

    // Length prefixes keep different parts from joining into the same text.
    private static Guid Identity(params string[] parts)
        => new(Sha256Digest.ComputeBytesUtf8("strategy-run-journal.v1|" + string.Concat(parts.Select(static part =>
            string.Create(CultureInfo.InvariantCulture, $"{part.Length}:{part}")))).AsSpan(0, 16));

    /// <summary>One symbol's open lots, all long or all short.</summary>
    private sealed class OpenPosition(LedgerSecurityKey key)
    {
        private readonly List<Lot> _lots = [];

        public LedgerSecurityKey Key { get; } = key;

        /// <summary>Positive when long, negative when short.</summary>
        public decimal SignedQuantity { get; private set; }

        public void Open(decimal signedQuantity, decimal basis, DateTimeOffset openedAt)
        {
            _lots.Add(new Lot(Math.Abs(signedQuantity), basis, openedAt));
            SignedQuantity += signedQuantity;
        }

        public IReadOnlyList<(Lot Lot, decimal Quantity, decimal Basis)> PlanRelief(decimal quantity)
        {
            if (quantity == 0m)
                return [];
            if (quantity > Math.Abs(SignedQuantity))
                throw new InvalidDataException("A close exceeds the open quantity in the run journal.");

            var plan = new List<(Lot, decimal, decimal)>();
            foreach (var lot in LotReliefOrdering.ByOpeningTime(_lots, LotReliefOrder.Fifo,
                         static lot => lot.OpenedAt, static lot => lot.Basis / lot.Quantity))
            {
                if (quantity == 0m)
                    break;
                var slice = Math.Min(quantity, lot.Quantity);
                plan.Add((lot, slice, TradeAccounting.AllocateSlice(lot.Basis, slice, lot.Quantity)));
                quantity -= slice;
            }
            return plan;
        }

        public void Relieve(IReadOnlyList<(Lot Lot, decimal Quantity, decimal Basis)> plan)
        {
            foreach (var (lot, quantity, basis) in plan)
            {
                SignedQuantity -= Math.Sign(SignedQuantity) * quantity;
                lot.Quantity -= quantity;
                lot.Basis -= basis;
                if (lot.Quantity == 0m)
                    _lots.Remove(lot);
            }
        }
    }

    private sealed class Lot(decimal quantity, decimal basis, DateTimeOffset openedAt)
    {
        public decimal Quantity { get; set; } = quantity;
        public decimal Basis { get; set; } = basis;
        public DateTimeOffset OpenedAt { get; } = openedAt;
    }
}
