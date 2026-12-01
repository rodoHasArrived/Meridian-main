using Meridian.TestSupport;

namespace Meridian.Rehearsal.Tests.Hosting;

/// <summary>
/// Runs against an external PostgreSQL when one is configured, else a Testcontainers instance,
/// and skips with a reason when neither is available. Same rule as the ledger database tests.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RehearsalDatabaseTheoryAttribute : TheoryAttribute
{
    public const string ConnectionStringVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";

    public RehearsalDatabaseTheoryAttribute()
    {
        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
            return;

        if (string.Equals(Environment.GetEnvironmentVariable(DisableDockerVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Acceptance rehearsals are skipped because {DisableDockerVariable}=true. Set {ConnectionStringVariable} "
                   + "to an external PostgreSQL instance, or make Docker available and unset that variable.";
            return;
        }

        if (!OperatingSystem.IsWindows() && !File.Exists("/var/run/docker.sock"))
        {
            Skip = $"Acceptance rehearsals are skipped because Docker is unavailable. Start Docker or set {ConnectionStringVariable} "
                   + "to an external PostgreSQL instance.";
        }
    }
}
