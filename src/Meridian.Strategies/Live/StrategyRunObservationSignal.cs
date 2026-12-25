using System.Threading.Channels;

namespace Meridian.Strategies.Live;

/// <summary>
/// Says that a running run retained an observation, so it can be read again. It carries only the
/// run's identifier: the reader takes the figures from the store, as every other reader does.
/// </summary>
public sealed class StrategyRunObservationSignal
{
    private readonly Channel<string> _runs =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    internal void Retained(string runId) => _runs.Writer.TryWrite(runId);

    internal ChannelReader<string> Runs => _runs.Reader;
}
