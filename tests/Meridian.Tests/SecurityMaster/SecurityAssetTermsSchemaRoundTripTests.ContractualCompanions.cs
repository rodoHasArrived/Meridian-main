using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Domain;
using Meridian.FSharp.SecurityMasterInterop;

namespace Meridian.Tests.SecurityMaster;

public sealed partial class SecurityAssetTermsSchemaRoundTripTests
{
    [Fact]
    public void PreChangeCompanion_RebuildKeepsExactBytesAndHashThroughAnUnrelatedEdit()
    {
        // Serialized and hashed with the 1cd79a5f84 assembly, not the reader under test.
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "security-master", "recovery",
            "contract-1cd79a5f84.json"));
        var projection = CurrentProjection("Bond");
        var payload = JsonNode.Parse(projection.AssetSpecificTerms.GetRawText())!.AsObject();
        payload[SecurityTermsEnvelope.AssetClassTermsVersionKey] = 4;
        payload[SecurityContractualCashFlowTerms.Key] = JsonNode.Parse(raw);
        projection = projection with { AssetSpecificTerms = JsonSerializer.SerializeToElement(payload) };
        var original = SecurityMasterMapping.ToDetail(projection);
        var rebuilt = SecurityEconomicDefinitionAdapter.ToProjection(SecurityEconomicDefinitionAdapter.ToEconomicRecord(
            projection with { DisplayName = "Edited display name" }));
        foreach (var detail in new[] { original, SecurityMasterMapping.ToDetail(rebuilt) })
        {
            var decoded = SecurityContractualCashFlowTerms.Read(detail)!;
            ContractualCashFlowEngine.Hash(decoded).Should().Be("d0d29b0e62409b8cb359d3a35be40062c672ff8a7637761055d87e917e5d4019");
            JsonSerializer.Serialize(decoded, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Should().Be(raw);
        }
    }

    [Fact]
    public void EveryVersionedRootTerm_HasAnExplicitHistoricalOrCompanionReaderTestOwner()
    {
        // The v5 workflow's separate admission suite owns typed round-trip, inert older stamps
        // and the governed publish boundary. Name the actual methods so the ownership cannot drift.
        const string workflowReader = nameof(Workbench.BondWorkflowTermsAdmissionTests.BondWorkflowVersionFiveSurvivesTypedRecordAndSnapshotCodec);
        const string workflowHistory = nameof(Workbench.BondWorkflowTermsAdmissionTests.BondWorkflowOlderStampResidueCannotActivateOrChangeHistoricalCodecBytes);
        const string workflowPublisher = nameof(Workbench.SecurityMasterWorkbenchCommandServiceTests.BondWorkflowExplicitGovernedEditStagesPublishesAndPersistsVersionFive);
        const string poolReader = nameof(StructuredCreditVersionSevenConventions_RoundTrip_StayInertAtVersionSix_AndLeaveOtherRecordsUnstamped);
        const string cdReader = nameof(CertificateOfDepositVersionSixAnchors_RoundTripTypedValues_AndStayInertAtVersionFive);
        const string cdPublisher = nameof(SecurityMasterServiceSnapshotTests.UndeclaredCdScalars_RequireACompleteReviewedReplacementOrExplicitClear);
        foreach (var assetClass in SecurityAssetClassCatalog.AssetClasses)
        {
            var floor = SecurityAssetClassCatalog.GetStampFloor(assetClass);
            SecurityAssetTermsSchema.Fields(assetClass)
                .Concat(SecurityAssetTermsSchema.Fields(assetClass).SelectMany(field => SecurityAssetTermsSchema.ElementFields(assetClass, field.Key)))
                .Where(field => field.SinceTermsVersion > floor)
                .Should().OnlyContain(field => field.Key == ScheduleConventionsKey || field.Key == CallScheduleKey
                    || field.Key == PutScheduleKey || field.Key == SecurityContractualCashFlowTerms.Key
                    || field.Key == SecurityRecordRateUnit.FieldKey || assetClass == "Bond" && field.Key == "bondWorkflow"
                    || assetClass == "CertificateOfDeposit" && field.SinceTermsVersion == 6
                        && (field.Key == "issueDate" || field.Key == "principal" || field.Key == "paymentFrequency")
                    || assetClass == "StructuredCredit" && field.SinceTermsVersion == 7
                        && (field.Key == "issueDate" || field.Key == "paymentFrequency" || field.Key == "dayCount"),
                    $"a new readable term must add explicit typed-reader, round-trip and write-boundary coverage; Bond.bondWorkflow is owned by {workflowReader}, {workflowHistory} and {workflowPublisher}; CD v6 anchors are owned by {cdReader} and {cdPublisher}; StructuredCredit v7 conventions are owned by {poolReader}");
        }
    }

    [Fact]
    public void StructuredCreditVersionSevenConventions_RoundTrip_StayInertAtVersionSix_AndLeaveOtherRecordsUnstamped()
    {
        const string body = """
            "couponOrIndex":"4.5% Fixed","tranche":"A-1","collateralType":"RMBS","originalFace":1000000,"maturity":"2030-01-15"
            """;
        const string conventions = ""","issueDate":"2026-01-15","paymentFrequency":"Monthly","dayCount":"30/360" """;
        JsonElement Flat(int version, string terms)
            => Parse($$"""{"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":{{version}},{{terms}}}""");

        var record = SecurityMasterMapping.ToRecord(LegacyProjection("StructuredCredit", Flat(7, body + conventions)));
        var terms = ((SecurityKind.StructuredCredit)record.Kind).Item;
        terms.Dates.IssueDate!.Value.Should().Be(new DateOnly(2026, 1, 15));
        var written = Parse(new SecurityMasterSnapshotWrapper(record).AssetSpecificTermsJson);
        written.GetProperty("issueDate").GetString().Should().Be("2026-01-15");
        written.GetProperty("paymentFrequency").GetString().Should().Be("Monthly");
        written.GetProperty("dayCount").GetString().Should().Be("30/360");
        written.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32().Should().Be(7);
        ReadAndRewrite("StructuredCredit", written).Should().Be(written.GetRawText());

        // Version 6 never declared the keys, so residue under its stamp is not promoted into a term.
        var older = ((SecurityKind.StructuredCredit)SecurityMasterMapping.ToRecord(
            LegacyProjection("StructuredCredit", Flat(6, body + conventions))).Kind).Item;
        older.Dates.IssueDate.Should().BeNull();
        older.CouponTerms.PaymentFrequency.Should().BeNull();
        older.CouponTerms.DayCount.Should().BeNull();

        // A record without them keeps the version-2 stamp an older node can read, and gains no keys.
        var plain = Parse(new SecurityMasterSnapshotWrapper(SecurityMasterMapping.ToRecord(
            LegacyProjection("StructuredCredit", Flat(2, body)))).AssetSpecificTermsJson);
        plain.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32().Should().Be(2);
        plain.TryGetProperty("dayCount", out _).Should().BeFalse();
    }

    [Fact]
    public void CertificateOfDepositVersionSixAnchors_RoundTripTypedValues_AndStayInertAtVersionFive()
    {
        var declared = SecurityRecurringAccrualPolicyTests.Security().AssetSpecificTerms;
        var record = SecurityMasterMapping.ToRecord(LegacyProjection("CertificateOfDeposit", declared));
        var terms = ((SecurityKind.CertificateOfDeposit)record.Kind).Item;
        terms.IssueDate.Should().NotBeNull();
        terms.IssueDate!.Value.Should().Be(new DateOnly(2025, 12, 31));
        terms.Principal.Should().NotBeNull();
        terms.Principal!.Value.Should().Be(100_000m);
        terms.PaymentFrequency.Should().NotBeNull();
        var written = Parse(new SecurityMasterSnapshotWrapper(record).AssetSpecificTermsJson);
        written.GetProperty("issueDate").GetString().Should().Be("2025-12-31");
        written.GetProperty("principal").GetDecimal().Should().Be(100_000m);
        written.GetProperty("paymentFrequency").GetString().Should().Be("AtMaturity");
        written.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32().Should().Be(6);
        ReadAndRewrite("CertificateOfDeposit", written).Should().Be(written.GetRawText());

        var retained = SecurityRecurringAccrualPolicyTests.Security("assetClassTermsVersion", "5").AssetSpecificTerms;
        var oldRecord = SecurityMasterMapping.ToRecord(LegacyProjection("CertificateOfDeposit", retained));
        var oldTerms = ((SecurityKind.CertificateOfDeposit)oldRecord.Kind).Item;
        oldTerms.IssueDate.Should().BeNull();
        oldTerms.Principal.Should().BeNull();
        oldTerms.PaymentFrequency.Should().BeNull();
        var historical = Parse(new SecurityMasterSnapshotWrapper(oldRecord).AssetSpecificTermsJson);
        historical.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32().Should().Be(5);
        foreach (var key in new[] { "issueDate", "principal", "paymentFrequency" })
            historical.TryGetProperty(key, out _).Should().BeFalse("pre-v6 residue remains undeclared");
    }

    [Theory]
    [InlineData("Bond", 4)]
    [InlineData("CertificateOfDeposit", 4)]
    [InlineData("StructuredCredit", 5)]
    [InlineData("Swap", 3)]
    [InlineData("DirectLoan", 2)]
    public void CalculationCompanion_RoundTripsThroughItsTypedReaderAndEconomicReplay_AndCannotReachAnOlderWriter(string assetClass, int version)
    {
        var projection = CurrentProjection(assetClass);
        var contract = new ContractualCashFlowContract(new(2026, 1, 1), new(2027, 1, 1), projection.Currency,
            [new("main", 1000, 3, DayCountConvention.Actual365, .05m, RateSteps: [new(new(2026, 7, 1), .06m)],
                PrincipalSchedule: [new(new(2026, 10, 1), 200)], PikFraction: .25m)],
            [new(CashFlowExerciseSide.Call, new(2026, 4, 1), null, CashFlowExerciseStyle.Bermudan, 100, "main",
                ExerciseMonths: 3, PartialRedemption: "WholeOnly", MinimumNoticeDays: 30, NoticeDayType: "Calendar")]);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonNode.Parse(projection.AssetSpecificTerms.GetRawText())!.AsObject();
        payload[SecurityTermsEnvelope.AssetClassTermsVersionKey] = version;
        payload[SecurityContractualCashFlowTerms.Key] = JsonSerializer.SerializeToNode(contract, json);
        projection = projection with { AssetSpecificTerms = JsonSerializer.SerializeToElement(payload) };
        var economic = SecurityEconomicDefinitionAdapter.ToEconomicRecord(projection);
        var replayed = SecurityEconomicDefinitionAdapter.ToProjection(economic);
        JsonNode.DeepEquals(payload[SecurityContractualCashFlowTerms.Key],
            JsonNode.Parse(replayed.AssetSpecificTerms.GetProperty(SecurityContractualCashFlowTerms.Key).GetRawText())).Should().BeTrue();
        var decoded = SecurityContractualCashFlowTerms.Read(SecurityMasterMapping.ToDetail(replayed));
        ContractualCashFlowEngine.Hash(decoded).Should().Be(ContractualCashFlowEngine.Hash(contract));

        var detail = SecurityMasterMapping.ToDetail(replayed);
        var raw = detail.AssetSpecificTerms.GetRawText();
        foreach (var member in new[] { "pikFraction", "PikFraction", "unknownEconomics" })
        {
            var invalid = raw.Replace("\"pikFraction\":", $"\"{member}\":0.5,\"pikFraction\":", StringComparison.Ordinal);
            invalid.Should().NotBe(raw);
            var read = () => SecurityContractualCashFlowTerms.Read(detail with { AssetSpecificTerms = Parse(invalid) });
            read.Should().Throw<JsonException>();
        }
        var duplicate = Parse(raw[..^1] + ",\"cashFlowContract\":null}");
        var readDuplicate = () => SecurityContractualCashFlowTerms.Read(detail with { AssetSpecificTerms = duplicate });
        readDuplicate.Should().Throw<JsonException>();
        var create = () => SecurityMasterMapping.ToCreateCommand(CreateRequest(assetClass, projection.AssetSpecificTerms));
        var amend = () => SecurityMasterMapping.ToAmendCommand(AmendRequest(projection.AssetSpecificTerms), CurrentProjection(assetClass));
        create.Should().Throw<InvalidOperationException>();
        amend.Should().Throw<InvalidOperationException>();
    }
}
