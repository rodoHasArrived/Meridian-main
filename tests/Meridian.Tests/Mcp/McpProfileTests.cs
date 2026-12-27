using System.IO.Pipelines;
using System.Reflection;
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

/// <summary>What each MCP profile offers, as a real client sees it, and how the profile is chosen.</summary>
public sealed class McpProfileTests
{
    [Fact]
    public async Task AnalystProfile_OffersOnlyProductReads_AndNoRepositoryServices()
    {
        await using var session = await McpSession.StartAsync(McpProfile.Analyst);

        var tools = await session.ToolNamesAsync();

        tools.Should().BeEquivalentTo(ToolNames(IsProductReadType));
        tools.Should().Contain("get_run_trial_balance").And.NotContain("apply_repo_edit");
        session.Client.ServerCapabilities.Resources.Should().BeNull("every resource serves repository content");
        session.Client.ServerCapabilities.Prompts.Should().BeNull("every prompt quotes repository files");
        session.Services.GetService<RepoPathService>().Should().BeNull();
        session.Services.GetService<RepoEditPlanRegistry>().Should().BeNull();
        session.Services.GetService<RepoNavigationCatalog>().Should().BeNull();
    }

    [Fact]
    public async Task DeveloperProfile_StillOffersEveryToolPromptAndResource()
    {
        await using var session = await McpSession.StartAsync(McpProfile.Developer);

        (await session.ToolNamesAsync()).Should().BeEquivalentTo(ToolNames(_ => true))
            .And.Contain(["apply_repo_edit", "get_run_trial_balance"]);
        (await session.Client.ListPromptsAsync()).Should().NotBeEmpty();
        (await session.Client.ListResourcesAsync()).Should().NotBeEmpty();
    }

    [Fact]
    public void Resolve_DefaultsToDeveloper_AndTheArgumentWinsOverTheEnvironment()
    {
        McpProfiles.Resolve([], null).Should().Be(McpProfile.Developer);
        McpProfiles.Resolve([], " Analyst ").Should().Be(McpProfile.Analyst);
        McpProfiles.Resolve(["--profile", "analyst"], null).Should().Be(McpProfile.Analyst);
        McpProfiles.Resolve(["--other", "x", "--profile=analyst"], "developer").Should().Be(McpProfile.Analyst);
        McpProfiles.Resolve(["--profile", "developer"], "analyst").Should().Be(McpProfile.Developer);
    }

    [Theory]
    [InlineData("--profile", "analist")]
    [InlineData("--profile=", null)]
    [InlineData("--profile", null)]
    [InlineData(null, "1")]
    public void Resolve_RefusesAMissingOrUnknownValue_InsteadOfOfferingEveryTool(string? argument, string? value)
    {
        string[] args = argument is null ? [] : value is null ? [argument] : [argument, value];

        var resolve = () => McpProfiles.Resolve(args, argument is null ? value : null);

        resolve.Should().Throw<ArgumentException>().WithMessage("*'analyst' or 'developer'*");
    }

    /// <summary>A product read reaches the host API through the operator session and needs no checkout.</summary>
    private static bool IsProductReadType(Type type) =>
        type.GetConstructors().Any(constructor =>
            constructor.GetParameters() is [{ ParameterType: var only }] && only == typeof(LedgerApiClient));

    private static string[] ToolNames(Func<Type, bool> include) =>
        typeof(LedgerTools).Assembly.GetTypes().Where(include)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>()
            .ToArray();

    /// <summary>The host's own registrations served to a real client over in-memory pipes.</summary>
    private sealed class McpSession : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromMinutes(2));
        private Task _run = Task.CompletedTask;

        public required ServiceProvider Services { get; init; }

        public McpClient Client { get; private set; } = null!;

        public static async Task<McpSession> StartAsync(McpProfile profile)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMeridianMcpServices(profile);
            services.AddMcpServer()
                .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
                .WithMeridianSurface(profile);

            var session = new McpSession { Services = services.BuildServiceProvider() };
            session._run = session.Services.GetRequiredService<McpServer>().RunAsync(session._stop.Token);
            session.Client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
                cancellationToken: session._stop.Token);
            return session;
        }

        public async Task<string[]> ToolNamesAsync() =>
            (await Client.ListToolsAsync(cancellationToken: _stop.Token)).Select(tool => tool.Name).ToArray();

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _stop.CancelAsync();
            try
            {
                await _run;
            }
            catch (OperationCanceledException)
            {
                // Expected: the server run ends when the test stops it.
            }

            await Services.DisposeAsync();
            _stop.Dispose();
        }
    }
}
