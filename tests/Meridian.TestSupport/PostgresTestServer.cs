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
        var externalConnectionString = ResolveExternalConnectionString(connectionStringEnvironmentVariable);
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
        var externalConnectionString = ResolveExternalConnectionString(connectionStringEnvironmentVariable);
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
