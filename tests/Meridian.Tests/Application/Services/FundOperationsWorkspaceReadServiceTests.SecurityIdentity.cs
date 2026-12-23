using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed partial class FundOperationsWorkspaceReadServiceTests
{
    [Fact]
    public async Task SecurityKeyedAccounts_AreReadAndValidatedByIdentity_NotByTheTickerTheyShare()
    {
        var fundProfileId = $"fund-identity-{Guid.NewGuid():N}";
        var renamed = Guid.NewGuid();
        var unreadable = Guid.NewGuid();
        var asOf = new DateTimeOffset(2026, 6, 30, 16, 0, 0, TimeSpan.Zero);
        var book = new LedgerBookRecord(Guid.NewGuid(), fundProfileId, Guid.NewGuid(), FundStructureNodeKindDto.Fund,
            "Primary operations ledger", "USD", asOf.AddDays(-30), asOf);
        var record = BuildDurableRecord(book.LedgerBookId, Guid.NewGuid(), asOf.AddHours(-1), 1, "purchases",
            (new LedgerAccount("Securities", LedgerAccountType.Asset, "REUSED", SecurityId: renamed), 500m, 0m),
            (new LedgerAccount("Securities", LedgerAccountType.Asset, "REUSED", SecurityId: unreadable), 200m, 0m),
            (new LedgerAccount("Equity:Capital", LedgerAccountType.Equity), 0m, 700m));
        var lookup = Substitute.For<ISecurityReferenceLookup>();
        lookup.GetBySymbolAsync(default!, default).ReturnsForAnyArgs(Reference(Guid.NewGuid(), "Current ticker holder"));
        lookup.GetByCanonicalAsync(Arg.Is<SecurityReferenceLookupRequest>(request => request.SecurityId == renamed && request.Symbol == null),
            Arg.Any<CancellationToken>()).Returns(Reference(renamed, "Old Corp bond"));
        lookup.GetByCanonicalAsync(Arg.Is<SecurityReferenceLookupRequest>(request => request.SecurityId == unreadable),
            Arg.Any<CancellationToken>()).Returns((WorkstationSecurityReference?)null);
        var gate = Substitute.For<ISecurityValidationGateService>();
        gate.ValidateSecurityAsync(default, default).ReturnsForAnyArgs(call => new SecurityValidationGateResultDto(
            SecurityValidationWorkflowDto.ReportPackEvidence, "REUSED", call.ArgAt<Guid>(0), true, false,
            new SecurityValidationReportDto(call.ArgAt<Guid>(0), "Security", asOf, false, 0, 0, []), null));

        var root = CreateTempDirectory();
        try
        {
            var securityMaster = new NullSecurityMasterQueryService();
            var service = new FundOperationsWorkspaceReadService(new InMemoryFundAccountService(), new StrategyRunStore(),
                new PortfolioReadService(), new NavAttributionService(securityMaster), new ReportGenerationService(securityMaster),
                securityReferenceLookup: lookup, reportPackRepository: CreateReportPackRepository(root),
                securityValidationGate: gate, ledgerJournalStore: new ReadOnlyFundLedgerJournalStore(book, [record]));

            var workspace = await service.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fundProfileId, AsOf: asOf, Currency: "USD"));

            workspace.Ledger.TrialBalance.Where(line => line.SecurityId is not null)
                .Select(line => (line.SecurityId, line.Security?.DisplayName, line.Balance))
                .Should().BeEquivalentTo(new[]
                {
                    ((Guid?)renamed, (string?)"Old Corp bond", 500m),
                    ((Guid?)unreadable, null, 200m)
                });
            workspace.Workspace.SecurityMissingCount.Should().Be(1);
            await lookup.DidNotReceiveWithAnyArgs().GetBySymbolAsync(default!, default);

            await service.GenerateReportPackAsync(new FundReportPackGenerateRequestDto(
                FundProfileId: fundProfileId, AuditActor: "unit-test", AsOf: asOf));

            foreach (var securityId in new[] { renamed, unreadable })
            {
                await gate.Received(1).ValidateSecurityAsync(securityId, SecurityValidationWorkflowDto.ReportPackEvidence,
                    Arg.Any<string?>(), "unit-test", true, "REUSED", Arg.Any<CancellationToken>());
            }
            await gate.DidNotReceiveWithAnyArgs().ValidateSymbolAsync(default!, default);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static WorkstationSecurityReference Reference(Guid securityId, string displayName)
        => new(securityId, displayName, "Bond", "USD", SecurityStatusDto.Active, "REUSED");
}
