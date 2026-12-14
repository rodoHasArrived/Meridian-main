using Meridian.TestSupport;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

[AttributeUsage(AttributeTargets.Method)]
public sealed class SecurityMasterDatabaseFactAttribute : FactAttribute
{
    private const string DisableDockerVariable = "MERIDIAN_DISABLE_DOCKER_TESTS";
    private const string ConnectionStringVariable = "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING";

    public SecurityMasterDatabaseFactAttribute()
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable(DisableDockerVariable),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Security Master PostgreSQL tests are skipped because {DisableDockerVariable}=true. " +
                   "Set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING to an external Postgres instance, " +
                   "or ensure Docker is available and unset that variable.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(PostgresTestServer.ResolveExternalConnectionString(ConnectionStringVariable)))
        {
            return;
        }

        if (!DockerAvailability.IsDockerAvailable())
        {
            Skip = "Security Master PostgreSQL tests are skipped because Docker is unavailable. " +
                   $"Start Docker, set {ConnectionStringVariable} to an external Postgres instance, " +
                   $"or set {DisableDockerVariable}=true to suppress this suite explicitly.";
        }
    }
}
