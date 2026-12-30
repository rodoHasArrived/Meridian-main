using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;
using Meridian.Execution.Serialization;
using Meridian.Storage.Archival;

namespace Meridian.Execution.Services;

/// <summary>Immutable execution evidence; operational reporting never posts accounting journals.</summary>
public sealed record ExecutionJournalEntry(
    int Version, string EventId, string Scope, Guid? AccountId, string OrderId, string Kind,
    DateTimeOffset RecordedAt, OrderRequest? Request = null, ExecutionReport? Report = null,
    OrderState? State = null, OrderMarketReference? Reference = null, string? Detail = null,
    ExecutionNotification? Notification = null, ExecutionAlertSettings? Settings = null,
    ExecutionEquityObservation? Equity = null, BrokerageFillSnapshotDto? ActivityFill = null,
    BrokerageActivityCursorDto? ActivityCursor = null, JournalOpeningEvidence? Opening = null,
    string? ReportingAssetClass = null, DateTimeOffset? ReconciledThrough = null,
    BrokerageActivityEventDto? Activity = null, OrderModification? Modification = null, Guid? AttemptId = null,
    Guid? PaperBookId = null,
    OrderSubmissionAuthorityRecord? Authority = null);

public sealed record JournalOpeningEvidence(bool IsComplete, bool IsFlat, DateTimeOffset ObservedAt, string Source);
public sealed record JournalAttribution(string? StrategyId, string? RunId, string? Tag, decimal GrossRealizedPnl, decimal? NetRealizedPnl);

public sealed record JournalOrder(
    string OrderId, string Scope, Guid AccountId, string Symbol, string Side, string Status,
    decimal Quantity, decimal FilledQuantity, decimal? AverageFillPrice, string? StrategyId,
    string? RunId, string? Tag, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyList<ExecutionJournalEntry> Events, string? AttemptId = null,
    // The reason the operator gave when submitting, from the retained request; null when none.
    string? Rationale = null)
{
    /// <summary>The strategy decision that placed the order; null when it is not attributed to one.</summary>
    public StrategyDecision? StrategyDecision { get; init; }
}

public sealed record JournalSummary(int Orders, int Fills, decimal? RealizedPnl, decimal? Commissions,
    decimal? Fees, decimal? Slippage, string Coverage, string Method = "FIFO operational attribution",
    decimal? NetRealizedPnl = null, IReadOnlyList<JournalAttribution>? Attributions = null)
{
    /// <summary>Reported cash slippage on the window's fills, separate from the Slippage price comparison.</summary>
    public decimal? ExplicitSlippageCost { get; init; }

    /// <summary>Signed consideration less all explicit charges on fills in this window, in USD.</summary>
    public decimal? NetFillCashFlow { get; init; }

    /// <summary>Available only with a single continuous USD equity book and complete charges.</summary>
    public JournalCashReconciliation? CashReconciliation { get; init; }
}

/// <summary>
/// Operational FIFO reconciliation, excluding funding, transfers and settlement. Residual is signed
/// fill cash plus the changes in open basis and deferred entry charges less closed net P&amp;L.
/// Both sides derive from execution evidence. This cannot confirm a ledger posting.
/// </summary>
public sealed record JournalCashReconciliation(decimal OpeningBasis, decimal ClosingBasis,
    decimal OpeningDeferredCharges, decimal ClosingDeferredCharges, decimal Residual);

/// <summary>Single-writer, crash-replayable WAL. Identity/content conflicts fail closed.</summary>
public sealed partial class ExecutionJournal : IAsyncDisposable
{
    private readonly WriteAheadLog _wal;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<ExecutionJournalEntry> _entries = [];

