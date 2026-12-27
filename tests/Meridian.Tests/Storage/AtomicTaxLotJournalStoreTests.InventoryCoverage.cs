using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    /// <summary>
    /// Coverage totals come from PostgreSQL for accounts that carry lots, and from single journals otherwise. They must
    /// equal the totals of every journal in the book, blocker for blocker and in the same order, because the
    /// general-ledger export retains them.
    /// </summary>
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task InventoryCoverage_EqualsTheTotalsOfTheWholeJournalHistoryAtEveryCutoff()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var bookId = Guid.NewGuid();
        var opened = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        await database.JournalStore.SaveLedgerBookAsync(new(bookId, "inventory-coverage", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Inventory coverage", "USD", opened, opened));
        var period = await database.JournalStore.SavePeriodAsync(new(Guid.NewGuid(), bookId, 2026, 5, "May",
            new(2026, 5, 1), new(2026, 5, 31), "Open", opened, null, 0), 0);
        var authority = await database.SeedLotReferenceAuthorityAsync(bookId, TestSecurityId, TestBookPositionId);
        await database.JournalStore.SaveTaxLotPolicyAsync(new(Guid.NewGuid(), bookId,
            new("Investment lots", LedgerAccountType.Asset), LedgerTaxLotReliefMethod.Fifo,
            "tax-policy-v1", new(2026, 5, 1), opened, opened));
        await database.JournalStore.AppendAssetPostingAsync((BuildAcquisitionCommand(bookId, period.PeriodId, period.Version) with
        { ReferenceVersions = authority.Versions }).WithComputedFingerprint());

        var renamed = Guid.NewGuid();
        const string dividend = """{"activityType":"DividendDeclared","ledgerView":"SecurityMaster"}""";
        (string Name, string Type, string? Symbol, string? Account, Guid? Security, string Metadata)[] lines =
        [
            ("Investment lots", "Asset", null, null, null, "{}"),
            ("Securities", "Asset", "AAA", "account-1", null, "{}"),
            ("Securities", "Asset", "AAA", "ACCOUNT-1", null, "{}"),
            ("Securities", "Asset", "OLD", "account-1", renamed, "{}"),
            ("Securities", "Asset", "NEW", "account-1", renamed, "{}"),
            ("Securities", "Asset", null, null, null, dividend),
            ("Securities", "Liability", "AAA", "account-1", null, "{}"),
            ("Dividend Receivable", "Asset", "AAA", "account-1", null, dividend),
            ("Dividend Receivable", "Asset", "AAA", "account-1", null, "{}"),
            ("Loan receivable", "Asset", "LOAN", null, null, "{}"),
            ("Prepaid", "Asset", " ", null, null, "{}"),
            ("Cash", "Asset", null, "account-1", null, "{}")
        ];
        var random = new Random(20261225);
        for (var i = 0; i < 90; i++)
        {
            // Several journals share a posting time, and the accounting date moves independently of it. A blocker names an
            // account but no amount, so equal amounts let balances cancel at one cut-off and not at another.
            var at = opened.AddDays(random.Next(1, 25));
            var (first, second) = (lines[i % lines.Length], lines[random.Next(lines.Length)]);
            await InsertJournalAsync(database.Options, bookId, period.PeriodId, at,
                random.Next(3) == 0 ? null : DateOnly.FromDateTime(at.UtcDateTime).AddDays(random.Next(-2, 3)),
                random.Next(2) * 200m - 100m, first, second);
        }

        var compared = new HashSet<int>();
        var lotAccountMatched = new HashSet<bool>();
        // Every accounting date with no posting cut-off, then every posting cut-off up to one accounting date.
        var cutoffs = Enumerable.Range(0, 27).Select(day => (AsOf: new DateOnly(2026, 5, 1).AddDays(day), Cutoff: (DateTimeOffset?)null))
            .Concat(Enumerable.Range(0, 27).Select(day => (new DateOnly(2026, 5, 20), (DateTimeOffset?)opened.AddDays(day))));
        foreach (var (asOf, cutoff) in cutoffs)
        {
            var snapshot = await database.JournalStore.CaptureOpenPositionReportingSnapshotAsync(
                new(LedgerBookId: bookId, EffectiveTo: asOf, OccurredTo: cutoff), period.PeriodId);
            var history = await database.JournalStore.QueryAsync(new(LedgerBookId: bookId, EffectiveTo: asOf, OccurredTo: cutoff));

            var expected = CoverageFromHistory(history, snapshot.OpenPositions!);

            snapshot.OpenPositions!.CoverageBlockers.Select(static blocker => (blocker.Account.ToString(), blocker.Reason))
                .Should().Equal(expected, "at {0}, posted by {1}", asOf, cutoff);
            compared.Add(expected.Count);
            lotAccountMatched.Add(!expected.Any(static blocker => blocker.Account == "Investment lots"));
        }
        lotAccountMatched.Should().HaveCount(2, "the lot account must reconcile at some cut-offs and not at others");
        compared.Max().Should().BeGreaterThan(4, "the fixture must exercise unknown, unmatched and matched accounts");
    }

    // The rule stated over every journal of the book, as the export applied it before the totals moved to the database.
    private static List<(string Account, string Reason)> CoverageFromHistory(
        IReadOnlyList<LedgerJournalEntryRecord> history, LedgerReportingOpenPositions positions)
    {
        var classified = history.SelectMany(record => record.Entry.Lines.Select(line => (Line: line,
            Role: LedgerInventoryAccountRoleClassifier.Classify(line, record.Entry.Metadata, positions.HistoricalLotAccounts)))).ToArray();
        IEnumerable<(LedgerAccount Account, decimal Balance)> Totals(LedgerInventoryAccountRole role) => classified
            .Where(row => row.Role == role).GroupBy(static row => row.Line.Account)
            .Select(static group => (group.Key, group.Sum(static row => row.Line.Debit - row.Line.Credit)));
        var carrying = Totals(LedgerInventoryAccountRole.LotCarrying).ToArray();
        return Totals(LedgerInventoryAccountRole.UnknownInstrumentAsset).Where(static row => row.Balance != 0m)
            .Select(static row => (row.Account.ToString(), "An instrument asset has no source-proven non-lot role or canonical acquisition carrying account; inventory coverage is unavailable."))
            .Concat(carrying.Concat(positions.HistoricalLotAccounts.Except(carrying.Select(static row => row.Account)).Select(static account => (account, 0m)))
                .Where(row => row.Item2 != positions.Lots.Where(lot => lot.Account == row.Item1).Sum(static lot => lot.ToOpenLot().OpenFunctionalCostBasis))
                .Select(static row => (row.Item1.ToString(), $"Canonical open basis does not reconcile to journal carrying account '{row.Item1}'. Missing lots or unsupported valuation adjustments require review.")))
            .ToList();
    }

    // Written directly with triggers off: posting guards refuse the unproven accounts these reports must still flag.
    private static async Task InsertJournalAsync(LedgerJournalStoreOptions options, Guid bookId, Guid periodId, DateTimeOffset at,
        DateOnly? effectiveDate, decimal amount, params (string Name, string Type, string? Symbol, string? Account, Guid? Security, string Metadata)[] lines)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            set session_replication_role = replica;
            insert into "{options.SchemaName}".journal_entries (journal_entry_id, aggregate_id, period_id, accounting_basis, accounting_policy_id,
                accounting_policy_version, posting_kind, occurred_at, description, metadata, created_at)
            values (@id, @book, @period, 'Primary', 'test', 'v1', 'Originating', @at, 'Synthetic', @metadata::jsonb
                || case when @effective::text is null then jsonb_build_object() else jsonb_build_object('effectiveDate', @effective::text) end, @at);
            insert into "{options.SchemaName}".journal_legs (entry_id, journal_entry_id, line_no, aggregate_id, period_id, occurred_at, account_name,
                account_type, symbol, financial_account_id, account_security_id, debit, credit, description)
            select gen_random_uuid(), @id, n, @book, @period, @at, name, type, symbol, account, security,
                greatest(signed, 0), greatest(-signed, 0), 'Synthetic'
            from unnest(@names, @types, @symbols, @accounts, @securities, @amounts) with ordinality l(name, type, symbol, account, security, signed, n);
            """;
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("book", bookId);
        command.Parameters.AddWithValue("period", periodId);
        command.Parameters.AddWithValue("at", at.UtcDateTime);
        command.Parameters.AddWithValue("metadata", lines[0].Metadata);
        command.Parameters.Add(new NpgsqlParameter("effective", NpgsqlTypes.NpgsqlDbType.Text)
        { Value = (object?)effectiveDate?.ToString("yyyy-MM-dd") ?? DBNull.Value });
        command.Parameters.AddWithValue("names", lines.Select(static line => line.Name).ToArray());
        command.Parameters.AddWithValue("types", lines.Select(static line => line.Type).ToArray());
        command.Parameters.AddWithValue("symbols", lines.Select(static line => line.Symbol).ToArray());
        command.Parameters.AddWithValue("accounts", lines.Select(static line => line.Account).ToArray());
        command.Parameters.AddWithValue("securities", lines.Select(static line => line.Security).ToArray());
        command.Parameters.AddWithValue("amounts", lines.Select((_, i) => i == 0 ? amount : -amount / (lines.Length - 1)).ToArray());
        await command.ExecuteNonQueryAsync();
    }
}
