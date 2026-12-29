using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests.Application.Config;

public sealed class AppSettingsSampleTests
{
    [Fact]
    public void AppSettingsSample_LoadsThroughConfigurationBuilder()
    {
        var repositoryRoot = FindRepositoryRoot();
        var samplePath = Path.Combine(repositoryRoot, "config", "appsettings.sample.json");

        var configuration = new ConfigurationBuilder()
            .AddJsonFile(samplePath, optional: false, reloadOnChange: false)
            .Build();

        configuration["DataSource"].Should().Be("Synthetic");
        configuration["Backfill:Providers:Robinhood:Enabled"].Should().Be("False");
        // Sinks (and their 16 MiB / 30-file bounds) are configured in code; the sample carries only
        // the keys LoggingSetup applies, and no WriteTo block that would be reported as ignored.
        configuration["Serilog:MinimumLevel:Default"].Should().Be("Information");
        configuration["Serilog:JsonFile"].Should().Be("False");
        configuration.GetSection("Serilog:WriteTo").Exists().Should().BeFalse();

        var loggingOptions = Meridian.Core.Logging.LoggingOptions.FromJsonFile(samplePath);
        loggingOptions.Warnings.Should().BeEmpty("the sample must not trigger logging-configuration warnings at startup");
        loggingOptions.DefaultLevel.Should().Be(Serilog.Events.LogEventLevel.Information);
        loggingOptions.JsonFile.Should().BeFalse();
    }

    private static string FindRepositoryRoot()
    {
        var candidate = new DirectoryInfo(AppContext.BaseDirectory);
        while (candidate is not null)
        {
            if (File.Exists(Path.Combine(candidate.FullName, "Meridian.sln")))
            {
                return candidate.FullName;
            }

            candidate = candidate.Parent;
        }

        return AppContext.BaseDirectory;
    }
}
