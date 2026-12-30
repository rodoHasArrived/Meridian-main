using FluentAssertions;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Ledger;

public sealed class PostingLookupStreamTests
{
    [Fact]
    public async Task RetainedPosting_RestrictsTheDatabaseLookup_AndKeepsEarliestMatchingSequence()
    {
        using var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var book = Guid.NewGuid();
        var source = Guid.NewGuid();
        var selected = Record(2, null);
        var rows = new[]
        {
            Record(1, Guid.NewGuid().ToString("D")),
            Record(4, book.ToString("D").ToUpperInvariant()),
            Record(0, null) with { SourceEventId = Guid.NewGuid() },
            selected
        };
        var legacy = Substitute.For<ILedgerJournalStore>();
        legacy.GetByAggregateAsync(book, token).Returns(rows);
        var streaming = Substitute.For<ILedgerJournalStore, ILedgerJournalStreamReader>();
        var reader = (ILedgerJournalStreamReader)streaming;
        reader.StreamByAggregateAsync(book, source, token).Returns(rows.ToAsyncEnumerable());

        var before = await AccountingPostingCandidatePostService.FindExistingPostingAsync(legacy, book, source, token);
        var after = await AccountingPostingCandidatePostService.FindExistingPostingAsync(streaming, book, source, token);
        before.Should().BeSameAs(selected);
        after.Should().BeSameAs(selected);
        _ = reader.Received(1).StreamByAggregateAsync(book, source, token);
        await streaming.DidNotReceiveWithAnyArgs().GetByAggregateAsync(default, default);

        reader.StreamByAggregateAsync(book, source, token).Returns(Array.Empty<LedgerJournalEntryRecord>().ToAsyncEnumerable());
        (await AccountingPostingCandidatePostService.FindExistingPostingAsync(streaming, book, source, token))
            .Should().BeNull();

        LedgerJournalEntryRecord Record(long sequence, string? retainedBook)
        {
            var at = new DateTimeOffset(2026, 5, 12, 10, 30, 0, TimeSpan.Zero).AddMinutes(-sequence);
            var id = Guid.NewGuid();
            const string description = "Synthetic replay";
            var entry = new JournalEntry(id, at, description,
            [
                new LedgerEntry(Guid.NewGuid(), id, at, new("Cash", LedgerAccountType.Asset), 1m, 0m, description),
                new LedgerEntry(Guid.NewGuid(), id, at, new("Capital", LedgerAccountType.Equity), 0m, 1m, description)
            ], new JournalEntryMetadata(LedgerBook: retainedBook));
            return new(entry, book, Guid.NewGuid(), null, null, sequence, at, SourceEventId: source);
        }
    }
}
