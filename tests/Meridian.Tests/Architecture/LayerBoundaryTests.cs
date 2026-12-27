using System.Text.RegularExpressions;
using ArchUnitNET.Domain;
using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using ArchUnitNET.xUnit;
using Xunit;
// Import ArchRuleDefinition statically for concise fluent rules.
using static ArchUnitNET.Fluent.ArchRuleDefinition;
// Alias the ArchUnitNET domain type to avoid collision with this test's namespace.
using ArchModel = ArchUnitNET.Domain.Architecture;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Architecture tests that enforce the layer-boundary rules defined in
/// <c>docs/architecture/layer-boundaries.md</c> and the ADR quick-reference table.
///
/// Rules enforced:
/// <list type="bullet">
///   <item>Contracts is a leaf — it must not depend on any other project (including Domain and Infrastructure).</item>
///   <item>ProviderSdk must only depend on Contracts.</item>
///   <item>Domain must not depend on Infrastructure.</item>
///   <item>Infrastructure must not reference Storage, directly or transitively, in the evaluated project graph.</item>
///   <item>Adapter namespaces must not cross-reference peer adapters.</item>
/// </list>
/// </summary>
public sealed class LayerBoundaryTests
{
    // Assembly ownership includes SDK contracts retained in Infrastructure namespaces
    // for plugin compatibility, as well as ProviderSdk subnamespaces.
    // ArchUnit compares the full assembly identity, including version/culture/token.
    // Anchoring the runtime identity avoids both empty simple-name matches and
    // accidental selection of an assembly that merely shares the name prefix.
    private static readonly IObjectProvider<IType> ProviderSdkTypes = Types()
        .That().ResideInAssemblyMatching("^" + Regex.Escape(typeof(Meridian.Infrastructure.IMarketDataClient).Assembly.FullName!) + "$");

    private static readonly IObjectProvider<IType> InfrastructureTypes = Types()
        .That().ResideInAssemblyMatching("^" + Regex.Escape(typeof(Meridian.Infrastructure.Adapters.Core.ProviderTemplate).Assembly.FullName!) + "$");

    // Assembly/type inspection cannot see an unused ProjectReference. Evaluate the
    // source project graph separately, including imported and transitive edges.
    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public async Task Infrastructure_ShouldNot_Reference_Storage_DirectlyOrTransitively(string configuration)
    {
        var source = ProjectReferenceGraph.SourceDirectory;
        await ProjectReferenceGraph.AssertNoDependencyAsync(
            Path.Combine(source, "Meridian.Infrastructure", "Meridian.Infrastructure.csproj"),
            Path.Combine(source, "Meridian.Storage", "Meridian.Storage.csproj"),
            configuration);
    }

    [Theory]
    [InlineData(typeof(Meridian.Application.SecurityMaster.ISecurityMasterWorkbenchQueryService))]
    [InlineData(typeof(Meridian.Instruments.FixedIncome.IBondReferenceService))]
    [InlineData(typeof(Meridian.Strategies.Services.StrategyEngineRegistry))]
    [InlineData(typeof(Meridian.FinancialOperations.Reconciliation.StatementReconciliationService))]
    public void BusinessAssembly_DoesNotReferenceWorkstationBinaries(System.Type owner)
    {
        // A binary reference can bypass the project graph. Namespace checks would also
        // mistake compatible types in Workstation.Abstractions for the HTTP adapter.
        var forbidden = owner.Assembly.GetReferencedAssemblies()
            .Where(reference => ModuleMapDependencyDirectionTests.UiProjects.Contains(reference.Name, StringComparer.OrdinalIgnoreCase)
                || reference.Name == "Meridian.Desktop"); // Wpf's Windows assembly name.
        Assert.Empty(forbidden);
    }