    // The same entries by the keys an order submission asks for, so admitting an order does not read
    // the whole journal while holding the gate. Maintained by Retain only.
    private readonly Dictionary<string, Dictionary<string, List<ExecutionJournalEntry>>> _byOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Scope, Guid AccountId), PaperBookState> _paperBooks = [];
    private readonly HashSet<(string Scope, Guid AccountId)> _openings = [];
    private readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);
    private bool _initialized;
    private int _restoredCount;
    public Func<Guid, string, JournalOpeningEvidence?>? OpeningEvidenceSource { private get; init; }
    public Func<Guid?>? PaperBookIdentitySource { private get; init; }

    public ExecutionJournal(string root) => _wal = new WriteAheadLog(root, new WalOptions
    {
        SyncMode = WalSyncMode.EveryWrite,
        CorruptionMode = WalCorruptionMode.Halt,
        ArchiveAfterTruncate = false,
        MaxWalFileSizeBytes = 16 * 1024 * 1024
    });

    public Task AppendAsync(ExecutionJournalEntry entry, CancellationToken ct = default) => AppendCoreAsync(entry, false, false, ct);

    // Conditions (alerts) retain the first observation atomically. Economic events always
    // use AppendAsync, where changed content under an existing identity is an error.
    public Task AppendConditionAsync(ExecutionJournalEntry entry, CancellationToken ct = default) => AppendCoreAsync(entry, true, false, ct);

    private async Task AppendCoreAsync(ExecutionJournalEntry entry, bool firstObservationWins, bool deferFlush, CancellationToken ct)
    {
        if (entry.Version != 1 || string.IsNullOrWhiteSpace(entry.Scope) || string.IsNullOrWhiteSpace(entry.EventId))
            throw new InvalidDataException("Execution journal envelope is invalid.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            if (entry.Kind is "Dispatch" or "OpeningCheckpoint" && entry.AccountId is { } bookAccount
                && entry.Scope.StartsWith("local-paper:", StringComparison.Ordinal)
                && PaperBookIdentitySource?.Invoke() is { } bookId)
            {
                var book = _paperBooks.GetValueOrDefault((entry.Scope, bookAccount));
                if (book?.CurrentBookId != bookId)
                {
                    // A fresh simulator does not restore lots from the retained execution log.
                    // Keep prior evidence visible but never match those lots against the new book.
                    if (book is { HasFills: true } && !book.CoverageGaps.Contains(bookId))
                        await AppendRetainedLockedAsync(new(1, $"paper-book-gap:{bookAccount:D}:{bookId:D}", entry.Scope,
                            bookAccount, "", "EconomicCoverageGap", entry.RecordedAt,
                            Detail: "Local paper book restarted without restoring prior positions; FIFO continuity is unavailable.",
                            PaperBookId: bookId), deferFlush, ct).ConfigureAwait(false);
                    await AppendRetainedLockedAsync(new(1, $"paper-book:{bookAccount:D}:{bookId:D}", entry.Scope,
                        bookAccount, "", "PaperBook", entry.RecordedAt, PaperBookId: bookId), deferFlush, ct).ConfigureAwait(false);
                }
            }
            if (entry.Kind is "Dispatch" or "OpeningCheckpoint" && entry.AccountId is { } account
                && !_openings.Contains((entry.Scope, account)))
            {
                var opening = OpeningEvidenceSource?.Invoke(account, entry.Scope)
                    ?? new JournalOpeningEvidence(false, false, entry.RecordedAt, "Opening position evidence unavailable before first dispatch.");
                var seed = new ExecutionJournalEntry(1, $"opening:{account:D}", entry.Scope, account, "", "OpeningEvidence", entry.RecordedAt, Opening: opening);
                await AppendRetainedLockedAsync(seed, deferFlush, ct).ConfigureAwait(false);
            }
            var key = Key(entry);
            var hash = ContentHash(entry);
            if (_hashes.TryGetValue(key, out var retained))
            {
                if (retained != hash && !firstObservationWins)
                    throw new InvalidDataException("Execution event identity was reused with conflicting content.");
                // The caller is told this event is retained, so the copy already held must be on disk.
                if (!deferFlush)
                    await FlushDeferredLockedAsync(ct).ConfigureAwait(false);
                return;
            }
            await AppendRetainedLockedAsync(entry, deferFlush, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task AppendRetainedLockedAsync(ExecutionJournalEntry entry, bool deferFlush, CancellationToken ct)
    {
        if (deferFlush)
            await _wal.AppendDeferredAsync(Serialize(entry), "ExecutionJournalV1", ct).ConfigureAwait(false);
        else
            await _wal.AppendAsync(Serialize(entry), "ExecutionJournalV1", ct).ConfigureAwait(false);
        Retain(entry);
        _hashes.Add(Key(entry), ContentHash(entry));
        NoteAppendedLocked(entry, deferFlush);
    }

    private sealed class PaperBookState
    {
        public Guid? CurrentBookId { get; set; }
        public bool HasFills { get; set; }
        public HashSet<Guid?> CoverageGaps { get; } = [];
    }

    private void Retain(ExecutionJournalEntry entry)
    {
        _entries.Add(entry);
        if (!_byOrder.TryGetValue(entry.Scope, out var orders))
            _byOrder[entry.Scope] = orders = new(StringComparer.OrdinalIgnoreCase);
        if (!orders.TryGetValue(entry.OrderId ?? "", out var attempts))
            orders[entry.OrderId ?? ""] = attempts = [];
        attempts.Add(entry);

        if (entry.AccountId is not { } accountId)
            return;
        if (!_accountPositions.TryGetValue(accountId, out var positions))
            _accountPositions.Add(accountId, positions = []);
        positions.Add(_entries.Count - 1);
        var account = (entry.Scope, accountId);
        if (entry.Opening is not null)
            _openings.Add(account);
        if (!_paperBooks.TryGetValue(account, out var book))
            _paperBooks[account] = book = new();
        if (entry.Kind == "PaperBook")
            book.CurrentBookId = entry.PaperBookId;
        if (entry.Kind == "EconomicCoverageGap")
            book.CoverageGaps.Add(entry.PaperBookId);
        if (entry.Report?.FilledQuantity > 0m || entry.State?.FilledQuantity > 0m || entry.ActivityFill?.Quantity > 0m)
            book.HasFills = true;
    }

    internal async Task<IReadOnlyList<ExecutionJournalEntry>?> ClaimPaperSubmissionAsync(
        ExecutionJournalEntry intent, bool deferFlush, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            var retained = _byOrder.GetValueOrDefault(intent.Scope)?.GetValueOrDefault(intent.OrderId)?.ToArray() ?? [];
            // A refusal answers from these entries, so none of them may still be waiting for a flush.
            if (retained.Length > 0)
                await FlushDeferredLockedAsync(ct).ConfigureAwait(false);
            if (intent.Authority?.Origin == OrderCommandOrigin.OperatorTicket && retained.Length > 0)
                return retained;
            var originalTicket = retained.FirstOrDefault(entry => entry.Kind == "Intent" &&
                entry.Authority?.Origin == OrderCommandOrigin.OperatorTicket);
            if (originalTicket is not null &&
                (intent.Authority?.Origin != OrderCommandOrigin.EscalationRelease ||
                 OriginalAuthority(intent.Authority).CorrelationId != originalTicket.Authority!.CorrelationId ||
                 intent.AccountId != originalTicket.AccountId))
                return retained;

            await AppendRetainedLockedAsync(intent, deferFlush, ct).ConfigureAwait(false);
            return null;
        }
        finally { _gate.Release(); }
    }

    internal static OrderSubmissionAuthorityRecord OriginalAuthority(OrderSubmissionAuthorityRecord authority)
    {
        while (authority.Origin == OrderCommandOrigin.EscalationRelease && authority.ReleasedFrom is { } parked)
            authority = parked;
        return authority;
    }

    public async Task<IReadOnlyList<ExecutionJournalEntry>> ReadAsync(Guid? accountId = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            return _entries.Take(_durableCount).Where(entry => accountId is null || entry.AccountId == accountId).ToArray();
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The entries put on disk since <paramref name="position"/>, and the position to pass next time. Entries
    /// never change once retained, so a periodic reader can look at each one once. Start at 0.
    /// </summary>
    public async Task<(IReadOnlyList<ExecutionJournalEntry> Entries, int Position)> ReadSinceAsync(
        int position, Guid? accountId = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            var added = new List<ExecutionJournalEntry>();
            for (var index = position; index < _durableCount; index++)
            {
                if (accountId is null || _entries[index].AccountId == accountId)
                    added.Add(_entries[index]);
            }

            return (added, _durableCount);
        }
        finally { _gate.Release(); }
    }

    // A repeated start must never mistake an order placed since this journal opened for a
    // previous simulator's order. Use the replay boundary, independent of wall-clock changes.
    internal async Task<ExecutionJournalEntry[]> ReadRestoredAttemptsAsync(string scope, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            return _entries.Take(_restoredCount).Where(entry => entry.Scope == scope && entry.AttemptId.HasValue).ToArray();
        }
        finally { _gate.Release(); }
    }

    internal async Task<OrderState?> ReadTerminalPaperStateAsync(string scope, OrderState original, CancellationToken ct)
    {
        if (original.JournalAttemptId is null)
            return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await InitializeLockedAsync(ct).ConfigureAwait(false);
            if (_byOrder.GetValueOrDefault(scope)?.GetValueOrDefault(original.OrderId) is not { } entries)
                return null;
            var state = LatestOrderState(entries.Where(e => e.AccountId == original.FundAccountId &&
                e.AttemptId == original.JournalAttemptId));
            if (state is null || !OrderStatusFacts.IsTerminal(state.Status))
                return null;
            await FlushDeferredLockedAsync(ct).ConfigureAwait(false);
            return state;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<JournalOrder>> OrdersAsync(Guid accountId, string? symbol = null,
        string? strategy = null, string? tag = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int take = 100, CancellationToken ct = default, string? scope = null, string? orderId = null, string? status = null,
        string? attemptId = null)
    {
        var entries = await ReadAsync(accountId, ct).ConfigureAwait(false);
        var matches = GroupAttempts(entries, scope)
            .Where(attempt => (orderId is null || attempt.OrderId == orderId) && (attemptId is null || attempt.Id == attemptId))
            .Select(attempt => (Attempt: attempt, Order: ProjectOrder(accountId, attempt)))
            .Where(item => Matches(item.Order));
        var sorted = orderId is null
            ? matches.OrderByDescending(item => item.Order.UpdatedAt).ThenBy(item => item.Order.OrderId, StringComparer.Ordinal)
            : matches.OrderBy(item => item.Attempt.IsDuplicateSubmission).ThenByDescending(item => item.Attempt.FirstIndex);
        return sorted.Take(Math.Max(take, 1)).Select(item => item.Order).ToArray();

        bool Matches(JournalOrder order) => (string.IsNullOrWhiteSpace(status) || order.Status.Equals(status, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(symbol) || order.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(strategy) || order.StrategyId == strategy || order.RunId == strategy)
            && (string.IsNullOrWhiteSpace(tag) || order.Tag == tag)
            && (from is null || order.UpdatedAt >= from) && (to is null || order.CreatedAt < to);
    }

    private static IReadOnlyList<OrderAttempt> GroupAttempts(IReadOnlyList<ExecutionJournalEntry> entries, string? scope)
    {
        var attempts = new List<OrderAttempt>();
        var byRoot = new Dictionary<(string Scope, string OrderId), List<OrderAttempt>>();
        var byAttempt = new Dictionary<(string Scope, string OrderId, Guid AttemptId), OrderAttempt>();
        var byBroker = new Dictionary<(string Scope, string BrokerId), OrderAttempt?>();
        var activities = new List<(int Index, ExecutionJournalEntry Entry)>();

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if ((scope is not null && entry.Scope != scope) || string.IsNullOrWhiteSpace(entry.OrderId)
                || entry.Kind is "Notification" or "WebhookDelivered" or "WebhookAttempt")
                continue;
            if (entry.ActivityFill is not null)
            {
                activities.Add((index, entry));
                continue;
            }

            var root = (entry.Scope, entry.OrderId);
            if (!byRoot.TryGetValue(root, out var rootAttempts))
                byRoot[root] = rootAttempts = [];
            OrderAttempt attempt;
            if (entry.AttemptId is { } attemptId)
            {
                var key = (entry.Scope, entry.OrderId, attemptId);
                if (!byAttempt.TryGetValue(key, out var existing))
                    byAttempt[key] = existing = AddAttempt(entry, attemptId.ToString("N"), index);
                attempt = existing;
            }
            else
            {
                // Replay older journals by their retained intent and dispatch boundaries.
                var existing = rootAttempts.LastOrDefault(item => item.Id.StartsWith("legacy:", StringComparison.Ordinal));
                attempt = existing is null || entry.Kind == "Intent"
                    || entry.Kind == "OpeningCheckpoint" && existing.HasPreflightRefusal
                    || entry.Kind == "Dispatch" && (existing.HasDispatch || existing.HasPreflightRefusal)
                    ? AddAttempt(entry, $"legacy:{rootAttempts.Count}", index) : existing;
            }
            attempt.Events.Add((index, entry));
            if (BrokerOrderId(entry) is { } brokerId)
            {
                var key = (entry.Scope, brokerId);
                if (!byBroker.TryAdd(key, attempt) && byBroker[key] != attempt)
                    byBroker[key] = null;
            }
        }

        var external = new Dictionary<(string Scope, string OrderId, string ProviderId), OrderAttempt>();
        foreach (var (index, entry) in activities)
        {
            var fill = entry.ActivityFill!;
            OrderAttempt? attempt = null;
            if (fill.OrderId is { Length: > 0 } brokerId && !byBroker.TryGetValue((entry.Scope, brokerId), out attempt))
            {
                // A snapshot can establish the client ID before an execution report exists.
                // Link by client ID only when there is a single possible routed incarnation.
                if (entry.OrderId != $"external:{fill.OrderId ?? fill.FillId}"
                    && byRoot.TryGetValue((entry.Scope, entry.OrderId), out var rootAttempts))
                {
                    var candidates = rootAttempts.Where(item => item.HasDispatchOrLegacyState && !item.HasBrokerIdentity
                        && item.Matches(fill)).Take(2).ToArray();
                    if (candidates.Length == 1)
                        attempt = candidates[0];
                }
            }
            if (attempt is null || !attempt.Matches(fill))
            {
                var providerId = fill.OrderId ?? fill.FillId;
                var key = (entry.Scope, entry.OrderId, providerId);
                if (!external.TryGetValue(key, out attempt))
                {
                    external[key] = attempt = new(entry.Scope, entry.OrderId, $"activity:{providerId}", index);
                    attempts.Add(attempt);
                }
            }
            attempt.Events.Add((index, entry));
        }
        return attempts;

        OrderAttempt AddAttempt(ExecutionJournalEntry entry, string id, int index)
        {
            var attempt = new OrderAttempt(entry.Scope, entry.OrderId, id, index);
            attempts.Add(attempt);
            byRoot[(entry.Scope, entry.OrderId)].Add(attempt);
            return attempt;
        }
    }

    internal static OrderState? LatestOrderState(IEnumerable<ExecutionJournalEntry> entries) =>
        entries.Where(entry => entry.State is not null).Select(entry => entry.State!)
            .OrderBy(state => state.LastUpdatedAt ?? state.CreatedAt).ThenBy(state => state.FilledQuantity)
            .ThenBy(state => OrderStatusFacts.IsTerminal(state.Status)).LastOrDefault();

    private static JournalOrder ProjectOrder(Guid accountId, OrderAttempt attempt)
    {
        var events = attempt.Events.OrderBy(item => item.Index).Select(item => item.Entry).ToArray();
        var request = events.FirstOrDefault(entry => entry.Request is not null)?.Request;
        var state = LatestOrderState(events);
        var reports = events.Where(entry => entry.Report is not null).Select(entry => entry.Report!).ToArray();
        var filled = reports.Select(report => report.FilledQuantity).DefaultIfEmpty(0m).Max();
        var last = reports.LastOrDefault();
        var activity = events.LastOrDefault(entry => entry.ActivityFill is not null)?.ActivityFill;
        var activityQuantity = events.Where(entry => entry.ActivityFill is not null).DistinctBy(entry => entry.ActivityFill!.FillId)
            .Sum(entry => entry.ActivityFill!.Quantity);
        return new JournalOrder(attempt.OrderId, attempt.Scope, accountId,
            request?.Symbol ?? state?.Symbol ?? last?.Symbol ?? activity?.Symbol ?? "unknown",
            (request?.Side ?? state?.Side ?? last?.Side ?? activity?.Side)?.ToString() ?? "unknown",
            state?.Status.ToString() ?? last?.OrderStatus.ToString() ?? (attempt.IsDuplicateSubmission ? "Rejected" : events[^1].Kind),
            state?.Quantity ?? request?.Quantity ?? last?.OrderQuantity ?? activityQuantity,
            Math.Max(activityQuantity, Math.Max(filled, state?.FilledQuantity ?? 0m)), state?.AverageFillPrice,
            request?.StrategyId ?? state?.StrategyId, state?.RunId ?? Metadata(request, "runId"),
            Metadata(request, "tag"), events.Min(entry => entry.RecordedAt), events.Max(entry => entry.RecordedAt), events, attempt.Id,
            ExecutionOrderMetadataPolicy.ReadOperatorRationale(request?.Metadata))
        {
            StrategyDecision = request?.StrategyDecision
        };
    }

    private static string? BrokerOrderId(ExecutionJournalEntry entry) => entry.Report switch
    {
        { GatewayOrderId: { Length: > 0 } brokerId } => brokerId,
        { OrderId: { Length: > 0 } brokerId } report when brokerId != entry.OrderId && brokerId != report.ClientOrderId => brokerId,
        _ => null
    };

    private sealed class OrderAttempt(string scope, string orderId, string id, int firstIndex)
    {
        public string Scope { get; } = scope;
        public string OrderId { get; } = orderId;
        public string Id { get; } = id;
        public int FirstIndex { get; } = firstIndex;
        public List<(int Index, ExecutionJournalEntry Entry)> Events { get; } = [];
        public bool HasDispatch => Events.Any(item => item.Entry.Kind == "Dispatch");
        public bool HasPreflightRefusal => !HasDispatch && Events.Any(item => item.Entry.Kind == "Rejected" && item.Entry.Request is not null);
        public bool HasDispatchOrLegacyState => Events.Any(item => item.Entry.Kind is "Dispatch" or "LegacyOrder");
        public bool HasBrokerIdentity => Events.Any(item => BrokerOrderId(item.Entry) is not null);
        public bool IsDuplicateSubmission => Events.Any(item => item.Entry.Kind == "DuplicateSubmission");

        public bool Matches(BrokerageFillSnapshotDto fill)
        {
            var request = Events.FirstOrDefault(item => item.Entry.Kind == "Dispatch").Entry?.Request;
            var state = Events.FirstOrDefault(item => item.Entry.State is not null).Entry?.State;
            var report = Events.FirstOrDefault(item => item.Entry.Report is not null).Entry?.Report;
            return string.Equals(request?.Symbol ?? state?.Symbol ?? report?.Symbol, fill.Symbol, StringComparison.OrdinalIgnoreCase)
                && (request?.Side ?? state?.Side ?? report?.Side) == fill.Side;
        }
    }

    private readonly record struct JournalFill(
        JournalOrder Order, decimal Quantity, decimal Price, ExecutionReport Report, OrderMarketReference? Reference, ExecutionJournalEntry Source);

    /// <summary>
    /// Adds the order's retained fills to <paramref name="fills"/> as increments, preferring
    /// provider activity when it accounts for the whole filled quantity. Returns false when a
    /// fill has no usable price or quantity, or when the fills retained fall short of the
    /// quantity the order is known to have filled.
    /// </summary>
    private static bool CollectFills(JournalOrder order, List<JournalFill> fills)
    {
        var complete = true;
        var dispatch = order.Events.FirstOrDefault(entry => entry.Kind == "Dispatch");
        var reference = ReferenceCoverage(dispatch) == JournalExecutionQualityCoverage.Measured ? dispatch!.Reference : null;
        bool Matches(string symbol, OrderSide side) =>
            string.Equals(order.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
            && side is OrderSide.Buy or OrderSide.Sell && order.Side == side.ToString();
        var activities = order.Events.Where(entry => entry.ActivityFill is not null)
            .DistinctBy(entry => entry.ActivityFill!.FillId).OrderBy(entry => entry.ActivityFill!.FilledAt).ToArray();
        if (activities.Length > 0 && activities.Sum(entry => entry.ActivityFill!.Quantity) >= order.FilledQuantity)
        {
            foreach (var entry in activities)
            {
                var fill = entry.ActivityFill!;
                if (fill.Quantity <= 0m || fill.Price <= 0m || !Matches(fill.Symbol, fill.Side))
                { complete = false; continue; }
                fills.Add(new(order, fill.Quantity, fill.Price, new ExecutionReport
                {
                    OrderId = order.OrderId,
                    Symbol = fill.Symbol,
                    Side = fill.Side,
                    OrderStatus = OrderStatus.Filled,
                    ReportType = ExecutionReportType.Fill,
                    FilledQuantity = fill.Quantity,
                    FillPrice = fill.Price,
                    Commission = fill.Commission,
                    Timestamp = fill.FilledAt
                }, reference, entry));
            }
            return complete;
        }
        var watermark = 0m;
        var value = 0m;
        var unpricedAdvance = false;
        foreach (var entry in order.Events.Where(entry => entry.Report is not null)
            .OrderBy(entry => entry.Report!.Timestamp).ThenBy(entry => entry.Report!.FilledQuantity))
        {
            var report = entry.Report!;
            if (report.FilledQuantity <= watermark)
                continue;
            if (!Matches(report.Symbol, report.Side))
                complete = false;
            if (report.FillPrice is not > 0m)
            { unpricedAdvance = true; continue; }
            var price = report.FillPrice.Value;
            var quantity = report.FilledQuantity - watermark;
            // Quantity that filled without a price is only recovered by a later cumulative
            // average. A later increment price belongs to its own increment, not to that quantity.
            // A cumulative average can restore a price but cannot restore per-execution charges.
            // Never assign the last increment's commission to the entire recovered quantity.
            if (unpricedAdvance || report.LastFillQuantity is { } last && last != quantity)
            {
                if (!report.FillPriceIsCumulativeAverage)
                    complete = false;
                report = report with { Commission = null, Fees = null, SlippageCost = null };
            }
            unpricedAdvance = false;
            if (report.FillPriceIsCumulativeAverage)
                price = (report.FilledQuantity * price - value) / quantity;
            if (price <= 0m)
            { complete = false; continue; }
            fills.Add(new(order, quantity, price, report, reference, entry));
            value += quantity * price;
            watermark = report.FilledQuantity;
        }
        return complete && watermark >= order.FilledQuantity;
    }

    private async Task InitializeLockedAsync(CancellationToken ct)
    {
        if (_initialized)
            return;
        await _wal.InitializeAsync(ct).ConfigureAwait(false);
        var entries = new List<ExecutionJournalEntry>();
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var record in _wal.GetUncommittedRecordsAsync(ct).ConfigureAwait(false))
        {
            if (record.RecordType != "ExecutionJournalV1")
                throw new InvalidDataException("Unknown execution journal record type.");
            var entry = JsonSerializer.Deserialize(record.DeserializePayload<string>()!, ExecutionJsonContext.Default.ExecutionJournalEntry)
                ?? throw new InvalidDataException("Execution journal contains an empty record.");
            if (entry.Version != 1)
                throw new InvalidDataException("Unsupported execution journal version.");
            var key = Key(entry);
            var hash = ContentHash(entry);
            if (hashes.TryGetValue(key, out var previous))
            { if (previous != hash) throw new InvalidDataException("Conflicting retained execution event."); continue; }
            hashes.Add(key, hash);
            entries.Add(entry);
        }
        _entries.Clear();
        _accountPositions.Clear();
        _byOrder.Clear();
        _paperBooks.Clear();
        _openings.Clear();
        foreach (var entry in entries)
            Retain(entry);
        _durableCount = _entries.Count;
        _restoredCount = _entries.Count;
        _hashes.Clear();
        foreach (var pair in hashes)
            _hashes.Add(pair.Key, pair.Value);
        _initialized = true;
        InvestigationView?.Publish(this);
    }

    private static string? Metadata(OrderRequest? request, string key) => request?.Metadata?.GetValueOrDefault(key);
    private sealed record ReportingLot(decimal Quantity, decimal Basis, decimal? Costs, string? StrategyId, string? RunId, string? Tag);
    private static string Key(ExecutionJournalEntry entry) => $"{entry.Scope.Length}:{entry.Scope}:{entry.AccountId}:{entry.EventId}";
    private static string Serialize(ExecutionJournalEntry entry) => JsonSerializer.Serialize(entry, ExecutionJsonContext.Default.ExecutionJournalEntry);
    private static string ContentHash(ExecutionJournalEntry entry) => Sha256Digest.ComputeUtf8(Serialize(entry with { RecordedAt = default }));
    public async ValueTask DisposeAsync() { await _wal.DisposeAsync().ConfigureAwait(false); _gate.Dispose(); }
}
