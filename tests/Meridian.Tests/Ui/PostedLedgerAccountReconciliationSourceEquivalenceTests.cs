using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The journal index in <see cref="PostedLedgerAccountReconciliationSource"/> (2026-12-15) is a
/// performance change only. These cases hold it to the previous implementation, kept verbatim as
/// <see cref="LegacyPostedLedgerAccountReconciliationSource"/>, over seeded books that mix fully
/// covered, shared-origin, short, SecurityId-keyed, re-keyed, valuation-marked, unsupported-opening,
/// repeated-journal-id, missing-origin and foreign-account positions, with journals interleaved.
/// </summary>
public sealed class PostedLedgerAccountReconciliationSourceEquivalenceTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 11, 12, 18, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 12, false)]
    [InlineData(2, 30, false)]
    [InlineData(3, 60, false)]
    [InlineData(4, 25, true)]
    [InlineData(5, 45, false)]
    public async Task CompareAsync_MatchesPreviousImplementation(int seed, int symbols, bool laterActivity)
    {
        var book = BuildBook(seed, symbols, laterActivity);

        var expected = await new LegacyPostedLedgerAccountReconciliationSource(book.Store)
            .CompareAsync(book.Book, book.AccountId, book.Provider, 0.01m);
        var actual = await new PostedLedgerAccountReconciliationSource(book.Store)
            .CompareAsync(book.Book, book.AccountId, book.Provider, 0.01m);

        actual.Should().Equal(expected);
        // Guard the fixture itself: it must exercise matched, broken and blocked positions alike.
        if (!laterActivity)
        {
            actual.Should().Contain(l => l.Dimension.StartsWith("posted-ledger-position", StringComparison.Ordinal)
                && l.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
            actual.Should().Contain(l => l.Status == ProviderLedgerReconciliationCheckStatusDto.Break);
        }
        actual.Should().Contain(l => l.Status == ProviderLedgerReconciliationCheckStatusDto.Blocked);
    }

    private sealed record SeededBook(LedgerBookDto Book, Guid AccountId, FundAccountBrokerageSyncActivityDto Provider, ILedgerJournalStore Store);

    private static SeededBook BuildBook(int seed, int symbolCount, bool laterActivity)
    {
        var random = new Random(seed);
        Guid NextGuid()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        var bookId = NextGuid();
        var accountId = NextGuid();
        var account = accountId.ToString("D");
        var book = new LedgerBookDto(bookId, "fund-a", accountId, FundStructureNodeKindDto.Account, "Account book", "USD",
            Cutoff.AddDays(-400), Cutoff.AddDays(-400));
        var records = new List<LedgerJournalEntryRecord>();
        var lots = new Dictionary<LedgerAccount, List<LedgerTaxLotRecord>>();
        var positions = new List<FundAccountBrokeragePositionDto>();
        long sequence = 0;

        LedgerJournalEntryRecord Journal(DateTimeOffset at, IReadOnlyList<LedgerEntry> lines, JournalEntryMetadata metadata, Guid? id = null)
        {
            var journalId = id ?? lines[0].JournalEntryId;
            return new(new JournalEntry(journalId, at, lines[0].Description, lines, metadata), accountId, NextGuid(), null, null, ++sequence, at);
        }

        LedgerTaxLotRecord Lot(LedgerAccount lotAccount, Guid? origin, DateTimeOffset at, decimal quantity, decimal unitCost,
            Guid securityId, Guid positionId, bool isShort)
        {
            var lotId = NextGuid();
            var date = DateOnly.FromDateTime(at.UtcDateTime);
            var evidence = new RetainedEvidenceIdentityDto("source", "evidence://source", new string('a', 64), "broker", "fill-" + lotId.ToString("N"),
                "Accepted", "reviewer", at, date, 1, at, "retainer", "OpenLotAcquisition", lotId.ToString("D"));
            return new(lotId, bookId, lotAccount, "lot-" + lotId.ToString("N"), date, quantity, quantity, unitCost, "USD", at, at,
                SourceJournalEntryId: origin, Version: 1, SecurityId: securityId, BookPositionId: positionId,
                Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, quantity * unitCost, quantity * unitCost, date, null, [evidence])
                {
                    Direction = isShort ? OpenLotDirection.Short : OpenLotDirection.Long
                });
        }

        for (var s = 0; s < symbolCount; s++)
        {
            var symbol = $"SYM{s:D3}";
            var securityId = NextGuid();
            var positionId = NextGuid();
            var variant = s % 10;
            var isShort = variant == 3;
            var key = variant == 4 ? LedgerSecurityKey.From(securityId, symbol) : LedgerSecurityKey.Unresolved(symbol);
            var positionAccount = isShort ? LedgerAccounts.ShortSecuritiesPayable(key, account) : LedgerAccounts.Securities(key, account);
            var dimensions = new LedgerLineDimensionSet(InstrumentId: securityId) { PositionId = positionId };
            var accountLots = new List<LedgerTaxLotRecord>();
            var quantity = 0m;
            var cost = 0m;
            var lotCount = 1 + random.Next(4);
            for (var l = 0; l < lotCount; l++)
            {
                var at = Cutoff.AddDays(-random.Next(2, 300)).AddMinutes(-random.Next(0, 600));
                var lotQuantity = 1m + random.Next(5);
                var unitCost = 20m + random.Next(80);
                var lotCost = lotQuantity * unitCost;
                var journalId = NextGuid();
                var lines = isShort
                    ? new List<LedgerEntry>
                    {
                        new(NextGuid(), journalId, at, LedgerAccounts.CashFor(account), lotCost, 0m, "Short", dimensions),
                        new(NextGuid(), journalId, at, positionAccount, 0m, lotCost, "Short", dimensions)
                    }
                    : new List<LedgerEntry>
                    {
                        new(NextGuid(), journalId, at, positionAccount, lotCost, 0m, "Buy", dimensions),
                        new(NextGuid(), journalId, at, LedgerAccounts.CapitalAccountFor(account), 0m, lotCost, "Buy", dimensions)
                    };
                // Shared origin: a second lot splits the same acquisition.
                var split = variant == 1 && l == 0;
                records.Add(Journal(at, lines, new JournalEntryMetadata(SecurityId: securityId), journalId));
                if (split)
                {
                    accountLots.Add(Lot(positionAccount, journalId, at, lotQuantity, unitCost / 2m, securityId, positionId, isShort));
                    accountLots.Add(Lot(positionAccount, journalId, at, lotQuantity, unitCost / 2m, securityId, positionId, isShort));
                    quantity += 2m * lotQuantity;
                }
                else
                {
                    accountLots.Add(Lot(positionAccount, variant == 7 && l == 0 ? null : journalId, at, lotQuantity, unitCost,
                        securityId, positionId, isShort));
                    quantity += lotQuantity;
                }
                cost += lotCost;
                // The same journal id retained twice is ambiguous.
                if (variant == 6 && l == 0)
                    records.Add(Journal(at, lines, new JournalEntryMetadata(SecurityId: securityId), journalId));
            }

            switch (variant)
            {
                case 2:
                    // An imported opening with no canonical lot leaves the total unsupported.
                    var openingId = NextGuid();
                    var openingAt = Cutoff.AddDays(-350);
                    records.Add(Journal(openingAt,
                    [
                        new(NextGuid(), openingId, openingAt, positionAccount, 500m, 0m, "Opening", dimensions),
                        new(NextGuid(), openingId, openingAt, LedgerAccounts.CapitalAccountFor(account), 0m, 500m, "Opening", dimensions)
                    ], new JournalEntryMetadata(SecurityId: securityId)));
                    break;
                case 5:
                    // A governed re-key reclass touching the account is skipped by coverage.
                    var rekeyId = NextGuid();
                    var rekeyAt = Cutoff.AddDays(-1);
                    records.Add(Journal(rekeyAt,
                    [
                        new(NextGuid(), rekeyId, rekeyAt, positionAccount, 75m, 0m, "Re-key", dimensions),
                        new(NextGuid(), rekeyId, rekeyAt, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(symbol + "X"), account), 0m, 75m, "Re-key", dimensions)
                    ], new JournalEntryMetadata(SecurityId: securityId, Tags: new Dictionary<string, string> { [LedgerAccountRekeyRules.JournalTag] = "legacy" })));
                    break;
                case 8:
                    records.Add(Mark(book, account, symbol, securityId, positionAccount, NextGuid, ++sequence, accountId));
                    break;
                case 9:
                    // Another financial account's position in the same book is out of scope.
                    var foreignId = NextGuid();
                    var foreignAt = Cutoff.AddDays(-3);
                    var foreign = NextGuid().ToString("D");
                    records.Add(Journal(foreignAt,
                    [
                        new(NextGuid(), foreignId, foreignAt, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(symbol), foreign), 40m, 0m, "Foreign", dimensions),
                        new(NextGuid(), foreignId, foreignAt, LedgerAccounts.CashFor(foreign), 0m, 40m, "Foreign", dimensions)
                    ], new JournalEntryMetadata(SecurityId: securityId)));
                    break;
            }

            lots[positionAccount] = accountLots;
            // Every third broker row disagrees, so matched and broken comparisons both appear.
            var brokerQuantity = (isShort ? -quantity : quantity) + (s % 3 == 0 ? 1m : 0m);
            var average = cost / quantity;
            if (s % 11 != 10)
                positions.Add(new(symbol, brokerQuantity, average, average, cost, 0m, "us_equity", null, Currency: "USD"));
        }

        // A broker-only holding with no ledger account.
        positions.Add(new("ZZZ", 3m, 10m, 10m, 30m, 0m, "us_equity", null, Currency: "USD"));
        if (laterActivity)
        {
            var laterId = NextGuid();
            var laterAt = Cutoff.AddDays(1);
            records.Add(Journal(laterAt,
            [
                new(NextGuid(), laterId, laterAt, LedgerAccounts.CashFor(account), 10m, 0m, "Later", null),
                new(NextGuid(), laterId, laterAt, LedgerAccounts.CapitalAccountFor(account), 0m, 10m, "Later", null)
            ], new JournalEntryMetadata()));
        }

        var interleaved = records.OrderBy(_ => random.Next()).ToArray();
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(interleaved);
        store.ListOpenTaxLotsAsync(Arg.Any<Guid>(), Arg.Any<LedgerAccount>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<LedgerTaxLotRecord>)(call.ArgAt<Guid>(0) == bookId
                && lots.TryGetValue(call.ArgAt<LedgerAccount>(1), out var found) ? found.ToArray() : []));
        var provider = new FundAccountBrokerageSyncActivityDto(accountId, null!, null!, new(25m, 255m, 0m, "USD", 0m),
            positions, [], [], [], Cutoff, "raw", "projection");
        return new SeededBook(book, accountId, provider, store);
    }

    private static LedgerJournalEntryRecord Mark(LedgerBookDto book, string account, string symbol, Guid securityId,
        LedgerAccount positionAccount, Func<Guid> nextGuid, long sequence, Guid accountId)
    {
        var id = nextGuid();
        var at = Cutoff.AddHours(-1);
        var date = DateOnly.FromDateTime(at.UtcDateTime);
        var json = JsonSerializer.Serialize(new[] { new ValuationMarkEvidence(book.FundProfileId, symbol, securityId, account,
            date, date, 115m, DailyPortfolioPriceConfidence.High, 1, DailyPortfolioPriceConfidence.Medium,
            "retained-policy-v1", "evidence://closing-mark") });
        var metadata = new JournalEntryMetadata(ActivityType: "ManualJournalEntry", Symbol: symbol, SecurityId: securityId,
            EffectiveDate: date, IdempotencyKey: "fair-value|retained", Tags: new Dictionary<string, string>
            {
                [ValuationMarkEvidenceGuard.EvidenceTag] = json,
                [ValuationMarkEvidenceGuard.DigestTag] = Sha256Digest.ComputeUtf8(json)
            });
        var dimensions = new LedgerLineDimensionSet(FundId: book.FundProfileId, InstrumentId: securityId, AccountId: account);
        return new(new JournalEntry(id, at, "Retained mark",
            [new(nextGuid(), id, at, positionAccount, 30m, 0m, "Retained mark", dimensions, new LedgerEntryCurrency("USD", "USD", 30m, 0m, 1m)),
             new(nextGuid(), id, at, LedgerAccounts.UnrealizedGainFor(account), 0m, 30m, "Retained mark", dimensions,
                new LedgerEntryCurrency("USD", "USD", 0m, 30m, 1m))], metadata),
            accountId, nextGuid(), null, null, sequence, at);
    }
}
