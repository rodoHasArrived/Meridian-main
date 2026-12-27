using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Streaming;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Workstation Server-Sent Events stream. Event-driven fan-out: connections subscribe to a topic on
/// the <see cref="IQuoteStreamBroadcaster"/>, which rebuilds and coalesces each topic's snapshot once
/// per change and pushes it to every subscriber. One snapshot build is shared across all subscribers
/// of a topic, and the market-data ingestion hot path is untouched.
/// </summary>
public static partial class WorkstationEndpoints
{
    private const int StreamHeartbeatIntervalMs = 15_000;
    private const int StreamMaxSymbols = 50;
    private const int StreamMaxDetailSymbolLength = 50;

    private static void MapStreamEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        // GET /api/workstation/stream?symbols=AAPL,MSFT — SSE channel emitting `event: quotes`
        // frames with the quotes-snapshot payload for the requested symbols whenever it changes, plus
        // `event: heartbeat` frames while idle so clients can watchdog liveness (SSE comments are
        // invisible to EventSource consumers; named events without listeners are simply ignored).
        // &detail=AAPL adds that symbol's trades and order book to the same frame, so a screen shows
        // them as of the same read as its quotes.
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStream), async (HttpContext context, string? symbols, string? detail, CancellationToken ct) =>
        {
            var normalizedSymbols = NormalizeStreamSymbols(symbols);
            if (normalizedSymbols is null)
            {
                return Results.Json(
                    new { error = $"A maximum of {StreamMaxSymbols} symbols can be streamed per connection." },
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (detail is not null && (detail.Length > StreamMaxDetailSymbolLength || detail.Contains(',')))
            {
                return Results.Json(
                    new { error = "The detail parameter takes one symbol." },
                    jsonOptions,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var broadcaster = context.RequestServices.GetService<IQuoteStreamBroadcaster>();
            if (broadcaster is null)
            {
                return Results.Json(
                    new { error = "Quote stream not available" },
                    jsonOptions,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var topic = StreamTopic.Quotes(normalizedSymbols, detail);
            var subscription = broadcaster.TrySubscribe(topic, ResolveStreamSessionId(context));
            if (subscription is null)
            {
                context.Response.Headers["Retry-After"] = "5";
                return Results.Json(
                    new { error = "Too many concurrent streams for this session." },
                    jsonOptions,
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";

            try
            {
                await using (subscription)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        // Single writer: wait for the next snapshot with a heartbeat-interval timeout.
                        // When the timeout cancels the token, WaitToReadAsync throws and we write a
                        // heartbeat instead — Response.Body is never written from two paths at once, and
                        // there is no per-iteration Task.WhenAny/Task.Delay/.AsTask() allocation churn.
                        using var iteration = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        iteration.CancelAfter(StreamHeartbeatIntervalMs);

                        try
                        {
                            if (!await subscription.Reader.WaitToReadAsync(iteration.Token).ConfigureAwait(false))
                            {
                                break; // broadcaster completed the channel — the stream is done.
                            }

                            // Coalesce anything queued to the newest snapshot before writing.
                            QuotesSnapshotResponse? latest = null;
                            while (subscription.Reader.TryRead(out var snapshot))
                            {
                                latest = snapshot;
                            }

                            if (latest is not null)
                            {
                                var payload = JsonSerializer.Serialize(latest, jsonOptions);
                                await context.Response.WriteAsync($"event: quotes\ndata: {payload}\n\n", ct).ConfigureAwait(false);
                                await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // Heartbeat interval elapsed with no snapshot — keep the connection warm
                            // and give clients an observable liveness frame.
                            await context.Response.WriteAsync("event: heartbeat\ndata: {}\n\n", ct).ConfigureAwait(false);
                            await context.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Client disconnected.
            }

            return Results.Empty;
        })
        .WithName("GetWorkstationStream").RequirePermission(UserPermission.ViewMarketData)
        .Produces(200)
        .Produces(400)
        .Produces(429)
        .Produces(503);
    }

    /// <summary>
    /// Resolve the per-session identity used for the concurrent-stream cap. Falls back to an empty id
    /// (treated as unscoped / uncapped) when no logged-in operator is on the request.
    /// </summary>
    private static string ResolveStreamSessionId(HttpContext context)
    {
        return context.Items.TryGetValue(LoginSessionMiddleware.CurrentUserKey, out var user)
            && user is string userId
            && !string.IsNullOrWhiteSpace(userId)
                ? userId
                : string.Empty;
    }

    /// <summary>
    /// Trims and caps the symbol filter; returns null when the cap is exceeded and an empty string
    /// when no filter was requested (stream all tracked symbols).
    /// </summary>
    private static string? NormalizeStreamSymbols(string? symbols)
    {
        if (string.IsNullOrWhiteSpace(symbols))
        {
            return string.Empty;
        }

        var parts = symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > StreamMaxSymbols)
        {
            return null;
        }

        return string.Join(',', parts);
    }
}
