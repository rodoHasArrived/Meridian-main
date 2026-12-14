using System.Net;
using System.Net.Http;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Shared read path for the tools that read workstation routes through the operator's session.
/// Every refusal and failure becomes a plain statement without the response body, so server detail
/// is never relayed and an assistant cannot mistake "not visible" for "does not exist", or an
/// unconfigured or unreachable workstation for an empty result.
/// </summary>
/// <remarks>
/// Invalid arguments are not handled here: they stay <see cref="ArgumentException"/>s, which
/// <see cref="ToolFailureFilter"/> reports to the caller as a tool error carrying the message.
/// </remarks>
internal static class WorkstationReads
{
    public static Task<string> ReadAsync(LedgerApiClient api, string subject, string route,
        IReadOnlyDictionary<string, string>? routeValues, IReadOnlyDictionary<string, string?>? query, CancellationToken ct) =>
        ExplainAsync(subject, () => api.ReadOperationsAsync(route, routeValues, query, ct), ct);

    /// <summary>
    /// Runs one workstation read and states each failure in terms of <paramref name="subject"/>.
    /// </summary>
    /// <param name="subject">What was asked for, capitalized, for example "Trial balance".</param>
    /// <param name="read">The read. It may only sign in and issue a GET; the timeout statement tells the caller a repeat is safe.</param>
    /// <param name="ct">The caller's token. Its cancellation propagates; only the HTTP client's own timeout is reported as a statement.</param>
    /// <param name="notFound">Optional statement for HTTP 404 when the tool can say more precisely what is absent.</param>
    /// <param name="tooLarge">Optional statement for a response over the MCP size limit.</param>
    public static async Task<string> ExplainAsync(string subject, Func<Task<string>> read, CancellationToken ct,
        string? notFound = null, string? tooLarge = null)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (WorkstationSessionConfigurationException error)
        {
            return $"{subject} unavailable: the MCP server has no usable workstation operator session. {error.Message} Nothing was read, so nothing can be inferred about the data.";
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return $"{subject} access refused by the workstation API. The configured operator session lacks the permission or scope; no identity other than the configured operator was tried.";
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return notFound ?? $"{subject} not found or not visible to this operator. This is not evidence that the record does not exist.";
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.BadRequest)
        {
            return $"{subject} request was rejected by the workstation API as invalid (HTTP 400). Check the identifiers and filters.";
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.ServiceUnavailable)
        {
            return $"{subject} unavailable: the workstation has not configured the service that answers it (HTTP {(int)error.StatusCode!.Value}). Nothing can be inferred from its absence.";
        }
        catch (HttpRequestException error) when (error.StatusCode.HasValue)
        {
            return $"{subject} unavailable: workstation API returned HTTP {(int)error.StatusCode.Value}.";
        }
        catch (HttpRequestException)
        {
            return $"{subject} unavailable: cannot reach the configured workstation API.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a cancellation the caller never requested.
            return $"{subject} unavailable: the workstation API did not answer before the MCP client timeout. No data was returned. The call only signs in and reads, so repeating it is safe.";
        }
        catch (InvalidDataException)
        {
            return tooLarge ?? $"{subject} exceeds the MCP response size limit; narrow the filters or use the workstation.";
        }
    }
}
