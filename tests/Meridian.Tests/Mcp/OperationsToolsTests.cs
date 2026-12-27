using System.Net;
using System.Net.Http;
using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// The operations tools let an assistant investigate attention items, breaks, close readiness,
/// Security Master records and the audit trail. They must only ever read allowlisted routes with the
/// operator's session, refuse filters the server would silently ignore, and never relay server
/// detail or turn "not visible" into "does not exist".
/// </summary>
public sealed class OperationsToolsTests
{
    private static readonly Guid Account = Guid.Parse("6f1d2a8e-3c4b-4b8e-9a51-0c2d7e3f9b10");
    private static readonly Guid Security = Guid.Parse("0b9e0c71-5a2f-4d3e-8c6b-7f1a2e3d4c5b");
    private static readonly Guid Book = Guid.Parse("a8d4c2e1-9b7f-4e6d-8c5b-3a2f1e0d9c8b");

    [Fact]
    public async Task EveryTool_IssuesOneSessionGetToItsAllowlistedRoute()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        await tools.GetOperatorInboxAsync(Account.ToString());
        await tools.GetSetupReadinessAsync();
        await tools.GetPageReadinessAsync(" /accounting/close ");
        await tools.GetFeatureCapabilitiesAsync();
        await tools.ListReconciliationBreaksAsync(status: "open", fundAccountId: "acct-7", ledgerBookId: Book.ToString(), assignee: "ops lead");
        await tools.GetReconciliationBreakAsync("brk:2026-12-01#7");
        await tools.GetReconciliationBreakHistoryAsync("brk-7");
        await tools.GetCloseReadinessAsync(Account.ToString());
        await tools.SearchSecurityMasterAsync("ACME & Co", take: 10, activeOnly: false);
        await tools.GetSecurityMasterRecordAsync(Security.ToString());
        await tools.GetSecurityMasterHistoryAsync(Security.ToString(), take: 5);
        await tools.SearchAuditTrailAsync(searchText: "override", objectKind: "order", fromUtc: DateTimeOffset.Parse("2026-12-01T09:00:00+02:00"), limit: 20);
        await tools.ListInvestigationsAsync();
        await tools.GetInvestigationChangesAsync(" inv-0123456789ab ");

