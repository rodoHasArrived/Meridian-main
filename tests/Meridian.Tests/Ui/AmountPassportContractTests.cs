using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Tests.Ui;

public sealed class AmountPassportContractTests
{
    private static AmountPassportDto Passport() => new(
        new(new("ledger-amount", "subject", new("tenant", "company", "Gaap"), "2026-10-01T00:00:00.0000000+00:00", "1"),
            "USD", "currency", "sourced", false),
        "Cash debit", "125", "complete", "2026-10-01", "calc", "fx",
        new("current", DateTimeOffset.UnixEpoch, "policy", "detail"),
        new("allowed", "read-only", "detail"), [], [], [], [], []);

    [Fact]
    public void NewPassport_DefaultsToCurrentVersionAndIsNeverReadyByDefault()
    {
        var passport = Passport();

        passport.SchemaVersion.Should().Be(1);
        passport.EvidenceStatus.Should().Be(EvidenceStatusDto.Unknown);
        passport.Approvals.Should().BeEmpty();
        passport.Reconciliations.Should().BeEmpty();
    }

    [Fact]
    public void EndpointOptions_SerializeV1FieldsThroughTheSourceGeneratedContext()
    {
        var options = UiEndpoints.CreateEndpointJsonOptions();
        options.TypeInfoResolver!.GetTypeInfo(typeof(AmountPassportDto), options)!.OriginatingResolver
            .Should().BeSameAs(NumberPassportJsonContext.Default);

        var json = JsonSerializer.Serialize(Passport() with
        {
            EvidenceStatus = EvidenceStatusDto.ReviewRequired,
            Approvals = [new("accounting-decision:PreparerAttestation", "id", "disclosed")]
        }, options);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        root.GetProperty("evidenceStatus").GetString().Should().Be("ReviewRequired");
        root.GetProperty("approvals")[0].GetProperty("kind").GetString().Should().Be("accounting-decision:PreparerAttestation");
        root.GetProperty("reconciliations").GetArrayLength().Should().Be(0);
        root.GetProperty("reference").GetProperty("identity").GetProperty("subjectKind").GetString().Should().Be("ledger-amount");
        root.TryGetProperty("accountingPreparerAttestations", out _).Should().BeFalse();
    }
}
