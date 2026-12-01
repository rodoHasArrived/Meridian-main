using System.Text.Json;
using Meridian.Rehearsal.Tests.Runner;
using Meridian.Rehearsal.Tests.Scenarios;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Rehearsal.Tests.Hosting;

/// <summary>
/// Named operations for work the product exposes no route for. The list is closed and short on
/// purpose: each entry says why a route cannot be used, and the bundle marks the step as a
/// service call so a reader can see which evidence did not come through the shared API.
/// </summary>
public sealed class ServiceStepHandler(RehearsalHost host) : IRehearsalStepHandler
{
    /// <summary>
    /// Binds a fund profile to the scenario tenant and company. In the product this happens as a
    /// side effect of onboarding routes outside the intercompany flow; no general route exists.
    /// </summary>
    public const string BindFundProfile = "tenancy.bindFundProfile";

    /// <summary>
    /// Runs one delivery pass of retained intercompany proposals. In the product a background
    /// worker does this on a 20-second timer; the rehearsal host runs no background workers.
    /// </summary>
    public const string DeliverProposals = "intercompany.deliverProposals";

    public string Kind => RehearsalStepKinds.Service;

    public async Task<RehearsalStepResult> ExecuteAsync(RehearsalStep step, RehearsalContext context, CancellationToken ct)
    {
        var arguments = (step.Arguments ?? new Dictionary<string, string>())
            .ToDictionary(static pair => pair.Key, pair => context.Resolve(pair.Value), StringComparer.Ordinal);
        string Argument(string name) => arguments.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"operation '{step.Operation}' needs argument '{name}'.");

        object response;
        switch (step.Operation)
        {
            case BindFundProfile:
                var fundProfileId = Argument("fundProfileId");
                await host.Services.GetRequiredService<PostgresFundProfileTenancyRegistry>()
                    .BindAsync(fundProfileId, RehearsalHost.Tenant, RehearsalHost.Company, ct).ConfigureAwait(false);
                response = new { fundProfileId, tenantId = RehearsalHost.Tenant, companyId = RehearsalHost.Company };
                break;
            case DeliverProposals:
                var delivered = await host.Services.GetRequiredService<IntercompanyProposalDeliveryService>()
                    .RunOnceAsync("acceptance-rehearsal", ct).ConfigureAwait(false);
                response = new { delivered };
                break;
            default:
                return new(step.Id, Kind, RehearsalOutcome.Failed, Failure: $"unknown service operation '{step.Operation}'");
        }

        return new(step.Id, Kind, RehearsalOutcome.Passed, Method: "SERVICE", Route: step.Operation,
            RequestBody: JsonSerializer.Serialize(arguments), ResponseBody: JsonSerializer.Serialize(response));
    }
}
