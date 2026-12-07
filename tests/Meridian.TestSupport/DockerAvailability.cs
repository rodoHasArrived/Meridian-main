using System.IO.Pipes;

namespace Meridian.TestSupport;

/// <summary>
/// The one Docker probe for database-backed test attributes. Each suite's skip attribute used
/// to carry its own copy because the helpers were file-scoped.
/// </summary>
public static class DockerAvailability
{
    /// <summary>
    /// Whether a local Docker engine endpoint is present: the <c>docker_engine</c> named pipe on
    /// Windows, <c>/var/run/docker.sock</c> elsewhere. Any failure to probe counts as unavailable,
    /// so a test attribute can call this from its constructor without throwing.
    /// </summary>
    public static bool IsDockerAvailable()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var pipe = new NamedPipeClientStream(".", "docker_engine", PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(250);
                return pipe.IsConnected;
            }

            return File.Exists("/var/run/docker.sock");
        }
        catch
        {
            return false;
        }
    }
}
