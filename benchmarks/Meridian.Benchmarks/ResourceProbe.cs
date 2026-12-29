using System.Diagnostics;

namespace Meridian.Benchmarks;

internal sealed class ResourceProbe : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _sampler;
    private readonly long _allocated = GC.GetTotalAllocatedBytes(true);
    private readonly int[] _collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly TimeSpan _paused = GC.GetTotalPauseDuration();
    private long _managed, _resident;

    public ResourceProbe()
    {
        _sampler = new Thread(() =>
        {
            do
            {
                Sample();
            } while (!_stop.Token.WaitHandle.WaitOne(10));
        })
        { IsBackground = true };
        _sampler.Start();
    }

    private void Sample()
    {
        _managed = Math.Max(_managed, GC.GetTotalMemory(false));
        _process.Refresh();
        _resident = Math.Max(_resident, _process.WorkingSet64);
    }

    public sealed record Metrics(long PeakManagedBytes, long PeakWorkingSetBytes, long AllocatedBytes, int[] Collections, double PauseMs);

    public Metrics Finish()
    {
        _stop.Cancel();
        _sampler.Join();
        Sample();
        return new Metrics(_managed, _resident, GC.GetTotalAllocatedBytes(true) - _allocated,
            _collections.Select((before, generation) => GC.CollectionCount(generation) - before).ToArray(),
            (GC.GetTotalPauseDuration() - _paused).TotalMilliseconds);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _sampler.Join();
        _stop.Dispose();
        _process.Dispose();
    }
}
