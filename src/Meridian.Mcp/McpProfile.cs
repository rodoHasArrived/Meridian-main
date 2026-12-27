namespace Meridian.Mcp;

/// <summary>Which part of the MCP surface a server process offers its client.</summary>
public enum McpProfile
{
    /// <summary>Everything: product reads plus repository tools, resources and prompts. The default.</summary>
    Developer,

    /// <summary>Only the read-only product tools that call the workstation API.</summary>
    Analyst
}

/// <summary>Reads the profile from the command line or the environment.</summary>
public static class McpProfiles
{
    public const string Argument = "--profile";
    public const string EnvironmentVariable = "MDC_MCP_PROFILE";

    /// <summary>
    /// The argument wins over the environment variable; neither means <see cref="McpProfile.Developer"/>,
    /// as before profiles existed. A missing or unknown value is refused rather than defaulted, because
    /// falling back would hand repository edit tools to a client configured not to have them.
    /// </summary>
    public static McpProfile Resolve(IReadOnlyList<string> args, string? environmentValue)
    {
        ArgumentNullException.ThrowIfNull(args);

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (string.Equals(argument, Argument, StringComparison.OrdinalIgnoreCase))
                return Parse(index + 1 < args.Count ? args[index + 1] : string.Empty, Argument);
            if (argument.StartsWith(Argument + "=", StringComparison.OrdinalIgnoreCase))
                return Parse(argument[(Argument.Length + 1)..], Argument);
        }

        return string.IsNullOrWhiteSpace(environmentValue)
            ? McpProfile.Developer
            : Parse(environmentValue, EnvironmentVariable);
    }

    private static McpProfile Parse(string value, string source) =>
        value.Trim().ToLowerInvariant() switch
        {
            "analyst" => McpProfile.Analyst,
            "developer" => McpProfile.Developer,
            _ => throw new ArgumentException($"{source} must be 'analyst' or 'developer', not '{value}'.")
        };
}
