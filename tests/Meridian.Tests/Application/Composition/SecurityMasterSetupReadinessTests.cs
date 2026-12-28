using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Storage.SecurityMaster;
using Meridian.Testing;
using Meridian.Tests.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meridian.Tests.Application.Composition;

[Collection("Sequential")]
[Trait("Category", "Integration")]
public sealed class SecurityMasterSetupReadinessTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public async Task SetupRequiresBothMigrationAndTermsVerificationFromThisHost()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SetupRequiresBothMigrationAndTermsVerificationFromThisHost));
        using var unified = new EnvironmentVariableScope(Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable, null);
        using var connection = new EnvironmentVariableScope(SecurityMasterStartup.ConnectionStringVariable, fixture.Options.ConnectionString);
        using var schema = new EnvironmentVariableScope(SecurityMasterStartup.SchemaVariable, fixture.Options.Schema);
        var config = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: artifacts.RootPath, DataSource: DataSourceKind.Synthetic));

        var services = new ServiceCollection();
        services.AddSingleton(fixture.Options);
        services.AddSingleton<SecurityMasterMigrationRunner>();
        services.AddSingleton<DatabaseMigrationReadinessReceipt>();
        services.AddSecurityMasterTermsCapability(_ => artifacts.RootPath);
        await using var host = services.BuildServiceProvider();
        var setup = new SetupAssistantService(config, host);
        async Task<SetupCapabilityStatus> StatusAsync()
        {
            var plan = await setup.EvaluateSelectionAsync(null, ["security-master"]);
            return plan.Capabilities.Single(item => item.Id == "security-master").Status;
        }

        // The fixture already has a migrated, activated store. Setup must not query it to fill gaps.
        (await StatusAsync()).Should().NotBe(SetupCapabilityStatus.Ready);
        await SecurityMasterStartup.EnsureDatabaseReadyAsync(host);
        (await StatusAsync()).Should().Be(SetupCapabilityStatus.Unverified);
        await host.GetServices<IHostedService>().Single().StartAsync(CancellationToken.None);
        (await StatusAsync()).Should().Be(SetupCapabilityStatus.Ready);

        var offline = SetupAssistantService.CreateOfflineAssessment(config);
        var report = await offline.EvaluateSelectionAsync(null, ["security-master"]);
        report.Capabilities.Single(item => item.Id == "security-master").Status.Should().Be(SetupCapabilityStatus.Unverified);

        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var retry = () => SecurityMasterStartup.EnsureDatabaseReadyAsync(host, stopping.Token);
        await retry.Should().ThrowAsync<OperationCanceledException>();
        (await StatusAsync()).Should().NotBe(SetupCapabilityStatus.Ready, "a cancelled migration cannot reuse an earlier receipt");
    }
}
