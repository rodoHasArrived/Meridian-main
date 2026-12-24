using Meridian.Contracts.Configuration;
using Meridian.Core.Exceptions;
using Meridian.Core.Logging;
using Meridian.DataIntegration.Credentials;
using Meridian.Storage.Archival;

namespace Meridian.Application.Composition.Startup;

/// <summary>
/// Tells a first run from a lost configuration file. Both look like "no file", but a lost file may
/// have set production posture, so the API host starts on defaults only for a first run.
/// </summary>
/// <remarks>
/// <para>Looking for evidence creates nothing, and evidence that cannot be read counts as evidence.</para>
/// <para>Two small records keep the answer right across restarts. A start with a file leaves
/// one beside it, because the data root may be named only in that file. A start without a file leaves
/// one in the data root before anything else is written there, so the host's own output does not make
/// its next start look like a lost file. The record says nothing about saved credentials or
/// configuration copies: those need a configuration file to exist, so they always count.</para>
/// </remarks>
public static class MissingConfigurationGuard
{
    internal const string StartedWithFileSuffix = ".host-started";
    internal const string StartedWithoutFileName = ".started-without-configuration";
    private const string StartedWithFileName = ".started-with-configuration";
    private const string DataRootVariable = "MDC_DATA_ROOT";

    // Written by Meridian while it saves, sets aside or replaces an existing configuration file.
    private static readonly string[] CopySuffixes =
        [".last-known-good", ".invalid-", ".backup", ".runtime-revision.json", StartedWithFileSuffix];

    // Created before the host decides (its log), by the service supervisor before it launches the
    // host, by the seeded demo (which has its own configuration), or by the file system.
    private static readonly string[] NotEvidence =
        [
            "_logs", "postgresql", Path.Combine("runtime", "lifecycle"),
            DemoWorkspaceLayout.DemoWorkspaceFolderName, "lost+found", ".gitkeep"
        ];

    /// <summary>Allows an API host to start, and records whether it started with a configuration file.</summary>
    /// <exception cref="LostConfigurationException">The file is missing from an existing installation.</exception>
    public static void EnsureCanStart(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        configPath = Path.GetFullPath(configPath);
        if (Record(configPath) is { } evidence)
            throw new LostConfigurationException(configPath, evidence);
    }

    /// <summary>Records a collector or backfill start, which is never refused.</summary>
    public static void RecordStart(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        configPath = Path.GetFullPath(configPath);
        if (Record(configPath) is { } evidence)
            LoggingSetup.ForContext(typeof(MissingConfigurationGuard)).Warning(
                "Configuration file {ConfigPath} is missing from an existing installation ({Evidence}); this run uses defaults, and the workstation will not start until the file is restored or replaced",
                configPath, evidence);
    }

    /// <summary>Returns what shows an existing installation when the file is missing; otherwise records the start.</summary>
    private static string? Record(string configPath)
    {
        switch (Probe(configPath))
        {
            case FileState.Readable:
                RecordWithFile(configPath);
                return null;
            case FileState.Missing:
                if (FindExistingInstallation(configPath) is { } evidence)
                    return evidence;
                RecordWithoutFile(configPath);
                return null;
            default:
                return null; // Present but unreadable: loading it stops the host with the actual error.
        }
    }

    /// <summary>
    /// Describes the first sign that a configuration file existed for <paramref name="configPath"/>,
    /// or returns null. Reads only names, never content, and creates nothing.
    /// </summary>
    internal static string? FindExistingInstallation(string configPath)
        => ConfigurationDirectories(configPath).Select(directory => FindCopy(directory, configPath))
            .Concat(DataRoots(configPath).Select(FindRetainedData))
            .FirstOrDefault(evidence => evidence is not null);

