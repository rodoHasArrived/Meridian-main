namespace Meridian.Mcp.Services;

/// <summary>
/// The MCP process has no usable workstation operator session: the API origin or the session
/// credentials are missing or malformed, or sign-in did not issue a usable session cookie.
/// </summary>
/// <remarks>
/// Messages name the setting to correct and never carry a setting's value, so they are safe to
/// relay to an MCP client. Deriving from <see cref="InvalidOperationException"/> keeps existing
/// callers that catch the base type working.
/// </remarks>
public sealed class WorkstationSessionConfigurationException(string message) : InvalidOperationException(message);
