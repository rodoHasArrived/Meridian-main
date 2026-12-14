using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class HostConfigurationLayeringTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-layering-" + Guid.NewGuid().ToString("N"));
    // A section name no other test or host setting uses, so the process-wide variable is isolated.
    private readonly string _section = "LayeringTest" + Guid.NewGuid().ToString("N");

    public HostConfigurationLayeringTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable($"{_section}__FromEnv", null);
        Environment.SetEnvironmentVariable($"{_section}__FromBoth", null);
        Directory.Delete(_directory, recursive: true);
    }

    private string WriteConfigFile()
    {
        var path = Path.Combine(_directory, "appsettings.json");
        File.WriteAllText(path, $$"""
            {
              "{{_section}}": {
                "FileOnly": "file",
                "FromEnv": "file",
                "FromArgs": "file",
                "FromBoth": "file"
              }
            }
            """);
        return path;
    }

    private WebApplicationBuilder CreateBuilder(params string[] args) => WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = _directory,
        EnvironmentName = "Production"
    });

    [Fact]
    public void EnvironmentVariablesAndArguments_OverrideTheConfigFile_AsDocumented()
    {
        Environment.SetEnvironmentVariable($"{_section}__FromEnv", "env");
        Environment.SetEnvironmentVariable($"{_section}__FromBoth", "env");
        var builder = CreateBuilder($"--{_section}:FromArgs=args", $"--{_section}:FromBoth=args");

        HostConfigurationLayering.AddConfigFileBelowOverrides(builder.Configuration, WriteConfigFile());

        builder.Configuration[$"{_section}:FileOnly"].Should().Be("file");
        builder.Configuration[$"{_section}:FromEnv"].Should().Be("env");
        builder.Configuration[$"{_section}:FromArgs"].Should().Be("args");
        builder.Configuration[$"{_section}:FromBoth"].Should().Be("args", "command-line arguments have the highest priority");
    }

    [Fact]
    public void ConfigFile_StillOverridesAppsettingsDefaults()
    {
        File.WriteAllText(Path.Combine(_directory, "appsettings.Production.json"),
            $$"""{ "{{_section}}": { "FileOnly": "aspnet-default" } }""");
        var meridianFile = Path.Combine(_directory, "meridian.json");
        File.WriteAllText(meridianFile, $$"""{ "{{_section}}": { "FileOnly": "meridian" } }""");
        var builder = CreateBuilder();

        HostConfigurationLayering.AddConfigFileBelowOverrides(builder.Configuration, meridianFile);

        builder.Configuration[$"{_section}:FileOnly"].Should().Be("meridian");
    }

    [Fact]
    public void FindOverriddenFileKeys_NamesOnlyTheKeysAnOverrideReplaces()
    {
        Environment.SetEnvironmentVariable($"{_section}__FromEnv", "secret-env-value");
        var builder = CreateBuilder($"--{_section}:FromArgs=secret-arg-value");
        var source = HostConfigurationLayering.AddConfigFileBelowOverrides(builder.Configuration, WriteConfigFile());

        var overridden = HostConfigurationLayering.FindOverriddenFileKeys(builder.Configuration, source);

        overridden.Should().BeEquivalentTo($"{_section}:FromArgs", $"{_section}:FromEnv");
        overridden.Should().NotContain(key => key.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindOverriddenFileKeys_IsEmptyWhenNothingOverridesTheFile()
    {
        var builder = CreateBuilder();
        var source = HostConfigurationLayering.AddConfigFileBelowOverrides(builder.Configuration, WriteConfigFile());

        HostConfigurationLayering.FindOverriddenFileKeys(builder.Configuration, source).Should().BeEmpty();
    }
}
