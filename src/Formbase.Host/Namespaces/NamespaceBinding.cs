using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Host.Composition;
using Formbase.MorphDb;
using Npgsql;

namespace Formbase.Host.Namespaces;

/// <summary>
/// The durable store's own record of which namespace it holds, and the check that this host serves
/// that one.
/// <para>
/// A namespace name is host configuration; the data it names lives in a PostgreSQL schema. Without a
/// record in the schema itself, two hosts configured with different names over the same schema both
/// start, both pass the namespace selector, and serve each other's documents under their own names —
/// the exact outcome the selector's 404 exists to prevent, happening one layer below it. So the
/// schema remembers the name it was first used under, and a host serving another name is refused.
/// </para>
/// <para>
/// A schema that holds no record yet — created before this check existed, or brand new — is claimed
/// by the first host to verify it. Nothing changes for a deployment that runs one namespace per
/// schema; a deployment already running two names over one schema is the one this refuses, because
/// its data is already being mixed.
/// </para>
/// <para>
/// The check is made at startup and again, until it succeeds, ahead of every request and readiness
/// probe: a host whose database was down when it started would otherwise be first to write once the
/// database came back, having verified nothing. Once it succeeds it is not repeated: the row is
/// written once and nothing in the host rewrites it.
/// </para>
/// </summary>
internal sealed partial class NamespaceBinding : IProjectionTableOwnerSource, IDisposable
{
    private static readonly FormTypeRef Probe = FormTypeRef.Create("formbase-namespace-probe");

    private readonly NpgsqlDataSource _dataSource;
    private readonly IProjectionState _state;
    private readonly string _schema;
    private readonly string _name;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<NamespaceBinding> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _bound;
    private Guid _storeId;
    private volatile NamespaceBindingConflictException? _conflict;

    public NamespaceBinding(
        NpgsqlDataSource dataSource,
        IProjectionState state,
        StoreProfileSelection profile,
        NamespaceSelector selector,
        IHostApplicationLifetime lifetime,
        ILogger<NamespaceBinding> logger)
    {
        _dataSource = dataSource;
        _state = state;
        _lifetime = lifetime;
        _logger = logger;
        _schema = profile.Location?.Schema
            ?? throw new InvalidOperationException("A namespace binding needs a durable store location.");
        _name = selector.Name;
    }

    /// <summary>
    /// Returns once the schema is known to hold this host's namespace, claiming it if it holds none.
    /// Throws <see cref="NamespaceBindingConflictException"/> when it holds another — and keeps
    /// throwing it without asking again, since a conflict does not resolve itself.
    /// </summary>
    public async ValueTask EnsureAsync(CancellationToken cancellationToken)
    {
        if (_bound)
        {
            return;
        }

        if (_conflict is { } known)
        {
            throw known;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_bound)
            {
                return;
            }

            if (_conflict is { } found)
            {
                throw found;
            }

            // The schema is created by the stores' own bootstrap, under the lock every store in it
            // shares. Creating it here too, under a different lock, is the concurrent CREATE SCHEMA
            // the bootstrap exists to serialize — so a harmless read makes the stores create it
            // first, and this only ever adds a table to a schema that exists.
            await _state.GetAsync(Probe, cancellationToken).ConfigureAwait(false);

            var (holder, storeId) = await ClaimAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(holder, _name, StringComparison.Ordinal))
            {
                _conflict = new NamespaceBindingConflictException(_schema, holder, _name);
                LogConflict(_logger, _schema, holder, _name);

                // Found after startup — the database was down when the host started. The host stops
                // rather than keep answering 503 forever: the same configuration refused at startup
                // would never have run, and a stopped process is what an orchestrator shows.
                if (_lifetime.ApplicationStarted.IsCancellationRequested)
                {
                    _lifetime.StopApplication();
                }

                throw _conflict;
            }

