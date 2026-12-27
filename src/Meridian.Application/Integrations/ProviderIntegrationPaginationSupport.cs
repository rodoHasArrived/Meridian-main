using Meridian.Contracts.Integrations;

namespace Meridian.Application.Integrations;

/// <summary>
/// States which declared pagination a REST run actually follows. A run fetches further pages only
/// from a cursor it can both read and send; any other declaration would fetch the first page, stop
/// without an error, and leave a partial population that reads as complete.
/// </summary>
public static class ProviderIntegrationPaginationSupport
{
    /// <summary>
    /// Null when a REST run follows the declared pagination to the end; otherwise why it cannot.
    /// </summary>
    public static string? DescribeUnsupported(EndpointDefinitionDto endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        // Drafts arrive as hand-edited JSON, so the block can be absent. A run reads it on every page.
        if (endpoint.Pagination is not { } pagination)
            return $"Endpoint '{endpoint.EndpointKey}' has no pagination block. Declare None when the response is never paged.";

        switch (pagination.Type)
        {
            case ProviderIntegrationPaginationTypeDto.None:
                return null;

            case ProviderIntegrationPaginationTypeDto.Cursor:
                if (string.IsNullOrWhiteSpace(pagination.CursorPath))
                {
                    return $"Endpoint '{endpoint.EndpointKey}' declares cursor pagination without a cursor path, " +
                        "so the next page could never be found and only the first page would be fetched.";
                }

                if (string.IsNullOrWhiteSpace(pagination.CursorParam))
                {
                    return $"Endpoint '{endpoint.EndpointKey}' declares cursor pagination without a cursor parameter, " +
                        "so the next page could not be requested.";
                }

                return null;

            default:
                return $"Endpoint '{endpoint.EndpointKey}' declares {pagination.Type} pagination, which REST runs do not follow. " +
                    "Only the first page would be fetched, so this source cannot be read through a REST run yet.";
        }
    }

    /// <summary>
    /// True when a retained page shows whether another page followed: no paging at all, or a cursor
    /// that can be read from the response. Sending the cursor back is a run's concern, not this one's.
    /// </summary>
    public static bool CanDetectFurtherPages(EndpointDefinitionDto endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.Pagination is { } pagination && pagination.Type switch
        {
            ProviderIntegrationPaginationTypeDto.None => true,
            ProviderIntegrationPaginationTypeDto.Cursor => !string.IsNullOrWhiteSpace(pagination.CursorPath),
            _ => false
        };
    }
}