    // Build the architecture model once per test class.
    private static readonly Lazy<ArchModel> Architecture = new(() => new ArchLoader()
        .LoadAssemblies(
            // Leaf / shared contracts
            typeof(Meridian.Contracts.Domain.ProviderId).Assembly,
            typeof(Meridian.Contracts.Api.UiApiRoutes).Assembly,
            // Provider SDK
            typeof(Meridian.Infrastructure.Adapters.Core.IProviderMetadata).Assembly,
            // Domain
            typeof(Meridian.Domain.Events.MarketEvent).Assembly,
            // Application
            typeof(Meridian.FinancialOperations.Reconciliation.StatementReconciliationService).Assembly,
            // UI services
            typeof(Meridian.Ui.Services.ApiClientService).Assembly,
            // Infrastructure (adapters, providers, resilience)
            typeof(Meridian.Infrastructure.Adapters.Core.ProviderTemplate).Assembly)
        .Build());

    // ------------------------------------------------------------------ //
    //  Contracts — leaf project (no upstream dependencies)                //
    // ResideInNamespaceMatching / ResideInAssemblyMatching are used here  //
    // because ResideInNamespace and ResideInAssembly do exact matching;   //
    // Contracts types live in sub-namespaces (Meridian.Contracts.*)
    // and assembly-level rules require distinguishing Infrastructure.dll  //
    // from ProviderSdk.dll (both share the Infrastructure namespace).     //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Contracts_ShouldNot_DependOn_Domain()
    {
        var rule = Types()
            .That().ResideInNamespaceMatching(@"^Meridian\.Contracts\.")
            .Should().NotDependOnAny(
                Types().That().ResideInNamespaceMatching(@"^Meridian\.Domain\."))
            .Because("Contracts is a leaf project that must have zero upstream project dependencies (ADR-001).");

        rule.Check(Architecture.Value);
    }

    [Fact]
    public void Contracts_ShouldNot_DependOn_Infrastructure()
    {
        var rule = Types()
            .That().ResideInNamespaceMatching(@"^Meridian\.Contracts\.")
            .Should().NotDependOnAny(
                Types().That().Are(InfrastructureTypes))
            .Because("Contracts is a leaf project that must have zero upstream project dependencies (ADR-001).");

        rule.Check(Architecture.Value);
    }

    // ------------------------------------------------------------------ //
    //  Domain — must not depend on Infrastructure                         //
    // ------------------------------------------------------------------ //

    [Fact]
    public void Domain_ShouldNot_DependOn_Infrastructure()
    {
        var domainAssembly = typeof(Meridian.Domain.Events.MarketEvent).Assembly;

        var forbiddenReferences = domainAssembly
            .GetReferencedAssemblies()
            .Where(reference => reference.Name is "Meridian.Infrastructure")
            .Select(reference => reference.Name)
            .ToArray();

        Assert.Empty(forbiddenReferences);
    }

    // ------------------------------------------------------------------ //
    //  ProviderSdk — must only depend on Contracts                        //
    // ------------------------------------------------------------------ //

    [Fact]
    public void ProviderSdk_ShouldNot_DependOn_Domain()
    {
        var rule = Types()
            .That().Are(ProviderSdkTypes)
            .Should().NotDependOnAny(
                Types().That().ResideInNamespaceMatching(@"^Meridian\.Domain\."))
            .Because("ProviderSdk must only reference Contracts to stay thin and reusable (ADR-001).");

        rule.Check(Architecture.Value);
    }

    [Fact]
    public void ProviderSdk_ShouldNot_DependOn_Infrastructure()
    {
        var rule = Types()
            .That().Are(ProviderSdkTypes)
            .Should().NotDependOnAny(
                Types().That().Are(InfrastructureTypes))
            .Because("ProviderSdk must only reference Contracts to stay thin and reusable (ADR-001).");

        rule.Check(Architecture.Value);
    }

    [Fact]
    public void InfrastructureSelector_UsesAssemblyOwnershipRatherThanSharedNamespace()
    {
        var selected = InfrastructureTypes.GetObjects(Architecture.Value).ToArray();
        Assert.Contains(selected, type => type.FullName == typeof(Meridian.Infrastructure.Adapters.Core.ProviderTemplate).FullName);
        Assert.DoesNotContain(selected, type => type.FullName == typeof(Meridian.Infrastructure.IMarketDataClient).FullName);
    }

