using System.Globalization;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// End-to-end journal file exchange against the real manual journal workbench with in-memory
/// stores: preview is read-only, acceptance is bound to the preview, repeats are idempotent,
/// revisions are reported rather than applied, and nothing is posted.
/// </summary>
public sealed partial class JournalFileImportServiceTests
{
    private const string Fund = "interop-fund";
    private const string Actor = "importer";
    private const string Entity = "entity-main";
    private static readonly Guid Book = Guid.Parse("5b1d9a40-7c1e-4f55-9d1e-3a9b00000001");

    private sealed record Fixture(JournalFileImportService Service, InMemoryManualJournalEntryDraftStore Drafts);

    private static async Task<Fixture> CreateAsync(JournalFileImportRegistry? registry = null)
    {
        var drafts = new InMemoryManualJournalEntryDraftStore();
        return new(await CreateServiceAsync(drafts, registry), drafts);
    }

    private static async Task<JournalFileImportService> CreateServiceAsync(IManualJournalEntryDraftStore drafts, JournalFileImportRegistry? registry)
    {
        var audit = new InMemoryAccountingActionAuditStore();
        var configuration = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), audit);
        foreach (var (path, type) in new[]
                 {
                     ("Assets:Investments", "Asset"), ("Assets:Cash", "Asset"),
                     ("Expenses:Commissions", "Expense"), ("Equity:Capital", "Equity")
                 })
            await configuration.UpsertChartNodeAsync(new UpsertChartOfAccountsNodeRequest(Fund,
                new ChartOfAccountsNodeDto(path.Replace(':', '-').ToLowerInvariant(), path, path, type), "maker"));
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, audit);
        return new JournalFileImportService(workbench, drafts, registry: registry);
    }

    private static JournalFileImportProfileDto Profile(int revision = 1) => new(
        ProfileId: "synthetic-gl",
        Revision: revision,
        SourceNamespace: "synthetic-gl",
        JournalIdColumn: "je_id",
        AccountingDateColumn: "posting_date",
        AccountColumn: "gl_account",
        AmountConvention: JournalFileAmountConventionDto.DebitCreditColumns,
        DateFormats: ["yyyy-MM-dd"],
        AccountMappings:
        [
            new("1200", "Assets:Investments"), new("1000", "Assets:Cash"),
            new("5100", "Expenses:Commissions"), new("3000", "Equity:Capital")
        ],
        DebitColumn: "debit",
        CreditColumn: "credit",
        CurrencyColumn: "ccy",
        JournalMemoColumn: "description");

    private const string Header = "je_id,posting_date,gl_account,debit,credit,ccy,description";

    private static readonly string[] PurchaseRows =
    [
        "JE-100,2026-03-31,1200,1000,,USD,Buy 100 EXAMPLE-EQUITY",
        "JE-100,2026-03-31,5100,5,,USD,Buy 100 EXAMPLE-EQUITY",
        "JE-100,2026-03-31,1000,,1005,USD,Buy 100 EXAMPLE-EQUITY"
    ];

    private static PreviewJournalFileImportRequestDto Request(JournalFileImportProfileDto profile, params string[] rows)
        => new(Fund, Book, Entity, AccountingBasisKindDto.Primary, profile, "journals.csv",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join("\r\n", rows.Prepend(Header)) + "\r\n")), Actor);

    [Fact]
    public async Task Preview_ClassifiesWithoutWriting_AndAcceptCreatesDraftsThatStillNeedApproval()
    {
        var fixture = await CreateAsync();
        var request = Request(Profile(), [.. PurchaseRows,
            "JE-200,2026-03-31,1200,10000,,USD,Unbalanced",
            "JE-200,2026-03-31,1000,,9500,USD,Unbalanced"]);

        var preview = await fixture.Service.PreviewAsync(request);

        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty("a preview never changes Meridian state");
        preview.SchemaCompatible.Should().BeTrue();
        preview.Journals.Single(j => j.ExternalJournalId == "JE-100").Issues.Select(i => i.Code + ":" + i.Message).Should().BeEmpty();
        preview.Journals.Single(j => j.ExternalJournalId == "JE-100").Disposition.Should().Be(JournalFileJournalDispositionDto.New);
        preview.Journals.Single(j => j.ExternalJournalId == "JE-200").Disposition.Should().Be(JournalFileJournalDispositionDto.Invalid);
        var usd = preview.CurrencyTotals.Should().ContainSingle().Subject;
        (usd.Currency, usd.SourceDebits, usd.NewDebits, usd.InvalidDebits).Should().Be(("USD", 11005m, 1005m, 10000m));
        preview.RejectedRowsCsv.Should().Contain("JE-200").And.NotContain("JE-100");

        var receipt = await fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint));

        receipt.CreatedDrafts.Should().ContainSingle(created => created.ExternalJournalId == "JE-100");
        receipt.RejectedJournals.Should().Equal("JE-200");
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft, "acceptance stages a draft; approval and posting stay with the workbench");
        draft.PostedAtUtc.Should().BeNull();
        draft.LedgerBookId.Should().Be(Book);
        draft.AccountingDate.Should().Be(new DateOnly(2026, 3, 31));
        draft.Currency.Should().Be("USD");
        draft.Memo.Should().Be("Buy 100 EXAMPLE-EQUITY");
        draft.EntityId.Should().Be(Entity);
        draft.ValidationIssues.Should().NotContain(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical,
            "an accepted import is complete enough to submit for approval");
        draft.TreasuryContext!.IdempotencyKey.Should().Be("journal-import:synthetic-gl:JE-100");
        draft.Lines.Select(line => (line.AccountPath, line.Side, line.Amount)).Should().BeEquivalentTo(new[]
        {
            ("Assets:Investments", AccountingTemplateLineSideDto.Debit, 1000m),
            ("Expenses:Commissions", AccountingTemplateLineSideDto.Debit, 5m),
            ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 1005m)
        });
        draft.EvidenceLinks.Should().ContainSingle(link => link.StartsWith("journal-import://synthetic-gl/JE-100?content-sha256=", StringComparison.Ordinal)
            && link.Contains($"file-sha256={preview.FileSha256}") && link.Contains($"profile-sha256={preview.ProfileFingerprint}"));
    }

    [Fact]
    public async Task RepeatedImport_IsClassifiedDuplicate_AndCreatesNothingTwice()
    {
        // Fixture B: same namespace, same stable journal identity, delivered twice.
        var fixture = await CreateAsync();
        var request = Request(Profile(), PurchaseRows);
        var first = await fixture.Service.PreviewAsync(request);
        await fixture.Service.AcceptAsync(new(request, first.PreviewFingerprint));

        var again = await fixture.Service.PreviewAsync(request);
        var receipt = await fixture.Service.AcceptAsync(new(request, again.PreviewFingerprint));

        again.Journals.Single().Disposition.Should().Be(JournalFileJournalDispositionDto.Duplicate);
        again.CurrencyTotals.Single().DuplicateDebits.Should().Be(1005m);
        receipt.CreatedDrafts.Should().BeEmpty();
        receipt.SkippedDuplicates.Should().Equal("JE-100");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle("cash and the position are not doubled by a redelivery");
    }

    [Fact]
    public async Task RevisedSourceJournal_IsReportedAsCorrection_AndTheOriginalIsKept()
    {
        // Fixture I: the source later reports 120 instead of 100 for the same journal.
        var fixture = await CreateAsync();
        var original = Request(Profile(), "JE-300,2026-03-31,1200,100,,USD,Fee", "JE-300,2026-03-31,1000,,100,USD,Fee");
        var accepted = await fixture.Service.PreviewAsync(original);
        await fixture.Service.AcceptAsync(new(original, accepted.PreviewFingerprint));

        var revised = Request(Profile(), "JE-300,2026-03-31,1200,120,,USD,Fee", "JE-300,2026-03-31,1000,,120,USD,Fee");
        var preview = await fixture.Service.PreviewAsync(revised);
        var receipt = await fixture.Service.AcceptAsync(new(revised, preview.PreviewFingerprint));

        var journal = preview.Journals.Single();
        journal.Disposition.Should().Be(JournalFileJournalDispositionDto.Correction);
        journal.RetainedContentSha256.Should().Be(accepted.Journals.Single().ContentSha256);
        journal.Issues.Should().ContainSingle(issue => issue.Code == "source-revised");
        receipt.UnappliedCorrections.Should().Equal("JE-300");
        var retained = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        retained.Lines.Should().OnlyContain(line => line.Amount == 100m, "the retained journal is never overwritten by a later delivery");
    }

    [Fact]
    public async Task Accept_RefusesAPreviewMadeUnderAnEarlierProfileRevision()
    {
        // Fixture F: validated under revision 1, accepted after the mapping changed.
        var fixture = await CreateAsync();
        var preview = await fixture.Service.PreviewAsync(Request(Profile(1), PurchaseRows));
        var remapped = Profile(2) with
        {
            AccountMappings = Profile().AccountMappings.Select(mapping => mapping.ExternalAccount == "5100"
                ? mapping with { AccountPath = "Assets:Investments" } : mapping).ToArray()
        };

        var act = () => fixture.Service.AcceptAsync(new(Request(remapped, PurchaseRows), preview.PreviewFingerprint));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Preview again*");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty();
    }

    [Fact]
    public async Task Accept_RefusesWhenTheResolvedDraftChangedAfterPreview()
    {
        var fixture = await CreateAsync();
        var request = Request(Profile(), PurchaseRows);
        var first = await fixture.Service.PreviewAsync(request);
        await fixture.Service.AcceptAsync(new(request, first.PreviewFingerprint));
        var preview = await fixture.Service.PreviewAsync(request);
        var retained = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await fixture.Drafts.SaveAsync(retained with { Version = retained.Version + 1, Status = ManualJournalEntryStatusDto.Rejected });

        var act = () => fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task InterruptedAcceptance_ResumesWithoutDuplicatingAcceptedJournals()
    {
        // Fixture G (bounded): a 40-journal file accepted in two halves, as after an interruption.
        var fixture = await CreateAsync();
        var rows = Enumerable.Range(1, 40).SelectMany(i => new[]
        {
            $"JE-{i:D3},2026-03-31,1200,{i}.25,,USD,Batch",
            $"JE-{i:D3},2026-03-31,1000,,{i}.25,USD,Batch"
        }).ToArray();
        var request = Request(Profile(), rows);
        var preview = await fixture.Service.PreviewAsync(request);
        var firstHalf = preview.Journals.Take(20).Select(journal => journal.ExternalJournalId).ToArray();
        await fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint, firstHalf));

        var resumed = await fixture.Service.PreviewAsync(request);
        resumed.DuplicateCount.Should().Be(20);
        resumed.NewCount.Should().Be(20);
        var receipt = await fixture.Service.AcceptAsync(new(request, resumed.PreviewFingerprint));

        receipt.CreatedDrafts.Should().HaveCount(20).And.OnlyContain(created => !firstHalf.Contains(created.ExternalJournalId));
        var drafts = await fixture.Drafts.ListAsync(Fund, Book);
        drafts.Should().HaveCount(40);
        // Sum of (i + 0.25) for i = 1..40 is 820 + 10 = 830.
        drafts.SelectMany(draft => draft.Lines).Where(line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(line => line.Amount).Should().Be(830m);
    }

    [Fact]
    public async Task ControlTotals_ExposeEqualCountsWithDifferentMoney()
    {
        // Fixture J: the same two journal identities, one with a different amount.
        var fixture = await CreateAsync();
        var source = Request(Profile(), "A,2026-03-31,1200,100,,USD,", "A,2026-03-31,1000,,100,USD,",
            "B,2026-03-31,1200,200,,USD,", "B,2026-03-31,1000,,200,USD,");
        var accepted = await fixture.Service.PreviewAsync(source);
        await fixture.Service.AcceptAsync(new(source, accepted.PreviewFingerprint));

        var comparison = await fixture.Service.PreviewAsync(Request(Profile(), "A,2026-03-31,1200,100,,USD,", "A,2026-03-31,1000,,100,USD,",
            "B,2026-03-31,1200,250,,USD,", "B,2026-03-31,1000,,250,USD,"));

        var usd = comparison.CurrencyTotals.Single();
        usd.JournalCount.Should().Be(2);
        (usd.DuplicateDebits, usd.CorrectionDebits).Should().Be((100m, 250m), "matching counts do not hide a 50 difference");
        comparison.Journals.Single(j => j.ExternalJournalId == "B").Disposition.Should().Be(JournalFileJournalDispositionDto.Correction);
    }

    [Fact]
    public async Task UnknownChartAccount_IsRejectedByTheWorkbenchValidation_InPreview()
    {
        var fixture = await CreateAsync();
        var profile = Profile() with { AccountMappings = [.. Profile().AccountMappings, new("9999", "Assets:DoesNotExist")] };
        var preview = await fixture.Service.PreviewAsync(Request(profile, "X,2026-03-31,9999,10,,USD,", "X,2026-03-31,1000,,10,USD,"));

        var journal = preview.Journals.Single();
        journal.Disposition.Should().Be(JournalFileJournalDispositionDto.Invalid);
        journal.Issues.Should().Contain(issue => issue.Code.StartsWith("workbench:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MeridianGeneralLedgerExport_RoundTripsIntoAnotherBookAsDrafts()
    {
        // Fixture H: export from one Meridian book, import into an isolated second workbench.
        var (book, snapshot) = SourceLedger();
        var dataset = GeneralLedgerExportBuilder.BuildDataset(book, snapshot);
        var csv = new StringBuilder(string.Join(',', dataset.Columns)).Append("\r\n");
        foreach (var row in dataset.Rows)
            csv.Append(string.Join(',', row.Select(Meridian.Storage.Export.SpreadsheetFormulaGuard.EscapeCsvCell))).Append("\r\n");
        var profile = JournalFileStaging.MeridianGeneralLedgerV1("meridian-source",
            [new("Assets:Investments", "Assets:Investments"), new("Assets:Cash", "Assets:Cash")]);
        var fixture = await CreateAsync();
        var request = new PreviewJournalFileImportRequestDto(Fund, Book, Entity, AccountingBasisKindDto.Primary, profile,
            "general-ledger.v1.csv", Convert.ToBase64String(Encoding.UTF8.GetBytes(csv.ToString())), Actor);

        var preview = await fixture.Service.PreviewAsync(request);
        var receipt = await fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint));

        var sourceJournal = snapshot.Journals.Single().Entry;
        var journal = preview.Journals.Should().ContainSingle().Subject;
        journal.ExternalJournalId.Should().Be(sourceJournal.JournalEntryId.ToString("D"), "the source journal identity survives the exchange");
        journal.Disposition.Should().Be(JournalFileJournalDispositionDto.New);
        preview.NotCarriedColumns.Should().Contain(["TransactionCurrency", "FxRateToFunctional", "IdempotencyKey", "DimensionsJson"],
            "columns the import does not carry are reported, not silently dropped");
        receipt.CreatedDrafts.Should().ContainSingle();
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        draft.AccountingDate.Should().Be(new DateOnly(2026, 4, 30));
        draft.Currency.Should().Be("USD");
        draft.Lines.Select(line => (line.AccountPath, line.Side, line.Amount)).Should().BeEquivalentTo(new[]
        {
            ("Assets:Investments", AccountingTemplateLineSideDto.Debit, 10000.123456789m),
            ("Assets:Cash", AccountingTemplateLineSideDto.Credit, 10000.123456789m)
        }, "precision is carried exactly as invariant decimal text");

        var mismatched = request with
        {
            ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(csv.ToString().Replace("general-ledger.v1,", "general-ledger.v2,")))
        };
        (await fixture.Service.PreviewAsync(mismatched)).Journals.Single().Issues
            .Should().Contain(issue => issue.Code == "schema-version-mismatch", "a different export schema is never reinterpreted");
    }

    [Fact]
    public async Task EditedImportedDraft_IsNotHiddenAsADuplicateByItsEvidenceMetadata()
    {
        var fixture = await CreateAsync();
        var request = Request(Profile(), PurchaseRows);
        var first = await fixture.Service.PreviewAsync(request);
        await fixture.Service.AcceptAsync(new(request, first.PreviewFingerprint));
        var retained = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        // Someone edits the commission line but keeps the source key and evidence link.
        await fixture.Drafts.SaveAsync(retained with
        {
            Version = retained.Version + 1,
            Lines = retained.Lines.Select(line => line.AccountPath == "Expenses:Commissions" ? line with { Amount = 50m }
                : line.AccountPath == "Assets:Cash" ? line with { Amount = 1050m } : line).ToArray()
        });

        var again = await fixture.Service.PreviewAsync(request);

        var journal = again.Journals.Single();
        journal.Disposition.Should().Be(JournalFileJournalDispositionDto.Correction);
        journal.Issues.Should().ContainSingle(issue => issue.Code == "retained-draft-differs");
    }

    [Fact]
    public async Task RowsThatCannotBeAttributedToAJournal_BlockAcceptance()
    {
        var fixture = await CreateAsync();
        var request = Request(Profile(), [.. PurchaseRows, ",2026-03-31,1200,50,,USD,orphan"]);
        var preview = await fixture.Service.PreviewAsync(request);

        preview.FileIssues.Should().ContainSingle(issue => issue.Code == "journal-id-invalid");
        var act = () => fixture.Service.AcceptAsync(new(request, preview.PreviewFingerprint));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be attributed*");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_RequiresAnExplicitEntity()
    {
        var fixture = await CreateAsync();
        var act = () => fixture.Service.PreviewAsync(Request(Profile(), PurchaseRows) with { EntityId = " " });

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*legal entity*");
    }

    private static (LedgerBookRecord Book, LedgerReportingSnapshot Snapshot) SourceLedger()
    {
        var at = new DateTimeOffset(2026, 4, 30, 16, 0, 0, TimeSpan.Zero);
        const decimal amount = 10000.123456789m;
        var book = new LedgerBookRecord(Guid.NewGuid(), "source-fund", Guid.NewGuid(), FundStructureNodeKindDto.Account,
            "Source book", "USD", at, at);
        var period = new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 4, "April",
            new(2026, 4, 1), new(2026, 4, 30), "Open", at, null, 1);
        var journalId = Guid.NewGuid();
        var journal = new JournalEntry(journalId, at, "Buy EXAMPLE-EQUITY",
        [
            new(Guid.NewGuid(), journalId, at, new("Assets:Investments", LedgerAccountType.Asset), amount, 0m, "Buy EXAMPLE-EQUITY",
                currency: new("USD", "USD", amount, 0m, 1m)),
            new(Guid.NewGuid(), journalId, at, new("Assets:Cash", LedgerAccountType.Asset), 0m, amount, "Buy EXAMPLE-EQUITY",
                currency: new("USD", "USD", 0m, amount, 1m))
        ], new JournalEntryMetadata(EffectiveDate: new DateOnly(2026, 4, 30)));
        return (book, new([new(journal, Guid.NewGuid(), period.PeriodId, null, null, 1, at)], [], period));
    }
}
