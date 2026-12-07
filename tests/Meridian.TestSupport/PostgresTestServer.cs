using System.Collections.Concurrent;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Meridian.TestSupport;

/// <summary>
/// Resolves a PostgreSQL endpoint for integration tests, centralising the single
/// container-or-external-connection lifecycle that each Meridian test module previously
/// hand-rolled. When the configured environment variable supplies a connection string the
/// external database is used and container startup is short-circuited; otherwise a
/// disposable <c>postgres</c> Testcontainers container is started. Schemas allocated through
/// <see cref="CreateSchemaName"/> are owned by this server and dropped when an external
/// database is released.
/// </summary>
/// <remarks>
/// Migration setup remains the responsibility of the owning module. Test fixtures should
/// allocate schemas through <see cref="CreateSchemaName"/> so teardown is deterministic even
/// when migration or test setup fails before the module-specific cleanup path can run.
/// </remarks>
public sealed class PostgresTestServer : IAsyncDisposable
{
    /// <summary>Shared fixture endpoint that is never consumed by production host configuration.</summary>
    public const string TestConnectionStringEnvironmentVariable = "MERIDIAN_TEST_POSTGRES_CONNECTION_STRING";

    /// <summary>
    /// Opt-in that lets tests use an external PostgreSQL server that is not on a loopback address or
    /// Unix socket. Set it to <c>1</c> only for a disposable test server: fixtures create and drop
    /// schemas and databases on whatever endpoint they resolve.
    /// </summary>
    public const string AllowRemoteEnvironmentVariable = "MERIDIAN_TEST_POSTGRES_ALLOW_REMOTE";

    private readonly PostgreSqlContainer? _container;
    private readonly ConcurrentDictionary<string, byte> _ownedSchemas = new(StringComparer.Ordinal);

    private readonly string? _sourceConnectionString;

    private PostgresTestServer(string connectionString, PostgreSqlContainer? container,
        string? sourceConnectionString = null, string? cloneDatabase = null)
    {
        ConnectionString = connectionString;
        _container = container;
        _sourceConnectionString = sourceConnectionString;
        CloneDatabaseName = cloneDatabase;
    }

    /// <summary>
    /// The resolved connection string (external database or container). For a server created by
    /// <see cref="CreateFromTemplateAsync"/> that cloned its template, this points at the clone.
    /// </summary>
    public string ConnectionString { get; }

    /// <summary>
    /// The per-test database cloned from a <see cref="PostgresDatabaseTemplate"/>, or
    /// <see langword="null"/> when this server uses the per-schema path. The clone is dropped
    /// with everything in it during <see cref="DisposeAsync"/>.
    /// </summary>
    public string? CloneDatabaseName { get; }

    /// <summary>Whether <see cref="ConnectionString"/> points at a pre-migrated template clone.</summary>
    public bool ClonedFromTemplate => CloneDatabaseName is not null;

    /// <summary>
    /// <see langword="true"/> when an external connection string was supplied through the
    /// environment variable, so no container backs this server. Modules use this to decide
    /// whether run-scoped schemas must be dropped on teardown: external databases persist
    /// across runs, whereas containers are discarded whole.
    /// </summary>
    public bool UsesExternalConnection => _container is null;

    /// <summary>
    /// Allocates a unique schema name owned by this server. On an externally supplied database,
    /// every allocated schema is dropped with <c>CASCADE</c> during <see cref="DisposeAsync"/>.
    /// A container-backed server obtains the same isolation and releases the schemas when the
    /// disposable container is removed.
    /// </summary>
    public string CreateSchemaName(string prefix)
    {
        var schema = PostgresTestSchema.NewSchemaName(prefix);
        ValidateIdentifier(schema);
        _ownedSchemas.TryAdd(schema, 0);
        return schema;
    }

    /// <summary>Whether this test-server instance allocated and owns the given schema.</summary>
    public bool OwnsSchema(string schema)
        => !string.IsNullOrWhiteSpace(schema) && _ownedSchemas.ContainsKey(schema);

