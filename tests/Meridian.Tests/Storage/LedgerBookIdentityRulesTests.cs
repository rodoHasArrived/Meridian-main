using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>
/// The rules that freeze a posted ledger book's accounting identity and classify identity
/// revisions. Books and policies are synthetic; no framework's requirements are implied.
/// </summary>
public sealed class LedgerBookIdentityRulesTests
{
    private static readonly DateTimeOffset At = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static LedgerBookRecord Book(
        AccountingBasisKindDto basis = AccountingBasisKindDto.Gaap,
        string currency = "USD",
        string policyVersion = "synthetic-v1") =>
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "fund-synthetic",
            Guid.Parse("22222222-2222-2222-2222-222222222222"), FundStructureNodeKindDto.Entity,
            "Synthetic book", currency, At, At,
            AccountingBasis: basis, AccountingPolicyId: "synthetic-policy", AccountingPolicyVersion: policyVersion);

    [Fact]
    public void NewBook_IsCreated()
        => LedgerBookIdentityRules.Classify(null, Book(), 0).Should().Be(LedgerBookIdentityChangeKind.Created);

    [Fact]
    public void Rename_IsNotAnIdentityChange()
        => LedgerBookIdentityRules.Classify(Book(), Book() with { DisplayName = "Renamed", Description = "note" }, 5)
            .Should().BeNull();

    [Fact]
    public void PolicyChange_BeforeAnyPosting_IsAPolicyRevision()
        => LedgerBookIdentityRules.Classify(Book(), Book(policyVersion: "synthetic-v2"), 0)
            .Should().Be(LedgerBookIdentityChangeKind.PolicyRevised);

    // After the first posting a policy change must state its effective date, actor and reason.
    [Fact]
    public void PolicyChange_OnAPostedBook_ByPlainSave_IsRefused()
    {
        var act = () => LedgerBookIdentityRules.Classify(Book(), Book(policyVersion: "synthetic-v2"), 3);

        act.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.GovernedCode}*");
    }

    [Fact]
    public void BasisChange_BeforeAnyPosting_IsAnIdentityRevision()
        => LedgerBookIdentityRules.Classify(Book(), Book(AccountingBasisKindDto.Statutory), 0)
            .Should().Be(LedgerBookIdentityChangeKind.IdentityRevised);

    [Theory]
    [InlineData("accounting basis")]
    [InlineData("functional currency")]
    [InlineData("fund profile")]
    [InlineData("fund-structure node")]
    [InlineData("fund-structure node kind")]
    public void FrozenField_OnAPostedBook_IsRefusedAndNamed(string field)
    {
        var existing = Book();
        var proposed = field switch
        {
            "accounting basis" => existing with { AccountingBasis = AccountingBasisKindDto.Tax },
            "functional currency" => existing with { BaseCurrency = "EUR" },
            "fund profile" => existing with { FundProfileId = "another-fund" },
            "fund-structure node" => existing with { FundStructureNodeId = Guid.NewGuid() },
            _ => existing with { FundStructureNodeKind = FundStructureNodeKindDto.Fund },
        };

        var act = () => LedgerBookIdentityRules.Classify(existing, proposed, 1);

        act.Should().Throw<LedgerBookValidationException>()
            .WithMessage($"{LedgerBookIdentityRules.FrozenCode}*1 retained journal*{field}*");
    }

    [Fact]
    public void CaseAndWhitespaceOnlyDifferences_AreNotFrozenChanges()
        => LedgerBookIdentityRules.FrozenChanges(Book(), Book(currency: " usd ") with { FundProfileId = "FUND-SYNTHETIC" })
            .Should().BeEmpty();

    [Fact]
    public void MissingOrUnsupportedBasis_IsRefusedAndNeverInferred()
    {
        var undefined = () => LedgerBookIdentityRules.Classify(null, Book((AccountingBasisKindDto)99), 0);
        var noPolicy = () => LedgerBookIdentityRules.Classify(null, Book() with { AccountingPolicyVersion = " " }, 0);
        var noCurrency = () => LedgerBookIdentityRules.Classify(null, Book(currency: ""), 0);

        undefined.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookIdentityRules.IncompleteCode}*basis*");
        noPolicy.Should().Throw<LedgerBookValidationException>().WithMessage("*policy*");
        noCurrency.Should().Throw<LedgerBookValidationException>().WithMessage("*currency*");
    }

    [Fact]
    public void DifferentBookIdentities_AreNotCompared()
    {
        var act = () => LedgerBookIdentityRules.Classify(Book(), Book() with { LedgerBookId = Guid.NewGuid() }, 0);

        act.Should().Throw<ArgumentException>();
    }
}
