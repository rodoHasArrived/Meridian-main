using System.Text.Json;
using FluentAssertions;
using Meridian.Core.Logging;
using Microsoft.Extensions.Configuration;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Meridian.Tests.Application.Logging;

/// <summary>
/// The appsettings <c>Serilog</c> section used to be ignored: the host initialized logging without
/// configuration, so the sample's levels had no effect (performance-007). Levels and the JSON-file
/// switch are now read; sinks stay owned by code, so a <c>WriteTo</c> block is reported, not applied.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LoggingOptionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-logging-options-{Guid.NewGuid():N}");

    public LoggingOptionsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void FromJsonFile_ReadsLevelsOverridesAndJsonSwitch_FromACommentedConfig()
    {
        var path = WriteConfig("""
            {
              // comments and trailing commas are allowed, as in appsettings.sample.json
              "DataRoot": "data",
              "Serilog": {
                "MinimumLevel": {
                  "Default": "Debug",
                  "Override": { "Microsoft": "Error", "Meridian.Application.Pipeline": "Verbose", },
                },
                "JsonFile": true,
              },
            }
            """);

        var options = LoggingOptions.FromJsonFile(path);

        options.DefaultLevel.Should().Be(LogEventLevel.Debug);
        options.Overrides.Should().BeEquivalentTo(new Dictionary<string, LogEventLevel>
        {
            ["Microsoft"] = LogEventLevel.Error,
            ["Meridian.Application.Pipeline"] = LogEventLevel.Verbose
        });
        options.JsonFile.Should().BeTrue();
        options.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void FromJsonFile_AcceptsAPlainLevelString()
    {
        var options = LoggingOptions.FromJsonFile(WriteConfig("""{ "Serilog": { "MinimumLevel": "Warning" } }"""));

        options.DefaultLevel.Should().Be(LogEventLevel.Warning);
    }

    [Fact]
    public void FromJsonFile_ReportsWriteToAndBadValuesInsteadOfApplyingThem()
    {
        var options = LoggingOptions.FromJsonFile(WriteConfig("""
            {
              "Serilog": {
                "MinimumLevel": { "Default": "Loud", "Override": { "System": "42" } },
                "JsonFile": "yes",
                "WriteTo": [ { "Name": "Console" } ]
              }
            }
            """));

        options.DefaultLevel.Should().BeNull();
        options.Overrides.Should().BeEmpty();
        options.JsonFile.Should().BeFalse();
        options.Warnings.Should().HaveCount(4);
        options.Warnings.Should().Contain(w => w.StartsWith("Serilog:WriteTo is not applied", StringComparison.Ordinal));
        options.Warnings.Should().Contain(w => w.Contains("'Loud'", StringComparison.Ordinal));
    }

    [Fact]
    public void FromJsonFile_MissingFileOrSection_IsEmpty_AndBrokenJsonWarns()
    {
        LoggingOptions.FromJsonFile(Path.Combine(_root, "absent.json")).Should().Be(LoggingOptions.Empty);
        LoggingOptions.FromJsonFile(WriteConfig("""{ "DataRoot": "data" }""")).Should().Be(LoggingOptions.Empty);

        var broken = LoggingOptions.FromJsonFile(WriteConfig("""{ "Serilog": { """));

        broken.DefaultLevel.Should().BeNull();
        broken.Warnings.Should().ContainSingle().Which.Should().Contain("Could not read the Serilog section");
    }

    [Fact]
    public void FromConfiguration_ReadsTheSameKeys()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Serilog:MinimumLevel:Default"] = "Error",
                ["Serilog:MinimumLevel:Override:Microsoft"] = "Fatal",
                ["Serilog:JsonFile"] = "true"
            })
            .Build();

        var options = LoggingOptions.FromConfiguration(configuration);

        options.DefaultLevel.Should().Be(LogEventLevel.Error);
        options.Overrides.Should().ContainKey("Microsoft").WhoseValue.Should().Be(LogEventLevel.Fatal);
        options.JsonFile.Should().BeTrue();
        LoggingOptions.FromConfiguration(null).Should().Be(LoggingOptions.Empty);
    }

    [Fact]
    public void CreateConfiguration_WritesNewlineDelimitedJson_AndAppliesOverrides()
    {
        var options = new LoggingOptions
        {
            JsonFile = true,
            Overrides = new Dictionary<string, LogEventLevel> { ["Noisy"] = LogEventLevel.Error }
        };

        using (var logger = LoggingSetup.CreateConfiguration(options, _root, new LoggingLevelSwitch()).CreateLogger())
        {
            logger.ForContext("SourceContext", "Meridian.Pipeline")
                .Warning("Queue at {Utilization}", 0.85);
            logger.ForContext("SourceContext", "Noisy.Component")
                .Warning("suppressed by the Noisy override");
        }

        var jsonFile = Directory.GetFiles(Path.Combine(_root, "_logs"), "meridian-*.json").Should().ContainSingle().Subject;
        var lines = File.ReadAllLines(jsonFile).Where(l => l.Length > 0).ToArray();
        lines.Should().ContainSingle("the Noisy source is filtered below Error");
        using var evt = JsonDocument.Parse(lines[0]);
        evt.RootElement.GetProperty("Level").GetString().Should().Be("Warning");
        evt.RootElement.GetProperty("RenderedMessage").GetString().Should().Be("Queue at 0.85");
        var properties = evt.RootElement.GetProperty("Properties");
        properties.GetProperty("Utilization").GetDouble().Should().Be(0.85);
        properties.GetProperty("SourceContext").GetString().Should().Be("Meridian.Pipeline");
        properties.GetProperty("Application").GetString().Should().Be("Meridian");

        Directory.GetFiles(Path.Combine(_root, "_logs"), "meridian-*.log").Should().ContainSingle(
            "the text log is still written alongside the JSON log");
    }

    [Fact]
    public void CreateConfiguration_RedactsProviderValuesInTextAndJsonSinks()
    {
        var options = new LoggingOptions { JsonFile = true };
        using (var logger = LoggingSetup.CreateConfiguration(options, _root, new LoggingLevelSwitch()).CreateLogger())
        {
            logger.ForContext("SecretKey", "synthetic-key").Warning(
                "Broker rejected {AccountNumber} {Body}", "ACCT-987654", "Bearer synthetic+/=");
        }

        foreach (var extension in new[] { "log", "json" })
        {
            var file = Directory.GetFiles(Path.Combine(_root, "_logs"), $"meridian-*.{extension}").Single();
            File.ReadAllText(file).Should().Contain("Broker rejected").And.Contain("[REDACTED]")
                .And.NotContain("987654").And.NotContain("synthetic");
        }
    }

    [Fact]
    public void CreateConfiguration_WithoutTheSwitch_WritesNoJsonFile()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(LoggingSetup.JsonFileEnvironmentVariable), "true", StringComparison.OrdinalIgnoreCase))
            return;

        using (var logger = LoggingSetup.CreateConfiguration(LoggingOptions.Empty, _root, new LoggingLevelSwitch()).CreateLogger())
        {
            logger.Information("text only");
        }

        Directory.GetFiles(Path.Combine(_root, "_logs"), "meridian-*.json").Should().BeEmpty();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WriteConfig(string json)
    {
        var path = Path.Combine(_root, $"appsettings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }
}
