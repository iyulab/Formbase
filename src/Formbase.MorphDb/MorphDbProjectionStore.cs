using Formbase.Core.Errors;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using System.Globalization;
using MorphDB.Client;
using MorphDB.Client.Models;
using FormbaseOperator = Formbase.Core.Query.FilterOperator;
using MorphOperator = MorphDB.Client.Models.FilterOperator;

namespace Formbase.MorphDb;

/// <summary>
/// <see cref="IProjectionStore"/> implemented over MorphDB's REST client. A thin translation layer:
/// formbase schema/rows/filters in, MorphDB API requests out, MorphDB records back. Holds no policy
/// of its own — the drop-and-rebuild orchestration lives in the core projector.
/// </summary>
public sealed class MorphDbProjectionStore : IProjectionStore
{
    private const int InsertChunkSize = 500;

    /// <summary>
    /// A chunk is closed before its rows' values pass this many bytes, so a request stays under MorphDB's
    /// body limit (30,000,000 bytes) whatever the rows hold — a count alone lets 500 rows of long text
    /// through as one body the server refuses. The sum is of the values as UTF-8, before JSON escapes and
    /// member names, which is why it is kept this far below the limit. A single row above it goes alone.
    /// </summary>
    private const int InsertChunkBytes = 4_000_000;

    /// <summary>How many keys, or documents, one replace request names to remove.</summary>
    private const int LookupChunkSize = 500;

    /// <summary>MorphDB returns at most this many rows per request, so a wider window takes several.</summary>
    private const int MaxPageSize = 1000;

    /// <summary>The metadata key a table's owner id is stored under.</summary>
    public const string OwnerKey = "formbase.owner";

    /// <summary>The metadata key the owner's readable description is stored under.</summary>
    public const string OwnerLabelKey = "formbase.owner-label";

    private readonly MorphDBClient _client;
    private readonly IProjectionTableOwnerSource? _owner;

    /// <summary>
    /// Creates a store over <paramref name="client"/>. With an <paramref name="owner"/>, every table the
    /// store creates carries the owner's mark, and a table carrying another owner's mark is refused
    /// rather than dropped (<see cref="ProjectionTableOwnedElsewhereException"/>). Without one, tables
    /// are unmarked and any table of the requested name is replaced — right only when nothing else
    /// writes into the MorphDB project.
    /// </summary>
    public MorphDbProjectionStore(MorphDBClient client, IProjectionTableOwnerSource? owner = null)
    {
        _client = client;
        _owner = owner;
    }

    // Every port call goes through one translation: a MorphDB project deleted after the host started
    // answers 404 PROJECT_NOT_FOUND to everything, which read as "no such table" (and a drop of an
    // absent table) until the create failed with an error naming neither.

