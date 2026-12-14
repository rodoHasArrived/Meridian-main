using FluentAssertions;
using System.Text.Json.Nodes;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Theory]
    [InlineData("adjusted-deliverable", "adjusted_contract_unsupported")]
    [InlineData("adjusted-root", "adjusted_contract_unsupported")]
    [InlineData("missing-multiplier", "contract_terms_unavailable")]
    public async Task WireMock_UnsupportedOptionTerms_RefuseBeforeMarketObservations(string defect, string expectedReason)
    {
        var reference = Reference();
        switch (defect)
        {
            case "adjusted-deliverable":
                reference["additional_underlyings"] = new JsonArray(new JsonObject
                { ["type"] = "cash", ["amount"] = 12.50m });
                break;
            case "adjusted-root":
                reference["ticker"] = Ticker(root: "ACME1");
                break;
            case "missing-multiplier":
                reference.Remove("shares_per_contract");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }

        using var sim = new ProviderSimulation(new("polygon-option-terms-" + defect, 1, "api.polygon.io", [
            new("GET", ReferencePath, 200, Page([reference]), Query: new Dictionary<string, string>
            {
                ["underlying_ticker"] = "ACME", ["expiration_date"] = "2026-12-18",
                ["expired"] = "false", ["limit"] = "1000", ["apiKey"] = ApiKey
            })
        ], ClockUtc: ReceiptTime));
        using var client = sim.CreateClient();
        using var deadline = Deadline();
        var provider = Create(client);
        Func<Task> fetch = () => provider.GetChainSnapshotAsync("ACME", Expiry, ct: deadline.Token);

        var refused = (await fetch.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        refused.Outcome.Should().Be(OptionsDataOutcome.Incomplete);
        refused.ReasonCode.Should().Be(expectedReason);
        sim.Attempts.Should().Be(1, "a contract lacking admissible terms must not reach market observation mapping");
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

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
        using var sim = new ProviderSimulation(new("polygon-options-" + defect, 1, "api.polygon.io", steps, ClockUtc: ReceiptTime));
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
