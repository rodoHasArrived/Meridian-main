using FluentAssertions;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PaddedDecimals_ExactJournalAndCurrencySurviveRestart()
    {
        // The number fits decimal exactly. PostgreSQL stores nine additional
        // fractional zeros in each numeric(38,10) column.
        const decimal amount = 7922816251426433759354395033.5m;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (seed, _) = await PrepareReferencePostingAsync(database, disposal: false);
        var write = BuildJournalWrite(seed.LedgerBookId, seed.Journal.PeriodId, seed.SourceEventId,
            "padded-journal", amount: amount);
        await database.JournalStore.AppendAsync(write, ct);
        var before = await database.JournalStore.VerifyLedgerEventAuditAsync(ct);

        var restarted = database.RestartJournalStore();
        var entry = (await restarted.GetByPeriodAsync(write.PeriodId, ct)).Should().ContainSingle().Which.Entry;
        entry.JournalEntryId.Should().Be(write.Entry.JournalEntryId);
        entry.Lines.Should().HaveCount(2);
        entry.Lines[0].Debit.Should().Be(amount);
        entry.Lines[0].Currency!.TransactionDebit.Should().Be(amount);
        entry.Lines[1].Credit.Should().Be(amount);
        entry.Lines[1].Currency!.TransactionCredit.Should().Be(amount);
        (await restarted.VerifyLedgerEventAuditAsync(ct)).Should().Be(before);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PaddedDecimals_LotAndMutationRetainEveryDigitOnExactReplay()
    {
        const decimal quantity = 1234567890123456789.123456789m;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (seed, _) = await PrepareReferencePostingAsync(database, disposal: false);
        var original = seed.AcquisitionLot!;
        var journal = BuildJournalWrite(seed.LedgerBookId, seed.Journal.PeriodId,
            seed.SourceEventId, seed.IdempotencyKey, amount: quantity);
        var command = (seed with
        {
            Journal = journal,
            AcquisitionLot = original with
            {
                OriginalQuantity = quantity,
                OpenQuantity = quantity,
                UnitCost = 1m,
                SourceJournalEntryId = journal.Entry.JournalEntryId,
                Acquisition = original.Acquisition! with { TransactionCostBasis = quantity, FunctionalCostBasis = quantity }
            }
        }).WithComputedFingerprint();

        var posted = await database.JournalStore.AppendAssetPostingAsync(command, ct);
        posted.IsExactReplay.Should().BeFalse();
        var before = await database.JournalStore.VerifyLedgerEventAuditAsync(ct);
        var restarted = database.RestartJournalStore();
        var retained = (await restarted.GetTaxLotsByIdsAsync(command.LedgerBookId, [original.TaxLotRecordId], ct))
            .Should().ContainSingle().Which;
        retained.OriginalQuantity.Should().Be(quantity);
        retained.OpenQuantity.Should().Be(quantity);
        var replay = await restarted.AppendAssetPostingAsync(command, ct);
        replay.IsExactReplay.Should().BeTrue();
        replay.CanonicalFingerprint.Should().Be(command.CanonicalFingerprint);
        replay.Journal.Entry.JournalEntryId.Should().Be(journal.Entry.JournalEntryId);
        var mutation = replay.Mutations.Should().ContainSingle().Which;
        mutation.QuantityDelta.Should().Be(quantity);
        mutation.QuantityAfter.Should().Be(quantity);
        mutation.CostBasis.Should().Be(quantity);
        (await restarted.VerifyLedgerEventAuditAsync(ct)).Should().Be(before);
    }
}
