using System.Collections.Concurrent;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;

namespace Meridian.Execution;

public sealed partial class PaperTradingGateway
{
    private readonly bool _sharedLiquidity;
    internal bool SharesLiquidity => _sharedLiquidity && !_canonicalSyntheticPricing;

    private readonly ConcurrentDictionary<string, SharedBook> _books = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SharedTicket> _tickets = new(StringComparer.Ordinal);

    // One asynchronous critical section per symbol covers admission, price resolution,
    // allocation, cancellation and amendments. The feed callback only pokes the pump.
    private sealed class SharedBook
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<SharedTicket> Working { get; } = [];
        private BboQuotePayload? _last;
        private decimal _bid;
        private decimal _ask;

        public bool Observe(BboQuotePayload quote)
        {
            if (_last is { } prior)
            {
                if (quote.Timestamp < prior.Timestamp)
                    return false;
                if (quote.Timestamp == prior.Timestamp)
                {
                    if (quote == prior)
                        return true;
                    if (!prior.IsProviderSequence || !quote.IsProviderSequence ||
                        quote.SequenceNumber <= prior.SequenceNumber || quote.StreamId != prior.StreamId ||
                        quote.Venue != prior.Venue || quote.Origin?.Feed != prior.Origin?.Feed)
                        return false;
                }
            }

            _last = quote;
            _bid = quote.BidSize;
            _ask = quote.AskSize;
            return true;
        }

        public decimal Available(OrderSide side) => side == OrderSide.Buy ? _ask : _bid;

