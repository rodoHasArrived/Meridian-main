using System.IO.Pipes;

namespace Meridian.TestSupport;

/// <summary>
/// The one Docker probe for database-backed test attributes. Each suite's skip attribute used
/// to carry its own copy because the helpers were file-scoped.
/// </summary>
public static class DockerAvailability
{
    // xUnit constructs database attributes during discovery, even for filtered runs.
    // Share the pipe wait across a burst of attributes without making a transient
    // failure (or success) apply to every suite for the lifetime of the host.
    private static readonly object ProbeLock = new();
    private static long _nextProbeAt = long.MinValue;
    private static bool _available;

    /// <summary>
    /// Whether a local Docker engine endpoint is present: the <c>docker_engine</c> named pipe on
    /// Windows, <c>/var/run/docker.sock</c> elsewhere. Any failure to probe counts as unavailable,
    /// so a test attribute can call this from its constructor without throwing.
    /// </summary>
    public static bool IsDockerAvailable()
    {
        if (!OperatingSystem.IsWindows())
            return File.Exists("/var/run/docker.sock");

        lock (ProbeLock)
        {
            if (Environment.TickCount64 >= _nextProbeAt)
            {
                _available = ProbeWindowsEngine();
                _nextProbeAt = Environment.TickCount64 + 2000;
            }

            return _available;
        }
    }

    private static bool ProbeWindowsEngine()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", "docker_engine", PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(250);
            return pipe.IsConnected;
        }
        catch
        {
            return false;
        }
    }
}
