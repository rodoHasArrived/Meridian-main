using Meridian.TestSupport;
using Xunit;

namespace Meridian.Tests.Storage;

[AttributeUsage(AttributeTargets.Method)]
public sealed class LedgerDatabaseFactAttribute : FactAttribute
{
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";
    private const string ConnectionStringVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";

    public LedgerDatabaseFactAttribute()
    {
        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
        {
            return;
        }

        if (string.Equals(
                Environment.GetEnvironmentVariable(DisableDockerVariable),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Ledger PostgreSQL tests are skipped because {DisableDockerVariable}=true. " +
                   $"Set {ConnectionStringVariable} to an external Postgres instance, " +
                   "or ensure Docker is available and unset that variable.";
            return;
        }

        if (!DockerAvailability.IsDockerAvailable())
        {
            Skip = "Ledger PostgreSQL tests are skipped because Docker is unavailable. " +
                   $"Start Docker, set {ConnectionStringVariable} to an external Postgres instance, " +
                   $"or set {DisableDockerVariable}=true to suppress this suite explicitly.";
        }
    }
}