    public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default) =>
        Translated(() => TableExistsCoreAsync(tableName, cancellationToken));

    public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default) =>
        Translated(async () => { await DropTableCoreAsync(tableName, cancellationToken).ConfigureAwait(false); return true; });

    public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
        TranslatedSchema(async () => { await CreateTableCoreAsync(schema, cancellationToken).ConfigureAwait(false); return true; });

    public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default) =>
        TranslatedSchema(async () => { await ShapeTableCoreAsync(schema, cancellationToken).ConfigureAwait(false); return true; });

    public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default) =>
        Translated(() => BulkInsertCoreAsync(tableName, rows, cancellationToken));

    public Task<int> ReplaceRowsAsync(
        string tableName,
        IReadOnlyCollection<RecordKey> removeKeys,
        IReadOnlyCollection<DocumentId> removeDocuments,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken cancellationToken = default) =>
        Translated(() => ReplaceRowsCoreAsync(tableName, removeKeys, removeDocuments, rows, cancellationToken));

    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default) =>
        Translated(() => QueryCoreAsync(tableName, spec, cancellationToken));

    public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default) =>
        Translated(() => AggregateCoreAsync(tableName, spec, cancellationToken));

    /// <summary>
    /// A query's conditions as MorphDB filters: each field filter as itself, and each child filter as an
    /// <c>exists</c> (a <see cref="ChildQuantifier.None"/> one as a <c>notexists</c>) — the child table's rows whose key column holds the row's join column, kept by the
    /// child condition — so the server answers it in the same statement as the rest.
    /// </summary>
    private static List<Filter> Filters(IReadOnlyList<FieldFilter>? filters, IReadOnlyList<ChildFilter>? children) =>
    [
        .. (filters ?? []).Select(f => new Filter(f.Column, ToMorph(f), f.Value)),
        .. (children ?? []).Select(child =>
        {
            var join = child.Join ?? throw new ArgumentException($"The child filter on '{child.Relation}' arrived without its join; the record query sets it.", nameof(children));
            List<Filter> where = child.Condition is { } condition ? [new Filter(condition.Column, ToMorph(condition), condition.Value)] : [];
            return new Filter(join.ParentColumn, child.Quantifier == ChildQuantifier.None ? MorphOperator.NotExists : MorphOperator.Exists,
                new RelatedRows(join.ChildTable, join.ChildKeyColumn, where));
        }),
    ];

    /// <summary>
    /// <see cref="Translated{T}"/> for the calls that build a table. A validation answer from MorphDB there
    /// (<c>400</c>: a reserved or invalid name, a name the table already carries) is about the definition
    /// this host sent, not about the store being down — it is said so, instead of surfacing as an outage.
    /// </summary>
    private static async Task<T> TranslatedSchema<T>(Func<Task<T>> call)
    {
        try
        {
            return await Translated(call).ConfigureAwait(false);
        }
        catch (MorphDBValidationException refused)
        {
            throw new ProjectionRefusedException(refused.Message, refused);
        }
    }

    private static async Task<T> Translated<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (MorphDBNotFoundException missing) when (IsMissingProject(missing))
        {
            throw new ProjectionStoreMissingException(
                "The MorphDB project this host projects into no longer exists (PROJECT_NOT_FOUND) — it was " +
                "deleted after the host started. Create a project, set Formbase:MorphDb:ProjectId to its id and " +
                "restart; the projections are rebuilt from the raw stream, which is unaffected.",
                missing);
        }
    }

    private static bool IsMissingProject(MorphDBNotFoundException exception) =>
        string.Equals(exception.ErrorCode, "PROJECT_NOT_FOUND", StringComparison.Ordinal);

    private async Task<bool> TableExistsCoreAsync(string tableName, CancellationToken cancellationToken = default)
        => await _client.Schema.GetTableAsync(tableName, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// Drops the table unless another owner built it. A table with no mark — built before marks
    /// existed, or by a store with no owner — is dropped as before; the rebuild that follows marks it.
    /// The check and the drop are two requests, so two owners racing for one unmarked table can still
    /// both pass it; the mark makes every later collision visible.
    /// </summary>
    private async Task DropTableCoreAsync(string tableName, CancellationToken cancellationToken = default)
    {
        if (_owner is not null)
        {
            var existing = await _client.Schema.GetTableAsync(tableName, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            await EnsureOwnedHereAsync(existing, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await _client.Schema.DropTableAsync(tableName, cancellationToken).ConfigureAwait(false);
        }
        catch (MorphDBNotFoundException missing) when (!IsMissingProject(missing))
        {
            // Already absent — drop is idempotent.
        }
    }

    /// <summary>Refuses a table another owner built; a table with no mark passes.</summary>
    private async Task EnsureOwnedHereAsync(TableInfo existing, CancellationToken cancellationToken)
    {
        if (_owner is null)
        {
            return;
        }

        var owner = await _owner.GetOwnerAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Metadata.TryGetValue(OwnerKey, out var holder)
            && !string.Equals(holder, owner.Id, StringComparison.Ordinal))
        {
            var holderLabel = existing.Metadata.TryGetValue(OwnerLabelKey, out var label) && label.Length > 0
                ? $"{label} (owner '{holder}')"
                : $"owner '{holder}'";
            throw new ProjectionTableOwnedElsewhereException(existing.Name, holderLabel, $"{owner.Label} (owner '{owner.Id}')");
        }
    }

    /// <summary>
    /// Reshapes the table in place and keeps its rows: its columns, declared indexes and declared relations
    /// are brought to the schema, but the table stays the same table — so what MorphDB binds to it (row-level
    /// security policies, webhooks, real-time subscriptions) survives the rebuild, and a reader goes on seeing
    /// the last projection's rows while the rebuild rewrites them. A column whose shape is unchanged is kept as
    /// it is, so a policy that names it keeps naming it; one where only whether it may be empty changed is
    /// altered in place, keeping its values; any other change drops it and adds it again, and if MorphDB will
    /// not drop it (a policy depends on it) the rebuild fails rather than leaving the table open.
    /// <para>
    /// A table that carries no owner mark — built before marks existed — is replaced as before: MorphDB
    /// cannot add the mark to a table in place, and the rebuild is what marks it.
    /// </para>
    /// </summary>
    private async Task ShapeTableCoreAsync(TableSchema schema, CancellationToken cancellationToken)
    {
        var existing = await _client.Schema.GetTableAsync(schema.TableName, cancellationToken).ConfigureAwait(false);
        if (existing is null || (_owner is not null && !existing.Metadata.ContainsKey(OwnerKey)))
        {
            await DropTableCoreAsync(schema.TableName, cancellationToken).ConfigureAwait(false);
            await CreateTableCoreAsync(schema, cancellationToken).ConfigureAwait(false);
            return;
        }

        await EnsureOwnedHereAsync(existing, cancellationToken).ConfigureAwait(false);

        // Relations this table declared (it is their parent) go first: a relation holds the column it names.
        var declared = (schema.Relations ?? []).Where(r => r.Kind == RelationKind.Child).ToList();
        foreach (var relation in existing.Relations.Where(r => r.TargetTableId == existing.Id))
        {
            await _client.Schema.DeleteRelationAsync(relation.Id, cancellationToken).ConfigureAwait(false);
        }

        foreach (var index in existing.Indexes.Where(i => i.Name.StartsWith(DeclaredIndexPrefix, StringComparison.Ordinal)))
        {
            await _client.Schema.DeleteIndexAsync(index.Id, cancellationToken).ConfigureAwait(false);
        }

        var wanted = ColumnsOf(schema).ToDictionary(c => c.Name, StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        // Computed columns first: a lookup reads through a column of this table that may itself be replaced.
        foreach (var column in existing.Columns.Where(IsProjected).OrderByDescending(c => c.IsDerived))
        {
            if (wanted.TryGetValue(column.Name, out var want) && SameShape(column, want))
            {
                kept.Add(column.Name);
                continue;
            }

            if (want is not null && SameValues(column, want))
            {
                // Only whether it may be empty changed: changed in place, so its values stay.
                // The change names the table's schema version, which each change before it in this pass moved on.
                var version = (await _client.Schema.GetTableAsync(schema.TableName, cancellationToken).ConfigureAwait(false))!.Version;
                await _client.Schema.AlterColumnAsync(schema.TableName, column.Name, new AlterColumnRequest { Nullable = want.Nullable, Version = version }, cancellationToken).ConfigureAwait(false);
                kept.Add(column.Name);
                continue;
            }

            await _client.Schema.DropColumnAsync(schema.TableName, column.Name, cancellationToken).ConfigureAwait(false);
        }

        // Stored columns before computed ones, which may read through them.
        foreach (var want in wanted.Values.Where(w => !kept.Contains(w.Name)).OrderBy(w => w.Lookup is not null))
        {
            await _client.Schema.AddColumnAsync(schema.TableName, new AddColumnRequest
            {
                Name = want.Name,
                Type = want.Type,
                Nullable = want.Nullable,
                Lookup = want.Lookup,
            }, cancellationToken).ConfigureAwait(false);
        }

        // A table built before the projection indexed its own columns gains them at its next rebuild.
        await CreateIdentityIndexesAsync(schema, existing.Indexes.Select(i => i.Name), cancellationToken).ConfigureAwait(false);
        await CreateDeclaredIndexesAsync(schema, cancellationToken).ConfigureAwait(false);
        foreach (var relation in declared)
        {
            await MaterializeRelationAsync(schema.TableName, relation, cancellationToken).ConfigureAwait(false);
        }
    }

    // MorphDB's own columns start with an underscore; every other column is the projection's.
    private static bool IsProjected(ColumnInfo column) => !column.Name.StartsWith('_');

    private static bool SameShape(ColumnInfo existing, CreateColumnRequest wanted) =>
        SameValues(existing, wanted) && existing.Nullable == wanted.Nullable;

    /// <summary>Whether the column holds the same values either way — all of its shape but whether it may be empty.</summary>
    private static bool SameValues(ColumnInfo existing, CreateColumnRequest wanted) =>
        string.Equals(existing.Type, wanted.Type, StringComparison.OrdinalIgnoreCase)
        && SameLookup(existing.Lookup, wanted.Lookup);

    private static bool SameLookup(LookupConfig? a, LookupConfig? b) =>
        (a, b) switch
        {
            (null, null) => true,
            (null, _) or (_, null) => false,
            _ => a.RelationColumn == b.RelationColumn
                && a.TargetTable == b.TargetTable
                && a.TargetColumn == b.TargetColumn
                && a.MatchColumn == b.MatchColumn
                && a.OrderBy == b.OrderBy
                && a.WhenTargetMissing == b.WhenTargetMissing,
        };

    private const string DeclaredIndexPrefix = "fb_dx_";

    /// <summary>
    /// The projection's own indexes, over the two columns a row is found by when its document is
    /// corrected or retired. Without them every such lookup reads the whole table.
    /// </summary>
    private static readonly (string Name, string Column)[] IdentityIndexes =
    [
        ("fb_ix_doc", ProjectionSystemColumns.DocumentId),
        ("fb_ix_key", ProjectionSystemColumns.RecordKey),
    ];

    private async Task CreateIdentityIndexesAsync(TableSchema schema, IEnumerable<string> existing, CancellationToken cancellationToken)
    {
        // Only over the columns the table has: a table created through this store by something other
        // than a projection carries whatever columns it was given.
        var tableName = schema.TableName;
        var columns = schema.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var have = existing.ToHashSet(StringComparer.Ordinal);
        foreach (var (name, column) in IdentityIndexes.Where(i => columns.Contains(i.Column) && !have.Contains(i.Name)))
        {
            await _client.Schema.CreateIndexAsync(
                tableName,
                new CreateIndexRequest { Name = name, Columns = [column] },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static IEnumerable<CreateColumnRequest> ColumnsOf(TableSchema schema) =>
        schema.Columns.SelectMany(c => c.Reference is { } reference
            ? [Column(c.Name, c.Type, c.Nullable, Lookup(reference, reference.ValueColumn)), .. SourceColumns(c.Name, reference)]
            : new[] { Column(c.Name, c.Type, c.Nullable, lookup: null) });

    private async Task CreateDeclaredIndexesAsync(TableSchema schema, CancellationToken cancellationToken)
    {
        // Declared indexes, numbered in declared order: MorphDB keys an index's physical name by its
        // table, so the number only has to be unique here.
        var indexes = schema.Indexes ?? [];
        for (var ordinal = 0; ordinal < indexes.Count; ordinal++)
        {
            await _client.Schema.CreateIndexAsync(
                schema.TableName,
                new CreateIndexRequest { Name = $"{DeclaredIndexPrefix}{ordinal}", Columns = [.. indexes[ordinal].Columns] },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CreateTableCoreAsync(TableSchema schema, CancellationToken cancellationToken = default)
    {
        // Only the generic column shape crosses into MorphDB — projected tables are generic by
        // design (FormType never reaches MorphDB). The declaration axes stay formbase-internal:
        // SourceKey is an extraction concern (the projected column is just Name), and Binding is
        // declaration semantics MorphDB has no notion of. A reference is the exception that proves it:
        // what crosses is not the binding but how to compute the column, as a lookup.
        var request = new CreateTableRequest
        {
            Name = schema.TableName,
            Columns = ColumnsOf(schema).ToList(),
            Metadata = _owner is null ? null : OwnerMark(await _owner.GetOwnerAsync(cancellationToken).ConfigureAwait(false)),
        };

        await _client.Schema.CreateTableAsync(request, cancellationToken).ConfigureAwait(false);

        await CreateIdentityIndexesAsync(schema, [], cancellationToken).ConfigureAwait(false);
        await CreateDeclaredIndexesAsync(schema, cancellationToken).ConfigureAwait(false);

        if (schema.Relations is { Count: > 0 })
        {
            foreach (var relation in schema.Relations)
            {
                await MaterializeRelationAsync(schema.TableName, relation, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static Dictionary<string, string> OwnerMark(ProjectionTableOwner owner) => new(StringComparer.Ordinal)
    {
        [OwnerKey] = owner.Id,
        [OwnerLabelKey] = owner.Label,
    };

    /// <summary>
    /// A reference computed by MorphDB when it is read: the target row whose matched column equals the
    /// via column's value — the lookup field, or the record identity every projected row carries — the
    /// latest accepted when several match, null when none does.
    /// <para>
    /// <c>whenTargetMissing: null</c> because the target is another projection with a life of its own:
    /// projections run in no particular order and each rebuild empties and reshapes its table, so the
    /// target may not exist yet, may be mid-rebuild, or may not yet carry the column a redeclaration
    /// names. Each of those reads as no match — and the result as stale, which the core decides from
    /// the target's projection state — rather than refusing this table or failing its reads.
    /// </para>
    /// </summary>
    private static LookupConfig Lookup(ReferenceDef reference, string targetColumn) => new()
    {
        RelationColumn = reference.ViaColumn,
        TargetTable = reference.TargetTable,
        TargetColumn = targetColumn,
        MatchColumn = reference.Lookup is TargetLookup.FieldLookup field ? field.Name : ProjectionSystemColumns.Record,
        // A section's rows share their parent's watermark; among them the first by position is read.
        // Only for a section: ordering by a column the target lacks reads as a target that cannot answer.
        OrderBy = reference.TargetIsSection
            ? $"{ProjectionSystemColumns.Watermark} desc, {ProjectionSystemColumns.Row} asc"
            : $"{ProjectionSystemColumns.Watermark} desc",
        WhenTargetMissing = "null",
    };

    private static CreateColumnRequest Column(string name, ColumnType type, bool nullable, LookupConfig? lookup) => new()
    {
        Name = name,
        Type = MorphDbTypeMap.ToMorphType(type),
        Nullable = nullable,
        Lookup = lookup,
    };

    /// <summary>
    /// Where a reference's value is read from, as two more lookups of the same target row — same
    /// match, same order, so the row whose value is read is the row whose document and key are — under
    /// the names a query asking for sources reads (<see cref="QuerySpec.ReferenceSources"/>). A lookup
    /// returns one column, so the record's two halves take one each.
    /// </summary>
    private static IEnumerable<CreateColumnRequest> SourceColumns(string column, ReferenceDef reference) =>
    [
        Column(ProjectionSystemColumns.SourceDocumentOf(column), ColumnType.Uuid, nullable: true, Lookup(reference, ProjectionSystemColumns.DocumentId)),
        Column(ProjectionSystemColumns.SourceKeyOf(column), ColumnType.Text, nullable: true, Lookup(reference, ProjectionSystemColumns.RecordKey)),
        .. reference.TargetIsSection
            ? new[] { Column(ProjectionSystemColumns.SourceRowOf(column), ColumnType.Integer, nullable: true, Lookup(reference, ProjectionSystemColumns.Row)) }
            : [],
    ];

    /// <summary>
    /// The columns a query that did not ask for sources reads: every column but the source lookups.
    /// MorphDB computes a lookup only where the statement uses it, and a read that names no columns
    /// uses them all — two correlated lookups per reference column on every row, for values the shaped
    /// row then drops. A table without source lookups is read whole (an empty list asks for every
    /// column), as is one that is not there, which the read itself then reports.
    /// </summary>
    private static List<string> WithoutSources(TableInfo? table)
    {
        var columns = table?.Columns ?? [];
        var sources = columns
            .Where(c => c.Lookup is not null)
            .SelectMany(c => new[] { ProjectionSystemColumns.SourceDocumentOf(c.Name), ProjectionSystemColumns.SourceKeyOf(c.Name), ProjectionSystemColumns.SourceRowOf(c.Name) })
            .ToHashSet(StringComparer.Ordinal);
        return columns.Any(c => sources.Contains(c.Name))
            ? columns.Select(c => c.Name).Where(name => !sources.Contains(name)).ToList()
            : [];
    }

    /// <summary>
    /// Whether each reference's target can answer, by reference column — what the lookups cannot say,
    /// since a lookup into a target that is missing, or lacks a column, reads null as a lookup that
    /// matched nothing does. Asked of the target's table as it stands when the query is read. A table
    /// built before it carried the source lookups has no entry: its sources are not known.
    /// </summary>
    private async Task<Dictionary<string, bool>> AnswersAsync(TableInfo? table, CancellationToken cancellationToken)
    {
        var columns = table?.Columns ?? [];
        var targets = new Dictionary<string, TableInfo?>(StringComparer.Ordinal);
        var answers = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var value in columns.Where(c => c.Lookup is not null))
        {
            if (!columns.Any(c => c.Name == ProjectionSystemColumns.SourceDocumentOf(value.Name)))
            {
                continue;
            }

            var lookup = value.Lookup!;
            if (!targets.TryGetValue(lookup.TargetTable, out var target))
            {
                target = await _client.Schema.GetTableAsync(lookup.TargetTable, cancellationToken).ConfigureAwait(false);
                targets[lookup.TargetTable] = target;
            }

            answers[value.Name] = target is not null
                && target.Columns.Any(c => c.Name == lookup.TargetColumn)
                && target.Columns.Any(c => c.Name == lookup.MatchColumn);
        }

        return answers;
    }

    /// <summary>
    /// The rows as MorphDB takes them: without the columns it computes. A projected row carries every
    /// declared column, a reference's empty, and MorphDB refuses a value for a column it computes.
    /// </summary>
    private async Task<List<IDictionary<string, object?>>> WritableAsync(
        string tableName, IEnumerable<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        var table = await _client.Schema.GetTableAsync(tableName, cancellationToken).ConfigureAwait(false);
        var computed = (table?.Columns ?? []).Where(c => c.IsDerived).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return rows
            .Select(r => (IDictionary<string, object?>)r
                .Where(field => !computed.Contains(field.Key))
                .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>
    /// Materializes one declared relation as a MorphDB virtual FK, always with
    /// <c>EnforceOnWrite: false</c> — the rebuild orchestration in the core projector gives
    /// no ordering guarantee between a form type's table and the tables its relations name, so a
    /// child can (and, on the first projection of either side, will) be written before its parent
    /// has been reloaded. Enforcing would reject data that is consistent at its source; this project
    /// analysis settled on non-enforcing metadata for exactly that reason. No
    /// physical constraint follows either, which is what keeps a later drop of either table free of
    /// MorphDB's <c>TABLE_HAS_DEPENDENTS</c> refusal.
    /// <para>
    /// Only <see cref="RelationKind.Child"/> is materialized. <see cref="RelationKind.Reference"/>'s
    /// key field names a column on *this* table, but nothing in the declaration vocabulary states
    /// which column on the target it is matched against — <see cref="RelationKind.Child"/> has a
    /// real answer (the same field name declared on both sides, the only reading consistent with how
    /// <see cref="Formbase.Core.Projection.HintSchemaProposer"/> resolves <c>FieldBinding.Reference</c>
    /// targets, and the one actual fixture — <c>EuMultiLotProcurementNoticeRegressionTests</c> —
    /// exercises) but Reference does not, so a source-side FK column still projects as a normal
    /// column and the relation stays undeclared to MorphDB rather than materialized on a guess.
    /// </para>
    /// <para>
    /// Whichever side of the relation is not the table just created may not exist yet — the first
    /// projection of a parent whose relation names a not-yet-projected child is expected, not an
    /// error. MorphDB answers that case as <c>400 TABLE_NOT_FOUND</c> (a validation response, not a
    /// 404 — the requested resource is the relation, not the table), which this catches by error
    /// code and skips: the relation reappears on this table's next rebuild, once the other side
    /// exists. Anything else — a real validation failure, a naming collision — propagates, the same
    /// as <see cref="Formbase.Core.Projection.ProjectionResult.UnresolvedReferences"/> reports an
    /// unresolved <c>FieldBinding.Reference</c> by name rather than swallowing it.
    /// </para>
    /// </summary>
    private async Task MaterializeRelationAsync(string tableName, RelationDef relation, CancellationToken cancellationToken)
    {
        if (relation.Kind != RelationKind.Child)
        {
            return;
        }

        var request = new CreateRelationRequest
        {
            Name = relation.Name,
            SourceTable = relation.TargetTable,
            SourceColumn = relation.KeyColumn,
            TargetTable = tableName,
            TargetColumn = relation.KeyColumn,
            EnforceOnWrite = false,
        };

        try
        {
            await _client.Schema.CreateRelationAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (MorphDBValidationException ex) when (ex.ErrorCode == "TABLE_NOT_FOUND")
        {
            // The child table this relation names has not been projected yet — its own projection
            // will materialize the same relation once this (parent) table exists, which it now does.
        }
    }

    private async Task<int> BulkInsertCoreAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
    {
        if (rows.Count == 0)
        {
            return 0;
        }

        // MorphDB inserts a chunk all or none, and refuses it with a 400 that names the refused row by its
        // position in the chunk ("[3].field"): that row is named here by its document and record key.
        var inserted = 0;
        foreach (var records in Chunks(await WritableAsync(tableName, rows, cancellationToken).ConfigureAwait(false)))
        {
            try
            {
                var response = await _client.Batch.InsertManyAsync(tableName, records, cancellationToken).ConfigureAwait(false);
                inserted += response.SuccessCount;
            }
            catch (MorphDBValidationException refused) when (RefusedRow(refused, records) is { } row)
            {
                row.TryGetValue(ProjectionSystemColumns.DocumentId, out var document);
                row.TryGetValue(ProjectionSystemColumns.RecordKey, out var record);
                throw new ProjectionRowRefusedException(document?.ToString(), record?.ToString(), tableName, refused.Message, refused);
            }
        }

        return inserted;
    }

    /// <summary>Rows in the order given, cut where a chunk would pass its row count or its byte budget.</summary>
    private static IEnumerable<List<IDictionary<string, object?>>> Chunks(IEnumerable<IDictionary<string, object?>> rows)
    {
        var chunk = new List<IDictionary<string, object?>>();
        var bytes = 0L;
        foreach (var row in rows)
        {
            var size = ValueBytes(row);
            if (chunk.Count > 0 && (chunk.Count == InsertChunkSize || bytes + size > InsertChunkBytes))
            {
                yield return chunk;
                chunk = [];
                bytes = 0;
            }

            chunk.Add(row);
            bytes += size;
        }

        if (chunk.Count > 0)
        {
            yield return chunk;
        }
    }

    private static long ValueBytes(IDictionary<string, object?> row)
    {
        var bytes = 0L;
        foreach (var value in row.Values)
        {
            bytes += value switch
            {
                string text => System.Text.Encoding.UTF8.GetByteCount(text),
                System.Text.Json.JsonElement json => System.Text.Encoding.UTF8.GetByteCount(json.GetRawText()),
                _ => 32,
            };
        }

        return bytes;
    }

    /// <summary>The row a refused chunk names by its position (<c>[3]</c> or <c>[3].field</c>), when it names one.</summary>
    private static IDictionary<string, object?>? RefusedRow(MorphDBValidationException refused, List<IDictionary<string, object?>> records)
    {
        foreach (var key in refused.Errors.Keys)
        {
            var end = key.IndexOf(']', StringComparison.Ordinal);
            if (key.StartsWith('[') && end > 1
                && (end == key.Length - 1 || key[end + 1] == '.')
                && int.TryParse(key.AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < records.Count)
            {
                return records[index];
            }
        }

        return null;
    }

    /// <summary>
    /// Each record's removal and its new rows travel in one replace request, which MorphDB applies in one
    /// transaction: a reader of the table sees a record as it was or as it is now, never gone in between.
    /// A record is its key when the call removes that key, else its document; a document the call removes
    /// rides with the record its new rows belong to, so a later request never removes rows an earlier one
    /// just wrote. Records are packed into requests under the same row and byte bounds as an insert, and
    /// a record whose rows alone pass them (a long repeated section) is split — its removal goes with the
    /// first part, so for that record alone a reader may see some of its new rows before the rest.
    /// </summary>
    private async Task<int> ReplaceRowsCoreAsync(
        string tableName,
        IReadOnlyCollection<RecordKey> removeKeys,
        IReadOnlyCollection<DocumentId> removeDocuments,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(removeKeys);
        ArgumentNullException.ThrowIfNull(removeDocuments);
        ArgumentNullException.ThrowIfNull(rows);

        var inserted = 0;
        foreach (var request in ReplaceRequests(removeKeys, removeDocuments, await WritableAsync(tableName, rows, cancellationToken).ConfigureAwait(false)))
        {
            List<IReadOnlyList<Filter>> remove = [];
            if (request.Keys.Count > 0)
            {
                remove.Add([new Filter { Column = ProjectionSystemColumns.RecordKey, Operator = MorphOperator.In, Value = request.Keys }]);
            }

            if (request.Documents.Count > 0)
            {
                remove.Add([new Filter { Column = ProjectionSystemColumns.DocumentId, Operator = MorphOperator.In, Value = request.Documents }]);
            }

            try
            {
                var result = await _client.Batch.ReplaceAsync(tableName, remove, request.Rows, cancellationToken).ConfigureAwait(false);
                inserted += result.Inserted;
            }
            catch (MorphDBValidationException refused) when (RefusedRow(refused, request.Rows) is { } row)
            {
                row.TryGetValue(ProjectionSystemColumns.DocumentId, out var document);
                row.TryGetValue(ProjectionSystemColumns.RecordKey, out var record);
                throw new ProjectionRowRefusedException(document?.ToString(), record?.ToString(), tableName, refused.Message, refused);
            }
        }

        return inserted;
    }

    /// <summary>What one replace request removes and inserts.</summary>
    private sealed record ReplaceRequest(List<string> Keys, List<string> Documents, List<IDictionary<string, object?>> Rows);

    /// <summary>The removals and rows of one record, kept together in one request.</summary>
    private sealed class ReplaceUnit
    {
        public string? Key { get; init; }

        public List<string> Documents { get; } = [];

        public List<IDictionary<string, object?>> Rows { get; } = [];
    }

    /// <summary>
    /// Groups the call into records (<see cref="ReplaceRowsCoreAsync"/>) and packs them into requests, in
    /// the order the rows came: no request names more than <see cref="LookupChunkSize"/> keys or documents,
    /// or more rows or bytes than an insert chunk.
    /// </summary>
    private static IEnumerable<ReplaceRequest> ReplaceRequests(
        IReadOnlyCollection<RecordKey> removeKeys,
        IReadOnlyCollection<DocumentId> removeDocuments,
        List<IDictionary<string, object?>> rows)
    {
        var keys = removeKeys.Select(k => k.Value).ToHashSet(StringComparer.Ordinal);
        var documents = removeDocuments.Select(d => d.Value.ToString("D")).ToHashSet(StringComparer.Ordinal);
        var units = new List<ReplaceUnit>();
        var byKey = new Dictionary<string, ReplaceUnit>(StringComparer.Ordinal);
        var byDocument = new Dictionary<string, ReplaceUnit>(StringComparer.Ordinal);

        ReplaceUnit UnitOf(string? key, string? document)
        {
            if (key is not null && keys.Contains(key))
            {
                if (!byKey.TryGetValue(key, out var keyed))
                {
                    keyed = new ReplaceUnit { Key = key };
                    byKey[key] = keyed;
                    units.Add(keyed);
                }

                if (document is not null)
                {
                    byDocument.TryAdd(document, keyed);
                }

                return keyed;
            }

            if (document is not null && byDocument.TryGetValue(document, out var known))
            {
                return known;
            }

            var unit = new ReplaceUnit();
            units.Add(unit);
            if (document is not null)
            {
                byDocument[document] = unit;
            }

            return unit;
        }

        foreach (var row in rows)
        {
            row.TryGetValue(ProjectionSystemColumns.RecordKey, out var key);
            row.TryGetValue(ProjectionSystemColumns.DocumentId, out var document);
            UnitOf(key?.ToString(), document?.ToString()).Rows.Add(row);
        }

        foreach (var key in keys)
        {
            UnitOf(key, null);
        }

        foreach (var document in documents)
        {
            if (!byDocument.TryGetValue(document, out var unit))
            {
                unit = new ReplaceUnit();
                units.Add(unit);
                byDocument[document] = unit;
            }

            unit.Documents.Add(document);
        }

        var request = new ReplaceRequest([], [], []);
        var bytes = 0L;
        foreach (var unit in units)
        {
            var size = unit.Rows.Sum(ValueBytes);
            var full = request.Keys.Count + (unit.Key is null ? 0 : 1) > LookupChunkSize
                || request.Documents.Count + unit.Documents.Count > LookupChunkSize
                || request.Rows.Count + unit.Rows.Count > InsertChunkSize
                || bytes + size > InsertChunkBytes;
            if (full && (request.Keys.Count > 0 || request.Documents.Count > 0 || request.Rows.Count > 0))
            {
                yield return request;
                request = new ReplaceRequest([], [], []);
                bytes = 0;
            }

            if (unit.Key is not null)
            {
                request.Keys.Add(unit.Key);
            }

            request.Documents.AddRange(unit.Documents);
            foreach (var row in unit.Rows)
            {
                // Only a record that alone passes the bounds gets here with a full request: the rest of it
                // goes on in the next, without removals, so they do not take back the part just written.
                var rowSize = ValueBytes(row);
                if (request.Rows.Count > 0 && (request.Rows.Count == InsertChunkSize || bytes + rowSize > InsertChunkBytes))
                {
                    yield return request;
                    request = new ReplaceRequest([], [], []);
                    bytes = 0;
                }

                request.Rows.Add(row);
                bytes += rowSize;
            }
        }

        if (request.Keys.Count > 0 || request.Documents.Count > 0 || request.Rows.Count > 0)
        {
            yield return request;
        }
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryCoreAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default)
    {
        // None means all (QuerySpec): the window is read page by page until the server says no rows follow.
        var limit = spec.Limit ?? int.MaxValue;
        var offset = spec.Offset ?? 0;

        if (limit <= 0)
        {
            return [];
        }

        var filters = Filters(spec.Filters, spec.Children);

        // Server-side ordering — the only way paging is deterministic (a client-side sort would order
        // an already-arbitrary page). Descending maps to ascending: false.
        var orderBy = spec.OrderBy is { Count: > 0 } specOrder
            ? specOrder.Select(k => new OrderBy(k.Column, ascending: !k.Descending)).ToList()
            : [];

        // One read of the table's shape serves both: which columns to ask for, and — when sources are
        // asked — whether each reference's target can answer.
        var table = await _client.Schema.GetTableAsync(tableName, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> select = spec.ReferenceSources ? [] : WithoutSources(table);
        var answers = spec.ReferenceSources
            ? await AnswersAsync(table, cancellationToken).ConfigureAwait(false)
            : null;

        // The window is read from where it starts: one request, unless it is wider than the most rows
        // MorphDB returns at once, in which case each further request starts where the last one ended.
        var window = new List<IReadOnlyDictionary<string, object?>>(Math.Min(limit, MaxPageSize));
        var position = offset;
        while (window.Count < limit)
        {
            var take = Math.Min(limit - window.Count, MaxPageSize);
            var request = new QueryRequest
            {
                Select = select,
                Filters = filters,
                OrderBy = orderBy,
                PageSize = take,
                Offset = position,
            };

            var paged = await _client.Data
                .QueryAsync(tableName, request, cancellationToken)
                .ConfigureAwait(false);

            window.AddRange(paged.Data.Select(record =>
            {
                var row = new Dictionary<string, object?>(record.Data, StringComparer.Ordinal);
                foreach (var (column, answer) in answers ?? [])
                {
                    row[ProjectionSystemColumns.SourceAnswersOf(column)] = answer;
                }

                return (IReadOnlyDictionary<string, object?>)row;
            }));

            // The server says whether rows follow, so a page that ends the table is the last request —
            // also when it is exactly full.
            if (!paged.Pagination.HasNext)
            {
                break;
            }

            position += take;
        }

        return window;
    }

    private async Task<IReadOnlyList<AggregateGroup>> AggregateCoreAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default)
    {
        var groupBy = spec.GroupBy ?? [];
        var measures = spec.Measures ?? [];
        // The records behind each group ride the same request as its count: two ARRAY_AGGs — the document
        // ids and the record keys — both in the order the documents were accepted and cut at the same
        // limit by the server. ARRAY_AGG keeps nulls, so a document that is a record of its own keeps its
        // place in the keys and the two arrays pair up index by index.
        // Each measure rides it too, as its value and COUNT(column) — the rows that had one.
        List<AggregationColumn> aggregations = [AggregationColumn.Count(CountAlias)];
        var section = false;
        if (spec.RecordsPerGroup is { } limit)
        {
            // A section's rows share their parent's document, key and watermark, so their positions ride
            // along too, and the position breaks the watermark's ties: every array then follows one total
            // order — the order the other stores give — and a limit that cuts among one parent's rows keeps
            // its first ones, not whichever the server reaches first.
            var table = await _client.Schema.GetTableAsync(tableName, cancellationToken).ConfigureAwait(false);
            section = table?.Columns.Any(c => c.Name == ProjectionSystemColumns.Row) == true;
            var order = section ? $"{ProjectionSystemColumns.Watermark}, {ProjectionSystemColumns.Row}" : ProjectionSystemColumns.Watermark;
            aggregations.Add(AggregationColumn.ArrayAgg(ProjectionSystemColumns.DocumentId, DocumentsAlias, limit, orderBy: order));
            aggregations.Add(AggregationColumn.ArrayAgg(ProjectionSystemColumns.RecordKey, KeysAlias, limit, orderBy: order));
            if (section)
            {
                aggregations.Add(AggregationColumn.ArrayAgg(ProjectionSystemColumns.Row, RowsAlias, limit, orderBy: order));
            }
        }

        for (var i = 0; i < measures.Count; i++)
        {
            var column = measures[i].Column;
            aggregations.Add(measures[i].Function switch
            {
                MeasureFunction.Sum => AggregationColumn.Sum(column, MeasureAlias(i)),
                MeasureFunction.Average => AggregationColumn.Avg(column, MeasureAlias(i)),
                MeasureFunction.Min => AggregationColumn.Min(column, MeasureAlias(i)),
                MeasureFunction.Max => AggregationColumn.Max(column, MeasureAlias(i)),
                MeasureFunction.CountDistinct => AggregationColumn.CountDistinct(column, MeasureAlias(i)),
                _ => throw new ArgumentOutOfRangeException(nameof(spec), measures[i].Function, "Unmapped measure function."),
            });
            aggregations.Add(AggregationColumn.Count(column, MeasureCountAlias(i)));
        }

        var request = new AggregationRequest
        {
            Aggregations = aggregations,
            GroupBy = groupBy,
            Filter = Filters(spec.Filters, spec.Children).Select(f => new AggregationFilter(f.Column, f.Operator, f.Value)).ToList(),
        };

        var response = await _client.Data.AggregateAsync(tableName, request, cancellationToken).ConfigureAwait(false);

        return response.Data
            .Select(row => new AggregateGroup(
                groupBy.ToDictionary(column => column, column => row.TryGetValue(column, out var value) ? value : null, StringComparer.Ordinal),
                Convert.ToInt64(row[CountAlias], CultureInfo.InvariantCulture),
                spec.RecordsPerGroup is null
                    ? null
                    : Records(
                        row.TryGetValue(DocumentsAlias, out var documents) ? documents : null,
                        row.TryGetValue(KeysAlias, out var keys) ? keys : null,
                        section ? (row.TryGetValue(RowsAlias, out var positions) ? positions : null) : null,
                        section),
                measures
                    .Select((measure, i) => new MeasureValue(
                        measure,
                        row.TryGetValue(MeasureAlias(i), out var value) ? value : null,
                        row.TryGetValue(MeasureCountAlias(i), out var count) && count is not null ? Convert.ToInt64(count, CultureInfo.InvariantCulture) : 0))
                    .ToList()))
            .ToList();
    }

    /// <summary>A measure's alias, by its place in the spec — prefixed like <see cref="CountAlias"/>, so no grouping column shares it.</summary>
    private static string MeasureAlias(int index) => "fb_measure_" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>The alias of how many rows a measure was computed from.</summary>
    private static string MeasureCountAlias(int index) => "fb_measure_count_" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>The document ids' alias; prefixed like <see cref="CountAlias"/> so no grouping column shares it.</summary>
    private const string DocumentsAlias = "fb_documents";

    /// <summary>The record keys' alias; prefixed like <see cref="CountAlias"/> so no grouping column shares it.</summary>
    private const string KeysAlias = "fb_record_keys";

    /// <summary>A section's row positions' alias; prefixed like <see cref="CountAlias"/> so no grouping column shares it.</summary>
    private const string RowsAlias = "fb_rows";

    /// <summary>
    /// Pairs the arrays index by index. Arrays of different lengths mean the server did not keep a null
    /// key in its place — pairing them anyway would name the wrong record for a document, so the answer
    /// is refused instead.
    /// <para>
    /// All three arrays follow the same total order (watermark, then a section row's position), so they
    /// pair up index by index and come in the order the other stores give.
    /// </para>
    /// </summary>
    private static List<RecordRef> Records(object? documents, object? keys, object? positions, bool section)
    {
        var ids = Elements(documents);
        var names = Elements(keys);
        var rows = section ? Elements(positions) : null;
        if (ids.Count != names.Count || (rows is not null && rows.Count != ids.Count))
        {
            throw new InvalidOperationException(
                $"MorphDB answered {ids.Count} documents, {names.Count} record keys and {rows?.Count.ToString(CultureInfo.InvariantCulture) ?? "no"} row positions for one group; " +
                "they are read in the same order and must pair up.");
        }

        return
        [
            .. ids.Select((id, i) => new RecordRef(
                DocumentId.From(id is Guid guid ? guid : Guid.Parse(Convert.ToString(id, CultureInfo.InvariantCulture)!)),
                names[i] is { } key ? RecordKey.Create(Convert.ToString(key, CultureInfo.InvariantCulture)!) : null,
                rows?[i] is { } position ? Convert.ToInt32(position, CultureInfo.InvariantCulture) : null)),
        ];
    }

    private static List<object?> Elements(object? array) =>
        array is System.Collections.IEnumerable values and not string ? values.Cast<object?>().ToList() : [];

    /// <summary>
    /// The alias the count comes back under. The projection's bookkeeping prefix keeps it clear of every
    /// declared column, which a grouping column in the same row could otherwise share a name with.
    /// </summary>
    private const string CountAlias = "fb_count";

    /// <summary>
    /// MorphDB's operator for a filter. Equality with null asks whether the column is empty, so it goes as
    /// <c>isnull</c>: sent as <c>eq</c>, the missing value would reach the server as an empty string and
    /// compare against that instead.
    /// </summary>
    private static MorphOperator ToMorph(FieldFilter filter) => filter switch
    {
        { Operator: FormbaseOperator.Equal, Value: null } => MorphOperator.IsNull,
        _ => ToMorph(filter.Operator),
    };

    /// <summary>Each formbase operator is one MorphDB answers natively — a translation, not a policy.</summary>
    private static MorphOperator ToMorph(FormbaseOperator op) => op switch
    {
        FormbaseOperator.Equal => MorphOperator.Equal,
        FormbaseOperator.IsNull => MorphOperator.IsNull,
        FormbaseOperator.IsNotNull => MorphOperator.IsNotNull,
        FormbaseOperator.GreaterThan => MorphOperator.GreaterThan,
        FormbaseOperator.GreaterThanOrEqual => MorphOperator.GreaterThanOrEqual,
        FormbaseOperator.LessThan => MorphOperator.LessThan,
        FormbaseOperator.LessThanOrEqual => MorphOperator.LessThanOrEqual,
        FormbaseOperator.Contains => MorphOperator.Contains,
        FormbaseOperator.StartsWith => MorphOperator.StartsWith,
        FormbaseOperator.In => MorphOperator.In,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "No MorphDB operator for this filter."),
    };
}
