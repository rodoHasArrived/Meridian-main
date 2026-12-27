using System.Threading.Channels;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

public sealed record CorporateActionRefreshRequest(Guid SecurityId, string Ticker)
{
    internal static CorporateActionRefreshRequest? ForActiveTicker(
        Guid securityId, IReadOnlyList<SecurityIdentifierDto> identifiers, DateTimeOffset asOf)
    {
        var active = identifiers.Where(identifier =>
            identifier.Kind == SecurityIdentifierKind.Ticker && !string.IsNullOrWhiteSpace(identifier.Value)
            && identifier.ValidFrom <= asOf && (identifier.ValidTo is null || identifier.ValidTo > asOf)).ToArray();
        var primary = active.Where(identifier => identifier.IsPrimary).ToArray();
        // CUSIPs and ambiguous aliases must never be sent to a ticker endpoint.
        var candidates = primary.Length > 0 ? primary : active;
        return candidates.Length == 1 ? new(securityId, candidates[0].Value.Trim()) : null;
    }
}

public interface ICorporateActionRefreshAdapter
{
    Task RefreshAsync(CorporateActionRefreshRequest request, CancellationToken ct);
}

public interface ICorporateActionRefreshQueue
{
    bool TryEnqueue(CorporateActionRefreshRequest request);
}

/// <summary>
/// Best-effort, bounded FIFO for committed amendments. No scheduled pulls, durable delivery
/// guarantees or backpressure on the canonical write. A single consumer owns every attempt.
/// </summary>
internal sealed class CorporateActionRefreshQueue : ICorporateActionRefreshQueue, IDisposable, IAsyncDisposable
{
    private readonly Channel<CorporateActionRefreshRequest> _requests =
        Channel.CreateBounded<CorporateActionRefreshRequest>(new BoundedChannelOptions(128) { SingleReader = true });
    private readonly ICorporateActionRefreshAdapter _adapter;
    private readonly ILogger<CorporateActionRefreshQueue> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenRegistration _shutdown;
    private readonly Task _consumer;
    private int _pending;
    private int _disposed;

    public CorporateActionRefreshQueue(
        ICorporateActionRefreshAdapter adapter,
        ILogger<CorporateActionRefreshQueue> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        _adapter = adapter;
        _logger = logger;
        _shutdown = lifetime?.ApplicationStopping.Register(Stop) ?? default;
        // A lazy singleton can first be resolved inside a request. Do not retain its ambient scope.
        var ct = _stopping.Token;
        using (ExecutionContext.SuppressFlow())
        {
            _consumer = Task.Run(() => ConsumeAsync(ct));
        }
    }

    public bool TryEnqueue(CorporateActionRefreshRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Interlocked.Increment(ref _pending);
        if (_requests.Writer.TryWrite(request))
        {
            return true;
        }

        Interlocked.Decrement(ref _pending);
        return false;
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _adapter.RefreshAsync(request, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Provider exceptions may contain request URLs. Keep credentials out of logs.
                    _logger.LogWarning("Corporate action refresh failed for {SecurityId} ({FailureType})",
                        request.SecurityId, ex.GetType().Name);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop reports outstanding work before signaling cancellation.
        }
    }

    private void Stop()
    {
        _requests.Writer.TryComplete();
        var remaining = Volatile.Read(ref _pending);
        if (!_stopping.IsCancellationRequested && remaining > 0)
        {
            _logger.LogWarning("Stopping with {PendingCount} pending corporate action refresh request(s)", remaining);
        }

        _stopping.Cancel();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _shutdown.Dispose();
            Stop();
            _stopping.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdown.DisposeAsync().ConfigureAwait(false);
        _requests.Writer.TryComplete();
        try
        {
            await _consumer.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Stop();
        }
        finally
        {
            _stopping.Dispose();
        }
    }
}
