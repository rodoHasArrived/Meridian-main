using System.Text.Json;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Entities.FundStructure;
using Meridian.Storage.FundStructure;
using Xunit;

namespace Meridian.FundStructure.Tests;

public sealed partial class InMemoryFundStructureServiceTests
{
    [Fact]
    public async Task FundAccountService_PersistsAccountsAndBalanceSnapshotsAcrossRestart()
    {
        var tempDirectory = CreateTempDirectory();
        var persistencePath = Path.Combine(tempDirectory, "fund-accounts.json");
        var now = new DateTimeOffset(2026, 04, 07, 15, 30, 0, TimeSpan.Zero);
        var accountId = Guid.NewGuid();

        try
        {
            var originalService = new InMemoryFundAccountService(persistencePath);
            await originalService.CreateAccountAsync(new CreateAccountRequest(
                AccountId: accountId,
                AccountType: AccountTypeDto.Brokerage,
                AccountCode: "ADV-ACCT-001",
                DisplayName: "Acme Advisory Custody",
                BaseCurrency: "USD",
                EffectiveFrom: now,
                CreatedBy: "test",
                PortfolioId: Guid.NewGuid().ToString("D"),
                LedgerReference: "ADVISORY-TB"));
            await originalService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
                AccountId: accountId,
                AsOfDate: new DateOnly(2026, 04, 07),
                Currency: "USD",
                CashBalance: 125_000m,
                Source: "custodian",
                RecordedBy: "test",
                SecuritiesMarketValue: 875_000m));

            var reloadedService = new InMemoryFundAccountService(persistencePath);
            var account = await reloadedService.GetAccountAsync(accountId);
            var latestSnapshot = await reloadedService.GetLatestBalanceSnapshotAsync(accountId);

