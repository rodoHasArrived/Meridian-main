#if WINDOWS
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.Services;

public sealed class StrategyPromotionApiClientTests
{
    private const string Evaluation =
        """
        {"runId":"run-1","sourceMode":"backtest","targetMode":"paper","isEligible":true,"sharpeRatio":1.2,
         "maxDrawdownPercent":0.05,"totalReturn":0.1,"reason":"Eligible.",
         "checklistItems":["RISK_CONTROLS_REVIEWED"],"citableEvidenceReferences":["evidence://evidence-vault/ev-1"]}
        """;

    [Fact]
    public async Task Evaluate_ReadsTheSharedRouteAndNamedRunModes()
    {
        string? path = null;
        var client = Client(request =>
        {
            path = request.RequestUri!.AbsolutePath;
            return Json(HttpStatusCode.OK, Evaluation);
        });

        var response = await client.EvaluateAsync("run-1");

        path.Should().Be("/api/promotion/evaluate/run-1");
        response.Failure.Should().BeNull();
        response.Evaluation!.TargetMode.Should().Be(RunType.Paper);
        response.Evaluation.ChecklistItems.Should().Equal("RISK_CONTROLS_REVIEWED");
    }

    [Fact]
    public async Task Evaluate_ForAnotherRun_IsRefused()
    {
        var response = await Client(_ => Json(HttpStatusCode.OK, Evaluation)).EvaluateAsync("run-2");

        response.Evaluation.Should().BeNull();
        response.Failure.Should().Contain("does not match this run");
    }

    [Theory]
    [InlineData(400, """{"success":false,"reason":"Evidence is missing for RISK_CONTROLS_REVIEWED."}""", "Evidence is missing for RISK_CONTROLS_REVIEWED.")]
    [InlineData(403, "", "Your account cannot do this. Strategy promotion needs permission to manage strategies.")]
    [InlineData(400, "<html>bad</html>", "The server refused the approval and gave no reason.")]
    public async Task Approve_Refused_GivesTheServersReason(int status, string body, string expected)
    {
        var response = await Client(_ => Json((HttpStatusCode)status, body))
            .ApproveAsync(new PromotionApprovalRequest("run-1"));

        response.Decision.Should().BeNull();
        response.Failure.Should().Be(expected);
        response.Unconfirmed.Should().BeFalse();
    }

    [Fact]
    public async Task Approve_WithoutAnAnswer_IsUnconfirmedRatherThanRefused()
    {
        var failed = await Client(_ => Json(HttpStatusCode.BadGateway, "")).ApproveAsync(new PromotionApprovalRequest("run-1"));
        var dropped = await Client(_ => throw new HttpRequestException("reset")).ApproveAsync(new PromotionApprovalRequest("run-1"));

        failed.Unconfirmed.Should().BeTrue();
        dropped.Unconfirmed.Should().BeTrue();
        dropped.Failure.Should().Contain("may have been recorded");
    }

    [Fact]
    public async Task Approve_SendsTheItemReviewsAndReturnsTheDecision()
    {
        string? sent = null;
        var client = Client(request =>
        {
            sent = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Created, """{"success":true,"promotionId":"p-1","newRunId":"paper-1","reason":"Promoted."}""");
        });

        var response = await client.ApproveAsync(new PromotionApprovalRequest("run-1")
        {
            ChecklistReviews = [new PromotionChecklistReview("RISK_CONTROLS_REVIEWED", "evidence://evidence-vault/ev-1", "Limits match.")]
        });

        response.Decision!.NewRunId.Should().Be("paper-1");
        using var body = JsonDocument.Parse(sent!);
        body.RootElement.GetProperty("checklistReviews")[0].GetProperty("note").GetString().Should().Be("Limits match.");
    }

    private static StrategyPromotionApiClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new ApiClientService(new StubFactory(respond)));

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
#endif
