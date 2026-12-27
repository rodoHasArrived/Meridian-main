using FluentAssertions;
using Meridian.Contracts.StrategyEngine;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meridian.Tests.Extensibility;

/// <summary>One valid revision with at least one blocking data input. Override only the three fixtures.</summary>
public abstract class StrategyDefinitionContractTests
{
    protected abstract void Register(IServiceCollection services);
    protected abstract StrategyEngineRunRequest ValidRequest();
    protected abstract IReadOnlyList<StrategyEngineDataAvailability> CompleteInputs();

    [Fact]
    public void ExactRevision_ReplaysWithStableEvidenceAndRefusesUnknownVersions()
    {
        using var host = CreateHost();
        var request = ValidRequest();
        var registry = host.GetServices<StrategyEngineRegistry>().Should().ContainSingle().Which;
        var validator = host.GetServices<StrategyEngineValidationService>().Should().ContainSingle().Which;
        var definition = registry.GetExact(request.StrategyId, request.StrategyVersion);
        definition.Should().NotBeNull();
        definition!.Owner.Should().NotBeNullOrWhiteSpace();
        var first = validator.Validate(request, CompleteInputs());
        first.IsValid.Should().BeTrue(string.Join(", ", first.Findings.Select(finding => finding.Message)));
        var second = validator.Validate(request, CompleteInputs().Reverse().ToArray());
        second.InputHash.Should().Be(first.InputHash);
        second.Evidence.StrategyVersion.Should().Be(request.StrategyVersion);
        var absent = validator.Validate(request with { StrategyVersion = "absent-fixture-revision" }, CompleteInputs());
        absent.IsValid.Should().BeFalse();
        absent.Findings.Should().Contain(finding => finding.Code == "strategy-definition-missing");
    }

    [Fact]
    public void DuplicateDefinition_FailsAtRegistrationWithIdentityAndVersion()
    {
        using var host = CreateHost();
        var registered = host.GetServices<IStrategyEngineDefinitionProvider>().ToArray();
        var request = ValidRequest();
        var owner = registered.Single(provider => provider.GetDefinitions().Any(definition =>
            definition.StrategyId == request.StrategyId && definition.Version == request.StrategyVersion));
        var build = () => new StrategyEngineRegistry(new StrategyDesignService(), [.. registered, owner]);
        build.Should().Throw<InvalidOperationException>().WithMessage($"*{request.StrategyId}*{request.StrategyVersion}*");
    }

    [Fact]
    public void MissingBlockingInput_NamesTheRequiredDependency()
    {
        using var host = CreateHost();
        var request = ValidRequest();
        var registry = host.GetRequiredService<StrategyEngineRegistry>();
        var required = registry.GetExact(request.StrategyId, request.StrategyVersion)!.RequiredDataInputs
            .Where(input => input.MissingDataPolicy == StrategyEngineMissingDataPolicy.Block).ToArray();
        required.Should().NotBeEmpty("this suite verifies strategies with at least one mandatory input");
        var validator = host.GetRequiredService<StrategyEngineValidationService>();
        foreach (var missing in required)
        {
            var incomplete = CompleteInputs().Where(input => !string.Equals(input.DependencyId,
                missing.DependencyId, StringComparison.OrdinalIgnoreCase)).ToArray();
            var result = validator.Validate(request, incomplete);
            result.IsValid.Should().BeFalse();
            result.Findings.Should().Contain(finding => finding.Code == "dependency-missing"
                && finding.Target == "data." + missing.DependencyId
                && finding.Severity == StrategyEngineValidationSeverity.Blocker);
        }
    }

    private ServiceProvider CreateHost()
    {
        var services = new ServiceCollection();
        services.AddSingleton<StrategyDesignService>();
        Register(services);
        services.TryAddSingleton<StrategyEngineRegistry>();
        services.TryAddSingleton<StrategyEngineValidationService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
