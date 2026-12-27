using Meridian.Contracts.Configuration;
using Meridian.Core.Config;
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
/// one beside it, because the data root may be named only in that file, and one naming the file in each
/// data root outside its directory, because the whole directory may be lost. A start without a file leaves
/// one in the data root before anything else is written there, so the host's own output does not make
/// its next start look like a lost file. The record says nothing about saved credentials or
/// configuration copies: those need a configuration file to exist, so they always count.</para>
/// <para>When the missing path is the default one, the file may have been lost from any place the
/// default search looks, so all of them are checked. A directory above the starting one may hold
/// anything, so there only names that Meridian itself writes count, not every file under <c>data</c>.</para>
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
            DemoWorkspaceLayout.DemoWorkspaceFolderName, "lost+found", ".gitkeep", StartedWithoutFileName
        ];

    // Every host that has served from a data root leaves this there.
    private static readonly string CatalogManifest = Path.Combine("_catalog", "manifest.json");

    private const string MissingFilePrefix = "Missing configuration file: ";
    private const string UsedFilePrefix = "Configuration file: ";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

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

    /// <summary>
    /// Records a one-shot command that starts without a file on a new installation, before it can save
    /// anything, so that data it saves (an import, for example) does not stop the first host start.
    /// Never refuses or warns. Dispose the result when the command ends: that withdraws the record
    /// again when the command saved nothing.
    /// </summary>
    public static IDisposable RecordCommand(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        configPath = Path.GetFullPath(configPath);
        return new CommandRecord(Probe(configPath) == FileState.Missing && FindExistingInstallation(configPath) is null
            ? RecordWithoutFile(configPath, quiet: true)
            : []);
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
    {
        var searched = SearchedPaths(configPath);
        var directories = ConfigurationDirectories(configPath);
        var dataRoots = DataRoots(configPath);
        var elsewhere = searched.Where(path => !directories.Contains(Path.GetDirectoryName(path)!, PathComparer)).ToArray();
        return directories.Select(directory => FindCopy(directory, Path.GetFileName(configPath), searched))
            .Concat(dataRoots.Select(root => FindRetainedData(root, searched)))
            .Concat(elsewhere.Select(FindCopyElsewhere))
            .Concat(elsewhere.SelectMany(DataRoots).Except(dataRoots, PathComparer).Select(root => FindDataElsewhere(root, searched)))
            .FirstOrDefault(evidence => evidence is not null);
    }

    /// <summary>The paths where the missing file could have been: one, unless the default search chose it.</summary>
    private static string[] SearchedPaths(string configPath)
        => PathComparer.Equals(configPath, Path.GetFullPath(DefaultConfigPathResolver.Resolve()))
            ? [.. DefaultConfigPathResolver.EnumerateCandidates(Path.GetDirectoryName(configPath)!)]
            : [configPath];

    private static string? FindCopy(string directory, string name, string[] searched)
    {
        try
        {
            return FindCopyByListing(directory, name, searched);
        }
        catch (DirectoryNotFoundException) when (!Path.Exists(directory))
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"'{directory}' could not be checked for earlier configuration files ({ex.GetType().Name})";
        }
    }

    private static string? FindCopyByListing(string directory, string name, string[] searched)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var file = Path.GetFileName(entry);
            if (searched.Contains(entry, StringComparer.Ordinal))
                return $"'{entry}' is a link to a file that does not exist";
            if (CopySuffixes.Any(suffix => file.StartsWith(name + suffix, StringComparison.OrdinalIgnoreCase)))
                return $"'{entry}' was left by an earlier configuration file";
        }

        return null;
    }

    /// <summary>Checks a place above the starting directory, which may well be one that only its owner can list.</summary>
    private static string? FindCopyElsewhere(string candidate)
    {
        try
        {
            return FindCopyByListing(Path.GetDirectoryName(candidate)!, Path.GetFileName(candidate), [candidate]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not listable, not a directory, or not there. The exact names can still be asked for.
        }

        try
        {
            return new[] { string.Empty }.Concat(CopySuffixes).Select(suffix => candidate + suffix).FirstOrDefault(Exists) is { } path
                ? $"'{path}' was left by an earlier configuration file"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"'{candidate}' could not be checked ({ex.GetType().Name})";
        }
    }

    /// <summary>
    /// Looks in a data root above the starting directory for what only Meridian writes. One that cannot
    /// be read is passed over, because a <c>data</c> directory there may belong to anything.
    /// </summary>
    private static string? FindDataElsewhere(string dataRoot, string[] searched)
    {
        try
        {
            if (FindRecordedUse(dataRoot, searched) is { } use)
                return use;
            if (Exists(Path.Combine(dataRoot, StartedWithoutFileName)))
                return null;
            return new[] { StartedWithFileName, CatalogManifest }.Select(name => Path.Combine(dataRoot, name)).FirstOrDefault(Exists) is { } path
                ? $"'{path}' is saved data"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Finds what a data root holds only when one of the searched configuration files existed.</summary>
    private static string? FindRecordedUse(string dataRoot, string[] searched)
    {
        var vault = new FileProviderCredentialStore(dataRoot).VaultPath;
        foreach (var path in new[] { vault, vault + ".bak" })
        {
            if (Exists(path))
                return $"'{path}' holds saved provider credentials";
        }

        // A record that names only other files does not override the record of a start without this one.
        // It still counts as saved data where no such record exists.
        var record = Path.Combine(dataRoot, StartedWithFileName);
        return Exists(record) && (ReadUsedFiles(record) is not { Length: > 0 } used || used.Intersect(searched, PathComparer).Any())
            ? $"'{record}' was left by a host that had a configuration file"
            : null;
    }

    /// <summary>Returns the configuration files a record names, or null when it cannot be read.</summary>
    private static string[]? ReadUsedFiles(string record)
    {
        try
        {
            return [.. File.ReadLines(record)
                .Where(static line => line.StartsWith(UsedFilePrefix, StringComparison.Ordinal))
                .Select(static line => line[UsedFilePrefix.Length..])];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindRetainedData(string dataRoot, string[] searched)
    {
        try
        {
            if (FindRecordedUse(dataRoot, searched) is { } use)
                return use;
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
        {
            var withoutFile = Path.Combine(root, StartedWithoutFileName);
            if (File.Exists(withoutFile) && IsAbout(withoutFile, configPath))
                TryWrite(() => File.Delete(withoutFile), withoutFile);
        }

        // A data root inside the file's own directory is lost with it, so a record there adds nothing.
        foreach (var root in roots.Where(root => !IsInside(root, Path.GetDirectoryName(configPath)!)))
            RecordUse(root, configPath);

        var record = configPath + StartedWithFileSuffix;
        const string content = "Meridian started with the configuration file beside this record. See docs/start/README.md.\n";
        // A mounted or packaged configuration directory is often read-only; the data root is not.
        if (File.Exists(record) || TryWrite(() => AtomicFileWriter.Write(record, content), record, quiet: true))
            return;
        RecordUse(roots[0], configPath);
    }

    /// <summary>Adds the configuration file to the record in a data root, unless the record already names it.</summary>
    private static void RecordUse(string dataRoot, string configPath)
    {
        // The seeded demo's configuration is generated, and it can share the data root through MDC_DATA_ROOT.
        if (Path.GetFileName(Path.GetDirectoryName(configPath)) == DemoWorkspaceLayout.DemoWorkspaceFolderName)
            return;
        var record = Path.Combine(dataRoot, StartedWithFileName);
        var used = File.Exists(record) ? ReadUsedFiles(record) : [];
        // One that cannot be read, or that names nothing, already counts for every configuration file.
        if (used is null || (used.Length == 0 && File.Exists(record)) || used.Contains(configPath, PathComparer))
            return;
        var content = string.Concat(used.Append(configPath).Select(static path => $"{UsedFilePrefix}{path}\n")) +
            "Meridian started here with each of these files. See docs/start/README.md.\n";
        TryWrite(() => AtomicFileWriter.Write(record, content), record);
    }

    private static bool IsInside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    /// <summary>
    /// Whether the start that left this record would have used <paramref name="configPath"/>, had it
    /// existed. Another configuration, such as the seeded demo's, can share the data root through
    /// <c>MDC_DATA_ROOT</c> and must not withdraw it. A record that cannot be read is withdrawn.
    /// </summary>
    private static bool IsAbout(string record, string configPath)
    {
        try
        {
            var line = File.ReadLines(record).FirstOrDefault();
            if (line?.StartsWith(MissingFilePrefix, StringComparison.Ordinal) != true)
                return true;
            var missing = line[MissingFilePrefix.Length..];
            return !Path.IsPathFullyQualified(missing)
                || PathComparer.Equals(missing, configPath)
                || DefaultConfigPathResolver.EnumerateCandidates(Path.GetDirectoryName(missing) ?? missing).Contains(configPath, PathComparer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Returns the data roots that did not have the record yet.</summary>
    private static string[] RecordWithoutFile(string configPath, bool quiet = false)
    {
        var content = $"{MissingFilePrefix}{configPath}\n" +
            "Everything saved here so far came from runs without that file. See docs/start/README.md.\n";
        return [.. DataRoots(configPath).Where(root =>
        {
            var record = Path.Combine(root, StartedWithoutFileName);
            return !File.Exists(record) && TryWrite(() => AtomicFileWriter.Write(record, content), record, quiet);
        })];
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

    private sealed class CommandRecord(string[] roots) : IDisposable
    {
        public void Dispose()
        {
            foreach (var root in roots)
                TryWrite(() =>
                {
                    if (FindFile(root) is null)
                        File.Delete(Path.Combine(root, StartedWithoutFileName));
                }, root, quiet: true);
        }
    }

    private enum FileState : byte
    {
        Missing,
        Readable,
        Unreadable
    }
}
