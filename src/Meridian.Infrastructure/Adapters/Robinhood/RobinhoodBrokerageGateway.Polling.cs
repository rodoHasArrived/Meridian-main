using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Http;
using Microsoft.Extensions.Logging;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Infrastructure.Adapters.Robinhood;

public sealed partial class RobinhoodBrokerageGateway
{
    // ── Working-order poll ────────────────────────────────────────────────

    private void StartOrderPoll()
    {
        if (!_pollOptions.Enabled)
            return;
        lock (_pollLifecycle)
        {
            if (_pollCancellation is not null)
                return;
            var cancellation = new CancellationTokenSource();
            _pollCancellation = cancellation;
            _pollTask = Task.Run(() => RunOrderPollAsync(cancellation.Token), CancellationToken.None);
        }
    }

    private async Task StopOrderPollAsync()
    {
        CancellationTokenSource? cancellation;
        Task pollTask;
        lock (_pollLifecycle)
        {
            cancellation = _pollCancellation;
            pollTask = _pollTask;
            _pollCancellation = null;
            _pollTask = Task.CompletedTask;
        }

        if (cancellation is null)
            return;
        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await pollTask.ConfigureAwait(false);
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task RunOrderPollAsync(CancellationToken ct)
    {
        var delay = _pollOptions.Interval;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
                var cycle = await PollWorkingOrdersOnceAsync(ct).ConfigureAwait(false);
                delay = cycle.Interrupted is null ? _pollOptions.Interval : NextBackoff(delay);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The loop is the only observer of working orders; it must outlive any one cycle.
                _logger.LogWarning(ex, "Robinhood working-order poll cycle failed; retrying after backoff");
                delay = NextBackoff(delay);
            }
        }
    }

    private TimeSpan NextBackoff(TimeSpan current)
    {
        var doubled = TimeSpan.FromTicks(Math.Max(current.Ticks, _pollOptions.Interval.Ticks) * 2);
        return doubled < _pollOptions.MaxBackoff ? doubled : _pollOptions.MaxBackoff;
    }

    /// <summary>
    /// Re-reads working orders once and publishes a report for each whose status or cumulative
    /// filled quantity changed. Throttling, an authorization failure or a transport failure ends
    /// the cycle early so the caller can back off; orders not reached are read first next time.
    /// </summary>
    internal async Task<RobinhoodOrderPollCycle> PollWorkingOrdersOnceAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_connected)
            return new RobinhoodOrderPollCycle(0, 0, null);

        // Every alias of a chain maps to the same instance; least recently read goes first so a
        // request ceiling smaller than the working book still reaches every order.
        var working = _orderChains.Values.Distinct()
            .Where(static chain => !IsTerminal(chain.Snapshot.Status))
            .OrderBy(static chain => chain.LastPollSequence)
            .Take(_pollOptions.MaxOrdersPerCycle)
            .ToArray();
        if (working.Length == 0)
            return new RobinhoodOrderPollCycle(0, 0, null);

        using var client = CreateHttpClient();
        int read = 0, published = 0;
        foreach (var chain in working)
        {
            ct.ThrowIfCancellationRequested();
            // A cancel or replacement holding the gate reads and publishes the order itself.
            if (!await chain.OperationGate.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                continue;
            try
            {
                // An unconfirmed replacement is settled only by explicit reconciliation; the
                // predecessor snapshot says nothing about the successor.
                if (chain.HasUnconfirmedReplacement || IsTerminal(chain.Snapshot.Status))
                    continue;

                var (observed, interruption) = await ReadOrderForPollAsync(client, chain, ct).ConfigureAwait(false);
                if (interruption is not null)
                    return new RobinhoodOrderPollCycle(read, published, interruption);
                chain.LastPollSequence = Interlocked.Increment(ref _pollSequence);
                read++;
                if (observed is null)
                    continue;

                var previous = chain.Snapshot;
                var merged = MergeObservation(previous, observed);
                // A missing or impossible cumulative fill is not evidence of anything. Keep the
                // last trusted snapshot and read again instead of publishing a guessed execution.
                if (merged.FilledQuantity is not { } filled || filled < 0m
                    || merged.Quantity > 0m && filled > merged.Quantity
                    || filled > 0m && merged.AverageFillPrice is not > 0m)
                {
                    _logger.LogWarning(
                        "Robinhood order {OrderHash} returned incomplete execution fields; no report was published.",
                        Sha256Digest.ComputeUtf8(chain.ActiveBrokerId));
                    continue;
                }

                chain.Snapshot = merged;
                if (merged.Status == previous.Status && filled == (previous.FilledQuantity ?? 0m))
                    continue;
                await PublishAsync(BuildOrderReport(chain, merged), ct).ConfigureAwait(false);
                published++;
            }
            finally
            {
                chain.OperationGate.Release();
            }
        }

        return new RobinhoodOrderPollCycle(read, published, null);
    }

    private async Task<(OrderSnapshot? Snapshot, string? Interruption)> ReadOrderForPollAsync(
        HttpClient client, OrderChain chain, CancellationToken ct)
    {
        var orderId = chain.ActiveBrokerId;
        // The submission response does not retain which API the order belongs to. Until a read
        // has established it, try the equity route and fall back to the option route on 404.
        var segments = chain.Snapshot.Option is not null ? PollOptionRoute
            : chain.Snapshot.Equity is not null ? PollEquityRoute
            : PollEitherRoute;
        try
        {
            foreach (var segment in segments)
            {
                using var response = await client.GetAsync(
                    $"{BaseUrl}/{segment}/{Uri.EscapeDataString(orderId)}/", ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    continue;
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    return (null, "throttled");
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    return (null, "unauthorized");
                if (!response.IsSuccessStatusCode)
                    return (null, $"status {(int)response.StatusCode}");

                var snapshot = segment == "orders"
                    ? await response.Content.ReadFromJsonAsync(
                        RobinhoodBrokerageSerializerContext.Default.RobinhoodOrderResponse, ct).ConfigureAwait(false) is { } equity
                        ? ToOrderSnapshot(equity) : null
                    : await response.Content.ReadFromJsonAsync(
                        RobinhoodBrokerageSerializerContext.Default.RobinhoodOptionOrderResponse, ct).ConfigureAwait(false) is { } option
                        ? ToOrderSnapshot(option) : null;
                // A body naming another order is not an observation of this one.
                return (snapshot is not null && string.Equals(snapshot.Id, orderId, StringComparison.Ordinal)
                    ? snapshot : null, null);
            }

            return (null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning("Robinhood failed to poll order {OrderHash} ({FailureType}).",
                Sha256Digest.ComputeUtf8(orderId), ex.GetType().Name);
            return (null, "transport failure");
        }
    }

    private static readonly string[] PollEquityRoute = ["orders"];
    private static readonly string[] PollOptionRoute = ["options/orders"];
    private static readonly string[] PollEitherRoute = ["orders", "options/orders"];
}
