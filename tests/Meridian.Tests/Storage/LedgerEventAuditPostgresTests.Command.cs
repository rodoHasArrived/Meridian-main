using FluentAssertions;

namespace Meridian.Tests.Storage;

public sealed partial class LedgerEventAuditPostgresTests
{
    [LedgerDatabaseFact]
    public async Task AuditCommand_PassesARealChainAndFailsOnceAnEventIsAltered()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        await using var database = await LedgerPostgresTestDatabase.CreateAsync(ct);
        var (book, period) = await CreatePeriodAsync(database, ct);
        await GovernedStore(database).AppendAsync(Write(book, period, "posting-controller"), ct);
        using var output = new StringWriter();

        (await LedgerAuditCli.VerifyAsync(() => GovernedStore(database), output, ct)).Should().Be(LedgerAuditCli.Verified);

        await SqlScalarAsync(database, """
            alter table {schema}.ledger_event_audit_events disable trigger all;
            update {schema}.ledger_event_audit_events set actor = 'someone-else' where chain_sequence = 2;
            """, ct);
        (await LedgerAuditCli.VerifyAsync(() => GovernedStore(database), output, ct)).Should().Be(LedgerAuditCli.Broken);
        output.ToString().Should().Contain("\"status\":\"verified\",\"detail\":null,\"chainedEvents\":2").And.Contain("Ledger audit event 2 has been mutated");
    }
}
