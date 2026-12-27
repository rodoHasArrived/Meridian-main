using FluentAssertions;
using Meridian.Contracts.StrategyEngine;
using Meridian.Strategies.Services;
using Meridian.Tests.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed class StrategyEngineValidationServiceTests : StrategyDefinitionContractTests
{
    protected override void Register(IServiceCollection services) =>
        services.AddSingleton<IStrategyEngineDefinitionProvider, CoveredCallStrategyDefinitionProvider>();

    protected override StrategyEngineRunRequest ValidRequest() => CreateCoveredCallRequest();
    protected override IReadOnlyList<StrategyEngineDataAvailability> CompleteInputs() => CreateCoveredCallAvailability();

    [Theory]
    [Trait("Category", "ModularityBaseline")]
    [InlineData("1", true, "27bb3c260995e51b8f6f8778543c79d71b96c603a4f32ca636a1ff1c0f8d9ea1")]
    [InlineData("missing-version", false, "3bdfd4ce0dcb084685b645530794312bac665b5f274d15bed1276c12cd7dc147")]
    public void Validate_RequiresExactCoveredCallVersionAndRetainsRequestedInputs(
        string version, bool valid, string expectedHash)
    {
        var request = CreateCoveredCallRequest() with { StrategyVersion = version };
        var result = CreateService().Validate(request, CreateCoveredCallAvailability());
        var replay = CreateService().Validate(request, CreateCoveredCallAvailability().Reverse().ToArray());

        result.IsValid.Should().Be(valid);
        result.IsDegraded.Should().BeFalse();
        result.Evidence.StrategyId.Should().Be("covered-call");
        result.Evidence.StrategyVersion.Should().Be(version);
        result.InputHash.Should().Be(expectedHash);
        result.Evidence.InputHash.Should().Be(result.InputHash);
        result.Evidence.OutputHash.Should().BeNull();
        result.Evidence.DataSourceReferences.Should().Equal(
            "fixture:bars:spy", "fixture:options-chain:spy", "fixture:positions:spy");
        replay.Should().BeEquivalentTo(result, options => options
            .Excluding(item => item.Evidence.CapturedAt).WithStrictOrdering());

        if (valid)
        {
            result.Findings.Should().BeEmpty();
            return;
        }

        var blocker = result.Findings.Should().ContainSingle().Which;
        blocker.Code.Should().Be("strategy-definition-missing");
        blocker.Severity.Should().Be(StrategyEngineValidationSeverity.Blocker);
        blocker.Target.Should().Be(nameof(request.StrategyId));
    }

    [Fact]
    public void Validate_WithCoveredCallRequestAndDataAvailability_ProducesStableInputHashAndEvidence()
    {
        var service = CreateService();
        var request = CreateCoveredCallRequest(new Dictionary<string, string>
        {
            ["underlying"] = "SPY",
            ["daysToExpiration"] = "30",
            ["targetDelta"] = "0.30",
            ["contracts"] = "1",
            ["maxAssignmentRisk"] = "0.25"
        });
        var availability = CreateCoveredCallAvailability();

        var first = service.Validate(request, availability);
        var second = service.Validate(request with { Universe = ["spy"] }, availability);

        first.IsValid.Should().BeTrue();
        first.IsDegraded.Should().BeFalse();
        first.Findings.Should().BeEmpty();
        first.InputHash.Should().Be(second.InputHash);
        first.Evidence.EvidenceId.Should().StartWith("strategy-engine:");
        first.Evidence.DataSourceReferences.Should().Contain("fixture:options-chain:spy");
        first.Evidence.EvidenceRoute.Should().Be("/workstation/reporting/evidence");
    }

    [Fact]
    public void Validate_WithInvalidParameterAndMissingBlockingData_BlocksRunWithActionableFindings()
    {
        var service = CreateService();
        var request = CreateCoveredCallRequest(new Dictionary<string, string>
        {
            ["underlying"] = "SPY",
            ["daysToExpiration"] = "180",
            ["targetDelta"] = "not-a-number",
            ["contracts"] = "1",
            ["maxAssignmentRisk"] = "0.25"
        });

        var result = service.Validate(request, []);

        result.IsValid.Should().BeFalse();
        result.Findings.Should().Contain(finding => finding.Code == "parameter-max" && finding.Target == "parameters.daysToExpiration");
        result.Findings.Should().Contain(finding => finding.Code == "parameter-type" && finding.Target == "parameters.targetDelta");
        result.Findings.Should().Contain(finding =>
            finding.Code == "dependency-missing" &&
            finding.Severity == StrategyEngineValidationSeverity.Blocker &&
            finding.HandoffRoute == "/workstation/data");
    }

    [Fact]
    public void Validate_WithDegradedOpenLotDependency_AllowsRunButMarksEvidenceDegraded()
    {
        var service = CreateService();
        var availability = CreateCoveredCallAvailability()
            .Where(static item => item.DependencyId != "position-lots")
            .Append(new StrategyEngineDataAvailability(
                DependencyId: "position-lots",
                IsAvailable: false,
                SourceReference: null,
                DegradationReason: "Position lot import has not run."))
            .ToArray();

        var result = service.Validate(CreateCoveredCallRequest(), availability);

        result.IsValid.Should().BeTrue();
        result.IsDegraded.Should().BeTrue();
        result.Findings.Should().Contain(finding =>
            finding.Code == "dependency-missing" &&
            finding.Severity == StrategyEngineValidationSeverity.Warning &&
            finding.Message.Contains("Position lot import", StringComparison.Ordinal));
        result.Evidence.Warnings.Should().Contain(message => message.Contains("Position lot import", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_WithBlankMetadataAndNullCollections_ReturnsStructuredBlockersInsteadOfThrowing()
    {
        var service = CreateService();
        var request = new StrategyEngineRunRequest(
            StrategyId: " ",
            StrategyVersion: null!,
            Parameters: null!,
            Universe: null!,
            From: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            To: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            DataSource: null!,
            Mode: StrategyEngineRunMode.Backtest);

        var act = () => service.Validate(request, []);

        var result = act.Should().NotThrow().Subject;
        result.IsValid.Should().BeFalse();
        result.Findings.Should().Contain(finding => finding.Code == "strategy-id-required");
        result.Findings.Should().Contain(finding => finding.Code == "strategy-version-required");
        result.Findings.Should().Contain(finding => finding.Code == "data-source-required");
        result.Findings.Should().Contain(finding => finding.Code == "universe-required");
    }

    [Fact]
    public void InjectedDefinitions_ResolveOpaqueVersionsWithoutAuthorizingExecution()
    {
        var services = new ServiceCollection();
        services.AddSingleton<StrategyDesignService>();
        services.AddSingleton<IStrategyEngineDefinitionProvider, CoveredCallStrategyDefinitionProvider>();
        services.AddSingleton<IStrategyEngineDefinitionProvider, DesignerStrategyDefinitionProvider>();
        services.AddSingleton<IStrategyEngineDefinitionProvider>(new FixtureProvider(
            Fixture("old") with { Name = "Zulu" }, Fixture("v-next") with { Name = "Alpha" }));
        services.AddSingleton<StrategyEngineRegistry>();
        services.AddSingleton<StrategyEngineValidationService>();
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<StrategyEngineRegistry>();
        registry.GetExact("covered-call", "1").Should().NotBeNull();
        registry.Browse("fixture")!.Version.Should().Be("v-next");
        registry.GetExact("FIXTURE", "old")!.Name.Should().Be("Zulu");
        registry.GetExact("fixture", "missing").Should().BeNull();

        var validator = provider.GetRequiredService<StrategyEngineValidationService>();
        var request = CreateCoveredCallRequest() with { StrategyId = "fixture", StrategyVersion = "old" };
        var blocked = validator.Validate(request, CreateCoveredCallAvailability());
        blocked.IsValid.Should().BeFalse();
        blocked.Findings.Should().Contain(finding => finding.Code == "unsupported-mode");
        var review = validator.Validate(request with { Mode = StrategyEngineRunMode.ReviewOnly }, CreateCoveredCallAvailability());
        review.IsValid.Should().BeTrue();
        review.Evidence.StrategyVersion.Should().Be("old");
        validator.Validate(request with { StrategyVersion = "new" }, []).Findings
            .Should().Contain(finding => finding.Code == "strategy-definition-missing");
    }

    [Fact]
    public void Registration_CapturesValidationInputsBeforeAProviderCanChangeThem()
    {
        var modes = new List<StrategyEngineRunMode> { StrategyEngineRunMode.ReviewOnly };
        var values = new List<string> { "SPY" };
        var parameters = new List<StrategyEngineParameterDefinition>
        {
            Fixture("1").ParameterSchema.First() with { AllowedValues = values }
        };
        var registry = new StrategyEngineRegistry(new(),
            [new FixtureProvider(Fixture("1") with { SupportedModes = modes, ParameterSchema = parameters })]);
        modes.Add(StrategyEngineRunMode.Backtest);
        values.Add("OTHER");
        parameters.Clear();

        var captured = registry.GetExact("fixture", "1")!;
        captured.SupportedModes.Should().Equal(StrategyEngineRunMode.ReviewOnly);
        captured.ParameterSchema.Single().AllowedValues.Should().Equal("SPY");
        var result = new StrategyEngineValidationService(registry)
            .Validate(CreateCoveredCallRequest() with { StrategyId = "fixture" }, CreateCoveredCallAvailability());
        result.Findings.Should().Contain(finding => finding.Code == "unsupported-mode");
    }

    [Fact]
    public void Registration_RejectsDuplicateStrategyVersionsInEitherOrder()
    {
        var left = new FixtureProvider(Fixture("a") with { Owner = "Research" });
        var right = new FixtureProvider(Fixture("A") with { StrategyId = "FIXTURE", Owner = "Risk" });
        Action forward = () => _ = new StrategyEngineRegistry(new(), [left, right]);
        Action reverse = () => _ = new StrategyEngineRegistry(new(), [right, left]);
        var error = forward.Should().Throw<InvalidOperationException>().Which.Message;
        error.Should().Contain("Research").And.Contain("Risk").And.Contain("fixture/a");
        reverse.Should().Throw<InvalidOperationException>().Which.Message.Should().Be(error);
    }

    [Theory]
    [InlineData("", "v1", "Research", "ID")]
    [InlineData(" fixture", "v1", "Research", "ID")]
    [InlineData("fixture", " v1 ", "Research", "version")]
    [InlineData("synthetic", " ", "Research", "version")]
    [InlineData("synthetic", "v1", "", "owner")]
    public void Registration_RejectsMissingMetadata(string id, string version, string owner, string reason)
    {
        var provider = new FixtureProvider(Fixture("v1") with { SupportedModes = [StrategyEngineRunMode.Backtest] },
            Fixture(version) with { StrategyId = id, Owner = owner });
        Action register = () => _ = new StrategyEngineRegistry(new(), [provider]);
        register.Should().Throw<InvalidOperationException>().Which.Message
            .Should().Contain(nameof(FixtureProvider)).And.Contain(reason);
    }

    private static StrategyEngineDefinition Fixture(string version) =>
        new CoveredCallStrategyDefinitionProvider().GetDefinitions().Single() with
        {
            StrategyId = "fixture",
            Version = version,
            Owner = "Fixture",
            SupportedModes = [StrategyEngineRunMode.ReviewOnly]
        };

    private sealed class FixtureProvider(params StrategyEngineDefinition[] definitions) : IStrategyEngineDefinitionProvider
    {
        public IReadOnlyList<StrategyEngineDefinition> GetDefinitions() => definitions;
    }

    private static StrategyEngineValidationService CreateService()
    {
        var designService = new StrategyDesignService();
        var registry = new StrategyEngineRegistry(designService);
        return new StrategyEngineValidationService(registry);
    }

    private static StrategyEngineRunRequest CreateCoveredCallRequest(IReadOnlyDictionary<string, string>? parameters = null)
        => new(
            StrategyId: "covered-call",
            StrategyVersion: "1",
            Parameters: parameters ?? new Dictionary<string, string>
            {
                ["underlying"] = "SPY",
                ["daysToExpiration"] = "30",
                ["targetDelta"] = "0.30",
                ["contracts"] = "1",
                ["maxAssignmentRisk"] = "0.25"
            },
            Universe: ["SPY"],
            From: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            To: new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            DataSource: "fixture",
            Mode: StrategyEngineRunMode.Backtest,
            CostModel: "fixed",
            SlippageModel: "midpoint");

    private static IReadOnlyList<StrategyEngineDataAvailability> CreateCoveredCallAvailability()
        =>
        [
            new(
                DependencyId: "underlying-bars",
                IsAvailable: true,
                AvailableFrom: new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                AvailableTo: new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
                LastUpdatedAt: new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
                SourceReference: "fixture:bars:spy"),
            new(
                DependencyId: "options-chain",
                IsAvailable: true,
                AvailableFrom: new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
                AvailableTo: new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
                LastUpdatedAt: new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
                SourceReference: "fixture:options-chain:spy"),
            new(
                DependencyId: "position-lots",
                IsAvailable: true,
                SourceReference: "fixture:positions:spy")
        ];
}
