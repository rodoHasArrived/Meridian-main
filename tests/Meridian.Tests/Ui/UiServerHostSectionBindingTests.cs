using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Strategies.Services;
using Meridian.Testing;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Streaming;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The shipped host composes from the process environment, so its layered settings reach services only
/// through the registered <see cref="IConfiguration"/>. <c>Ledger:DailyReconciliation</c> and
/// <c>Workstation:QuoteStream</c> read only the explicit host configuration and were silently ignored.
/// </summary>
[Trait("Category", "Unit")]
[Collection("Sequential")]
public sealed class UiServerHostSectionBindingTests : IDisposable
{
    private const string AccountId = "7d0f0d0e-5a43-4a52-9a53-0c6f0a4b1c11";
    private const string FundId = "2f1b9a52-0a0c-4a5e-8a5e-6d6c1f0b7a22";
    private readonly TestArtifactDirectory _artifacts = TestArtifactDirectory.Create(nameof(UiServerHostSectionBindingTests));

    public void Dispose() => _artifacts.Dispose();

    [Fact]
    public async Task ShippedHost_BindsBothSectionsFromItsConfigFile_WithoutSwitchingToExplicitConfiguration()
    {
        var dataRoot = Path.Combine(_artifacts.RootPath, "data");
        Directory.CreateDirectory(dataRoot);
        var configPath = Path.Combine(_artifacts.RootPath, "appsettings.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            DataRoot = dataRoot,
            Compress = false,
            DataSource = "Synthetic",
            ApiHost = new { Urls = new[] { "http://127.0.0.1:0" }, ServeWorkstationAssets = false },
            Storage = new { NamingConvention = "BySymbol", DatePartition = "Daily", IncludeProvider = false },
            Backfill = new { Enabled = false, Provider = "stooq", Symbols = new[] { "SPY" } },
            Ledger = new
            {
                DailyReconciliation = new
                {
                    UtcHour = 5,
                    RetryMinutes = 45,
                    Targets = new[]
                    {
                        new
                        {
                            TenantId = "tenant-a",
                            CompanyId = "company-a",
                            FundProfileId = FundId,
                            AccountId,
                            AmountTolerance = 0.25m
                        }
                    }
                }
            },
            Workstation = new
            {
                QuoteStream = new { CoalesceIntervalMs = 999, MaxConcurrentStreamsPerSession = 2, SubscriberChannelCapacity = 3 }
            },
            Strategies = new { DecisionTraceRetention = new { RetainDaysAfterRunEnd = 30, SweepIntervalHours = 6 } },
            SinglePrincipalAttestation = new { EnableCashDividends = true }
        }));
        using var environment = DevelopmentEnvironmentScope.Enable();

        await using var server = new UiServer(configPath, port: 0);
        var services = GetServerApp(server).Services;

        var daily = services.GetRequiredService<ProviderLedgerDailyReconciliationOptions>();
        daily.UtcHour.Should().Be(5);
        daily.RetryMinutes.Should().Be(45);
        daily.Targets.Should().Equal(new ProviderLedgerDailyReconciliationTarget(
            "tenant-a", "company-a", FundId, Guid.Parse(AccountId), AmountTolerance: 0.25m));

        var stream = services.GetRequiredService<QuoteStreamOptions>();
        stream.CoalesceIntervalMs.Should().Be(999);
        stream.MaxConcurrentStreamsPerSession.Should().Be(2);
        stream.SubscriberChannelCapacity.Should().Be(3);

        // Decision-trace retention reaches the shipped host the same way; without the fallback the
        // policy bound from nothing and the retention sweep never ran.
        var retention = services.GetRequiredService<StrategyDecisionTraceRetentionOptions>();
        retention.RetainDaysAfterRunEnd.Should().Be(30);
        retention.SweepIntervalHours.Should().Be(6);
        retention.KeepsAll.Should().BeFalse();
        services.GetRequiredService<StrategyDecisionTraceRetention>().Options.Should().BeSameAs(retention,
            "the sweep the hosted service runs applies the bound policy");

        // The fallback is per section. Environment-composed settings keep their source, so the config
        // file still cannot open the cash-dividend attestation gate.
        var composition = services.GetRequiredService<CompositionConfiguration>();
        composition.UsesEnvironment.Should().BeTrue();
        composition.GetBoolean("SinglePrincipalAttestation:EnableCashDividends", false).Should().BeFalse();

        // The bound target reaches the worker's ownership check in the composed host and is refused there:
        // configuration alone does not authorize a comparison.
        ActivatorUtilities.CreateInstance<ProviderLedgerDailyReconciliationWorker>(services).Dispose();
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ProviderLedgerReconciliationService>().Should().NotBeNull();
        var run = () => ProviderLedgerDailyReconciliationWorker.RunTargetAsync(
            scope.ServiceProvider, daily.Targets[0], "daily-operation", CancellationToken.None);
        await run.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("*no matching retained fund ownership*");
    }

    [Fact]
    public void WithoutTheSections_DefaultsApplyAndNoAccountIsTargeted()
    {
        using var provider = Compose(registered: new Dictionary<string, string?>());

        var daily = provider.GetRequiredService<ProviderLedgerDailyReconciliationOptions>();
        daily.UtcHour.Should().Be(23);
        daily.RetryMinutes.Should().Be(15);
        daily.Targets.Should().BeEmpty();
        provider.GetRequiredService<QuoteStreamOptions>().Should().BeEquivalentTo(new QuoteStreamOptions());
        provider.GetRequiredService<StrategyDecisionTraceRetentionOptions>().KeepsAll.Should().BeTrue();
    }

    [Fact]
    public void DecisionTraceRetention_BindsFromTheRegisteredConfiguration()
    {
        using var provider = Compose(registered: new Dictionary<string, string?>
        {
            ["Strategies:DecisionTraceRetention:RetainDaysAfterRunEnd"] = "30",
            ["Strategies:DecisionTraceRetention:IncludeLiveRuns"] = "true"
        });

        var retention = provider.GetRequiredService<StrategyDecisionTraceRetentionOptions>();
        retention.RetainDaysAfterRunEnd.Should().Be(30);
        retention.IncludeLiveRuns.Should().BeTrue();
    }

    [Theory]
    [InlineData("Strategies:DecisionTraceRetention:RetainDaysAfterRunEnd", "0")]
    [InlineData("Strategies:DecisionTraceRetention:SweepIntervalHours", "0")]
    public void AnOutOfRangeDecisionTraceRetention_IsRefusedOnResolve(string key, string value)
    {
        using var provider = Compose(registered: new Dictionary<string, string?> { [key] = value });

        var resolve = () => provider.GetRequiredService<StrategyDecisionTraceRetentionOptions>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*Strategies:DecisionTraceRetention*");
    }

    [Theory]
    [InlineData("Ledger:DailyReconciliation:UtcHour", "24")]
    [InlineData("Ledger:DailyReconciliation:RetryMinutes", "0")]
    [InlineData("Ledger:DailyReconciliation:Targets:0:TenantId", "tenant-a")]
    [InlineData("Ledger:DailyReconciliation:Targets:0:AccountId", "not-an-account")]
    public void AnInvalidDailySection_IsRefusedWhenTheWorkerIsBuilt(string key, string value)
    {
        using var provider = Compose(registered: new Dictionary<string, string?> { [key] = value });

        var build = () => new ProviderLedgerDailyReconciliationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ProviderLedgerDailyReconciliationOptions>(),
            TimeProvider.System,
            NullLogger<ProviderLedgerDailyReconciliationWorker>.Instance);

        build.Should().Throw<Exception>().Which.Should()
            .Match(e => e is ArgumentException || e is InvalidOperationException);
    }

    [Fact]
    public void ExplicitHostConfiguration_StaysAuthoritativeOverTheRegisteredOne()
    {
        using var provider = Compose(
            registered: new Dictionary<string, string?>
            {
                ["Ledger:DailyReconciliation:UtcHour"] = "5",
                ["Workstation:QuoteStream:CoalesceIntervalMs"] = "999"
            },
            explicitSettings: new Dictionary<string, string?>
            {
                ["DOTNET_ENVIRONMENT"] = "Test",
                ["Ledger:DailyReconciliation:RetryMinutes"] = "45"
            });

        var daily = provider.GetRequiredService<ProviderLedgerDailyReconciliationOptions>();
        daily.RetryMinutes.Should().Be(45);
        daily.UtcHour.Should().Be(23, "a key missing from the explicit configuration is not filled from another source");
        provider.GetRequiredService<QuoteStreamOptions>().CoalesceIntervalMs.Should().Be(250);
    }

    private static ServiceProvider Compose(
        Dictionary<string, string?> registered, Dictionary<string, string?>? explicitSettings = null)
    {
        using var environment = DevelopmentEnvironmentScope.Enable();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(registered).Build());
        services.AddWorkstationSharedServices(explicitSettings is null
            ? null
            : new ConfigurationBuilder().AddInMemoryCollection(explicitSettings).Build());
        return services.BuildServiceProvider();
    }

    private static WebApplication GetServerApp(UiServer server)
    {
        var field = typeof(UiServer).GetField("_app", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull();
        return field!.GetValue(server).Should().BeOfType<WebApplication>().Subject;
    }

    // The environment the other UiServer composition tests run under: in-memory governance, Development.
    private sealed class DevelopmentEnvironmentScope : IDisposable
    {
        private static readonly string[] Names = ["MERIDIAN_USE_INMEMORY_GOVERNANCE", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT"];
        private readonly string?[] _original = Names.Select(Environment.GetEnvironmentVariable).ToArray();

        private DevelopmentEnvironmentScope()
        {
            Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", Environments.Development);
        }

        public static DevelopmentEnvironmentScope Enable() => new();

        public void Dispose()
        {
            for (var i = 0; i < Names.Length; i++)
            {
                Environment.SetEnvironmentVariable(Names[i], _original[i]);
            }
        }
    }
}
