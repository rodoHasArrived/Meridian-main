using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Meridian.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The workstation host starts on defaults when its configuration file does not exist, and refuses
/// to start when the file exists but cannot be used.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class UiServerMissingConfigurationTests : IDisposable
{
    private static readonly string[] Names =
        ["MERIDIAN_USE_INMEMORY_GOVERNANCE", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "MERIDIAN_DATABASE_URL"];

    private readonly string?[] _original = Names.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(UiServerMissingConfigurationTests));

    public UiServerMissingConfigurationTests()
    {
        Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", Environments.Development);
        Environment.SetEnvironmentVariable("MERIDIAN_DATABASE_URL", null);
    }

    private string ConfigPath => Path.Combine(_artifacts.RootPath, "appsettings.json");

    public void Dispose()
    {
        for (var i = 0; i < Names.Length; i++)
            Environment.SetEnvironmentVariable(Names[i], _original[i]);
        _artifacts.Dispose();
    }

    [Fact]
    public async Task MissingFile_HostStartsAndDoesNotCreateIt()
    {
        await using var server = new UiServer(ConfigPath, port: GetFreePort());

        await server.StartAsync();
        await server.StopAsync();

        File.Exists(ConfigPath).Should().BeFalse("starting on defaults must not invent an operator configuration");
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
