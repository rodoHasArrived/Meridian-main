using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>
/// Effective-dated, forward-only ledger book policy revisions. Policies and dates are synthetic; they
/// illustrate attribution, not any framework's requirements.
/// </summary>
public sealed class LedgerBookPolicyRevisionRulesTests
{
    private static readonly Guid BookId = Guid.Parse("7d4f3c8e-0000-4000-8000-0000000000d1");
    private static readonly LedgerBookPolicyRevisionContext Empty = new(null, null, null);

    [Fact]
    public void CompleteForwardRevision_IsAccepted()
        => LedgerBookPolicyRevisionRules.Validate(Request(), Book(),
            new(new DateOnly(2026, 5, 31), new DateOnly(2026, 6, 20), null));

    [Theory]
    [InlineData("", "v2", "controller", "reason", "policy id and version")]
    [InlineData("p", " ", "controller", "reason", "policy id and version")]
    [InlineData("p", "v2", " ", "reason", "actor")]
    [InlineData("p", "v2", "controller", "", "reason")]
    public void IncompleteRevision_IsRefused(string policyId, string version, string actor, string reason, string missing)
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(
            Request() with { PolicyId = policyId, PolicyVersion = version, RevisedBy = actor, Reason = reason }, Book(), Empty);

        act.Should().Throw<LedgerBookValidationException>()
            .WithMessage($"{LedgerBookPolicyRevisionRules.RequestInvalidCode}*{missing}*");
    }

    // A future effective date would change the current policy now while postings before it need the old one.
    [Fact]
    public void FutureDatedRevision_IsRefused_ButTodayIsAllowed()
    {
        var future = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = new(2026, 7, 2) }, Book(),
            new(null, null, null, new DateOnly(2026, 7, 1)));

        future.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.FutureDatedCode}*");
        LedgerBookPolicyRevisionRules.Validate(Request(), Book(), new(null, null, null, new DateOnly(2026, 7, 1)));
    }

    // One policy version governs each period, so a revision starts with a period.
    [Fact]
    public void RevisionNotAtTheStartOfAnOpenPeriod_IsRefused()
    {
        IReadOnlyCollection<DateOnly> openStarts = [new DateOnly(2026, 7, 1), new DateOnly(2026, 8, 1)];
        var midMonth = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = new(2026, 7, 15) }, Book(),
            new(null, null, null, new DateOnly(2026, 9, 1), openStarts));

        midMonth.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*");
        LedgerBookPolicyRevisionRules.Validate(Request(), Book(), new(null, null, null, new DateOnly(2026, 9, 1), openStarts));
    }

    // Overlapping periods are allowed, so starting the August period does not mean a third-quarter
    // period that overlaps it starts on 1 August too.
    [Fact]
    public void RevisionInsideAnOverlappingLongerPeriod_IsRefused_EvenAtTheStartOfAnotherPeriod()
    {
        IReadOnlyCollection<DateOnly> openStarts = [new DateOnly(2026, 7, 1), new DateOnly(2026, 8, 1)];
        IReadOnlyCollection<(DateOnly, DateOnly)> ranges =
            [(new DateOnly(2026, 7, 1), new DateOnly(2026, 9, 30)), (new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31))];
        var straddling = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = new(2026, 8, 1) }, Book(),
            new(null, null, null, new DateOnly(2026, 9, 1), openStarts, ranges));

        straddling.Should().Throw<LedgerBookValidationException>()
            .WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*2026-07-01 to 2026-09-30*");
        LedgerBookPolicyRevisionRules.Validate(Request(), Book(), new(null, null, null, new DateOnly(2026, 9, 1), openStarts, ranges));
    }

    [Fact]
    public void MissingEffectiveDate_IsRefused()
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = default }, Book(), Empty);

        act.Should().Throw<LedgerBookValidationException>().WithMessage("*effective-from*");
    }

    [Fact]
    public void NoOpRevision_IsRefused()
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request() with { PolicyVersion = "v1" }, Book(), Empty);

        act.Should().Throw<LedgerBookValidationException>().WithMessage("*already the book's current policy*");
    }

    [Fact]
    public void StaleExpectedPolicy_IsRefused()
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request() with { ExpectedPolicyVersion = "v0" }, Book(), Empty);

        act.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.StaleCode}*");
    }

    [Theory]
    [InlineData(2026, 6, 30, "closed period")]   // on the closed period's last day
    [InlineData(2026, 6, 1, "closed period")]
    public void RevisionInsideAClosedPeriod_IsRefused(int year, int month, int day, string expected)
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = new(year, month, day) }, Book(),
            new(new DateOnly(2026, 6, 30), null, null));

        act.Should().Throw<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.BackdatedCode}*{expected}*");
    }

    [Fact]
    public void RevisionOnOrBeforeARetainedPosting_IsRefused()
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request() with { EffectiveFrom = new(2026, 7, 10) }, Book(),
            new(null, new DateOnly(2026, 7, 10), null));

        act.Should().Throw<LedgerBookValidationException>().WithMessage("*posting dated 2026-07-10*");
    }

    [Fact]
    public void RevisionNotAfterThePreviousGovernedRevision_IsRefused()
    {
        var act = () => LedgerBookPolicyRevisionRules.Validate(Request(), Book(), new(null, null, new DateOnly(2026, 7, 1)));

        act.Should().Throw<LedgerBookValidationException>().WithMessage("*took effect on 2026-07-01*");
    }

    [Fact]
    public void BookWithoutGovernedRevisions_ResolvesToItsCurrentPolicy()
        => LedgerBookPolicyRevisionRules.ResolveInForce(Book(), [Revision(1, "v1", null, null, null)], new DateOnly(2020, 1, 1))
            .Should().Be(("policy", "v1"));

    [Fact]
    public void GovernedRevisions_SplitTheTimelineByEffectiveDate()
    {
        var book = Book() with { AccountingPolicyVersion = "v3" };
        IReadOnlyList<LedgerBookIdentityRevisionRecord> revisions =
        [
            Revision(1, "v1", null, null, null),
            Revision(2, "v2", "v1", new DateOnly(2026, 7, 1), "controller"),
            Revision(3, "v3", "v2", new DateOnly(2026, 10, 1), "controller")
        ];

        LedgerBookPolicyRevisionRules.ResolveInForce(book, revisions, new DateOnly(2026, 6, 30)).Should().Be(("policy", "v1"));
        LedgerBookPolicyRevisionRules.ResolveInForce(book, revisions, new DateOnly(2026, 7, 1)).Should().Be(("policy", "v2"));
        LedgerBookPolicyRevisionRules.ResolveInForce(book, revisions, new DateOnly(2026, 9, 30)).Should().Be(("policy", "v2"));
        LedgerBookPolicyRevisionRules.ResolveInForce(book, revisions, new DateOnly(2026, 10, 1)).Should().Be(("policy", "v3"));
    }

    [Fact]
    public void GovernedRevisionWithoutAPriorPolicy_IsASourceDefect()
    {
        var act = () => LedgerBookPolicyRevisionRules.ResolveInForce(Book(),
            [Revision(2, "v2", null, new DateOnly(2026, 7, 1), "controller")], new DateOnly(2026, 6, 1));

        act.Should().Throw<InvalidDataException>();
    }

    private static LedgerBookPolicyRevisionRequest Request()
        => new(BookId, "policy", "v1", "policy", "v2", new DateOnly(2026, 7, 1), "synthetic-controller", "Synthetic methodology change");

    private static LedgerBookRecord Book()
        => new(BookId, "synthetic-fund", Guid.NewGuid(), FundStructureNodeKindDto.Entity, "Synthetic GAAP book", "USD",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, AccountingBasis: AccountingBasisKindDto.Gaap,
            AccountingPolicyId: "policy", AccountingPolicyVersion: "v1");

    private static LedgerBookIdentityRevisionRecord Revision(int no, string version, string? prior, DateOnly? effective, string? actor)
        => new(BookId, no, no == 1 ? LedgerBookIdentityChangeKind.Created : LedgerBookIdentityChangeKind.PolicyRevised,
            "synthetic-fund", Guid.Empty, FundStructureNodeKindDto.Entity, "USD", AccountingBasisKindDto.Gaap, "policy", version,
            prior is null ? null : "policy", prior, 1, DateTimeOffset.UnixEpoch)
        {
            EffectiveFrom = effective,
            RevisedBy = actor,
            Reason = actor is null ? null : "Synthetic methodology change"
        };
}
