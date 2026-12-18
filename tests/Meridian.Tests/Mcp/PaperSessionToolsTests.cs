using System.Net;
using System.Net.Http;
using System.Reflection;
using FluentAssertions;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// The paper-session tools let an assistant find a paper session and explain what its fills cost. They
/// must only issue allowlisted GETs with the operator's session, keep the session identifier inside one
/// path segment, and state failures without relaying server detail.
/// </summary>
public sealed class PaperSessionToolsTests
{
    [Fact]
    public async Task EveryTool_IssuesOneSessionGetToItsAllowlistedRoute()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new PaperSessionTools(CreateClient(handler));

        await tools.ListPaperSessionsAsync();
        await tools.GetPaperSessionTcaAsync(" paper:2026-12#1 ");

        handler.Requests.Should().HaveCount(2);
        handler.Requests.Should().OnlyContain(request => request.Method == HttpMethod.Get);
        handler.Requests.Should().OnlyContain(request => request.Cookie.StartsWith("mdc-session=", StringComparison.Ordinal));
        handler.Requests.Select(request => request.Uri.PathAndQuery).Should().Equal(
            "/api/execution/sessions",
            "/api/execution/sessions/paper%3A2026-12%231/tca");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("../other")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("sess\n1")]
    public async Task Tca_RefusesIdentifiersOutsideOneSegment_WithoutCallingTheApi(string sessionId)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var tools = new PaperSessionTools(CreateClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => tools.GetPaperSessionTcaAsync(sessionId));

        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "access refused")]
    [InlineData(HttpStatusCode.NotFound, "not evidence that the record does not exist")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Failures_AreStatedWithoutRelayingTheResponseBody(HttpStatusCode status, string expected)
    {
        var tools = new PaperSessionTools(CreateClient(new RecordingHandler(status, "sensitive backend stack trace")));

        var result = await tools.GetPaperSessionTcaAsync("paper-1");

        result.Should().StartWith("Paper session transaction cost analysis").And.Contain(expected).And.NotContain("sensitive");
    }

    [Fact]
    public void PaperSessionRoutes_AreReadOnlyAndAllowlisted()
    {
        var routes = LedgerApiClient.OperationsReadRoutes
            .Where(route => route.StartsWith("api/execution/sessions", StringComparison.Ordinal))
            .ToArray();

        routes.Should().BeEquivalentTo(PaperSessionTools.SessionsRoute, PaperSessionTools.SessionTcaRoute);
        routes.Should().NotContain(route => route.Contains("create", StringComparison.OrdinalIgnoreCase)
            || route.Contains("close", StringComparison.OrdinalIgnoreCase)
            || route.Contains("financing", StringComparison.OrdinalIgnoreCase)
            || route.Contains("replay", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PaperSessionTools_ExposeTheDocumentedToolSet()
    {
        var names = typeof(PaperSessionTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .ToArray();
        names.Should().BeEquivalentTo("list_paper_sessions", "get_paper_session_tca");

        var root = FindRepoRoot();
        var readme = File.ReadAllText(Path.Combine(root, "src/Meridian.Mcp/README.md"));
        var table = readme[readme.IndexOf("#### Paper-session tool routing", StringComparison.Ordinal)..];
        var context = File.ReadAllText(Path.Combine(root, ".claude/skills/_shared/project-context.md"));
        foreach (var name in names)
        {
            table.Split('\n').Count(line => line.StartsWith('|') && line.Contains($"| `{name}` |", StringComparison.Ordinal))
                .Should().Be(1, "the routing table should have exactly one row for {0}", name);
            context.Should().Contain($"`{name}`");
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static LedgerApiClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") }, new("synthetic-operator", "synthetic-password"));

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Cookie);

    private sealed class RecordingHandler(HttpStatusCode status, string content) : HttpMessageHandler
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
            Requests.Add(new(request.Method, request.RequestUri, request.Headers.GetValues("Cookie").Single()));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }
}
