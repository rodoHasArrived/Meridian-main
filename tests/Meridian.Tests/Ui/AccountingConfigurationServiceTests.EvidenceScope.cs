using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

/// <summary>
/// Two tenants keep a capital call under the same fund id. Evidence and the fund-event command
/// center must show each caller only their own, through the real journal workbench.
/// </summary>
public sealed partial class AccountingConfigurationServiceTests
{
    private static readonly Guid AlphaEvidenceJournalId = Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001");
    private static readonly Guid BetaEvidenceJournalId = Guid.Parse("b2b2b2b2-0000-4000-8000-000000000002");

    public static TheoryData<string, string, string> EvidenceSubjectsByTenant => new()
    {
        { EvidenceSubjectResolver.PrivateCapitalFundEventKind, EvidenceFundEventId("alpha"), EvidenceFundEventId("beta") },
        { EvidenceSubjectResolver.PaymentIntentKind, EvidencePaymentIntentId("alpha"), EvidencePaymentIntentId("beta") },
        { EvidenceSubjectResolver.JournalEntryKind, AlphaEvidenceJournalId.ToString("D"), BetaEvidenceJournalId.ToString("D") }
    };

    [Theory]
    [MemberData(nameof(EvidenceSubjectsByTenant))]
    public async Task EvidenceScope_ResolvesAndContributesOnlyTheCallersRecords(string kind, string ownId, string foreignId)
    {
        await using var services = await CreateEvidenceScopeServicesAsync("tenant-alpha", "company-alpha");
        var resolver = new EvidenceSubjectResolver(services);
        IEvidenceContributor[] contributors =
        [
            new PrivateCapitalFundEventEvidenceContributor(services),
            new PaymentIntentEvidenceContributor(services),
            new JournalEntryEvidenceContributor(services)
        ];

        var own = await resolver.ResolveAsync(kind, ownId);
        own.Should().NotBeNull();
        var contributor = contributors.Single(item => item.Supports(own!));
        (await contributor.ContributeAsync(new EvidenceContributionContext(own!, CancellationToken.None)))
            .Nodes.Should().NotBeEmpty();

        (await resolver.ResolveAsync(kind, foreignId)).Should().BeNull();
        // The payment lookup takes a different path when a ledger book is supplied.
        (await resolver.ResolveAsync(kind, foreignId, ledgerBookId: ManualJournalLedgerBookId)).Should().BeNull();
        var foreign = own! with { SubjectId = foreignId };
        (await contributor.ContributeAsync(new EvidenceContributionContext(foreign, CancellationToken.None)))
            .Nodes.Should().BeEmpty("a contributor must not rely on the resolver having checked the scope");
    }

    [Theory]
    [InlineData("tenant-alpha", "company-alpha", "alpha", "beta")]
    [InlineData("tenant-beta", "company-beta", "beta", "alpha")]
    public async Task EvidenceScope_ListsOnlyTheCallersSubjects(string tenantId, string companyId, string own, string foreign)
    {
        await using var services = await CreateEvidenceScopeServicesAsync(tenantId, companyId);

        var subjectIds = (await new EvidenceSubjectResolver(services).ListAsync()).Select(static item => item.SubjectId).ToArray();

        subjectIds.Should().Contain([EvidenceFundEventId(own), EvidencePaymentIntentId(own)]);
        subjectIds.Should().NotContain([EvidenceFundEventId(foreign), EvidencePaymentIntentId(foreign)]);
    }

    [Fact]
    public async Task FundEventCommandCenter_ReturnsOnlyTheCallersFundEvent()
    {
        await using var services = await CreateEvidenceScopeServicesAsync("tenant-alpha", "company-alpha");
        var service = new PrivateCapitalFundEventCommandCenterService(
            services.GetRequiredService<IManualJournalEntryWorkbenchService>());

        var own = await service.GetCommandCenterAsync(
            "fund-alpha", null, EvidenceFundEventId("alpha"), tenantId: "tenant-alpha", companyId: "company-alpha");
        var foreign = await service.GetCommandCenterAsync(
            "fund-alpha", null, EvidenceFundEventId("beta"), tenantId: "tenant-alpha", companyId: "company-alpha");

        own.Should().NotBeNull();
        foreign.Should().BeNull();
    }

    private static string EvidenceFundEventId(string owner) => $"fund-event:fund-alpha:capital-call:{owner}";

    private static string EvidencePaymentIntentId(string owner) => $"payment:fund-alpha:capital-call:{owner}";

    private static async Task<ServiceProvider> CreateEvidenceScopeServicesAsync(string tenantId, string companyId)
    {
        var configuration = CreateService();
        await SeedBalancedConfigurationAsync(configuration);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        await drafts.SaveAsync(EvidenceScopeDraft(AlphaEvidenceJournalId, "alpha"));
        await drafts.SaveAsync(EvidenceScopeDraft(BetaEvidenceJournalId, "beta"));
        return new ServiceCollection()
            .AddSingleton<IManualJournalEntryWorkbenchService>(
                CreateManualJournalEntryWorkbenchService(configuration, draftStore: drafts))
            .AddSingleton<IWorkstationTenantContextAccessor>(new EvidenceScopeTenantContext(tenantId, companyId))
            .BuildServiceProvider();
    }

    private static ManualJournalEntryDraftDto EvidenceScopeDraft(Guid journalEntryId, string owner) =>
        BalancedManualJournalEntry() with
        {
            JournalEntryId = journalEntryId,
            EntryType = ManualJournalEntryTypeDto.CapitalCall,
            TenantId = $"tenant-{owner}",
            CompanyId = $"company-{owner}",
            TreasuryContext = new TreasuryLedgerContextDto(
                EffectiveDate: new DateOnly(2026, 6, 30),
                FundEventId: EvidenceFundEventId(owner),
                FundEventType: "CapitalCall",
                CapitalAccountId: $"capital-account:{owner}",
                InvestorId: $"investor:{owner}",
                PaymentIntentId: EvidencePaymentIntentId(owner))
        };

    private sealed class EvidenceScopeTenantContext(string tenantId, string companyId) : IWorkstationTenantContextAccessor
    {
        public bool TryGetCurrent(out WorkstationTenantContext context)
        {
            context = GetRequired();
            return true;
        }

        public WorkstationTenantContext GetRequired() =>
            new(tenantId, companyId, "controller", null, UserPermission.None);
    }
}