            // A run this host's predecessor was killed in the middle of could mark nothing itself: the
            // table it was changing may be short of the rows it had removed, under a stamp that still
            // passes it as the last projection. It left word before it touched the table, and here —
            // once a process, ahead of every request and so ahead of any run of this host's own — the
            // word is read and those projections are marked unverified, to be refused until a run
            // rebuilds them. Another host starting over the same schema while a run is alive marks that
            // run's table too; the run's next write is then refused and the table rebuilt, which costs
            // a rebuild and never passes a short table as whole.
            var interrupted = await _state.MarkInterruptedUnverifiedAsync(cancellationToken).ConfigureAwait(false);
            if (interrupted.Count > 0)
            {
                LogInterrupted(_logger, interrupted.Count, string.Join(", ", interrupted.Select(type => type.Value)));
            }

            _storeId = storeId;
            _bound = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The identity of the raw stream this schema holds, as an owner of projected tables: generated
    /// once with the binding row and never rewritten, so it tells two schemas apart even when they are
    /// configured under the same namespace name. Waits for the binding, as every store use does.
    /// </summary>
    public async ValueTask<ProjectionTableOwner> GetOwnerAsync(CancellationToken cancellationToken)
    {
        await EnsureAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectionTableOwner(
            _storeId.ToString("D"),
            $"the Formbase namespace '{_name}' in PostgreSQL schema '{_schema}'");
    }

    /// <summary>
    /// Records this host's namespace if the schema holds none, and returns whichever one it holds with
    /// the schema's store id. Serialized per schema, so two hosts claiming a fresh schema at once agree
    /// on one winner. A binding row written before the store id existed gains one here, once.
    /// </summary>
    private async Task<(string Namespace, Guid StoreId)> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtext('formbase:namespace-binding'), hashtext(@schema))",
            connection,
            transaction))
        {
            lockCommand.Parameters.AddWithValue("schema", _schema);
            await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        // One row, enforced by the key: a schema holds one namespace or none.
        await using (var claim = new NpgsqlCommand(
            $"""
            CREATE TABLE IF NOT EXISTS "{_schema}".namespace_binding (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                namespace text NOT NULL,
                bound_at timestamptz NOT NULL DEFAULT now(),
                store_id uuid NOT NULL DEFAULT gen_random_uuid()
            );
            ALTER TABLE "{_schema}".namespace_binding
                ADD COLUMN IF NOT EXISTS store_id uuid NOT NULL DEFAULT gen_random_uuid();
            INSERT INTO "{_schema}".namespace_binding (namespace) VALUES (@name) ON CONFLICT DO NOTHING;
            """,
            connection,
            transaction))
        {
            claim.Parameters.AddWithValue("name", _name);
            await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string holder;
        Guid storeId;
        await using (var read = new NpgsqlCommand(
            $"""SELECT namespace, store_id FROM "{_schema}".namespace_binding""", connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            holder = reader.GetString(0);
            storeId = reader.GetGuid(1);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (holder, storeId);
    }

    /// <summary>
    /// Whether this host found its schema holding another namespace. The entry point reads it once
    /// the host has stopped: a conflict found after startup stops the host from here, and the
    /// process must not then end as if it had shut down cleanly.
    /// </summary>
    public bool Conflicted => _conflict is not null;

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "The PostgreSQL schema '{Schema}' holds the namespace '{Holder}', and this host serves '{Requested}'.")]
    private static partial void LogConflict(ILogger logger, string schema, string holder, string requested);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Count} projection(s) were being changed when the host last stopped and are marked unverified until their next run rebuilds them: {FormTypes}.")]
    private static partial void LogInterrupted(ILogger logger, int count, string formTypes);
}

/// <summary>
/// The schema a durable host was composed with holds another namespace's data. A configuration
/// error, not an outage: nothing but a change of <c>Formbase:Schema</c> or <c>Formbase:Namespace</c>
/// resolves it.
/// </summary>
internal sealed class NamespaceBindingConflictException(string schema, string holder, string requested)
    : HostConfigurationException(
        $"The PostgreSQL schema '{schema}' holds the namespace '{holder}', and this host serves '{requested}'. " +
        "Each namespace needs its own schema (and its own MorphDB project): set Formbase:Schema, " +
        $"or serve '{holder}' from this host.")
{
    public string Schema { get; } = schema;

    public string Holder { get; } = holder;
}
