using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.Integrity;
using Meridian.Core.Config;
using Meridian.Testing;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Meridian.Tests.Application.Composition;

/// <summary>Reproducible type, lifetime and order measurements without instantiating workers.</summary>
[Collection("Sequential")]
public sealed class CompositionSnapshotTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("default")]
    [InlineData("minimal")]
    [InlineData("web")]
    [InlineData("child")]
    [InlineData("durable")]
    [InlineData("workstation")]
    public void ServicePlan_IsRepeatableWithinProfile(string profile)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(CompositionSnapshotTests));
        var path = Path.Combine(artifacts.RootPath, "appsettings.json");
        var config = new AppConfig(DataRoot: artifacts.RootPath, Compress: false, Storage: new StorageConfig(),
            Backfill: new BackfillConfig(Enabled: false), Coordination: new CoordinationConfig(Enabled: false));
        File.WriteAllText(path, JsonSerializer.Serialize(config, AppConfigJsonOptions.Write));
        var options = profile switch
        {
            "default" => CompositionOptions.Default,
            "minimal" => CompositionOptions.Minimal,
            "child" => CompositionOptions.WebDashboard with { EnableProcessWideHostedServices = false },
            _ => CompositionOptions.WebDashboard
        };

        var first = Snapshot();
        Snapshot().Should().Equal(first);
        var fingerprint = Sha256Digest.ComputeUtf8(string.Join("\n", first) + "\n");
        output.WriteLine($"{profile} {first.Length} {fingerprint}");

        string[] Snapshot()
        {
            var settings = new Dictionary<string, string?>
            {
                ["DOTNET_ENVIRONMENT"] = "Test",
                ["MERIDIAN_USE_INMEMORY_GOVERNANCE"] = "true"
            };
            if (profile == "durable")
            {
                settings[SecurityMasterStartup.ConnectionStringVariable] = "Host=unused;Database=no;Username=test";
                settings[AssetOperationsStartup.ConnectionStringVariable] = "Host=unused;Database=no;Username=test";
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMarketDataServices(options with
            {
                Configuration = configuration,
                ConfigPath = path,
                DataRoot = artifacts.RootPath
            });
            if (profile == "workstation")
                services.AddWorkstationSharedServices(configuration);

            return services.Select(item => $"{item.ServiceType}\t{item.Lifetime}").ToArray();
        }
    }
}
