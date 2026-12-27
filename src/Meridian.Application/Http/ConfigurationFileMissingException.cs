namespace Meridian.Application.UI;

/// <summary>An operation needs the configuration file, which has not been created yet.</summary>
public sealed class ConfigurationFileMissingException : FileNotFoundException
{
    /// <summary>What an operator can do about it. Contains no path, so it is safe to return to API clients.</summary>
    public const string OperatorMessage =
        "This needs a configuration file, and Meridian is running without one. " +
        "Create one, for example with --quickstart, restart Meridian and try again.";

    public ConfigurationFileMissingException(string configPath, Exception innerException)
        : base(OperatorMessage, configPath, innerException)
    {
    }
}
