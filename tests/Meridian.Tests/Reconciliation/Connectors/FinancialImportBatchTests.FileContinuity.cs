using System.Text;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Archival;
using Meridian.Storage.Reconciliation;

namespace Meridian.Tests.Reconciliation.Connectors;

/// <summary>Single files have no batch controls. Their own stated balances must still roll forward.</summary>
public sealed partial class FinancialImportBatchTests
{
    private const string Bank = "0975312468";
    private static readonly string July = Guid.NewGuid().ToString("D");
    private readonly InMemoryStatementRunRecoveryRepository _completed = new();
    private readonly InMemoryStatementRunMatchArtifactStore _matched = new();

    private CloseReadinessScopeDto Scope(DateOnly day) => day.Month == 6 ? _subject.Scope : _subject.Scope with { PeriodId = July };

    private StatementContinuityCheck Continuity() => new(new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()),
        _matched, _completed, new StatementCanonicalEvidenceReader(_root), new FinancialImportReader(new FileFinancialImportStore(_root)));

    private async Task<(string? Status, string Message, int Unverified)> Check(DateOnly day, CloseReadinessScopeDto? scope = null)
    {
        var result = await Continuity().EvaluateAsync(scope ?? Scope(day), "alpha", "finance", default);
        return (result?.Status, result?.Message ?? "", result?.RecordIds.Count(r => r.StartsWith("unverified/", StringComparison.Ordinal)) ?? 0);
    }

    private static StatementSourceDocument Bai(DateOnly day, int opening, int closing, params int[] activity)
    {
        var rows = activity.Select((amount, i) => FormattableString.Invariant(
            $"16,{(amount < 0 ? 475 : 115)},{Math.Abs(amount) * 100},,REF{day:MMdd}{i},CUST{i},Movement/"));
        return new(FormattableString.Invariant($"bank-{day:MMdd}-{closing}.bai"), Encoding.UTF8.GetBytes(string.Join('\n', new[]
        {
            FormattableString.Invariant($"01,BANK,MERIDIAN,{day:yyMMdd},0800,1,,,2/"),
            FormattableString.Invariant($"02,MERIDIAN,BANK,1,{day:yyMMdd},,USD,2/"),
            FormattableString.Invariant($"03,{Bank},USD,010,{opening * 100},,,015,{closing * 100},,/")
        }.Concat(rows).Append("49,0,3/").Append("98,0,1,5/").Append("99,0,1,7/"))));
    }

    private static StatementSourceDocument Camt(DateOnly openingDate, DateOnly closingDate, int opening, int closing) =>
        new(FormattableString.Invariant($"bank-{closingDate:MMdd}.xml"), Encoding.UTF8.GetBytes(FormattableString.Invariant($"""
            <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.02"><BkToCstmrStmt><Stmt><Id>S{closingDate:MMdd}</Id>
            <Acct><Id><Othr><Id>{Bank}</Id></Othr></Id><Ccy>USD</Ccy></Acct>
            <Bal><Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp><Amt Ccy="USD">{opening}.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>{openingDate:yyyy-MM-dd}</Dt></Dt></Bal>
            <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy="USD">{closing}.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>{closingDate:yyyy-MM-dd}</Dt></Dt></Bal>
            <Ntry><Amt Ccy="USD">{closing - opening}.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts>BOOK</Sts><BookgDt><Dt>{closingDate:yyyy-MM-dd}</Dt></BookgDt><AcctSvcrRef>R{closingDate:MMdd}</AcctSvcrRef></Ntry>
            </Stmt></BkToCstmrStmt></Document>
            """)));

    /// <summary>The operator enters the whole month, as they can for a daily file.</summary>
    private Task<StatementImportCommitResultDto> Import(StatementSourceDocument document, DateOnly day, string account = Bank)
    {
        var writer = new AtomicFileWriterAdapter();
        var statements = new JsonCanonicalStatementStore(_root, writer);
        var runs = new StatementRunWorkflowService(statements, new JsonReconciliationCaseStore(_root, writer),
            new JsonReconciliationBreakStore(_root, writer), new CsvBrokerStatementService(statements),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()), recoveryRepository: _completed,
            matchArtifactStore: _matched, caseworkCommitStore: new FileStatementCaseworkCommitStore(_root, writer));
        var start = new DateOnly(day.Year, day.Month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var scope = Scope(day);
        return Connectors(runs: runs).CommitAsync(new(document with { ExternalAccountId = account }, null, "broker", _subject.Institution,
            scope.FundAccountId!.Value.ToString("D"), account, start, end, null, "operator")
        { AccountingScope = new(scope.FundProfileId!, scope.LedgerBookId!.Value, Guid.Parse(scope.PeriodId!), end) });
    }

    [Fact]
    public async Task FilesRollForwardAcrossWeekendsAndPeriodsAndAMissingDayBlocks()
    {
        (await Check(June(1))).Status.Should().BeNull();
        await Import(Bai(June(29), 100, 110, 10), June(29));
        var first = await Check(June(1));
        first.Should().Be(("Ready", "", 1), "nothing precedes the first statement");
        await Import(Bai(June(30), 110, 105, -5), June(30));
        var july = new DateOnly(2026, 7, 3);
        // Friday follows Tuesday. The statements for Wednesday and Thursday never arrived.
        await Import(Bai(july, 125, 130, 5), july);
        var gap = await Check(july);
        gap.Status.Should().Be("Blocked");
        gap.Message.Should().Contain("opens at USD 125").And.Contain("closed at 105").And.Contain("Import the missing");
        (await Check(June(1))).Status.Should().Be("Ready", "a later period cannot change this one");

        await Import(Bai(july.AddDays(-1), 105, 125, 20), july);
        (await Check(july)).Should().Be(("Ready", "", 0));
        // Monday continues from Friday.
        await Import(Bai(july.AddDays(3), 130, 131, 1), july);
        (await Check(july)).Should().Be(("Ready", "", 0));
    }

    [Fact]
    public async Task AFileThatDoesNotAddUpBlocksUntilACorrectedFileReplacesIt()
    {
        await Import(Bai(June(29), 100, 110, 4), June(29));
        var broken = await Check(June(1));
        broken.Status.Should().Be("Blocked");
        broken.Message.Should().Contain("does not add up in USD");
        await Import(Bai(June(29), 100, 110, 4, 6), June(29));
        (await Check(June(1))).Status.Should().Be("Ready");
        // A summary-only delivery states a change without the activity. It is not proof of a difference.
        await Import(Bai(June(30), 110, 140), June(30));
        (await Check(June(1))).Should().Be(("Ready", "", 2));
    }

    [Fact]
    public async Task FilesWithoutStatedBalancesAreReportedAndNeverBlock()
    {
        await Import(Csv("FUND-A,,0,0,-3,fee,2026-06-11,USD,FEE1"), June(1), "FUND-A");
        (await Check(June(1))).Should().Be(("Ready", "", 1));
        var scope = _subject.Scope;
        (await Check(June(1), scope with { FundAccountId = Guid.NewGuid() })).Status.Should().BeNull();
        (await Check(June(1), scope with { LedgerBookId = Guid.NewGuid() })).Status.Should().BeNull();
    }

    [Fact]
    public async Task CamtOpeningsDatedOnThePreviousDayStillMatchThatClose()
    {
        await Import(Camt(June(28), June(29), 100, 110), June(29));
        await Import(Camt(June(29), June(30), 110, 125), June(30));
        (await Check(June(1))).Should().Be(("Ready", "", 1));
        var july = new DateOnly(2026, 7, 1);
        await Import(Camt(June(30), july, 126, 130), july);
        (await Check(july)).Status.Should().Be("Blocked");
    }

    [Fact]
    public async Task AFileContinuesFromAnAcceptedBatchAndABatchReplacesFilesItCovers()
    {
        _authority.Ingestion = Commit;
        await Import(Bai(June(29), 100, 110, 4), June(29));
        (await Check(June(1))).Status.Should().Be("Blocked");
        var service = OpenBatch();
        var subject = _subject with { ExternalAccountId = Bank };
        var batch = await service.CreateAsync(subject, Guid.NewGuid(), null, "operator");
        var staged = await Stage(service, batch, Csv($"{Bank},,0,0,10,deposit,2026-06-29,USD,D1"));
        await Publish(await Validate(service, staged, [Cash(110m, 1)]));
        (await Check(June(1))).Status.Should().BeNull("the batch check owns this period now");

        var july = new DateOnly(2026, 7, 1);
        await Import(Bai(july, 111, 112, 1), july);
        var gap = await Check(july);
        gap.Status.Should().Be("Blocked");
        gap.Message.Should().Contain("the statement batch for 2026-06-01 to 2026-06-30 closed at 110");
        await Import(Bai(july, 110, 112, 2), july);
        (await Check(july)).Should().Be(("Ready", "", 0));
    }

    [Fact]
    public async Task AlteredSourceBytesAreNeverReadAsABalance()
    {
        await Import(Bai(June(29), 100, 110, 10), June(29));
        var source = Directory.GetFiles(_root, "bank-0629-110.bai", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(source, "\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => Check(June(1)));
        File.Delete(source);
        (await Check(June(1))).Should().Be(("Ready", "", 1));
    }
}