    /// <summary>
    /// Resolves an explicit domain endpoint first, then the shared test-only endpoint. Supplying
    /// a reader permits deterministic tests without changing process-wide environment variables.
    /// </summary>
    public static string? ResolveExternalConnectionString(string connectionStringEnvironmentVariable,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringEnvironmentVariable);
        var read = environmentReader ?? (name => Environment.GetEnvironmentVariable(name));
        var explicitConnection = read(connectionStringEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(explicitConnection))
            return explicitConnection;
        var sharedConnection = read(TestConnectionStringEnvironmentVariable);
        return string.IsNullOrWhiteSpace(sharedConnection) ? null : sharedConnection;
    }

    /// <summary>
    /// Refuses an external endpoint that is not plainly local. The domain variables tests read
    /// (for example <c>MERIDIAN_LEDGER_CONNECTION_STRING</c>) are the same ones the host uses, so a
    /// developer's real connection string in the shell would otherwise receive test schemas and
    /// template-database clones and drops. Loopback hosts and Unix sockets are accepted, as is any
    /// host when <see cref="AllowRemoteEnvironmentVariable"/> is <c>1</c> or <c>true</c>. The error
    /// names the variable, host and database but never the password or the full string.
    /// </summary>
    public static void EnsureIsolatedTestEndpoint(string connectionString, string sourceEnvironmentVariable,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var read = environmentReader ?? (name => Environment.GetEnvironmentVariable(name));
        var allow = read(AllowRemoteEnvironmentVariable)?.Trim();
        if (string.Equals(allow, "1", StringComparison.Ordinal) ||
            string.Equals(allow, "true", StringComparison.OrdinalIgnoreCase))
            return;

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException(
                $"The PostgreSQL test connection string in {sourceEnvironmentVariable} could not be parsed.");
        }

        var hosts = (builder.Host ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length > 0 && hosts.All(IsLocalHost))
            return;

        throw new InvalidOperationException(
            $"Refusing to run PostgreSQL integration tests against host '{builder.Host}' " +
            $"(database '{builder.Database}') from {sourceEnvironmentVariable}: test fixtures create and drop " +
            "schemas and databases there. Unset the variable to use a disposable Testcontainers server, point it " +
            $"at a local test server, or set {AllowRemoteEnvironmentVariable}=1 if the host is a disposable test instance.");
    }

    private static bool IsLocalHost(string host)
    {
        // Npgsql treats an absolute path (or a leading '@' abstract socket) as a Unix domain socket.
        if (host.StartsWith('/') || host.StartsWith('@'))
            return true;
        var name = host;
        if (name.StartsWith('['))
        {
            // [ipv6] or [ipv6]:port
            var close = name.IndexOf(']');
            name = close > 0 ? name[1..close] : name;
        }
        else if (name.Count(c => c == ':') == 1)
        {
            name = name[..name.IndexOf(':')]; // host:port
        }
        if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return System.Net.IPAddress.TryParse(name, out var address) && System.Net.IPAddress.IsLoopback(address);
    }

    private static string? ResolveGuardedExternalConnectionString(string connectionStringEnvironmentVariable)
    {
        var connectionString = ResolveExternalConnectionString(connectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;
        var source = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(connectionStringEnvironmentVariable))
            ? TestConnectionStringEnvironmentVariable
            : connectionStringEnvironmentVariable;
        EnsureIsolatedTestEndpoint(connectionString, source);
        return connectionString;
    }

    /// <summary>
    /// Creates a server from the connection string in
    /// <paramref name="connectionStringEnvironmentVariable"/> when that variable is set, falling
    /// back to <see cref="TestConnectionStringEnvironmentVariable"/>. Otherwise starts a Testcontainers PostgreSQL container using
    /// <paramref name="containerOptions"/> (or the defaults) and returns its connection string.
    /// </summary>
    public static async Task<PostgresTestServer> CreateAsync(
        string connectionStringEnvironmentVariable,
        PostgresTestContainerOptions? containerOptions = null,
        CancellationToken ct = default)
    {
        var externalConnectionString = ResolveGuardedExternalConnectionString(connectionStringEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(externalConnectionString))
        {
            return new PostgresTestServer(externalConnectionString, container: null);
        }

        var options = containerOptions ?? new PostgresTestContainerOptions();
        var container = new PostgreSqlBuilder(options.Image)
            .WithDatabase(options.Database)
            .WithUsername(options.Username)
            .WithPassword(options.Password)
            .Build();

        try
        {
            await container.StartAsync(ct).ConfigureAwait(false);
            return new PostgresTestServer(container.GetConnectionString(), container);
        }
        catch
        {
            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Like <see cref="CreateAsync"/>, but on an external server clones <paramref name="template"/>
    /// into a fresh database, so the template's schemas arrive already migrated. Falls back to the
    /// plain per-schema server when the server is container-backed (each test already has its own
    /// container), when <see cref="PostgresDatabaseTemplate.EnabledEnvironmentVariable"/> is
    /// <c>false</c>, or when the role may not create databases. Callers check
    /// <see cref="ClonedFromTemplate"/> to pick fixed template schemas or allocate their own.
    /// </summary>
    public static async Task<PostgresTestServer> CreateFromTemplateAsync(
        string connectionStringEnvironmentVariable,
        PostgresDatabaseTemplate template,
        PostgresTestContainerOptions? containerOptions = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        var externalConnectionString = ResolveGuardedExternalConnectionString(connectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(externalConnectionString) || PostgresDatabaseTemplate.IsDisabledByEnvironment())
            return await CreateAsync(connectionStringEnvironmentVariable, containerOptions, ct).ConfigureAwait(false);

        var clone = await template.TryCreateCloneAsync(externalConnectionString, ct).ConfigureAwait(false);
        return clone is null
            ? new PostgresTestServer(externalConnectionString, container: null)
            : new PostgresTestServer(PostgresDatabaseTemplate.WithDatabase(externalConnectionString, clone),
                container: null, externalConnectionString, clone);
    }

    /// <summary>
    /// Drops the template clone (and the schemas inside it) when there is one, drops owned schemas on
    /// an external database, then disposes the backing container when one
    /// was created. Schema removal is idempotent so fixture-specific reset paths may coexist while
    /// callers migrate to server-owned cleanup.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (CloneDatabaseName is not null)
        {
            // Owned schemas live inside the clone and go with it.
            _ownedSchemas.Clear();
            await PostgresDatabaseTemplate.DropDatabaseAsync(_sourceConnectionString!, CloneDatabaseName)
                .ConfigureAwait(false);
        }

        if (UsesExternalConnection && !_ownedSchemas.IsEmpty)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);

            foreach (var schema in _ownedSchemas.Keys.Order(StringComparer.Ordinal))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            _ownedSchemas.Clear();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void ValidateIdentifier(string identifier)
    {
        if (identifier.Length == 0 ||
            !identifier.All(static c =>
                char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
        {
            throw new ArgumentException(
                $"Unsafe schema identifier: '{identifier}'",
                nameof(identifier));
        }
    }
}
