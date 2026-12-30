using FluentAssertions;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Core.Config;

/// <summary>
/// Guards the config hot-reload disposal path used during operator-session shutdown.
/// </summary>
public sealed class ConfigWatcherTests
{
    [Fact]
    public async Task DisposeAsync_SessionShutdown_PreventsPendingDebounceCallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-config-watcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(configPath, "{}");

        try
        {
            var callbackCount = 0;
            var clock = new HeldClock();
            await using var watcher = new ConfigWatcher(configPath, TimeSpan.FromMilliseconds(200), clock);
            watcher.ConfigChanged += _ => Interlocked.Increment(ref callbackCount);
            watcher.Start();

            await File.WriteAllTextAsync(configPath, """{"DataSource":"Synthetic"}""");
            // Wait for the actual file event. The timer cannot expire while the test is descheduled.
            var pending = await clock.Armed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await watcher.DisposeAsync();

            clock.Disposed.Should().BeTrue();
            pending(); // A previously queued callback may still arrive after timer disposal.

            callbackCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DisposeAsync_DrainsAnAlreadyRunningCallback()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "appsettings.json");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await File.WriteAllTextAsync(path, "{}");
            var clock = new HeldClock();
            await using var watcher = new ConfigWatcher(path, null, clock);
            watcher.ConfigChanged += _ =>
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            watcher.Start();
            await File.WriteAllTextAsync(path, """{"DataSource":"Synthetic"}""");
            var dispatch = await clock.Armed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            dispatch();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var shutdown = watcher.DisposeAsync().AsTask();
            shutdown.IsCompleted.Should().BeFalse();
            release.Set();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
            root.Delete(true);
        }
    }

    private sealed class HeldClock : TimeProvider
    {
        public TaskCompletionSource<Action> Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new HeldTimer(this, () => callback(state));

        private sealed class HeldTimer(HeldClock clock, Action callback) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                    clock.Armed.TrySetResult(callback);
                return !clock.Disposed;
            }

            public void Dispose() => clock.Disposed = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