    [Theory]
    [InlineData(typeof(Meridian.Infrastructure.IMarketDataClient), typeof(Meridian.Contracts.Configuration.SymbolConfig))]
    [InlineData(typeof(Meridian.ProviderSdk.AccountingSystem.IAccountingSystemProvider), typeof(Meridian.Contracts.AccountingSystem.AccountingSystemImportRequestDto))]
    public void ProviderSdkSelector_CoversCompatibilityAndNestedNamespaceDependencyEdges(System.Type contract, System.Type dependency)
    {
        Assert.Contains(ProviderSdkTypes.GetObjects(Architecture.Value), type => type.FullName == contract.FullName);

        // Deliberately forbid an existing, permitted Contracts edge for this one
        // contract. Rejection proves the owner selector reaches its dependencies,
        // even when the contract's namespace differs from its owning assembly.
        var characterization = Types().That().Are(ProviderSdkTypes).And().HaveFullName(contract.FullName!)
            .Should().NotDependOnAny(Types().That().HaveFullName(dependency.FullName!));

        var failure = Assert.Throws<FailedArchRuleException>(() => characterization.Check(Architecture.Value));
        Assert.Contains(contract.FullName!, failure.Message);
        Assert.Contains(dependency.FullName!, failure.Message);
    }

    // ------------------------------------------------------------------ //
    //  Adapter cross-references — adapters must not depend on peer adapters //
    // ------------------------------------------------------------------ //

    [Fact]
    public void AlpacaAdapter_ShouldNot_DependOn_PolygonAdapter()
    {
        var rule = Types()
            .That().ResideInNamespace("Meridian.Infrastructure.Adapters.Alpaca")
            .Should().NotDependOnAny(
                Types().That().ResideInNamespace("Meridian.Infrastructure.Adapters.Polygon"))
            .Because("Provider adapters must not cross-reference peer adapters to keep them independently deployable.");

        rule.Check(Architecture.Value);
    }

    [Fact]
    public void PolygonAdapter_ShouldNot_DependOn_AlpacaAdapter()
    {
        var rule = Types()
            .That().ResideInNamespace("Meridian.Infrastructure.Adapters.Polygon")
            .Should().NotDependOnAny(
                Types().That().ResideInNamespace("Meridian.Infrastructure.Adapters.Alpaca"))
            .Because("Provider adapters must not cross-reference peer adapters to keep them independently deployable.");

        rule.Check(Architecture.Value);
    }

    [Fact]
    public void FinnhubAdapter_ShouldNot_DependOn_AlpacaAdapter()
    {
        var rule = Types()
            .That().ResideInNamespace("Meridian.Infrastructure.Adapters.Finnhub")
            .Should().NotDependOnAny(
                Types().That().ResideInNamespace("Meridian.Infrastructure.Adapters.Alpaca"))
            .Because("Provider adapters must not cross-reference peer adapters to keep them independently deployable.");

        rule.Check(Architecture.Value);
    }

    // ------------------------------------------------------------------ //
    //  Provider-local constants stay internal                             //
    // ------------------------------------------------------------------ //

    [Fact]
    public void AlpacaConstants_ShouldBe_Internal()
    {
        AssertProviderLocalNamesAreInternal(
            "Meridian.Infrastructure.Adapters.Alpaca",
            "Constants",
            "Endpoints",
            "RateLimits",
            "MessageTypes",
            "Actions",
            "DedupLimits");
    }

    [Fact]
    public void PolygonConstants_ShouldBe_Internal()
    {
        AssertProviderLocalNamesAreInternal(
            "Meridian.Infrastructure.Adapters.Polygon",
            "Constants",
            "Endpoints",
            "RateLimits",
            "MessageTypes",
            "EventTypes",
            "Actions",
            "Feeds",
            "ApiKeyLimits");
    }

    [Fact]
    public void FinnhubConstants_ShouldBe_Internal()
    {
        AssertProviderLocalNamesAreInternal(
            "Meridian.Infrastructure.Adapters.Finnhub",
            "Constants",
            "Endpoints",
            "RateLimits",
            "Headers",
            "Resolutions",
            "CandleStatus");
    }

