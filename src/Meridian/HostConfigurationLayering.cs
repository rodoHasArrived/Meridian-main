using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using Meridian.Core.Config;

namespace Meridian;

/// <summary>
/// Places the Meridian configuration file in the host's ASP.NET configuration so the documented
/// precedence holds for sections the host binds directly (for example <c>ApiHost</c>,
/// <c>Execution:Brokerage</c>, <c>PaperTrading</c>, <c>RegTMargin</c>, <c>QuantLab</c>):
/// defaults and <c>appsettings*.json</c>, then the Meridian file, then environment variables, then
/// command-line arguments. File edits still apply only after a host restart.
/// </summary>
internal static class HostConfigurationLayering
{
    /// <summary>
    /// Adds <paramref name="configPath"/> after every other file source and before the
    /// unprefixed environment-variable and command-line sources, so those keep overriding it.
    /// </summary>
    public static JsonConfigurationSource AddConfigFileBelowOverrides(IConfigurationBuilder configuration, string configPath)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        var source = new JsonConfigurationSource
        {
            Path = configPath,
            Optional = true,
            ReloadOnChange = false
        };
        source.ResolveFileProvider();

        var sources = configuration.Sources;
        sources.Insert(InsertionIndex(sources), source);
        return source;
    }

    /// <summary>
    /// Adds the settings a new installation starts with below every other source. For a host
    /// started before its configuration file exists.
    /// </summary>
    public static void AddNewInstallationDefaults(IConfigurationBuilder configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = NewInstallationDefaults.HostSettings });
    }

    private static int InsertionIndex(IList<IConfigurationSource> sources)
    {
        // Directly after the last file source (appsettings.json, appsettings.{Env}.json, user
        // secrets), so the Meridian file overrides those defaults ...
        for (var i = sources.Count - 1; i >= 0; i--)
        {
            if (sources[i] is FileConfigurationSource)
                return i + 1;
        }

        // ... otherwise before the first unprefixed environment-variable or command-line source.
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is CommandLineConfigurationSource
                || sources[i] is EnvironmentVariablesConfigurationSource { Prefix: null or "" })
                return i;
        }

        return sources.Count;
    }

    /// <summary>
    /// Returns the keys set in the Meridian file that a later source (an environment variable or
    /// command-line argument) replaces. Only key names are returned, never values.
    /// </summary>
    public static IReadOnlyList<string> FindOverriddenFileKeys(IConfigurationRoot configuration, IConfigurationSource fileSource)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(fileSource);

        var providers = configuration.Providers.ToList();
        var fileIndex = providers.FindIndex(provider =>
            provider is FileConfigurationProvider fileProvider && ReferenceEquals(fileProvider.Source, fileSource));
        if (fileIndex < 0)
            return [];

        var later = providers.Skip(fileIndex + 1).ToArray();
        return LeafKeys(providers[fileIndex], parentPath: null)
            .Where(key => later.Any(provider => provider.TryGet(key, out _)))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> LeafKeys(IConfigurationProvider provider, string? parentPath)
    {
        foreach (var segment in provider.GetChildKeys([], parentPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = parentPath is null ? segment : ConfigurationPath.Combine(parentPath, segment);
            var children = provider.GetChildKeys([], path).Any();
            if (!children)
            {
                yield return path;
                continue;
            }

            foreach (var child in LeafKeys(provider, path))
                yield return child;
        }
    }
}
