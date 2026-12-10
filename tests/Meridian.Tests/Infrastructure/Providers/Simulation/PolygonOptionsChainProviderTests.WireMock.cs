using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("schema-drift")]
    [InlineData("conflicting-duplicate")]
    public async Task WireMock_OptionContractAndObservations_AreIndependentlyCertified(string defect)
    {
        var reference = Reference();
        var snapshot = Snapshot();
        var steps = new List<SimulationStep>
        {
            new("GET", ReferencePath, 200, Page([reference])),
        };
        if (defect == "schema-drift")
        {
            snapshot.Remove("details");
            steps.Add(new("GET", SnapshotPath, 200, Page([snapshot])));
        }
        else if (defect == "conflicting-duplicate")
        {
            steps.Add(new("GET", SnapshotPath, 200, Page([snapshot], SnapshotPath + "?cursor=second")));
            var altered = Snapshot();
            altered["last_quote"]!["bid"] = 4.80m;
            steps.Add(new("GET", SnapshotPath, 200, Page([altered]), "cursor", "second"));
        }
        else
            steps.Add(new("GET", SnapshotPath, 200, Page([snapshot])));
        using var sim = new ProviderSimulation(new("polygon-options-" + defect, 1, "api.polygon.io", steps));
        using var http = sim.CreateClient();
        using var timeout = Deadline();
        var provider = Create(http);
        if (defect == "valid")
        {
            var chain = await provider.GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);
            var call = chain!.Calls.Should().ContainSingle().Subject;
            call.Contract.Strike.Should().Be(100m);
            call.Contract.Expiration.Should().Be(Expiry);
            call.Contract.Right.Should().Be(OptionRight.Call);
            call.Contract.Multiplier.Should().Be(100);
            call.Observation!.Underlying.Timeframe.Should().Be("DELAYED");
        }
        else
        {
            Func<Task> fetch = () => provider.GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);
            (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome.Should().Be(OptionsDataOutcome.Incomplete);
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
