using BenchmarkDotNet.Attributes;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;

namespace Meridian.Benchmarks;

/// <summary>
/// The bank activity read behind bank reconciliation, for an account that already retains
/// <see cref="Statements"/> statements of 100 lines. Needs a disposable database in
/// <c>MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING</c>; each run creates and drops its own schema.
/// </summary>
[MemoryDiagnoser]
public class BankStatementReadBenchmarks
{
    private BankStatementStorageWorkload _workload = null!;

    [Params(50, 250)]
    public int Statements;

    [GlobalSetup]
    public Task Setup()
    {
        _workload = BankStatementImportBenchmarks.CreateWorkload();
        return _workload.CreateAsync(Statements, 100);
    }

    [GlobalCleanup]
    public Task Cleanup() => _workload.DisposeAsync().AsTask();

    [Benchmark]
    public Task<StatementBankActivity> ReadBankActivity() => _workload.ReadLatestActivityAsync();

    [Benchmark]
    public Task<AccountReconciliationRunDto> ReconcileAccount() => _workload.ReconcileLatestAsync();

    [Benchmark]
    public Task<IReadOnlyList<BankAccountSnapshot>> FundBankView() => _workload.ReadFundBankViewAsync();

    [Benchmark]
    public Task<BankBalanceReviewDto> BalanceReview() => _workload.ReviewBalanceAsync();

    [Benchmark]
    public Task<BankBookingSelection> TransferTraceLines() => _workload.SelectBookedAsync();

    [Benchmark]
    public Task<IReadOnlyList<BankStatementLineDto>> CashFlowLines() => _workload.SelectValuedAsync();
}

/// <summary>Storing one new bank or custodian statement. Needs the same disposable database.</summary>
[MemoryDiagnoser]
public class BankStatementImportBenchmarks
{
    private BankStatementStorageWorkload _workload = null!;
    private (BankStatementBatchDto Batch, BankStatementLineDto[] Lines) _bank;
    private (CustodianStatementBatchDto Batch, CustodianPositionLineDto[] Lines) _custodian;
    private int _day;

    [Params(10, 1_000, 5_000)]
    public int Lines;

    internal static BankStatementStorageWorkload CreateWorkload() => new(
        Environment.GetEnvironmentVariable("MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING") is { Length: > 0 } connection
            ? connection
            : throw new InvalidOperationException("Set MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING to a disposable PostgreSQL database."));

    [GlobalSetup]
    public Task Setup()
    {
        _workload = CreateWorkload();
        return _workload.CreateAsync(1, 10);
    }

    [IterationSetup]
    public void NextStatements()
    {
        _bank = _workload.NextStatement(new DateOnly(2025, 1, 1).AddDays(_day++), Lines);
        _custodian = _workload.NextCustodianStatement(Lines);
    }

    [GlobalCleanup]
    public Task Cleanup() => _workload.DisposeAsync().AsTask();

    [Benchmark]
    public Task StoreBankStatement() => _workload.Store.InsertBankStatementBatchAsync(_bank.Batch, _bank.Lines);

    [Benchmark]
    public Task StoreCustodianStatement() => _workload.Store.InsertCustodianStatementBatchAsync(_custodian.Batch, _custodian.Lines);
}
