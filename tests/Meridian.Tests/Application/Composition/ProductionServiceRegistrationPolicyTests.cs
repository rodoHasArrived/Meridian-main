using OSArchitecture = System.Runtime.InteropServices.Architecture;
using System.Runtime.InteropServices;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Contracts.Operations;
using Meridian.DataIntegration.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Application.Composition;

// Mutates process-global posture variables (ASPNETCORE_ENVIRONMENT, MERIDIAN_API_DEPLOYMENT_MODE,
// MDC_PACKAGED_BUILD, MERIDIAN_CUSTOMER_BUILD) that concurrent compositions read ambiently, so this
// class must not run in parallel with other collections (#2680).
[Collection("Sequential")]
public sealed class ProductionServiceRegistrationPolicyTests
{
    [Fact]
    public void AddMarketDataServices_WhenEnvironmentIsProduction_RejectsNonProductionOnlyImplementations()
    {
        // This refusal is specific to missing governance stores. A disposable integration
        // database can otherwise move startup past this check to a later rejection.
        using var environment = new EnvironmentVariableScope("ASPNETCORE_ENVIRONMENT", "Production");
        using var inMemory = new EnvironmentVariableScope("MERIDIAN_USE_INMEMORY_GOVERNANCE", "false");
        using var accounts = new EnvironmentVariableScope(FundAccountsStartup.ConnectionStringVariable, null);
        using var structure = new EnvironmentVariableScope(FundStructureStartup.ConnectionStringVariable, null);
        using var unified = new EnvironmentVariableScope(Meridian.Storage.MeridianDatabaseEnvironment.UnifiedVariable, null);
        var services = new ServiceCollection();

        Action act = () => services.AddMarketDataServices(CompositionOptions.Default);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*persistence-backed governance domain services*");
    }

    [Fact]
    public void Validate_WhenProductionPostureIsDeclared_RejectsInMemoryRegistrationsWithoutEnvironmentVariables()
    {
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        services.AddSingleton<InMemorySampleService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*rejected non-production DI registrations*InMemorySampleService*");
    }

