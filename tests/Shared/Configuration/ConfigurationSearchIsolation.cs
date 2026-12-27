using System.Runtime.CompilerServices;

namespace Meridian.Tests.Shared.Configuration;

/// <summary>
/// A developer's own configuration file, or one another test writes to the working directory, would
/// count as an earlier installation. Tests that need the search name its directory themselves.
/// </summary>
internal static class ConfigurationSearchIsolation
{
    [ModuleInitializer]
    internal static void Isolate()
        => Meridian.Core.Config.NewInstallationDefaults.SearchDirectory =
            Path.Combine(Path.GetTempPath(), $"meridian-no-configuration-{Guid.NewGuid():N}");
}
