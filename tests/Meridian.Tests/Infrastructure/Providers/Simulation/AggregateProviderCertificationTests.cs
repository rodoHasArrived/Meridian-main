using FluentAssertions;
using Meridian.Tests.Infrastructure.Providers;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

[Trait("Category", "Unit")]
public sealed class AggregateProviderCertificationTests
{
    [Fact]
    public async Task RequiredProviderRoster_ProducesDurableOfflineReport()
    {
        var core = new ProviderSimulationContractTests();
        var admission = new ProviderAdmissionCertificationTests();
        var options = new PolygonOptionsChainProviderTests();
        var actions = new AlpacaCorporateActionProviderTests();
        var gateway = new AlpacaBrokerageGatewayTests();
        var probes = new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>(StringComparer.Ordinal);

        void Add(string id, Func<Task> test) => probes.Add(id, ct => OfflineProviderCertification.RunTestAsync(id, test, ct));
        Add("alpaca-daily", core.Alpaca_PaginatedRawBars_UseIndependentSyntheticOracle);
        Add("alpaca-schema-drift", () => admission.Alpaca_SchemaDriftOrConflictingDuplicate_RefusesWholeAcquisition(false));
        Add("alpaca-conflicting-duplicate", () => admission.Alpaca_SchemaDriftOrConflictingDuplicate_RefusesWholeAcquisition(true));
        Add("polygon-daily", core.Polygon_SplitAdjustedBars_DoNotAcquireRawAuthority);
        Add("polygon-options", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("valid"));
        Add("polygon-schema-drift", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("schema-drift"));
        Add("polygon-conflicting-duplicate", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("conflicting-duplicate"));
        Add("fred-rate", core.Fred_ContractualRate_SeparatesMissingValueAndVintage);
        Add("fred-schema-drift", () => admission.Fred_TypedContractualFixing_RejectsDefectiveResponse("schema-drift"));
        Add("fred-conflicting-duplicate", () => admission.Fred_TypedContractualFixing_RejectsDefectiveResponse("conflicting-duplicate"));
        Add("fred-future-vintage", () => admission.Fred_TypedContractualFixing_RejectsDefectiveResponse("future-vintage"));
        Add("edgar-tickers", core.Edgar_ReferenceDiscovery_RequiresAllThreeSyntheticEndpointResponses);
        probes.Add("edgar-issuer-identity", ct => ProviderAdmissionCertificationTests.EdgarIdentityProbe("edgar-issuer-identity", ct));
        probes.Add("edgar-schema-drift", ct => ProviderAdmissionCertificationTests.EdgarDriftProbe("edgar-schema-drift", ct));
        Add("declarative-complete-receipt", () => core.Declarative_RealRuntime_SealedReceipt_AndWireTranscript(false));
        Add("declarative-rejected-receipt", () => core.Declarative_RealRuntime_SealedReceipt_AndWireTranscript(true));
        Add("alpaca-gateway", gateway.WireMock_RealGateway_OrderCancelRetainsCumulativeFill_AndBondPosition);
        Add("alpaca-corporate-actions", () => actions.WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(false));
        Add("alpaca-corporate-actions-incomplete", () => actions.WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(true));
        Add("fixed-income-contract", () => { admission.FixedIncomeContractualFixture_UsesExistingIndependentTreasuryOracle(); return Task.CompletedTask; });

        string[] required = [
            "alpaca-daily", "alpaca-schema-drift", "alpaca-conflicting-duplicate", "polygon-daily",
            "polygon-options", "polygon-schema-drift", "polygon-conflicting-duplicate", "fred-rate", "fred-schema-drift",
            "fred-conflicting-duplicate", "fred-future-vintage", "edgar-tickers", "edgar-issuer-identity", "edgar-schema-drift",
            "declarative-complete-receipt", "declarative-rejected-receipt", "alpaca-gateway", "alpaca-corporate-actions",
            "alpaca-corporate-actions-incomplete", "fixed-income-contract", "native-fix", "native-websocket"
        ];
        probes.Add("native-fix", _ => Task.FromResult(new CertificationEvidence("native-fix", CertificationOutcome.Unsupported, "non-http-transport")));
        probes.Add("native-websocket", _ => Task.FromResult(new CertificationEvidence("native-websocket", CertificationOutcome.Unsupported, "non-http-transport")));
        var report = await OfflineProviderCertification.RunAsync("provider-http-certification-v1", required, probes);
        report.Evidence.Select(x => x.Probe).Should().Equal(required);
        report.Outcome.Should().NotBe(CertificationOutcome.Passed, "native transports are not covered; EDGAR may fail admission");
        var directory = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_DIR");
        var revision = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_SHA");
        if (!string.IsNullOrWhiteSpace(directory))
        {
            if (string.IsNullOrWhiteSpace(revision))
                throw new InvalidOperationException("Certification output requires an exact checkout SHA.");
            var path = CertificationReportStore.Write(directory, revision, report);
            var retained = CertificationReportStore.ReadVerified(path);
            retained.Report.Outcome.Should().Be(report.Outcome);
            retained.Report.Evidence.Should().HaveCount(required.Length);
        }
    }

    [Fact]
    public void Packet_RoundTripAndRepeatAreDeterministic_TamperingIsRefused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "meridian-provider-certification", Guid.NewGuid().ToString("N"));
        try
        {
            var report = new CertificationReport("synthetic-capability", [
                new("probe-b", CertificationOutcome.Failed, "contract-mismatch"),
                new("probe-a", CertificationOutcome.Passed, "contract-satisfied", new string('a', 64), new string('b', 64))
            ]);
            var first = CertificationReportStore.Write(directory, new string('c', 40), report);
            var second = CertificationReportStore.Write(directory, new string('c', 40), report with { Evidence = report.Evidence.Reverse().ToArray() });
            first.Should().Be(second);
            CertificationReportStore.ReadVerified(first).Report.Outcome.Should().Be(CertificationOutcome.Failed);
            File.AppendAllText(first, " ");
            var read = () => CertificationReportStore.ReadVerified(first);
            read.Should().Throw<InvalidDataException>();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
