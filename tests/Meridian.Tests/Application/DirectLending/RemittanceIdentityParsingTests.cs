using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>Golden vectors derived independently with length-prefixed UTF-8, SHA-256 and fixed-point decimal inputs.</summary>
public sealed class RemittanceIdentityParsingTests
{
    private const string Tenant = "tenant-synthetic";
    private const string Entity = "entity-synthetic";
    private const string Source = "servicer-binding-1";
    private const string Account = "SRC-001";
    private const string Fund = "fund-synthetic";
    private const string Cash = "cash-synthetic";
    private static readonly DateOnly Date = new(2026, 11, 30);
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Security = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static ServicerStatementRowDto Payment => new(
        RowId: "1", Kind: ServicerStatementKind.Remittance, RowNumber: 3, Status: ServicerStatementRowStatus.Applied,
        LoanId: A, SecurityId: Security, SecuritySymbol: null, ExternalLoanReference: null,
        ServicerLoanNumber: null, BorrowerReference: "Acme Borrower LLC", FundAccountId: Fund, CashAccountId: Cash,
        StatementDate: Date, EffectiveDate: Date, SettlementDate: Date.AddDays(1), PrincipalOutstanding: null,
        InterestAccruedUnpaid: null, FeesAccruedUnpaid: null, PenaltyAccruedUnpaid: null, CommitmentAvailable: null,
        GrossAmount: 1000m, PrincipalAmount: 900m, InterestAmount: 80m, FeeAmount: 15m, PenaltyAmount: 5m,
        Currency: CurrencyCode.USD, ExternalRef: null, RowHash: "untrusted", RawPayloadJson: "forged",
        SourceEventId: "PAY-A-1", Identity: new ServicerRemittanceIdentityDto("Applied", "forged", "", "", Owner));

    private static ServicerStatementImportRequestDto Request(string? payload = null, string format = "csv")
        => new(ServicerStatementKind.Remittance, "Synthetic", Date, format, null, payload, FundAccountId: Fund,
            CashAccountId: Cash, SourceBindingId: Source, SourceAccountId: Account);

    private static DirectLendingServicerStatementService Service()
        => new(new InMemoryDirectLendingService(), null,
            new ServicerSourcePolicy([new ServicerSourceBinding(Tenant, Entity, Source, Account, Fund, Cash, [A, B])]));

