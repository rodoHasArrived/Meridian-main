using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewPolicyTests
{
    [Fact]
    public async Task Policy_RequiresIndependentApprovalAndHistoryBoundToTheSelectedBook()
    {
        using var f = new ExternalGlReviewFixture();
        var request = await f.DraftRequestAsync();
        request = request with { Accounts = [.. request.Accounts, new("Bank", "100")], Groups = [new("100", "Cash reporting")] };
        var draft = await f.Review.DraftAsync(f.Scope, request, "maker");
        (await f.Review.DraftAsync(f.Scope, request, "maker")).PolicyId.Should().Be(draft.PolicyId);
        var certify = new ExternalGlPolicyCertificationDto(draft.PolicyId, "evidence:approval");
        var self = () => f.Review.CertifyAsync(f.Scope, certify, " MAKER ");
        await self.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another operator*");
        var foreign = () => f.Review.CertifyAsync(f.Scope with { CompanyId = "other" }, certify, "checker");
        await foreign.Should().ThrowAsync<InvalidOperationException>();
        var reviewed = await f.Review.CertifyAsync(f.Scope, certify, "checker");
        reviewed.Profile.AccountMappings.Values.Should().BeEquivalentTo("100", "100", "200");
        reviewed.Profile.CertificationState.Should().Be(AccountingCertificationStateDto.Certified);
        reviewed.Profile.CertifiedPostingDestination.Should().BeNull();
        var restarted = f.Restart();
        restarted.ListPolicies(f.Scope).Single().Should().BeEquivalentTo(reviewed);
        (await restarted.CertifyAsync(f.Scope, certify, "checker")).Should().BeEquivalentTo(reviewed);
        f.Provider.ExternalCompany = "changed";
        var changed = () => restarted.DraftAsync(f.Scope, request with { SupersedesId = reviewed.PolicyId }, "maker");
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*provider company*");
    }

    [Fact]
    public async Task Policy_RefusesAmbiguousTargetsAndConflictingOrWeakerReplacements()
    {
        using var f = new ExternalGlReviewFixture();
        var request = await f.DraftRequestAsync();
        foreach (var invalid in new[]
        {
            request with { Accounts = [.. request.Accounts, new(" CASH ", "200")] },
            request with { Accounts = [new("Cash", "not-in-chart")] },
            request with { EffectiveThrough = request.EffectiveFrom.AddDays(-1) }
        })
        {
            var attempt = () => f.Review.DraftAsync(f.Scope, invalid, "maker");
            await attempt.Should().ThrowAsync<ArgumentException>();
        }

        var competing = await f.Review.DraftAsync(f.Scope, request with { DisplayName = "Competing" }, "maker");
        var certified = await f.CertifyAsync(request);
        var overlap = () => f.Review.CertifyAsync(f.Scope, new(competing.PolicyId, "approval:overlap"), "checker");
        await overlap.Should().ThrowAsync<InvalidOperationException>().WithMessage("*overlap*");
        var weaker = () => f.Review.DraftAsync(f.Scope,
            request with { SupersedesId = certified.PolicyId, RequiredForClose = false }, "maker");
        await weaker.Should().ThrowAsync<InvalidOperationException>().WithMessage("*weakening*");
        var replacement = await f.CertifyAsync(request with { SupersedesId = certified.PolicyId });
        replacement.PolicyId.Should().NotBe(certified.PolicyId);
        f.Review.ListPolicies(f.Scope).Should().ContainSingle(r => r.Profile.CertificationState == AccountingCertificationStateDto.Certified)
            .Which.PolicyId.Should().Be(replacement.PolicyId);
    }
}

internal sealed class ExternalGlReviewFixture : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-review-" + Guid.NewGuid().ToString("N"));
    public readonly ExternalGlReviewScope Scope = new("synthetic", "fund", Guid.NewGuid(), "tenant", "company");
    public readonly ReviewProvider Provider = new();
    public readonly ILedgerJournalStore Ledger = Substitute.For<ILedgerJournalStore>();
    public readonly List<LedgerAccountingPeriod> Periods = [];
    public readonly Dictionary<Guid, List<LedgerJournalEntryRecord>> Journals = [];
    public readonly AccountingSystemIntegrationService Integration;
    public readonly ExternalGlReviewService Review;
    public LedgerBookRecord Book { get; set; }

    public ExternalGlReviewFixture()
    {
        var now = DateTimeOffset.UtcNow;
        Book = new(Scope.LedgerBookId, Scope.FundProfileId, Guid.NewGuid(), FundStructureNodeKindDto.Account, "Primary", "USD", now, now);
        Ledger.GetLedgerBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>()).Returns(_ => Book);
        Ledger.ListPeriodsAsync(Scope.LedgerBookId, null, Scope.FundProfileId, null, Arg.Any<CancellationToken>())
            .Returns(_ => Periods.ToArray());
        Ledger.GetByPeriodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            Journals.GetValueOrDefault(call.Arg<Guid>())?.ToArray() ?? []);
        var store = new AccountingSystemIntegrationStateStore(_directory);
        Integration = new([Provider], Ledger, stateStore: store);
        Review = new(Integration, store, Ledger);
    }

    public AccountingSystemIntegrationStateStore RetainedState() => new(_directory);

    public ExternalGlReviewService Restart()
    {
        var state = new AccountingSystemIntegrationStateStore(_directory);
        return new(new([Provider], Ledger, stateStore: state), state, Ledger);
    }

    public async Task<ExternalGlPolicyDraftDto> DraftRequestAsync()
    {
        await Integration.ImportAsync(Provider.Request(Scope));
        var chartId = Integration.ReviewHistory(Scope).Revisions.Single().RevisionId;
        return new("Monthly", chartId, new(2026, 1, 1), new(2026, 12, 31), true,
            [new("Cash", "100"), new("Capital", "200")], []);
    }

    public async Task<ExternalGlPolicyDto> CertifyAsync(ExternalGlPolicyDraftDto request)
    {
        var draft = await Review.DraftAsync(Scope, request, "maker");
        return await Review.CertifyAsync(Scope, new(draft.PolicyId, "approval:test"), "reviewer");
    }

    public LedgerAccountingPeriod Period(int month, decimal amount = 125.34m)
    {
        var start = new DateOnly(2026, month, 1);
        var period = new LedgerAccountingPeriod(Guid.NewGuid(), Scope.LedgerBookId, 2026, month, $"2026-{month:00}",
            start, start.AddMonths(1).AddDays(-1), "SoftClosed", DateTimeOffset.UtcNow, null, 1);
        Periods.Add(period);
        Journals.Add(period.PeriodId, [Entry(period, amount, "Cash", "Capital")]);
        return period;
    }

    public static LedgerJournalEntryRecord Entry(LedgerAccountingPeriod period, decimal amount, string debit, string credit, long sequence = 1,
        LedgerAccountType creditType = LedgerAccountType.Equity)
    {
        var id = Guid.NewGuid();
        var date = new DateTimeOffset(period.StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var entry = new JournalEntry(id, date, "Capital transfer",
            [new(Guid.NewGuid(), id, date, new(debit, LedgerAccountType.Asset), amount, 0m, "Capital transfer"),
                new(Guid.NewGuid(), id, date, new(credit, creditType), 0m, amount, "Capital transfer")],
            new(EffectiveDate: period.StartDate));
        return new(entry, Guid.NewGuid(), period.PeriodId, null, null, sequence, date);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
