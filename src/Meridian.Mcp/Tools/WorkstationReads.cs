using System.Net;
using System.Net.Http;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Shared read path for the tools that read allowlisted workstation routes through the operator's
/// session. Every refusal and failure becomes a plain statement without the response body, so
/// server detail is never relayed and an assistant cannot mistake "not visible" for "does not exist".
/// </summary>
internal static class WorkstationReads
{
    public static async Task<string> ReadAsync(LedgerApiClient api, string subject, string route,
        IReadOnlyDictionary<string, string>? routeValues, IReadOnlyDictionary<string, string?>? query, CancellationToken ct)
    {
        try
        {
            return await api.ReadOperationsAsync(route, routeValues, query, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return $"{subject} access refused by the workstation API. The configured operator session lacks the permission or scope; no other identity was tried.";
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return $"{subject} not found or not visible to this operator. This is not evidence that the record does not exist.";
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
        catch (InvalidDataException)
        {
            return $"{subject} exceeds the MCP response size limit; narrow the filters or use the workstation.";
        }
    }
}
