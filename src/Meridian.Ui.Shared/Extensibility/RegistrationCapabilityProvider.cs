using Meridian.Application.Composition;
using Meridian.Contracts.Extensibility;
using Meridian.Core.Diagnostics;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Extensibility;

/// <summary>Reports discovery and validation prerequisites without starting services or executing commands.</summary>
internal sealed class RegistrationCapabilityProvider(
    IServiceProviderIsService services, HostCapabilityPlan? host = null) : IExtensionCapabilityProvider
{
    public IReadOnlyList<ExtensionCapabilityDto> GetCapabilities() =>
    [
        ExtensionDiagnostics.Describe("workflow-library", "Workstation",
            services.IsService(typeof(WorkflowLibraryService)),
            ("workflow-actions", services.IsService(typeof(IWorkflowActionCatalog)))),
        ExtensionDiagnostics.Describe("strategy-validation", "Strategies",
            services.IsService(typeof(StrategyEngineValidationService)),
            ("strategy-registry", services.IsService(typeof(StrategyEngineRegistry))),
            ("strategy-design", services.IsService(typeof(StrategyDesignService)))),
        .. host?.Describe(services) ?? []
    ];
}
