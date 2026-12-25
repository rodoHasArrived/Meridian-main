namespace Meridian.Execution;

public sealed partial class OrderManagementSystem
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        var started = _lifecycle.StartAsync(cancellationToken);
        return _intentNettingHistory is null ? started : StartIntentNettingAfterAsync(started, cancellationToken);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken = default) =>
        _intentNetting is null ? _lifecycle.StopAsync(cancellationToken) : StopAfterIntentNettingAsync(cancellationToken);

    private async Task StopAfterIntentNettingAsync(CancellationToken cancellationToken)
    {
        await ShutdownIntentNettingAsync().ConfigureAwait(false);
        await _lifecycle.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
