using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using FluentAssertions;
using Meridian.Mcp;
using Meridian.Mcp.Services;
using Meridian.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Meridian.Tests.Mcp;

/// <summary>
/// What an MCP client actually receives when a tool fails. The host hides every exception except
/// the ones <see cref="ToolFailureFilter"/> explains, so these tests call the tools through a real
/// client and the host's own composition instead of invoking the tool methods directly.
/// </summary>
public sealed class ToolFailureFilterTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-mcp-host-{Guid.NewGuid():N}");
    private readonly CancellationTokenSource _stop = new();
    private readonly StubHandler _handler = new();
    private ServiceProvider? _services;
    private McpClient? _client;
    private Task? _serverRun;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "Meridian.sln"), string.Empty);
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new RepoPathService(_root));
        services.AddSingleton<RepoEditPlanRegistry>();
        services.AddSingleton<RepoNavigationCatalog>();
        services.AddSingleton(new LedgerApiClient(
            new HttpClient(_handler) { BaseAddress = new Uri("http://localhost:8080/") },
            new LedgerApiCredentials(sessionToken: new string('a', 64))));
        services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithMeridianSurface();
        _services = services.BuildServiceProvider();
        _serverRun = _services.GetRequiredService<McpServer>().RunAsync(_stop.Token);

        // A transport fault must fail the test, not hang the run.
        _stop.CancelAfter(TimeSpan.FromMinutes(2));
        _client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            cancellationToken: _stop.Token);
    }

    [Fact]
    public async Task RefusedFilterValue_ReachesTheClientWithTheAcceptedValues_AndNeverReachesTheApi()
    {
        var result = await CallAsync("list_reconciliation_breaks", new() { ["status"] = "Closed" });

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain("Invalid argument.")
            .And.Contain("Accepted values: Open, InReview, Resolved, Dismissed, SignedOff.")
            .And.Contain("(Parameter 'status')");
        _handler.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData("search_security_master", "take", 0, "take must be between 1 and 100.")]
    [InlineData("list_strategy_runs", "limit", 501, "limit must be between 1 and 500.")]
    public async Task OutOfRangeLimit_ReachesTheClientWithItsBounds(string tool, string parameter, int value, string expected)
    {
        var arguments = new Dictionary<string, object?> { [parameter] = value };
        if (tool == "search_security_master")
            arguments["query"] = "ACME";

        var result = await CallAsync(tool, arguments);

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain(expected).And.Contain($"(Parameter '{parameter}')");
        _handler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task PathTraversalInARunIdentifier_IsExplainedAsARefusedArgument()
    {
        var result = await CallAsync("get_ledger_accounts", new() { ["runId"] = "../other-tenant" });

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain("A nonempty route identifier without path separators is required.").And.Contain("(Parameter 'runId')");
        _handler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task WorkstationRefusal_IsAStatement_NotAnUnexplainedToolError()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("sensitive backend details") };

        var result = await CallAsync("get_ledger_accounts", new() { ["runId"] = "run-1" });

        result.IsError.Should().NotBe(true, "a refusal is a stated outcome of a read the tool completed");
        Text(result).Should().StartWith("Ledger accounts access refused by the workstation API.").And.NotContain("sensitive");
    }

    [Fact]
    public async Task UnexpectedFailure_StaysOpaque_SoInternalDetailIsNotRelayed()
    {
        _handler.Respond = _ => throw new InvalidOperationException("internal detail: /srv/meridian/secrets.json");

        var result = await CallAsync("get_ledger_accounts", new() { ["runId"] = "run-1" });

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain("get_ledger_accounts").And.NotContain("internal detail").And.NotContain("secrets.json");
    }

    [Fact]
    public void Describe_ExplainsOnlyCallerCorrectableFailures()
    {
        ToolFailureFilter.Describe(new ArgumentOutOfRangeException("limit", "limit must be between 1 and 500."))
            .Should().Be("Invalid argument. limit must be between 1 and 500. (Parameter 'limit')");
        ToolFailureFilter.Describe(new WorkstationSessionConfigurationException("MDC_API_URL must be an absolute API URL."))
            .Should().Be("The MCP server has no usable workstation operator session. MDC_API_URL must be an absolute API URL. Nothing was read.");
        ToolFailureFilter.Describe(new System.Reflection.TargetInvocationException(new ArgumentException("Path is required.", "path")))
            .Should().Contain("Path is required.");

        ToolFailureFilter.Describe(new InvalidOperationException("Path is outside the Meridian repository root: /etc/passwd")).Should().BeNull();
        ToolFailureFilter.Describe(new HttpRequestException("connection refused 10.0.0.7")).Should().BeNull();
        ToolFailureFilter.Describe(new IOException("disk detail")).Should().BeNull();
        ToolFailureFilter.Describe(new OperationCanceledException()).Should().BeNull();
    }

    private async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> arguments) =>
        await _client!.CallToolAsync(tool, arguments, cancellationToken: _stop.Token);

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    public async Task DisposeAsync()
    {
        if (_client is not null)
            await _client.DisposeAsync();
        await _stop.CancelAsync();
        try
        {
            if (_serverRun is not null)
                await _serverRun;
        }
        catch (OperationCanceledException)
        {
            // The server loop ends by cancellation.
        }

        if (_services is not null)
            await _services.DisposeAsync();
        _stop.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(Respond(request));
        }
    }
}
