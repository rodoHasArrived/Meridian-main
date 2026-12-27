using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Meridian.Core.IO;

namespace Meridian.QuantScript.Runtime;

/// <summary>Builds a private mount, user, PID, IPC and network namespace for one worker.</summary>
internal static class LinuxWorkerSandbox
{
    public const string DataRoot = "/data";

    public static ProcessStartInfo Wrap(ProcessStartInfo worker, QuantScriptOptions options)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
            throw new InvalidOperationException("QuantScript requires Linux with Bubblewrap for sandboxed execution.");

        if (!string.IsNullOrWhiteSpace(options.WorkerDotNetHostPath))
            throw new InvalidOperationException("Sandboxed workers must use the host's installed .NET runtime.");

        var sandbox = new ProcessStartInfo("/usr/bin/bwrap")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/"
        };
        sandbox.Environment.Clear();
        void Add(params string[] args)
        {
            foreach (var arg in args)
                sandbox.ArgumentList.Add(arg);
        }

        // --args reads to EOF before Bubblewrap can fork. The parent holds stdin open until
        // the launcher has joined its cgroup. No user text is passed on the command line.
        Add("--args", "0", "--unshare-user", "--unshare-all", "--disable-userns", "--as-pid-1",
            "--new-session", "--die-with-parent", "--cap-drop", "ALL", "--clearenv",
            "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--dir", DataRoot,
            "--setenv", "HOME", "/tmp", "--setenv", "DOTNET_EnableDiagnostics", "0",
            "--setenv", "DOTNET_ROOT", "/dotnet", "--setenv", "DOTNET_PROCESSOR_COUNT", "2");

        var data = new RootedPathGuard(options.DefaultDataRoot);
        foreach (var relative in options.WorkerDataFiles)
        {
            var parts = relative.Split('/');
            if (!relative.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                parts.Any(part => part.StartsWith('.') || part.StartsWith('_')))
                throw new InvalidOperationException("Only market-data JSONL files can be mounted.");
            var file = data.ResolvePath(parts);
            if (!File.Exists(file))
                throw new InvalidOperationException("A selected market-data file is missing or is a directory.");
            Add("--ro-bind", file, DataRoot + "/" + relative);
        }

        foreach (var dir in new[] { "/lib", "/lib64", "/usr/lib", "/usr/lib64" })
            if (Directory.Exists(dir))
                Add("--ro-bind", dir, dir);

        // Mount runtime and binaries only. Never expose the application directory, the user's
        // profile, the host data root, or configuration files adjacent to the sidecar.
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../.."));
        foreach (var name in new[] { "host", "shared", "dotnet" })
            Add("--ro-bind", Path.Combine(dotnet, name), "/dotnet/" + name);
        foreach (var file in Directory.EnumerateFiles(worker.WorkingDirectory, "*.dll"))
            Bind(file);

        void Bind(string file)
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Worker binaries must not be symbolic links.");
            Add("--ro-bind", file, "/worker/" + Path.GetFileName(file));
        }

        var dllLaunch = worker.ArgumentList[0] == "exec";
        if (!dllLaunch)
        {
            Bind(worker.FileName);
            Bind(worker.FileName + ".deps.json");
            Bind(worker.FileName + ".runtimeconfig.json");
        }
        else
        {
            Bind(worker.ArgumentList[2]);
            Bind(worker.ArgumentList[4]);
        }

        Add("--chdir", "/worker", "--remount-ro", "/", "--",
            dllLaunch ? "/dotnet/dotnet" : "/worker/" + Path.GetFileName(worker.FileName));
        foreach (var argument in worker.ArgumentList)
            Add(Path.IsPathFullyQualified(argument) ? "/worker/" + Path.GetFileName(argument) : argument);
        return sandbox;
    }

    /// <summary>
    /// Runs <paramref name="start"/> on the one launcher thread that lives as long as the host.
    /// </summary>
    /// <remarks>
    /// <c>--die-with-parent</c> arms <c>PR_SET_PDEATHSIG</c> in the outer Bubblewrap process. Linux
    /// delivers that signal when the <em>thread</em> that forked it exits, not when the host process
    /// does. A thread-pool thread can retire while the worker is still running, which SIGKILLs a
    /// healthy sandbox (exit 137 with no result). Forking only from a thread that never exits keeps
    /// the intended meaning: the sandbox dies with the host process and at no other time.
    /// </remarks>
    public static Task<T> LaunchAsync<T>(Func<T> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var launched = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Launcher.Value.Add(() =>
        {
            try
            {
                launched.SetResult(start());
            }
            catch (Exception ex)
            {
                launched.SetException(ex);
            }
        });
        return launched.Task;
    }

    private static readonly Lazy<BlockingCollection<Action>> Launcher = new(() =>
    {
        var queue = new BlockingCollection<Action>();
        var thread = new Thread(() =>
        {
            foreach (var launch in queue.GetConsumingEnumerable())
                launch();
        })
        {
            IsBackground = true,
            Name = "QuantScript sandbox launcher"
        };
        thread.Start();
        return queue;
    });
}

/// <summary>One delegated cgroup v2 per sandbox. Linux counts threads against pids.max.</summary>
internal sealed class WorkerCgroup(ILogger logger) : IDisposable
{
    private string? _path;

    public void Attach(Process process, QuantScriptOptions options)
    {
        var parent = new RootedPathGuard("/sys/fs/cgroup").ResolvePath(options.LinuxCgroup.Split('/'));
        if (!File.Exists(Path.Combine(parent, "cgroup.controllers")))
            throw new InvalidOperationException("QuantScript needs a delegated cgroup v2 subtree.");

        var path = Path.Combine(parent, $"worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _path = path;
        // Never create ordinary files when a controller is absent.
        void Set(string name, string value)
        {
            using var file = new FileStream(Path.Combine(path, name), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            file.Write(System.Text.Encoding.ASCII.GetBytes(value));
        }

        Set("memory.max", options.MaxWorkerMemoryBytes.ToString(CultureInfo.InvariantCulture));
        Set("memory.swap.max", "0");
        Set("pids.max", checked(64 + options.MaxWorkerProcessCount).ToString(CultureInfo.InvariantCulture));
        // Throttle aggregate CPU to at most one core and the configured budget per wall timeout.
        var quota = Math.Min(100000L, 100000L * options.MaxWorkerCpuTimeSeconds / options.RunTimeoutSeconds);
        Set("cpu.max", FormattableString.Invariant($"{quota} 100000"));
        Set("cgroup.procs", process.Id.ToString(CultureInfo.InvariantCulture));
    }

    public void Dispose()
    {
        if (_path is null)
            return;
        try
        {
            Directory.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove QuantScript worker cgroup {Cgroup}", _path);
        }
    }
}
