using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Meridian.Contracts.Api;

namespace Meridian.Wpf.Tests.Support;

/// <summary>
/// A brokerage book behind the HTTP client. Like the host, it gives every position a key that
/// names one read of the book.
/// </summary>
internal sealed class FakePositionBook(params ExecutionPositionDetailResponse[] positions) : HttpMessageHandler, IHttpClientFactory
{
    public const string Account = "0f8fad5bd9cb469fa16570867728950e";

    public ExecutionPositionDetailResponse[] Positions { get; set; } = positions;
    public string Observation { get; set; } = "read-1";
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>When set, a read answers with this status and no positions.</summary>
    public HttpStatusCode? Failure { get; set; }

    public Func<Task>? BeforeAction { get; set; }
    public int ReadCount { get; private set; }
    public List<string> ActionKeys { get; } = [];

    public static ExecutionPositionDetailResponse Position(string symbol, decimal quantity, decimal unrealisedPnl) =>
        new(
            PositionKey: string.Empty,
            Symbol: symbol,
            UnderlyingSymbol: symbol,
            ProductDescription: symbol,
            TradeId: symbol,
            Quantity: quantity,
            AverageCostBasis: 100m,
            MarketPrice: 101m,
            MarketValue: quantity * 101m,
            UnrealisedPnl: unrealisedPnl,
            RealisedPnl: 0m,
            AssetClass: "equity",
            Side: quantity < 0m ? "Sell" : "Buy");

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post)
        {
            var action = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            ActionKeys.Add(action.GetProperty("positionKey").GetString()!);
            if (BeforeAction is { } beforeAction)
            {
                await beforeAction();
            }

            return Json(new { status = "Submitted", message = "ok" });
        }

        ReadCount++;
        var snapshot = new ExecutionBlotterSnapshotResponse(
            Positions.Select(position => position with { PositionKey = $"{Account}/{position.Symbol}-{Observation}" }).ToArray(),
            IsBrokerBacked: true,
            IsLive: false,
            Source: "Test broker",
            StatusMessage: "Showing test positions.",
            AsOf: DateTimeOffset.UnixEpoch);
        if (Gate is not null)
        {
            await Gate.Task.WaitAsync(cancellationToken);
        }

        return Failure is { } failure ? new HttpResponseMessage(failure) : Json(snapshot);
    }

    private static HttpResponseMessage Json<T>(T body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
