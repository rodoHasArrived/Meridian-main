using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using static Meridian.Tests.FinancialOperations.Exchange.LedgerWorkbookFixture;

namespace Meridian.Tests.Ui;

/// <summary>What stays behind after an import: the profile it used, a receipt, and a warning about journals known under another name.</summary>
public sealed partial class JournalFileImportServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-journal-import-" + Guid.NewGuid().ToString("N"));
    private static readonly JournalFileImportScope Scope = new(null, null, Fund);

    [Fact]
    public async Task Acceptance_LeavesAReceiptWithTheProfileThatWasUsed()
    {
        var registry = new JournalFileImportRegistry(_root);
        var fixture = await CreateAsync(registry);
        var saved = await registry.SaveProfileAsync(Scope, Profile(), 0, Actor);
        var request = Request(saved.Profile, [.. PurchaseRows, "JE-200,2026-03-31,1200,10,,USD,", "JE-200,2026-03-31,1000,,9,USD,"]);

        var preview = await fixture.Service.PreviewAsync(request);
        (await registry.ListReceiptsAsync(Scope, Book)).Receipts.Should().BeEmpty("a preview retains nothing");
        var receipt = await fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint));

        preview.ProfileRetained.Should().BeTrue();
        receipt.Retained.Should().BeTrue();
        // A new instance reads only the retained files, as after a restart.
        var retained = (await new JournalFileImportRegistry(_root).ListReceiptsAsync(Scope, Book)).Receipts.Should().ContainSingle().Subject;
        retained.ReceiptId.Should().Be(receipt.ReceiptId);
        retained.State.Should().Be(JournalFileImportReceiptStateDto.Completed);
        (retained.FileName, retained.FileSha256, retained.Actor, retained.EntityId).Should().Be(("journals.csv", preview.FileSha256, Actor, Entity));
        retained.PlannedJournals.Should().Equal("JE-100");
        retained.CreatedDrafts.Should().Equal(receipt.CreatedDrafts);
        retained.RejectedJournals.Should().Equal("JE-200");
        retained.CurrencyTotals.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Currency = "USD", SourceDebits = 1015m, NewDebits = 1005m, InvalidDebits = 10m });
        JournalFileStaging.ProfileFingerprint(retained.Profile).Should().Be(preview.ProfileFingerprint, "the evidence on the draft names this profile");
        (await registry.ListReceiptsAsync(Scope, Guid.NewGuid())).Receipts.Should().BeEmpty("receipts are listed per ledger book");
    }

    [Fact]
    public async Task CancelledAcceptance_LeavesAnInterruptedReceipt_AndTheRestResumes()
    {
        var registry = new JournalFileImportRegistry(_root);
        using var cancellation = new CancellationTokenSource();
        var fixture = await CreateAsync(registry);
        var rows = Enumerable.Range(1, 5).SelectMany(i => new[] { $"JE-{i},2026-03-31,1200,{i},,USD,", $"JE-{i},2026-03-31,1000,,{i},USD," }).ToArray();
        var request = Request(Profile(), rows);
        var preview = await fixture.Service.PreviewAsync(request);
        // Cancels as soon as the second draft exists.
        var watcher = new CancellingDraftStore(fixture.Drafts, cancellation, cancelAfter: 2);
        var interrupted = await CreateServiceAsync(watcher, registry);

        await FluentActions.Awaiting(() => interrupted.AcceptAsync(new(request, preview.PreviewFingerprint), cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var receipt = (await registry.ListReceiptsAsync(Scope, Book)).Receipts.Single();
        receipt.State.Should().Be(JournalFileImportReceiptStateDto.Interrupted);
        receipt.PlannedJournals.Should().HaveCount(5);
        receipt.CreatedDrafts.Select(draft => draft.ExternalJournalId).Should().Equal("JE-1", "JE-2");

        var resumed = await fixture.Service.PreviewAsync(request);
        (resumed.DuplicateCount, resumed.NewCount).Should().Be((2, 3));
        await fixture.Service.AcceptAsync(new(request, resumed.PreviewFingerprint));
        var drafts = await fixture.Drafts.ListAsync(Fund, Book);
        drafts.Should().HaveCount(5);
        // 1 + 2 + 3 + 4 + 5 = 15.
        drafts.SelectMany(draft => draft.Lines).Where(line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(line => line.Amount).Should().Be(15m);
        (await registry.ListReceiptsAsync(Scope, Book)).Receipts.Select(r => r.State).Should()
            .Equal(JournalFileImportReceiptStateDto.Completed, JournalFileImportReceiptStateDto.Interrupted);
    }

    [Fact]
    public async Task ReceiptThatCannotBeWritten_StopsBeforeAnyDraft()
    {
        // The registry's root is an ordinary file, so its directories cannot be created.
        Directory.CreateDirectory(_root);
        var blocked = Path.Combine(_root, "blocked");
        await File.WriteAllTextAsync(blocked, "");
        var fixture = await CreateAsync(new JournalFileImportRegistry(blocked));
        var request = Request(Profile(), PurchaseRows);
        var preview = await fixture.Service.PreviewAsync(request);

        await FluentActions.Awaiting(() => fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint))).Should().ThrowAsync<IOException>();

        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty();
    }

    [Fact]
    public async Task ProfileThatContradictsItsSavedRevision_IsRefused_ButAnUnsavedOneStillPreviews()
    {
        var registry = new JournalFileImportRegistry(_root);
        var fixture = await CreateAsync(registry);

        (await fixture.Service.PreviewAsync(Request(Profile(), PurchaseRows))).ProfileRetained.Should().BeFalse();
        var saved = await registry.SaveProfileAsync(Scope, Profile(), 0, Actor);
        var altered = saved.Profile with { AccountMappings = [.. saved.Profile.AccountMappings.Where(m => m.ExternalAccount != "1000"), new("1000", "Equity:Capital")] };

        await FluentActions.Awaiting(() => fixture.Service.PreviewAsync(Request(altered, PurchaseRows)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*revision 1 is saved with different content*");
    }

    [Fact]
    public async Task SameJournalUnderAnotherNamespace_IsFlagged_ButEqualAmountsAloneAreNot()
    {
        var fixture = await CreateAsync();
        var original = Request(Profile(), PurchaseRows);
        await fixture.Service.AcceptAsync(new(original, (await fixture.Service.PreviewAsync(original)).PreviewFingerprint));
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Single();

        // JE-100 is the identical journal; JE-101 has the same date, accounts and amounts under another number.
        var renamed = Request(Profile() with { ProfileId = "renamed-gl", SourceNamespace = "renamed-gl" },
            [.. PurchaseRows, .. PurchaseRows.Select(row => row.Replace("JE-100", "JE-101"))]);
        var preview = await fixture.Service.PreviewAsync(renamed);

        preview.Journals.Should().OnlyContain(journal => journal.Disposition == JournalFileJournalDispositionDto.New,
            "two ledgers can use the same numbers, so the operator decides");
        preview.PossibleDuplicates.Should().Equal(new JournalFileImportPossibleDuplicateDto("JE-100", draft.JournalEntryId, "synthetic-gl"));
    }

    [Fact]
    public async Task RowWithoutAJournalNumber_ReturnsTheWholeFile_SoNoPartialJournalIsImported()
    {
        // JE-7 is 100/100 plus a 50/50 pair that lost its number. Correcting only that pair would draft JE-7 for 50.
        var fixture = await CreateAsync();
        var preview = await fixture.Service.PreviewAsync(Request(Profile(), "JE-7,2026-03-31,1200,100,,USD,", "JE-7,2026-03-31,1000,,100,USD,",
            ",2026-03-31,1200,50,,USD,", ",2026-03-31,1000,,50,USD,"));

        preview.RejectedRowsCsv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(5, "the header and all four rows");
        preview.RejectedRowsCsv.Should().Contain("JE-7,2026-03-31,1200,100");
    }

    [Fact]
    public async Task WorkbookRedeliveryOfAnImportedCsv_CreatesNothing()
    {
        var fixture = await CreateAsync();
        var csv = Request(Profile(), PurchaseRows);
        await fixture.Service.AcceptAsync(new(csv, (await fixture.Service.PreviewAsync(csv)).PreviewFingerprint));

        static string[] Line(string account, string debit, string credit) => [Text("JE-100"), Date("46112"), Text(account), debit, credit, Text("USD"), Text("Buy 100 EXAMPLE-EQUITY")];
        var workbook = csv with
        {
            FileName = "journals.xlsx",
            ContentBase64 = Convert.ToBase64String(Workbook(Header.Split(',').Select(Text).ToArray(),
                Line("1200", Number("1000"), Blank), Line("5100", Number("5"), Blank), Line("1000", Blank, Number("1005"))))
        };
        var preview = await fixture.Service.PreviewAsync(workbook);

        preview.Journals.Should().ContainSingle().Which.Disposition.Should().Be(JournalFileJournalDispositionDto.Duplicate);
        preview.SourceNotes.Should().ContainSingle();
    }

    /// <summary>Passes everything through, and cancels once the given number of drafts exists.</summary>
    private sealed class CancellingDraftStore(IManualJournalEntryDraftStore inner, CancellationTokenSource cancellation, int cancelAfter) : IManualJournalEntryDraftStore
    {
        private int _saved;

        public Task<IReadOnlyList<string>> ListFundProfileIdsAsync(CancellationToken ct = default) => inner.ListFundProfileIdsAsync(ct);

        public Task<IReadOnlyList<ManualJournalEntryDraftDto>> ListAsync(string fundProfileId, Guid? ledgerBookId = null, CancellationToken ct = default,
            string? tenantId = null, string? companyId = null) => inner.ListAsync(fundProfileId, ledgerBookId, ct, tenantId, companyId);

        public Task<ManualJournalEntryDraftDto?> GetAsync(string fundProfileId, Guid journalEntryId, CancellationToken ct = default,
            string? tenantId = null, string? companyId = null) => inner.GetAsync(fundProfileId, journalEntryId, ct, tenantId, companyId);

        public Task SaveAsync(ManualJournalEntryDraftDto draft, CancellationToken ct = default) => SaveBatchAsync([draft], ct);

        public async Task SaveBatchAsync(IReadOnlyList<ManualJournalEntryDraftDto> drafts, CancellationToken ct = default)
        {
            await inner.SaveBatchAsync(drafts, ct);
            if ((_saved += drafts.Count) == cancelAfter)
                await cancellation.CancelAsync();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
