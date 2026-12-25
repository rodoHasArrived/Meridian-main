namespace Meridian.Core.Config;

/// <summary>
/// Resolves the default configuration file by searching the current directory and its ancestors.
/// This keeps host-specific working directories from hiding the repository-level config folder.
/// </summary>
public static class DefaultConfigPathResolver
{
    internal const string DefaultConfigFileName = "appsettings.json";
    internal const string ConfigDirectoryDefaultConfigFileName = "config/appsettings.json";

    public static string Resolve()
        => ResolveFrom(Environment.CurrentDirectory);

    public static string ResolveFrom(string? startDirectory)
    {
        var directory = string.IsNullOrWhiteSpace(startDirectory)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(startDirectory);

        return EnumerateCandidates(directory).FirstOrDefault(File.Exists)
            ?? Path.Combine(directory, DefaultConfigFileName);
    }

    /// <summary>Every folder the search looks in, whether or not it exists.</summary>
    internal static IEnumerable<string> EnumerateSearchedFolders(string startDirectory)
        => EnumerateCandidates(startDirectory).Select(candidate => Path.GetDirectoryName(candidate)!);

    /// <summary>
    /// Lists, in search order, every path the default search looks at when it starts in
    /// <paramref name="startDirectory"/>: <c>config/appsettings.json</c> and then
    /// <c>appsettings.json</c> in that directory and in each of its ancestors.
    /// </summary>
    public static IEnumerable<string> EnumerateCandidates(string startDirectory)
    {
        for (var current = new DirectoryInfo(startDirectory); current is not null; current = current.Parent)
        {
            yield return Path.Combine(current.FullName, "config", DefaultConfigFileName);
            yield return Path.Combine(current.FullName, DefaultConfigFileName);
        }
    }
}
