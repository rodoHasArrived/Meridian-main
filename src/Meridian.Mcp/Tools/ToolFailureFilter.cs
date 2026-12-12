using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Turns the failures a caller can correct into tool errors that carry their explanation.
/// </summary>
/// <remarks>
/// The MCP host reports any exception other than <see cref="McpException"/> as
/// "An error occurred invoking '&lt;tool&gt;'." with no detail. That hides which argument was
/// refused and why, so an assistant can only guess or abandon the tool. Two failure classes are
/// safe and useful to explain:
/// <list type="bullet">
/// <item>An <see cref="ArgumentException"/>: the tools raise it for an argument they refuse, with a
/// message written for the caller. It never carries data the caller did not send.</item>
/// <item>A <see cref="WorkstationSessionConfigurationException"/>: names the setting to correct and
/// never its value.</item>
/// </list>
/// Every other exception keeps the host's opaque message, so file-system paths, process output and
/// server responses are not relayed. The result is still a tool error, never a successful answer.
/// </remarks>
public static class ToolFailureFilter
{
    /// <summary>The filter to register with <c>AddCallToolFilter</c>.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Explain(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            try
            {
                return await next(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (Describe(error) is { } explanation)
            {
                throw new McpException(explanation);
            }
        };

    /// <summary>The explanation relayed for <paramref name="error"/>, or null when it must stay opaque.</summary>
    public static string? Describe(Exception error) => error switch
    {
        // .NET appends "(Parameter 'name')" to the message, which names the argument to correct.
        ArgumentException argument => $"Invalid argument. {argument.Message} Nothing was read or changed.",
        WorkstationSessionConfigurationException configuration =>
            $"The MCP server has no usable workstation operator session. {configuration.Message} Nothing was read.",
        // Reflection-invoked tools surface their own exception wrapped once.
        System.Reflection.TargetInvocationException { InnerException: { } inner } => Describe(inner),
        _ => null,
    };
}
