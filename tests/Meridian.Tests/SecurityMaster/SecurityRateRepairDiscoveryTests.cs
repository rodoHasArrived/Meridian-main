using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityRateRepairDiscoveryTests
{
    [Fact]
    public async Task MoreThanFiveHundredRecords_HaveAnExplicitContinuationAndNoSilentLoss()
    {
        var records = Enumerable.Range(0, 501).Select(index => Record(index)).ToArray();
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var request = callInfo.ArgAt<SecuritySearchRequest>(0);
                return records.Skip(request.Skip).Take(request.Take)
                .Select(record => new SecuritySummaryDto(record.SecurityId, record.AssetClass, record.Status,
                    record.DisplayName, record.PrimaryIdentifierValue, record.Currency, record.Version)).ToArray();
            });
        var canonical = Substitute.For<ISecurityMasterStore>();
        canonical.GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var id = callInfo.ArgAt<Guid>(0); return records.SingleOrDefault(record => record.SecurityId == id); });
        var service = Service(query, canonical);
        var actor = new SecurityRateRepairActor("tenant", "company", "operator", true);

        var first = await service.DiscoverPageAsync(actor, 0, 500);
        var second = await service.DiscoverPageAsync(actor, first.NextSkip!.Value, 500);

        first.IsComplete.Should().BeFalse();
        first.NextSkip.Should().Be(500);
        first.ScannedCount.Should().Be(500);
        second.ScannedCount.Should().Be(1);
        second.NextSkip.Should().BeNull();
        second.IsComplete.Should().BeTrue();
        first.Candidates.Concat(second.Candidates).Select(static row => row.SecurityId)
            .Should().HaveCount(501).And.OnlyHaveUniqueItems();
        _ = query.Received(1).SearchAsync(Arg.Is<SecuritySearchRequest>(request => request.Skip == 500 && request.Take == 500),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingProjection_IsAnExplicitUnavailableRowAndIncompleteScan()
    {
        var summary = new SecuritySummaryDto(Guid.NewGuid(), "CertificateOfDeposit", SecurityStatusDto.Active,
            "Unavailable CD", "SYNTHETIC", "USD", 7);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>())
            .Returns([summary]);
        var result = await Service(query, Substitute.For<ISecurityMasterStore>())
            .DiscoverPageAsync(new("tenant", "company", "operator", true), 0, 50);
        result.IsComplete.Should().BeFalse();
        result.NextSkip.Should().BeNull();
        result.Issues.Should().ContainSingle().Which.Code.Should().Be("ProjectionUnavailable");
        result.Candidates.Should().ContainSingle().Which.Eligible.Should().BeFalse();
    }

    [Fact]
    public async Task BondWithoutScalarUnit_IsExcludedWithItsFullScheduleMigrationReason()
    {
        var record = Record(0) with { AssetClass = SecurityAssetClassNames.Bond };
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>())
            .Returns([new(record.SecurityId, record.AssetClass, record.Status, record.DisplayName,
                record.PrimaryIdentifierValue, record.Currency, record.Version)]);
        var canonical = Substitute.For<ISecurityMasterStore>();
        canonical.GetProjectionAsync(record.SecurityId, Arg.Any<CancellationToken>()).Returns(record);
        var result = await Service(query, canonical).DiscoverAsync(new("tenant", "company", "operator", true));
        result.Candidates.Single().Eligible.Should().BeFalse();
        result.Candidates.Single().BlockerCode.Should().Be("FullScheduleMigrationRequired");
        result.Candidates.Single().FixPath.Should().Be($"/accounting/security-master?securityId={record.SecurityId:D}&tab=evidence&bondAction=migration");
    }

    private static SecurityProjectionRecord Record(int index)
        => new(Guid.NewGuid(), "CertificateOfDeposit", SecurityStatusDto.Active, $"Synthetic CD {index:D4}", "USD",
            "InternalCode", $"CD-{index}", JsonSerializer.SerializeToElement(new { issuerName = "Synthetic issuer" }),
            JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                termsFormat = SecurityTermsFormats.Flat,
                assetClassTermsVersion = SecurityAssetClassCatalog.GetTermsVersion("CertificateOfDeposit"),
                couponRate = 5.25m
            }),
            JsonSerializer.SerializeToElement(new { sourceSystem = "synthetic-vendor", sourceSchemaVersion = "v1" }),
            7, DateTimeOffset.UtcNow, null, [], []);

    private static SecurityRateRepairService Service(ISecurityMasterQueryService query, ISecurityMasterStore canonical)
        => new(Substitute.For<ISecurityRateRepairStore>(), query, canonical, Substitute.For<ISecurityMasterRevisionStore>(),
            Substitute.For<ISecurityMasterWorkbenchCommandService>(), Substitute.For<IOperationsContinuityWorkflowService>(),
            Substitute.For<ISecurityRateRepairEvidenceResolver>(), Substitute.For<ISecurityMasterImpactPreviewService>(), Substitute.For<ILedgerJournalStore>());
}
