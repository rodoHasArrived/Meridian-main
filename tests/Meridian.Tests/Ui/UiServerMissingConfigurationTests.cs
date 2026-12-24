using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Exceptions;
using Meridian.Testing;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The workstation host starts on defaults when its configuration file does not exist, and refuses
/// to start when the file exists but cannot be used, or is missing from an existing installation.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class UiServerMissingConfigurationTests : IDisposable
{
    private static readonly string[] Names =
        ["MERIDIAN_USE_INMEMORY_GOVERNANCE", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "MERIDIAN_DATABASE_URL", "MDC_DATA_ROOT"];

    private readonly string?[] _original = Names.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(UiServerMissingConfigurationTests));

    public UiServerMissingConfigurationTests()
    {
        Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", Environments.Development);
        Environment.SetEnvironmentVariable("MERIDIAN_DATABASE_URL", null);
        Environment.SetEnvironmentVariable("MDC_DATA_ROOT", null);
    }

    private string ConfigPath => Path.Combine(_artifacts.RootPath, "appsettings.json");

    public void Dispose()
    {
        for (var i = 0; i < Names.Length; i++)
            Environment.SetEnvironmentVariable(Names[i], _original[i]);
        _artifacts.Dispose();
    }

    [Fact]
    public async Task FreshInstallation_StartsTwiceWithoutAFileAndDoesNotCreateIt()
    {
        for (var start = 0; start < 2; start++)
        {
            await using var server = new UiServer(ConfigPath, port: GetFreePort());
            await server.StartAsync();
            await server.StopAsync();
        }

        File.Exists(ConfigPath).Should().BeFalse("starting on defaults must not invent an operator configuration");
    }

    [Fact]
    public async Task FileLostAfterAStartThatUsedIt_HostRefusesToStart()
    {
        // The data root is named only in the file, so nothing under the default root shows the loss.
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { DataRoot = Path.Combine(_artifacts.RootPath, "elsewhere") }));
        await using (new UiServer(ConfigPath, port: 0))
        {
        }

        File.Delete(ConfigPath);
        var act = () => new UiServer(ConfigPath, port: 0);

        act.Should().Throw<LostConfigurationException>().Which.Message.Should().Contain(ConfigPath);
    }

    [Fact]
    public void ProductionPostureFromTheHost_DoesNotExcuseALostFile()
    {
        File.WriteAllText(ConfigPath + ".backup-20260101-000000", "{}");
        var options = new ApiHostOptions { DeploymentMode = MeridianApiDeploymentMode.ProductionApi, Urls = ["http://localhost:0"] };

        var act = () => new UiServer(ConfigPath, port: 0, apiHostOptions: options);

        act.Should().Throw<LostConfigurationException>();
    }

    [Fact]
    public async Task ProviderConnections_WithoutAFile_ReturnAClearConflict()
    {
        await using var services = new ServiceCollection().AddLogging().AddMeridianApiProblemDetails().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        var store = new Meridian.Application.UI.ConfigStore(ConfigPath);
        var failure = await Record.ExceptionAsync(() => store.UpdateRequiredCheckedAsync(
            (config, _) => Task.FromResult((config, true))));

        var handled = await new MeridianApiExceptionHandler(NullLogger<MeridianApiExceptionHandler>.Instance)
            .TryHandleAsync(context, failure!, CancellationToken.None);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("configuration file").And.NotContain(_artifacts.RootPath);
    }

    [Fact]
    public void CorruptFile_HostRefusesToStart()
    {
        File.WriteAllText(ConfigPath, "{ \"DataSource\": ");

        var act = () => new UiServer(ConfigPath, port: 0);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task UnreadableFile_HostRefusesToStart()
    {
        // A directory is unreadable as a file for every user, including root. File.Exists reports
        // false for it, so only the credential ownership read can tell it apart from a missing file.
        Directory.CreateDirectory(ConfigPath);
        var server = new UiServer(ConfigPath, port: GetFreePort());

        var act = () => server.StartAsync();

        // StartAsync stops the host itself on failure; disposing it again would replace this error.
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