            Assert.NotNull(account);
            Assert.Equal("ADVISORY-TB", account!.LedgerReference);
            Assert.Equal(AccountTypeDto.Brokerage, account.AccountType);
            Assert.NotNull(latestSnapshot);
            Assert.Equal(125_000m, latestSnapshot!.CashBalance);
            Assert.Equal(875_000m, latestSnapshot.SecuritiesMarketValue);
        }
        finally
        {
            DeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task CreateBusiness_WithoutOrganization_ThrowsInvalidOperation()
    {
        var service = CreateStructureService();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateBusinessAsync(
            new CreateBusinessRequest(
                BusinessId: Guid.NewGuid(),
                OrganizationId: Guid.NewGuid(),
                BusinessKind: BusinessKindDto.FinancialAdvisor,
                Code: "ADV",
                Name: "Advisor Business",
                BaseCurrency: "USD",
                EffectiveFrom: DateTimeOffset.UtcNow,
                CreatedBy: "test")));
    }

    [Fact]
    public async Task CreateOrganization_WithCancelledToken_ThrowsOperationCanceledException()
    {
        var service = CreateStructureService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CreateOrganizationAsync(
            new CreateOrganizationRequest(
                OrganizationId: Guid.NewGuid(),
                Code: "ORG",
                Name: "Meridian Wealth",
                BaseCurrency: "USD",
                EffectiveFrom: DateTimeOffset.UtcNow,
                CreatedBy: "test"),
            cts.Token));
    }

    [Fact]
    public async Task UpdateLegalEntityProfileAsync_AppendsLifecycleEventAndUpdatesBeneficialOwners()
    {
        var service = CreateStructureService();
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var entity = await service.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            Guid.NewGuid(),
            LegalEntityTypeDto.Vehicle,
            "SPV-1",
            "Credit SPV LLC",
            "US-DE",
            "USD",
            now,
            "test",
            LegalForm: LegalEntityFormDto.LimitedLiabilityCompany,
            RegistrationNumber: "DE-SPV-001",
            BeneficialOwners: [new BeneficialOwnerSummaryDto("Sponsor GP", 100m, IsControlPerson: true)],
            LifecycleEvents:
            [
                new LegalEntityLifecycleEventDto(
                    Guid.NewGuid(),
                    LegalEntityLifecycleEventKindDto.Formation,
                    now,
                    "test",
                    "Initial formation.")
            ]));

        var amendmentEvent = new LegalEntityLifecycleEventDto(
            Guid.NewGuid(),
            LegalEntityLifecycleEventKindDto.Amendment,
            now.AddDays(30),
            "fund-ops",
            "Operating agreement amended for SPV rollup.");
        var updated = await service.UpdateLegalEntityProfileAsync(new UpdateLegalEntityProfileRequest(
            entity.EntityId,
            "fund-ops",
            LifecycleStatus: LegalEntityLifecycleStatusDto.AmendmentPending,
            BeneficialOwners:
            [
                new BeneficialOwnerSummaryDto("Sponsor GP", 80m, IsControlPerson: true),
                new BeneficialOwnerSummaryDto("Co-investor LLC", 20m)
            ],
            LifecycleEvent: amendmentEvent));

        Assert.Equal(LegalEntityFormDto.LimitedLiabilityCompany, updated.LegalForm);
        Assert.Equal(LegalEntityLifecycleStatusDto.AmendmentPending, updated.LifecycleStatus);
        Assert.Equal("DE-SPV-001", updated.RegistrationNumber);
        Assert.Contains(updated.BeneficialOwners ?? [], owner => owner.OwnerName == "Co-investor LLC" && owner.OwnershipPercent == 20m);
        Assert.Contains(updated.LifecycleEvents ?? [], lifecycleEvent => lifecycleEvent.EventKind == LegalEntityLifecycleEventKindDto.Amendment);
    }

    [Fact]
    public async Task LinkNodesAsync_WhenParentAndChildAreSameNode_ThrowsInvalidOperation()
    {
        var service = CreateStructureService();
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var organization = await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            Guid.NewGuid(),
            "ORG",
            "Meridian Wealth",
            "USD",
            now,
            "test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            organization.OrganizationId,
            organization.OrganizationId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "test")));
    }

    [Fact]
    public async Task LinkNodesAsync_WhenRelationshipIsIncompatibleWithNodeKinds_ThrowsInvalidOperation()
    {
        var service = CreateStructureService();
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var organization = await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            Guid.NewGuid(),
            "ORG",
            "Meridian Wealth",
            "USD",
            now,
            "test"));
        var business = await service.CreateBusinessAsync(new CreateBusinessRequest(
            Guid.NewGuid(),
            organization.OrganizationId,
            BusinessKindDto.FundManager,
            "BUS",
            "Meridian Funds",
            "USD",
            now,
            "test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            organization.OrganizationId,
            business.BusinessId,
            OwnershipRelationshipTypeDto.CustodiesFor,
            now,
            "test")));
    }

    [Fact]
    public async Task LinkNodesAsync_WhenPrimaryLinkAlreadyActiveForChildAndRelationship_ThrowsInvalidOperation()
    {
        var service = CreateStructureService();
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var firstOrganization = await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            Guid.NewGuid(),
            "ORG-1",
            "First Organization",
            "USD",
            now,
            "test"));
        var secondOrganization = await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            Guid.NewGuid(),
            "ORG-2",
            "Second Organization",
            "USD",
            now,
            "test"));
        var business = await service.CreateBusinessAsync(new CreateBusinessRequest(
            Guid.NewGuid(),
            firstOrganization.OrganizationId,
            BusinessKindDto.FundManager,
            "BUS",
            "Meridian Funds",
            "USD",
            now,
            "test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            secondOrganization.OrganizationId,
            business.BusinessId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "test",
            IsPrimary: true)));
    }

    [Fact]
    public async Task LinkNodesAsync_AllowsTwoWhollyOwnedEntitiesAndRetainsBothOwnershipRecords()
    {
        var service = CreateStructureService();
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var organization = await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            Guid.NewGuid(),
            "ORG",
            "Meridian Wealth",
            "USD",
            now,
            "test"));
        var business = await service.CreateBusinessAsync(new CreateBusinessRequest(
            Guid.NewGuid(),
            organization.OrganizationId,
            BusinessKindDto.FundManager,
            "BUS",
            "Meridian Funds",
            "USD",
            now,
            "test"));
        var fund = await service.CreateFundAsync(new CreateFundRequest(
            Guid.NewGuid(),
            "FUND",
            "Flagship Fund",
            "USD",
            now,
            "test",
            BusinessId: business.BusinessId));
        var firstEntity = await service.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            Guid.NewGuid(),
            LegalEntityTypeDto.LimitedPartner,
            "LP-1",
            "First Limited Partner",
            "US",
            "USD",
            now,
            "test"));
        var secondEntity = await service.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            Guid.NewGuid(),
            LegalEntityTypeDto.LimitedPartner,
            "LP-2",
            "Second Limited Partner",
            "US",
            "USD",
            now,
            "test"));

        await service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            fund.FundId,
            firstEntity.EntityId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "test",
            OwnershipPercent: 100m));

        await service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            fund.FundId,
            secondEntity.EntityId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "test",
            OwnershipPercent: 100m));

        var graph = await service.GetOrganizationStructureAsync(new OrganizationStructureQuery(
            OrganizationId: organization.OrganizationId, AsOf: now));
        var ownedEntities = graph.OwnershipLinks.Where(link => link.ParentNodeId == fund.FundId
            && link.RelationshipType == OwnershipRelationshipTypeDto.Owns).ToArray();
        Assert.Equal(2, ownedEntities.Length);
        Assert.All(ownedEntities, link => Assert.Equal(100m, link.OwnershipPercent));
        Assert.Contains(ownedEntities, link => link.ChildNodeId == firstEntity.EntityId);
        Assert.Contains(ownedEntities, link => link.ChildNodeId == secondEntity.EntityId);
    }

    [Fact]
    public async Task UpdateOwnershipLinkAsync_WhenAmendedPrimaryWouldOverlapExistingPrimary_ThrowsInvalidOperation()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var firstLinkId = Guid.NewGuid();
        var secondLinkId = Guid.NewGuid();

        await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            firstLinkId,
            fixture.DirectFundPortfolioId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test",
            IsPrimary: false));
        await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            secondLinkId,
            fixture.SleevePortfolioId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test",
            IsPrimary: true));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.StructureService.UpdateOwnershipLinkAsync(
            new UpdateOwnershipLinkRequest(
                firstLinkId,
                OwnershipRelationshipTypeDto.Operates,
                now,
                "test",
                IsPrimary: true)));
    }

    [Fact]
    public async Task ExpireOwnershipLinkAsync_WhenExpirationPrecedesEffectiveFrom_ThrowsInvalidOperation()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var linkId = Guid.NewGuid();

        await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            linkId,
            fixture.DirectFundPortfolioId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.StructureService.ExpireOwnershipLinkAsync(
            new ExpireOwnershipLinkRequest(
                linkId,
                now.AddDays(-1),
                "test")));
    }

    [Fact]
    public async Task ReplaceOwnershipLinkAsync_WhenReplacementWindowOverlapsOriginal_ThrowsInvalidOperation()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var originalLinkId = Guid.NewGuid();

        await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            originalLinkId,
            fixture.DirectFundPortfolioId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.StructureService.ReplaceOwnershipLinkAsync(
            new ReplaceOwnershipLinkRequest(
                originalLinkId,
                Guid.NewGuid(),
                fixture.SleevePortfolioId,
                fixture.FundAccountId,
                OwnershipRelationshipTypeDto.Operates,
                now.AddDays(1),
                "test",
                ReplacedEffectiveTo: now.AddDays(2))));
    }

    [Fact]
    public async Task GetOrganizationStructureAsync_ReturnsAdvisorAndFundBusinessesUnderOneOrganization()
    {
        var fixture = await CreateHybridFixtureAsync();

        var graph = await fixture.StructureService.GetOrganizationStructureAsync(
            new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId));

        Assert.Single(graph.Organizations);
        Assert.Equal(2, graph.Businesses.Count);
        Assert.Single(graph.Clients);
        Assert.Single(graph.Funds);
        Assert.Equal(4, graph.InvestmentPortfolios.Count);
        Assert.Equal(4, graph.Accounts.Count);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Organization);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Business);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Client);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.InvestmentPortfolio);
    }

    [Fact]
    public async Task ExpireOwnershipLinkAsync_PersistedSnapshotHidesExpiredLinkFromActiveGraph()
    {
        var tempDirectory = CreateTempDirectory();
        var accountPersistencePath = Path.Combine(tempDirectory, "fund-accounts.json");
        var structurePersistencePath = Path.Combine(tempDirectory, "fund-structure.json");
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var linkId = Guid.NewGuid();

        try
        {
            var fixture = await CreateHybridFixtureAsync(accountPersistencePath, structurePersistencePath);
            await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
                linkId,
                fixture.FundId,
                fixture.FundAccountId,
                OwnershipRelationshipTypeDto.Operates,
                now,
                "test",
                IsPrimary: true,
                Notes: "temporary operating ownership"));

            var updated = await fixture.StructureService.UpdateOwnershipLinkAsync(new UpdateOwnershipLinkRequest(
                linkId,
                OwnershipRelationshipTypeDto.CustodiesFor,
                now,
                "test",
                OwnershipPercent: 75m,
                IsPrimary: false,
                Notes: "custody overlay"));
            await fixture.StructureService.ExpireOwnershipLinkAsync(new ExpireOwnershipLinkRequest(
                linkId,
                now.AddDays(1),
                "test",
                "expired custody overlay"));

            var reloadedAccountService = new InMemoryFundAccountService(accountPersistencePath);
            var reloadedStructureService = CreateStructureService(reloadedAccountService, structurePersistencePath);
            var activeGraph = await reloadedStructureService.GetOrganizationStructureAsync(
                new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId, ActiveOnly: true, AsOf: now.AddDays(2)));
            var historicalGraph = await reloadedStructureService.GetOrganizationStructureAsync(
                new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId, ActiveOnly: false, AsOf: now.AddDays(1)));

            Assert.Equal(OwnershipRelationshipTypeDto.CustodiesFor, updated.RelationshipType);
            Assert.Equal(75m, updated.OwnershipPercent);
            Assert.DoesNotContain(activeGraph.OwnershipLinks, link => link.OwnershipLinkId == linkId);
            var expiredLink = Assert.Single(historicalGraph.OwnershipLinks, link => link.OwnershipLinkId == linkId);
            Assert.Equal(now.AddDays(1), expiredLink.EffectiveTo);
            Assert.Equal("expired custody overlay", expiredLink.Notes);
        }
        finally
        {
            DeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task ReplaceOwnershipLinkAsync_ExpiresOriginalAndCreatesReplacementInActiveGraph()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var originalLinkId = Guid.NewGuid();
        var replacementLinkId = Guid.NewGuid();

        await fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            originalLinkId,
            fixture.FundId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        var replacement = await fixture.StructureService.ReplaceOwnershipLinkAsync(new ReplaceOwnershipLinkRequest(
            originalLinkId,
            replacementLinkId,
            fixture.SleeveId,
            fixture.FundAccountId,
            OwnershipRelationshipTypeDto.Operates,
            now.AddDays(1),
            "test",
            IsPrimary: true,
            Notes: "moved to sleeve book"));

        var activeGraph = await fixture.StructureService.GetOrganizationStructureAsync(
            new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId, ActiveOnly: true, AsOf: now.AddDays(2)));
        var allLinksGraph = await fixture.StructureService.GetOrganizationStructureAsync(
            new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId, ActiveOnly: false, AsOf: now.AddDays(1)));

        Assert.Equal(replacementLinkId, replacement.OwnershipLinkId);
        Assert.Equal(fixture.SleeveId, replacement.ParentNodeId);
        Assert.DoesNotContain(activeGraph.OwnershipLinks, link => link.OwnershipLinkId == originalLinkId);
        Assert.Contains(activeGraph.OwnershipLinks, link => link.OwnershipLinkId == replacementLinkId);
        Assert.Equal(now.AddDays(1), allLinksGraph.OwnershipLinks.Single(link => link.OwnershipLinkId == originalLinkId).EffectiveTo);
    }

    [Fact]
    public async Task LinkNodesAsync_WhenCycleWouldBeCreated_ThrowsInvalidOperation()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.StructureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            fixture.DirectFundPortfolioId,
            fixture.FundId,
            OwnershipRelationshipTypeDto.Owns,
            now,
            "test")));
    }

    [Fact]
    public async Task GetAdvisoryViewAsync_ReturnsClientPortfolioAndAccount()
    {
        var fixture = await CreateHybridFixtureAsync();

        var view = await fixture.StructureService.GetAdvisoryViewAsync(
            new AdvisoryStructureQuery(fixture.AdvisoryBusinessId));

        Assert.NotNull(view);
        Assert.Equal(fixture.OrganizationId, view!.Organization.OrganizationId);
        Assert.Equal(fixture.AdvisoryBusinessId, view.Business.BusinessId);
        Assert.Single(view.Clients);
        Assert.Single(view.Clients[0].InvestmentPortfolios);
        Assert.Single(view.Clients[0].Accounts);
        Assert.Equal(fixture.AdvisoryPortfolioId, view.Clients[0].InvestmentPortfolios[0].InvestmentPortfolioId);
        Assert.Equal(fixture.AdvisoryAccountId, view.Clients[0].Accounts[0].AccountId);
        Assert.Empty(view.UnassignedInvestmentPortfolios);
    }

    [Fact]
    public async Task GetFundOperatingViewAsync_ReturnsFundSleeveAndVehicleSlices()
    {
        var fixture = await CreateHybridFixtureAsync();

        var view = await fixture.StructureService.GetFundOperatingViewAsync(
            new FundOperatingStructureQuery(fixture.FundBusinessId));

        Assert.NotNull(view);
        Assert.Single(view!.Funds);

        var fundSlice = view.Funds[0];
        Assert.Equal(fixture.FundId, fundSlice.Fund.FundId);
        Assert.Single(fundSlice.InvestmentPortfolios);
        Assert.Single(fundSlice.Accounts);
        Assert.Single(fundSlice.Sleeves);
        Assert.Single(fundSlice.Vehicles);
        Assert.Equal(fixture.DirectFundPortfolioId, fundSlice.InvestmentPortfolios[0].InvestmentPortfolioId);
        Assert.Equal(fixture.FundAccountId, fundSlice.Accounts[0].AccountId);
        Assert.Equal(fixture.SleevePortfolioId, fundSlice.Sleeves[0].InvestmentPortfolios[0].InvestmentPortfolioId);
        Assert.Equal(fixture.VehiclePortfolioId, fundSlice.Vehicles[0].InvestmentPortfolios[0].InvestmentPortfolioId);
    }

    [Fact]
    public async Task GetAccountingViewAsync_GroupsAccountsByLedgerReference()
    {
        var fixture = await CreateHybridFixtureAsync();

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

        Assert.Equal(3, view.LedgerGroups.Count);
        Assert.Contains(view.LedgerGroups, group =>
            group.DisplayName == "FUND-TB"
            && group.AccountIds.Contains(fixture.FundAccountId));
        Assert.Contains(view.LedgerGroups, group =>
            group.DisplayName == "SLEEVE-TB"
            && group.AccountIds.Contains(fixture.SleeveAccountId));
        Assert.Contains(view.LedgerGroups, group =>
            group.DisplayName == "VEHICLE-TB"
            && group.AccountIds.Contains(fixture.VehicleAccountId));
    }

    [Fact]
    public async Task GetAccountingViewAsync_UsesNormalizedAssignedLedgerGroupForGrouping()
    {
        var fixture = await CreateHybridFixtureAsync();

        await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            AssignmentId: Guid.NewGuid(),
            NodeId: fixture.FundAccountId,
            AssignmentType: "LedgerGroup",
            AssignmentReference: "  FUND.OPS:PRIMARY  ",
            EffectiveFrom: new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero),
            CreatedBy: "test"));

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

        Assert.Contains(view.LedgerGroups, group =>
            group.DisplayName == "FUND.OPS:PRIMARY"
            && group.AccountIds.Contains(fixture.FundAccountId));
    }

    [Fact]
    public async Task LedgerMappingWorkbench_Build_ReportsAssignedAndUnmappedAccounts()
    {
        var accountService = new InMemoryFundAccountService();
        var structureService = CreateStructureService(accountService);
        var asOf = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var organizationId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var fundId = Guid.NewGuid();

        await structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            "ORG-LEDGER",
            "Ledger Mapping Org",
            "USD",
            asOf,
            "test"));
        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            businessId,
            organizationId,
            BusinessKindDto.FundManager,
            "FUND-OPS",
            "Fund Operations",
            "USD",
            asOf,
            "test"));
        await structureService.CreateFundAsync(new CreateFundRequest(
            fundId,
            "FUND-001",
            "Mapping Fund",
            "USD",
            asOf,
            "test",
            BusinessId: businessId));
        var mappedAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Custody,
            AccountCode: "FUND-MAPPED",
            DisplayName: "Fund Mapped Account",
            BaseCurrency: "USD",
            EffectiveFrom: asOf,
            CreatedBy: "test",
            FundId: fundId,
            LedgerReference: "FUND-TB"));

        await structureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            AssignmentId: Guid.NewGuid(),
            NodeId: mappedAccount.AccountId,
            AssignmentType: LedgerGroupingRules.LedgerGroupAssignmentType,
            AssignmentReference: "FUND.OPS:PRIMARY",
            EffectiveFrom: asOf,
            CreatedBy: "test"));
        var unassignedAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "FUND-UNMAPPED",
            DisplayName: "Fund Unmapped Account",
            BaseCurrency: "USD",
            EffectiveFrom: asOf,
            CreatedBy: "test",
            FundId: fundId,
            LedgerReference: "BAD/GROUP"));

        var accountingView = await structureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: businessId, AsOf: asOf));
        var workbench = LedgerMappingWorkbenchService.Build(accountingView, asOf);

        Assert.NotNull(accountingView.Assignments);
        Assert.Contains(accountingView.Assignments!, assignment => assignment.NodeId == mappedAccount.AccountId);
        Assert.Equal(accountingView.Accounts.Count, workbench.AccountCount);
        Assert.Equal(1, workbench.UnmappedAccountCount);

        var assignedRow = Assert.Single(workbench.Accounts, account => account.AccountId == mappedAccount.AccountId);
        Assert.Equal(LedgerGroupId.Create("FUND.OPS:PRIMARY"), assignedRow.Mapping.LedgerGroupId);
        Assert.Equal(LedgerMappingSourceDto.AccountAssignment, assignedRow.Mapping.Source);
        Assert.False(assignedRow.Mapping.RequiresUserMapping);

        var unmappedRow = Assert.Single(workbench.Accounts, account => account.AccountId == unassignedAccount.AccountId);
        Assert.Equal(LedgerGroupId.Unassigned, unmappedRow.Mapping.LedgerGroupId);
        Assert.Equal(LedgerMappingSourceDto.Unassigned, unmappedRow.Mapping.Source);
        Assert.True(unmappedRow.Mapping.RequiresUserMapping);
        Assert.Contains("ledger-mapping.invalid-ledger-reference", unmappedRow.Mapping.IssueCodes);
    }

    [Fact]
    public async Task GetAccountingViewAsync_WithBusinessFilter_ExcludesOtherBusinessEntityScopedAccount()
    {
        var fixture = await CreateHybridFixtureAsync();
        var now = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero);
        var otherBusinessId = Guid.NewGuid();
        var otherFundId = Guid.NewGuid();
        var otherEntityId = Guid.NewGuid();
        var otherVehicleId = Guid.NewGuid();

        await fixture.StructureService.CreateBusinessAsync(new CreateBusinessRequest(
            otherBusinessId,
            fixture.OrganizationId,
            BusinessKindDto.FundManager,
            "FUND-OPS-002",
            "Other Funds",
            "USD",
            now,
            "test"));
        await fixture.StructureService.CreateFundAsync(new CreateFundRequest(
            otherFundId,
            "FUND-002",
            "Other Credit Fund",
            "USD",
            now,
            "test",
            BusinessId: otherBusinessId));
        await fixture.StructureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            otherEntityId,
            LegalEntityTypeDto.Vehicle,
            "ENTITY-002",
            "Other SPV",
            "DE",
            "USD",
            now,
            "test"));
        await fixture.StructureService.CreateVehicleAsync(new CreateVehicleRequest(
            otherVehicleId,
            otherFundId,
            otherEntityId,
            "VEHICLE-002",
            "Other SPV",
            "USD",
            now,
            "test"));
        var otherAccount = await fixture.AccountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "OTHER-ACCT-001",
            DisplayName: "Other Business Cash",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            EntityId: otherEntityId,
            VehicleId: otherVehicleId,
            LedgerReference: "OTHER-TB"));

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

        Assert.DoesNotContain(view.Accounts, account => account.AccountId == otherAccount.AccountId);
        Assert.DoesNotContain(view.LedgerGroups, group => group.AccountIds.Contains(otherAccount.AccountId));
    }

    [Fact]
    public async Task GetAccountingViewAsync_InvalidLedgerReferenceFallsBackToUnassignedGroup()
    {
        var fixture = await CreateHybridFixtureAsync();

        var unassignedAccount = await fixture.AccountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "FUND-UNASSGN",
            DisplayName: "Fund Unassigned Account",
            BaseCurrency: "USD",
            EffectiveFrom: new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero),
            CreatedBy: "test",
            FundId: fixture.FundId,
            LedgerReference: "BAD/GROUP"));

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

        Assert.Contains(view.Accounts, account => account.AccountId == unassignedAccount.AccountId);
        Assert.Contains(view.LedgerGroups, group =>
            group.DisplayName == LedgerGroupId.UnassignedValue
            && group.AccountIds.Contains(unassignedAccount.AccountId));
    }

    [Fact]
    public async Task GetAccountingViewAsync_WithInvestmentPortfolioFilter_ExcludesFundScopedAccountWithoutPortfolioLink()
    {
        var fixture = await CreateHybridFixtureAsync();

        var fundOnlyAccount = await fixture.AccountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "FUND-ONLY",
            DisplayName: "Fund Only Cash",
            BaseCurrency: "USD",
            EffectiveFrom: new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero),
            CreatedBy: "test",
            FundId: fixture.FundId,
            LedgerReference: "FUND-ONLY-TB"));

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(
                BusinessId: fixture.FundBusinessId,
                InvestmentPortfolioId: fixture.DirectFundPortfolioId));

        Assert.DoesNotContain(view.Accounts, account => account.AccountId == fundOnlyAccount.AccountId);
        Assert.DoesNotContain(view.LedgerGroups, group => group.AccountIds.Contains(fundOnlyAccount.AccountId));
    }

    [Fact]
    public async Task GetAccountingViewAsync_WithFundAndMismatchedSleeveFilters_ExcludesFundScopedAccounts()
    {
        var fixture = await CreateHybridFixtureAsync();

        var view = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(
                BusinessId: fixture.FundBusinessId,
                FundId: fixture.FundId,
                SleeveId: Guid.NewGuid()));

        Assert.DoesNotContain(view.Accounts, account => account.AccountId == fixture.FundAccountId);
        Assert.DoesNotContain(view.LedgerGroups, group => group.AccountIds.Contains(fixture.FundAccountId));
    }

    [Fact]
    public async Task GetCashFlowViewAsync_InvestmentPortfolio_ReturnsRealizedProjectedAndVariance()
    {
        var fixture = await CreateHybridFixtureAsync();
        var asOf = new DateTimeOffset(2026, 04, 07, 12, 0, 0, TimeSpan.Zero);

        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.AdvisoryAccountId,
            new DateOnly(2026, 04, 01),
            "USD",
            100_000m,
            "bank",
            "test"));
        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.AdvisoryAccountId,
            new DateOnly(2026, 04, 07),
            "USD",
            112_000m,
            "bank",
            "test",
            AccruedInterest: 250m,
            PendingSettlement: 1_500m));
        var statementBatchId = Guid.NewGuid();
        await fixture.AccountService.IngestBankStatementAsync(new IngestBankStatementRequest(
            statementBatchId,
            fixture.AdvisoryAccountId,
            new DateOnly(2026, 04, 07),
            "Acme Bank",
            "advisory-cash.csv",
            [
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    fixture.AdvisoryAccountId,
                    new DateOnly(2026, 04, 03),
                    new DateOnly(2026, 04, 03),
                    10_000m,
                    "USD",
                    "Contribution",
                    "Capital contribution",
                    "BANK-001",
                    110_000m),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    fixture.AdvisoryAccountId,
                    new DateOnly(2026, 04, 05),
                    new DateOnly(2026, 04, 05),
                    -3_000m,
                    "USD",
                    "Fee",
                    "Advisory fee",
                    "BANK-002",
                    107_000m),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    fixture.AdvisoryAccountId,
                    new DateOnly(2026, 04, 10),
                    new DateOnly(2026, 04, 10),
                    5_000m,
                    "USD",
                    "Dividend",
                    "Upcoming dividend",
                    "BANK-003",
                    null),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    fixture.AdvisoryAccountId,
                    new DateOnly(2026, 04, 12),
                    new DateOnly(2026, 04, 12),
                    -1_200m,
                    "USD",
                    "Fee",
                    "Upcoming advisory fee",
                    "BANK-004",
                    null)
            ],
            "test"));

        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.InvestmentPortfolio,
            InvestmentPortfolioId: fixture.AdvisoryPortfolioId,
            AsOf: asOf,
            HistoricalDays: 7,
            ForecastDays: 7,
            BucketDays: 7));

        Assert.NotNull(view);
        Assert.Equal(GovernanceCashFlowScopeKindDto.InvestmentPortfolio, view!.Scope.ScopeKind);
        Assert.Equal(fixture.AdvisoryPortfolioId, view.Scope.InvestmentPortfolioId);
        Assert.Equal(1, view.AccountCount);
        Assert.Equal(112_000m, view.CurrentCashBalance);
        Assert.Equal(7_000m, view.RealizedLadder.NetPosition);
        Assert.Equal(5_550m, view.ProjectedLadder.NetPosition);
        Assert.Equal(-1_450m, view.VarianceSummary.VarianceAmount);
        Assert.Equal(117_550m, view.ProjectedClosingCashBalance);
        Assert.Contains(view.ProjectedEntries, entry => entry.SourceKind == "BalanceSnapshot" && entry.EventKind == "PendingSettlement");
        Assert.Contains(view.ProjectedEntries, entry => entry.SourceKind == "BankStatement" && entry.Amount == 5_000m);
        Assert.False(view.Accounts[0].UsedTrendFallback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetCashFlowViewAsync_BankFallbackUsesWholeAuthoritativeRevision(bool ambiguous)
    {
        var fixture = await CreateHybridFixtureAsync();
        var date = new DateOnly(2026, 4, 7);
        var asOf = new DateTimeOffset(2026, 4, 7, 12, 0, 0, TimeSpan.Zero);
        var correctedBatch = Guid.NewGuid();
        var final = new BankStatementLineDto(Guid.NewGuid(), correctedBatch, fixture.AdvisoryAccountId,
            date.AddDays(-1), date.AddDays(-1), 20m, "USD", "Interest", "Final corrected income", null, 120m, LineSequence: 20);
        var first = final with { LineId = Guid.NewGuid(), LineSequence = 10, ValueDate = date, Amount = 10m, ClosingBalance = 100m };
        await fixture.AccountService.IngestBankStatementAsync(new(correctedBatch, fixture.AdvisoryAccountId, date,
            "Bank", null, [final, first], "tests", StatementRevision: 2));
        var oldBatch = Guid.NewGuid();
        await fixture.AccountService.IngestBankStatementAsync(new(oldBatch, fixture.AdvisoryAccountId, date,
            "Bank", null, [first with { LineId = Guid.NewGuid(), BatchId = oldBatch, ClosingBalance = 90m, Amount = 99m }],
            "tests", StatementRevision: ambiguous ? 2 : 1));
        var query = new GovernanceCashFlowQuery(GovernanceCashFlowScopeKindDto.Account,
            AccountId: fixture.AdvisoryAccountId, AsOf: asOf);

        if (ambiguous)
        {
            var unavailable = await Assert.ThrowsAsync<BankStatementEvidenceUnavailableException>(() => fixture.StructureService.GetCashFlowViewAsync(query));
            Assert.Contains("unavailable", unavailable.Message);
        }
        else
        {
            var view = await fixture.StructureService.GetCashFlowViewAsync(query);
            Assert.NotNull(view);
            Assert.Equal(120m, view.CurrentCashBalance);
            Assert.Equal(30m, view.RealizedLadder.NetPosition);
            Assert.Equal(2, view.RealizedEntries.Count);
        }
    }

    [Fact]
    public async Task GetCashFlowViewAsync_UnrelatedAmbiguousStatementsDoNotBlockCurrentCurrencyWindow()
    {
        var fixture = await CreateHybridFixtureAsync();
        var date = new DateOnly(2026, 4, 7);
        var batch = Guid.NewGuid();
        await fixture.AccountService.IngestBankStatementAsync(new(batch, fixture.AdvisoryAccountId, date, "Bank", null,
            [new(Guid.NewGuid(), batch, fixture.AdvisoryAccountId, date, date, 20m, "USD", "Interest", "Current", null, 120m)], "tests"));
        foreach (var (header, value, currency) in new[]
        {
            (date.AddDays(10), date, "USD"),
            (date.AddDays(-40), date.AddDays(-40), "USD"),
            (date.AddDays(-1), date.AddDays(-1), "EUR")
        })
        {
            for (var i = 0; i < 2; i++)
            {
                var unrelatedBatch = Guid.NewGuid();
                await fixture.AccountService.IngestBankStatementAsync(new(unrelatedBatch, fixture.AdvisoryAccountId, header, "Bank", null,
                    [new(Guid.NewGuid(), unrelatedBatch, fixture.AdvisoryAccountId, value, value, 99m, currency, "Interest", "Unrelated", null, 999m)], "tests"));
            }
        }

        var view = await fixture.StructureService.GetCashFlowViewAsync(new(GovernanceCashFlowScopeKindDto.Account,
            AccountId: fixture.AdvisoryAccountId, AsOf: new DateTimeOffset(2026, 4, 7, 12, 0, 0, TimeSpan.Zero)));

        Assert.NotNull(view);
        Assert.Equal(120m, view.CurrentCashBalance);
        Assert.Equal(20m, view.RealizedLadder.NetPosition);
    }

    [Fact]
    public async Task PostgresFundStructureService_GetCashFlowViewAsync_ProjectsCashFlowFromStoredStructure()
    {
        var accountService = new InMemoryFundAccountService();
        var store = new FakeFundStructureStore();
        var service = new PostgresFundStructureService(
            store,
            accountService,
            new FundStructurePolicyService());
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);
        var asOf = new DateTimeOffset(2026, 04, 07, 12, 0, 0, TimeSpan.Zero);
        var organizationId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var portfolioId = Guid.NewGuid();

        await service.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            "ORG",
            "Meridian Platform",
            "USD",
            now,
            "test"));
        await service.CreateBusinessAsync(new CreateBusinessRequest(
            businessId,
            organizationId,
            BusinessKindDto.FinancialAdvisor,
            "ADV",
            "Meridian Advisory",
            "USD",
            now,
            "test"));
        await service.CreateClientAsync(new CreateClientRequest(
            clientId,
            businessId,
            "CLIENT",
            "Acme Family Office",
            "USD",
            now,
            "test"));
        await service.CreateInvestmentPortfolioAsync(new CreateInvestmentPortfolioRequest(
            portfolioId,
            businessId,
            "PORT",
            "Acme Core Portfolio",
            "USD",
            now,
            "test",
            ClientId: clientId));
        var account = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Brokerage,
            AccountCode: "ADV-ACCT",
            DisplayName: "Acme Advisory Custody",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            PortfolioId: portfolioId.ToString("D"),
            LedgerReference: "ADVISORY-TB"));
        await service.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            portfolioId,
            account.AccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));
        await accountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            account.AccountId,
            new DateOnly(2026, 04, 01),
            "USD",
            100_000m,
            "bank",
            "test"));
        await accountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            account.AccountId,
            new DateOnly(2026, 04, 07),
            "USD",
            112_000m,
            "bank",
            "test",
            AccruedInterest: 250m,
            PendingSettlement: 1_500m));
        var statementBatchId = Guid.NewGuid();
        await accountService.IngestBankStatementAsync(new IngestBankStatementRequest(
            statementBatchId,
            account.AccountId,
            new DateOnly(2026, 04, 07),
            "Acme Bank",
            "advisory-cash.csv",
            [
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    account.AccountId,
                    new DateOnly(2026, 04, 03),
                    new DateOnly(2026, 04, 03),
                    10_000m,
                    "USD",
                    "Contribution",
                    "Capital contribution",
                    "BANK-001",
                    110_000m),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    account.AccountId,
                    new DateOnly(2026, 04, 05),
                    new DateOnly(2026, 04, 05),
                    -3_000m,
                    "USD",
                    "Fee",
                    "Advisory fee",
                    "BANK-002",
                    107_000m),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    account.AccountId,
                    new DateOnly(2026, 04, 10),
                    new DateOnly(2026, 04, 10),
                    5_000m,
                    "USD",
                    "Dividend",
                    "Upcoming dividend",
                    "BANK-003",
                    null),
                new BankStatementLineDto(
                    Guid.NewGuid(),
                    statementBatchId,
                    account.AccountId,
                    new DateOnly(2026, 04, 12),
                    new DateOnly(2026, 04, 12),
                    -1_200m,
                    "USD",
                    "Fee",
                    "Upcoming advisory fee",
                    "BANK-004",
                    null)
            ],
            "test"));

        var view = await service.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.InvestmentPortfolio,
            InvestmentPortfolioId: portfolioId,
            AsOf: asOf,
            HistoricalDays: 7,
            ForecastDays: 7,
            BucketDays: 7));

        Assert.NotNull(view);
        Assert.Equal(GovernanceCashFlowScopeKindDto.InvestmentPortfolio, view!.Scope.ScopeKind);
        Assert.Equal(portfolioId, view.Scope.InvestmentPortfolioId);
        Assert.Equal(1, view.AccountCount);
        Assert.Equal(112_000m, view.CurrentCashBalance);
        Assert.Equal(7_000m, view.RealizedLadder.NetPosition);
        Assert.Equal(5_550m, view.ProjectedLadder.NetPosition);
        Assert.Equal(-1_450m, view.VarianceSummary.VarianceAmount);
        Assert.Contains(view.ProjectedEntries, entry => entry.SourceKind == "BalanceSnapshot" && entry.EventKind == "PendingSettlement");
        Assert.Contains(view.ProjectedEntries, entry => entry.SourceKind == "BankStatement" && entry.Amount == 5_000m);
    }

    [Fact]
    public async Task PostgresFundStructureService_GetCashFlowViewAsync_MissingScopedIdAvoidsFullSnapshotLoad()
    {
        var store = new FakeFundStructureStore();
        var service = new PostgresFundStructureService(
            store,
            new InMemoryFundAccountService(),
            new FundStructurePolicyService());

        var view = await service.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.Organization,
            OrganizationId: Guid.NewGuid(),
            HistoricalDays: 7,
            ForecastDays: 7,
            BucketDays: 7));

        Assert.Null(view);
        Assert.Equal(1, store.PointReadCount);
        Assert.Equal(0, store.FullSnapshotReadCount);
    }

    [Fact]
    public async Task GetCashFlowViewAsync_Account_UsesBalanceTrendFallbackWhenProjectedEntriesAreMissing()
    {
        var fixture = await CreateHybridFixtureAsync();
        var asOf = new DateTimeOffset(2026, 04, 07, 12, 0, 0, TimeSpan.Zero);

        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.SleeveAccountId,
            new DateOnly(2026, 04, 01),
            "USD",
            50_000m,
            "custody",
            "test"));
        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.SleeveAccountId,
            new DateOnly(2026, 04, 07),
            "USD",
            56_000m,
            "custody",
            "test"));

        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.Account,
            AccountId: fixture.SleeveAccountId,
            AsOf: asOf,
            HistoricalDays: 7,
            ForecastDays: 7,
            BucketDays: 7));

        Assert.NotNull(view);
        Assert.Equal(GovernanceCashFlowScopeKindDto.Account, view!.Scope.ScopeKind);
        Assert.Equal(fixture.SleeveAccountId, view.Scope.AccountId);
        Assert.Equal(56_000m, view.CurrentCashBalance);
        Assert.Equal(6_000m, view.RealizedLadder.NetPosition);
        Assert.Equal(7_000m, view.ProjectedLadder.NetPosition);
        Assert.Equal(1_000m, view.VarianceSummary.VarianceAmount);
        Assert.True(view.Accounts[0].UsedTrendFallback);
        Assert.Contains(view.ProjectedEntries, entry => entry.SourceKind == "BalanceTrend");
    }

    [Fact]
    public async Task GetCashFlowViewAsync_Account_ProjectsSecurityMasterInstrumentRulesWithoutPositionData()
    {
        var bondSecurityId = Guid.NewGuid();
        var preferredSecurityId = Guid.NewGuid();
        var securityMasterQueryService = new FakeSecurityMasterQueryService(
            economicDefinitions:
            [
                CreateEconomicDefinition(
                    bondSecurityId,
                    displayName: "Meridian Bond 2026",
                    assetClass: "FixedIncome",
                    typeName: "CorporateBond",
                    currency: "USD",
                    economicTerms: new
                    {
                        maturity = new
                        {
                            effectiveDate = new DateOnly(2026, 01, 01),
                            issueDate = new DateOnly(2026, 01, 01),
                            maturityDate = new DateOnly(2026, 04, 18)
                        },
                        coupon = new
                        {
                            couponType = "Fixed",
                            couponRate = 0.06m,
                            paymentFrequency = "Monthly"
                        },
                        payment = new
                        {
                            paymentFrequency = "Monthly",
                            paymentCurrency = "USD"
                        }
                    }),
                CreateEconomicDefinition(
                    preferredSecurityId,
                    displayName: "Meridian Preferred",
                    assetClass: "Equity",
                    typeName: "PreferredEquity",
                    currency: "USD",
                    economicTerms: new
                    {
                        equityBehavior = new
                        {
                            distributionType = "CashDividend"
                        }
                    })
            ],
            corporateActionsBySecurity:
            new Dictionary<Guid, IReadOnlyList<CorporateActionDto>>
            {
                [preferredSecurityId] =
                [
                    new CorporateActionDto(
                        Guid.NewGuid(),
                        preferredSecurityId,
                        "Dividend",
                        new DateOnly(2026, 04, 14),
                        new DateOnly(2026, 04, 15),
                        1.25m,
                        "USD",
                        null,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null)
                ]
            });
        var fixture = await CreateHybridFixtureAsync(securityMasterQueryService: securityMasterQueryService);
        var asOf = new DateTimeOffset(2026, 04, 07, 12, 0, 0, TimeSpan.Zero);
        var effectiveFrom = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);

        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.SleeveAccountId,
            new DateOnly(2026, 04, 07),
            "USD",
            56_000m,
            "custody",
            "test"));

        await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            Guid.NewGuid(),
            fixture.SleeveAccountId,
            "SecurityMasterInstrument",
            JsonSerializer.Serialize(new
            {
                securityId = bondSecurityId,
                incomeAmount = 750m,
                principalAmount = 15_000m,
                firstProjectedDate = new DateOnly(2026, 04, 12)
            }),
            effectiveFrom,
            "test",
            IsPrimary: true));
        await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            Guid.NewGuid(),
            fixture.SleevePortfolioId,
            "SecurityMasterInstrument",
            JsonSerializer.Serialize(new
            {
                securityId = preferredSecurityId,
                units = 200m
            }),
            effectiveFrom,
            "test"));

        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.Account,
            AccountId: fixture.SleeveAccountId,
            AsOf: asOf,
            HistoricalDays: 7,
            ForecastDays: 14,
            BucketDays: 7));

        Assert.NotNull(view);
        Assert.False(view!.Accounts[0].UsedTrendFallback);
        Assert.True(view.Accounts[0].UsedSecurityMasterRules);
        Assert.Equal(3, view.Accounts[0].SecurityProjectedEntryCount);
        Assert.Equal(3, view.SecurityProjectedEntryCount);
        Assert.Contains(view.ProjectedEntries, entry =>
            entry.SourceKind == "SecurityMasterRule"
            && entry.EventKind == "Coupon"
            && entry.SecurityId == bondSecurityId
            && entry.Amount == 750m
            && entry.EventDate == new DateTimeOffset(2026, 04, 12, 0, 0, 0, TimeSpan.Zero));
        Assert.Contains(view.ProjectedEntries, entry =>
            entry.SourceKind == "SecurityMasterRule"
            && entry.EventKind == "PrincipalMaturity"
            && entry.SecurityId == bondSecurityId
            && entry.Amount == 15_000m
            && entry.EventDate == new DateTimeOffset(2026, 04, 18, 0, 0, 0, TimeSpan.Zero));
        Assert.Contains(view.ProjectedEntries, entry =>
            entry.SourceKind == "SecurityMasterCorporateAction"
            && entry.EventKind == "Dividend"
            && entry.SecurityId == preferredSecurityId
            && entry.Amount == 250m
            && entry.EventDate == new DateTimeOffset(2026, 04, 15, 0, 0, 0, TimeSpan.Zero));
        Assert.DoesNotContain(view.ProjectedEntries, entry => entry.SourceKind == "BalanceTrend");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetCashFlowViewAsync_TwoAssignedNotes_AccountBalancesAreAttributedOnce(bool includeFirstIncomeEstimate)
    {
        var first = Guid.Parse("04120000-0000-4000-8000-000000000001");
        var second = Guid.Parse("04120000-0000-4000-8000-000000000002");
        var noteIds = new[] { first, second };
        var notes = noteIds.Select(id => CreateEconomicDefinition(id, $"Note {id}", "FixedIncome",
            "CorporateBond", "USD", new
            {
                payment = new { paymentFrequency = "Weekly", paymentCurrency = "USD" },
                maturity = new { maturityDate = new DateOnly(2026, 4, 20) }
            })).ToArray();
        var fixture = await CreateHybridFixtureAsync(securityMasterQueryService: new FakeSecurityMasterQueryService(notes));
        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.SleeveAccountId, new DateOnly(2026, 4, 7), "USD", 56_000m, "custody", "test",
            AccruedInterest: 125m, PendingSettlement: -4_000m));
        foreach (var id in noteIds)
        {
            await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
                id, fixture.SleeveAccountId, "SecurityMasterInstrument", JsonSerializer.Serialize(new
                {
                    securityId = id,
                    incomeAmount = id == first && includeFirstIncomeEstimate ? (decimal?)75m : null,
                    firstProjectedDate = new DateOnly(2026, 4, 12)
                }), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "test"));
        }

        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.Account, AccountId: fixture.SleeveAccountId,
            AsOf: new DateTimeOffset(2026, 4, 7, 12, 0, 0, TimeSpan.Zero), ForecastDays: 14, BucketDays: 7));

        Assert.NotNull(view);
        var snapshots = view!.ProjectedEntries.Where(entry => entry.SourceKind == "BalanceSnapshot").ToList();
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, entry => Assert.Null(entry.SecurityId));
        Assert.Contains(snapshots, entry => entry.EventKind == "Coupon" && entry.Amount == 125m);
        Assert.Contains(snapshots, entry => entry.EventKind == "PendingSettlement" && entry.Amount == -4_000m);
        var attributed = view.ProjectedEntries.Where(entry => entry.SecurityId.HasValue).ToList();
        Assert.Equal(includeFirstIncomeEstimate ? 52_275m : 52_125m, view.ProjectedClosingCashBalance);
        var expectedDates = includeFirstIncomeEstimate
            ? new[] { new DateOnly(2026, 4, 12), new DateOnly(2026, 4, 19) }
            : Array.Empty<DateOnly>();
        Assert.Equal(expectedDates, attributed.Select(entry => DateOnly.FromDateTime(entry.EventDate.UtcDateTime)));
        Assert.All(attributed, entry =>
        {
            Assert.Equal(first, entry.SecurityId);
            Assert.Equal("Coupon", entry.EventKind);
            Assert.Equal(75m, entry.Amount);
        });
    }

    [Fact]
    public async Task GetCashFlowViewAsync_Account_FallsBackWhenSecurityMasterInstrumentDefinitionIsMissing()
    {
        var fixture = await CreateHybridFixtureAsync(securityMasterQueryService: new FakeSecurityMasterQueryService());
        var asOf = new DateTimeOffset(2026, 04, 07, 12, 0, 0, TimeSpan.Zero);
        var effectiveFrom = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);

        await fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.SleeveAccountId,
            new DateOnly(2026, 04, 07),
            "USD",
            56_000m,
            "custody",
            "test",
            AccruedInterest: 500m));
        await fixture.StructureService.AssignNodeAsync(new AssignFundStructureNodeRequest(
            Guid.NewGuid(),
            fixture.SleeveAccountId,
            "SecurityMasterInstrument",
            JsonSerializer.Serialize(new
            {
                securityId = Guid.NewGuid(),
                incomeAmount = 500m,
                firstProjectedDate = new DateOnly(2026, 04, 12)
            }),
            effectiveFrom,
            "test"));

        var view = await fixture.StructureService.GetCashFlowViewAsync(new GovernanceCashFlowQuery(
            GovernanceCashFlowScopeKindDto.Account,
            AccountId: fixture.SleeveAccountId,
            AsOf: asOf,
            HistoricalDays: 7,
            ForecastDays: 7,
            BucketDays: 7));

        Assert.NotNull(view);
        Assert.False(view!.Accounts[0].UsedSecurityMasterRules);
        Assert.Equal(0, view.SecurityProjectedEntryCount);
        Assert.DoesNotContain(view.ProjectedEntries, entry => entry.SourceKind == "SecurityMasterRule");
        Assert.Contains(view.ProjectedEntries, entry =>
            entry.SourceKind == "BalanceSnapshot"
            && entry.EventKind == "Coupon"
            && entry.Amount == 500m);
    }

    [Fact]
    public async Task GovernanceViews_ExposeSharedDataAccessAcrossStructureAccountAndLedgerViews()
    {
        var sharedDataAccess = CreateSharedDataAccess(isSecurityMasterAvailable: true, hasHistoricalPrices: true);
        var fixture = await CreateHybridFixtureAsync(sharedDataAccessService: new FakeGovernanceSharedDataAccessService(sharedDataAccess));

        var organizationGraph = await fixture.StructureService.GetOrganizationStructureAsync(
            new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId));
        var advisoryView = await fixture.StructureService.GetAdvisoryViewAsync(
            new AdvisoryStructureQuery(fixture.AdvisoryBusinessId));
        var fundView = await fixture.StructureService.GetFundOperatingViewAsync(
            new FundOperatingStructureQuery(fixture.FundBusinessId));
        var accountingView = await fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

        Assert.NotNull(organizationGraph.SharedDataAccess);
        Assert.NotNull(advisoryView);
        Assert.NotNull(fundView);
        Assert.NotNull(accountingView.SharedDataAccess);

        Assert.True(organizationGraph.SharedDataAccess!.SecurityMaster.IsAvailable);
        Assert.True(organizationGraph.SharedDataAccess.HistoricalPrices.HasStoredData);
        Assert.True(organizationGraph.SharedDataAccess.Backfill.IsAvailable);

        var advisoryAccount = advisoryView!.Clients[0].Accounts[0];
        var advisoryPortfolio = advisoryView.Clients[0].InvestmentPortfolios[0];
        Assert.Equal(sharedDataAccess, advisoryAccount.SharedDataAccess);
        Assert.Equal(sharedDataAccess, advisoryPortfolio.SharedDataAccess);
        Assert.Equal(sharedDataAccess, advisoryView.SharedDataAccess);

        var fundAccount = fundView!.Funds[0].Accounts[0];
        Assert.Equal(sharedDataAccess, fundAccount.SharedDataAccess);
        Assert.Equal(sharedDataAccess, fundView.SharedDataAccess);

        var fundLedgerGroup = Assert.Single(accountingView.LedgerGroups, group => group.DisplayName == "FUND-TB");
        Assert.Equal(sharedDataAccess, fundLedgerGroup.SharedDataAccess);
        Assert.Equal(sharedDataAccess, accountingView.SharedDataAccess);
    }

    [Fact]
    public async Task GovernanceViews_PreserveShape_WhenSharedDataAccessIsUnavailable()
    {
        var sharedDataAccess = CreateSharedDataAccess(
            isSecurityMasterAvailable: false,
            hasHistoricalPrices: false,
            lastBackfillRunSucceeded: false);
        var fixture = await CreateHybridFixtureAsync(
            sharedDataAccessService: new FakeGovernanceSharedDataAccessService(sharedDataAccess));

        var advisoryView = await fixture.StructureService.GetAdvisoryViewAsync(
            new AdvisoryStructureQuery(fixture.AdvisoryBusinessId));

        Assert.NotNull(advisoryView);
        var advisoryAccount = advisoryView!.Clients[0].Accounts[0];
        Assert.NotNull(advisoryAccount.SharedDataAccess);
        Assert.False(advisoryAccount.SharedDataAccess!.SecurityMaster.IsAvailable);
        Assert.False(advisoryAccount.SharedDataAccess.HistoricalPrices.HasStoredData);
        Assert.False(advisoryAccount.SharedDataAccess.Backfill.LastRunSucceeded);
    }

    [Fact]
    public async Task GetAccountingViewAsync_WithCancelledToken_ThrowsOperationCanceledException()
    {
        var fixture = await CreateHybridFixtureAsync(
            sharedDataAccessService: new FakeGovernanceSharedDataAccessService(CreateSharedDataAccess()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.StructureService.GetAccountingViewAsync(
            new AccountingStructureQuery(BusinessId: fixture.FundBusinessId),
            cts.Token));
    }

    [Fact]
    public async Task GetFundStructureGraphAsync_ReturnsCompatibilityGraphWithoutOrganizationNodes()
    {
        var fixture = await CreateHybridFixtureAsync();

        var graph = await fixture.StructureService.GetFundStructureGraphAsync(
            new FundStructureQuery(FundId: fixture.FundId));

        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Fund);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Sleeve);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Vehicle);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Entity);
        Assert.Contains(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Account);
        Assert.DoesNotContain(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Organization);
        Assert.DoesNotContain(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Business);
        Assert.DoesNotContain(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.Client);
        Assert.DoesNotContain(graph.Nodes, node => node.Kind == FundStructureNodeKindDto.InvestmentPortfolio);
    }

    [Fact]
    public async Task HybridGovernanceGraph_PersistsAcrossRestart()
    {
        var tempDirectory = CreateTempDirectory();
        var accountPersistencePath = Path.Combine(tempDirectory, "fund-accounts.json");
        var structurePersistencePath = Path.Combine(tempDirectory, "fund-structure.json");

        try
        {
            var fixture = await CreateHybridFixtureAsync(accountPersistencePath, structurePersistencePath);

            var reloadedAccountService = new InMemoryFundAccountService(accountPersistencePath);
            var reloadedStructureService = CreateStructureService(reloadedAccountService, structurePersistencePath);

            var organizationGraph = await reloadedStructureService.GetOrganizationStructureAsync(
                new OrganizationStructureQuery(OrganizationId: fixture.OrganizationId));
            var advisoryView = await reloadedStructureService.GetAdvisoryViewAsync(
                new AdvisoryStructureQuery(fixture.AdvisoryBusinessId));
            var fundView = await reloadedStructureService.GetFundOperatingViewAsync(
                new FundOperatingStructureQuery(fixture.FundBusinessId));
            var accountingView = await reloadedStructureService.GetAccountingViewAsync(
                new AccountingStructureQuery(BusinessId: fixture.FundBusinessId));

            Assert.Single(organizationGraph.Organizations);
            Assert.Equal(2, organizationGraph.Businesses.Count);
            Assert.Equal(4, organizationGraph.Accounts.Count);

            Assert.NotNull(advisoryView);
            Assert.Single(advisoryView!.Clients);
            Assert.Single(advisoryView.Clients[0].Accounts);
            Assert.Equal(fixture.AdvisoryAccountId, advisoryView.Clients[0].Accounts[0].AccountId);

            Assert.NotNull(fundView);
            Assert.Single(fundView!.Funds);
            Assert.Single(fundView.Funds[0].Sleeves);
            Assert.Single(fundView.Funds[0].Vehicles);
            Assert.Equal(fixture.FundAccountId, fundView.Funds[0].Accounts[0].AccountId);

            Assert.Contains(accountingView.LedgerGroups, group =>
                group.DisplayName == "FUND-TB"
                && group.AccountIds.Contains(fixture.FundAccountId));
            Assert.Contains(accountingView.LedgerGroups, group =>
                group.DisplayName == "SLEEVE-TB"
                && group.AccountIds.Contains(fixture.SleeveAccountId));
            Assert.Contains(accountingView.LedgerGroups, group =>
                group.DisplayName == "VEHICLE-TB"
                && group.AccountIds.Contains(fixture.VehicleAccountId));
        }
        finally
        {
            DeleteDirectory(tempDirectory);
        }
    }

    [Fact]
    public async Task CreateOrganizationAsync_UnderConcurrentWriteLoad_PersistsConsistentStateAcrossReload()
    {
        var tempDirectory = CreateTempDirectory();
        var structurePersistencePath = Path.Combine(tempDirectory, "fund-structure-concurrency.json");
        var now = new DateTimeOffset(2026, 05, 01, 12, 0, 0, TimeSpan.Zero);

        try
        {
            var structureService = CreateStructureService(persistencePath: structurePersistencePath);
            var organizations = Enumerable.Range(1, 12)
                .Select(index => (
                    OrganizationId: Guid.NewGuid(),
                    Code: $"ORG-CONC-{index:000}",
                    Name: $"Concurrent Org {index:000}"))
                .ToArray();

            var createTasks = organizations.Select(organization =>
                structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
                    organization.OrganizationId,
                    organization.Code,
                    organization.Name,
                    "USD",
                    now,
                    "concurrency-test")));

            await Task.WhenAll(createTasks);

            foreach (var organization in organizations)
            {
                var graph = await structureService.GetOrganizationStructureAsync(new OrganizationStructureQuery(organization.OrganizationId));
                Assert.Single(graph.Organizations);
                Assert.Equal(organization.OrganizationId, graph.Organizations[0].OrganizationId);
                Assert.Equal(organization.Code, graph.Organizations[0].Code);
            }

            var reloadedService = CreateStructureService(
                accountService: new InMemoryFundAccountService(),
                persistencePath: structurePersistencePath);

            foreach (var organization in organizations)
            {
                var graph = await reloadedService.GetOrganizationStructureAsync(new OrganizationStructureQuery(organization.OrganizationId));
                Assert.Single(graph.Organizations);
                Assert.Equal(organization.OrganizationId, graph.Organizations[0].OrganizationId);
                Assert.Equal(organization.Code, graph.Organizations[0].Code);
            }
        }
        finally
        {
            DeleteDirectory(tempDirectory);
        }
    }

    private static InMemoryFundStructureService CreateStructureService(
        InMemoryFundAccountService? accountService = null,
        string? persistencePath = null,
        IGovernanceSharedDataAccessService? sharedDataAccessService = null,
        ISecurityMasterQueryService? securityMasterQueryService = null) =>
        new(accountService ?? new InMemoryFundAccountService(), sharedDataAccessService, securityMasterQueryService, persistencePath);

    private static async Task<HybridFixture> CreateHybridFixtureAsync(
        string? accountPersistencePath = null,
        string? structurePersistencePath = null,
        IGovernanceSharedDataAccessService? sharedDataAccessService = null,
        ISecurityMasterQueryService? securityMasterQueryService = null)
    {
        var accountService = new InMemoryFundAccountService(accountPersistencePath);
        var structureService = CreateStructureService(accountService, structurePersistencePath, sharedDataAccessService, securityMasterQueryService);
        var now = new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero);

        var organizationId = Guid.NewGuid();
        var advisoryBusinessId = Guid.NewGuid();
        var fundBusinessId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var fundId = Guid.NewGuid();
        var sleeveId = Guid.NewGuid();
        var entityId = Guid.NewGuid();
        var vehicleId = Guid.NewGuid();
        var advisoryPortfolioId = Guid.NewGuid();
        var directFundPortfolioId = Guid.NewGuid();
        var sleevePortfolioId = Guid.NewGuid();
        var vehiclePortfolioId = Guid.NewGuid();

        await structureService.CreateOrganizationAsync(new CreateOrganizationRequest(
            organizationId,
            "ORG-001",
            "Meridian Platform",
            "USD",
            now,
            "test"));

        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            advisoryBusinessId,
            organizationId,
            BusinessKindDto.FinancialAdvisor,
            "ADV-001",
            "Meridian Advisory",
            "USD",
            now,
            "test"));

        await structureService.CreateBusinessAsync(new CreateBusinessRequest(
            fundBusinessId,
            organizationId,
            BusinessKindDto.FundManager,
            "FUND-OPS-001",
            "Meridian Funds",
            "USD",
            now,
            "test"));

        await structureService.CreateClientAsync(new CreateClientRequest(
            clientId,
            advisoryBusinessId,
            "CLIENT-001",
            "Acme Family Office",
            "USD",
            now,
            "test"));

        await structureService.CreateFundAsync(new CreateFundRequest(
            fundId,
            "FUND-001",
            "Meridian Credit Fund",
            "USD",
            now,
            "test",
            BusinessId: fundBusinessId));

        await structureService.CreateLegalEntityAsync(new CreateLegalEntityRequest(
            entityId,
            LegalEntityTypeDto.Vehicle,
            "ENTITY-001",
            "Meridian SPV I",
            "DE",
            "USD",
            now,
            "test"));

        await structureService.CreateSleeveAsync(new CreateSleeveRequest(
            sleeveId,
            fundId,
            "SLEEVE-001",
            "Opportunistic Sleeve",
            now,
            "test"));

        await structureService.CreateVehicleAsync(new CreateVehicleRequest(
            vehicleId,
            fundId,
            entityId,
            "VEHICLE-001",
            "Meridian SPV I",
            "USD",
            now,
            "test"));

        await structureService.CreateInvestmentPortfolioAsync(new CreateInvestmentPortfolioRequest(
            advisoryPortfolioId,
            advisoryBusinessId,
            "PORT-ADV-001",
            "Acme Core Portfolio",
            "USD",
            now,
            "test",
            ClientId: clientId));

        await structureService.CreateInvestmentPortfolioAsync(new CreateInvestmentPortfolioRequest(
            directFundPortfolioId,
            fundBusinessId,
            "PORT-FUND-001",
            "Fund Core Book",
            "USD",
            now,
            "test",
            FundId: fundId));

        await structureService.CreateInvestmentPortfolioAsync(new CreateInvestmentPortfolioRequest(
            sleevePortfolioId,
            fundBusinessId,
            "PORT-SLEEVE-001",
            "Sleeve Book",
            "USD",
            now,
            "test",
            SleeveId: sleeveId));

        await structureService.CreateInvestmentPortfolioAsync(new CreateInvestmentPortfolioRequest(
            vehiclePortfolioId,
            fundBusinessId,
            "PORT-VEHICLE-001",
            "Vehicle Book",
            "USD",
            now,
            "test",
            VehicleId: vehicleId,
            EntityId: entityId));

        var advisoryAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Brokerage,
            AccountCode: "ADV-ACCT-001",
            DisplayName: "Acme Advisory Custody",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            PortfolioId: advisoryPortfolioId.ToString("D"),
            LedgerReference: "ADVISORY-TB"));

        var fundAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Custody,
            AccountCode: "FUND-ACCT-001",
            DisplayName: "Fund Core Custody",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            FundId: fundId,
            PortfolioId: directFundPortfolioId.ToString("D"),
            LedgerReference: "FUND-TB"));

        var sleeveAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Custody,
            AccountCode: "SLEEVE-ACCT-001",
            DisplayName: "Sleeve Custody",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            SleeveId: sleeveId,
            PortfolioId: sleevePortfolioId.ToString("D"),
            LedgerReference: "SLEEVE-TB"));

        var vehicleAccount = await accountService.CreateAccountAsync(new CreateAccountRequest(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "VEHICLE-ACCT-001",
            DisplayName: "Vehicle Operating Cash",
            BaseCurrency: "USD",
            EffectiveFrom: now,
            CreatedBy: "test",
            EntityId: entityId,
            VehicleId: vehicleId,
            PortfolioId: vehiclePortfolioId.ToString("D"),
            LedgerReference: "VEHICLE-TB"));

        await structureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            directFundPortfolioId,
            fundAccount.AccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        await structureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            sleevePortfolioId,
            sleeveAccount.AccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        await structureService.LinkNodesAsync(new LinkFundStructureNodesRequest(
            Guid.NewGuid(),
            vehiclePortfolioId,
            vehicleAccount.AccountId,
            OwnershipRelationshipTypeDto.Operates,
            now,
            "test"));

        return new HybridFixture(
            accountService,
            structureService,
            organizationId,
            advisoryBusinessId,
            fundBusinessId,
            fundId,
            sleeveId,
            advisoryPortfolioId,
            directFundPortfolioId,
            sleevePortfolioId,
            vehiclePortfolioId,
            advisoryAccount.AccountId,
            fundAccount.AccountId,
            sleeveAccount.AccountId,
            vehicleAccount.AccountId);
    }

    private sealed record HybridFixture(
        InMemoryFundAccountService AccountService,
        InMemoryFundStructureService StructureService,
        Guid OrganizationId,
        Guid AdvisoryBusinessId,
        Guid FundBusinessId,
        Guid FundId,
        Guid SleeveId,
        Guid AdvisoryPortfolioId,
        Guid DirectFundPortfolioId,
        Guid SleevePortfolioId,
        Guid VehiclePortfolioId,
        Guid AdvisoryAccountId,
        Guid FundAccountId,
        Guid SleeveAccountId,
        Guid VehicleAccountId);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "MeridianFundStructureTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static FundStructureSharedDataAccessDto CreateSharedDataAccess(
        bool isSecurityMasterAvailable = true,
        bool hasHistoricalPrices = true,
        bool lastBackfillRunSucceeded = true)
        => new(
            new SecurityMasterAccessSummaryDto(
                IsAvailable: isSecurityMasterAvailable,
                AvailabilityDescription: isSecurityMasterAvailable
                    ? "Security Master is available."
                    : "Security Master is unavailable in tests.",
                InstrumentDefinitionsAccessible: isSecurityMasterAvailable,
                EconomicDefinitionsAccessible: isSecurityMasterAvailable,
                TradingParametersAccessible: isSecurityMasterAvailable),
            new HistoricalPriceAccessSummaryDto(
                IsAvailable: true,
                HasStoredData: hasHistoricalPrices,
                AvailableSymbolCount: hasHistoricalPrices ? 2 : 0,
                SampleSymbols: hasHistoricalPrices ? ["AAPL", "MSFT"] : [],
                AvailabilityDescription: hasHistoricalPrices
                    ? "Historical price data is available for 2 symbol(s)."
                    : "Historical price query service is available but no stored symbols were found."),
            new BackfillAccessSummaryDto(
                IsAvailable: true,
                IsActive: false,
                ProviderCount: 2,
                LastProvider: "stooq",
                LastFrom: new DateOnly(2026, 01, 01),
                LastTo: new DateOnly(2026, 04, 07),
                LastCompletedUtc: new DateTimeOffset(2026, 04, 07, 18, 0, 0, TimeSpan.Zero),
                LastRunSucceeded: lastBackfillRunSucceeded,
                SymbolCheckpointCount: hasHistoricalPrices ? 2 : 0,
                SymbolBarCountCount: hasHistoricalPrices ? 2 : 0,
                AvailabilityDescription: "Backfill services are available with 2 configured provider(s)."));

    private static SecurityEconomicDefinitionRecord CreateEconomicDefinition(
        Guid securityId,
        string displayName,
        string assetClass,
        string typeName,
        string currency,
        object economicTerms)
        => new(
            securityId,
            assetClass,
            AssetFamily: null,
            SubType: typeName,
            TypeName: typeName,
            IssuerType: null,
            RiskCountry: "US",
            Status: SecurityStatusDto.Active,
            DisplayName: displayName,
            Currency: currency,
            Classification: JsonSerializer.SerializeToElement(new
            {
                assetClass,
                typeName
            }),
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName,
                currency
            }),
            EconomicTerms: JsonSerializer.SerializeToElement(economicTerms),
            Provenance: JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "test",
                asOf = new DateTimeOffset(2026, 04, 07, 0, 0, 0, TimeSpan.Zero)
            }),
            Version: 1,
            EffectiveFrom: new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null,
            Identifiers:
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, displayName, true, new DateTimeOffset(2026, 01, 01, 0, 0, 0, TimeSpan.Zero), null, null)
            ],
            LegacyAssetClass: assetClass,
            LegacyAssetSpecificTerms: null);

    private sealed class FakeGovernanceSharedDataAccessService : IGovernanceSharedDataAccessService
    {
        private readonly FundStructureSharedDataAccessDto _sharedDataAccess;

        public FakeGovernanceSharedDataAccessService(FundStructureSharedDataAccessDto sharedDataAccess)
        {
            _sharedDataAccess = sharedDataAccess;
        }

        public Task<FundStructureSharedDataAccessDto> GetSharedDataAccessAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_sharedDataAccess);
        }
    }

    private sealed class FakeFundStructureStore : IFundStructureStore
    {
        private readonly Dictionary<Guid, OrganizationSummaryDto> _organizations = new();
        private readonly Dictionary<Guid, BusinessSummaryDto> _businesses = new();
        private readonly Dictionary<Guid, ClientSummaryDto> _clients = new();
        private readonly Dictionary<Guid, FundSummaryDto> _funds = new();
        private readonly Dictionary<Guid, SleeveSummaryDto> _sleeves = new();
        private readonly Dictionary<Guid, VehicleSummaryDto> _vehicles = new();
        private readonly Dictionary<Guid, LegalEntitySummaryDto> _entities = new();
        private readonly Dictionary<Guid, InvestmentPortfolioSummaryDto> _investmentPortfolios = new();
        private readonly Dictionary<Guid, OwnershipLinkDto> _ownershipLinks = new();
        private readonly Dictionary<Guid, FundStructureAssignmentDto> _assignments = new();
        private readonly HashSet<Guid> _linkedAccountIds = [];

        public int PointReadCount { get; private set; }
        public int FullSnapshotReadCount { get; private set; }

        public Task UpsertOrganizationAsync(OrganizationSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _organizations[dto.OrganizationId] = dto;
            return Task.CompletedTask;
        }

        public Task<OrganizationSummaryDto?> GetOrganizationAsync(Guid organizationId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _organizations.TryGetValue(organizationId, out var organization);
            return Task.FromResult(organization);
        }

        public Task<IReadOnlyList<OrganizationSummaryDto>> GetAllOrganizationsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<OrganizationSummaryDto>>(_organizations.Values.ToList());
        }

        public Task UpsertBusinessAsync(BusinessSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _businesses[dto.BusinessId] = dto;
            return Task.CompletedTask;
        }

        public Task<BusinessSummaryDto?> GetBusinessAsync(Guid businessId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _businesses.TryGetValue(businessId, out var business);
            return Task.FromResult(business);
        }

        public Task<IReadOnlyList<BusinessSummaryDto>> GetAllBusinessesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<BusinessSummaryDto>>(_businesses.Values.ToList());
        }

        public Task UpsertClientAsync(ClientSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _clients[dto.ClientId] = dto;
            return Task.CompletedTask;
        }

        public Task<ClientSummaryDto?> GetClientAsync(Guid clientId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _clients.TryGetValue(clientId, out var client);
            return Task.FromResult(client);
        }

        public Task<IReadOnlyList<ClientSummaryDto>> GetAllClientsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<ClientSummaryDto>>(_clients.Values.ToList());
        }

        public Task UpsertFundAsync(FundSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _funds[dto.FundId] = dto;
            return Task.CompletedTask;
        }

        public Task<FundSummaryDto?> GetFundAsync(Guid fundId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _funds.TryGetValue(fundId, out var fund);
            return Task.FromResult(fund);
        }

        public Task<IReadOnlyList<FundSummaryDto>> GetAllFundsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<FundSummaryDto>>(_funds.Values.ToList());
        }

        public Task UpsertSleeveAsync(SleeveSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _sleeves[dto.SleeveId] = dto;
            return Task.CompletedTask;
        }

        public Task<SleeveSummaryDto?> GetSleeveAsync(Guid sleeveId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _sleeves.TryGetValue(sleeveId, out var sleeve);
            return Task.FromResult(sleeve);
        }

        public Task<IReadOnlyList<SleeveSummaryDto>> GetAllSleevesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<SleeveSummaryDto>>(_sleeves.Values.ToList());
        }

        public Task UpsertVehicleAsync(VehicleSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _vehicles[dto.VehicleId] = dto;
            return Task.CompletedTask;
        }

        public Task<VehicleSummaryDto?> GetVehicleAsync(Guid vehicleId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _vehicles.TryGetValue(vehicleId, out var vehicle);
            return Task.FromResult(vehicle);
        }

        public Task<IReadOnlyList<VehicleSummaryDto>> GetAllVehiclesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<VehicleSummaryDto>>(_vehicles.Values.ToList());
        }

        public Task UpsertLegalEntityAsync(LegalEntitySummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _entities[dto.EntityId] = dto;
            return Task.CompletedTask;
        }

        public Task<LegalEntitySummaryDto?> GetLegalEntityAsync(Guid entityId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _entities.TryGetValue(entityId, out var entity);
            return Task.FromResult(entity);
        }

        public Task<IReadOnlyList<LegalEntitySummaryDto>> GetAllLegalEntitiesAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<LegalEntitySummaryDto>>(_entities.Values.ToList());
        }

        public Task UpsertInvestmentPortfolioAsync(InvestmentPortfolioSummaryDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _investmentPortfolios[dto.InvestmentPortfolioId] = dto;
            return Task.CompletedTask;
        }

        public Task<InvestmentPortfolioSummaryDto?> GetInvestmentPortfolioAsync(Guid portfolioId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            PointReadCount++;
            _investmentPortfolios.TryGetValue(portfolioId, out var portfolio);
            return Task.FromResult(portfolio);
        }

        public Task<IReadOnlyList<InvestmentPortfolioSummaryDto>> GetAllInvestmentPortfoliosAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<InvestmentPortfolioSummaryDto>>(_investmentPortfolios.Values.ToList());
        }

        public Task UpsertOwnershipLinkAsync(OwnershipLinkDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _ownershipLinks[dto.OwnershipLinkId] = dto;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OwnershipLinkDto>> GetAllOwnershipLinksAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<OwnershipLinkDto>>(_ownershipLinks.Values.ToList());
        }

        public Task UpsertAssignmentAsync(FundStructureAssignmentDto dto, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _assignments[dto.AssignmentId] = dto;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<FundStructureAssignmentDto>> GetAllAssignmentsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<FundStructureAssignmentDto>>(_assignments.Values.ToList());
        }

        public Task UpsertLinkedAccountIdAsync(Guid accountId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            _linkedAccountIds.Add(accountId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Guid>> GetAllLinkedAccountIdsAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            FullSnapshotReadCount++;
            return Task.FromResult<IReadOnlyList<Guid>>(_linkedAccountIds.ToList());
        }
    }

    private sealed class FakeSecurityMasterQueryService : ISecurityMasterQueryService
    {
        private readonly IReadOnlyDictionary<Guid, SecurityEconomicDefinitionRecord> _economicDefinitions;
        private readonly IReadOnlyDictionary<Guid, IReadOnlyList<CorporateActionDto>> _corporateActionsBySecurity;

        public FakeSecurityMasterQueryService(
            IReadOnlyList<SecurityEconomicDefinitionRecord>? economicDefinitions = null,
            IReadOnlyDictionary<Guid, IReadOnlyList<CorporateActionDto>>? corporateActionsBySecurity = null)
        {
            _economicDefinitions = (economicDefinitions ?? [])
                .ToDictionary(static definition => definition.SecurityId);
            _corporateActionsBySecurity = corporateActionsBySecurity ?? new Dictionary<Guid, IReadOnlyList<CorporateActionDto>>();
        }

        public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<SecurityDetailDto?>(null);

        public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default)
            => Task.FromResult<SecurityDetailDto?>(null);

        public Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null)
            => Task.FromResult<SecurityDetailDto?>(null);

        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecuritySummaryDto>>([]);

        public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityMasterEventEnvelope>>([]);

        public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult(_economicDefinitions.TryGetValue(securityId, out var definition) ? definition : null);

        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
            => Task.FromResult<TradingParametersDto?>(null);

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult(_corporateActionsBySecurity.TryGetValue(securityId, out var actions) ? actions : []);

        public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<PreferredEquityTermsDto?>(null);

        public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<ConvertibleEquityTermsDto?>(null);
    }
}
