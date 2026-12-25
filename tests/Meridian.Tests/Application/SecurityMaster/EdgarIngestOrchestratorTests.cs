using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.Storage.EntityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Tests.Application.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class EdgarIngestOrchestratorTests
{
    [Fact]
    public async Task IngestAsync_DryRun_DoesNotWriteStoreOrSecurityMaster()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var store = new FakeEdgarStore();
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, store, new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(
            new EdgarIngestRequest(MaxFilers: 1, DryRun: true) { InitiatedBy = "ops.edgar" },
            CancellationToken.None);

        result.SecuritiesCreated.Should().Be(1);
        result.TickerAssociationsStored.Should().Be(0);
        store.TickerAssociationsSaved.Should().Be(0);
        store.FilersSaved.Should().Be(0);
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_NoTickerFiler_DoesNotCreateSecurity()
    {
        var provider = new FakeEdgarProvider
        {
            Associations =
            [
                new EdgarTickerAssociation("0000000001", "", "Private Filer", null, null, null, null, "fixture")
            ],
            Filers =
            [
                new EdgarFilerRecord(
                    "0000000001",
                    "Private Filer",
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    [],
                    [],
                    [],
                    [],
                    [],
                    DateTimeOffset.UtcNow)
            ]
        };
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.SecuritiesCreated.Should().Be(0);
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_TickerBackedCompany_CreatesSecurityWithCikIdentifier()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.SecuritiesCreated.Should().Be(1);
        service.CreatedRequests.Should().ContainSingle();
        var request = service.CreatedRequests[0];
        request.Identifiers.Should().Contain(id =>
            id.Kind == SecurityIdentifierKind.Cik &&
            id.Value == "0000789019" &&
            id.Provider == "edgar");
        request.Identifiers.Should().Contain(id =>
            id.Kind == SecurityIdentifierKind.Ticker &&
            id.Value == "MSFT" &&
            id.Provider == "edgar");
        request.Identifiers.Should().NotContain(id => id.Kind == SecurityIdentifierKind.Cusip);
        request.SecurityId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task IngestAsync_IncludeXbrl_EnrichesSecurityCreateWithSecuritySpecificSnapshot()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(
            new EdgarIngestRequest(MaxFilers: 1, IncludeXbrl: true) { InitiatedBy = "ops.edgar" },
            CancellationToken.None);

        result.FactsStored.Should().Be(1);
        var request = service.CreatedRequests.Single();
        request.AssetSpecificTerms.GetProperty("shareClass").GetString().Should().Contain("Common stock");
        SecurityTermsEnvelope.GetDeclaredFormat(request.AssetSpecificTerms).Should().Be(
            SecurityTermsFormats.Flat, "every flat writer stamps the payload family so the store never classifies it by shape");
        SecurityTermsEnvelope.ResolveAssetClassTermsVersion(request.AssetSpecificTerms)
            .Should().Be(SecurityAssetClassCatalog.GetOrDefault(request.AssetClass).TermsVersion);
        request.Reason.Should().Contain("securityTitle=Common stock");
        request.Reason.Should().Contain("publicFloat=2400000000000");
    }

    [Fact]
    public async Task IngestAsync_IncludeFilingDocuments_StoresDebtAndFundSecurityData()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var store = new FakeEdgarStore();
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, store, new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(
            new EdgarIngestRequest(MaxFilers: 1, IncludeFilingDocuments: true) { InitiatedBy = "ops.edgar" },
            CancellationToken.None);

        result.SecurityDataStored.Should().Be(1);
        store.SecurityDataSaved.Should().Be(1);
        store.LastSecurityData!.DebtOfferings.Should().ContainSingle(o => o.Cusip == "594918BN3");
        store.LastSecurityData.FundHoldings.Should().ContainSingle(h => h.Cusip == "037833100");
    }

    [Fact]
    public async Task IngestAsync_LegacyEdgarCikRecord_AmendsInsteadOfCreating()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var existing = CreateSecurityDetail(
            Guid.NewGuid(),
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.ProviderSymbol,
                    "0000789019",
                    false,
                    DateTimeOffset.UtcNow.AddDays(-1),
                    Provider: "edgar-cik")
            ]);

        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.ProviderSymbol, "0000789019", "edgar-cik");
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), query, service);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.SecuritiesCreated.Should().Be(0);
        result.SecuritiesAmended.Should().Be(1);
        service.CreatedRequests.Should().BeEmpty();
        service.AmendRequests.Should().ContainSingle();
        service.AmendRequests[0].IdentifiersToAdd.Should().Contain(id => id.Kind == SecurityIdentifierKind.Cik);
    }

    [Fact]
    public async Task IngestAsync_SiblingShareClassSharingTheCik_CreatesItsOwnSecurity()
    {
        // ADR-033: the CIK names the issuer. A security of the same issuer that already has its own
        // ticker is a different share class, so the new ticker must not be attached to it.
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var sibling = CreateSecurityDetail(
            Guid.NewGuid(),
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "MSFTB", true, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar"),
                new SecurityIdentifierDto(SecurityIdentifierKind.Cik, "0000789019", false, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar")
            ]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(sibling, SecurityIdentifierKind.Cik, "0000789019", "edgar");
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), query, service);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.SecuritiesCreated.Should().Be(1);
        result.SecuritiesAmended.Should().Be(0);
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Single().SecurityId.Should().NotBe(sibling.SecurityId);
    }

    [Fact]
    public async Task IngestAsync_CikClaimedByMoreThanOneSecurity_DoesNotPickOne()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var cikOnly = CreateSecurityDetail(
            Guid.NewGuid(),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Cik, "0000789019", false, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar")]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(cikOnly, SecurityIdentifierKind.Cik, "0000789019", "edgar");
        var resolver = new FakeSecurityResolver(new SecurityCanonicalResolution(
            SecurityResolutionStatus.Ambiguous, null, [cikOnly.SecurityId, Guid.NewGuid()]));
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), query, service, resolver: resolver);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.SecuritiesCreated.Should().Be(1);
        service.AmendRequests.Should().BeEmpty("an ambiguous CIK never chooses a security");
    }

    [Theory]
    [InlineData(SecurityIdentifierKind.Cik, "vendor", "0000000123", false)]
    [InlineData(SecurityIdentifierKind.Cik, "edgar", "0000000123", true)]
    [InlineData(SecurityIdentifierKind.ProviderSymbol, "EDGAR-CIK", "123", false)]
    [InlineData(SecurityIdentifierKind.ProviderSymbol, "edgar-series", "S1", false)]
    [InlineData(SecurityIdentifierKind.ProviderSymbol, "edgar-class", "C1", false)]
    public async Task IngestAsync_RecycledTickerWithContradictoryEvidence_ReportsBeforeAnyMasterWrite(
        SecurityIdentifierKind kind, string source, string value, bool dryRun)
    {
        var provider = new FakeEdgarProvider
        {
            Associations = [new("0000789019", "MSFT", "Fund", null, "S2", "C2", "Fund", "fixture")]
        };
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        var existing = CreateSecurityDetail(Guid.NewGuid(),
        [
            new(SecurityIdentifierKind.Ticker, "MSFT", true, yesterday, Provider: "edgar"),
            new(kind, value, false, yesterday, Provider: source)
        ]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "MSFT", "edgar");
        var service = new FakeSecurityMasterService();
        var entities = new InMemoryEntityMasterStore();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), query, service, entities);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1, DryRun: dryRun) { InitiatedBy = "ops.edgar" });

        result.Errors.Should().ContainSingle().Which.Should().Contain(existing.SecurityId.ToString()).And.Contain("ticker reuse");
        result.SecuritiesSkipped.Should().Be(1);
        result.SecuritiesAmended.Should().Be(0);
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Should().BeEmpty();
        (await entities.FindByCikAsync("789019")).Should().BeNull();
    }

    [Fact]
    public async Task IngestAsync_TwoDifferentIssuersInOneFeed_NoFirstWriterWins()
    {
        var provider = new FakeEdgarProvider
        {
            Associations =
            [
                new("0000789019", "MSFT", "First", null, null, null, null, "fixture"),
                new("0000000123", "msft", "Second", null, null, null, null, "fixture")
            ]
        };
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 2) { InitiatedBy = "ops.edgar" });

        result.SecuritiesSkipped.Should().Be(2);
        result.Errors.Should().HaveCount(2).And.OnlyContain(e => e.Contains("conflicting EDGAR ticker"));
        service.CreatedRequests.Should().BeEmpty();
        service.AmendRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_TickerRetiredBetweenResolutionAndDetailRead_RefusesDryRun()
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        var existing = CreateSecurityDetail(Guid.NewGuid(),
        [
            new(SecurityIdentifierKind.Ticker, "MSFT", true, yesterday.AddDays(-1), yesterday, "edgar"),
            new(SecurityIdentifierKind.Ticker, "OTHER", true, yesterday, Provider: "edgar")
        ]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "OTHER", null);
        var resolver = new FakeSecurityResolver(SecurityCanonicalResolution.Resolve(existing.SecurityId), SecurityIdentifierKind.Ticker);
        var orchestrator = CreateOrchestrator(FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, new FakeSecurityMasterService(), resolver: resolver);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1, DryRun: true) { InitiatedBy = "ops.edgar" });

        result.SecuritiesSkipped.Should().Be(1);
        result.Errors.Should().ContainSingle().Which.Should().Contain("no longer has that active ticker");
        result.SecuritiesAmended.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IngestAsync_ExpiredCikOnlyRecord_CannotGainATickerOnRetriedLookup(bool dryRun)
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        var prior = CreateSecurityDetail(Guid.NewGuid(),
            [new(SecurityIdentifierKind.Cik, "0000789019", false, yesterday.AddDays(-1), yesterday, "edgar")]);
        var newOwner = CreateSecurityDetail(Guid.NewGuid(),
            [new(SecurityIdentifierKind.Cik, "0000789019", false, yesterday, Provider: "edgar")]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(prior, SecurityIdentifierKind.InternalCode, "prior", null);
        query.AddIdentifier(newOwner, SecurityIdentifierKind.Cik, "0000789019", "edgar");
        var resolver = new FakeSecurityResolver(SecurityCanonicalResolution.Resolve(prior.SecurityId));
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, service, resolver: resolver);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1, DryRun: dryRun) { InitiatedBy = "ops.edgar" });

        result.Errors.Should().ContainSingle().Which.Should().Contain("no longer has that active CIK");
        result.SecuritiesSkipped.Should().Be(1);
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_AmbiguousCanonicalTicker_DoesNotPickTheEdgarClaim()
    {
        var existing = CreateSecurityDetail(Guid.NewGuid(),
            [new(SecurityIdentifierKind.Ticker, "MSFT", true, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar")]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "MSFT", "edgar");
        var resolver = new FakeSecurityResolver(new SecurityCanonicalResolution(
            SecurityResolutionStatus.Ambiguous, null, [existing.SecurityId, Guid.NewGuid()]), SecurityIdentifierKind.Ticker);
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, service, resolver: resolver);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" });

        result.Errors.Should().ContainSingle().Which.Should().Contain("Ambiguous");
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_CanonicalTickerAndPaddedCikFromAnotherFeed_DoNotDuplicateIdentifiers()
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        var existing = CreateSecurityDetail(Guid.NewGuid(),
        [
            new(SecurityIdentifierKind.Ticker, "MSFT", true, yesterday, Provider: "other"),
            new(SecurityIdentifierKind.Cik, "123", false, yesterday.AddDays(-1), yesterday, "edgar"),
            new(SecurityIdentifierKind.Cik, "789019", false, yesterday, Provider: "other")
        ]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "MSFT", "other");
        var resolver = new FakeSecurityResolver(SecurityCanonicalResolution.Resolve(existing.SecurityId), SecurityIdentifierKind.Ticker);
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, service, resolver: resolver);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" });

        result.Errors.Should().BeEmpty();
        result.SecuritiesSkipped.Should().Be(1);
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestAsync_ExistingIssuerLinkWithoutSecurityCik_RequiresReviewBeforeEnrichment()
    {
        var existing = CreateSecurityDetail(Guid.NewGuid(),
            [new(SecurityIdentifierKind.Ticker, "MSFT", true, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar")]);
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "MSFT", "edgar");
        var entities = new InMemoryEntityMasterStore();
        var original = await entities.CreateEntityAsync(new CreateLegalEntityRequest("Original", null, "123", null), "steward");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await entities.LinkIssuerAsync(existing.SecurityId, original.EntityId, today.AddDays(-30), "steward");
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, service, entities);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" });

        result.Errors.Should().ContainSingle().Which.Should().Contain(original.EntityId.ToString());
        result.IssuersLinked.Should().Be(0);
        service.AmendRequests.Should().BeEmpty();
        service.CreatedRequests.Should().BeEmpty();
        (await entities.GetIssuerAsync(existing.SecurityId, today))!.IssuerEntityId.Should().Be(original.EntityId);
        (await entities.FindByCikAsync("789019")).Should().BeNull();
    }

    [Fact]
    public async Task IngestAsync_LinksTheIssuerByCik_AndDoesNotRelinkOnTheNextRun()
    {
        var provider = FakeEdgarProvider.WithTickerBackedCompany();
        var entityMaster = new Meridian.Storage.EntityMaster.InMemoryEntityMasterStore();
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(provider, new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service, entityMaster);

        var first = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);
        var second = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        first.IssuersLinked.Should().Be(1);
        second.IssuersLinked.Should().Be(0, "the security is already linked to the same issuer");
        var issuer = await entityMaster.FindByCikAsync("789019");
        issuer.Should().NotBeNull();
        issuer!.Cik.Should().Be("0000789019");
        var link = await entityMaster.GetIssuerAsync(service.CreatedRequests[0].SecurityId, DateOnly.FromDateTime(DateTime.UtcNow));
        link.Should().NotBeNull();
        link!.IssuerEntityId.Should().Be(issuer.EntityId);
    }

    [Fact]
    public async Task IngestAsync_DryRun_LinksNoIssuer()
    {
        var entityMaster = new Meridian.Storage.EntityMaster.InMemoryEntityMasterStore();
        var orchestrator = CreateOrchestrator(
            FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), new FakeSecurityMasterQueryService(), new FakeSecurityMasterService(), entityMaster);

        var result = await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1, DryRun: true) { InitiatedBy = "ops.edgar" }, CancellationToken.None);

        result.IssuersLinked.Should().Be(0);
        (await entityMaster.FindByCikAsync("0000789019")).Should().BeNull();
    }

    [Fact]
    public async Task IngestAsync_RecordsWhoStartedTheRun_AndRefusesAnAnonymousWrite()
    {
        var service = new FakeSecurityMasterService();
        var orchestrator = CreateOrchestrator(
            FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), new FakeSecurityMasterQueryService(), service);

        await FluentActions.Invoking(() => orchestrator.IngestAsync(new EdgarIngestRequest { MaxFilers = 1 }))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*name the person or workload*");
        service.CreatedRequests.Should().BeEmpty();

        await orchestrator.IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = " ops.edgar " });
        var created = service.CreatedRequests.Should().ContainSingle().Which;
        created.UpdatedBy.Should().Be("ops.edgar");
        created.SourceSystem.Should().Be("edgar");
        System.Text.Json.JsonSerializer.Serialize(new EdgarIngestRequest { InitiatedBy = "ops.edgar" })
            .Should().NotContain("ops.edgar", "a request body can neither carry nor claim the initiator");
    }

    [Fact]
    public async Task IngestAsync_UnderTheInstitutionalProfile_StagesNewSecuritiesInsteadOfCreatingThem()
    {
        var service = new FakeSecurityMasterService();
        var revisions = new Meridian.Application.SecurityMaster.InMemorySecurityMasterRevisionStore();
        var orchestrator = Institutional(service, new FakeSecurityMasterQueryService(), revisions);
        var drafts = new List<CreateSecurityRequest>();
        async Task<Guid> Stage(CreateSecurityRequest request, CancellationToken ct)
        {
            drafts.Add(request);
            var draft = await revisions.CreateDraftAsync(request.SecurityId, request.UpdatedBy, SecurityMasterSecurityCreation.FieldPath,
                request.EffectiveFrom, "EDGAR", null, new SecurityMasterRevisionFieldValue("{}"), ct);
            return draft.RevisionId;
        }

        var run = new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" };
        var preview = await orchestrator.IngestAsync(run with { DryRun = true }, Stage, CancellationToken.None);
        var first = await orchestrator.IngestAsync(run, Stage, CancellationToken.None);
        var second = await orchestrator.IngestAsync(run, Stage, CancellationToken.None);
        var unstaffed = await Institutional(service, new FakeSecurityMasterQueryService(), revisions: null).IngestAsync(run);

        (preview.CreationDraftsStaged, first.CreationDraftsStaged, first.SecuritiesCreated).Should().Be((1, 1, 0));
        drafts.Should().ContainSingle().Which.UpdatedBy.Should().Be("ops.edgar");
        (second.CreationDraftsStaged, second.CreationDraftsPending, second.Errors.Count).Should().Be((0, 1, 0));
        unstaffed.CreationsRefused.Should().Be(1);
        unstaffed.Errors.Should().ContainSingle().Which.Should().StartWith("GovernedCreationRequired");
        service.CreatedRequests.Should().BeEmpty();
    }

    // The other ingests refuse a ticker that two open drafts propose, so EDGAR must not add the second one.
    [Fact]
    public async Task IngestAsync_ATickerAnotherFeedProposed_IsNotDraftedASecondTime()
    {
        var revisions = new InMemorySecurityMasterRevisionStore();
        var proposed = Meridian.Tests.SecurityMaster.Workbench.SecurityMasterCreationGateTests.Request("MSFT");
        var draft = await revisions.CreateDraftAsync(proposed.SecurityId, "ops.importer", SecurityMasterSecurityCreation.FieldPath,
            proposed.EffectiveFrom, "file load", null, new SecurityMasterRevisionFieldValue(
                SecurityMasterSecurityCreation.Serialize(new(proposed, null, "file load", "ops.importer"))));
        var staged = 0;
        Task<Guid> Stage(CreateSecurityRequest request, CancellationToken ct)
        {
            staged++;
            return Task.FromResult(Guid.NewGuid());
        }

        var orchestrator = Institutional(new FakeSecurityMasterService(), new FakeSecurityMasterQueryService(), revisions);
        var run = new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" };
        var preview = await orchestrator.IngestAsync(run with { DryRun = true }, Stage, CancellationToken.None);
        var result = await orchestrator.IngestAsync(run, Stage, CancellationToken.None);

        foreach (var outcome in new[] { preview, result })
            (outcome.CreationDraftsStaged, outcome.CreationDraftsPending, outcome.Errors.Count).Should().Be((0, 1, 0));
        staged.Should().Be(0);

        await revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Rejected, "ops.reviewer");
        (await orchestrator.IngestAsync(run, Stage, CancellationToken.None)).CreationDraftsStaged
            .Should().Be(1, "the rejected proposal stated other terms than EDGAR does");
    }

    [Fact]
    public async Task IngestAsync_ATickerAnotherFilerProposed_IsAnErrorToReview()
    {
        var revisions = new InMemorySecurityMasterRevisionStore();
        var proposed = Meridian.Tests.SecurityMaster.Workbench.SecurityMasterCreationGateTests.Request("MSFT");
        proposed = proposed with
        {
            Identifiers = [.. proposed.Identifiers, new SecurityIdentifierDto(SecurityIdentifierKind.Cik, "0000000001", false, proposed.EffectiveFrom)]
        };
        var draft = await revisions.CreateDraftAsync(proposed.SecurityId, "ops.importer", SecurityMasterSecurityCreation.FieldPath,
            proposed.EffectiveFrom, "file load", null, new SecurityMasterRevisionFieldValue(
                SecurityMasterSecurityCreation.Serialize(new(proposed, null, "file load", "ops.importer"))));

        var result = await Institutional(new FakeSecurityMasterService(), new FakeSecurityMasterQueryService(), revisions).IngestAsync(
            new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" }, (_, _) => Task.FromResult(Guid.NewGuid()), CancellationToken.None);

        (result.CreationDraftsStaged, result.CreationDraftsPending).Should().Be((0, 0));
        result.Errors.Should().ContainSingle().Which.Should().Contain($"{draft.RevisionId:D}").And.Contain("different CIK");
    }

    [Fact]
    public async Task IngestAsync_ARejectedDraft_IsNotStagedAgain_UntilTheSourceChanges()
    {
        var revisions = new InMemorySecurityMasterRevisionStore();
        async Task<Guid> Stage(CreateSecurityRequest request, CancellationToken ct)
            => (await revisions.CreateDraftAsync(request.SecurityId, request.UpdatedBy, SecurityMasterSecurityCreation.FieldPath,
                request.EffectiveFrom, "EDGAR", null, new SecurityMasterRevisionFieldValue(
                    SecurityMasterSecurityCreation.Serialize(new(request, null, "EDGAR", request.UpdatedBy))), ct)).RevisionId;
        var source = FakeEdgarProvider.WithTickerBackedCompany();
        var renamed = new FakeEdgarProvider
        {
            Associations = [source.Associations[0] with { Name = "MICROSOFT CORPORATION" }],
            Filers = source.Filers,
            Facts = source.Facts
        };
        var run = new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" };
        Task<EdgarIngestResult> IngestAsync(FakeEdgarProvider provider, bool dryRun = false)
            => Institutional(new FakeSecurityMasterService(), new FakeSecurityMasterQueryService(), revisions, provider)
                .IngestAsync(run with { DryRun = dryRun }, Stage, CancellationToken.None);

        await IngestAsync(source);
        var draft = (await revisions.ListByStatesAsync([SecurityMasterRevisionStateDto.Draft], 10)).Single();
        await revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Rejected, "ops.reviewer");
        var preview = await IngestAsync(source, dryRun: true);
        var rerun = await IngestAsync(source);

        foreach (var result in new[] { preview, rerun })
        {
            (result.CreationDraftsStaged, result.CreationDraftsPending, result.CreationDraftsRejected, result.SecuritiesSkipped, result.Errors.Count)
                .Should().Be((0, 0, 1, 1, 0));
        }

        (await revisions.ListBySecurityAsync(draft.SecurityId)).Should().ContainSingle("the reviewer already decided this proposal");

        var changed = await IngestAsync(renamed);
        (changed.CreationDraftsStaged, changed.CreationDraftsRejected).Should().Be((1, 0), "a changed source is a new proposal");
    }

    [Fact]
    public async Task IngestAsync_UnderTheInstitutionalProfile_StillEnrichesAnExistingSecurity()
    {
        var existing = CreateSecurityDetail(Guid.NewGuid(),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "MSFT", true, DateTimeOffset.UtcNow.AddDays(-1), Provider: "edgar")]);
        var service = new FakeSecurityMasterService();
        var query = new FakeSecurityMasterQueryService();
        query.AddIdentifier(existing, SecurityIdentifierKind.Ticker, "MSFT", null);

        var result = await Institutional(service, query, revisions: null)
            .IngestAsync(new EdgarIngestRequest(MaxFilers: 1) { InitiatedBy = "ops.edgar" });

        (result.SecuritiesAmended, result.CreationsRefused, result.Errors.Count).Should().Be((1, 0, 0));
        service.AmendRequests.Should().ContainSingle().Which.UpdatedBy.Should().Be("ops.edgar");
    }

    private static EdgarIngestOrchestrator Institutional(
        ISecurityMasterService service, ContractSecurityMasterQueryService query, ISecurityMasterRevisionStore? revisions,
        FakeEdgarProvider? provider = null)
        => new(provider ?? FakeEdgarProvider.WithTickerBackedCompany(), new FakeEdgarStore(), query, service,
            NullLogger<EdgarIngestOrchestrator>.Instance,
            governanceRequirements: Meridian.Tests.SecurityMaster.GovernanceRequirementsFor.NonProduction(
                new Meridian.Tests.SecurityMaster.MutableWorkbenchOptionsMonitor(
                    new SecurityMasterWorkbenchOptions { GovernanceProfile = SecurityMasterGovernanceProfile.Institutional })),
            revisions: revisions);

    private static EdgarIngestOrchestrator CreateOrchestrator(
        IEdgarReferenceDataProvider provider,
        IEdgarReferenceDataStore store,
        ContractSecurityMasterQueryService query,
        ISecurityMasterService service,
        Meridian.Contracts.EntityMaster.IEntityMasterStore? entityMaster = null,
        Meridian.Contracts.SecurityMaster.ISecurityResolver? resolver = null)
        => new(
            provider,
            store,
            query,
            service,
            NullLogger<EdgarIngestOrchestrator>.Instance,
            conflictService: null,
            entityMaster: entityMaster,
            resolver: resolver);

    private sealed class FakeSecurityResolver : Meridian.Contracts.SecurityMaster.ISecurityResolver
    {
        private readonly SecurityCanonicalResolution _resolution;
        private readonly SecurityIdentifierKind _kind;

        public FakeSecurityResolver(SecurityCanonicalResolution resolution, SecurityIdentifierKind kind = SecurityIdentifierKind.Cik)
            => (_resolution, _kind) = (resolution, kind);

        public Task<Guid?> ResolveAsync(ResolveSecurityRequest request, CancellationToken ct = default)
            => Task.FromResult(request.IdentifierKind == _kind ? _resolution.SecurityId : null);

        public Task<SecurityCanonicalResolution> ResolveCanonicalAsync(ResolveSecurityRequest request, CancellationToken ct = default)
            => Task.FromResult(request.IdentifierKind == _kind ? _resolution : SecurityCanonicalResolution.NotFound);
    }

    private static SecurityDetailDto CreateSecurityDetail(
        Guid securityId,
        IReadOnlyList<SecurityIdentifierDto> identifiers)
    {
        var common = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>
            {
                ["displayName"] = "MICROSOFT CORP",
                ["currency"] = "USD",
                ["countryOfRisk"] = "US"
            },
            SecurityMasterJsonContext.Default.DictionaryStringObject);

        var asset = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["schemaVersion"] = 1, ["classification"] = "Common" },
            SecurityMasterJsonContext.Default.DictionaryStringObject);

        return new SecurityDetailDto(
            securityId,
            "Equity",
            SecurityStatusDto.Active,
            "MICROSOFT CORP",
            "USD",
            common,
            asset,
            identifiers,
            [],
            1,
            DateTimeOffset.UtcNow.AddDays(-1),
            null);
    }

    private sealed class FakeEdgarProvider : IEdgarReferenceDataProvider
    {
        public IReadOnlyList<EdgarTickerAssociation> Associations { get; init; } = [];
        public IReadOnlyList<EdgarFilerRecord> Filers { get; init; } = [];
        public IReadOnlyList<EdgarXbrlFact> Facts { get; init; } = [];
        public EdgarSecurityDataRecord SecurityData { get; init; } = new(
            "0000000000",
            [],
            [],
            DateTimeOffset.UtcNow);

        public static FakeEdgarProvider WithTickerBackedCompany()
            => new()
            {
                Associations =
                [
                    new EdgarTickerAssociation(
                        "0000789019",
                        "MSFT",
                        "MICROSOFT CORP",
                        "Nasdaq",
                        null,
                        null,
                        "OperatingCompany",
                        "fixture")
                ],
                Filers =
                [
                    new EdgarFilerRecord(
                        "0000789019",
                        "MICROSOFT CORP",
                        "operating",
                        "7372",
                        "Prepackaged Software",
                        "Large accelerated filer",
                        "WA",
                        "Washington",
                        "0630",
                        "91-1144442",
                        "Technology issuer",
                        "https://www.microsoft.com",
                        "https://www.microsoft.com/investor",
                        "425-882-8080",
                        new EdgarAddress("ONE MICROSOFT WAY", null, "REDMOND", "WA", "Washington", "98052"),
                        new EdgarAddress("ONE MICROSOFT WAY", null, "REDMOND", "WA", "Washington", "98052"),
                        false,
                        true,
                        ["well-known-seasoned-issuer"],
                        ["MSFT"],
                        ["Nasdaq"],
                        [],
                        [],
                        DateTimeOffset.UtcNow)
                ],
                Facts =
                [
                    new EdgarXbrlFact("0000789019", "dei", "Security12bTitle", "pure", null, "Common stock, $0.00000625 par value per share", null, new DateOnly(2023, 6, 30), 2023, "FY", "10-K", "0001564590-23-000001", new DateOnly(2023, 7, 27), null),
                    new EdgarXbrlFact("0000789019", "dei", "SecurityExchangeName", "pure", null, "NASDAQ", null, new DateOnly(2023, 6, 30), 2023, "FY", "10-K", "0001564590-23-000001", new DateOnly(2023, 7, 27), null),
                    new EdgarXbrlFact("0000789019", "dei", "EntityFileNumber", "pure", null, "001-37845", null, new DateOnly(2023, 6, 30), 2023, "FY", "10-K", "0001564590-23-000001", new DateOnly(2023, 7, 27), null),
                    new EdgarXbrlFact("0000789019", "dei", "EntityCommonStockSharesOutstanding", "shares", 7432000000, null, null, new DateOnly(2023, 6, 30), 2023, "FY", "10-K", "0001564590-23-000001", new DateOnly(2023, 7, 27), null),
                    new EdgarXbrlFact("0000789019", "dei", "EntityPublicFloat", "USD", 2400000000000, null, null, new DateOnly(2023, 6, 30), 2023, "FY", "10-K", "0001564590-23-000001", new DateOnly(2023, 7, 27), null)
                ],
                SecurityData = new EdgarSecurityDataRecord(
                    "0000789019",
                    [
                        new EdgarDebtOfferingTerms(
                            "0000789019",
                            "0001564590-23-000002",
                            "424B2",
                            "msft-424b2.htm",
                            "Prospectus supplement",
                            "MICROSOFT CORP",
                            "4.200% Senior Notes due 2033",
                            "594918BN3",
                            null,
                            "USD",
                            1_000_000_000,
                            1_000_000_000,
                            4.2m,
                            "Fixed",
                            "30/360",
                            "SemiAnnual",
                            new DateOnly(2023, 7, 31),
                            new DateOnly(2033, 8, 1),
                            new DateOnly(2024, 2, 1),
                            "Senior Unsecured",
                            "rank equally",
                            true,
                            new DateOnly(2033, 5, 1),
                            99.5m,
                            2_000,
                            1_000,
                            "U.S. Bank Trust Company",
                            ["J.P. Morgan Securities LLC"],
                            ["Optional redemption at make-whole price."],
                            0.95m,
                            [])
                    ],
                    [
                        new EdgarFundHolding(
                            "0000789019",
                            "0001564590-23-000003",
                            "NPORT-P",
                            "primary_doc.xml",
                            "Apple Inc.",
                            null,
                            "Common Stock",
                            "037833100",
                            null,
                            "AAPL",
                            null,
                            "EC",
                            "CORP",
                            "US",
                            "USD",
                            100,
                            "NS",
                            19000,
                            1.2m,
                            null,
                            null,
                            false,
                            "1")
                    ],
                    DateTimeOffset.UtcNow)
            };

        public Task<IReadOnlyList<EdgarTickerAssociation>> FetchTickerAssociationsAsync(CancellationToken ct = default)
            => Task.FromResult(Associations);

        public Task<IReadOnlyList<EdgarFilerRecord>> FetchBulkSubmissionsAsync(int? maxFilers = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EdgarFilerRecord>>(Filers.Take(maxFilers ?? int.MaxValue).ToArray());

        public Task<IReadOnlyList<EdgarXbrlFact>> FetchBulkCompanyFactsAsync(
            IReadOnlySet<string>? ciks = null,
            int? maxFilers = null,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EdgarXbrlFact>>(
                Facts.Where(f => ciks is null || ciks.Contains(f.Cik)).ToArray());

        public Task<EdgarFilerRecord?> FetchSubmissionAsync(string cik, CancellationToken ct = default)
            => Task.FromResult(Filers.FirstOrDefault(f => f.Cik == cik));

        public Task<IReadOnlyList<EdgarXbrlFact>> FetchCompanyFactsAsync(string cik, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EdgarXbrlFact>>(Facts.Where(f => f.Cik == cik).ToArray());

        public Task<EdgarSecurityDataRecord> FetchSecurityDataAsync(
            EdgarFilerRecord filer,
            int? maxFilings = null,
            CancellationToken ct = default)
            => Task.FromResult(SecurityData with { Cik = filer.Cik });
    }

    private sealed class FakeEdgarStore : IEdgarReferenceDataStore
    {
        public int TickerAssociationsSaved { get; private set; }
        public int FilersSaved { get; private set; }
        public int SecurityDataSaved { get; private set; }
        public EdgarSecurityDataRecord? LastSecurityData { get; private set; }

        public Task SaveTickerAssociationsAsync(IReadOnlyList<EdgarTickerAssociation> associations, CancellationToken ct = default)
        {
            TickerAssociationsSaved += associations.Count;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<EdgarTickerAssociation>> LoadTickerAssociationsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<EdgarTickerAssociation>>([]);

        public Task SaveFilerAsync(EdgarFilerRecord record, CancellationToken ct = default)
        {
            FilersSaved++;
            return Task.CompletedTask;
        }

        public Task<EdgarFilerRecord?> LoadFilerAsync(string cik, CancellationToken ct = default)
            => Task.FromResult<EdgarFilerRecord?>(null);

        public Task SaveFactsAsync(EdgarFactsRecord record, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<EdgarFactsRecord?> LoadFactsAsync(string cik, CancellationToken ct = default)
            => Task.FromResult<EdgarFactsRecord?>(null);

        public Task SaveSecurityDataAsync(EdgarSecurityDataRecord record, CancellationToken ct = default)
        {
            SecurityDataSaved++;
            LastSecurityData = record;
            return Task.CompletedTask;
        }

        public Task<EdgarSecurityDataRecord?> LoadSecurityDataAsync(string cik, CancellationToken ct = default)
            => Task.FromResult<EdgarSecurityDataRecord?>(null);
    }

    private sealed class FakeSecurityMasterQueryService : ContractSecurityMasterQueryService
    {
        private readonly Dictionary<string, SecurityDetailDto> _byIdentifier = new(StringComparer.OrdinalIgnoreCase);

        public void AddIdentifier(
            SecurityDetailDto detail,
            SecurityIdentifierKind kind,
            string value,
            string? provider)
            => _byIdentifier[Key(kind, value, provider)] = detail;

        public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult(_byIdentifier.Values.FirstOrDefault(s => s.SecurityId == securityId));

        public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default)
            => GetByIdAsync(securityId, ct);

        public Task<SecurityDetailDto?> GetByIdentifierAsync(
            SecurityIdentifierKind identifierKind,
            string identifierValue,
            string? provider,
            CancellationToken ct = default,
            DateTimeOffset? asOfUtc = null)
            => Task.FromResult(
                _byIdentifier.TryGetValue(Key(identifierKind, identifierValue, provider), out var detail)
                    ? detail
                    : null);

        public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecuritySummaryDto>>([]);

        public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityMasterEventEnvelope>>([]);

        public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<SecurityEconomicDefinitionRecord?>(null);

        public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default)
            => Task.FromResult<TradingParametersDto?>(null);

        public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CorporateActionDto>>([]);

        public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<PreferredEquityTermsDto?>(null);

        public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<ConvertibleEquityTermsDto?>(null);

        private static string Key(SecurityIdentifierKind kind, string value, string? provider)
            => $"{kind}|{value}|{provider ?? string.Empty}";
    }

    private sealed class FakeSecurityMasterService : ISecurityMasterService
    {
        public List<CreateSecurityRequest> CreatedRequests { get; } = [];
        public List<AmendSecurityTermsRequest> AmendRequests { get; } = [];

        public Task<SecurityDetailDto> CreateAsync(CreateSecurityRequest request, CancellationToken ct = default)
        {
            CreatedRequests.Add(request);
            return Task.FromResult(new SecurityDetailDto(
                request.SecurityId,
                request.AssetClass,
                SecurityStatusDto.Active,
                request.CommonTerms.GetProperty("displayName").GetString()!,
                request.CommonTerms.GetProperty("currency").GetString()!,
                request.CommonTerms,
                request.AssetSpecificTerms,
                request.Identifiers,
                [],
                1,
                request.EffectiveFrom,
                null));
        }

        public Task<SecurityDetailDto> AmendTermsAsync(AmendSecurityTermsRequest request, CancellationToken ct = default)
        {
            AmendRequests.Add(request);
            return Task.FromResult(CreateSecurityDetail(request.SecurityId, request.IdentifiersToAdd));
        }

        public Task<SecurityDetailDto> AmendPreferredEquityTermsAsync(Guid securityId, AmendPreferredEquityTermsRequest request, CancellationToken ct = default)
            => Task.FromResult(CreateSecurityDetail(securityId, []));

        public Task<SecurityDetailDto> AmendConvertibleEquityTermsAsync(Guid securityId, AmendConvertibleEquityTermsRequest request, CancellationToken ct = default)
            => Task.FromResult(CreateSecurityDetail(securityId, []));

        public Task DeactivateAsync(DeactivateSecurityRequest request, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<SecurityAliasDto> UpsertAliasAsync(UpsertSecurityAliasRequest request, CancellationToken ct = default)
            => Task.FromResult(new SecurityAliasDto(
                request.AliasId,
                request.SecurityId,
                request.AliasKind,
                request.AliasValue,
                request.Provider,
                request.Scope,
                request.Reason,
                request.CreatedBy,
                DateTimeOffset.UtcNow,
                request.ValidFrom,
                request.ValidTo,
                true));
    }
}
