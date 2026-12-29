using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using OrderSide = Meridian.Execution.Sdk.OrderSide;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public sealed partial class AlpacaBrokerageGateway
{
    private readonly ConcurrentDictionary<string, ReplacementAttempt> _replacementAttempts = new(StringComparer.Ordinal);

    private sealed class ReplacementAttempt(AlpacaOrderResponse original)
    {
        public AlpacaOrderResponse Original { get; set; } = original;
        public string? CandidateId { get; set; }
        public volatile ExecutionReport? Resolution;
        /// <summary>Terms the amendment asked for. Linkage and status prove a replacement exists,
        /// not that it is this one: an out-of-band or racing replacement can carry other terms.</summary>
        public RequestedReplacementTerms? Requested { get; init; }
    }

    /// <param name="Trail">The requested trail, in the unit the order already trails by
    /// (Alpaca's PATCH <c>trail</c> sets <c>trail_price</c> or <c>trail_percent</c>); null when the
    /// amendment does not change it.</param>
    private sealed record RequestedReplacementTerms(
        decimal Quantity, decimal? LimitPrice, decimal? StopPrice, bool PricesChanged, decimal? Trail)
    {
        public static RequestedReplacementTerms From(AlpacaOrderResponse original, OrderModification modification)
        {
            var limit = modification.NewLimitPrice ?? ParseNullableDecimal(original.LimitPrice);
            var stop = modification.NewStopPrice ?? ParseNullableDecimal(original.StopPrice);
            return new(modification.NewQuantity ?? ParseDecimal(original.Qty), limit, stop,
                limit != ParseNullableDecimal(original.LimitPrice) || stop != ParseNullableDecimal(original.StopPrice),
                modification.NewTrail);
        }

        public static RequestedReplacementTerms From(PendingOrderAmendment amendment) => new(
            amendment.Proposed.Quantity, amendment.Proposed.LimitPrice, amendment.Proposed.StopPrice,
            amendment.Proposed.LimitPrice != amendment.Original.LimitPrice
                || amendment.Proposed.StopPrice != amendment.Original.StopPrice,
            amendment.ProposedTrail);

        // Same rule the OMS applies to recovery evidence: quantity always; prices only when the
        // snapshot carries them, and a missing price cannot confirm a requested price change. A
        // trailing stop's stop_price is recomputed from the high-water mark as the market moves,
        // so it is not a term of the request; its trail is, and an unknown trail never confirms.
        public bool MatchedBy(AlpacaOrderResponse candidate)
        {
            if (ParseNullableDecimal(candidate.Qty) != Quantity)
                return false;
            var trailing = string.Equals(candidate.Type, "trailing_stop", StringComparison.OrdinalIgnoreCase);
            var pricesMatch = !(candidate.HasLimitPrice && (trailing || candidate.HasStopPrice))
                ? !PricesChanged
                : ParseNullableDecimal(candidate.LimitPrice) == LimitPrice
                    && (trailing || ParseNullableDecimal(candidate.StopPrice) == StopPrice);
            if (!pricesMatch)
                return false;
            return Trail is not { } trail
                || (ParseNullableDecimal(candidate.TrailPrice) ?? ParseNullableDecimal(candidate.TrailPercent)) == trail;
        }
    }

    /// <inheritdoc />
    public Task<ExecutionReport> ModifyOrderAsync(
        string orderId, OrderModification modification, CancellationToken ct = default) =>
        ModifyOrderAsync(new OrderCancellationIdentifier(orderId, OrderCancellationIdentifierKind.BrokerOrderId), modification, ct);

    /// <inheritdoc />
    public Task<ExecutionReport> ModifyOrderAsync(
        OrderCancellationIdentifier identifier, OrderModification modification, CancellationToken ct = default) =>
        ModifyOrderCoreAsync(identifier, modification, acquireDispatch: null, ct);

    Task<ExecutionReport> IGuardedOrderModificationGateway.ModifyOrderAsync(
        OrderCancellationIdentifier identifier, OrderModification modification,
        Func<CancellationToken, Task<IAsyncDisposable>> acquireDispatch, CancellationToken ct) =>
        ModifyOrderCoreAsync(identifier, modification, acquireDispatch, ct);

    private async Task<ExecutionReport> ModifyOrderCoreAsync(
        OrderCancellationIdentifier identifier, OrderModification modification,
        Func<CancellationToken, Task<IAsyncDisposable>>? acquireDispatch, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier.Value);
        ArgumentNullException.ThrowIfNull(modification);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureConnected();

        using var client = CreateHttpClient();
        // Send boundary: everything before the PATCH is local or read-only, so a failure or
        // cancellation there proves the amendment never reached Alpaca. It is reported as not
        // sent and leaves no replacement attempt behind; only the PATCH itself is uncertain.
        var sent = false;
        ReplacementAttempt? attempt = null;
        string brokerOrderId;
        AlpacaOrderResponse existing;
        HttpResponseMessage response;
        try
        {
            existing = await ResolveOrderForCancellationAsync(client, identifier, ct).ConfigureAwait(false)
                ?? throw new BrokerageRequestNotSentException("Alpaca could not resolve the broker identity required for amendment.");
            ValidateReplacementSnapshot(existing);
            brokerOrderId = existing.Id!;
            ct.ThrowIfCancellationRequested();
            var candidateAttempt = new ReplacementAttempt(existing) { Requested = RequestedReplacementTerms.From(existing, modification) };
            while (!_replacementAttempts.TryAdd(brokerOrderId, candidateAttempt))
            {
                if (!_replacementAttempts.TryGetValue(brokerOrderId, out var inProgress))
                    continue;
                if (inProgress.Resolution is null)
                    return CreatePendingModification(inProgress, "Alpaca replacement remains unconfirmed; reconcile before retrying.");
                if (_replacementAttempts.TryUpdate(brokerOrderId, candidateAttempt, inProgress))
                    break;
            }
            attempt = candidateAttempt;
            var payload = new AlpacaOrderModifyPayload
            {
                Qty = FormatDecimal(modification.NewQuantity),
                LimitPrice = FormatDecimal(modification.NewLimitPrice),
                StopPrice = FormatDecimal(modification.NewStopPrice),
                Trail = FormatDecimal(modification.NewTrail),
            };
            ct.ThrowIfCancellationRequested();
            try
            {
                Task<HttpResponseMessage> dispatch;
                await using (var lease = acquireDispatch is null ? null : await acquireDispatch(ct).ConfigureAwait(false))
                {
                    sent = true;
                    dispatch = client.PatchAsJsonAsync(
                        $"{BaseUrl}/v2/orders/{Uri.EscapeDataString(brokerOrderId)}", payload,
                        AlpacaBrokerageSerializerContext.Default.AlpacaOrderModifyPayload, ct);
                }
                response = await dispatch.ConfigureAwait(false);
            }
            catch (Exception ex) when (sent && ex is (HttpRequestException or OperationCanceledException))
            {
                return PublishPendingModification(attempt, "Alpaca amendment acknowledgement was lost; reconcile the replacement before retrying.");
            }
        }
        catch (Exception ex) when (!sent)
        {
            if (attempt is not null)
                _replacementAttempts.TryRemove(new KeyValuePair<string, ReplacementAttempt>(attempt.Original.Id!, attempt));
            if (ex is BrokerageRequestNotSentException)
                throw;
            throw new BrokerageRequestNotSentException($"Alpaca amendment was not sent: {ex.Message}", ex);
        }
        using var responseLifetime = response;
        if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 408)
            return PublishPendingModification(attempt,
                $"Alpaca amendment outcome is uncertain after HTTP {(int)response.StatusCode}; reconcile before retrying.");
        if (!response.IsSuccessStatusCode)
        {
            var observed = await ReadReplacementSnapshotAsync(client, brokerOrderId, ct).ConfigureAwait(false);
            // A 422 such as "order already replaced" or "order chain not fully replaced" does not
            // prove the order kept its terms: a predecessor that links or awaits a successor is
            // reconciled like any other replacement rather than reported as refused.
            if (observed is { ReplacedBy.Length: > 0 } || observed?.Status is "replaced" or "pending_replace")
            {
                attempt.Original = observed;
                var reconciled = await ObserveReplacementAsync(client, attempt, ct).ConfigureAwait(false);
                if (reconciled is not null)
                {
                    await _reportChannel.Writer.WriteAsync(reconciled, ct).ConfigureAwait(false);
                    return reconciled;
                }
                return PublishPendingModification(attempt,
                    $"Alpaca refused the amendment with HTTP {(int)response.StatusCode} while the order is mid-replacement; reconcile before retrying.");
            }
            var refusal = BuildReplacementSnapshotReport(observed ?? existing, existing.ClientOrderId,
                ExecutionReportType.ModificationRejected,
                $"Alpaca amendment failed with HTTP {(int)response.StatusCode}.");
            attempt.Resolution = refusal;
            await _reportChannel.Writer.WriteAsync(refusal, ct).ConfigureAwait(false);
            return refusal;
        }

        // The Trading API explicitly states that PATCH success does not guarantee replacement:
        // the predecessor can still fill and the proposed replacement can then be rejected.
        try
        {
            var candidate = await response.Content.ReadFromJsonAsync(
                AlpacaBrokerageSerializerContext.Default.AlpacaOrderResponse, ct).ConfigureAwait(false);
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.Id)
                || candidate.Symbol != existing.Symbol || candidate.Side != existing.Side
                || candidate.Replaces is { Length: > 0 } && candidate.Replaces != brokerOrderId)
                return PublishPendingModification(attempt, "Alpaca returned an inconsistent provisional replacement; reconcile before retrying.");
            if (candidate.Id != brokerOrderId)
            {
                attempt.CandidateId = candidate.Id;
                _replacementAttempts[candidate.Id] = attempt;
            }
            if (candidate.Status == "rejected")
            {
                var original = await ReadReplacementSnapshotAsync(client, brokerOrderId, ct).ConfigureAwait(false);
                if (original is not null && original.Status != "replaced")
                {
                    attempt.Original = original;
                    var refusal = attempt.Resolution = BuildReplacementSnapshotReport(original, original.ClientOrderId,
                        ExecutionReportType.ModificationRejected, "Alpaca rejected the proposed replacement.");
                    await _reportChannel.Writer.WriteAsync(refusal, ct).ConfigureAwait(false);
                    return refusal;
                }
                return PublishPendingModification(attempt, "Alpaca replacement refusal could not be reconciled with its predecessor.");
            }
            // Only an independent broker observation can commit a new identity and terms.
            var resolution = await ObserveReplacementAsync(client, attempt, ct).ConfigureAwait(false);
            if (resolution is not null)
            {
                await _reportChannel.Writer.WriteAsync(resolution, ct).ConfigureAwait(false);
                return resolution;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            return PublishPendingModification(attempt, "Alpaca replacement could not be independently confirmed; reconcile before retrying.");
        }
        return attempt.Resolution ?? PublishPendingModification(attempt,
            "Alpaca accepted the replacement request, but replacement is not confirmed; reconcile before retrying.");
    }

    private ExecutionReport PublishPendingModification(ReplacementAttempt attempt, string reason)
    {
        var report = attempt.Resolution ?? CreatePendingModification(attempt, reason);
        // Called from paths that must not wait (some run after cancellation). The report is still
        // returned to the caller; if the stream is full it is missing from the stream only, so say so.
        if (!_reportChannel.Writer.TryWrite(report))
        {
            _logger.LogWarning(
                "Alpaca execution-report stream is full; a pending-modification report was returned to its caller but not published to the stream.");
        }
        return report;
    }

    private static ExecutionReport CreatePendingModification(ReplacementAttempt attempt, string reason) =>
        BuildReplacementSnapshotReport(attempt.Original, attempt.Original.ClientOrderId,
            ExecutionReportType.ModificationPending, reason) with
        { CandidateGatewayOrderId = attempt.CandidateId };

    private async Task<AlpacaOrderResponse?> ReadReplacementSnapshotAsync(HttpClient client, string brokerId, CancellationToken ct)
    {
        var order = await ResolveOrderForCancellationAsync(client,
            new OrderCancellationIdentifier(brokerId, OrderCancellationIdentifierKind.BrokerOrderId), ct).ConfigureAwait(false);
        if (order is not null)
            ValidateReplacementSnapshot(order);
        return order;
    }

    private async Task<ExecutionReport?> ObserveReplacementAsync(HttpClient client, ReplacementAttempt attempt, CancellationToken ct)
    {
        if (attempt.Resolution is not null)
            return attempt.Resolution;
        var original = await ReadReplacementSnapshotAsync(client, attempt.Original.Id!, ct).ConfigureAwait(false);
        if (original is null || original.Symbol != attempt.Original.Symbol || original.Side != attempt.Original.Side)
            return null;
        attempt.Original = original;
        var candidateId = original.ReplacedBy ?? attempt.CandidateId;
        if (candidateId is not { Length: > 0 })
            return null;
        var candidate = await ReadReplacementSnapshotAsync(client, candidateId, ct).ConfigureAwait(false);
        if (candidate is null || candidate.Replaces != original.Id || candidate.Symbol != original.Symbol || candidate.Side != original.Side)
            return null;
        attempt.CandidateId = candidateId;
        _replacementAttempts[candidateId] = attempt;
        if (candidate.Status == "rejected")
        {
            if (original.Status == "replaced")
                return null;
            return attempt.Resolution = BuildReplacementSnapshotReport(original, original.ClientOrderId,
                ExecutionReportType.ModificationRejected,
                "Alpaca rejected the proposed replacement; the predecessor order state was retained.");
        }
        if (original.Status != "replaced" || original.ReplacedBy != candidateId
            || candidate.Status is "pending_new" or "pending_replace" or "accepted_for_bidding")
            return null;
        // A live successor with other terms is not this amendment's outcome. Leave it pending for
        // reconciliation rather than confirming terms the broker does not hold.
        if (attempt.Requested is { } requested && !requested.MatchedBy(candidate))
            return null;
        return attempt.Resolution = BuildReplacementSnapshotReport(candidate, original.ClientOrderId,
            ExecutionReportType.Modified) with
        { ReplacesOrderId = original.Id };
    }

    private static void ValidateReplacementSnapshot(AlpacaOrderResponse order)
    {
        // Say why, rather than calling the broker's documented package shape inconsistent: the
        // empty symbol and side are how Alpaca returns every multi-leg parent.
        if (order.IsMultiLegParent)
            throw new InvalidDataException(
                "Alpaca multi-leg parent orders carry no instrument symbol or side, so this gateway cannot recover or amend one as a single-instrument order.");
        if (string.IsNullOrWhiteSpace(order.Id) || string.IsNullOrWhiteSpace(order.ClientOrderId)
            || string.IsNullOrWhiteSpace(order.Symbol) || order.Side is not ("buy" or "sell")
            // accepted_for_bidding is a valid provisional state; ObserveReplacementAsync keeps it pending.
            || order.Status is not ("new" or "accepted" or "accepted_for_bidding" or "pending_new" or "pending_replace" or "replaced"
                or "partially_filled" or "filled" or "pending_cancel" or "canceled" or "expired" or "rejected"))
            throw new InvalidDataException("Alpaca replacement snapshot lacks consistent order identity/state.");
        var quantity = ParseRequiredDecimal(order.Qty, "qty", order.Id);
        var filled = ParseRequiredDecimal(order.FilledQty, "filled_qty", order.Id);
        if (quantity <= 0m || filled < 0m || filled > quantity
            || filled > 0m && ParseNullableDecimal(order.FilledAvgPrice) is not > 0m)
            throw new InvalidDataException("Alpaca replacement snapshot lacks valid cumulative fill economics.");
    }

    private static ExecutionReport BuildReplacementSnapshotReport(
        AlpacaOrderResponse order, string? clientOrderId, ExecutionReportType type, string? reason = null)
    {
        var filled = ParseDecimal(order.FilledQty);
        var status = order.Status is "pending_replace" or "replaced"
            ? filled > 0m ? OrderStatus.PartiallyFilled : OrderStatus.Accepted
            : MapAlpacaReportStatus(order.Status);
        return new ExecutionReport
        {
            OrderId = order.Id!,
            GatewayOrderId = order.Id,
            ClientOrderId = clientOrderId,
            ReportType = type,
            Symbol = order.Symbol!,
            Side = order.Side == "sell" ? OrderSide.Sell : OrderSide.Buy,
            OrderStatus = status,
            OrderQuantity = ParseDecimal(order.Qty),
            FilledQuantity = filled,
            FillPrice = ParseNullableDecimal(order.FilledAvgPrice),
            FillPriceIsCumulativeAverage = true,
            HasOrderTerms = order.HasLimitPrice && order.HasStopPrice,
            OrderLimitPrice = ParseNullableDecimal(order.LimitPrice),
            OrderStopPrice = ParseNullableDecimal(order.StopPrice),
            RejectReason = reason,
            Timestamp = order.UpdatedAt ?? DateTimeOffset.UtcNow
        };
    }

    private async Task<ExecutionReport> NormalizeReplacementReportAsync(ExecutionReport report, CancellationToken ct)
    {
        var brokerId = report.GatewayOrderId ?? report.OrderId;
        _replacementAttempts.TryGetValue(brokerId, out var attempt);
        if (attempt is null && report.ReplacesOrderId is { Length: > 0 } predecessor)
            _replacementAttempts.TryGetValue(predecessor, out attempt);
        var status = report.Diagnostics?.BrokerStatus;
        var isCandidate = report.ReplacesOrderId is { Length: > 0 } || attempt?.CandidateId == brokerId;
        var knownPendingCandidate = attempt is { Resolution: null }
            && (attempt.CandidateId == brokerId || report.ReplacesOrderId == attempt.Original.Id);
        if (!isCandidate && status != "replaced")
            return report;
        if (attempt?.Resolution is not null)
            return report;
        using var client = CreateHttpClient();
        if (attempt is null)
        {
            var predecessorId = report.ReplacesOrderId ?? brokerId;
            var original = await ReadReplacementSnapshotAsync(client, predecessorId, ct).ConfigureAwait(false);
            if (original is null)
                throw new InvalidDataException("Alpaca replacement event cannot be bound to its predecessor.");
            attempt = new ReplacementAttempt(original) { CandidateId = isCandidate ? brokerId : report.CandidateGatewayOrderId };
            _replacementAttempts[predecessorId] = attempt;
        }
        if (isCandidate)
        {
            attempt.CandidateId = brokerId;
            _replacementAttempts[brokerId] = attempt;
        }
        if (isCandidate && report.OrderStatus == OrderStatus.Rejected)
        {
            var original = await ReadReplacementSnapshotAsync(client, attempt.Original.Id!, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Alpaca replacement refusal requires the predecessor's current state.");
            attempt.Original = original;
            if (original.Status == "replaced")
                throw new InvalidDataException("Alpaca replacement refusal contradicts the confirmed predecessor state; retain the event for reconciliation.");
            return attempt.Resolution = BuildReplacementSnapshotReport(original, original.ClientOrderId,
                ExecutionReportType.ModificationRejected, report.RejectReason ?? "Alpaca rejected the proposed replacement.")
                with
            { Timestamp = report.Timestamp };
        }
        var observed = await ObserveReplacementAsync(client, attempt, ct).ConfigureAwait(false);
        if (report.LastFillQuantity is > 0m || report.OrderStatus is OrderStatus.Filled or OrderStatus.PartiallyFilled)
        {
            if (observed?.ReportType != ExecutionReportType.Modified)
            {
                if (!knownPendingCandidate)
                    throw new InvalidDataException("Alpaca replacement fill has no retained amendment intent; retain the durable event for replay.");
                // Execution is authoritative even while the replacement link is stale. The
                // pending intent supplies its authorization cap; keep the predecessor route
                // and both possible terms until separate replacement evidence resolves them.
                return report with
                {
                    ClientOrderId = attempt.Original.ClientOrderId,
                    GatewayOrderId = attempt.Original.Id,
                    CandidateGatewayOrderId = brokerId,
                    ReportType = ExecutionReportType.ModificationPending,
                    HasOrderTerms = false
                };
            }
            return report with
            {
                ClientOrderId = observed.ClientOrderId,
                ReportType = ExecutionReportType.Modified,
                HasOrderTerms = observed.HasOrderTerms,
                OrderLimitPrice = observed.OrderLimitPrice,
                OrderStopPrice = observed.OrderStopPrice
            };
        }
        return observed ?? CreatePendingModification(attempt,
            "Alpaca replacement event remains provisional until the predecessor and successor are confirmed.");
    }
}
