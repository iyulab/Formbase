using Npgsql;
using Testcontainers.PostgreSql;

namespace Formbase.Core.Tests.Live.Postgres;

/// <summary>
/// Spins up a plain PostgreSQL once for all raw-store live tests and exposes a shared data source. Each
/// test isolates itself in a fresh schema (see the contract subclass), so one container serves them all.
/// Requires Docker (category: Live).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer _postgres = null!;

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    /// <summary>
    /// Builds a data source with its own connection pool, independent of <see cref="DataSource"/>. Stores
    /// built over separate pools share no in-process state, which is how a multi-process cold start is
    /// approximated in a single test host. The caller disposes what it creates.
    /// </summary>
    public NpgsqlDataSource CreateIndependentDataSource() => NpgsqlDataSource.Create(ConnectionString);

    /// <summary>
    /// The container's connection string. Exposed for callers that configure something else to
    /// connect — a host reading it from configuration cannot be handed a data source.
    /// </summary>
    public string ConnectionString => _postgres.GetConnectionString();

    /// <summary>
    /// The image the raw-store suite runs against: the oldest PostgreSQL the README supports, unless
    /// <c>FORMBASE_TEST_POSTGRES_IMAGE</c> names another — CI runs the suite again on the newest major,
    /// so both ends of the supported range are tested.
    /// </summary>
    public static string Image { get; } =
        Environment.GetEnvironmentVariable("FORMBASE_TEST_POSTGRES_IMAGE") is { Length: > 0 } image
            ? image
            : "postgres:15-alpine";

    public async ValueTask InitializeAsync()
    {
        // The cluster lives in memory: nothing in it outlasts the run, and a container host's full disk does not fail it. Under a
        // directory of its own, since where the image keeps its data moves between major versions.
        _postgres = new PostgreSqlBuilder(Image).WithEnvironment("PGDATA", "/pgdata/data").WithTmpfsMount("/pgdata").Build();
        await _postgres.StartAsync();
        DataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync();
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }
}

/// <summary>Shares one PostgreSQL container across all raw-store live test classes.</summary>
[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-live";
}
