using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

/// <summary>
/// Multi-book period isolation through the governed close workflow: two parallel books on one
/// fund-structure node consume the same synthetic economic event, and closing one book's period
/// must not lock, version or otherwise mutate the other book's period.
/// </summary>
/// <remarks>
/// Books, policies and amounts are synthetic. They illustrate book separation only and do not
/// establish any GAAP, statutory or tax requirement.
/// </remarks>
public sealed partial class LedgerBookServiceTests
{
    [Fact]
    public async Task MultiBook_GovernedSoftCloseOfOneBookLeavesTheParallelBookOpenAndPostable()
    {
        var store = new InMemoryLedgerJournalStore();
        var service = new PostgresLedgerBookService(store);
        var nodeId = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var primary = await service.CreateBookAsync(new CreateLedgerBookRequest(
            "alpha-fund", nodeId, FundStructureNodeKindDto.Fund, "Alpha synthetic primary book", "USD",
            AccountingBasis: AccountingBasisKindDto.Primary, AccountingPolicyId: "synthetic-primary", AccountingPolicyVersion: "v1"));
        var gaap = await service.CreateBookAsync(new CreateLedgerBookRequest(
            "alpha-fund", nodeId, FundStructureNodeKindDto.Fund, "Alpha synthetic GAAP book", "USD",
            AccountingBasis: AccountingBasisKindDto.Gaap, AccountingPolicyId: "synthetic-gaap", AccountingPolicyVersion: "v1"));
        var primaryPeriod = await service.CreatePeriodAsync(new CreateLedgerPeriodRequest(
            primary.LedgerBookId, 2026, 1, "2026-P01", new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        var gaapPeriod = await service.CreatePeriodAsync(new CreateLedgerPeriodRequest(
            gaap.LedgerBookId, 2026, 1, "2026-P01", new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        var closed = await service.ClosePeriodAsync(primaryPeriod.PeriodId, new CloseLedgerPeriodRequest(
            LedgerPeriodCloseKindDto.SoftClose, ClosedBy: "fund-controller", Notes: "Synthetic primary-book close."));
        closed.Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);

        var sharedEventId = Guid.Parse("d0000000-0000-0000-0000-000000000001");
        var blocked = () => store.AppendAsync(SharedEventPurchase(primary, primaryPeriod, sharedEventId));
        await blocked.Should().ThrowAsync<LedgerValidationException>().WithMessage("*soft-closed*");

        await store.AppendAsync(SharedEventPurchase(gaap, gaapPeriod, sharedEventId));

        (await store.GetPeriodAsync(primaryPeriod.PeriodId))!.Status.Should().Be("SoftClosed");
        var otherPeriod = await store.GetPeriodAsync(gaapPeriod.PeriodId);
        otherPeriod!.Status.Should().Be("Open");
        otherPeriod.ClosedAt.Should().BeNull();
        otherPeriod.Version.Should().Be(gaapPeriod.Version, "closing another book must not version this book's period");
        (await service.ListOpenPeriodsAsync(gaap.LedgerBookId)).Should().ContainSingle(p => p.PeriodId == gaapPeriod.PeriodId);
        (await service.ListOpenPeriodsAsync(primary.LedgerBookId)).Should().BeEmpty();
        (await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: primary.LedgerBookId))).Should().BeEmpty();
        (await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: gaap.LedgerBookId))).Should().ContainSingle()
            .Which.SourceEventId.Should().Be(sharedEventId);
    }

    private static LedgerJournalEntryWrite SharedEventPurchase(LedgerBookDto book, LedgerPeriodDto period, Guid sourceEventId)
    {
        var at = DateTimeOffset.Parse("2026-01-10T15:00:00Z");
        var journalId = Guid.NewGuid();
        const string description = "Synthetic shared-event purchase";
        // Book-scoped posting identity: the aggregate is the ledger book, so the same source event
        // stays postable once in every book that independently consumes it.
        return new LedgerJournalEntryWrite(
            new JournalEntry(journalId, at, description,
            [
                new LedgerEntry(Guid.NewGuid(), journalId, at, new LedgerAccount("Investment", LedgerAccountType.Asset), 100m, 0m, description),
                new LedgerEntry(Guid.NewGuid(), journalId, at, new LedgerAccount("Cash", LedgerAccountType.Asset), 0m, 100m, description)
            ]),
            AggregateId: book.LedgerBookId,
            PeriodId: period.PeriodId,
            AccountingBasis: book.AccountingBasis,
            AccountingPolicyId: book.AccountingPolicyId,
            AccountingPolicyVersion: book.AccountingPolicyVersion,
            SourceEventId: sourceEventId,
            LedgerBookId: book.LedgerBookId);
    }
}