    [Fact]
    public void ReconciliationContext_ShouldNot_DependOn_UiShared_Or_UiServices()
    {
        var reconciliationAssembly = typeof(Meridian.FinancialOperations.Reconciliation.StatementReconciliationContextAdapter).Assembly;

        var forbiddenReferences = reconciliationAssembly
            .GetReferencedAssemblies()
            .Where(reference => reference.Name is "Meridian.Ui.Shared" or "Meridian.Ui.Services")
            .Select(reference => reference.Name)
            .ToArray();

        Assert.Empty(forbiddenReferences);
    }

    private static void AssertProviderLocalNamesAreInternal(string providerNamespace, params string[] suffixes)
    {
        var providerLocalTypes = typeof(Meridian.Infrastructure.Adapters.Core.ProviderTemplate).Assembly
            .GetTypes()
            .Where(type =>
                string.Equals(type.Namespace, providerNamespace, StringComparison.Ordinal) &&
                suffixes.Any(suffix => type.Name.EndsWith(suffix, StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(providerLocalTypes);
        foreach (var type in providerLocalTypes)
        {
            Assert.False(
                type.IsVisible,
                $"{type.FullName} must stay internal because provider-local constants and endpoint strings are implementation details that must not leak into the public API.");
        }
    }

    [Fact]
    public void WorkerProcessLaunches_MustUseTheEnvironmentAllowlist()
    {
        // Existing shell, installation, host lifecycle, filesystem and repo tooling launches
        // are not script workers. New raw process launch sites require explicit review.
        HashSet<string> nonWorkers =
        [
            "Meridian.Launcher/Program.cs",
            "Meridian.LifecycleSupervisor/LifecycleSupervisorDatabase.cs",
            "Meridian.LifecycleSupervisor/LifecycleSupervisorRuntime.cs",
            "Meridian.Mcp/Tools/AuditTools.cs",
            "Meridian.Mcp/Tools/ToolProcessExecution.cs",
            "Meridian.Setup/Program.cs",
            "Meridian.Storage/Services/FilePermissionsService.cs",
            "Meridian.Ui.Shared/Services/DesktopWorkstationLaunchService.cs",
            "Meridian.Wpf/Services/BackendServiceManager.cs",
            "Meridian.Wpf/Services/SetupWizardStateService.cs",
            "Meridian.Wpf/ViewModels/DiagnosticsPageViewModel.cs",
            "Meridian.Wpf/ViewModels/InvestigationsViewModel.cs",
            "Meridian.Wpf/ViewModels/SettingsViewModel.cs",
            "Meridian.Wpf/ViewModels/WelcomePageViewModel.cs",
            "Meridian.Wpf/Views/HelpPage.xaml.cs"
        ];

        var src = ProjectReferenceGraph.SourceDirectory;
        var rawLaunch = new Regex(@"\bProcess\s*\.\s*Start\b|\bnew\s+(?:System\.Diagnostics\.)?Process\s*[({]");
        var containedLaunch = new Regex(@"\bContainedProcess\s*\.\s*Start\b");
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (path.Split('/').Any(segment => segment is "bin" or "obj" or "node_modules"))
                continue;

            var source = File.ReadAllText(file);
            if (containedLaunch.IsMatch(source))
            {
                Assert.True(source.Contains("WorkerProcessLauncher.ApplyEnvironmentAllowlist(", StringComparison.Ordinal),
                    $"{path} must apply the shared environment allowlist before launching a contained worker.");
            }

            if (!nonWorkers.Contains(path) && rawLaunch.IsMatch(source))
            {
                Assert.True(path is "Meridian.ProcessIsolation/ContainedProcess.cs" or "Meridian.ProcessIsolation/WorkerProcessLauncher.cs",
                    $"{path} must launch workers through the shared process-isolation helpers.");
            }
        }
    }

    [Fact]
    public void UiReconciliationApi_ShouldNot_DependOn_InfrastructureReconciliation()
    {
        var rule = Types()
            .That().ResideInNamespaceMatching(@"^Meridian\.Ui\.Services\.Services\.Reconciliation\.")
            .Should().NotDependOnAny(
                Types().That().ResideInNamespaceMatching(@"^Meridian\.Infrastructure\.Reconciliation\."))
            .Because("UI reconciliation services should consume application-owned workflows instead of orchestrating infrastructure reconciliation storage directly.")
            .WithoutRequiringPositiveResults();

        rule.Check(Architecture.Value);
    }
}
