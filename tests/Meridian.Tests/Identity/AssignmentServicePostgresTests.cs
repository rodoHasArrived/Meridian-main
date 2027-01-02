using FluentAssertions;
using Meridian.Identity;
using Meridian.Tests.Storage;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.Identity;

[Collection("IdentityEnvironment")]
public sealed class AssignmentServicePostgresTests
{
    private const string Provisioned = "Meridian.Identity.UseProvisionedAssignmentService";

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ProvisionedStartup_RequiresCurrentChecksumsPoliciesAndWriteAccess_WithoutOwnerRights()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await using var server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING", ct: ct);
        var schema = server.CreateSchemaName("directory");
        var service = $"assignment_service_{Guid.NewGuid():N}";
        var secret = Guid.NewGuid().ToString("N");
        var owner = new PostgresScopedAccessAssignmentStore(new ScopedAccessStoreOptions
        {
            Schema = schema,
            ConnectionString = server.ConnectionString
        });
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(ct);
        async Task ExecuteAsync(string sql, CancellationToken token)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(token);
        }

        AppContext.TryGetSwitch(Provisioned, out var wasEnabled);
        try
        {
            AppContext.SetSwitch(Provisioned, false);
            await owner.EnsureMigratedAsync(ct);
            await owner.EnsureMigratedAsync(ct);
            await ExecuteAsync($"""
                create role {service} login password '{secret}';
                grant usage on schema "{schema}" to {service};
                grant execute on function "{schema}".require_assignment_service() to {service};
                grant select (filename, checksum) on "{schema}".identity_access_schema_migrations to {service};
                grant select, insert, update on "{schema}".user_access_assignment to {service};
                insert into "{schema}".assignment_service_logins
                    select oid, rolname from pg_roles where rolname = '{service}';
                """, ct);

            var address = new NpgsqlConnectionStringBuilder(server.ConnectionString)
            {
                Username = service,
                Password = secret,
                Pooling = false
            };
            var runtime = new PostgresScopedAccessAssignmentStore(new ScopedAccessStoreOptions
            {
                Schema = schema,
                ConnectionString = address.ConnectionString
            });
            AppContext.SetSwitch(Provisioned, true);
            Func<Task> start = () => runtime.EnsureMigratedAsync(ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*row policies*");
            await ExecuteAsync($"""select "{schema}".activate_assignment_service_isolation()""", ct);
            await runtime.EnsureMigratedAsync(ct);
            (await runtime.InspectMigrationsAsync(ct)).IsCurrent.Should().BeTrue();
            (await runtime.ListAsync(ct)).Should().BeEmpty();

            await ExecuteAsync($"""
                alter policy assignment_directory_service on "{schema}".user_access_assignment to current_user;
                """, ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*row policies*");
            await ExecuteAsync($"""
                alter policy assignment_directory_service on "{schema}".user_access_assignment to public;
                create policy drift on "{schema}".user_access_assignment as restrictive using (false);
                """, ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*row policies*");
            await ExecuteAsync($"""drop policy drift on "{schema}".user_access_assignment""", ct);
            await runtime.EnsureMigratedAsync(ct);

            Func<Task> privilegedStart = () => owner.EnsureMigratedAsync(ct);
            await privilegedStart.Should().ThrowAsync<InvalidOperationException>().WithMessage("*row policies*");
            await ExecuteAsync($"""revoke update on "{schema}".user_access_assignment from {service}""", ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*privileges*");

            await ExecuteAsync($"""
                grant update on "{schema}".user_access_assignment to {service};
                update "{schema}".identity_access_schema_migrations set checksum = null
                    where filename = '001_user_access_assignment.sql';
                """, ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*checksum*");
            await ExecuteAsync($"""
                update "{schema}".identity_access_schema_migrations set checksum = repeat('0', 64)
                    where filename = '001_user_access_assignment.sql';
                """, ct);
            await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*checksum*");
            var changed = await runtime.InspectMigrationsAsync(ct);
            changed.ChangedScripts.Should().Equal("001_user_access_assignment.sql");
            changed.ChangedScriptsBlockStartup.Should().BeTrue();

            AppContext.SetSwitch(Provisioned, false);
            await privilegedStart.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*001_user_access_assignment.sql*has changed*new migration*");
            var after = await owner.InspectMigrationsAsync(ct);
            after.IsCurrent.Should().BeFalse();
            after.ChangedScripts.Should().Equal(changed.ChangedScripts);
            await using var receipt = new NpgsqlCommand($"""
                select checksum from "{schema}".identity_access_schema_migrations
                where filename = '001_user_access_assignment.sql'
                """, connection);
            (await receipt.ExecuteScalarAsync(ct)).Should().Be(new string('0', 64));
        }
        finally
        {
            AppContext.SetSwitch(Provisioned, wasEnabled);
            await ExecuteAsync($"""
                drop schema if exists "{schema}" cascade;
                drop role if exists {service};
                """, CancellationToken.None);
        }
    }
}
