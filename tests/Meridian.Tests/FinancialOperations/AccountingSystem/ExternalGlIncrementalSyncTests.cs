using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.FinancialOperations.AccountingSystem;
using Xunit;

namespace Meridian.Tests.FinancialOperations.AccountingSystem;

/// <summary>Incremental external GL sync: change detection, post-close flags and watermark commits.</summary>
public sealed class ExternalGlIncrementalSyncTests : IDisposable
{
    private static readonly DateOnly ClosedThrough = new(2026, 3, 31);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"gl-sync-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static AccountingSystemJournalEntryDto Journal(string id, DateOnly date, decimal amount, string description = "entry") =>
        new(id, date, description, "USD", amount, amount,
        [
            new AccountingSystemJournalLineDto($"{id}-1", "ext-6100", "6100", "line", amount, 0m, "USD"),
            new AccountingSystemJournalLineDto($"{id}-2", "ext-1000", "1000", "line", 0m, amount, "USD")
        ]);

    private static ExternalGlJournalFingerprint Known(AccountingSystemJournalEntryDto journal) =>
        new(journal.ExternalJournalEntryId, journal.AccountingDate, ExternalGlChangeDetector.ContentHash(journal));

    private static ExternalGlSyncBatch Batch(bool complete, params AccountingSystemJournalEntryDto[] journals) =>
        new("xero", "fund-1|book-1", complete ? "cursor-2" : null, complete, journals, []);

    [Fact]
    public void BackdatedNewEntry_IsAPostCloseChange()
    {
        var result = ExternalGlChangeDetector.Detect([], Batch(true, Journal("J-1", new DateOnly(2026, 3, 15), 100m), Journal("J-2", new DateOnly(2026, 4, 2), 50m)), ClosedThrough);

        result.Changes.Should().HaveCount(2).And.OnlyContain(c => c.Kind == ExternalGlChangeKind.Added);
        result.PostCloseChanges.Should().ContainSingle().Which.ExternalJournalEntryId.Should().Be("J-1");
        result.CanAdvanceWatermark.Should().BeTrue();
    }

    [Fact]
    public void EditedAmountInClosedPeriod_IsRevisedAndFlagged()
    {
        var original = Journal("J-1", new DateOnly(2026, 3, 15), 100m);
        var result = ExternalGlChangeDetector.Detect([Known(original)], Batch(true, Journal("J-1", new DateOnly(2026, 3, 15), 110m)), ClosedThrough);

        var change = result.Changes.Should().ContainSingle().Subject;
        change.Kind.Should().Be(ExternalGlChangeKind.Revised);
        change.AffectsClosedPeriod.Should().BeTrue();
        change.PreviousContentHash.Should().NotBe(change.ContentHash);
    }

    [Fact]
    public void EntryMovedOutOfAClosedPeriod_IsFlagged()
    {
        var original = Journal("J-1", new DateOnly(2026, 3, 30), 100m);
        var result = ExternalGlChangeDetector.Detect([Known(original)], Batch(true, Journal("J-1", new DateOnly(2026, 4, 1), 100m)), ClosedThrough);

        result.PostCloseChanges.Should().ContainSingle().Which.PreviousAccountingDate.Should().Be(new DateOnly(2026, 3, 30));
    }

    [Fact]
    public void UnchangedEntry_ReportsNothing()
    {
        var journal = Journal("J-1", new DateOnly(2026, 3, 15), 100m);
        var result = ExternalGlChangeDetector.Detect([Known(journal)], Batch(true, journal), ClosedThrough);

        result.Changes.Should().BeEmpty();
        result.KnownJournals.Should().ContainSingle();
    }

