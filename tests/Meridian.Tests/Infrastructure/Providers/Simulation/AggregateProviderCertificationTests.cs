using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using FluentAssertions;
using Meridian.Tests.Infrastructure.Providers;
using Meridian.Tests.SyntheticFinance.Treasury;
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
        var connectivity = new FinancialConnectivitySimulationTests();
        var streaming = new ProviderStreamingCertificationTests();
        var comparison = new CrossProviderSimulationTests();
        var scenarios = new ProviderScenarioValidationTests();
        var alpacaOptions = new AlpacaOptionsSimulationTests();
        var preferred = new PreferredDividendSimulationTests();
        var probes = new Dictionary<string, Func<CancellationToken, Task<CertificationEvidence>>>(StringComparer.Ordinal);
        void Add(string id, Func<Task> test) => probes.Add(id, ct => OfflineProviderCertification.RunTestAsync(id, test, ct));
        Add("alpaca-daily", core.Alpaca_PaginatedRawBars_UseIndependentSyntheticOracle);
        Add("alpaca-schema-drift", () => admission.Alpaca_SchemaDriftOrConflictingDuplicate_RefusesWholeAcquisition(false));
        Add("alpaca-conflicting-duplicate", () => admission.Alpaca_SchemaDriftOrConflictingDuplicate_RefusesWholeAcquisition(true));
        Add("polygon-daily", core.Polygon_SplitAdjustedBars_DoNotAcquireRawAuthority);
        Add("polygon-options", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("valid"));
        Add("polygon-schema-drift", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("schema-drift"));
        Add("polygon-conflicting-duplicate", () => options.WireMock_OptionContractAndObservations_AreIndependentlyCertified("conflicting-duplicate"));
        Add("polygon-adjusted-deliverable", () => options.WireMock_UnsupportedOptionTerms_RefuseBeforeMarketObservations("adjusted-deliverable", "adjusted_contract_unsupported"));
        Add("polygon-adjusted-root", () => options.WireMock_UnsupportedOptionTerms_RefuseBeforeMarketObservations("adjusted-root", "adjusted_contract_unsupported"));
        Add("polygon-missing-multiplier", () => options.WireMock_UnsupportedOptionTerms_RefuseBeforeMarketObservations("missing-multiplier", "contract_terms_unavailable"));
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
        Add("alpaca-accepted-timeout", () => gateway.WireMock_UncertainAcceptedOrder_RecoversExactIdentityWithoutAnotherSubmission(200));
        Add("alpaca-accepted-503", () => gateway.WireMock_UncertainAcceptedOrder_RecoversExactIdentityWithoutAnotherSubmission(503));
        Add("alpaca-recovery-wrong-identity", gateway.WireMock_RecoveryWithWrongClientIdentity_RefusesUnrelatedOrder);
        Add("alpaca-missing-margin", () => gateway.WireMock_MissingCash_DoesNotBecomeZeroMarginDebit(null, null));
        Add("alpaca-zero-margin", () => gateway.WireMock_MissingCash_DoesNotBecomeZeroMarginDebit("0", "0"));
        Add("alpaca-debit-margin", () => gateway.WireMock_MissingCash_DoesNotBecomeZeroMarginDebit("-125", "125"));
        Add("alpaca-corporate-actions", () => actions.WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(false));
        Add("alpaca-corporate-actions-incomplete", () => actions.WireMock_RealCorporateActionProvider_PagesOrWithholdsIncompleteHistory(true));
        Add("alpaca-redemption-projection", actions.WireMock_RedemptionObservation_ReviewedTermsProduceCashAndPositionProjectionWithoutPosting);
        Add("bank-reversal-currency", connectivity.WireMock_BankTransferReversal_MultiPageFeedRetainsCurrencyAndDistinctFinancialEvents);
        Add("bank-incomplete-pages", () => connectivity.WireMock_BankLaterPageFailure_DoesNotAdvanceCursorOrPersistPartialTransactions(false));
        Add("bank-schema-drift", () => connectivity.WireMock_BankLaterPageFailure_DoesNotAdvanceCursorOrPersistPartialTransactions(true));
        Add("bank-missing-balance", () => connectivity.WireMock_MissingBankBalance_RefusesPopulationBeforeAnySnapshotIsRecorded(false));
        Add("bank-zero-balance", () => connectivity.WireMock_MissingBankBalance_RefusesPopulationBeforeAnySnapshotIsRecorded(true));
        foreach (var defect in new[] { "available-without-current", "omitted-account", "duplicate-account", "currency-mismatch", "missing-currency" })
            Add("bank-balance-" + defect, () => connectivity.WireMock_BankBalancePopulationDefect_RejectsBeforeSnapshotWrites(defect));
        Add("openfigi-bond-ambiguity", connectivity.WireMock_OpenFigiBondIdentity_KeepsCompetingCandidatesWithoutAnEquityDefault);
        Add("alpaca-options-discovery", alpacaOptions.WireMock_ContractDiscovery_StringStrikesAndPagesKeepRequestedExpiration);
        Add("alpaca-options-standard", alpacaOptions.WireMock_StandardOption_MapsContractPriceAndUnitsAcrossBothApis);
        foreach (var defect in new[] { "adjusted-multiplier", "missing-multiplier", "missing-style", "wrong-native-expiration" })
            probes.Add("alpaca-options-" + defect, ct => AlpacaOptionsSimulationTests.ContractTermsAdmissionProbe("alpaca-options-" + defect, defect, ct));
        Add("configuration-authored-bars", scenarios.ConfigurationAuthoredScenario_ActualAlpacaAdapter_PreservesBothIndependentPrices);
        Add("cross-provider-agreement", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("agreement", null));
        Add("cross-provider-rounding", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("rounding", null));
        Add("cross-provider-conflict", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("conflict", "ClosePriceDrift"));
        Add("cross-provider-missing", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("missing", "ComparisonMissingSession"));
        Add("cross-provider-shared-gap", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("shared-gap", "SharedMissingSession"));
        Add("cross-provider-price-basis", () => comparison.SharedFinancialWorld_RealAdapters_PreserveConflictAndCoverage("price-basis", "PriceBasisMismatch"));
        Add("alpaca-stream-duplicate-timestamps", streaming.AlpacaStream_DuplicateTrades_PreservesSourceTimeAndSingleEconomicEvent);
        Add("alpaca-stream-reconnect", streaming.AlpacaStream_Disconnect_ReauthenticatesAndResubscribesWithoutDuplicateTrade);
        Add("alpaca-stream-entitlement", streaming.AlpacaStream_EntitlementRejection_NeverPublishesReadiness);
        Add("alpaca-stream-ack", streaming.AlpacaStream_MismatchedAcknowledgment_NeverPublishesReadiness);
        Add("alpaca-stream-cancellation", streaming.AlpacaStream_InterruptedAuthentication_RemainsIncomplete);
        Add("preferred-dividend-suspension", preferred.ReviewedPreferredSchedule_SuspensionWithholdsCashAndIncomeUntilResumption);
        probes.Add("fixed-income-contract", _ => Task.FromResult(FixedIncomeEvidence()));
        probes.Add("native-fix", _ => Task.FromResult(new CertificationEvidence("native-fix", CertificationOutcome.Unsupported, "transport-not-integrated")));

        var directory = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_DIR");
        var revision = Environment.GetEnvironmentVariable("MERIDIAN_PROVIDER_CERTIFICATION_SHA");
        if (!string.IsNullOrWhiteSpace(directory) && !CertificationReportStore.IsHex(revision, 40))
            throw new InvalidOperationException("Certification output requires an exact checkout SHA.");
        // Source version is required for retention. An ordinary unit run still exercises the same
        // assertions, but no packet claims an unavailable source version as verified provenance.
        revision ??= new string('0', 40);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        async Task<CertificationReport> Run(string capability, string provider, string schema, string feed, string[] required,
            CertificationPurpose purpose = CertificationPurpose.CapabilityCertification, DateTimeOffset? simulationClock = null)
        {
            var scope = Scope(revision, provider, schema, feed);
            if (simulationClock is { } clock)
                scope = scope with { SimulationClock = clock };
            var result = await OfflineProviderCertification.RunAsync(capability,
                required.Select(x => new CertificationRequirement(x)).ToArray(), probes, scope, deadline.Token);
            result = result with { Purpose = purpose, Scope = WithScenarioContext(scope, result.Evidence) };
            result.Evidence.Select(x => x.Probe).Should().Equal(required);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                var path = CertificationReportStore.Write(directory, revision, result);
                var retained = CertificationReportStore.ReadVerified(path);
                retained.Report.Outcome.Should().Be(result.Outcome);
                retained.Report.Evidence.Should().HaveCount(required.Length);
            }
            return result;
        }

        var reports = new List<CertificationReport>
        {
            await Run("alpaca-historical-v1", "AlpacaHistoricalDataProvider", "stock-bars-v2", "iex-raw", ["alpaca-daily", "alpaca-schema-drift", "alpaca-conflicting-duplicate"]),
            await Run("polygon-historical-v1", "PolygonHistoricalDataProvider", "aggs-v2", "polygon-adjusted-aggregates", ["polygon-daily"]),
            await Run("polygon-options-v1", "PolygonOptionsChainProvider", "options-v3", "polygon-option-snapshots", ["polygon-options", "polygon-schema-drift", "polygon-conflicting-duplicate", "polygon-adjusted-deliverable", "polygon-adjusted-root", "polygon-missing-multiplier"], simulationClock: new DateTimeOffset(2026, 12, 9, 15, 31, 0, TimeSpan.Zero)),
            await Run("alpaca-standard-options-v1", "AlpacaOptionsChainProvider", "options-snapshots-contracts-v2", "indicative-options.paper-contracts", ["alpaca-options-discovery", "alpaca-options-standard"], simulationClock: AlpacaOptionsSimulationTests.SimulationClock),
            await Run("fred-contractual-fixing-v1", "FredHistoricalDataProvider", "series-observations-v1", "fred-series-observations", ["fred-rate", "fred-schema-drift", "fred-conflicting-duplicate", "fred-future-vintage"]),
            await Run("edgar-discovery-v1", "EdgarReferenceDataProvider", "company-tickers-v1", "sec-ticker-directories", ["edgar-tickers"]),
            await Run("declarative-acquisition-v1", "DeclarativeHistoricalDataProvider", "sealed-acquisition-v1", "acme-sandbox-daily", ["declarative-complete-receipt", "declarative-rejected-receipt"]),
            await Run("alpaca-brokerage-http-v1", "AlpacaBrokerageGateway", "trading-v2", "alpaca-paper-trading", ["alpaca-gateway", "alpaca-accepted-timeout", "alpaca-accepted-503", "alpaca-recovery-wrong-identity", "alpaca-missing-margin", "alpaca-zero-margin", "alpaca-debit-margin"]),
            await Run("alpaca-corporate-actions-v1", "AlpacaCorporateActionProvider.CorporateActionAccountingProjectionService", "corporate-actions-v1", "alpaca-corporate-actions", ["alpaca-corporate-actions", "alpaca-corporate-actions-incomplete", "alpaca-redemption-projection"]),
            await Run("bank-transactions-balances-v1", "PlaidHttpClient.PlaidWorkstationService", "bank-account-v1", "plaid-sandbox", ["bank-reversal-currency", "bank-incomplete-pages", "bank-schema-drift", "bank-missing-balance", "bank-zero-balance", "bank-balance-available-without-current", "bank-balance-omitted-account", "bank-balance-duplicate-account", "bank-balance-currency-mismatch", "bank-balance-missing-currency"]),
            await Run("openfigi-bond-identity-v1", "OpenFigiClient", "mapping-v3", "openfigi-mapping", ["openfigi-bond-ambiguity"]),
            await Run("configuration-authored-scenario-v1", "AlpacaHistoricalDataProvider", "stock-bars-v2", "iex-raw", ["configuration-authored-bars"]),
            await Run("alpaca-streaming-v1", "AlpacaMarketDataClient", "stream-v2", "iex", ["alpaca-stream-duplicate-timestamps", "alpaca-stream-reconnect", "alpaca-stream-entitlement", "alpaca-stream-ack", "alpaca-stream-cancellation"], simulationClock: new DateTimeOffset(2026, 3, 2, 14, 31, 0, TimeSpan.Zero)),
            await Run("cross-provider-reconciliation-v1", "CrossSourceBackfillReconciliationService", "historical-bars-v1", "alpaca-iex.polygon-aggregates", ["cross-provider-agreement", "cross-provider-rounding", "cross-provider-conflict", "cross-provider-missing", "cross-provider-shared-gap", "cross-provider-price-basis"]),
            await Run("preferred-reviewed-distribution-v1", "PreferredDividendSchedule.SimulatedPortfolio", "reviewed-preferred-terms-v1", "reviewed-preferred-terms", ["preferred-dividend-suspension"], simulationClock: new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero)),
            await Run("fixed-income-independent-oracle-v1", "SyntheticTreasuryHarness", "fixed-income-world-v1", "contractual-fixed-income", ["fixed-income-contract"], simulationClock: new DateTimeOffset(SyntheticTreasuryWorlds.FixedIncomeCashflow.AnalysisStart, TimeOnly.MinValue, TimeSpan.Zero))
        };
        // A supported capability failure must fail the test; unsupported transports cannot mask it.
        reports.Should().OnlyContain(x => x.Outcome == CertificationOutcome.Passed,
            "every mandatory probe for the explicitly supported capability must pass");

        var knownDefects = await Run("edgar-admission-known-defects-v1", "EdgarReferenceDataProvider", "submissions-companyfacts-v1", "sec-submissions.companyfacts",
            ["edgar-issuer-identity", "edgar-schema-drift"], CertificationPurpose.NegativeControl);
        knownDefects.Evidence.Should().OnlyContain(x => x.Outcome == CertificationOutcome.Failed,
            "these retained negative controls demonstrate the current EDGAR admission defects; corrections belong to Batch O");
        knownDefects.Outcome.Should().Be(CertificationOutcome.Failed);
        var optionDefects = await Run("alpaca-contract-known-defects-v1", "AlpacaOptionsChainProvider", "option-contracts-v2", "indicative-options.paper-contracts",
            ["alpaca-options-adjusted-multiplier", "alpaca-options-missing-multiplier", "alpaca-options-missing-style", "alpaca-options-wrong-native-expiration"], CertificationPurpose.NegativeControl, AlpacaOptionsSimulationTests.SimulationClock);
        optionDefects.Evidence.Should().OnlyContain(x => x.Outcome == CertificationOutcome.Failed,
            "unsupported contractual assumptions must remain explicit failures while Batch M owns the adapter correction");
        var transports = await Run("native-transports-v1", "ProviderSimulation", "not-integrated-v1", "not-integrated",
            ["native-fix"], CertificationPurpose.TransportAssessment);
        transports.Outcome.Should().Be(CertificationOutcome.Unsupported);
    }

    private static CertificationEvidence FixedIncomeEvidence()
    {
        var world = SyntheticTreasuryWorlds.FixedIncomeCashflow;
        var actual = SyntheticTreasuryHarness.Run(world);
        // Independent contractual expectations: face 1,000,000 and total coupon receipts 57,000.
        var expected = new { Principal = 1_000_000m, Interest = 57_000m, WasRefused = false };
        var observed = new { Principal = actual.Receipts.Sum(x => x.Principal), Interest = actual.Receipts.Sum(x => x.Interest), actual.WasRefused };
        var expectedBytes = JsonSerializer.SerializeToUtf8Bytes(expected);
        var actualBytes = JsonSerializer.SerializeToUtf8Bytes(observed);
        return OfflineProviderCertification.CheckIndependent("fixed-income-contract",
            CertificationReportStore.Digest(JsonSerializer.SerializeToUtf8Bytes(world)),
            !actual.WasRefused && observed.Principal == expected.Principal && observed.Interest == expected.Interest
                && !SyntheticTreasuryHarness.Differences(SyntheticTreasuryOracle.Expect(world), actual).Any(),
            CertificationReportStore.Digest(expectedBytes), CertificationReportStore.Digest(actualBytes));
    }

    internal static CertificationScope Scope(string revision, string provider = "SyntheticProvider", string schema = "synthetic-v1",
        string feed = "synthetic-fixture") =>
        new(provider, revision, null, schema, feed, "oss01-v2", "representative-financial-v2",
            RuntimeInformation.RuntimeIdentifier, new DateTimeOffset(2026, 3, 2, 0, 0, 0, TimeSpan.Zero), 0,
            DependencyVersions: LoadedFrameworkVersions());

    // This summarizes declared fixture context, not a shared financial as-of or an assertion
    // that every adapter's clock is injected. Individual scenario references remain authoritative.
    internal static CertificationScope WithScenarioContext(CertificationScope scope, IEnumerable<CertificationEvidence> evidence)
    {
        var references = evidence.SelectMany(item => item.Scenarios ?? (item.Scenario is { } scenario
            ? new[] { scenario } : Array.Empty<CertificationScenarioReference>())).ToArray();
        if (references.Length == 0)
            return scope;
        return scope with
        {
            SimulationClock = references.Max(x => x.ClockUtc),
            Seed = references.All(x => x.Seed == references[0].Seed) ? references[0].Seed : 0UL
        };
    }

    private static IReadOnlyDictionary<string, string> LoadedFrameworkVersions()
    {
        var assembly = typeof(WireMock.Server.WireMockServer).Assembly;
        var name = assembly.GetName().Name;
        var information = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var parts = information?.Split('+', 2);
        if (!CertificationReportStore.SafeToken(name) || parts is null || !CertificationReportStore.SafeToken(parts[0])
            || (parts.Length == 2 && !CertificationReportStore.SafeToken(parts[1])))
            throw new InvalidOperationException("The loaded simulation framework must identify its version.");
        var versions = new Dictionary<string, string>(StringComparer.Ordinal)
        { [name!] = parts[0], ["Microsoft.NETCore.App"] = Environment.Version.ToString() };
        if (parts.Length == 2)
            versions[name + ".BuildMetadata"] = parts[1];
        return versions;
    }

    [Fact]
    public void Packet_RoundTripAndRepeatAreDeterministic_TamperingIsRefused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "meridian-provider-certification", Guid.NewGuid().ToString("N"));
        try
        {
            var report = new CertificationReport("synthetic-capability", [
                new("probe-b", CertificationOutcome.Failed, "contract-mismatch"),
                new("probe-a", CertificationOutcome.Passed, "contract-satisfied", new string('a', 64))
            ], Scope: Scope(new string('c', 40)));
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
