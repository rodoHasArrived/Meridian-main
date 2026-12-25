using System.Text;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;
using Npgsql;

namespace Meridian.Benchmarks;

/// <summary>
/// One synthetic bank account in its own schema of a disposable database, filled through the store's
/// own statement publication. Amounts and identities come from a seed, so two builds store the same rows.
/// </summary>
internal sealed class BankStatementStorageWorkload : IAsyncDisposable
{
    private const string Tenant = "benchmark-tenant";
    private static readonly DateOnly FirstDate = new(2020, 1, 1);
    private static readonly Guid FundId = new("5b1a6f0e-0000-4000-8000-000000000001");

    private readonly FundAccountStoreOptions _options;
    private readonly Random _random = new(20261224);
    private StatementAccountScope _scope = null!;
    private StatementPublicationRun _latest = null!;
    private int _statements;

    public BankStatementStorageWorkload(string connectionString)
    {
        _options = new FundAccountStoreOptions
        {
            ConnectionString = connectionString,
            Schema = $"bench_fund_accounts_{Guid.NewGuid():N}"
        };
        Store = new PostgresFundAccountStore(_options);
    }

    public PostgresFundAccountStore Store { get; }

    public string Schema => _options.Schema;

    public async Task CreateAsync(int statements, int linesPerStatement)
    {
        await new FundAccountMigrationRunner(_options).EnsureMigratedAsync();
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var account = new AccountSummaryDto(NextId(), AccountTypeDto.Bank, NextId(), FundId, null, null,
            "BENCH-BANK", "Synthetic bank account", "USD", "Synthetic Bank", true,
            new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero), null, null, null, null, null);
        await Store.UpsertAccountAsync(account);
        _scope = StatementAccountScope.From(account, Tenant, "benchmark-company");
        for (var i = 0; i < statements; i++)
            await PublishNextStatementAsync(linesPerStatement);
        await ExecuteAsync("analyze");
    }

    /// <summary>Stages and publishes the next day's statement, as an accepted file import does.</summary>
    public async Task PublishNextStatementAsync(int lineCount)
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var date = FirstDate.AddDays(_statements++);
        var bytes = Encoding.UTF8.GetBytes($"synthetic statement {date:yyyy-MM-dd}");
        var digest = Sha256Digest.Compute(bytes);
        var (batch, lines) = NextStatement(date, lineCount);
        var plan = new StatementPublicationPlan(_scope, batch.BankName, batch.BatchId, date, 1, "benchmark", "bank", 1,
            digest, digest, digest, null, null, new FinancialImportCounts(lineCount, lineCount),
            lines.Select((line, i) => new StatementPublicationRow(i + 1, StatementSourceOutcome.Movement, digest, line, line.Reference)).ToArray(),
            lines.Where(l => l.Amount > 0).Sum(l => l.Amount), -lines.Where(l => l.Amount < 0).Sum(l => l.Amount),
            lines[^1].ClosingBalance);
        var staged = await Store.StageStatementAsync(plan, bytes, "Upload", "benchmark", CancellationToken.None);
        _latest = await Store.PublishStatementAsync(_scope, staged.RunId, staged.Version, "benchmark", null, CancellationToken.None);
        if (_latest.Status != StatementPublicationStatus.Published)
            throw new InvalidOperationException($"The synthetic statement was not published: {_latest.Status}.");
    }

    /// <summary>The read behind bank reconciliation: every close of the account, then one statement's lines.</summary>
    public async Task<StatementBankActivity> ReadLatestActivityAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var date = _latest.StatementDate;
        var activity = await Store.ReadBankActivityAsync(_scope, _latest.SourceDigest, date, date, _latest.ReceiptId, CancellationToken.None);
        return activity is { Current: true } ? activity : throw new InvalidOperationException("The latest statement must be current.");
    }

    /// <summary>The account reconciliation run a broker sync or an operator starts for the latest statement date.</summary>
    public async Task<AccountReconciliationRunDto> ReconcileLatestAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var run = await new PostgresFundAccountService(Store).ReconcileAccountAsync(
            new ReconcileAccountRequest(_scope.AccountId, _latest.StatementDate, "benchmark"));
        return run.TotalChecks > 0 ? run : throw new InvalidOperationException("The latest closing balance must be checked.");
    }

    /// <summary>The fund's bank view: latest close, latest movement and how many lines are retained.</summary>
    public async Task<IReadOnlyList<BankAccountSnapshot>> ReadFundBankViewAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var view = await FundOperationsWorkspaceReadService.ReadFundBankSnapshotsAsync(new PostgresFundAccountService(Store), FundId);
        return view is [{ CurrentBalance: not null }] ? view : throw new InvalidOperationException("The view must show one closing balance.");
    }

    /// <summary>The balance review of one account, two statements before the newest, as its endpoint builds it.</summary>
    public async Task<BankBalanceReviewDto> ReviewBalanceAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var service = new PostgresFundAccountService(Store);
        var account = await service.GetAccountAsync(_scope.AccountId) ?? throw new InvalidOperationException("The account is missing.");
        var date = _latest.StatementDate.AddDays(-2);
        var evidence = await service.GetBankStatementEvidenceAsync(_scope.AccountId,
            new BankStatementEvidenceScope.Review(null, date, account.BaseCurrency));
        return BankBalanceEvidence.Build(account, null, evidence.Lines, date);
    }

    /// <summary>The bank side of a transfer trace over the last 35 days.</summary>
    public async Task<BankBookingSelection> SelectBookedAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var (from, through) = (_latest.StatementDate.AddDays(-35), _latest.StatementDate);
        var evidence = await new PostgresFundAccountService(Store).GetBankStatementEvidenceAsync(_scope.AccountId,
            new BankStatementEvidenceScope.Booked(from, through));
        return BankStatementClosingBalanceAuthority.SelectBookedLines(evidence.Lines, from, through, out _)
            ?? throw new InvalidOperationException("The statements must not conflict.");
    }

    /// <summary>The bank side of a cash-flow view over the last 30 days.</summary>
    public async Task<IReadOnlyList<BankStatementLineDto>> SelectValuedAsync()
    {
        using var tenant = FundScopeTenantAuthority.Enter(Tenant, "benchmark");
        var (from, through) = (_latest.StatementDate.AddDays(-30), _latest.StatementDate);
        var evidence = await new PostgresFundAccountService(Store).GetBankStatementEvidenceAsync(_scope.AccountId,
            new BankStatementEvidenceScope.Valued(from, through, through));
        return BankStatementClosingBalanceAuthority.SelectAuthoritativeLines(evidence.Lines, "USD", from, through)
            ?? throw new InvalidOperationException("The statements must not conflict.");
    }

    public (BankStatementBatchDto Batch, BankStatementLineDto[] Lines) NextStatement(DateOnly date, int lineCount)
    {
        var batch = new BankStatementBatchDto(NextId(), _scope.AccountId, date, "Synthetic Bank", lineCount,
            DateTimeOffset.UnixEpoch, "benchmark", 1, false);
        var balance = 1_000_000m;
        var lines = new BankStatementLineDto[lineCount];
        for (var i = 0; i < lineCount; i++)
        {
            var amount = _random.Next(-5_000_000, 5_000_000) / 100m + 0.01m;
            balance += amount;
            lines[i] = new BankStatementLineDto(NextId(), batch.BatchId, batch.AccountId, date, date, amount, "USD",
                "transaction", $"Synthetic movement {i}", $"REF-{date:yyyyMMdd}-{i}", balance, i + 1, 1, date, false);
        }
        return (batch, lines);
    }

    public (CustodianStatementBatchDto Batch, CustodianPositionLineDto[] Lines) NextCustodianStatement(int lineCount)
    {
        var date = FirstDate;
        var batch = new CustodianStatementBatchDto(NextId(), _scope.AccountId, date, "Synthetic Custodian", "csv",
            lineCount, DateTimeOffset.UnixEpoch, "benchmark");
        var lines = Enumerable.Range(0, lineCount).Select(i => new CustodianPositionLineDto(NextId(), batch.BatchId,
            batch.AccountId, date, $"SYN{i:000000}", "Ticker", _random.Next(1, 1_000_000) / 10m,
            _random.Next(1, 100_000_000) / 100m, "USD", $"Synthetic security {i}", "Equity", false,
            i % 5 == 0 ? null : _random.Next(1, 100_000_000) / 100m)).ToArray();
        return (batch, lines);
    }

    private Guid NextId()
    {
        Span<byte> bytes = stackalloc byte[16];
        _random.NextBytes(bytes);
        return new Guid(bytes);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await ExecuteAsync($"drop schema if exists \"{Schema}\" cascade");
}