    [Fact]
    public void IncompleteBatch_ReportsChangesButCannotAdvance()
    {
        var result = ExternalGlChangeDetector.Detect([], Batch(false, Journal("J-1", new DateOnly(2026, 4, 5), 10m)), ClosedThrough);

        result.Changes.Should().ContainSingle();
        result.CanAdvanceWatermark.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("incomplete"));
    }

    [Fact]
    public void MissingJournal_IsDeletedOnlyInACompleteDeclaredRescan()
    {
        var kept = Journal("J-1", new DateOnly(2026, 3, 10), 10m);
        var gone = Journal("J-2", new DateOnly(2026, 3, 11), 20m);
        var known = new[] { Known(kept), Known(gone) };

        var incremental = ExternalGlChangeDetector.Detect(known, Batch(true, kept), ClosedThrough);
        incremental.Changes.Should().BeEmpty("an incremental batch does not prove that an absent journal was deleted");

        // Missing from a complete rescan: deleted or re-dated outside the window. It is reported but stays known.
        var rescan = Batch(true, kept) with { FullRescanWindow = (new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)) };
        var result = ExternalGlChangeDetector.Detect(known, rescan, ClosedThrough);
        var missing = result.Changes.Should().ContainSingle().Subject;
        missing.Kind.Should().Be(ExternalGlChangeKind.MissingFromRescan);
        missing.AffectsClosedPeriod.Should().BeTrue();
        result.KnownJournals.Select(k => k.ExternalJournalEntryId).Should().Equal("J-1", "J-2");

        // A provider-reported deletion removes it.
        var reported = ExternalGlChangeDetector.Detect(known, Batch(true, kept) with { DeletedJournalEntryIds = ["J-2"] }, ClosedThrough);
        reported.Changes.Should().ContainSingle().Which.Kind.Should().Be(ExternalGlChangeKind.Deleted);
        reported.KnownJournals.Select(k => k.ExternalJournalEntryId).Should().Equal("J-1");
    }

    [Fact]
    public void ProviderReportedDeletion_OfUnknownJournal_IsAWarning()
    {
        var batch = Batch(true) with { DeletedJournalEntryIds = ["J-404"] };
        var result = ExternalGlChangeDetector.Detect([], batch, ClosedThrough);

        result.Changes.Should().BeEmpty();
        result.Warnings.Should().Contain(w => w.Contains("J-404"));
    }

    [Fact]
    public void DuplicateJournalInBatch_ProducesOneChange()
    {
        var result = ExternalGlChangeDetector.Detect([], Batch(true, Journal("J-1", new DateOnly(2026, 4, 1), 10m), Journal("J-1", new DateOnly(2026, 4, 1), 12m)), ClosedThrough);

        result.Changes.Should().ContainSingle();
        result.Warnings.Should().Contain(w => w.Contains("more than once"));
    }

    [Fact]
    public void ContentHash_IgnoresLineOrder_AndSeesDescriptionChanges()
    {
        var journal = Journal("J-1", new DateOnly(2026, 3, 1), 10m);
        var reordered = journal with { Lines = journal.Lines.Reverse().ToArray() };

        ExternalGlChangeDetector.ContentHash(reordered).Should().Be(ExternalGlChangeDetector.ContentHash(journal));
        ExternalGlChangeDetector.ContentHash(journal with { Description = "relabelled" }).Should().NotBe(ExternalGlChangeDetector.ContentHash(journal));
    }

    [Fact]
    public async Task Store_CommitsCompleteResults_AndRefusesStaleSequences()
    {
        var store = new FileExternalGlSyncStateStore(_directory);
        var empty = await store.LoadAsync("xero", "fund-1|book-1");
        empty.Watermark.Should().BeNull();

        var result = ExternalGlChangeDetector.Detect([], Batch(true, Journal("J-1", new DateOnly(2026, 4, 1), 10m)), ClosedThrough);
        (await store.CommitAsync("xero", "fund-1|book-1", 0, result, DateTimeOffset.UnixEpoch)).Should().BeTrue();
        (await store.CommitAsync("xero", "fund-1|book-1", 0, result, DateTimeOffset.UnixEpoch)).Should().BeFalse("sequence 0 is no longer current");

        var reloaded = await new FileExternalGlSyncStateStore(_directory).LoadAsync("xero", "fund-1|book-1");
        reloaded.Watermark!.Sequence.Should().Be(1);
        reloaded.Watermark.Cursor.Should().Be("cursor-2");
        reloaded.KnownJournals.Should().ContainSingle();

        var incomplete = ExternalGlChangeDetector.Detect(reloaded.KnownJournals, Batch(false), ClosedThrough);
        (await store.CommitAsync("xero", "fund-1|book-1", 1, incomplete, DateTimeOffset.UnixEpoch)).Should().BeFalse();
    }

    [Fact]
    public void ContentHash_TreatsEqualAmountsWithDifferentScaleAsTheSame()
    {
        var plain = Journal("J-1", new DateOnly(2026, 3, 1), 100m);
        var scaled = Journal("J-1", new DateOnly(2026, 3, 1), 100.00m);

        ExternalGlChangeDetector.ContentHash(scaled).Should().Be(ExternalGlChangeDetector.ContentHash(plain));
        ExternalGlChangeDetector.Detect([Known(plain)], Batch(true, scaled), ClosedThrough).Changes.Should().BeEmpty();
    }

    [Fact]
    public void BaselineRead_RecordsHistoryWithoutReportingLateEntries()
    {
        var batch = Batch(true, Journal("J-1", new DateOnly(2025, 12, 1), 100m), Journal("J-2", new DateOnly(2026, 3, 15), 50m)) with { IsBaseline = true };

        var result = ExternalGlChangeDetector.Detect([], batch, ClosedThrough);

        result.Changes.Should().BeEmpty();
        result.KnownJournals.Should().HaveCount(2);
        var act = () => ExternalGlChangeDetector.Detect(result.KnownJournals, batch, ClosedThrough);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Store_FailsLoudlyWhenEstablishedStateGoesMissing_AndSharesOneGatePerDirectory()
    {
        var first = new FileExternalGlSyncStateStore(_directory);
        var second = new FileExternalGlSyncStateStore(_directory);
        var result = ExternalGlChangeDetector.Detect([], Batch(true, Journal("J-1", new DateOnly(2026, 4, 1), 10m)), ClosedThrough);

        var commits = await Task.WhenAll(
            first.CommitAsync("xero", "fund-1|book-1", 0, result, DateTimeOffset.UnixEpoch),
            second.CommitAsync("xero", "fund-1|book-1", 0, result, DateTimeOffset.UnixEpoch));
        commits.Count(committed => committed).Should().Be(1, "only one of two concurrent commits from sequence 0 may succeed");

        foreach (var file in Directory.GetFiles(_directory, "*.json"))
            File.Delete(file);
        var act = () => first.LoadAsync("xero", "fund-1|book-1");
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing*");
    }
}
