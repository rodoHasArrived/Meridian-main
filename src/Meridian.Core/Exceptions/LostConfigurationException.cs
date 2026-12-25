namespace Meridian.Core.Exceptions;

/// <summary>
/// The configuration file does not exist, but saved data shows that this installation had one.
/// </summary>
public sealed class LostConfigurationException : MeridianException
{
    /// <summary>The configuration path that does not exist.</summary>
    public string ConfigPath { get; }

    public LostConfigurationException(string configPath, string evidence)
        : base($"Configuration file '{configPath}' is missing, but this is not a new installation: {evidence}. " +
               "The host will not start on defaults, because the lost file may have set production posture, " +
               "credential ownership or other protections. Restore the file from a backup and start again. " +
               "To start fresh on purpose, create a new configuration file at that path from appsettings.sample.json, " +
               "or run --quickstart, which writes config/appsettings.json under the current directory. State the " +
               "deployment mode again if this was a production host.")
    {
        ConfigPath = configPath;
    }
}