    [Fact]
    public async Task LegacyEvidence_PreservesOriginalProjection_ButDiscardsClientAuthority()
    {
        var service = Service();
        async Task<ServicerStatementRowDto> Preview(ServicerStatementRowDto item)
            => (await service.PreviewAsync(Request() with { Rows = [item] })).Rows.Single();

        // Unknown targets cannot be applied. Their pre-resolution hash still identifies the old delivery.
        var row = await Preview(Payment);
        row.RowHash.Should().Be("13c4c81c94419597e32b7234d1980f715cdea1c43390cf6c86358f9ff37d9b2a");
        row.RawPayloadJson.Should().NotContain("forged");
        (row.Identity?.OwnerId).Should().NotBe(Owner);
        row.Status.Should().NotBe(ServicerStatementRowStatus.Applied);
        using var asserted = JsonDocument.Parse(row.RawPayloadJson);
        asserted.RootElement.GetProperty("loanId").GetGuid().Should().Be(A);
        asserted.RootElement.GetProperty("securityId").GetGuid().Should().Be(Security);
        asserted.RootElement.GetProperty("sourceEventId").GetString().Should().Be("PAY-A-1");
        asserted.RootElement.GetProperty("identity").ValueKind.Should().Be(JsonValueKind.Null);
        var defaulted = await Preview(Payment with { RowId = "", SecurityId = null, StatementDate = null, CashAccountId = null });
        defaulted.CashAccountId.Should().Be(Cash);
        defaulted.StatementDate.Should().Be(Date);
        using var original = JsonDocument.Parse(defaulted.RawPayloadJson);
        original.RootElement.GetProperty("rowId").GetString().Should().BeEmpty();
        original.RootElement.GetProperty("securityId").ValueKind.Should().Be(JsonValueKind.Null);
        original.RootElement.GetProperty("statementDate").ValueKind.Should().Be(JsonValueKind.Null);
        original.RootElement.GetProperty("cashAccountId").ValueKind.Should().Be(JsonValueKind.Null);
        (await Preview(Payment with { LoanId = B, SecurityId = Guid.NewGuid(), SourceEventId = "PAY-B-1" }))
            .RowHash.Should().Be(row.RowHash);
        (await Preview(Payment with { RowId = "retry-2" }))
            .RowHash.Should().Be("39b114a1abde6d9d134e63e110273e1efb7d9ce6d16181037dfc8d8f1d349d38");

        var csv = await service.PreviewAsync(Request($"rowId,loanId,grossAmount,currency\n  1,{A:D},1000,USD  "));
        csv.Rows.Single().RowHash.Should().Be("20e990be0f2f4145c6f59068cefcb45da995392b0910c6c2c0e9389c808fc6aa");
        var csvRetry = await service.PreviewAsync(Request($"rowId,loanId,grossAmount,currency\n1,{A:D},1000.00,USD"));
        csvRetry.Rows.Single().RowHash.Should().Be("666fbe2edacb2a3cd4da3ec1f3e855ef094255454d5abc3d2fc998f4ddd00ae1");
        (await service.ListBatchesAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("PAY-A-1")]
    [InlineData(null)]
    public async Task AdjudicatedWeakReceipt_LaterTrustedSubmissionNeedsReviewWithoutHoldingTheReceipt(string? suppliedId)
    {
        var loans = new InMemoryDirectLendingService();
        var seed = DirectLendingServicerStatementServiceTests.BuildCreateRequest("DL-ACME");
        await loans.CreateLoanAsync(seed with { LoanId = A });
        await loans.ActivateLoanAsync(A, new ActivateLoanRequest(seed.EffectiveDate));
        await loans.BookDrawdownAsync(A, new BookDrawdownRequest(100_000m, seed.EffectiveDate, seed.EffectiveDate.AddDays(2), "wire-A"));
        var store = new InMemoryServicerStatementBatchStore();
        DirectLendingServicerStatementService Build(bool trusted) =>
            new(loans, store, new ServicerSourcePolicy([new ServicerSourceBinding(Tenant, Entity, Source, Account, Fund, Cash, [A], trusted)]));

        var row = Payment with { SecurityId = null, SourceEventId = suppliedId };
        var weak = Build(false);
        var pending = await weak.ImportAsync(Request() with { Rows = [row] });
        var review = (await weak.GetReviewAsync(pending.ReviewId!.Value))!;
        var manual = (await weak.ReviewAsync(review.ReviewId,
            new("ConfirmDistinct", review.ExpectedVersion, "Synthetic bank receipt 45", "Verified statement."), "ops"))!;
        manual.BatchId.Should().NotBeEmpty();

        var trusted = Build(true);
        var retry = Payment with
        {
            RowId = "retry-2",
            SecurityId = null,
            GrossAmount = suppliedId == null ? 1000m : 1100m,
            PrincipalAmount = suppliedId == null ? 900m : 1000m
        };
        var held = await trusted.ImportAsync(Request() with { Rows = [retry] });
        held.BatchId.Should().BeEmpty();
        var observed = held.Preview.Rows.Single().Identity!;
        observed.Disposition.Should().Be("IdentityReview");
        observed.OwnerId.Should().BeNull();
        observed.PriorEvidenceRoute.Should().BeNull();
        (await trusted.GetBatchAsync(manual.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
        (await store.LoadAsync()).Aliases.Should().ContainSingle();
        (await trusted.ListBatchesAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Hashes_AreCultureInvariant_AndBindDifferentFacts(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var row = Payment;
            string Event(string id) => RemittanceIdentity.EventKey(Tenant, Entity, Source, Account, id);
            Event("PAY-A-1").Should().Be("d450741668b3722ad0b3d7c0a0e05e7d016f589cb670a8c17a1d5f8909e1a916");
            Event("PAY-B-1").Should().Be("74e5a294bc1ea3b79e5e7ff2631daa04af82b1129e999d463d0fceaafea9a20d");
            Event("ÉX;:1").Should().Be("ba9fa47d1ccb21cf10ce4e92987e05535a3041508cdb89677d5992e7280154cc");
            Event("pay-a-1").Should().NotBe(Event("PAY-A-1"));
            Event("PAY-A-2").Should().Be("8200adc25c6113a95cf1e497dae001e1fab16bc574d7816bce6f8eeec5f51970");
            RemittanceIdentity.EventKey(Tenant, Entity, Source, "SRC-002", "PAY-A-1")
                .Should().Be("b0a4c75b35ca78b909316fa3fadb922877875f28b78ebf67ad869ae0c799816f");

            var target = RemittanceIdentity.AttributionHash(Tenant, Entity, A, Fund, Cash);
            var corrected = RemittanceIdentity.AttributionHash(Tenant, Entity, B, Fund, Cash);
            target.Should().Be("89d9f05ab62a7cf5910b198aec1833a4674242e3680b81db85290854a8ce7d66");
            corrected.Should().Be("892b2f82287754d98a29272ac8365545f0968035b057c5c11b84e530f7850bac");
            var facts = RemittanceIdentity.ReportedHash(row);
            facts.Should().Be("d9656204e2f20298e060d76b561b65112a8cc4772d8dd00c17021d87c5f8c256");
            RemittanceIdentity.ReportedHash(row with { GrossAmount = 1000.00m, LoanId = B }).Should().Be(facts);
            RemittanceIdentity.ReportedHash(row with { EffectiveDate = null })
                .Should().Be("83fff336e0f38e02653215267c820aef8434066f129bd256fc5ecb1fcf5e7847");
            RemittanceIdentity.ReportedHash(row with { FeeAmount = null })
                .Should().Be("1e499e66852c21758f46d96538c54af6f594992eb33708976d7937ff9b665679");
            RemittanceIdentity.ReportedHash(row with { FeeAmount = 0m })
                .Should().Be("b8c2cc16c0704a2472cb1defb3453c23e73c7970ea31b5368591740c9e2febc3");
            RemittanceIdentity.ReportedHash(row with { GrossAmount = 1100m, PrincipalAmount = 1000m })
                .Should().Be("ee012a63b20f4f52a9a66e70aa82926975794b75169fe357da347914f961a55f");

            string Intent(string hash, long revision, long version = 7, char terms = 'c', Guid? owner = null) =>
                RemittanceIdentity.IntentHash(owner ?? Owner, revision, hash, facts, ServicerStatementApplyMode.ApplyMixedPayment,
                    CurrencyCode.USD, Date, row, null, version, 1, new string(terms, 64), 1, Security);
            Intent(target, 1).Should().Be("e882870068f91f9cac82f73c8e24e2c62abbc6e1bf05d4939eb323141a2b2ae3");
            Intent(corrected, 1, owner: Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"))
                .Should().Be("d06c4ae37d254dc230cc59e183b3c963a1c48b644fbf8f5c054b80f2deb4f56f");
            Intent(corrected, 2).Should().Be("d4fa48eb995c4184a57336cb2d81a1be07f8e25af27b70a682e661f83024e19d");
            Intent(target, 1, 8).Should().Be("351c0424e0c261713f7fcd359335341ce7a6edda0543ae8d9e5fce29aa4da832");
            Intent(target, 1, terms: 'd').Should().Be("780b1a98df31fe2504d493aec39ea8d1cc8adfc4c7798b7ca59a7efa5432dc7f");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(ServicerStatementApplyMode.ApplyPrincipalPayment, "bb1d0089e0b3d0c24dc01bc82562e567a2f6d51155cb8e59792076ad5f2eb325")]
    [InlineData(ServicerStatementApplyMode.AssessFee, "1d964162e2b3f1d362c1ab455a8959e2ce692a096f9f575e1ec0feeab42f502a")]
    [InlineData(ServicerStatementApplyMode.ChargePenalty, "36bac05c9fbaeb694dc321749adf29f7b7017aa3b2c0d3fe3b12165fa47f466e")]
    public void Intent_UsesActualModeParameters_AndNullForInapplicableArguments(ServicerStatementApplyMode mode, string expected)
    {
        var target = RemittanceIdentity.AttributionHash(Tenant, Entity, A, Fund, Cash);
        var facts = RemittanceIdentity.ReportedHash(Payment);
        RemittanceIdentity.IntentHash(Owner, 1, target, facts, mode, CurrencyCode.USD, Date, Payment,
            100_000m, 7, 1, new string('c', 64), 1, Security).Should().Be(expected);
    }

    [Theory]
    [InlineData("grossAmount,amount", "1000,800")]
    [InlineData("grossAmount,GROSSAMOUNT", "1000,800")]
    [InlineData("grossAmount,sourceEventId,SOURCEEVENTID", "1000,a,b")]
    [InlineData("grossAmount,sourceEventId", "1000, PAY-A-1")]
    [InlineData("grossAmount,sourceAllocationId", "1000,SPLIT-2")]
    [InlineData("grossAmount,sourceAccountId", "1000,SRC-2")]
    [InlineData("grossAmount,sourceBindingId", "1000,different-provider")]
    [InlineData("grossAmount", "1000\0")]
    [InlineData("grossAmount,principalAmount", "1000,1.000000000000000000000000000000001")]
    [InlineData("grossAmount,currency", "1000,900")]
    [InlineData("grossAmount,currency", "1000,ABC")]
    [InlineData("grossAmount,currency", "1000.01,JPY")]
    [InlineData("grossAmount,currency", "1000.005,USD")]
    [InlineData("grossAmount,feeAmount", "1000,-1")]
    [InlineData("grossAmount,applyMode", "1000,900")]
    [InlineData("grossAmount,effectiveDate", "1000,2026-02-29")]
    [InlineData("grossAmount,kind", "1000,Mixed")]
    [InlineData("grossAmount,principalOutstanding", "1000,20000")]
    [InlineData("grossAmount,kind", "1000,Position")]
    [InlineData("grossAmount,sourceEventId", "1000")]
    [InlineData("grossAmount,sourceEventId", "1000,\"abc")]
    [InlineData("grossAmount", "10000000000000000000000")]
    public async Task Csv_InvalidFields_RejectBeforeAnyLearning(string header, string fields)
    {
        var service = Service();
        var result = await service.ImportAsync(Request($"rowId,servicerLoanNumber,{header}\n1,SLN-123,{fields}"));
        result.BatchId.Should().BeEmpty();
        result.Preview.Issues.Should().Contain(issue => issue.Severity == "Error"
            && issue.IssueCode != "servicer-statement.loan-unmapped");
        (await service.ListBatchesAsync()).Should().BeEmpty();
        (await service.ListServicerLoanNumbersAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"sourceEventId":"x","SourceEventId":"y"}""")]
    [InlineData("""{"grossAmount":10,"GROSSAMOUNT":20}""")]
    [InlineData("""{"grossAmount":10,"amount":20}""")]
    [InlineData("""{"sourceAllocationId":"split"}""")]
    [InlineData("""{"sourceBindingId":"other-provider"}""")]
    [InlineData("""{"sourceAccountId":"other-account"}""")]
    [InlineData("""{"sourceEventId":"\ud800"}""")]
    [InlineData("""{"grossAmount":10.0000000000000000000000000000001}""")]
    public async Task Json_ScansRawRowsAndBothHttpShapesBeforeBinding(string row)
    {
        var bare = "{\"rows\":[" + row + "]}";
        using var request = JsonDocument.Parse(bare);
        using var envelope = JsonDocument.Parse("{\"command\":" + bare + "}");
        RemittanceIdentity.TryValidateJson(request.RootElement, out _).Should().BeFalse();
        RemittanceIdentity.TryValidateJson(envelope.RootElement, out _).Should().BeFalse();
        var result = await Service().ImportAsync(Request("[" + row + "]", "json"));
        result.BatchId.Should().BeEmpty();
        result.Preview.Issues.Should().Contain(issue => issue.Severity == "Error"
            && issue.IssueCode != "servicer-statement.loan-unmapped");
    }

    [Fact]
    public async Task TwoInputRepresentations_FailEvenWhenRawPayloadIsEmpty()
    {
        var result = await Service().ImportAsync(Request(string.Empty) with { Rows = [Payment] });
        result.BatchId.Should().BeEmpty();
        result.Preview.Issues.Should().Contain(issue => issue.IssueCode == "servicer-statement.input-invalid");
    }

    [Fact]
    public void HttpRows_MissingKindCanInheritButExplicitPositionIsRetainedForRejection()
    {
        using var body = JsonDocument.Parse("""{"command":{"rows":[{},{"Kind":0}]}}""");
        var bound = Payment with { Kind = ServicerStatementKind.Position };
        var request = RemittanceIdentity.BindRowKinds(body.RootElement, Request() with { Rows = [bound, bound] });
        request.Rows!.Select(row => row.Kind).Should().Equal(ServicerStatementKind.Remittance, ServicerStatementKind.Position);
    }
}
