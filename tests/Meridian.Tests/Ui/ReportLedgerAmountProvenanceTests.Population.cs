using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task AmountReads_CanonicalizeCertifiedRowsOncePerReadAndRecheckTheNextManifest()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.Manifest;
        var row = new CountingRow(manifest.CertifiedDatasetRows[0].Reverse().ToDictionary());
        fixture.Manifest = manifest with { CertifiedDatasetRows = manifest.CertifiedDatasetRows.SetItem(0, row) };

        fixture.Service.List(Fixture.RunId, fixture.Access).Should().Contain(amount => amount.Amount == 100m);
        row.Enumerations.Should().Be(1);
        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        row.Enumerations.Should().Be(2);

        row.Fields["netAmount"] = "999";
        AssertBlocked(await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access));
        row.Enumerations.Should().Be(3);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("unknown-duplicate")]
    [InlineData("missing-period-version")]
    [InlineData("missing-basis")]
    [InlineData("non-string-row")]
    [InlineData("null-entry")]
    [InlineData("missing-amounts")]
    [InlineData("duplicate-sequence")]
    public async Task ReboundInvalidPopulation_BlocksBothStorageValidationAndAmountProof(string fault)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var json = JsonNode.Parse(fixture.Manifest.AuthoritativeSource!.LedgerPopulation!.PayloadJson)!.AsObject();
        var journals = json["Journals"]!.AsArray();
        switch (fault)
        {
            case "missing-period-version":
                json.Remove("PeriodVersion");
                break;
            case "missing-basis":
                foreach (var journal in journals)
                    journal!.AsObject().Remove("AccountingBasis");
                break;
            case "non-string-row":
                json["DatasetRows"]![0]!["netAmount"] = 25;
                break;
            case "null-entry":
                journals[0]!["Entry"] = null;
                break;
            case "missing-amounts":
                json.Remove("ReportAmounts");
                break;
            case "duplicate-sequence":
                journals[0]!["GlobalSequence"] = journals[1]!["GlobalSequence"]!.GetValue<long>();
                break;
        }

        var payload = json.ToJsonString();
        if (fault == "unknown-duplicate")
            payload = payload.Insert(1, """ "extra":[{"key":1,"k\u0065y":2}], """);
        fixture.Manifest = RebindPayload(fixture, payload, primaryBasis: fault == "missing-basis");

        Action validate = () => ReportingCertifiedManifestValidation.Validate(fixture.Manifest);
        var failure = validate.Should().Throw<InvalidDataException>();
        if (fault == "missing-basis")
            failure.WithMessage("*AccountingBasis*");
        AssertBlocked(await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access));
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("ReportAmounts", "[42]")]
    [InlineData("TaxLotReliefProjections", "[null]")]
    [InlineData("TaxLotReliefProjections", "[{}]")]
    [InlineData("CorporateActionLotReports", "[null]")]
    [InlineData("CorporateActionLotReports", "[{}]")]
    [InlineData("TaxLotReliefProjections", """[{"Input":{},"Selections":[null],"CanonicalOpenLots":[],"Lines":[]}]""")]
    [InlineData("TaxLotReliefProjections", """[{"Input":{},"Selections":[{"Lot":null}],"CanonicalOpenLots":[],"Lines":[]}]""")]
    [InlineData("TaxLotReliefProjections", """[{"Input":{},"Selections":[],"CanonicalOpenLots":[null],"Lines":[]}]""")]
    [InlineData("CorporateActionLotReports", """[{"PredecessorBefore":{},"PredecessorAfter":{},"Successors":[null]}]""")]
    public async Task InvalidReplayInputs_BlockProofAndReturnGovernedConflict(string property, string replacement)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var json = JsonNode.Parse(fixture.Manifest.AuthoritativeSource!.LedgerPopulation!.PayloadJson)!;
        json[property] = JsonNode.Parse(replacement);
        fixture.Manifest = RebindPayload(fixture, json.ToJsonString());

        AssertBlocked(await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access));
        await using var app = await fixture.CreateAppAsync(UserPermission.ViewReporting | UserPermission.ViewLedgerReports);
        using var response = await app.GetTestClient().GetAsync(fixture.AmountsRoute);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(fixture.OpeningSubject);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    // Bind the mutated bytes through every outer digest so a stale checksum cannot mask a
    // missing field, duplicate key, invalid schedule or inconsistent journal.
    private static ReportingOutputManifest RebindPayload(Fixture fixture, string payload, bool primaryBasis = false)
    {
        var manifest = fixture.Manifest;
        var source = manifest.AuthoritativeSource!;
        var hash = Sha256Digest.ComputeUtf8(payload);
        var retained = source.LedgerPopulation! with
        {
            PayloadJson = payload,
            ContentHashSha256 = hash,
            SnapshotId = $"ledger-population-{hash[..32]}"
        };
        source = source with
        {
            LedgerPopulation = retained,
            AccountingBasis = primaryBasis ? "Primary" : source.AccountingBasis
        };
        var checkpointHash = fixture.Snapshot.ComputeCheckpointHash(source);
        var checkpointId = ReportingRetainedLedgerPopulationValidation.BuildCheckpointId(checkpointHash);
        var parameters = manifest.ResolvedParameters!;
        if (primaryBasis)
            parameters = parameters with { AccountingBasis = ReportingAccountingBasisDto.Management };
        var certified = manifest.CertifiedSnapshot! with
        {
            SourceCheckpointId = checkpointId,
            SourceCheckpointHash = checkpointHash,
            ParametersCanonicalJson = ReportingCanonicalParameterSerializer.Serialize(parameters),
            ParametersHash = ReportingCanonicalParameterSerializer.ComputeHash(parameters)
        };
        manifest = manifest with
        {
            AuthoritativeSource = source with
            {
                CheckpointId = checkpointId,
                CheckpointHash = checkpointHash,
                EvidenceIds = [$"reporting-source-checkpoint:{checkpointId}:{checkpointHash}",
                    $"ledger-population:{retained.SnapshotId}:{hash}"]
            },
            CertifiedSnapshot = certified,
            ResolvedParameters = parameters,
            Readiness = manifest.Readiness! with { ResolvedParameters = parameters }
        };
        return manifest with
        {
            CertifiedSnapshot = certified with { SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest) }
        };
    }

    private sealed class CountingRow(Dictionary<string, string> fields) : IReadOnlyDictionary<string, string>
    {
        public Dictionary<string, string> Fields { get; } = fields;
        public int Enumerations { get; private set; }
        public int Count => Fields.Count;
        public IEnumerable<string> Keys => Fields.Keys;
        public IEnumerable<string> Values => Fields.Values;
        public string this[string key] => Fields[key];
        public bool ContainsKey(string key) => Fields.ContainsKey(key);
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => Fields.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            Enumerations++;
            return Fields.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