        public void Consume(OrderSide side, decimal quantity)
        {
            if (side == OrderSide.Buy)
                _ask -= quantity;
            else
                _bid -= quantity;
        }
    }

    private sealed class SharedTicket(string id, string gatewayId, OrderRequest request, SharedBook book)
    {
        public string Id { get; } = id;
        public string GatewayId { get; } = gatewayId;
        public SharedBook Book { get; } = book;
        public OrderRequest Request { get; set; } = request;
        public bool Triggered { get; set; }
        public decimal Filled { get; private set; }
        private decimal _notional;
        private decimal _commission;
        private decimal _fees;
        private decimal _slippage;

        // Price the cumulative order, then subtract already booked cents. Flat fees,
        // floors and caps apply once even when fills occur at different prices.
        public PaperFillCostBreakdown IncrementalCosts(PaperTradingCostModel model, decimal size, decimal price, decimal multiplier)
        {
            var total = Filled + size;
            var average = (_notional + size * price) / total;
            var charges = model.Compute(total, average, null, multiplier);
            return charges with
            {
                Commission = charges.Commission - _commission,
                Fees = charges.Fees - _fees,
                SlippageCost = charges.SlippageCost - _slippage
            };
        }

        public ExecutionReport Accept(ExecutionReport slice)
        {
            Filled += slice.FilledQuantity;
            _notional += slice.FilledQuantity * slice.FillPrice!.Value;
            _commission += slice.Commission ?? 0m;
            _fees += slice.Fees ?? 0m;
            _slippage += slice.SlippageCost ?? 0m;
            var full = Filled == Request.Quantity;
            var cancel = !full && Request.TimeInForce == TimeInForce.ImmediateOrCancel;
            // A single priced cancellation carries the IOC execution and terminal
            // state atomically. The OMS extracts its fill before closing the order.
            return slice with
            {
                OrderQuantity = Request.Quantity,
                FilledQuantity = Filled,
                LastFillQuantity = slice.FilledQuantity,
                ExecutionId = Guid.NewGuid().ToString("N"),
                ReportType = full ? ExecutionReportType.Fill :
                    cancel ? ExecutionReportType.Cancelled : ExecutionReportType.PartialFill,
                OrderStatus = full ? OrderStatus.Filled :
                    cancel ? OrderStatus.Cancelled : OrderStatus.PartiallyFilled
            };
        }

        public ExecutionReport Status(ExecutionReportType type, OrderStatus status, string? reason = null) =>
            BuildReport(Request, Id, GatewayId, type, status, Filled, null, null, reason);
    }

    private string? QuoteError(PaperMarketObservation observation, string symbol)
    {
        if (observation.IsStale)
            return _freshness.BuildStaleObservationRejectReason(symbol);
        var quote = observation.Quote;
        return quote is not null && string.Equals(quote.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
            && quote.BidPrice > 0 && quote.AskPrice > quote.BidPrice && quote.BidSize > 0 && quote.AskSize > 0
            ? null : "Shared paper liquidity requires a sized, uncrossed two-sided quote for this symbol.";
    }

    private async Task<ExecutionReport> SubmitSharedAsync(OrderRequest request, string id, string gatewayId, CancellationToken ct)
    {
        var book = _books.GetOrAdd(request.Symbol, static _ => new SharedBook());
        await book.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ticket = new SharedTicket(id, gatewayId, request, book);
            if (!_tickets.TryAdd(id, ticket))
                return ticket.Status(ExecutionReportType.Rejected, OrderStatus.Rejected, "Duplicate working paper order id.");

            try
            {
                var observation = _freshness.Capture(_liveFeed, request.Symbol);
                var error = QuoteError(observation, request.Symbol);
                if (error is null && !book.Observe(observation.Quote!))
                    error = "Out-of-order or ambiguous paper quote.";
                if (error is not null && request.Type == OrderType.Market)
                    return ticket.Status(ExecutionReportType.Rejected, OrderStatus.Rejected, error);

                ExecutionReport? result = null;
                if (error is null)
                {
                    // A new submission can see the quote before the queued feed poke.
                    // Always service eligible older tickets first.
                    await MatchWorkingAsync(book, observation).ConfigureAwait(false);
                    result = await MatchSharedAsync(ticket, observation, ct).ConfigureAwait(false);
                }
                if (result is null && request.TimeInForce is TimeInForce.FillOrKill or TimeInForce.ImmediateOrCancel)
                    return ticket.Status(ExecutionReportType.Cancelled, OrderStatus.Cancelled,
                        error ?? "Insufficient executable liquidity for immediate order.");
                if (result is null || result.OrderStatus == OrderStatus.PartiallyFilled)
                    book.Working.Add(ticket);
                return result ?? BuildAcceptedReport(request, id, gatewayId);
            }
            finally
            {
                if (!book.Working.Contains(ticket))
                    _tickets.TryRemove(id, out _);
            }
        }
        finally
        {
            book.Gate.Release();
        }
    }

    private async Task EvaluateSharedAsync(string symbol)
    {
        var book = _books[symbol];
        await book.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (book.Working.Count == 0)
                return;
            var observation = _freshness.Capture(_liveFeed, symbol);
            if (QuoteError(observation, symbol) is null && book.Observe(observation.Quote!))
                await MatchWorkingAsync(book, observation).ConfigureAwait(false);
        }
        finally
        {
            book.Gate.Release();
        }
    }

    private async Task MatchWorkingAsync(SharedBook book, PaperMarketObservation observation)
    {
        foreach (var ticket in book.Working.ToArray())
        {
            var report = await MatchSharedAsync(ticket, observation, CancellationToken.None).ConfigureAwait(false);
            if (report is null)
                continue;
            if (report.OrderStatus != OrderStatus.PartiallyFilled)
                RemoveShared(ticket);
            await EmitRestingReportAsync(report, ticket.Id).ConfigureAwait(false);
        }
    }

    private async Task<ExecutionReport?> MatchSharedAsync(SharedTicket ticket, PaperMarketObservation observation, CancellationToken ct)
    {
        var request = ticket.Request;
        var match = PaperOrderMatchingPolicy.Evaluate(request.Side, request.Type, request.LimitPrice,
            request.StopPrice, ticket.Triggered, observation);
        ticket.Triggered |= match.StopTriggered;
        if (match.Outcome != PaperMatchOutcome.Filled)
            return null;

        var remaining = request.Quantity - ticket.Filled;
        var size = Math.Min(remaining, ticket.Book.Available(request.Side));
        if (size <= 0)
            return null;
        var lot = await _tradingParameters.LotSizeAsync(request.Symbol, ct).ConfigureAwait(false);
        if (lot is > 0)
            size -= size % lot.Value;
        if (size <= 0 || (request.TimeInForce == TimeInForce.FillOrKill && size < remaining))
            return null;

        var report = await BuildFillReportAsync(request with { Quantity = size }, ticket.Id, ticket.GatewayId,
            match.FillPrice!.Value, observation, ct, ticket).ConfigureAwait(false);
        if (report.OrderStatus == OrderStatus.Rejected)
            return report with { OrderQuantity = request.Quantity, FilledQuantity = ticket.Filled };

        var accepted = ticket.Accept(report);
        ticket.Book.Consume(request.Side, size);
        return accepted;
    }

    private void RemoveShared(SharedTicket ticket)
    {
        ticket.Book.Working.Remove(ticket);
        _tickets.TryRemove(ticket.Id, out _);
    }

    private async Task<ExecutionReport> ChangeSharedAsync(string id, OrderModification? change, CancellationToken ct)
    {
        if (!_tickets.TryGetValue(id, out var ticket))
            return new ExecutionReport
            {
                OrderId = id,
                Symbol = string.Empty,
                Side = OrderSide.Buy,
                ReportType = ExecutionReportType.Rejected,
                OrderStatus = OrderStatus.Rejected,
                Timestamp = DateTimeOffset.UtcNow,
                RejectReason = "Unknown working paper order."
            };

        var book = ticket.Book;
        await book.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!book.Working.Contains(ticket))
                return ticket.Status(ExecutionReportType.Rejected, OrderStatus.Rejected, "Paper order already ended.");
            if (change is null)
            {
                RemoveShared(ticket);
                return ticket.Status(ExecutionReportType.Cancelled, OrderStatus.Cancelled);
            }

            var prior = ticket.Request;
            var modified = prior with
            {
                Quantity = change.NewQuantity ?? prior.Quantity,
                LimitPrice = change.NewLimitPrice ?? prior.LimitPrice,
                StopPrice = change.NewStopPrice ?? prior.StopPrice
            };
            var error = modified.Quantity <= ticket.Filled
                ? "Modified total must exceed the quantity already filled."
                : await ValidateOrderTermsAsync(modified, ct).ConfigureAwait(false);
            if (error is not null)
                return ticket.Status(ExecutionReportType.Rejected, OrderStatus.Rejected, error);

            ticket.Request = modified;
            book.Working.Remove(ticket);
            book.Working.Add(ticket);
            EvaluateSymbol(modified.Symbol);
            return ticket.Status(ExecutionReportType.Modified, OrderStatus.Accepted);
        }
        finally
        {
            book.Gate.Release();
        }
    }
}
