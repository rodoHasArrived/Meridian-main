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

    // ── Connection state ──────────────────────────────────────────────────

    private readonly Lock _connectionStateGate = new();
    private string? _connectedAccountNumber;
    private long _connectionGeneration;
    private bool _generationHealthy;
    private long _lastCompletedPollTicks;
    private volatile string? _pollFailureReason;
    private volatile string? _lastPollInterruption;

    /// <summary>
    /// True while executions can be observed: connected, and the working-order poll completed a
    /// cycle within <see cref="RobinhoodOrderPollOptions.StaleAfter"/> without the broker
    /// rejecting the access token. Always true while connected when the poll is turned off,
    /// because the operator has then chosen to route without fill observation.
    /// </summary>
    public bool IsExecutionStreamHealthy => UnhealthyReason is null;

    /// <summary>Why executions cannot currently be observed; null when they can.</summary>
    public string? UnhealthyReason
    {
        get
        {
            if (!_connected)
                return "The Robinhood gateway is not connected.";
            if (!_pollOptions.Enabled)
                return null;
            if (_pollFailureReason is { } failure)
                return failure;
            var sinceCompleted = _timeProvider.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastCompletedPollTicks);
            if (sinceCompleted <= _pollOptions.StaleAfter.Ticks)
                return null;
            var cause = _lastPollInterruption is { } interruption ? $" Last interruption: {interruption}." : string.Empty;
            return $"No working-order poll has completed in the last {_pollOptions.StaleAfter.TotalSeconds:0.#} seconds.{cause}";
        }
    }

    /// <summary>
    /// Robinhood has one trading environment, so the scope is the connected account alone. Null
    /// until a connection has verified the account.
    /// </summary>
    public string? VerifiedDispatchAccountId => IsConnected ? _connectedAccountNumber : null;

    public string? ScopeIdentity => _connected && _connectedAccountNumber is { Length: > 0 } account
        ? $"live:{account}"
        : null;

    /// <summary>
    /// Changes on every successful connection and whenever fill observation is lost or regained,
    /// so evidence gathered under one epoch is never applied in another.
    /// </summary>
    public long ConnectionGeneration
    {
        get
        {
            lock (_connectionStateGate)
            {
                var healthy = IsExecutionStreamHealthy;
                if (_generationHealthy != healthy)
                {
                    _generationHealthy = healthy;
                    _connectionGeneration++;
                }

                return _connectionGeneration;
            }
        }
    }

    private void BeginConnection(string accountNumber)
    {
        lock (_connectionStateGate)
        {
            _connectedAccountNumber = accountNumber;
            // The account read that verified the token stands in for a first completed cycle.
            _pollFailureReason = null;
            _lastPollInterruption = null;
            Interlocked.Exchange(ref _lastCompletedPollTicks, _timeProvider.GetUtcNow().UtcTicks);
            _connectionGeneration++;
        }
    }

    private void EnsureFillsObservable(string operation)
    {
        if (UnhealthyReason is { } reason)
            throw new InvalidOperationException(
                $"Robinhood {operation} is blocked because order executions cannot be observed: {reason}");
    }

    private RobinhoodOrderPollCycle CompletePollCycle(int read, int published, string? interruption)
    {
        if (interruption is null)
        {
            _pollFailureReason = null;
            _lastPollInterruption = null;
            Interlocked.Exchange(ref _lastCompletedPollTicks, _timeProvider.GetUtcNow().UtcTicks);
        }
        else
        {
            _lastPollInterruption = interruption;
            // A rejected token is not transient: block at once instead of waiting out the window.
            if (interruption == PollUnauthorized)
                _pollFailureReason = "Robinhood rejected the access token; renew ROBINHOOD_ACCESS_TOKEN and reconnect.";
        }

        return new RobinhoodOrderPollCycle(read, published, interruption);
    }

    /// <summary>
    /// With no order to read, a cycle proves nothing about the token. After a rejection, the
    /// account read is the evidence that authorization works again.
    /// </summary>
    private async Task<string?> ProbeAuthorizationAsync(CancellationToken ct)
    {
        try
        {
            using var client = CreateHttpClient();
            using var response = await client.GetAsync($"{BaseUrl}/accounts/", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? null
                : response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden ? PollUnauthorized
                : response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ? PollThrottled
                : $"status {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return PollTransportFailure;
        }
    }

    private const string PollUnauthorized = "unauthorized";
    private const string PollThrottled = "throttled";
    private const string PollTransportFailure = "transport failure";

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
            .Where(static chain => !OrderStatusFacts.IsTerminal(chain.Snapshot.Status))
            .OrderBy(static chain => chain.LastPollSequence)
            .Take(_pollOptions.MaxOrdersPerCycle)
            .ToArray();
        if (working.Length == 0)
            return CompletePollCycle(0, 0,
                _pollFailureReason is null ? null : await ProbeAuthorizationAsync(ct).ConfigureAwait(false));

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
                if (chain.HasUnconfirmedReplacement || OrderStatusFacts.IsTerminal(chain.Snapshot.Status))
                    continue;

                var (observed, interruption) = await ReadOrderForPollAsync(client, chain, ct).ConfigureAwait(false);
                if (interruption is not null)
                    return CompletePollCycle(read, published, interruption);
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

        return CompletePollCycle(read, published, null);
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
                    return (null, PollThrottled);
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    return (null, PollUnauthorized);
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
            return (null, PollTransportFailure);
        }
    }

    private static readonly string[] PollEquityRoute = ["orders"];
    private static readonly string[] PollOptionRoute = ["options/orders"];
    private static readonly string[] PollEitherRoute = ["orders", "options/orders"];
}