    [Fact]
    public void Validate_ProductionPostureOnLinux_RefusesNamingPostureDetectedOsAndAdr019()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux 6.18 (test)");
        services.AddSingleton<AllowedService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().Throw<StartupRefusedException>()
            .WithMessage("Production startup policy rejected the host platform for posture 'ProductionApi'*")
            .WithMessage("*Linux 6.18 (test) (X64)*")
            .WithMessage("*docs/adr/019-production-support-matrix-and-deployment-posture.md*")
            .WithMessage("*'dpapi-current-user' -> 'local-aes-gcm'*");
    }

    [Fact]
    public void Validate_ProductionEnvironmentWithoutDeclaredPosture_RefusesOffWindowsNamingTheVariable()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var deploymentMode = new EnvironmentVariableScope("MERIDIAN_API_DEPLOYMENT_MODE", "ProductionApi");
        var services = new ServiceCollection();
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.Arm64, "Linux (container, test)");

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().Throw<StartupRefusedException>()
            .WithMessage("*posture 'ProductionApi (environment MERIDIAN_API_DEPLOYMENT_MODE=ProductionApi)'*")
            .WithMessage("*Linux (container, test) (Arm64)*");
    }

    [Fact]
    public void Validate_ProductionEnvironmentWithoutDeclaredPosture_NamesTheVariableThatSelectedProduction()
    {
        // ASPNETCORE_ENVIRONMENT=Development is set but did not select production; the diagnostic must
        // name MERIDIAN_API_DEPLOYMENT_MODE, the variable whose value made the composition production.
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var environment = new EnvironmentVariableScope("ASPNETCORE_ENVIRONMENT", "Development");
        using var deploymentMode = new EnvironmentVariableScope("MERIDIAN_API_DEPLOYMENT_MODE", "ProductionApi");
        var services = new ServiceCollection();
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux (test)");

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().Throw<StartupRefusedException>()
            .WithMessage("*posture 'ProductionApi (environment MERIDIAN_API_DEPLOYMENT_MODE=ProductionApi)'*");
    }

    [Theory]
    [InlineData("ASPNETCORE_ENVIRONMENT", "Production", "ASPNETCORE_ENVIRONMENT", "Production")]
    [InlineData("MERIDIAN_ENVIRONMENT", "Production", "MERIDIAN_ENVIRONMENT", "Production")]
    [InlineData("MERIDIAN_MODE", "Live", "MERIDIAN_MODE", "Live")]
    [InlineData("MERIDIAN_MODE", "live", "MERIDIAN_MODE", "live")]
    public void ResolveProductionEnvironmentSelector_MatchesIsProductionEnvironment(string name, string value, string expectedName, string expectedValue)
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var variable = new EnvironmentVariableScope(name, value);
        var configuration = new CompositionConfiguration();

        ProductionServiceRegistrationPolicy.IsProductionEnvironment(configuration).Should().BeTrue();
        ProductionServiceRegistrationPolicy.ResolveProductionEnvironmentSelector(configuration)
            .Should().Be((expectedName, expectedValue));
    }

    [Fact]
    public void ResolveProductionEnvironmentSelector_IsNullWhenNothingSelectsProduction()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var environment = new EnvironmentVariableScope("ASPNETCORE_ENVIRONMENT", "Development");
        var configuration = new CompositionConfiguration();

        ProductionServiceRegistrationPolicy.IsProductionEnvironment(configuration).Should().BeFalse();
        ProductionServiceRegistrationPolicy.ResolveProductionEnvironmentSelector(configuration).Should().BeNull();
    }

    [Theory]
    [InlineData(OSArchitecture.X64)]
    [InlineData(OSArchitecture.Arm64)]
    public void Validate_ProductionPostureOnWindows_WithOnlyProductionSafeBindings_Allows(OSArchitecture architecture)
    {
        // Architecture is reported but not refused: PRD-014 certifies x64 and ARM64 installer receipts.
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        services.DeclareMeridianHostPlatform(isWindows: true, architecture, "Windows 11 (test)");
        services.AddSingleton<AllowedService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_ProductionPostureOnLinux_WithProhibitedBinding_ReportsBindingFirstThenPlatform()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux (test)");
        services.AddSingleton<InMemorySampleService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        var message = act.Should().Throw<StartupRefusedException>().Which.Message;
        message.Should().StartWith("Production startup policy rejected non-production DI registrations: ");
        message.IndexOf("InMemorySampleService", StringComparison.Ordinal)
            .Should().BeLessThan(message.IndexOf("rejected the host platform", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MDC_PACKAGED_BUILD")]
    [InlineData("MERIDIAN_CUSTOMER_BUILD")]
    public void Validate_PackagedLocalWorkstationOnLinux_RefusesNamingTheBuildFlag(string flag)
    {
        // The shipped topology: the lifecycle supervisor starts the host as a LocalWorkstation with
        // MDC_PACKAGED_BUILD=true. It is inside the ADR-019 gate exactly like a production posture.
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var packaged = new EnvironmentVariableScope(flag, "true");
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux (test)");
        services.AddSingleton<AllowedService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().Throw<StartupRefusedException>()
            .WithMessage($"*posture 'LocalWorkstation (packaged build {flag}=true)'*")
            .WithMessage("*ADR-019*");
    }

    [Fact]
    public void Validate_PackagedLocalWorkstationOnWindows_Allows()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var packaged = new EnvironmentVariableScope("MDC_PACKAGED_BUILD", "true");
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.DeclareMeridianHostPlatform(isWindows: true, OSArchitecture.Arm64, "Windows 11 (test)");
        services.AddSingleton<AllowedService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_LocalWorkstationOnLinux_IsNotPlatformGated()
    {
        // Unflagged LocalWorkstation is development; MDC_PACKAGED_BUILD / MERIDIAN_CUSTOMER_BUILD are
        // cleared by the quiet scope below, so this composition stays outside the gate.
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var unpackaged = new EnvironmentVariableScope("MDC_PACKAGED_BUILD", null);
        using var nonCustomer = new EnvironmentVariableScope("MERIDIAN_CUSTOMER_BUILD", null);
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux (test)");
        services.AddSingleton<AllowedService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().NotThrow();
        ProductionServiceRegistrationPolicy.CollectPlatformViolation(services).Should().NotBeNull(
            "the platform finding exists but only production compositions act on it");
    }

    [Fact]
    public void IsProductionComposition_IsNotAffectedByHostPlatform()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);
        services.DeclareMeridianHostPlatform(isWindows: false, OSArchitecture.X64, "Linux (test)");

        ProductionServiceRegistrationPolicy.IsProductionComposition(services).Should().BeTrue(
            "feature registrations keep omitting non-production bindings; the platform refusal is additive");
    }

    [Fact]
    public void ResolveHostPlatform_WithoutDeclaration_ReportsTheRunningOperatingSystem()
    {
        var platform = ProductionServiceRegistrationPolicy.ResolveHostPlatform(new ServiceCollection());

        platform.IsWindows.Should().Be(OperatingSystem.IsWindows());
        platform.Architecture.Should().Be(RuntimeInformation.OSArchitecture);
        platform.Description.Should().Be(RuntimeInformation.OSDescription);
    }

    [Fact]
    public void Validate_WhenLocalWorkstationPostureAndNonProductionEnvironment_AllowsInMemoryRegistrations()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<InMemorySampleService>();

        Action act = () => ProductionServiceRegistrationPolicy.Validate(services);

        act.Should().NotThrow();
    }

    [Fact]
    public void ResolveComposedDataProvenance_LocalWorkstationWithInMemoryDurableStore_ForcesSimulatedLabel()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<IMoneyPathStore, InMemoryMoneyPathStore>();

        ProductionServiceRegistrationPolicy.ResolveComposedDataProvenance(services)
            .Should().Be(DataProvenance.Simulated);
    }

    [Fact]
    public void ResolveComposedDataProvenance_LocalWorkstationWithDurableStore_StaysReal()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<IMoneyPathStore, PostgresMoneyPathStore>();

        ProductionServiceRegistrationPolicy.ResolveComposedDataProvenance(services)
            .Should().Be(DataProvenance.Real);
    }

    [Fact]
    public void ResolveComposedDataProvenance_HonorsForcedProvenanceDeclaration()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<IMoneyPathStore, PostgresMoneyPathStore>();
        services.ForceDataProvenanceLabel(DataProvenance.Seeded);

        ProductionServiceRegistrationPolicy.ResolveComposedDataProvenance(services)
            .Should().Be(DataProvenance.Seeded);
    }

    [Fact]
    public void ValidateSupportedLocal_WhenDurabilityRequiredAndInMemoryStoreBound_RejectsStartup()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<IMoneyPathStore, InMemoryMoneyPathStore>();

        Action act = () => ProductionServiceRegistrationPolicy
            .ValidateSupportedLocal(services, requireDurableStores: true);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*requires durable money-path stores*InMemoryMoneyPathStore*");
    }

    [Fact]
    public void ValidateSupportedLocal_WhenDurabilityNotRequired_ForcesLabelInsteadOfThrowing()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.AddSingleton<IMoneyPathStore, InMemoryMoneyPathStore>();

        Action act = () => ProductionServiceRegistrationPolicy
            .ValidateSupportedLocal(services, requireDurableStores: false);

        act.Should().NotThrow();
        ProductionServiceRegistrationPolicy.ResolveComposedDataProvenance(services)
            .Should().Be(DataProvenance.Simulated);
    }

    [Theory]
    [InlineData(typeof(IMoneyPathStore), true)]
    [InlineData(typeof(ISampleReconciliationRepository), true)]
    [InlineData(typeof(IPlainService), false)]
    public void IsDurableStoreServiceType_FlagsStoreContracts(Type serviceType, bool expected)
    {
        ProductionServiceRegistrationPolicy.IsDurableStoreServiceType(serviceType).Should().Be(expected);
    }

    [Fact]
    public void ResolveComposedDataProvenance_DurableSelectionPersistsAcrossRecomposition()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();

        static DataProvenance Compose()
        {
            var services = new ServiceCollection();
            services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
            services.AddSingleton<IMoneyPathStore, PostgresMoneyPathStore>();
            return ProductionServiceRegistrationPolicy.ResolveComposedDataProvenance(services);
        }

        // Two independent compositions model two process starts: a durable selection stays Real both
        // times — it is never silently downgraded to a simulated label between restarts.
        Compose().Should().Be(DataProvenance.Real);
        Compose().Should().Be(DataProvenance.Real);
    }

    [Fact]
    public void DiagnosticsFeatureRegistration_WhenEnvironmentIsProduction_OmitsSampleDataGenerator()
    {
        using var environment = new EnvironmentVariableScope("ASPNETCORE_ENVIRONMENT", "Production");
        var services = new ServiceCollection();

        new DiagnosticsFeatureRegistration().Register(services, CompositionOptions.Default);

        services.Should().NotContain(descriptor =>
            descriptor.ServiceType == typeof(SampleDataGenerator));
    }

    [Fact]
    public void DiagnosticsFeatureRegistration_WhenEnvironmentIsNotProduction_RegistersSampleDataGenerator()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();

        new DiagnosticsFeatureRegistration().Register(services, CompositionOptions.Default);

        services.Should().ContainSingle(descriptor =>
            descriptor.ServiceType == typeof(SampleDataGenerator));
    }

    [Fact]
    public void ResolveDeclaredPosture_LastDeclarationWins()
    {
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);

        ProductionServiceRegistrationPolicy.ResolveDeclaredPosture(services)
            .Should().Be(MeridianDeploymentPosture.ProductionApi);
    }

    [Fact]
    public void ResolveDeclaredPosture_WithoutDeclaration_IsUnspecified()
    {
        ProductionServiceRegistrationPolicy.ResolveDeclaredPosture(new ServiceCollection())
            .Should().Be(MeridianDeploymentPosture.Unspecified);
    }

    [Fact]
    public void IsProductionEnvironment_HonorsApiDeploymentModeEnvironmentVariable()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var deploymentMode = new EnvironmentVariableScope("MERIDIAN_API_DEPLOYMENT_MODE", "ProductionApi");

        ProductionServiceRegistrationPolicy.IsProductionEnvironment().Should().BeTrue();
    }

    [Fact]
    public void EnsureIsolatedQuantLabIsAllowed_WhenProductionPostureAndEnabled_RejectsStartup()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.ProductionApi);

        Action act = () => ProductionServiceRegistrationPolicy
            .EnsureIsolatedQuantLabIsAllowed(services, enabled: true);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*not certified as a hostile-code sandbox*");
    }

    [Fact]
    public void EnsureIsolatedQuantLabIsAllowed_WhenPackagedBuildAndEnabled_RejectsStartup()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var packagedBuild = new EnvironmentVariableScope("MDC_PACKAGED_BUILD", "true");
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);

        Action act = () => ProductionServiceRegistrationPolicy
            .EnsureIsolatedQuantLabIsAllowed(services, enabled: true);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*packaged*");
    }

    [Fact]
    public void EnsureIsolatedQuantLabIsAllowed_WhenDevelopmentPosture_AllowsExplicitOptIn()
    {
        using var quietEnvironment = new ProductionEnvironmentQuietScope();
        using var packagedBuild = new EnvironmentVariableScope("MDC_PACKAGED_BUILD", null);
        using var customerBuild = new EnvironmentVariableScope("MERIDIAN_CUSTOMER_BUILD", null);
        var services = new ServiceCollection();
        services.DeclareMeridianDeploymentPosture(MeridianDeploymentPosture.LocalWorkstation);

        Action act = () => ProductionServiceRegistrationPolicy
            .EnsureIsolatedQuantLabIsAllowed(services, enabled: true);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(typeof(MarkerOnlyService))]
    [InlineData(typeof(InMemorySampleService))]
    [InlineData(typeof(NullSampleStore))]
    [InlineData(typeof(NoOpSampleJob))]
    [InlineData(typeof(FakeSampleGateway))]
    [InlineData(typeof(StubSampleClient))]
    [InlineData(typeof(SampleFixtureSeeder))]
    public void IsNonProductionOnlyImplementation_FlagsMarkersAndProhibitedNamePrefixes(Type implementationType)
    {
        ProductionServiceRegistrationPolicy
            .IsNonProductionOnlyImplementation(implementationType)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(typeof(AllowedService))]
    [InlineData(typeof(NullableValueHelper))]
    [InlineData(typeof(SamplerService))]
    public void IsNonProductionOnlyImplementation_DoesNotFlagNonMatchingNames(Type implementationType)
    {
        ProductionServiceRegistrationPolicy
            .IsNonProductionOnlyImplementation(implementationType)
            .Should().BeFalse();
    }

    [Fact]
    public void IsNonProductionOnlyImplementation_HonorsProductionSafeOptOutForNameMatches()
    {
        ProductionServiceRegistrationPolicy
            .IsNonProductionOnlyImplementation(typeof(NullSafeApprovedService))
            .Should().BeFalse();
    }

    [Fact]
    public void IsNonProductionOnlyImplementation_OptOutCannotOverrideExplicitMarker()
    {
        ProductionServiceRegistrationPolicy
            .IsNonProductionOnlyImplementation(typeof(InMemoryMarkedService))
            .Should().BeTrue();
    }

    [NonProductionOnlyImplementation]
    private sealed class MarkerOnlyService;

    // Durable money-path store contract (name contains "Store") plus in-memory and durable bindings.
    private interface IMoneyPathStore;

    private sealed class InMemoryMoneyPathStore : IMoneyPathStore;

    private sealed class PostgresMoneyPathStore : IMoneyPathStore;

    private interface ISampleReconciliationRepository;

    private interface IPlainService;

    private sealed class InMemorySampleService;

    private sealed class NullSampleStore;

    private sealed class NoOpSampleJob;

    private sealed class FakeSampleGateway;

    private sealed class StubSampleClient;

    private sealed class SampleFixtureSeeder;

    // Prohibited prefix followed by a lowercase letter is a different word, not a policy match.
    private sealed class NullableValueHelper;

    private sealed class SamplerService;

    [ProductionSafeImplementation("test fixture: intentional production-safe null object")]
    private sealed class NullSafeApprovedService;

    [ProductionSafeImplementation("test fixture: opt-out must not override the explicit marker")]
    private sealed class InMemoryMarkedService : INonProductionOnlyService;

    private sealed class AllowedService;
}

/// <summary>Scoped environment-variable override restored on dispose.</summary>
internal sealed class EnvironmentVariableScope : IDisposable
{
    private readonly string _name;
    private readonly string? _originalValue;

    public EnvironmentVariableScope(string name, string? value)
    {
        _name = name;
        _originalValue = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(_name, _originalValue);
}

/// <summary>
/// Clears every environment variable the production policy consults so posture-driven tests are
/// deterministic on hosts that export production-like environments.
/// </summary>
internal sealed class ProductionEnvironmentQuietScope : IDisposable
{
    private static readonly string[] VariableNames =
    [
        "ASPNETCORE_ENVIRONMENT",
        "DOTNET_ENVIRONMENT",
        "MERIDIAN_ENVIRONMENT",
        "MERIDIAN_DEPLOYMENT_ENVIRONMENT",
        "MERIDIAN_MODE",
        "MERIDIAN_API_DEPLOYMENT_MODE"
    ];

    private readonly EnvironmentVariableScope[] _scopes =
        VariableNames.Select(name => new EnvironmentVariableScope(name, null)).ToArray();

    public void Dispose()
    {
        foreach (var scope in _scopes)
        {
            scope.Dispose();
        }
    }
}
