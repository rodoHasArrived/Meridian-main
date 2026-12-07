using Meridian.TestSupport;

namespace Meridian.Tests.TestSupport;

public sealed class PostgresTestConnectionResolverTests
{
    private const string Domain = "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING";

    [Fact]
    public void ExplicitDomainEndpointWinsWithoutReadingSharedFallback()
    {
        var reads = new List<string>();
        var values = new Dictionary<string, string?>
        {
            [Domain] = "Host=domain-fixture;Database=domain",
            [PostgresTestServer.TestConnectionStringEnvironmentVariable] = "Host=shared-fixture;Database=shared"
        };

        var result = PostgresTestServer.ResolveExternalConnectionString(Domain, name =>
        {
            reads.Add(name);
            return values.GetValueOrDefault(name);
        });

        Assert.Equal(values[Domain], result);
        Assert.Equal([Domain], reads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void MissingOrBlankDomainEndpointUsesTestOnlyFallback(string? domainValue)
    {
        var values = new Dictionary<string, string?>
        {
            [Domain] = domainValue,
            [PostgresTestServer.TestConnectionStringEnvironmentVariable] = "Host=shared-fixture;Database=shared"
        };

        var result = PostgresTestServer.ResolveExternalConnectionString(Domain, values.GetValueOrDefault);

        Assert.Equal(values[PostgresTestServer.TestConnectionStringEnvironmentVariable], result);
        Assert.Equal(domainValue, values[Domain]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void NoUsableExternalEndpointLeavesContainerFallbackAvailable(string? aliasValue)
    {
        var values = new Dictionary<string, string?>
        {
            [PostgresTestServer.TestConnectionStringEnvironmentVariable] = aliasValue
        };

        Assert.Null(PostgresTestServer.ResolveExternalConnectionString(Domain, values.GetValueOrDefault));
        Assert.False(values.ContainsKey(Domain));
    }

    [Theory]
    [InlineData("Host=localhost;Port=5432;Database=meridian;Username=postgres;Password=meridian-certification")]
    [InlineData("Host=127.0.0.1;Database=t")]
    [InlineData("Host=127.0.0.2:5433;Database=t")]
    [InlineData("Host=::1;Database=t")]
    [InlineData("Host=[::1]:5432;Database=t")]
    [InlineData("Host=/var/run/postgresql;Database=t")]
    [InlineData("Host=localhost,127.0.0.1;Database=t")]
    public void LoopbackAndUnixSocketEndpointsAreAccepted(string connectionString)
    {
        PostgresTestServer.EnsureIsolatedTestEndpoint(connectionString, Domain, _ => null);
    }

    [Theory]
    [InlineData("Host=prod-ledger.internal;Database=meridian;Username=svc;Password=SuperSecret-123")]
    [InlineData("Host=10.0.0.12;Database=meridian;Password=SuperSecret-123")]
    [InlineData("Host=localhost,prod-ledger.internal;Database=meridian;Password=SuperSecret-123")]
    [InlineData("Host=localhost.evil.example;Database=meridian;Password=SuperSecret-123")]
    [InlineData("Database=meridian;Password=SuperSecret-123")]
    public void RemoteOrUnstatedHostsAreRefusedWithoutDisclosingThePassword(string connectionString)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => PostgresTestServer.EnsureIsolatedTestEndpoint(connectionString, Domain, _ => null));

        Assert.Contains(Domain, error.Message);
        Assert.Contains(PostgresTestServer.AllowRemoteEnvironmentVariable, error.Message);
        Assert.DoesNotContain("SuperSecret-123", error.Message);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData(" TRUE ")]
    public void ExplicitOptInAllowsARemoteDisposableServer(string optIn)
    {
        var values = new Dictionary<string, string?> { [PostgresTestServer.AllowRemoteEnvironmentVariable] = optIn };

        PostgresTestServer.EnsureIsolatedTestEndpoint(
            "Host=test-db.internal;Database=t", Domain, values.GetValueOrDefault);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("yes")]
    [InlineData("")]
    public void OtherOptInValuesDoNotAllowARemoteServer(string optIn)
    {
        var values = new Dictionary<string, string?> { [PostgresTestServer.AllowRemoteEnvironmentVariable] = optIn };

        Assert.Throws<InvalidOperationException>(() => PostgresTestServer.EnsureIsolatedTestEndpoint(
            "Host=test-db.internal;Database=t", Domain, values.GetValueOrDefault));
    }

    [Fact]
    public void UnparseableConnectionStringIsRefusedWithoutEchoingIt()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PostgresTestServer.EnsureIsolatedTestEndpoint(
            "Host=localhost;NotAKeyword=SuperSecret-123", Domain, _ => null));

        Assert.DoesNotContain("SuperSecret-123", error.Message);
    }
}
