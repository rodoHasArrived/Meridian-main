using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using NSubstitute;

namespace Meridian.Tests.TestSupport;

internal static class IntercompanyArrangementTestData
{
    public static ResolvedIntercompanyAccountingArrangementDto Create(Guid arrangementId, Guid organizationId,
        IntercompanyAccountingTemplateKindDto kind, Guid partyOne, Guid partyTwo, string currency,
        IReadOnlyList<IntercompanyPartyMappingDto> mappings, Guid revisionId, DateTimeOffset effectiveFrom,
        DateTimeOffset? effectiveTo = null, long version = 3, string reference = "reviewed-accounting-arrangement",
        Guid? canonicalId = null, int canonicalVersion = 1)
    {
        var legalId = canonicalId ?? Guid.Parse("cc111111-1111-1111-1111-111111111111");
        var legal = new IntercompanyAgreementRevisionDto(legalId, canonicalVersion, null, null,
            IntercompanyAgreementActionDto.Activate,
            new(reference, reference, partyOne, "Party one", partyTwo, "Party two", kind switch
            {
                IntercompanyAccountingTemplateKindDto.Loan or IntercompanyAccountingTemplateKindDto.LoanInterest => IntercompanyAgreementTypeDto.Loan,
                IntercompanyAccountingTemplateKindDto.ManagementFee => IntercompanyAgreementTypeDto.ManagementFee,
                IntercompanyAccountingTemplateKindDto.CashSweep => IntercompanyAgreementTypeDto.CashSweep,
                IntercompanyAccountingTemplateKindDto.Guarantee => IntercompanyAgreementTypeDto.Guarantee,
                _ => IntercompanyAgreementTypeDto.CostShare
            }, currency, DateOnly.FromDateTime(effectiveFrom.UtcDateTime),
                effectiveTo is { } end ? DateOnly.FromDateTime(end.UtcDateTime) : null,
                new(ScheduleDescription: "Monthly", SettlementDays: 30)),
            Guid.NewGuid(), new string('a', 64), ["legal-preparer"], "legal-submitter", "legal-reviewer",
            effectiveFrom.AddDays(-1), "Approved synthetic legal terms");
        var arrangement = new IntercompanyAccountingArrangementDto(arrangementId, organizationId, reference, kind,
            legal.AgreementId, legal.AgreementVersion, legal.PayloadHash, effectiveFrom, effectiveTo, revisionId, 1,
            version, IntercompanyAccountingArrangementStatusDto.Approved, mappings,
            "mapping-preparer", effectiveFrom, "mapping-reviewer", effectiveFrom,
            "mapping-reviewer", effectiveFrom);
        return new(arrangement, legal);
    }

    public static IIntercompanyAccountingArrangementLegalAuthority LegalAuthority(ResolvedIntercompanyAccountingArrangementDto resolved)
    {
        var authority = Substitute.For<IIntercompanyAccountingArrangementLegalAuthority>();
        authority.GetRevisionAsync(Arg.Any<string>(), resolved.Arrangement.CanonicalReference, Arg.Any<CancellationToken>())
            .Returns(resolved.LegalRevision);
        authority.GetEffectiveRevisionAsync(Arg.Any<string>(), resolved.Arrangement.CanonicalReference,
            Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(resolved.LegalRevision);
        return authority;
    }
    public static IntercompanyAccountingArrangementService Service(IIntercompanyAccountingArrangementStore store,
        ResolvedIntercompanyAccountingArrangementDto resolved) => new(store,
            Substitute.For<IIntercompanyAccountingArrangementScopeAuthority>(), LegalAuthority(resolved));

}