        handler.Requests.Should().HaveCount(14);
        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(request => request.Cookie.StartsWith("mdc-session=", StringComparison.Ordinal));
        handler.Requests.Should().OnlyContain(request => !request.HasAuthorization);
        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            $"/api/workstation/operator/inbox?fundAccountId={Account:D}",
            "/api/workstation/setup-assistant",
            "/api/workstation/setup-assistant/page-readiness?page=%2Faccounting%2Fclose",
            "/api/workstation/settings/feature-capabilities",
            $"/api/workstation/reconciliation/break-queue?status=Open&fundAccountId=acct-7&ledgerBookId={Book:D}&assignee=ops%20lead",
            "/api/workstation/reconciliation/break-queue/brk%3A2026-12-01%237",
            "/api/workstation/reconciliation/break-queue/brk-7/audit",
            $"/api/fund-accounts/{Account:D}/close-readiness",
            "/api/workstation/security-master/securities?query=ACME%20%26%20Co&take=10&activeOnly=false",
            $"/api/workstation/security-master/securities/{Security:D}",
            $"/api/workstation/security-master/securities/{Security:D}/history?take=5",
            "/api/execution/audit/search?searchText=override&objectKind=Order&fromUtc=2026-12-01T07%3A00%3A00.0000000%2B00%3A00&limit=20",
            "/api/workstation/operator/investigations",
            "/api/workstation/operator/investigations/inv-0123456789ab/freshness");
    }

    [Theory]
    [InlineData("")]
    [InlineData("../inbox")]
    [InlineData("inv/1")]
    public async Task GetInvestigationChanges_RefusesAnIdentifierThatIsNotAnInvestigationId(string investigationId)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        var read = () => tools.GetInvestigationChangesAsync(investigationId);

        await read.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task BlankOptionalFilters_AreTreatedAsAbsent_LikeEveryOtherOptionalFilter()
    {
        // Clients often send "" for an optional argument left empty. status and objectKind used to
        // reject it as an unsupported value while team, assignee and the others ignored it.
        var handler = new RecordingHandler(HttpStatusCode.OK, "[]");
        var tools = CreateTools(handler);

        await tools.ListReconciliationBreaksAsync(status: "", team: " ");
        await tools.SearchAuditTrailAsync(searchText: "override", objectKind: " ");

        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            "/api/workstation/reconciliation/break-queue",
            "/api/execution/audit/search?searchText=override&limit=100");
    }

    [Fact]
    public async Task Tools_RefuseFiltersTheServerWouldIgnore_WithoutCallingIt()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "[]");
        var tools = CreateTools(handler);

        // The break queue answers an unknown status with every break, and the audit search
        // answers an unknown kind with nothing; both would mislead, so neither reaches the API.
        (await Assert.ThrowsAsync<ArgumentException>(() => tools.ListReconciliationBreaksAsync(status: "Opn")))
            .Message.Should().Contain("Open, InReview, Resolved, Dismissed, SignedOff");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.SearchAuditTrailAsync(objectKind: "Trade"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetCloseReadinessAsync("not-a-guid"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetPageReadinessAsync("accounting"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetSecurityMasterRecordAsync(Guid.Empty.ToString()));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakAsync("../other"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakAsync("brk\n7"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.SearchSecurityMasterAsync(" "));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.SearchSecurityMasterAsync("ACME", take: 101));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tools.SearchAuditTrailAsync(limit: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.SearchAuditTrailAsync(
            fromUtc: DateTimeOffset.Parse("2026-12-02T00:00:00Z"), toUtc: DateTimeOffset.Parse("2026-12-01T00:00:00Z")));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void ToolFilterVocabularies_MatchTheServerEnums()
    {
        OperationsTools.BreakStatuses.Should().BeEquivalentTo(Enum.GetNames<ReconciliationBreakQueueStatus>());
        OperationsTools.AuditObjectKinds.Should().BeEquivalentTo(Enum.GetNames<AuditTrailObjectKindDto>());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "access refused")]
    [InlineData(HttpStatusCode.NotFound, "not evidence that the record does not exist")]
    [InlineData(HttpStatusCode.BadRequest, "rejected by the workstation API as invalid")]
    [InlineData(HttpStatusCode.NotImplemented, "Nothing can be inferred from its absence")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "HTTP 503")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Failures_AreStatedWithoutRelayingTheResponseBody(HttpStatusCode status, string expected)
    {
        var tools = CreateTools(new RecordingHandler(status, "sensitive backend stack trace"));

        var result = await tools.GetReconciliationBreakAsync("brk-7");

        result.Should().Contain("Reconciliation break").And.Contain(expected).And.NotContain("sensitive");
    }

    [Fact]
    public async Task Unreachable_Api_IsReportedAsUnavailable()
    {
        var tools = CreateTools(new ThrowingHandler());

        (await tools.GetOperatorInboxAsync()).Should().Be("Operator inbox unavailable: cannot reach the configured workstation API.");
    }

    [Fact]
    public async Task OversizedResponse_IsRefusedWithGuidanceToNarrow()
    {
        var tools = CreateTools(new RecordingHandler(HttpStatusCode.OK, new string('x', 1_048_577)));

        (await tools.ListReconciliationBreaksAsync()).Should().Contain("exceeds the MCP response size limit; narrow the filters");
    }

    [Theory]
    [InlineData(" ..")]
    [InlineData(".. ")]
    [InlineData("\u00A0..")]
    [InlineData(" . ")]
    public async Task BreakTools_RefuseADotSegmentHiddenByWhitespace_WithoutCallingTheServer(string breakId)
    {
        // The identifier is trimmed before it is sent, so " .." would reach the URL as ".." and the
        // HTTP client would collapse break-queue/../audit into a route that is not allowlisted.
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakAsync(breakId));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakHistoryAsync(breakId));

        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("taxonomy")]
    [InlineData(" Taxonomy ")]
    public async Task GetReconciliationBreak_RefusesTheTaxonomyRouteName_WithoutCallingTheServer(string breakId)
    {
        // break-queue/taxonomy is a sibling route; as an identifier it would return the case
        // taxonomy presented as one break.
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = CreateTools(handler);

        (await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakAsync(breakId)))
            .Message.Should().Contain("list_reconciliation_breaks");
        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetReconciliationBreakHistoryAsync(breakId));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task OperationsRead_RefusesRoutesOutsideTheAllowlistAndIncompleteRouteValues()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var api = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => api.ReadOperationsAsync(
            "api/workstation/reconciliation/break-queue/{breakId}/resolve", new Dictionary<string, string> { ["breakId"] = "b" }, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => api.ReadOperationsAsync(
            "api/workstation/reconciliation/break-queue/{breakId}", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => api.ReadOperationsAsync(
            "api/workstation/reconciliation/break-queue/{breakId}", new Dictionary<string, string> { ["runId"] = "r" }, null, CancellationToken.None));

        handler.Requests.Should().BeEmpty();
        LedgerApiClient.OperationsReadRoutes.Should().NotContain(route =>
            route.EndsWith("/resolve", StringComparison.Ordinal) || route.EndsWith("/assign", StringComparison.Ordinal) ||
            route.EndsWith("/sign-off", StringComparison.Ordinal) || route.Contains("/bulk", StringComparison.Ordinal));
    }

    [Fact]
    public void OperationsTools_ExposeTheDocumentedToolSet()
    {
        typeof(OperationsTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .Should().BeEquivalentTo(
                "get_operator_inbox", "get_setup_readiness", "get_page_readiness", "get_feature_capabilities", "list_reconciliation_breaks", "get_reconciliation_break",
                "get_reconciliation_break_history", "get_close_readiness", "search_security_master",
                "get_security_master_record", "get_security_master_history", "search_audit_trail",
                "list_investigations", "get_investigation_changes");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "access refused")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Nothing can be inferred from its absence")]
    public async Task SetupReadiness_AnUnreadablePlanIsStated_NeverReportedAsReady(HttpStatusCode status, string expected)
    {
        var tools = CreateTools(new RecordingHandler(status, "{\"capabilities\":[{\"status\":\"Ready\"}]}"));

        var result = await tools.GetSetupReadinessAsync();

        result.Should().Contain("Setup readiness").And.Contain(expected)
            .And.NotContain("Ready", "a refused or unavailable plan must not relay any readiness");
    }

    private static OperationsTools CreateTools(HttpMessageHandler handler) => new(CreateClient(handler));

    private static LedgerApiClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") }, new("synthetic-operator", "synthetic-password"));

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Cookie, bool HasAuthorization);

    private sealed class RecordingHandler(HttpStatusCode status, string content = "[]") : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
            {
                var login = new HttpResponseMessage(HttpStatusCode.OK);
                login.Headers.Add("Set-Cookie", $"mdc-session={new string('A', 64)}; Path=/; HttpOnly");
                return Task.FromResult(login);
            }
            Requests.Add(new(request.Method, request.RequestUri, request.Headers.GetValues("Cookie").Single(), request.Headers.Authorization is not null));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("connection refused");
    }
}