    private static string? FindCopy(string directory, string configPath)
    {
        var name = Path.GetFileName(configPath);
        var own = string.Equals(directory, Path.GetDirectoryName(configPath), StringComparison.Ordinal);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var file = Path.GetFileName(entry);
                if (own && file.Equals(name, StringComparison.Ordinal))
                    return $"'{entry}' is a link to a file that does not exist";
                if (CopySuffixes.Any(suffix => file.StartsWith(name + suffix, StringComparison.OrdinalIgnoreCase)))
                    return $"'{entry}' was left by an earlier configuration file";
            }
        }
        catch (DirectoryNotFoundException) when (!Path.Exists(directory))
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"'{directory}' could not be checked for earlier configuration files ({ex.GetType().Name})";
        }

        return null;
    }

    private static string? FindRetainedData(string dataRoot)
    {
        try
        {
            var vault = new FileProviderCredentialStore(dataRoot).VaultPath;
            foreach (var path in new[] { vault, vault + ".bak" })
            {
                if (Exists(path))
                    return $"'{path}' holds saved provider credentials";
            }

            if (Exists(Path.Combine(dataRoot, StartedWithFileName)))
                return $"'{dataRoot}' was used by a host that had a configuration file";
            if (Exists(Path.Combine(dataRoot, StartedWithoutFileName)))
                return null;
            return FindFile(dataRoot) is { } file ? $"'{file}' is saved data" : null;
        }
        catch (DirectoryNotFoundException) when (!Path.Exists(dataRoot))
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"'{dataRoot}' could not be checked for saved data ({ex.GetType().Name})";
        }
    }

    private static string? FindFile(string dataRoot)
    {
        var pending = new Stack<string>([dataRoot]);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (NotEvidence.Contains(Path.GetRelativePath(dataRoot, entry), StringComparer.Ordinal))
                    continue;
                // Links are not followed: a link is something an operator or a host put there.
                if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return entry;
                pending.Push(entry);
            }
        }

        return null;
    }

    private static void RecordWithFile(string configPath)
    {
        var roots = DataRoots(configPath);
        foreach (var root in roots)
            TryWrite(() => File.Delete(Path.Combine(root, StartedWithoutFileName)), root);

        var record = configPath + StartedWithFileSuffix;
        var fallback = Path.Combine(roots[0], StartedWithFileName);
        const string content = "Meridian started with the configuration file beside this record. See docs/start/README.md.\n";
        // A mounted or packaged configuration directory is often read-only; the data root is not.
        if (File.Exists(record) || File.Exists(fallback) || TryWrite(() => AtomicFileWriter.Write(record, content), record, quiet: true))
            return;
        TryWrite(() => AtomicFileWriter.Write(fallback, content), fallback);
    }

    private static void RecordWithoutFile(string configPath)
    {
        foreach (var root in DataRoots(configPath))
        {
            var record = Path.Combine(root, StartedWithoutFileName);
            if (!File.Exists(record))
                TryWrite(() => AtomicFileWriter.Write(record,
                    "Everything saved here so far came from runs without a configuration file. See docs/start/README.md.\n"), record);
        }
    }

    private static bool TryWrite(Action write, string path, bool quiet = false)
    {
        try
        {
            write();
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return false; // Nothing to delete.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!quiet)
                LoggingSetup.ForContext(typeof(MissingConfigurationGuard)).Warning(ex,
                    "Could not update the startup record at {RecordPath}; if the configuration file is missing at a later start, that start may be judged wrongly", path);
            return false;
        }
    }

    private static string[] ConfigurationDirectories(string configPath)
    {
        // The default search looks in config/ first, then its parent; both share one data root. When the
        // file is lost from config/, the path the host reports is the one in the parent.
        var root = MeridianPathDefaults.GetConfigBaseDirectory(configPath);
        return [.. new[] { Path.GetDirectoryName(configPath)!, root, Path.Combine(root, "config") }.Distinct(StringComparer.Ordinal)];
    }

    private static string[] DataRoots(string configPath)
        => [.. new[] { Environment.GetEnvironmentVariable(DataRootVariable), null }
            .Select(configured => MeridianPathDefaults.ResolveDataRoot(configPath, configured))
            .Distinct(StringComparer.Ordinal)];

    private static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // The open itself decides: File.Exists also reports false for a file that is present but inaccessible.
    private static FileState Probe(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FileState.Readable;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileState.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileState.Unreadable;
        }
    }

    private enum FileState : byte
    {
        Missing,
        Readable,
        Unreadable
    }
}
