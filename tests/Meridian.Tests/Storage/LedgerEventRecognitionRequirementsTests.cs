using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>Validation of event-recognition declarations. Event types and policies are synthetic.</summary>
public sealed class LedgerEventRecognitionRequirementsTests
{
    private static readonly Guid BookId = Guid.Parse("7d4f3c8e-0000-4000-8000-0000000000e1");

    [Fact]
    public void Declaration_IsNormalized_TrimmedDeduplicatedAndSorted()
        => LedgerEventRecognitionRequirements.ValidateDeclaration(
                Request("v1", [" synthetic.trade ", "Synthetic.Accrual", "synthetic.trade"]), Book(), [])
            .Should().Equal("Synthetic.Accrual", "synthetic.trade");

    [Fact]
    public void EmptyDeclaration_IsAllowed_ForABookThatRecognizesNothing()
        => LedgerEventRecognitionRequirements.ValidateDeclaration(Request("v1", []), Book(), []).Should().BeEmpty();

    [Fact]
    public void DeclarationForAPriorPolicyVersion_IsAllowed()
    {
        var book = Book() with { AccountingPolicyVersion = "v2" };
        var revision = new LedgerBookIdentityRevisionRecord(BookId, 2, LedgerBookIdentityChangeKind.PolicyRevised, "fund", Guid.Empty,
            FundStructureNodeKindDto.Entity, "USD", AccountingBasisKindDto.Gaap, "policy", "v2", "policy", "v1", 1, DateTimeOffset.UnixEpoch);

        LedgerEventRecognitionRequirements.ValidateDeclaration(Request("v1", ["synthetic.trade"]), book, [revision])
            .Should().Equal("synthetic.trade");
    }

    [Theory]
    [InlineData("v9", "never been a policy")]
    public void DeclarationForAnUnknownPolicy_IsRefused(string version, string expected)
    {
        var act = () => LedgerEventRecognitionRequirements.ValidateDeclaration(Request(version, ["synthetic.trade"]), Book(), []);

        act.Should().Throw<LedgerBookValidationException>().WithMessage($"*{expected}*");
    }

    [Fact]
    public void BlankEventTypeOrMissingReason_IsRefused()
    {
        var blank = () => LedgerEventRecognitionRequirements.ValidateDeclaration(Request("v1", [" "]), Book(), []);
        var noReason = () => LedgerEventRecognitionRequirements.ValidateDeclaration(Request("v1", ["a"]) with { Reason = "" }, Book(), []);

        blank.Should().Throw<LedgerBookValidationException>().WithMessage("*blank*");
        noReason.Should().Throw<LedgerBookValidationException>().WithMessage("*reason*");
    }

    [Fact]
    public void BookWithoutADeclarationForThePolicyInForce_IsUndeclared()
    {
        var requirements = new LedgerEventRecognitionRequirements([(BookId, [], [])]);

        requirements.Decide(Book(), "synthetic.trade", new DateOnly(2026, 6, 1)).Should().Be(LedgerEventRequirementDecision.Undeclared);
        new LedgerEventRecognitionRequirements([]).Decide(Book(), "synthetic.trade", new DateOnly(2026, 6, 1))
            .Should().Be(LedgerEventRequirementDecision.Undeclared);
    }

    [Fact]
    public void EventTypes_MatchIgnoringCase()
    {
        var requirements = new LedgerEventRecognitionRequirements([(BookId, [],
            [new LedgerBookEventRecognitionDeclarationRecord(BookId, "policy", "v1", ["Synthetic.Trade"], "c", "r", DateTimeOffset.UnixEpoch)])]);

        requirements.Decide(Book(), "synthetic.trade", new DateOnly(2026, 6, 1)).Should().Be(LedgerEventRequirementDecision.Required);
        requirements.Decide(Book(), "synthetic.fee", new DateOnly(2026, 6, 1)).Should().Be(LedgerEventRequirementDecision.NotRequired);
    }

    private static LedgerBookEventRecognitionDeclarationRequest Request(string version, string[] types)
        => new(BookId, "policy", version, types, "synthetic-controller", "Synthetic declaration");

    private static LedgerBookRecord Book()
        => new(BookId, "fund", Guid.NewGuid(), FundStructureNodeKindDto.Entity, "Synthetic GAAP book", "USD",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, AccountingBasis: AccountingBasisKindDto.Gaap,
            AccountingPolicyId: "policy", AccountingPolicyVersion: "v1");
}
