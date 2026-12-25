using Meridian.Storage.Archival;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Sdk;
using Meridian.Contracts.Integrations;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Alpaca;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.FinancialOperations.Reconciliation.Connectors.IbFlex;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

/// <summary>
/// End-to-end coverage for the statement connector import pipeline: preview (mapping
/// confidence, per-kind breakdown, suggestions, drift), commit through the real statement-run
/// workflow into breaks and reconciliation cases, duplicate idempotency, deterministic
/// canonical artifacts, and scheduled fetch execution.
/// </summary>
public sealed partial class StatementImportServiceTests : IDisposable
{
    [Fact]
    public async Task OfxInvalidUtf8_BlocksPreviewValidationAndCommit()
    {
        var bytes = StatementConnectorTestData.ReadFixture("ofx-102-bank.ofx")
            .Concat(new byte[] { 0xE9 }).ToArray();
        var document = new StatementSourceDocument("bank.ofx", bytes);

        var preview = await _service.PreviewAsync(document, OfxStatementConnector.ConnectorId);
        preview.Status.Should().Be("NeedsAttention");
        preview.RecordCount.Should().Be(0);
        preview.Issues.Should().Contain(issue => issue.Code == "OFX_INVALID_UTF8");
        var validation = await _service.ValidateAsync(document, OfxStatementConnector.ConnectorId);
        validation.IsValid.Should().BeFalse();
        validation.RecordCount.Should().Be(0);
        validation.Errors.Should().Contain(error => error.Contains("OFX_INVALID_UTF8", StringComparison.Ordinal));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.CommitAsync(CommitRequest(document, connectorId: OfxStatementConnector.ConnectorId)));
        exception.Message.Should().Contain("OFX_INVALID_UTF8");
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CamtSelection_BindsReviewedRowsAndRetainsIdenticalSiblingsIndependently()
    {
        const string balance = "<Acct><Id><Othr><Id>FUND-A</Id></Othr></Id><Ccy>USD</Ccy></Acct>"
            + "<Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy=\"USD\">123.45</Amt>"
            + "<CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-06-30</Dt></Dt></Bal>";
        const string period = "<FrToDt><FrDtTm>2026-06-01T00:00:00Z</FrDtTm><ToDtTm>2026-06-30T23:59:59Z</ToDtTm></FrToDt>";
        var xml = $"<Document xmlns=\"urn:iso:std:iso:20022:tech:xsd:camt.053.001.02\"><BkToCstmrStmt>"
            + $"<Stmt><Id>FIRST</Id>{period}{balance}</Stmt><Stmt><Id>SECOND</Id>{period}{balance}</Stmt></BkToCstmrStmt></Document>";
        var document = new StatementSourceDocument("bank.xml", Encoding.UTF8.GetBytes(xml), ExternalAccountId: "FUND-A");
        var request = CommitRequest(document) with { TenantId = "tenant", CompanyId = "company" };
        var wrongAccount = await _service.PreviewReviewAsync(request with
        {
            ExternalAccountId = "ANOTHER",
            Document = document with { ExternalAccountId = null }
        });
        wrongAccount.StatementChoices.Should().BeEmpty();
        wrongAccount.RecordCount.Should().Be(0);
        var inventory = await _service.PreviewReviewAsync(request);
        inventory.StatementChoices.Should().HaveCount(2);
        inventory.Rows.Should().BeEmpty();
        inventory.ReviewId.Should().BeNull();

        var first = request with { Document = document with { StatementSelector = inventory.StatementChoices[0].Selector } };
        var second = request with { Document = document with { StatementSelector = inventory.StatementChoices[1].Selector } };
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(first with { PeriodStart = new DateOnly(2026, 5, 1) }));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        var review = await _service.PreviewReviewAsync(first);
        var secondReview = await _service.PreviewReviewAsync(second);
        secondReview.ReviewId.Should().NotBe(review.ReviewId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.CommitAsync(second with { ReviewId = review.ReviewId }));
        var result = await _service.CommitAsync(first with { ReviewId = review.ReviewId });
        var sibling = await _service.CommitAsync(second);
        sibling.Duplicate.Should().BeFalse();
        sibling.RunId.Should().NotBe(result.RunId);
        sibling.RetainedCanonicalEvidencePath.Should().NotBe(result.RetainedCanonicalEvidencePath);
        var sidecar = Path.Combine(_root, result.RetainedCanonicalEvidencePath!);
        var originalEvidence = await File.ReadAllBytesAsync(sidecar);
        var replays = await Task.WhenAll(_service.CommitAsync(first), _service.CommitAsync(first));
        replays.Should().OnlyContain(replay => replay.Duplicate && replay.RunId == result.RunId);
        (await File.ReadAllBytesAsync(sidecar)).Should().Equal(originalEvidence);
        (await _workflow.ListImportsAsync()).Should().HaveCount(2);
        var evidence = await File.ReadAllTextAsync(sidecar);
        evidence.Should().Contain(inventory.StatementChoices[0].Selector);
        (await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedSourcePath!))).Should().Be(xml);
    }

    [Fact]
    public async Task MislabelledUtf16BankDelivery_CannotBeStagedThroughAnotherConnector()
    {
        var source = "<?xml version=\"1.0\" encoding=\"utf-16\"?><!--" + new string('x', 1500)
            + "--><Document><BkToCstmrStmt><Stmt/></BkToCstmrStmt></Document>";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(source)).ToArray();
        var request = CommitRequest(new("bank.csv", bytes), connectorId: CsvStatementConnector.ConnectorId);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ValidateRetentionScopeAsync(request));
    }

    [Fact]
    public async Task StatementSelector_OnCsvIsRejectedBeforeRetention()
    {
        var doc = FixtureDocument("csv-mixed-kinds.csv") with { StatementSelector = "statement-1" };
        (await _service.PreviewAsync(doc, null)).Issues.Should().Contain(issue => issue.Code == "STATEMENT_SELECTION_UNSUPPORTED");
        (await _service.ValidateAsync(doc, null)).IsValid.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(doc)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ReviewedImport_quarantines_only_rejected_lines_then_matches_the_completed_statement_once()
    {
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + string.Join('\n', Enumerable.Range(0, 200).Select(index =>
                $"FUND-A,STK{index},1,10,0,position,{(index is 1 or 105 or 199 ? "30_06_2026" : "2026-06-30")},USD"));
        var request = CommitRequest(new StatementSourceDocument("june.csv", Encoding.UTF8.GetBytes(csv))) with
        {
            TenantId = "tenant-review",
            CompanyId = "company-review",
            AccountingScope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 6, 30))
        };
        var preview = await _service.PreviewReviewAsync(request);
        preview.RecordCount.Should().Be(197);
        preview.QuarantinedRows.Should().Equal(3, 107, 201);
        preview.QuarantineToken.Should().NotBeNullOrEmpty();
        var partial = request with { ReviewId = preview.ReviewId, QuarantineToken = preview.QuarantineToken };
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(partial with { QuarantineToken = "stale" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(partial with { QuarantineToken = null }));
        var staged = await _service.CommitAsync(partial);
        staged.RecordCount.Should().Be(197);
        staged.Status.Should().Be("Quarantined");
        staged.RowOutcomes.Should().OnlyContain(row => row.Status == "AcceptedPendingRepair");
        (await _service.CommitAsync(partial)).Duplicate.Should().BeTrue();
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        var corrected = StatementBuiltInProfiles.All.Single(profile =>
            profile.ProfileId == StatementMappingProfileRegistry.CanonicalCsvV1ProfileId) with
        {
            ProfileId = "june-custodian-v1",
            DisplayName = "June custodian",
            DateFormats = ["yyyy-MM-dd", "dd_MM_yyyy"],
            IsBuiltIn = false
        };
        await _catalog.UpsertAsync(corrected);
        var retry = request with
        {
            RetryReviewId = staged.ReviewId,
            Document = request.Document with { MappingProfileId = corrected.ProfileId }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.PreviewReviewAsync(retry with { CompanyId = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.PreviewReviewAsync(retry with
        {
            Document = retry.Document with { Content = Encoding.UTF8.GetBytes(csv.Replace("STK2,", "STKX,", StringComparison.Ordinal)) }
        }));
        var changed = corrected with
        {
            ProfileId = "june-reclassified",
            ActivityCodes = [new StatementProfileActivityCode("position", "trade")]
        };
        await _catalog.UpsertAsync(changed);
        var reclassification = await Assert.ThrowsAsync<InvalidDataException>(() => _service.PreviewReviewAsync(retry with
        {
            Document = retry.Document with { MappingProfileId = changed.ProfileId }
        }));
        reclassification.Message.Should().Contain("previously accepted rows");
        var repaired = await _service.PreviewReviewAsync(retry);
        repaired.RecordCount.Should().Be(200);
        repaired.Status.Should().Be("ReadyToImport");
        var complete = retry with { ReviewId = repaired.ReviewId };
        var imported = await _service.CommitAsync(complete);
        imported.RecordCount.Should().Be(200);
        imported.RetryReviewId.Should().Be(staged.ReviewId);
        (await _service.CommitAsync(complete)).Duplicate.Should().BeTrue();
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("OTHER,XYZ,1,10,0,position,bad-date,USD")]
    [InlineData("FUND-A,XYZ,1")]
    [InlineData(",XYZ,1,10,0,position,2026-06-30,USD")]
    public async Task ReviewedImport_cannot_quarantine_structural_or_account_errors(string rejectedLine)
    {
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + "FUND-A,STK,1,10,0,position,2026-06-30,USD\n" + rejectedLine;
        var request = CommitRequest(new StatementSourceDocument("june.csv", Encoding.UTF8.GetBytes(csv))) with
        {
            TenantId = "tenant-review",
            CompanyId = "company-review",
            AccountingScope = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 6, 30))
        };
        var preview = await _service.PreviewReviewAsync(request);
        preview.QuarantineToken.Should().BeNull();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request with
        {
            ReviewId = preview.ReviewId,
            QuarantineToken = "force"
        }));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ReviewedImport_retains_scoped_rows_exclusion_reasons_and_repeat_outcomes()
    {
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv")) with { TenantId = "tenant-review", CompanyId = "company-review" };
        var preview = await _service.PreviewReviewAsync(request);
        preview.ReviewId.Should().StartWith("sir-");
        preview.Rows.Should().HaveCount(preview.RecordCount);
        preview.Rows.Should().OnlyContain(row => row.SourceRowNumber == null && row.Record.QuantityExact != null);
        var excluded = preview.Rows.First();
        var commit = request with
        {
            ReviewId = preview.ReviewId,
            RowDispositions = [new(excluded.RowId, "Exclude", "Retained duplicate source activity.")]
        };

        var result = await _service.CommitAsync(commit);
        var replay = await _service.CommitAsync(commit);

        result.RecordCount.Should().Be(preview.RecordCount - 1);
        result.RowOutcomes.Should().HaveCount(preview.RecordCount);
        result.RowOutcomes.Single(row => row.RowId == excluded.RowId).Should().Match<StatementImportRowOutcomeDto>(
            row => row.Status == "Excluded" && row.Reason == "Retained duplicate source activity.");
        replay.Duplicate.Should().BeTrue();
        replay.RowOutcomes.Should().BeEquivalentTo(result.RowOutcomes);
        (await _service.GetReviewAsync(preview.ReviewId!, "another-tenant", "company-review")).Should().BeNull();
        var review = (await _service.GetReviewAsync(preview.ReviewId!, "tenant-review", "company-review"))!;
        var page = await _service.GetReviewOutcomesAsync(review, 1, 1);
        page!.TotalRows.Should().Be(preview.RecordCount);
        page.RowOutcomes.Should().ContainSingle();
    }

    [Fact]
    public async Task ReviewedImport_refuses_changed_scope_unknown_rows_missing_reason_and_changed_decisions()
    {
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv")) with { TenantId = "tenant-review", CompanyId = "company-review" };
        var preview = await _service.PreviewReviewAsync(request);
        var reviewed = request with { ReviewId = preview.ReviewId };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ValidateReviewedCommitAsync(reviewed with { PeriodEnd = new DateOnly(2026, 7, 1) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(reviewed with
        { RowDispositions = [new("unknown", "Exclude", "Duplicate")] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(reviewed with
        { RowDispositions = [new(preview.Rows[0].RowId, "Exclude", " ")] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(reviewed with
        { RowDispositions = [new(preview.Rows[0].RowId, "AcceptAsBreak", "Investigate")] }));
        await _service.CommitAsync(reviewed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.CommitAsync(reviewed with
        { RowDispositions = [new(preview.Rows[0].RowId, "Exclude", "Changed after confirmation")] }));
    }

    [Fact]
    public async Task Review_rows_remain_scoped_and_page_bounds_are_explicit()
    {
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv")) with { TenantId = "tenant-review", CompanyId = "company-review" };
        var preview = await _service.PreviewReviewAsync(request);
        var review = (await _service.GetReviewAsync(preview.ReviewId!, "tenant-review", "company-review"))!;
        var page = StatementImportService.ReviewRows(review, 1, 2);
        page.Rows.Should().HaveCount(2);
        page.TotalRows.Should().Be(preview.RecordCount);
        page.Rows[0].NormalizedIndex.Should().Be(1);
        Assert.Throws<InvalidDataException>(() => StatementImportService.ReviewRows(review, -1, 100));
        Assert.Throws<InvalidDataException>(() => StatementImportService.ReviewRows(review, 0, 201));
    }

    [Fact]
    public async Task ReviewedImport_pages_all_outcomes_and_rejects_corrupted_row_order()
    {
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + string.Join('\n', Enumerable.Range(0, 151).Select(index => $"FUND-A,STK{index},1,10,0,position,2026-06-30,USD"));
        var request = CommitRequest(new StatementSourceDocument("many.csv", Encoding.UTF8.GetBytes(csv))) with
        { TenantId = "tenant-review", CompanyId = "company-review" };
        var preview = await _service.PreviewReviewAsync(request);
        preview.TotalRows.Should().Be(151);
        preview.Rows.Should().HaveCount(100);
        var result = await _service.CommitAsync(request with { ReviewId = preview.ReviewId });
        result.TotalRows.Should().Be(151);
        result.RowOutcomes.Should().HaveCount(100);
        var review = (await _service.GetReviewAsync(preview.ReviewId!, "tenant-review", "company-review"))!;
        (await _service.GetReviewOutcomesAsync(review, 100, 100))!.RowOutcomes.Should().HaveCount(51);

        var path = Path.Combine(_root, "reconciliation", "statement-import-reviews", preview.ReviewId + ".preview.json");
        var corrupted = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        corrupted["rows"]![0]!["normalizedIndex"] = 1;
        await File.WriteAllTextAsync(path, corrupted.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.GetReviewAsync(preview.ReviewId!, "tenant-review", "company-review"));
    }

    [Fact]
    public async Task ReviewedImport_supplementary_financial_evidence_cannot_be_excluded_without_row_mapping()
    {
        var request = CommitRequest(RichAlpacaDocument("USD"), externalAccountId: "PA3ALPACA01") with
        { TenantId = "tenant-review", CompanyId = "company-review" };
        var preview = await _service.PreviewReviewAsync(request);
        preview.Rows.Should().NotBeEmpty();
        preview.Rows.Should().OnlyContain(row => !row.CanExclude);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request with
        {
            ReviewId = preview.ReviewId,
            RowDispositions = [new(preview.Rows[0].RowId, "Exclude", "Would orphan supplemental evidence")]
        }));
    }

    private readonly string _root = StatementConnectorTestData.CreateTempRoot("mdc_stmt_import_svc");
    private readonly StatementMappingProfileCatalog _catalog;
    private readonly StatementConnectorRegistry _registry;
    private readonly FakeFetchingConnector _fetchingConnector;
    private readonly StatementImportService _service;
    private readonly IStatementRunWorkflowService _workflow;

    public StatementImportServiceTests()
    {
        _catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        _fetchingConnector = new FakeFetchingConnector();
        _registry = new StatementConnectorRegistry(
        [
            new Camt053StatementConnector(),
            new CsvStatementConnector(_catalog),
            new OfxStatementConnector(_catalog),
            new IbFlexStatementConnector(_catalog),
            new Bai2StatementConnector(),
            new AlpacaActivityStatementConnector(_catalog, [], []),
            _fetchingConnector
        ]);

        var statementStore = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        _workflow = StatementRunWorkflowService.CreateEphemeralForTesting(
            statementStore,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()),
            new CsvBrokerStatementService(statementStore),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()));
        _service = new StatementImportService(_registry, _catalog, _workflow, _root);
    }

    [Theory]
    [InlineData("incomplete-portfolio")]
    [InlineData("malformed-json-amount")]
    public async Task MonthEndAlpacaSnapshot_MalformedFinancialEvidenceFailsBeforeRetention(string defect)
    {
        var snapshot = JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        if (defect == "incomplete-portfolio")
        {
            snapshot["portfolio"]!["isComplete"] = false;
            snapshot["portfolio"]!["completenessIssues"] = new JsonArray("Broker position quantity was missing or invalid.");
        }
        else
        {
            snapshot["activity"]!["fills"]![0]!["quantity"] = "1,25";
        }
        var document = new StatementSourceDocument("invalid-alpaca.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    private static StatementSourceDocument FixtureDocument(string fileName, string? mappingProfileId = null)
        => new(fileName, StatementConnectorTestData.ReadFixture(fileName), mappingProfileId);

    [Theory]
    [InlineData("FUND-A,SPY,1,10,-10,trade,2026-06-02,\"USD", "CSV_INVALID_SYNTAX")]
    [InlineData("FUND-A,SP\"Y\",1,10,-10,trade,2026-06-02,USD", "CSV_INVALID_SYNTAX")]
    [InlineData("FUND-A,\"SPY\"junk,1,10,-10,trade,2026-06-02,USD", "CSV_INVALID_SYNTAX")]
    [InlineData("FUND-A,SPY,1,10,-10,trade,2026-06-02,USD,discarded", "COLUMN_COUNT_MISMATCH")]
    [InlineData("FUND-A,SPY,1,10,-10,trade,2026-06-02", "COLUMN_COUNT_MISMATCH")]
    [InlineData("FUND-A,SP\0Y,1,10,-10,trade,2026-06-02,USD", "CSV_INVALID_SYNTAX")]
    public async Task CsvMalformedTail_BlocksWholeImportThenAllowsCorrectedReplay(string malformedRow, string code)
    {
        const string header = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n";
        const string firstRow = "FUND-A,AAPL,1,10,-10,trade,2026-06-01,USD\n";
        var document = new StatementSourceDocument("malformed-tail.csv", Encoding.UTF8.GetBytes(header + firstRow + malformedRow + "\n"));

        var preview = await _service.PreviewAsync(document, "csv-mapped");
        preview.Status.Should().Be("NeedsAttention");
        var validation = await _service.ValidateAsync(document, "csv-mapped");
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains(code, StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty("the valid prefix cannot make a refused tail complete");
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();

        var corrected = document with { Content = Encoding.UTF8.GetBytes(header + firstRow + "FUND-A,SPY,1,10,-10,trade,2026-06-02,USD\n") };
        var result = await _service.CommitAsync(CommitRequest(corrected));
        var retainedSource = await File.ReadAllBytesAsync(Path.Combine(_root, result.RetainedSourcePath));
        retainedSource.Should().Equal(corrected.Content.ToArray());
        var import = (await _workflow.ListImportsAsync()).Should().ContainSingle().Which;
        import.SourceFileHash.Should().Be(Sha256Digest.Compute(retainedSource));
        import.NormalizedRowCount.Should().Be(2);

        var restarted = new StatementImportService(_registry,
            new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root)), _workflow, _root);
        var duplicate = await restarted.CommitAsync(CommitRequest(corrected));
        duplicate.Duplicate.Should().BeTrue();
        duplicate.RunId.Should().Be(result.RunId);
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task CsvMalformedHeader_IsAValidationFailureWithoutThrowingOrRetention()
    {
        var document = new StatementSourceDocument("bad-header.csv", Encoding.UTF8.GetBytes(
            "\"account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n" +
            "FUND-A,SPY,1,10,-10,trade,2026-06-02,USD\n"));

        (await _service.ValidateAsync(document, "csv-mapped")).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, "csv-mapped")).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("commission", "1,25")]
    [InlineData("commission", "invalid")]
    [InlineData("quantity", null)]
    [InlineData("price", null)]
    public async Task MonthEndAlpacaSnapshot_RichMalformedAmountsFailBeforeRetention(string field, string? value)
    {
        var original = RichAlpacaDocument("USD");
        var snapshot = JsonNode.Parse(original.Content.Span)!;
        var activity = snapshot["activity"]!["activities"]![0]!;
        if (field == "commission")
            activity["metadata"]![field] = value;
        else
            activity.AsObject().Remove(field);
        var document = original with { Content = Encoding.UTF8.GetBytes(snapshot.ToJsonString()) };

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData("position")]
    [InlineData("balance")]
    [InlineData("cash")]
    public async Task AlpacaSnapshot_PenceAmount_IsRefusedInsteadOfReadAsPounds(string source)
    {
        var snapshot = JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var target = source switch
        {
            "position" => snapshot["portfolio"]!["positions"]![0]!,
            "balance" => snapshot["portfolio"]!["balance"]!,
            _ => snapshot["activity"]!["cashTransactions"]![0]!
        };
        target["currency"] = "GBp";
        var document = new StatementSourceDocument("pence-alpaca.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        var validation = await _service.ValidateAsync(document, null);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains("ROW_INVALID_CURRENCY") && error.Contains("pence sterling"));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01")));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData("GBX")]
    [InlineData("ZAr")]
    public async Task CsvStatement_MinorUnitRow_IsRefusedBeforeRetention(string currency)
    {
        var document = new StatementSourceDocument("pence.csv", Encoding.UTF8.GetBytes(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + $"FUND-A,LSEG,1,250,-250,trade,2026-06-02,{currency}\n"));

        var validation = await _service.ValidateAsync(document, null);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains("ROW_INVALID_CURRENCY") && error.Contains(currency));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    // The run ids were produced by the code before minor units were refused. Each covers the fund, the
    // period, the source hash and the canonical hash, so a changed earlier reading fails here.
    [Theory]
    [InlineData("csv", "DA97D1DB07D5A5CEDC1F0C5ABDB2CA2ECBCAA2C17B20599D52E74F8D12128DA8")]
    [InlineData("ib-flex", "13435AA341A279D9532A732FE06B38501B4BFDC2ECE7B768DE29272664FFFFC2")]
    [InlineData("alpaca", "17F8ED9FAE52265BA7925036DF468F6D682E901C12A2D512F33111C056C17D95")]
    [InlineData("camt.053", "757503A06C692C1F0FB8F3B802635047CAD9F2D81EF2A8A66D716D0FA638DB90")]
    [InlineData("bai2", "542773F569135F2E459C10FE7F52413E8D3989E568C62FF526DD5DD9FCCC2FB6")]
    public async Task PenceSourceRetainedBeforeTheRefusal_StillReplaysToItsRun(string format, string runId)
    {
        var document = PenceDocument(format);
        var request = CommitRequest(document, externalAccountId: format == "alpaca" ? "PA3ALPACA01" : "FUND-A");
        var retained = await EarlierService().CommitAsync(request);
        retained.Duplicate.Should().BeFalse();
        retained.RunId.Should().Be(runId);
        var canonicalPath = Path.Combine(_root, retained.RetainedCanonicalPath);
        var canonical = await File.ReadAllBytesAsync(canonicalPath);

        var replay = await _service.CommitAsync(request);

        replay.Duplicate.Should().BeTrue();
        (replay.RunId, replay.RecordCount, replay.BreakCount, replay.CaseCount).Should().Be(
            (retained.RunId, retained.RecordCount, retained.BreakCount, retained.CaseCount));
        replay.BreakIds.Should().Equal(retained.BreakIds);
        replay.NextAction.Should().Contain("100 times too large");
        (await File.ReadAllBytesAsync(canonicalPath)).Should().Equal(canonical);

        // The retained run answers only for its own bytes and scope.
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request with { FundAccountId = "FUND-B" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request with { PeriodStart = new DateOnly(2026, 5, 31) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request with
        {
            Document = document with { Content = document.Content.ToArray().Append((byte)'\n').ToArray() }
        }));
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task PenceRunRetainedWithoutABankReceipt_ReplaysWithoutPublishingItsLines()
    {
        var request = CommitRequest(PenceDocument("bai2"));
        var retained = await EarlierService().CommitAsync(request);
        var sink = Substitute.For<IStatementPublicationSink>();
        var service = new StatementImportService(_registry, _catalog, _workflow, _root, publications: sink);

        var replay = await service.CommitAsync(request);

        (replay.RunId, replay.Duplicate, replay.StatementPublication).Should().Be((retained.RunId, true, null));
        sink.ReceivedCalls().Should().BeEmpty("250 pence must not enter the bank store as 250 pounds");
    }

    [Fact]
    public async Task PenceRunWhoseComparisonNeverFinished_IsNotResumedAsPounds()
    {
        var request = CommitRequest(PenceDocument("bai2"));
        var retained = await EarlierService().CommitAsync(request);
        var receipt = Guid.NewGuid();
        var import = (await _workflow.ListImportsAsync()).Single() with { ExpectedBankStatementReceiptId = receipt };
        var run = (await _workflow.GetAsync(retained.RunId))! with { MatchArtifactSha256 = null };
        var workflow = Substitute.For<IStatementRunWorkflowService>();
        workflow.ListImportsAsync(Arg.Any<CancellationToken>()).Returns([import]);
        workflow.GetAsync(retained.RunId, Arg.Any<CancellationToken>()).Returns(run);
        var sink = Substitute.For<IStatementPublicationSink>();
        sink.RetainAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(new StatementPublicationRun(
            Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 6, 30), 1, "GBP", "Reconciliation", "bai2", 1, "digest",
            StatementPublicationStatus.Published, 2, new FinancialImportCounts(1, 1), DateTimeOffset.UnixEpoch, ReceiptId: receipt));
        var service = new StatementImportService(_registry, _catalog, workflow, _root, publications: sink);

        var replay = await service.CommitAsync(request);

        (replay.RunId, replay.Duplicate, replay.StatementPublication?.ReceiptId).Should().Be((retained.RunId, true, receipt));
        await workflow.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    [Fact]
    public async Task PenceRunStoppedByAnOutageBeforeTheRefusal_IsNotFinishedAsPounds()
    {
        var outage = true;
        var (service, workflow) = ServiceWithSecurityMaster(() => outage);
        var request = CommitRequest(PenceDocument("csv"));
        await EarlierService(workflow).Invoking(item => item.CommitAsync(request))
            .Should().ThrowAsync<StatementSecurityMasterUnavailableException>();
        outage = false;

        (await service.Invoking(item => item.CommitAsync(request)).Should().ThrowAsync<InvalidDataException>(
            "a scheduled fetch counts a duplicate as an imported period")).WithMessage("*minor unit such as pence*was not finished*");
        var run = (await workflow.GetAsync((await workflow.ListImportsAsync()).Single().ImportId))!;
        run.IsIncomplete.Should().BeTrue("250 pence must not be compared as 250 pounds");
        run.MatchArtifactSha256.Should().BeNull();
    }

    [Fact]
    public async Task PenceCamtScope_IsAcceptedOnlyForItsRetainedRun()
    {
        var request = CommitRequest(PenceDocument("camt.053"));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.ValidateRetentionScopeAsync(request));

        await EarlierService().CommitAsync(request);

        await _service.ValidateRetentionScopeAsync(request);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => _service.ValidateRetentionScopeAsync(request with { FundAccountId = "FUND-B" }));
    }

    [Fact]
    public async Task PenceReviewRetainedBeforeTheRefusal_ReplaysItsReceipt_ButAnUncommittedReviewIsRefused()
    {
        var request = CommitRequest(PenceDocument("csv")) with { TenantId = "tenant", CompanyId = "company" };
        var earlier = EarlierService();
        var review = await earlier.PreviewReviewAsync(request);
        var reviewed = request with { ReviewId = review.ReviewId };

        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(reviewed));
        (await _workflow.ListImportsAsync()).Should().BeEmpty("a preview is not a retained import");

        var retained = await earlier.CommitAsync(reviewed);
        var replay = await _service.CommitAsync(reviewed);
        replay.Duplicate.Should().BeTrue();
        replay.RunId.Should().Be(retained.RunId);
        replay.RowOutcomes.Should().BeEquivalentTo(retained.RowOutcomes);
    }

    [Fact]
    public async Task PenceSource_CallerCannotAskForTheEarlierReading()
    {
        var request = CommitRequest(PenceDocument("csv") with { RetainedReplay = true });

        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request));
        (await _service.PreviewAsync(request.Document, null)).Status.Should().Be("NeedsAttention");
        (await _service.ValidateAsync(request.Document, null)).IsValid.Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    /// <summary>The import service as it read currencies before minor units were refused.</summary>
    private StatementImportService EarlierService(IStatementRunWorkflowService? workflow = null) => new(new StatementConnectorRegistry(
    [
        new EarlierReading(new Camt053StatementConnector()),
        new EarlierReading(new CsvStatementConnector(_catalog)),
        new EarlierReading(new IbFlexStatementConnector(_catalog)),
        new EarlierReading(new AlpacaActivityStatementConnector(_catalog, [], [])),
        new EarlierReading(new Bai2StatementConnector())
    ]), _catalog, workflow ?? _workflow, _root);

    private sealed class EarlierReading(IStatementConnector current) : IStatementConnector
    {
        public StatementConnectorDescriptor Descriptor => current.Descriptor;

        public bool CanHandle(StatementSourceDocument document) => current.CanHandle(document);

        public async Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
        {
            var parse = await current.ParseAsync(document with { RetainedReplay = true }, ct);
            // Activity evidence keeps the raw code, which the earlier gate compared without its case.
            return parse with
            {
                ActivityEvents = parse.ActivityEvents?.Select(item => item with { Currency = item.Currency?.ToUpperInvariant() }).ToArray()
            };
        }
    }

    private static StatementSourceDocument PenceDocument(string format)
    {
        var (name, content) = format switch
        {
            "csv" => ("pence.csv", "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
                + "FUND-A,LSEG,1,250,-250,trade,2026-06-02,GBp\n"),
            "ib-flex" => ("pence.xml", "<FlexQueryResponse><FlexStatements><FlexStatement accountId=\"FUND-A\"><CashTransactions>"
                + "<CashTransaction accountId=\"FUND-A\" amount=\"250\" type=\"Dividends\" dateTime=\"20260610\" currency=\"GBp\" transactionID=\"DIV-1\" />"
                + "</CashTransactions></FlexStatement></FlexStatements></FlexQueryResponse>"),
            "camt.053" => ("pence-camt.xml", "<Document xmlns=\"urn:iso:std:iso:20022:tech:xsd:camt.053.001.02\"><BkToCstmrStmt><Stmt><Id>S1</Id>"
                + "<Acct><Id><Othr><Id>FUND-A</Id></Othr></Id></Acct><Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp>"
                + "<Amt Ccy=\"GBp\">250</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-06-30</Dt></Dt></Bal></Stmt></BkToCstmrStmt></Document>"),
            "bai2" => ("pence.bai", "01,BANKONE,FUNDCO,260630,0800,FILE1,80,1,2/\n02,FUNDCO,BANKONE,1,260630,0800,GBp,2/\n"
                + "03,FUND-A,GBp,015,25000,,/\n49,25000,2/\n98,25000,1,4/\n99,25000,1,6/\n"),
            _ => ("pence.json", string.Empty)
        };
        if (format != "alpaca")
            return new StatementSourceDocument(name, Encoding.UTF8.GetBytes(content));
        var snapshot = JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        snapshot["portfolio"]!["positions"]![0]!["currency"] = "GBp";
        return new StatementSourceDocument(name, Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
    }

    private static StatementSourceDocument RichAlpacaDocument(
        string? currency,
        string? accountCurrency = "USD",
        BrokerageActivityCategory category = BrokerageActivityCategory.Trade,
        BrokerageActivitySubtype subtype = BrokerageActivitySubtype.TradeFill)
    {
        var snapshot = JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        snapshot["portfolio"]!["account"]!["currency"] = accountCurrency;
        snapshot["activity"]!["activities"] = new JsonArray(new JsonObject
        {
            ["eventId"] = "rich-fill-1",
            ["providerCode"] = subtype.ToString(),
            ["category"] = category.ToString(),
            ["subtype"] = subtype.ToString(),
            ["effectiveAt"] = "2026-06-02T14:30:00Z",
            ["currency"] = currency,
            ["netAmount"] = category == BrokerageActivityCategory.Trade ? 0m : 25m,
            ["symbol"] = "AAPL",
            ["quantity"] = 10m,
            ["price"] = 187.25m,
            ["metadata"] = new JsonObject { ["commission"] = "0.55" }
        });
        return new StatementSourceDocument("rich-alpaca.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
    }

    private StatementImportCommitRequest CommitRequest(
        StatementSourceDocument document,
        string fundAccountId = "FUND-A",
        string externalAccountId = "FUND-A",
        string? connectorId = null)
        => new(
            document,
            connectorId,
            SourceKind: "broker",
            SourceInstitution: "Sample Broker",
            FundAccountId: fundAccountId,
            ExternalAccountId: externalAccountId,
            PeriodStart: new DateOnly(2026, 6, 1),
            PeriodEnd: new DateOnly(2026, 6, 30),
            ToleranceProfileId: null,
            ImportedBy: "test-operator");

    [Fact]
    public async Task Preview_MixedCsv_ReportsMappingsKindBreakdownAndSuggestions()
    {
        var preview = await _service.PreviewAsync(FixtureDocument("csv-mixed-kinds.csv"), connectorId: null);

        preview.ConnectorId.Should().Be(CsvStatementConnector.ConnectorId, "auto-detection picks the CSV catch-all");
        preview.Status.Should().Be("ReadyToImport");
        preview.RecordCount.Should().Be(6);
        preview.KindSummaries.Should().HaveCount(5);
        preview.KindSummaries.Select(summary => summary.Kind).Should().BeEquivalentTo(
            "Position", "CashBalance", "Transaction", "Fee", "Dividend");
        preview.KindSummaries.Single(summary => summary.Kind == "Transaction").RecordCount.Should().Be(2);
        preview.KindSummaries.Single(summary => summary.Kind == "Transaction").SampleRecords.Should().NotBeEmpty();
        preview.ColumnMappings.Should().OnlyContain(mapping => mapping.Confidence == StatementColumnConfidenceDto.Exact);
        preview.ProfileSuggestions.Should().NotBeEmpty();
        preview.ProfileSuggestions[0].ProfileId.Should().Be(StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        preview.ProfileSuggestions[0].Score.Should().Be(1.0m);
    }

    [Theory]
    [InlineData("missing-currency")]
    [InlineData("blank-currency")]
    [InlineData("invalid-currency")]
    [InlineData("unknown-currency")]
    [InlineData("quantity-comma")]
    [InlineData("price-comma")]
    [InlineData("cash-comma")]
    [InlineData("fees-comma")]
    [InlineData("fees-invalid")]
    [InlineData("quantity-blank")]
    [InlineData("price-blank")]
    [InlineData("cash-blank")]
    public async Task MonthEndCanonicalUpload_MalformedEvidenceFailsBeforeRetention(string defect)
    {
        var columns = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission".Split(',').ToList();
        var values = new List<string> { "FUND-A", "SPY", "10", "500", "-5000", "trade", "2026-06-02", "", "USD", "1.5" };
        switch (defect)
        {
            case "missing-currency":
                columns.RemoveRange(7, 3);
                values.RemoveRange(7, 3);
                break;
            case "blank-currency":
                values[8] = " ";
                break;
            case "invalid-currency":
                values[8] = "???";
                break;
            case "unknown-currency":
                values[8] = "ZZZ";
                break;
            case "quantity-comma":
                values[2] = "1,25";
                break;
            case "price-comma":
                values[3] = "1,25";
                break;
            case "cash-comma":
                values[4] = "1,25";
                break;
            case "fees-comma":
                values[9] = "1,25";
                break;
            case "fees-invalid":
                values[9] = "unknown";
                break;
            case "quantity-blank":
                values[2] = " ";
                break;
            case "price-blank":
                values[3] = " ";
                break;
            case "cash-blank":
                values[4] = " ";
                break;
        }

        var content = string.Join(',', columns) + "\n" + string.Join(',', values.Select(value => "\"" + value + "\"")) + "\n";
        var document = new StatementSourceDocument("month-end.csv", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData("<CURSYM></CURSYM>")]
    [InlineData("<CURSYM>  </CURSYM>")]
    [InlineData("<CURSYM/>")]
    [InlineData("<CURSYM>ZZZ</CURSYM>")]
    public async Task MonthEndOfxUpload_ExplicitInvalidCurrencyCannotBorrowStatementCurrency(string currencyTag)
    {
        var content = "<OFX><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>FUND-A</ACCTID></BANKACCTFROM>"
            + "<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT><FITID>BANK-1</FITID>"
            + currencyTag + "</STMTTRN></STMTRS></OFX>";
        var document = new StatementSourceDocument("blank-currency.ofx", Encoding.UTF8.GetBytes(content));

        var validation = await _service.ValidateAsync(document, null);
        validation.IsValid.Should().BeFalse();
        var preview = await _service.PreviewAsync(document, null);
        preview.Issues.Should().Contain(issue => issue.Code == "ROW_INVALID_CURRENCY" && issue.RowNumber == null,
            "retained-record order cannot identify a physical source row for an OFX diagnostic");
        preview.Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData("CURDEF", "EUR")]
    [InlineData("CURDEF", "")]
    [InlineData("CURDEF", " ")]
    [InlineData("CURSYM", "EUR")]
    [InlineData("CURSYM", "")]
    [InlineData("CURSYM", " ")]
    public async Task MonthEndOfxUpload_ConflictingCurrencyTagsFailBeforeRetention(string tag, string conflicting)
    {
        var tags = $"<{tag}>USD</{tag}><{tag}>{conflicting}</{tag}><{tag}>USD</{tag}>";
        var content = "<OFX><STMTRS><BANKACCTFROM><ACCTID>FUND-A</ACCTID></BANKACCTFROM>"
            + (tag == "CURDEF" ? tags : "<CURDEF>USD</CURDEF>")
            + "<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT>"
            + (tag == "CURSYM" ? tags : string.Empty) + "</STMTTRN></STMTRS></OFX>";
        var document = new StatementSourceDocument("conflicting-currency.ofx", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndOfxUpload_EquivalentAccountCasingWithinOneStatementPreservesAuthorizedImport()
    {
        static string Transaction(string id) => "<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT>"
            + $"<FITID>{id}</FITID></STMTTRN>";
        var document = new StatementSourceDocument("account-casing.ofx",
            Encoding.UTF8.GetBytes("<OFX><STMTRS><CURDEF>USD</CURDEF>"
                + "<BANKACCTFROM><ACCTID>fund-a</ACCTID><ACCTID>FUND-A</ACCTID></BANKACCTFROM>"
                + Transaction("1") + Transaction("2") + "</STMTRS></OFX>"));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("ReadyToImport");
        (await _service.CommitAsync(CommitRequest(document))).RecordCount.Should().Be(2);
    }

    [Theory]
    [InlineData("STMTRS", "BANKACCTFROM", false)]
    [InlineData("STMTRS", "BANKACCTFROM", true)]
    [InlineData("CCSTMTRS", "CCACCTFROM", false)]
    [InlineData("CCSTMTRS", "CCACCTFROM", true)]
    [InlineData("INVSTMTRS", "INVACCTFROM", false)]
    [InlineData("INVSTMTRS", "INVACCTFROM", true)]
    public async Task MonthEndOfxUpload_MultipleContainingStatementsFailBeforeRetention(
        string statementTag, string accountTag, bool emptySecondStatement)
    {
        string Statement(string account, string id, string date) => $"<{statementTag}><CURDEF>USD</CURDEF>"
            + $"<{accountTag}><ACCTID>{account}</ACCTID></{accountTag}>"
            + $"<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>{date}</DTPOSTED><TRNAMT>-25</TRNAMT><FITID>{id}</FITID></STMTTRN>"
            + $"<LEDGERBAL><BALAMT>1000</BALAMT><DTASOF>{date}</DTASOF></LEDGERBAL></{statementTag}>";
        var second = emptySecondStatement ? $"<{statementTag}/>" : Statement("fund-a", "2", "20260630");
        var document = new StatementSourceDocument("multiple-statements.ofx",
            Encoding.UTF8.GetBytes("<OFX>" + Statement("FUND-A", "1", "20260615") + second + "</OFX>"));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        var preview = await _service.PreviewAsync(document, null);
        preview.Status.Should().Be("NeedsAttention");
        preview.Issues.Should().Contain(issue => issue.Code == "OFX_MULTIPLE_STATEMENTS");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData("FUND-A", "OTHER", "OTHER")]
    [InlineData("", "FUND-A", "FUND-A")]
    [InlineData("FUND-A</ACCTID><ACCTID>OTHER", "OTHER", "OTHER")]
    public async Task MonthEndOfxUpload_RowAccountCannotReplaceContainingHeader(string headerAccount, string rowAccount, string authorizedAccount)
    {
        var content = $"<OFX><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>{headerAccount}</ACCTID></BANKACCTFROM>"
            + $"<STMTTRN><ACCTID>{rowAccount}</ACCTID><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT>"
            + "</STMTTRN></STMTRS></OFX>";
        var document = new StatementSourceDocument("contradictory-account.ofx", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document, externalAccountId: authorizedAccount)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndOfxUpload_RowMayRepeatAuthoritativeHeaderWithEquivalentCasing()
    {
        const string content = "<OFX><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>FUND-A</ACCTID></BANKACCTFROM>"
            + "<STMTTRN><ACCTID>fund-a</ACCTID><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT>"
            + "</STMTTRN></STMTRS></OFX>";
        var document = new StatementSourceDocument("matching-account.ofx", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
        (await _service.CommitAsync(CommitRequest(document))).RecordCount.Should().Be(1);
    }

    [Fact]
    public async Task MonthEndOfxUpload_MixedRowAndStatementCurrenciesSurviveCanonicalMapping()
    {
        var content = "<OFX><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>FUND-A</ACCTID></BANKACCTFROM>"
            + "<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260602</DTPOSTED><TRNAMT>-25</TRNAMT><FITID>USD-1</FITID></STMTTRN>"
            + "<STMTTRN><TRNTYPE>DEBIT</TRNTYPE><DTPOSTED>20260603</DTPOSTED><TRNAMT>-10</TRNAMT><CURSYM>GBP</CURSYM><FITID>GBP-2</FITID></STMTTRN>"
            + "</STMTRS></OFX>";
        var document = new StatementSourceDocument("mixed-currencies.ofx", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("ReadyToImport");
        var result = await _service.CommitAsync(CommitRequest(document));
        var canonical = await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedCanonicalPath));
        canonical.Should().Contain(",USD,,USD-1");
        canonical.Should().Contain(",GBP,,GBP-2");
    }

    [Fact]
    public async Task MonthEndAlpacaSnapshot_FillsRetainAccountCurrencyThroughCommit()
    {
        var document = FixtureDocument("alpaca-combined-snapshot.json");
        (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
        var result = await _service.CommitAsync(CommitRequest(document, externalAccountId: "PA3ALPACA01"));
        result.RecordCount.Should().Be(8);
        var canonical = await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedCanonicalPath));
        canonical.Should().Contain(",USD,1.05,fill-1001");
        canonical.Should().Contain(",USD,1.02,fill-1002");
    }

    [Theory]
    [InlineData(null, "USD")]
    [InlineData("", "USD")]
    [InlineData("EUR", "EUR")]
    public async Task MonthEndAlpacaSnapshot_RichFillsRetainProvenCurrencyThroughCommit(
        string? sourceCurrency, string expectedCurrency)
    {
        var document = RichAlpacaDocument(sourceCurrency);

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("ReadyToImport");
        var result = await _service.CommitAsync(CommitRequest(document, externalAccountId: "PA3ALPACA01"));

        result.RecordCount.Should().Be(4, "rich activities replace the legacy fill/cash collections");
        var canonical = await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedCanonicalPath));
        canonical.Should().Contain($",{expectedCurrency},0.55,rich-fill-1");
        canonical.Should().Contain("-1872.5");
        canonical.Should().NotContain("fill-1001");
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("", "")]
    [InlineData("", "EUR")]
    [InlineData("ZZZ", "USD")]
    [InlineData("XXX", "USD")]
    [InlineData("XTS", "USD")]
    [InlineData("GBp", "USD")]
    [InlineData("", "USd")]
    public async Task MonthEndAlpacaSnapshot_RichFillsWithoutCurrencyEvidenceRefuseBeforeRetention(
        string sourceCurrency, string? accountCurrency)
    {
        var document = RichAlpacaDocument(sourceCurrency, accountCurrency);

        var validation = await _service.ValidateAsync(document, null);
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains("ROW_INVALID_CURRENCY", StringComparison.Ordinal));
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01")));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData(BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit)]
    [InlineData(BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CashDividend)]
    [InlineData(BrokerageActivityCategory.Fee, BrokerageActivitySubtype.Fee)]
    [InlineData(BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeCorrection)]
    [InlineData(BrokerageActivityCategory.Trade, BrokerageActivitySubtype.TradeBust)]
    public async Task MonthEndAlpacaSnapshot_NonFillRichActivitiesCannotBorrowAccountCurrency(
        BrokerageActivityCategory category, BrokerageActivitySubtype subtype)
    {
        var document = RichAlpacaDocument("", category: category, subtype: subtype);

        var validation = await _service.ValidateAsync(document, null);
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains("ROW_INVALID_CURRENCY", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01")));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndAlpacaSnapshot_RichFillCannotBorrowAnotherAccountsCurrency()
    {
        var snapshot = JsonNode.Parse(RichAlpacaDocument("").Content.Span)!;
        snapshot["portfolio"]!["account"]!["accountId"] = "OTHER-ACCOUNT";
        var document = new StatementSourceDocument("foreign-account.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        var validation = await _service.ValidateAsync(document, null);
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(error => error.Contains("ACCOUNT_SCOPE_MISMATCH", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01")));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndAlpacaSnapshot_PositionsWithoutRowCurrencyCannotBorrowAccountCurrency()
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        foreach (var position in snapshot["portfolio"]!["positions"]!.AsArray())
        {
            position!.AsObject().Remove("currency");
        }

        var document = new StatementSourceDocument("fetched-positions.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
        var validation = await _service.ValidateAsync(document, AlpacaActivityStatementConnector.ConnectorId);
        validation.IsValid.Should().BeFalse();
        var preview = await _service.PreviewAsync(document, AlpacaActivityStatementConnector.ConnectorId);
        preview.Issues.Should().Contain(issue => issue.Code == "ROW_INVALID_CURRENCY" && issue.RowNumber == null);
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document,
            externalAccountId: "PA3ALPACA01", connectorId: AlpacaActivityStatementConnector.ConnectorId)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task MonthEndAlpacaSnapshot_ExplicitBlankPositionCurrencyCannotBorrowAccountCurrency(string currency)
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        snapshot["portfolio"]!["positions"]![0]!["currency"] = currency;
        var document = new StatementSourceDocument("blank-position-currency.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        (await _service.ValidateAsync(document, AlpacaActivityStatementConnector.ConnectorId)).IsValid.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document,
            externalAccountId: "PA3ALPACA01", connectorId: AlpacaActivityStatementConnector.ConnectorId)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndAlpacaSnapshot_MissingAccountCurrencyFailsBeforeRetention()
    {
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        snapshot["portfolio"]!["account"]!["currency"] = null;
        var document = new StatementSourceDocument("missing-account-currency.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()));

        (await _service.ValidateAsync(document, AlpacaActivityStatementConnector.ConnectorId)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, AlpacaActivityStatementConnector.ConnectorId)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(
            CommitRequest(document, externalAccountId: "PA3ALPACA01", connectorId: AlpacaActivityStatementConnector.ConnectorId)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("ZZZ")]
    [InlineData("GBp")]
    [InlineData("ZAr")]
    public async Task MonthEndFlexActivity_UnknownCurrencyFailsBeforeRetention(string? currency)
    {
        var attribute = currency is null ? string.Empty : $" currency=\"{currency}\"";
        var content = "<FlexQueryResponse><FlexStatements><FlexStatement accountId=\"FUND-A\">"
            + "<AccountInformation accountId=\"FUND-A\" baseCurrency=\"USD\" />"
            + $"<InterestDetail accountId=\"FUND-A\" amount=\"-25\" dateTime=\"20260602\"{attribute} />"
            + "</FlexStatement></FlexStatements></FlexQueryResponse>";
        var document = new StatementSourceDocument("missing-interest-currency.xml", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, IbFlexStatementConnector.ConnectorId)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, IbFlexStatementConnector.ConnectorId)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document,
            connectorId: IbFlexStatementConnector.ConnectorId)));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndFlexActivity_ExplicitCurrencyCommitsWithoutChangingAmount()
    {
        const string content = "<FlexQueryResponse><FlexStatements><FlexStatement accountId=\"FUND-A\">"
            + "<InterestDetail accountId=\"FUND-A\" amount=\"-25\" dateTime=\"20260602\" currency=\"GBP\" transactionID=\"INT-1\" />"
            + "</FlexStatement></FlexStatements></FlexQueryResponse>";
        var document = new StatementSourceDocument("interest-currency.xml", Encoding.UTF8.GetBytes(content));

        (await _service.ValidateAsync(document, IbFlexStatementConnector.ConnectorId)).IsValid.Should().BeTrue();
        var result = await _service.CommitAsync(CommitRequest(document, connectorId: IbFlexStatementConnector.ConnectorId));
        result.RecordCount.Should().Be(1);
        (await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedCanonicalPath))).Should().Contain(",GBP,-25,INT-1");
    }

    [Theory]
    [InlineData("account", "ZZZ")]
    [InlineData("account", "GBp")]
    [InlineData("lot", "GBp")]
    [InlineData("borrow", "GBp")]
    [InlineData("account", null)]
    [InlineData("account", " ")]
    [InlineData("lot", "ZZZ")]
    [InlineData("lot", null)]
    [InlineData("lot", " ")]
    [InlineData("borrow", "ZZZ")]
    [InlineData("borrow", null)]
    [InlineData("borrow", " ")]
    [InlineData("account", "GBP")]
    [InlineData("lot", "GBP")]
    [InlineData("borrow", "GBP")]
    public async Task MonthEndFlexSidecars_RequireRecognizedCurrencyBeforeRetention(string kind, string? currency)
    {
        var attribute = currency is null ? string.Empty : $" currency=\"{currency}\"";
        var sidecar = kind switch
        {
            "account" => $"<AccountInformation accountId=\"FUND-A\" cashBalance=\"100\"{attribute} />",
            "lot" => $"<OpenLot accountId=\"FUND-A\" symbol=\"AAPL\" quantity=\"10\" costBasis=\"800\" acquiredDate=\"20260601\"{attribute} />",
            _ => $"<SecurityBorrowed accountId=\"FUND-A\" symbol=\"GME\" quantity=\"10\" feeAmount=\"2\"{attribute} />"
        };
        var content = "<FlexQueryResponse><FlexStatements><FlexStatement accountId=\"FUND-A\" toDate=\"20260630\">"
            + "<CashTransactions><CashTransaction type=\"Deposits/Withdrawals\" amount=\"25\" currency=\"USD\" dateTime=\"20260602\" /></CashTransactions>"
            + sidecar + "</FlexStatement></FlexStatements></FlexQueryResponse>";
        var document = new StatementSourceDocument("sidecar-currency.xml", Encoding.UTF8.GetBytes(content));
        var parsed = await new IbFlexStatementConnector(_catalog).ParseAsync(document);
        ((parsed.AccountSnapshots?.Count ?? 0) + (parsed.TaxLots?.Count ?? 0) + (parsed.BorrowPositions?.Count ?? 0))
            .Should().Be(1, "the supplemental currency must reach the retention boundary");

        if (currency == "GBP")
        {
            (await _service.ValidateAsync(document, null)).IsValid.Should().BeTrue();
            var result = await _service.CommitAsync(CommitRequest(document));
            var evidencePath = Path.Combine(_root, Path.GetDirectoryName(result.RetainedCanonicalPath)!, "canonical-evidence.json");
            (await File.ReadAllTextAsync(evidencePath)).Should().Contain("GBP");
            // Margin views scope retained evidence by the fund account the import was checked for.
            (await new StatementCanonicalEvidenceReader(_root).ListAsync()).Should().ContainSingle()
                .Which.Artifact.FundAccountId.Should().Be("FUND-A");
            return;
        }

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(CommitRequest(document)));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
    }

    [Fact]
    public async Task MonthEndFlexSidecars_AbsentAccountLotAndBorrowCurrenciesRemainUnknown()
    {
        const string content = "<FlexQueryResponse><FlexStatements><FlexStatement accountId=\"FUND-A\">"
            + "<AccountInformation accountId=\"FUND-A\" accountType=\"Margin\" />"
            + "<OpenLot accountId=\"FUND-A\" symbol=\"AAPL\" quantity=\"10\" costBasis=\"800\" lotID=\"LOT-1\" acquiredDate=\"20260601\" />"
            + "<SecurityBorrowed accountId=\"FUND-A\" symbol=\"GME\" quantity=\"-10\" feeRate=\"18\" feeAmount=\"2\" />"
            + "</FlexStatement></FlexStatements></FlexQueryResponse>";
        var parsed = await new IbFlexStatementConnector(_catalog).ParseAsync(
            new StatementSourceDocument("missing-sidecar-currency.xml", Encoding.UTF8.GetBytes(content)));

        parsed.AccountSnapshots.Should().ContainSingle().Which.Currency.Should().BeEmpty();
        parsed.TaxLots.Should().ContainSingle().Which.Currency.Should().BeEmpty();
        parsed.BorrowPositions.Should().ContainSingle().Which.Currency.Should().BeEmpty();
    }

    [Fact]
    public async Task Preview_FlexXml_AutoDetectsIbFlexConnector()
    {
        var preview = await _service.PreviewAsync(FixtureDocument("ib-flex-sample.xml"), connectorId: null);

        preview.ConnectorId.Should().Be(IbFlexStatementConnector.ConnectorId);
        preview.RecordCount.Should().Be(7);
    }

    [Fact]
    public async Task Preview_UnknownConnectorId_ReportsConnectorNotFound()
    {
        var preview = await _service.PreviewAsync(FixtureDocument("csv-mixed-kinds.csv"), connectorId: "nope");

        preview.Status.Should().Be("NeedsAttention");
        preview.Issues.Should().Contain(issue => issue.Code == "CONNECTOR_NOT_FOUND");
    }

    [Fact]
    public async Task Preview_DriftedLayout_SurfacesFormatDriftWarning()
    {
        var canonical = StatementBuiltInProfiles.All.Single(profile =>
            profile.ProfileId == StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        await _catalog.UpsertAsync(canonical with { ProfileId = "acme-clone-v1", IsBuiltIn = false });

        var first = await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv", "acme-clone-v1")));
        first.Duplicate.Should().BeFalse();

        var preview = await _service.PreviewAsync(FixtureDocument("csv-drifted-headers.csv", "acme-clone-v1"), connectorId: null);

        preview.Issues.Should().Contain(issue =>
            issue.Code == "FORMAT_DRIFT" && issue.Severity == StatementParseIssue.WarningSeverity);
    }

    [Fact]
    public async Task Commit_MixedCsv_CreatesRunBreaksAndReconciliationQueueCases()
    {
        var result = await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));

        result.Duplicate.Should().BeFalse();
        result.RunId.Should().NotBeNullOrWhiteSpace();
        result.RecordCount.Should().Be(6);
        result.KindSummaries.Should().HaveCount(5);
        // The matcher now reconciles against Meridian's own book. This test wires no internal
        // populations, so every one of the 6 statement rows is correctly unmatched — each becomes a
        // break and a queue case, instead of the old self-matcher fabricating position/near-zero matches.
        result.BreakCount.Should().Be(6);
        result.CaseCount.Should().Be(6);
        result.BreakIds.Should().HaveCount(6);
        result.CaseIds.Should().HaveCount(6);
        result.CaseIds.Should().OnlyContain(caseId => caseId.StartsWith("case:", StringComparison.OrdinalIgnoreCase));
        result.ReconciliationCaseRoutes.Should().HaveCount(6);
        result.ReconciliationCaseRoutes.Should().OnlyContain(route =>
            route.StartsWith($"/accounting/reconciliation/match?runId={Uri.EscapeDataString(result.RunId)}&caseId=", StringComparison.OrdinalIgnoreCase) &&
            route.Contains("&breakId=", StringComparison.OrdinalIgnoreCase));
        result.ReconciliationCaseLinks.Should().HaveCount(6);
        result.CaseIds.Should().Equal(result.ReconciliationCaseLinks.Select(link => link.CaseId));
        result.ReconciliationCaseRoutes.Should().Equal(result.ReconciliationCaseLinks.Select(link => link.Route));
        result.ReconciliationCaseLinks.Should().OnlyContain(link =>
            link.CaseId.StartsWith("case:", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(link.BreakId) &&
            link.Route.Contains($"caseId={Uri.EscapeDataString(link.CaseId)}", StringComparison.OrdinalIgnoreCase) &&
            link.Route.Contains($"breakId={Uri.EscapeDataString(link.BreakId!)}", StringComparison.OrdinalIgnoreCase) &&
            link.Status == "Open" &&
            !string.IsNullOrWhiteSpace(link.Priority) &&
            !string.IsNullOrWhiteSpace(link.Reason) &&
            !string.IsNullOrWhiteSpace(link.SuggestedNextAction));
        result.Status.Should().Be("Imported");

        var run = await _workflow.GetAsync(result.RunId);
        run.Should().NotBeNull();
        run!.Import.NormalizedRowCount.Should().Be(6);
        var rawPath = Path.Combine(_root, result.RetainedSourcePath);
        var canonicalPath = Path.Combine(_root, result.RetainedCanonicalPath);
        run.Import.SourceFileHash.Should().Be(
            Sha256Digest.Compute(await File.ReadAllBytesAsync(rawPath)),
            "the retained source hash is authoritative evidence for the original upload bytes");
        run.Import.CanonicalArtifactHash.Should().Be(
            Sha256Digest.Compute(await File.ReadAllBytesAsync(canonicalPath)),
            "the parse artifact hash is retained separately from the original upload hash");
        run.Cases.Should().HaveCount(6);
        run.Cases.Should().OnlyContain(reconciliationCase => reconciliationCase.Status == "Open");

        File.Exists(Path.Combine(_root, result.RetainedSourcePath)).Should().BeTrue();
        File.Exists(Path.Combine(_root, result.RetainedCanonicalPath)).Should().BeTrue();
        result.RetainedCanonicalEvidencePath.Should().NotBeNull();
        File.Exists(Path.Combine(_root, result.RetainedCanonicalEvidencePath!)).Should().BeTrue();
    }

    [Fact]
    public async Task Commit_MultiStatementOfxAccounts_RefusesBeforeRetainingEvidence()
    {
        const string row = "<STMTTRN><TRNTYPE>CREDIT</TRNTYPE><DTPOSTED>20260601</DTPOSTED><TRNAMT>10</TRNAMT></STMTTRN>";
        var content = "<OFX><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>FUND-A</ACCTID></BANKACCTFROM>" + row
            + "</STMTRS><STMTRS><CURDEF>USD</CURDEF><BANKACCTFROM><ACCTID>FUND-B</ACCTID></BANKACCTFROM>" + row + "</STMTRS></OFX>";
        var document = new StatementSourceDocument("mixed.ofx", Encoding.UTF8.GetBytes(content), ExternalAccountId: "FUND-A");
        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _service.PreviewAsync(document, null)).Status.Should().Be("NeedsAttention");
        var commit = () => _service.CommitAsync(CommitRequest(document));
        await commit.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*OFX_MULTIPLE_ACCOUNTS*");
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("accountSnapshot")]
    [InlineData("taxLots")]
    [InlineData("borrowPositions")]
    public async Task ScopedAlpacaImport_ConflictingSupplementalIdentityRefusesAllEvidence(string dataset)
    {
        const string selected = "PA3ALPACA01";
        var snapshot = JsonNode.Parse(StatementConnectorTestData.ReadFixture("alpaca-combined-snapshot.json"))!;
        var item = JsonNode.Parse(dataset switch
        {
            "accountSnapshot" => """{"providerId":"alpaca","currency":"USD","status":"ACTIVE","marginRegime":"Cash","cash":200,"equity":350,"buyingPower":200,"asOf":"2026-06-30T21:00:00Z"}""",
            "taxLots" => """{"lotId":"L1","symbol":"TLT","acquiredDate":"2026-06-01","quantity":2,"costBasis":150,"currency":"USD"}""",
            _ => """{"symbol":"TLT","quantity":2,"status":"Located","currency":"USD"}"""
        })!;
        item["accountId"] = "SECOND-PAPER-ACCOUNT";
        snapshot["portfolio"]![dataset] = dataset == "accountSnapshot" ? item : new JsonArray(item);
        var document = new StatementSourceDocument("portfolio.json", Encoding.UTF8.GetBytes(snapshot.ToJsonString()),
            ExternalAccountId: selected);
        var request = CommitRequest(document, externalAccountId: selected) with { TenantId = "tenant", CompanyId = "company" };

        var preview = await _service.PreviewAsync(document, null);
        preview.Status.Should().Be("NeedsAttention");
        preview.Issues.Should().Contain(issue => issue.Code == "ACCOUNT_SCOPE_MISMATCH");
        preview.KindSummaries.Should().BeEmpty();
        preview.AccountSnapshots.Should().BeEmpty();
        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.PreviewReviewAsync(request));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CommitAsync(request));
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-import-reviews")).Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports")).Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().BeEmpty();

        item["accountId"] = selected;
        var corrected = document with { Content = Encoding.UTF8.GetBytes(snapshot.ToJsonString()) };
        (await _service.PreviewAsync(corrected, null)).Status.Should().Be("ReadyToImport");
        (await _service.CommitAsync(request with { Document = corrected })).RecordCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task EmptyParse_ReportsBlockingPreflightWithoutCreatingReview()
    {
        var service = new StatementImportService(new StatementConnectorRegistry([new FixedRecordConnector()]), _catalog, _workflow, _root);
        var document = new StatementSourceDocument("empty.fixed", "empty"u8.ToArray());
        var request = CommitRequest(document, connectorId: "fixed-record") with { TenantId = "tenant", CompanyId = "company" };

        var preview = await service.PreviewReviewAsync(request);
        preview.Status.Should().Be("NeedsAttention");
        preview.Issues.Should().Contain(issue => issue.Code == "STATEMENT_EMPTY");
        preview.ReviewId.Should().BeNull();
        (await service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Commit_MixedParsedAccounts_FailsBeforeEvidenceRetentionOrMatching()
    {
        const string source =
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\n" +
            "FUND-A,AAPL,1,100,-100,trade,2026-06-02,,USD\n" +
            "FUND-B,MSFT,1,200,-200,trade,2026-06-03,,USD\n";
        var document = new StatementSourceDocument(
            "mixed-accounts.csv",
            Encoding.UTF8.GetBytes(source),
            ExternalAccountId: "FUND-A");

        (await _service.ValidateAsync(document, null)).IsValid.Should().BeFalse();
        var preview = await _service.PreviewAsync(document, null);
        preview.Issues.Should().Contain(issue => issue.Code == "ACCOUNT_SCOPE_MISMATCH");
        preview.KindSummaries.Should().BeEmpty();
        var unscoped = document with { ExternalAccountId = null };
        (await _service.ValidateAsync(unscoped, null)).IsValid.Should().BeTrue("unscoped validation inspects only the file format");

        var commit = () => _service.CommitAsync(CommitRequest(document));

        await commit.Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*parsed account identity*authorized external account*");
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports"))
            .Should()
            .BeFalse("conflicting account rows must fail before raw or canonical evidence is retained");
        (await _workflow.ListImportsAsync()).Should().BeEmpty(
            "conflicting account rows must fail before matching or casework begins");
    }

    [Fact]
    public async Task Commit_ConnectorOmitsParsedAccount_FailsBeforeEvidenceRetentionOrMatching()
    {
        var connector = new FixedRecordConnector(
            new StatementCanonicalRecord(
                StatementRecordKind.Transaction,
                Account: string.Empty,
                Symbol: "AAPL",
                Quantity: 1m,
                Price: 100m,
                CashAmount: -100m,
                ActivityType: "trade",
                TradeDate: new DateOnly(2026, 6, 2),
                Currency: "USD"));
        var service = new StatementImportService(
            new StatementConnectorRegistry([connector]),
            _catalog,
            _workflow,
            _root);
        var document = new StatementSourceDocument(
            "missing-account.fixed",
            "fixed"u8.ToArray(),
            ExternalAccountId: "FUND-A");

        var commit = () => service.CommitAsync(
            CommitRequest(document, connectorId: connector.Descriptor.ConnectorId));

        await commit.Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*missing or conflicting parsed account identity*");
        Directory.Exists(Path.Combine(_root, "reconciliation", "statement-connector-imports"))
            .Should()
            .BeFalse("missing account identity must fail before raw or canonical evidence is retained");
        (await _workflow.ListImportsAsync()).Should().BeEmpty(
            "missing account identity must fail before matching or casework begins");
    }

    [Fact]
    public async Task Commit_CanonicalArtifactQuotesDelimiterAndQuoteCharactersWithoutCollisions()
    {
        const string source =
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId\n" +
            "FUND-A,\"BRK,B\",1,500,-500,trade,2026-06-02,,USD,,\"TX,\"\"1\"\"\"\n";
        var document = new StatementSourceDocument("quoted-values.csv", Encoding.UTF8.GetBytes(source));

        var result = await _service.CommitAsync(CommitRequest(document));

        var canonicalPath = Path.Combine(_root, result.RetainedCanonicalPath);
        var artifact = await File.ReadAllTextAsync(canonicalPath);
        artifact.Should().Contain("\"BRK,B\"");
        artifact.Should().Contain("\"TX,\"\"1\"\"\"");
        var run = await _workflow.GetAsync(result.RunId);
        run.Should().NotBeNull();
        run!.Import.NormalizedRowCount.Should().Be(1);
    }

    [Fact]
    public async Task Commit_RendersDeterministicCanonicalArtifact()
    {
        var result = await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));

        var artifact = await File.ReadAllTextAsync(Path.Combine(_root, result.RetainedCanonicalPath));
        artifact.Should().Be(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId,activityCategory,activitySubtype,providerActivityCode,relatedTransactionId,orderId,description\n" +
            "FUND-A,AAPL,100,187.25,-18726.05,trade,2026-06-02,2026-06-04,USD,1.05,T-1001,,,,,,\n" +
            "FUND-A,MSFT,-50,412.10,20603.98,trade,2026-06-15,2026-06-17,USD,1.02,T-1002,,,,,,\n" +
            "FUND-A,AAPL,100,190.10,19010.00,position,2026-06-30,,USD,,,,,,,,\n" +
            "FUND-A,,0,0,31247.93,cash,2026-06-30,,USD,,,,,,,,\n" +
            "FUND-A,,0,0,-25.00,fee,2026-06-28,,USD,,F-9001,,,,,,\n" +
            "FUND-A,AAPL,0,0,24.00,dividend,2026-06-10,,USD,,D-7001,,,,,,\n");
    }

    [Fact]
    public async Task Commit_SourceFileNamedCanonicalCsv_RetainsRawAndCanonicalSeparately()
    {
        // A source file literally named "canonical.csv" must not collide with the rendered canonical
        // artifact. The raw evidence is retained under its own subdirectory, so neither file overwrites
        // the other and the original source bytes survive intact.
        var rawContent = StatementConnectorTestData.ReadFixture("csv-mixed-kinds.csv");
        var document = new StatementSourceDocument("canonical.csv", rawContent);

        var result = await _service.CommitAsync(CommitRequest(document));

        var rawPath = Path.Combine(_root, result.RetainedSourcePath);
        var canonicalPath = Path.Combine(_root, result.RetainedCanonicalPath);
        File.Exists(rawPath).Should().BeTrue();
        File.Exists(canonicalPath).Should().BeTrue();
        Path.GetFullPath(rawPath).Should().NotBe(
            Path.GetFullPath(canonicalPath),
            "the raw source and the rendered canonical artifact must be retained at distinct paths");
        (await File.ReadAllBytesAsync(rawPath)).Should().Equal(
            rawContent,
            "the retained raw evidence must be the untouched source bytes, not the canonical rendering");
        (await File.ReadAllTextAsync(canonicalPath)).Should().StartWith(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate");
    }

    [Theory]
    [InlineData(".", "statement.dat")]
    [InlineData("..", "statement.dat")]
    [InlineData("CON.csv", "statement.dat")]
    [InlineData("../../broker.csv", "broker.csv")]
    [InlineData("normal-statement.csv", "normal-statement.csv")]
    public async Task Commit_RetainedSourceName_IsOnePortablePathSegment(
        string suppliedFileName,
        string expectedRetainedFileName)
    {
        var source = StatementConnectorTestData.ReadFixture("csv-mixed-kinds.csv");
        var document = new StatementSourceDocument(suppliedFileName, source);

        var result = await _service.CommitAsync(CommitRequest(
            document,
            connectorId: CsvStatementConnector.ConnectorId));

        Path.GetFileName(result.RetainedSourcePath).Should().Be(expectedRetainedFileName);
        var retainedPath = Path.GetFullPath(Path.Combine(_root, result.RetainedSourcePath));
        var retainedRoot = Path.GetFullPath(Path.Combine(_root, "reconciliation", "statement-connector-imports"));
        retainedPath.Should().StartWith(
            retainedRoot + Path.DirectorySeparatorChar,
            "the retained raw statement must remain below the connector import root");
        (await File.ReadAllBytesAsync(retainedPath)).Should().Equal(source);
    }

    [Fact]
    public async Task Commit_CapturesCallerBytesOnceBeforeParsingHashingAndRetention()
    {
        var callerBuffer = StatementConnectorTestData.ReadFixture("csv-mixed-kinds.csv").ToArray();
        var expectedSource = callerBuffer.ToArray();
        var connector = new CallerBufferMutatingConnector(
            new CsvStatementConnector(_catalog),
            () => callerBuffer[0] = (byte)'X');
        var service = new StatementImportService(
            new StatementConnectorRegistry([connector]),
            _catalog,
            _workflow,
            _root);
        var document = new StatementSourceDocument("mutable-source.csv", callerBuffer);

        var result = await service.CommitAsync(CommitRequest(
            document,
            connectorId: connector.Descriptor.ConnectorId));

        callerBuffer[0].Should().Be((byte)'X', "the test connector must mutate the caller-owned array");
        var retainedPath = Path.Combine(_root, result.RetainedSourcePath);
        (await File.ReadAllBytesAsync(retainedPath)).Should().Equal(
            expectedSource,
            "parsing, hashing, and retention must all use the immutable entry snapshot");
        var run = await _workflow.GetAsync(result.RunId);
        run.Should().NotBeNull();
        run!.Import.SourceFileHash.Should().Be(
            Sha256Digest.Compute(expectedSource));
    }

    [Fact]
    public async Task Commit_RetainedEvidencePathThroughDirectoryLink_IsRejected()
    {
        var reconciliationDirectory = Path.Combine(_root, "reconciliation");
        var retainedImportsLink = Path.Combine(
            reconciliationDirectory,
            "statement-connector-imports");
        var outsideRoot = _root + "-outside";
        Directory.CreateDirectory(reconciliationDirectory);
        Directory.CreateDirectory(outsideRoot);
        try
        {
            try
            {
                Directory.CreateSymbolicLink(retainedImportsLink, outsideRoot);
            }
            catch (Exception ex) when (
                ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return;
            }

            var commit = () => _service.CommitAsync(
                CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));

            await commit.Should().ThrowAsync<InvalidOperationException>();
            Directory.EnumerateFileSystemEntries(outsideRoot).Should().BeEmpty(
                "statement retention must not follow a reparse point outside DataRoot");
        }
        finally
        {
            try
            {
                Directory.Delete(outsideRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Commit_ReimportWithChangedMapping_PreservesEachCanonicalArtifact()
    {
        var originalDocument = FixtureDocument("csv-mixed-kinds.csv");
        var first = await _service.CommitAsync(CommitRequest(originalDocument));
        var firstArtifact = await File.ReadAllTextAsync(Path.Combine(_root, first.RetainedCanonicalPath));

        var canonicalProfile = StatementBuiltInProfiles.All.Single(profile =>
            profile.ProfileId == StatementMappingProfileRegistry.CanonicalCsvV1ProfileId);
        var remappedProfile = canonicalProfile with
        {
            ProfileId = "canonical-price-quantity-swapped-v1",
            DisplayName = "Canonical CSV with price and quantity swapped",
            IsBuiltIn = false,
            Fields = canonicalProfile.Fields
                .Select(field => field.CanonicalField switch
                {
                    "Quantity" => field with { SourceColumn = "price" },
                    "Price" => field with { SourceColumn = "quantity" },
                    _ => field
                })
                .ToArray()
        };
        await _catalog.UpsertAsync(remappedProfile);

        var remappedDocument = originalDocument with { MappingProfileId = remappedProfile.ProfileId };
        var second = await _service.CommitAsync(CommitRequest(remappedDocument));
        var secondArtifact = await File.ReadAllTextAsync(Path.Combine(_root, second.RetainedCanonicalPath));

        first.Duplicate.Should().BeFalse();
        second.Duplicate.Should().BeFalse("a changed canonical rendering is a distinct reconciliation run");
        first.RetainedCanonicalPath.Should().NotBe(second.RetainedCanonicalPath);
        firstArtifact.Should().NotBe(secondArtifact);
        (await File.ReadAllTextAsync(Path.Combine(_root, first.RetainedCanonicalPath))).Should().Be(
            firstArtifact,
            "a later import must not replace the normalized evidence referenced by the first run");
    }

    [Fact]
    public async Task Commit_AfterASecurityMasterOutage_ComparesTheStatement_InsteadOfReportingADuplicate()
    {
        var outage = true;
        var (service, workflow) = ServiceWithSecurityMaster(() => outage);
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv"));

        await service.Invoking(item => item.CommitAsync(request)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Security Master could not be read*");
        await service.Invoking(item => item.CommitAsync(request)).Should().ThrowAsync<InvalidOperationException>("the outage continues");
        outage = false;
        // Another operator may finish what the first one started.
        var retried = await service.CommitAsync(request with { ImportedBy = "second-operator" });

        retried.Status.Should().Be("Imported");
        retried.Duplicate.Should().BeFalse("nothing was compared before");
        retried.BreakCount.Should().BeGreaterThan(0);
        (await workflow.ListImportsAsync()).Should().ContainSingle().Which.ImportId.Should().Be(retried.RunId);
        (await service.CommitAsync(request)).Status.Should().Be("Duplicate", "a completed comparison is never made again");
    }

    [Fact]
    public async Task Commit_RetryThatDescribesTheStatementDifferently_FinishesTheRunAsItWasFirstImported()
    {
        var outage = true;
        var (service, workflow) = ServiceWithSecurityMaster(() => outage);
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv"));
        await service.Invoking(item => item.CommitAsync(request)).Should().ThrowAsync<StatementSecurityMasterUnavailableException>();
        outage = false;

        var retried = await service.CommitAsync(request with { SourceInstitution = "Another Spelling", ToleranceProfileId = "another-profile" });

        retried.Status.Should().Be("Imported");
        retried.NextAction.Should().Contain($"tolerance profile '{StatementToleranceProfile.DefaultProfileId}'", "the requested profile was not the one used");
        var import = (await workflow.ListImportsAsync()).Should().ContainSingle().Subject;
        import.SourceInstitution.Should().Be(request.SourceInstitution);
    }

    private (StatementImportService Service, StatementRunWorkflowService Workflow) ServiceWithSecurityMaster(Func<bool> outage)
    {
        var securities = Substitute.For<ISecurityResolver>();
        securities.FindClaimWindowsAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => outage()
            ? throw new TimeoutException("Synthetic outage.") : (IReadOnlyList<SecurityIdentityClaimWindow>?)[]);
        var statementStore = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        var workflow = StatementRunWorkflowService.CreateEphemeralForTesting(statementStore,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()), new CsvBrokerStatementService(statementStore),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()), securityResolver: securities);
        return (new StatementImportService(_registry, _catalog, workflow, _root), workflow);
    }

    [Fact]
    public async Task Commit_SameStatementTwice_IsIdempotentDuplicate()
    {
        var first = await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));
        var second = await _service.CommitAsync(CommitRequest(FixtureDocument("csv-mixed-kinds.csv")));

        second.Duplicate.Should().BeTrue();
        second.RunId.Should().Be(first.RunId, "the duplicate key is the import id");
        second.Status.Should().Be("Duplicate");
        second.BreakCount.Should().Be(first.BreakCount);
        second.CaseCount.Should().Be(first.CaseCount);
        second.BreakIds.Should().Equal(first.BreakIds);
        second.CaseIds.Should().Equal(first.CaseIds);
        second.ReconciliationCaseRoutes.Should().Equal(first.ReconciliationCaseRoutes);
        second.ReconciliationCaseLinks.Should().BeEquivalentTo(first.ReconciliationCaseLinks);
    }

    [Fact]
    public async Task Commit_SameStatementForAnotherFundAccount_KeepsEachImportsRecordedOwner()
    {
        var document = FixtureDocument("csv-mixed-kinds.csv");

        var first = await _service.CommitAsync(CommitRequest(document, fundAccountId: "FUND-OWNER-1"));
        var second = await _service.CommitAsync(CommitRequest(document, fundAccountId: "FUND-OWNER-2"));

        first.RetainedCanonicalPath.Should().NotBe(second.RetainedCanonicalPath,
            "the evidence sidecar records its owning fund account, so another owner must not overwrite it");
        var owners = (await new StatementCanonicalEvidenceReader(_root).ListAsync())
            .Select(static envelope => envelope.Artifact.FundAccountId);
        owners.Should().BeEquivalentTo(["FUND-OWNER-1", "FUND-OWNER-2"]);
    }

    [Fact]
    public async Task Commit_SameStatementForDifferentLedgerBooks_RetainsDistinctScopedImports()
    {
        var document = FixtureDocument("csv-mixed-kinds.csv");
        var periodId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var firstScope = new StatementAccountingScope(
            "fund-profile-alpha",
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            periodId,
            new DateOnly(2026, 6, 30));
        var secondScope = firstScope with
        {
            LedgerBookId = Guid.Parse("33333333-3333-3333-3333-333333333333")
        };
        var firstRequest = CommitRequest(document) with { AccountingScope = firstScope };
        var secondRequest = CommitRequest(document) with { AccountingScope = secondScope };

        var first = await _service.CommitAsync(firstRequest);
        var second = await _service.CommitAsync(secondRequest);

        first.Duplicate.Should().BeFalse();
        second.Duplicate.Should().BeFalse(
            "identical source bytes bound to different ledger books are different accounting evidence");
        second.RunId.Should().NotBe(first.RunId);
        var imports = await _workflow.ListImportsAsync();
        imports.Should().Contain(import =>
            import.ImportId == first.RunId &&
            import.AccountingScope == firstScope);
        imports.Should().Contain(import =>
            import.ImportId == second.RunId &&
            import.AccountingScope == secondScope);
    }

    [Fact]
    public async Task Scenario_UpgradeAfterCanonicalOnlyImport_ReimportReturnsTheRetainedLegacyRun()
    {
        const string source =
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\n" +
            "FUND-A,AAPL,1,100,-100,trade,2026-06-02,,USD\n";
        // The pre-upgrade run is keyed by the hash of the canonical rendering, so this constant has
        // to be the exact artifact the writer produces today — including every trailing column.
        const string canonical =
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId,activityCategory,activitySubtype,providerActivityCode,relatedTransactionId,orderId,description\n" +
            "FUND-A,AAPL,1,100,-100,trade,2026-06-02,,USD,,,,,,,,\n";
        var document = new StatementSourceDocument("legacy-import.csv", Encoding.UTF8.GetBytes(source));
        var canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var rawHash = Convert.ToHexString(SHA256.HashData(document.Content.Span));
        var periodStart = new DateOnly(2026, 6, 1);
        var periodEnd = new DateOnly(2026, 6, 30);
        var legacyRunId = StatementDuplicateKey.Create("FUND-A", periodStart, periodEnd, canonicalHash);
        var hardenedRunId = StatementDuplicateKey.Create(
            "FUND-A",
            periodStart,
            periodEnd,
            rawHash,
            canonicalHash);
        legacyRunId.Should().NotBe(hardenedRunId, "the upgrade scenario must exercise the old canonical-only identity");

        var store = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        await store.SaveImportAsync(
            new CanonicalStatementImport(
                legacyRunId,
                "broker",
                periodEnd,
                DateTimeOffset.UtcNow.AddDays(-1),
                Path.Combine(_root, "legacy", "canonical.csv"),
                canonicalHash,
                RawRowCount: 1,
                NormalizedRowCount: 1)
            {
                SourceInstitution = "Sample Broker",
                FundAccountId = "FUND-A",
                ExternalAccountId = "FUND-A",
                StatementPeriodStart = periodStart,
                StatementPeriodEnd = periodEnd,
                OriginalFileName = document.FileName,
                MappingProfileId = StatementMappingProfileRegistry.CanonicalCsvV1ProfileId,
                ToleranceProfileId = StatementToleranceProfile.DefaultProfileId,
                ImportedBy = "pre-upgrade-operator",
                SourceFileHash = canonicalHash,
                CanonicalArtifactHash = canonicalHash,
                DuplicateKey = legacyRunId
            },
            []);

        var result = await _service.CommitAsync(CommitRequest(document));

        result.Duplicate.Should().BeTrue();
        result.RunId.Should().Be(legacyRunId, "operator links must target the retained pre-upgrade run");
        result.RunId.Should().NotBe(hardenedRunId);
        (await store.ListImportsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Commit_OfxAndFlexStatements_LandInTheSameQueue()
    {
        var ofxResult = await _service.CommitAsync(CommitRequest(
            FixtureDocument("ofx-102-bank.ofx"),
            "FUND-OFX",
            "FUND-A-CASH"));
        var flexResult = await _service.CommitAsync(CommitRequest(
            FixtureDocument("ib-flex-sample.xml"),
            "FUND-FLEX",
            "U1234567"));

        ofxResult.RecordCount.Should().Be(4);
        flexResult.RecordCount.Should().Be(7);

        // OFX STMTTRN movements commit into the transaction lane with only LEDGERBAL as a cash
        // balance; Flex CashTransactions likewise land as transactions, never as ending balances.
        ofxResult.KindSummaries.Single(summary => summary.Kind == "Transaction").RecordCount.Should().Be(2);
        ofxResult.KindSummaries.Single(summary => summary.Kind == "CashBalance").RecordCount.Should().Be(1);
        flexResult.KindSummaries.Single(summary => summary.Kind == "Transaction").RecordCount.Should().Be(3);
        flexResult.KindSummaries.Should().NotContain(summary => summary.Kind == "CashBalance");

        var imports = await _workflow.ListImportsAsync();
        imports.Select(import => import.ImportId).Should().Contain([ofxResult.RunId, flexResult.RunId]);
    }

    [Fact]
    public async Task Commit_BlockingParseErrors_Throw()
    {
        var content = "symbol,quantity,price,cashAmount,activityType,tradeDate\nAAPL,1,10,-10,trade,2026-06-01\n";
        var document = new StatementSourceDocument("missing-account.csv", Encoding.UTF8.GetBytes(content));

        var act = () => _service.CommitAsync(CommitRequest(document));

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*Account*");
    }

    [Fact]
    public async Task Commit_UnsupportedSourceKind_Throws()
    {
        var request = CommitRequest(FixtureDocument("csv-mixed-kinds.csv")) with { SourceKind = "local" };

        var act = () => _service.CommitAsync(request);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*broker*custodian*");
    }

    [Fact]
    public async Task FetchDocument_NonFetchingConnector_Throws()
    {
        var act = () => _service.FetchDocumentAsync(new StatementFetchRequest(CsvStatementConnector.ConnectorId, "EXT-001"));

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task FetchPreview_SelectedAccountIsPreservedAndConflictingProviderScopeIsRejected()
    {
        var request = new StatementFetchRequest(FakeFetchingConnector.FakeConnectorId, "EXT-002");
        var fetched = await _service.FetchDocumentAsync(request);
        fetched.ExternalAccountId.Should().Be("EXT-002");
        var preview = await _service.PreviewAsync(fetched, request.ConnectorId);
        preview.Issues.Should().Contain(issue => issue.Code == "ACCOUNT_SCOPE_MISMATCH");
        preview.KindSummaries.Should().BeEmpty();

        _fetchingConnector.ReturnedAccountId = "EXT-001";
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.FetchDocumentAsync(request));
        (await _workflow.ListImportsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ScheduleStore_LegacySnapshot_DefaultsSourceKindToBroker()
    {
        var schedulePath = Path.Combine(_root, "reconciliation", "statement-fetch-schedules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(schedulePath)!);
        await File.WriteAllTextAsync(
            schedulePath,
            """
            {
              "version": 1,
              "schedules": [
                {
                  "scheduleId": "legacy-schedule",
                  "connectorId": "fake-fetch",
                  "externalAccountId": "EXT-LEGACY",
                  "fundAccountId": "FUND-LEGACY",
                  "sourceInstitution": "Legacy Broker",
                  "mappingProfileId": null,
                  "toleranceProfileId": "statement-default",
                  "cadenceHours": 24,
                  "enabled": true,
                  "lastRunAtUtc": null,
                  "lastRunStatus": null
                }
              ]
            }
            """);

        var schedule = (await new FileStatementFetchScheduleStore(_root).ListAsync()).Single();

        schedule.SourceKind.Should().Be("broker");
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service);
        var runner = new StatementFetchScheduleRunner(
            new FileStatementFetchScheduleStore(_root),
            _service,
            ingestion);

        var result = await runner.RunScheduleAsync(
            schedule,
            new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero));

        result.Should().BeNull();
        _fetchingConnector.LastRequest.Should().BeNull(
            "a legacy unscoped schedule must fail before any remote request");
        ingestion.LastCommand.Should().BeNull(
            "a legacy schedule without tenant/company/book/period authority must fail before ingestion");
        (await new FileStatementFetchScheduleStore(_root).ListAsync())
            .Single()
            .LastRunStatus
            .Should()
            .Be("Failed: InvalidOperationException");
    }

    [Fact]
    public async Task ScheduleStore_AuthorityChanges_ClearUnrelatedRunHistory()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var periodStart = new DateOnly(2026, 6, 1);
        var periodEnd = new DateOnly(2026, 6, 30);
        var original = CreateScopedSchedule("authority-template", periodStart, periodEnd);
        var nextPeriodStart = new DateOnly(2026, 7, 1);
        var nextPeriodEnd = new DateOnly(2026, 7, 31);
        var authorityChanges = new (string Name, StatementFetchSchedule Schedule)[]
        {
            (
                "account",
                original with
                {
                    ExternalAccountId = "EXT-002",
                    FundAccountId = "FUND-SCHED-002"
                }),
            (
                "period",
                original with
                {
                    PeriodStart = nextPeriodStart,
                    PeriodEnd = nextPeriodEnd,
                    AccountingScope = new StatementAccountingScope(
                        "fund-profile-scheduled",
                        Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        Guid.Parse("33333333-3333-3333-3333-333333333333"),
                        nextPeriodEnd)
                }),
            (
                "source",
                original with
                {
                    ConnectorId = "replacement-fetch",
                    SourceInstitution = "Replacement Broker",
                    SourceKind = "broker",
                    MappingProfileId = "replacement-profile"
                })
        };
        var ranAt = new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero);

        for (var index = 0; index < authorityChanges.Length; index++)
        {
            var scheduleId = $"authority-change-{index}";
            await scheduleStore.UpsertAsync(original with { ScheduleId = scheduleId });
            await scheduleStore.RecordRunAsync(scheduleId, original.AccountingScope, ranAt, "Imported prior authority");
            await scheduleStore.RecordFailureAsync(
                scheduleId,
                original.AccountingScope,
                ranAt.AddHours(1),
                "Failed: prior authority");

            var updated = await scheduleStore.UpsertAsync(
                authorityChanges[index].Schedule with { ScheduleId = scheduleId });

            updated.LastRunAtUtc.Should().BeNull(
                $"{authorityChanges[index].Name} changes cannot inherit a successful-run cursor");
            updated.LastAttemptAtUtc.Should().BeNull(
                $"{authorityChanges[index].Name} changes cannot inherit an attempt cadence watermark");
            updated.LastRunStatus.Should().BeNull(
                $"{authorityChanges[index].Name} changes cannot inherit an unrelated outcome");
        }
    }

    [Fact]
    public async Task ScheduleStore_CadenceOnlyEdit_PreservesRunHistory()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var schedule = CreateScopedSchedule(
            "cadence-only",
            new DateOnly(2026, 6, 1),
            new DateOnly(2026, 6, 30));
        var ranAt = new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero);
        await scheduleStore.UpsertAsync(schedule);
        await scheduleStore.RecordRunAsync(schedule.ScheduleId, schedule.AccountingScope, ranAt, "Imported");

        var updated = await scheduleStore.UpsertAsync(schedule with
        {
            CadenceHours = 48,
            Enabled = false
        });

        updated.LastRunAtUtc.Should().Be(ranAt);
        updated.LastAttemptAtUtc.Should().Be(ranAt);
        updated.LastRunStatus.Should().Be("Imported");
    }

    [Fact]
    public async Task ScheduleRunner_RunsDueSchedules_AndRecordsOutcome()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service);
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion);
        var periodStart = new DateOnly(2026, 6, 1);
        var periodEnd = new DateOnly(2026, 6, 30);
        var accountingScope = new StatementAccountingScope(
            "fund-profile-scheduled",
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            periodEnd);
        var schedule = await scheduleStore.UpsertAsync(new StatementFetchSchedule(
            ScheduleId: string.Empty,
            ConnectorId: FakeFetchingConnector.FakeConnectorId,
            ExternalAccountId: "EXT-001",
            FundAccountId: "FUND-SCHED",
            SourceInstitution: "Fake Custodian",
            MappingProfileId: null,
            ToleranceProfileId: "statement-default",
            CadenceHours: 24,
            Enabled: true,
            SourceKind: "custodian",
            TenantId: "tenant-scheduled",
            CompanyId: "company-scheduled",
            PeriodStart: periodStart,
            PeriodEnd: periodEnd,
            AccountingScope: accountingScope));

        var now = new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero);
        var ran = await runner.RunDueSchedulesAsync(now);

        ran.Should().Be(1);
        var updated = (await scheduleStore.ListAsync()).Single();
        updated.LastRunAtUtc.Should().Be(now);
        updated.LastRunStatus.Should().StartWith("Imported");
        (await _workflow.ListImportsAsync()).Single().Broker.Should().Be("custodian");
        ingestion.LastCommand.Should().NotBeNull();
        ingestion.LastCommand!.TenantId.Should().Be("tenant-scheduled");
        ingestion.LastCommand.CompanyId.Should().Be("company-scheduled");
        ingestion.LastCommand.PeriodStart.Should().Be(periodStart);
        ingestion.LastCommand.PeriodEnd.Should().Be(periodEnd);
        ingestion.LastCommand.AccountingScope.Should().Be(accountingScope);
        ingestion.LastAuthorizationCommand.Should().NotBeNull();
        ingestion.LastAuthorizationCommand!.TenantId.Should().Be("tenant-scheduled");
        ingestion.LastAuthorizationCommand.CompanyId.Should().Be("company-scheduled");
        ingestion.LastAuthorizationCommand.FundAccountId.Should().Be("FUND-SCHED");
        ingestion.LastAuthorizationCommand.ExternalAccountId.Should().Be("EXT-001");
        ingestion.LastAuthorizationCommand.SourceInstitution.Should().Be("Fake Custodian");
        ingestion.LastAuthorizationCommand.AccountingScope.Should().Be(accountingScope);
        ingestion.AuthorizationTenant.Should().Be("tenant-scheduled");
        ingestion.IngestionTenant.Should().Be("tenant-scheduled");
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull("completed work must release retained authority");
        _fetchingConnector.LastRequest.Should().NotBeNull();
        _fetchingConnector.LastRequest!.Since.Should().Be(
            new DateTimeOffset(periodStart, TimeOnly.MinValue, TimeSpan.Zero),
            "the remote lower bound comes from the immutable retained period, not cadence or run history");
        _fetchingConnector.LastRequest.UntilExclusive.Should().Be(
            new DateTimeOffset(periodEnd.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero),
            "the exclusive remote upper bound is the day after the immutable inclusive period end");
        _fetchingConnector.LastRequest.Datasets.Should().Be(
            StatementFetchDatasets.Activity,
            "a current portfolio snapshot cannot truthfully represent a retained historical period end");

        // Just ran: not due again until the cadence elapses.
        (await runner.RunDueSchedulesAsync(now.AddHours(1))).Should().Be(0);
        (await runner.RunDueSchedulesAsync(now.AddHours(25))).Should().Be(1);
    }

    [Theory]
    [InlineData(true, 2, false)]  // Too soon: corrections for June can still arrive.
    [InlineData(true, 3, true)]
    [InlineData(false, 3, false)] // The default keeps the exact period it was saved with.
    public async Task ScheduleRunner_RollsToTheNextOpenPeriod_OnlyWhenAskedAndSettled(bool rollForward, int daysAfterEnd, bool moves)
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var june = CreateScopedSchedule("rolling", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)) with { RollForward = rollForward };
        await scheduleStore.UpsertAsync(june);
        var july = june.AccountingScope! with { AccountingPeriodId = Guid.NewGuid(), AsOfDate = new DateOnly(2026, 7, 31) };
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service) { NextPeriod = new(new DateOnly(2026, 7, 1), july) };
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion);
        var settled = new DateTimeOffset(2026, 6, 30, 6, 0, 0, TimeSpan.Zero).AddDays(daysAfterEnd);

        (await runner.RunDueSchedulesAsync(settled)).Should().Be(1);
        ingestion.LastCommand!.PeriodEnd.Should().Be(new DateOnly(2026, 6, 30), "June is fetched before it is left");
        (await runner.RunDueSchedulesAsync(settled.AddHours(48))).Should().Be(1);

        var saved = (await scheduleStore.ListAsync()).Single();
        saved.PeriodEnd.Should().Be(moves ? new DateOnly(2026, 7, 31) : new DateOnly(2026, 6, 30));
        ingestion.LastCommand!.AccountingScope.Should().Be(moves ? july : june.AccountingScope);
        saved.RollForward.Should().Be(rollForward);
    }

    [Fact]
    public async Task ScheduleRunner_WithNoNextPeriod_KeepsTheOneItHas()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        await scheduleStore.UpsertAsync(CreateScopedSchedule("rolling", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)) with { RollForward = true });
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, new RecordingStatementFetchIngestionAuthority(_service));
        var settled = new DateTimeOffset(2026, 7, 5, 6, 0, 0, TimeSpan.Zero);

        await runner.RunDueSchedulesAsync(settled);
        await runner.RunDueSchedulesAsync(settled.AddHours(48));

        (await scheduleStore.ListAsync()).Single().PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
    }

    [Fact]
    public async Task ScheduleRunner_ReauthorizationFailure_BlocksProviderAccessAndIngestion()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var schedule = await scheduleStore.UpsertAsync(
            CreateScopedSchedule(
                "ownership-revoked",
                new DateOnly(2026, 6, 1),
                new DateOnly(2026, 6, 30)));
        var ingestion = new RecordingStatementFetchIngestionAuthority(
            _service,
            authorizationFailure: new InvalidOperationException("Statement account ownership was revoked."));
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion);
        var now = new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero);

        var result = await runner.RunScheduleAsync(schedule, now);

        result.Should().BeNull();
        ingestion.LastAuthorizationCommand.Should().NotBeNull();
        ingestion.LastAuthorizationCommand!.TenantId.Should().Be("tenant-scheduled");
        ingestion.LastAuthorizationCommand.CompanyId.Should().Be("company-scheduled");
        ingestion.LastAuthorizationCommand.FundAccountId.Should().Be("FUND-SCHED");
        ingestion.LastAuthorizationCommand.ExternalAccountId.Should().Be("EXT-001");
        ingestion.AuthorizationTenant.Should().Be("tenant-scheduled");
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull("failed reauthorization must release retained authority");
        ingestion.LastCommand.Should().BeNull(
            "a revoked account must never enter the statement ingestion workflow");
        _fetchingConnector.LastRequest.Should().BeNull(
            "tenant, company, fund-account, and external-account ownership must be reauthorized before provider access");
        (await scheduleStore.ListAsync())
            .Single()
            .LastRunStatus
            .Should()
            .Be("Failed: InvalidOperationException");
    }

    [Theory]
    [InlineData(null, "company-scheduled")]
    [InlineData(" ", "company-scheduled")]
    [InlineData("tenant-scheduled", null)]
    [InlineData("tenant-scheduled", " ")]
    public async Task ScheduleRunner_MissingRetainedAuthority_CannotBorrowAnAmbientWorkerTenant(
        string? tenantId, string? companyId)
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var schedule = await scheduleStore.UpsertAsync(CreateScopedSchedule(
            "missing-authority", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)));
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service);
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion);

        using (FundScopeTenantAuthority.Enter("tenant-scheduled", "unrelated enclosing worker"))
        {
            var result = await runner.RunScheduleAsync(schedule with { TenantId = tenantId, CompanyId = companyId },
                new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero));

            result.Should().BeNull();
            ingestion.LastAuthorizationCommand.Should().BeNull();
            ingestion.LastCommand.Should().BeNull();
            _fetchingConnector.LastRequest.Should().BeNull();
            FundScopeTenantAuthority.CurrentTenantId.Should().Be("tenant-scheduled");
        }
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull();
        (await scheduleStore.ListAsync()).Single().LastRunStatus.Should().Be("Failed: InvalidOperationException");
    }

    [Fact]
    public async Task ScheduleRunner_MismatchedReauthorizedScope_RefusesProviderAccessAndRestoresEnclosingAuthority()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var schedule = await scheduleStore.UpsertAsync(CreateScopedSchedule(
            "mismatched-authority", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)));
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service,
            authorizedScope: schedule.AccountingScope! with { FundProfileId = "foreign-fund" });
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion);

        using (FundScopeTenantAuthority.Enter("outer-tenant", "enclosing dispatcher"))
        {
            var result = await runner.RunScheduleAsync(schedule,
                new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero));

            result.Should().BeNull();
            ingestion.AuthorizationTenant.Should().Be("tenant-scheduled");
            ingestion.LastCommand.Should().BeNull();
            _fetchingConnector.LastRequest.Should().BeNull();
            FundScopeTenantAuthority.CurrentTenantId.Should().Be("outer-tenant");
        }
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull();
        (await scheduleStore.ListAsync()).Single().LastRunStatus.Should().Be("Failed: InvalidOperationException");
    }

    [Fact]
    public async Task ScheduleRunner_FailureLogDoesNotContainExternalAccountIdentifier()
    {
        const string sensitiveIban = "GB82WEST12345698765432";
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var schedule = await scheduleStore.UpsertAsync(
            CreateScopedSchedule(
                "sensitive-account-log",
                new DateOnly(2026, 6, 1),
                new DateOnly(2026, 6, 30)) with
            {
                ExternalAccountId = sensitiveIban
            });
        var ingestion = new RecordingStatementFetchIngestionAuthority(
            _service,
            authorizationFailure: new InvalidOperationException($"Account {sensitiveIban} is unavailable."));
        var logger = new RecordingLogger<StatementFetchScheduleRunner>();
        var runner = new StatementFetchScheduleRunner(scheduleStore, _service, ingestion, logger);

        var result = await runner.RunScheduleAsync(
            schedule,
            new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero));

        result.Should().BeNull();
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(sensitiveIban);
        (entry.Exception?.ToString() ?? string.Empty).Should().NotContain(sensitiveIban);
        entry.Exception.Should().BeNull(
            "provider exceptions may echo sensitive account identifiers and must not be attached to logs");
    }

    [Fact]
    public async Task ScheduleRunner_FetchFailure_IsRecordedNotThrown()
    {
        var scheduleStore = new FileStatementFetchScheduleStore(_root);
        var runner = new StatementFetchScheduleRunner(
            scheduleStore,
            _service,
            new RecordingStatementFetchIngestionAuthority(_service));
        var periodEnd = new DateOnly(2026, 7, 31);
        await scheduleStore.UpsertAsync(new StatementFetchSchedule(
            ScheduleId: "sched-bad",
            ConnectorId: CsvStatementConnector.ConnectorId,
            ExternalAccountId: "EXT-001",
            FundAccountId: "FUND-SCHED",
            SourceInstitution: "Fake Custodian",
            MappingProfileId: null,
            ToleranceProfileId: "statement-default",
            CadenceHours: 24,
            Enabled: true,
            TenantId: "tenant-scheduled",
            CompanyId: "company-scheduled",
            PeriodStart: new DateOnly(2026, 7, 1),
            PeriodEnd: periodEnd,
            AccountingScope: new StatementAccountingScope(
                "fund-profile-scheduled",
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                periodEnd)));
        var lastSuccessfulRun = new DateTimeOffset(2026, 7, 17, 6, 0, 0, TimeSpan.Zero);
        await scheduleStore.RecordRunAsync("sched-bad", (await scheduleStore.ListAsync()).Single().AccountingScope, lastSuccessfulRun, "Imported prior run");

        var ran = await runner.RunDueSchedulesAsync(lastSuccessfulRun.AddHours(25));

        ran.Should().Be(1);
        var updated = (await scheduleStore.ListAsync()).Single();
        var failedAt = lastSuccessfulRun.AddHours(25);
        updated.LastRunAtUtc.Should().Be(
            lastSuccessfulRun,
            "a failed fetch must not skip activity after the last successful fetch cursor");
        updated.LastAttemptAtUtc.Should().Be(
            failedAt,
            "failed attempts must advance a separate cadence watermark to avoid minute-by-minute retries");
        updated.LastRunStatus.Should().Be("Failed: NotSupportedException");
        (await runner.RunDueSchedulesAsync(failedAt.AddMinutes(1))).Should().Be(0);
        (await runner.RunDueSchedulesAsync(failedAt.AddHours(24))).Should().Be(1);
    }

    [Fact]
    public async Task SourceCoverageBackfill_ReplayUsesDuplicateControlAndChangedEnvelopeCannotDuplicateEvent()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = Guid.NewGuid().ToString("D") });
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service));
        _fetchingConnector.EventId = "provider-123";
        var first = (await runner.BackfillAsync(schedule, default)).Result;
        first.Should().NotBeNull();
        var replay = (await runner.BackfillAsync(schedule, default)).Result;
        replay!.Duplicate.Should().BeTrue();
        replay.RunId.Should().Be(first!.RunId);
        _fetchingConnector.Revised = true;
        var refused = await runner.BackfillAsync(schedule, default);
        refused.Result.Should().BeNull();
        refused.Refusal.Should().StartWith("The provider's statement was fetched, but its import did not finish.");
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task SourceCoverageBackfill_ExactReplayIgnoresUnrelatedRetainedImportsWithoutActivityIds()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var account = Guid.NewGuid().ToString("D");
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill-replay", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = account });
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service));
        _fetchingConnector.EventId = "provider-456";
        var first = (await runner.BackfillAsync(schedule, default)).Result;
        first.Should().NotBeNull();

        // A manual CSV for a disjoint period carries no provider activity identifiers.
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + "EXT-001,AAPL,5,100,-500,trade,2026-05-20,USD\n";
        await _service.CommitAsync(CommitRequest(new StatementSourceDocument("may.csv", Encoding.UTF8.GetBytes(csv)),
            fundAccountId: account, externalAccountId: "EXT-001") with
        {
            PeriodStart = new DateOnly(2026, 5, 1),
            PeriodEnd = new DateOnly(2026, 5, 31)
        });
        (await _workflow.ListImportsAsync()).Should().HaveCount(2);

        var replay = (await runner.BackfillAsync(schedule, default)).Result;
        replay.Should().NotBeNull("an exact replay resolves to the retained run before unrelated imports are inspected");
        replay!.Duplicate.Should().BeTrue();
        replay.RunId.Should().Be(first!.RunId);
        (await _workflow.ListImportsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task SourceCoverageBackfill_FirstDeliveryIgnoresDisjointRetainedImportsWithoutActivityIds()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var account = Guid.NewGuid().ToString("D");
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill-disjoint", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = account });
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service));

        // A manual CSV for an earlier, disjoint period carries no provider activity identifiers.
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + "EXT-001,AAPL,5,100,-500,trade,2026-05-20,USD\n";
        await _service.CommitAsync(CommitRequest(new StatementSourceDocument("may.csv", Encoding.UTF8.GetBytes(csv)),
            fundAccountId: account, externalAccountId: "EXT-001") with
        {
            PeriodStart = new DateOnly(2026, 5, 1),
            PeriodEnd = new DateOnly(2026, 5, 31)
        });

        _fetchingConnector.EventId = "provider-disjoint";
        var first = (await runner.BackfillAsync(schedule, default)).Result;

        first.Should().NotBeNull("a retained import outside the backfill window cannot hold the same activity");
        first!.Duplicate.Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task SourceCoverageBackfill_ReplayWithChangedProviderEnvelopeResolvesToRetainedRun()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill-envelope", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = Guid.NewGuid().ToString("D") });
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service));
        _fetchingConnector.EventId = "provider-789";
        _fetchingConnector.EnvelopeStamp = "2026-07-01T00:00:00Z";
        var first = (await runner.BackfillAsync(schedule, default)).Result;
        first.Should().NotBeNull();

        // A refetch of the same activity carries a new retrieval stamp, so the raw bytes differ.
        _fetchingConnector.EnvelopeStamp = "2026-07-02T00:00:00Z";
        var replay = (await runner.BackfillAsync(schedule, default)).Result;

        replay.Should().NotBeNull("a refetch of the same activity is a replay, not an overlapping delivery");
        replay!.Duplicate.Should().BeTrue();
        replay.RunId.Should().Be(first!.RunId);
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task SourceCoverageBackfill_AfterAnOutage_ComparesTheStoppedRun_WhenTheRefetchedEnvelopeChanged()
    {
        var outage = true;
        var (service, workflow) = ServiceWithSecurityMaster(() => outage);
        var store = new FileStatementFetchScheduleStore(_root);
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill-outage", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = Guid.NewGuid().ToString("D") });
        var runner = new StatementFetchScheduleRunner(store, service, new RecordingStatementFetchIngestionAuthority(service));
        _fetchingConnector.EventId = "provider-outage";
        _fetchingConnector.EnvelopeStamp = "2026-07-01T00:00:00Z";
        var refused = await runner.BackfillAsync(schedule, default);
        refused.Result.Should().BeNull("the Security Master is down");
        refused.Refusal.Should().Contain("Security Master could not be read").And.Contain("import it again");
        var stopped = (await workflow.ListImportsAsync()).Should().ContainSingle().Subject;

        _fetchingConnector.EnvelopeStamp = "2026-07-02T00:00:00Z";
        (await runner.BackfillAsync(schedule, default)).Result.Should().BeNull("the outage continues, and an uncompared run is not a duplicate");
        outage = false;
        var retried = (await runner.BackfillAsync(schedule, default)).Result;

        retried.Should().NotBeNull();
        retried!.RunId.Should().Be(stopped.ImportId);
        retried.Status.Should().Be("Imported");
        retried.BreakCount.Should().BeGreaterThan(0, "the statement was compared for the first time");
        Path.GetFullPath(Path.Combine(_root, retried.RetainedSourcePath)).Should().Be(Path.GetFullPath(stopped.SourcePath),
            "the evidence of this run is the delivery it was created from");
        (await workflow.GetAsync(stopped.ImportId))!.IsIncomplete.Should().BeFalse();
        (await workflow.ListImportsAsync()).Should().ContainSingle();
        (await runner.BackfillAsync(schedule, default)).Result!.Status.Should().Be("Duplicate");
    }

    [Fact]
    public async Task SourceCoverageBackfill_PrefersTheComparedRunOverAStoppedOneOfTheSameActivity()
    {
        var outage = true;
        var (service, workflow) = ServiceWithSecurityMaster(() => outage);
        var store = new FileStatementFetchScheduleStore(_root);
        var schedule = await store.UpsertAsync(CreateScopedSchedule("backfill-prefer", new(2026, 6, 1), new(2026, 6, 30))
            with
        { FundAccountId = Guid.NewGuid().ToString("D") });
        var runner = new StatementFetchScheduleRunner(store, service, new RecordingStatementFetchIngestionAuthority(service));
        _fetchingConnector.EventId = "provider-prefer";
        // An ordinary scheduled fetch is keyed by its raw bytes, so each envelope makes its own run.
        foreach (var stamp in new[] { "2026-07-01T00:00:00Z", "2026-07-02T00:00:00Z", "2026-07-03T00:00:00Z" })
        {
            outage = stamp != "2026-07-02T00:00:00Z";
            _fetchingConnector.EnvelopeStamp = stamp;
            await runner.RunScheduleAsync(schedule, DateTimeOffset.UtcNow);
        }
        var compared = new List<string>();
        foreach (var import in await workflow.ListImportsAsync())
            if (!await workflow.IsIncompleteAsync(import.ImportId))
                compared.Add(import.ImportId);
        compared.Should().ContainSingle();

        _fetchingConnector.EnvelopeStamp = "2026-07-04T00:00:00Z";
        var backfill = (await runner.BackfillAsync(schedule, default)).Result;

        backfill!.RunId.Should().Be(compared.Single());
        backfill.Status.Should().Be("Duplicate");
    }

    [Fact]
    public async Task CommitAsync_WaitsForConcurrentAccountLeaseInsteadOfFailing()
    {
        var account = Guid.NewGuid();
        var lockDirectory = Path.Combine(_root, "reconciliation", "statement-import-locks");
        Directory.CreateDirectory(lockDirectory);
        var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency\n"
            + "EXT-001,AAPL,5,100,-500,trade,2026-06-20,USD\n";

        Task<StatementImportCommitResultDto> commit;
        using (new FileStream(Path.Combine(lockDirectory, $"{account:N}.lock"), FileMode.OpenOrCreate,
                   FileAccess.ReadWrite, FileShare.None))
        {
            commit = _service.CommitAsync(CommitRequest(new StatementSourceDocument("june.csv", Encoding.UTF8.GetBytes(csv)),
                fundAccountId: account.ToString("D"), externalAccountId: "EXT-001"));
            await Task.Delay(200);
            commit.IsCompleted.Should().BeFalse("the import waits while another import holds the account lease");
        }

        var result = await commit.WaitAsync(TimeSpan.FromSeconds(20));
        result.Duplicate.Should().BeFalse();
        (await _workflow.ListImportsAsync()).Should().ContainSingle();
    }

    private static StatementFetchSchedule CreateScopedSchedule(
        string scheduleId,
        DateOnly periodStart,
        DateOnly periodEnd)
        => new(
            ScheduleId: scheduleId,
            ConnectorId: FakeFetchingConnector.FakeConnectorId,
            ExternalAccountId: "EXT-001",
            FundAccountId: "FUND-SCHED",
            SourceInstitution: "Fake Custodian",
            MappingProfileId: null,
            ToleranceProfileId: "statement-default",
            CadenceHours: 24,
            Enabled: true,
            SourceKind: "custodian",
            TenantId: "tenant-scheduled",
            CompanyId: "company-scheduled",
            PeriodStart: periodStart,
            PeriodEnd: periodEnd,
            AccountingScope: new StatementAccountingScope(
                "fund-profile-scheduled",
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                periodEnd));

    private sealed class RecordingStatementFetchIngestionAuthority(
        StatementImportService imports,
        Exception? authorizationFailure = null,
        StatementAccountingScope? authorizedScope = null)
        : IStatementFetchIngestionAuthority
    {
        public StatementFetchAuthorizationCommand? LastAuthorizationCommand { get; private set; }
        public StatementFetchIngestionCommand? LastCommand { get; private set; }
        public string? AuthorizationTenant { get; private set; }
        public StatementAccountingPeriod? NextPeriod { get; init; }

        /// <summary>The closed periods between the schedule's own and <see cref="NextPeriod"/>.</summary>
        public IReadOnlyList<DateOnly> ClosedPeriodEnds { get; init; } = [];

        public Task<StatementPeriodSearch> FindNextPeriodAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default)
            => Task.FromResult(new StatementPeriodSearch(NextPeriod, ClosedPeriodEnds, AmbiguousStart));

        /// <summary>The day more than one period starts on.</summary>
        public DateOnly? AmbiguousStart { get; init; }

        /// <summary>The period that refuses new statements because it is closed.</summary>
        public StatementAccountingScope? ClosedScope { get; init; }

        /// <summary>What the operator does while a fetch is in progress.</summary>
        public Func<Task>? DuringIngest { get; init; }

        public Task<bool> IsPeriodClosedAsync(StatementFetchAuthorizationCommand command, CancellationToken ct = default)
            => Task.FromResult(command.AccountingScope == ClosedScope);

        public string? IngestionTenant { get; private set; }

        public Task<StatementAccountingScope> AuthorizeAsync(
            StatementFetchAuthorizationCommand command,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            LastAuthorizationCommand = command;
            AuthorizationTenant = FundScopeTenantAuthority.CurrentTenantId;
            if (command.AccountingScope == ClosedScope)
                return Task.FromException<StatementAccountingScope>(new InvalidOperationException("The period is closed."));
            return authorizationFailure is null
                ? Task.FromResult(authorizedScope ?? command.AccountingScope)
                : Task.FromException<StatementAccountingScope>(authorizationFailure);
        }

        public async Task<StatementImportCommitResultDto> IngestAsync(
            StatementFetchIngestionCommand command,
            CancellationToken ct = default)
        {
            LastCommand = command;
            IngestionTenant = FundScopeTenantAuthority.CurrentTenantId;
            if (DuringIngest is not null)
                await DuringIngest();
            return await imports.CommitAsync(
                    new StatementImportCommitRequest(
                        command.Document,
                        command.ConnectorId,
                        command.SourceKind,
                        command.SourceInstitution,
                        command.FundAccountId,
                        command.ExternalAccountId,
                        command.PeriodStart,
                        command.PeriodEnd,
                        command.ToleranceProfileId,
                        command.ImportedBy)
                    {
                        AccountingScope = command.AccountingScope
                    },
                    ct)
                .ConfigureAwait(false);
        }
    }

    private sealed class FixedRecordConnector : IStatementConnector
    {
        private readonly IReadOnlyList<StatementCanonicalRecord> _records;

        public FixedRecordConnector(params StatementCanonicalRecord[] records)
        {
            _records = records;
        }

        public StatementConnectorDescriptor Descriptor { get; } = new(
            "fixed-record",
            "Fixed record connector",
            [".fixed"],
            SupportsFileImport: true,
            SupportsRemoteFetch: false,
            RequiresMappingProfile: false,
            DefaultProfileId: null);

        public bool CanHandle(StatementSourceDocument document) => true;

        public Task<StatementParseResult> ParseAsync(
            StatementSourceDocument document,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new StatementParseResult(
                Descriptor.ConnectorId,
                ProfileId: null,
                DetectedColumns: [],
                ColumnMappings: [],
                Records: _records,
                Issues: [],
                Fingerprint: new StatementFormatFingerprint(
                    new string('A', 64),
                    NormalizedColumns: [],
                    Delimiter: string.Empty)));
        }
    }

    /// <summary>A fetch-capable connector returning a canonical CSV document, for scheduler tests.</summary>
    private sealed class FakeFetchingConnector : IFetchingStatementConnector
    {
        public const string FakeConnectorId = "fake-fetch";
        private const string EnvelopePrefix = "#retrieved=";
        public string? EventId { get; set; }
        public bool Revised { get; set; }
        // Simulates a provider envelope field (such as a retrieval timestamp) that changes the raw
        // document on every fetch without changing the activity it carries.
        public string? EnvelopeStamp { get; set; }

        public StatementFetchRequest? LastRequest { get; private set; }
        public string? ReturnedAccountId { get; set; }

        public StatementConnectorDescriptor Descriptor { get; } = new(
            FakeConnectorId,
            "Fake fetching connector",
            [".fake"],
            SupportsFileImport: false,
            SupportsRemoteFetch: true,
            RequiresMappingProfile: false,
            DefaultProfileId: null);

        public bool CanHandle(StatementSourceDocument document)
            => Path.GetExtension(document.FileName) == ".fake";

        public Task<StatementSourceDocument> FetchAsync(StatementFetchRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            const string content =
                "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\n" +
                "EXT-001,AAPL,5,100,-500,trade,2026-06-20,,USD\n";
            var body = (Revised ? content.Replace("100", "101") : content)
                + (EnvelopeStamp is null ? string.Empty : $"{EnvelopePrefix}{EnvelopeStamp}\n");
            return Task.FromResult(new StatementSourceDocument("fetched.fake", Encoding.UTF8.GetBytes(body), ExternalAccountId: ReturnedAccountId));
        }

        public async Task<StatementParseResult> ParseAsync(StatementSourceDocument document, CancellationToken ct = default)
        {
            // Delegate to the CSV pipeline shape by parsing canonical CSV inline.
            var catalog = new StatementMappingProfileCatalog(new NullProfileStore());
            var text = Encoding.UTF8.GetString(document.Content.Span);
            if (text.Contains(EnvelopePrefix, StringComparison.Ordinal))
            {
                document = document with
                {
                    Content = Encoding.UTF8.GetBytes(text[..text.IndexOf(EnvelopePrefix, StringComparison.Ordinal)])
                };
            }

            var parsed = await new CsvStatementConnector(catalog).ParseAsync(document, ct).ConfigureAwait(false);
            return EventId == null ? parsed : parsed with
            {
                ConnectorId = FakeConnectorId,
                Records = parsed.Records.Select(r => r with { ExternalTransactionId = EventId }).ToArray(),
                ActivityCursors = [new(EventId, null, 1, 1, true)]
            };
        }

        private sealed class NullProfileStore : IStatementMappingProfileStore
        {
            public Task<IReadOnlyList<StatementMappingProfileDocument>> ListAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<StatementMappingProfileDocument>>([]);

            public Task<StatementMappingProfileDocument> UpsertAsync(StatementMappingProfileDocument document, CancellationToken ct = default)
                => Task.FromResult(document);

            public Task<bool> DeleteAsync(string profileId, CancellationToken ct = default)
                => Task.FromResult(false);
        }
    }

    private sealed class CallerBufferMutatingConnector(
        IStatementConnector inner,
        Action mutateCallerBuffer) : IStatementConnector
    {
        public StatementConnectorDescriptor Descriptor { get; } = inner.Descriptor with
        {
            ConnectorId = "caller-buffer-mutation-test",
            DisplayName = "Caller buffer mutation test"
        };

        public bool CanHandle(StatementSourceDocument document) => true;

        public Task<StatementParseResult> ParseAsync(
            StatementSourceDocument document,
            CancellationToken ct = default)
        {
            mutateCallerBuffer();
            return inner.ParseAsync(document, ct);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
