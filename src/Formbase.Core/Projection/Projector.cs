using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.Projection;

/// <summary>
/// Projects a form type's raw documents into a queryable table. Because the raw store is the source of
/// truth, a shape change needs no diffing of rows — the table is reshaped and every record rewritten from
/// raw, record by record, so it is never seen empty. When the
/// shape has not changed since the last projection and its table and recorded skips can be trusted,
/// the run instead brings the table forward from the last projection's watermark (see
/// <see cref="ProjectionMode"/>), with the same result a rebuild would have. Either way the run is
/// bounded to the raw head captured at its start, so the recorded projected watermark exactly matches
/// the rows projected (documents appended mid-run are left for the next projection). Documents sharing a
/// record key are folded first (<see cref="RecordFold"/>): each record is one row, its latest document,
/// and a retired record is no row.
/// </summary>
/// <remarks>
/// Why bringing forward equals rebuilding: watermarks are unique, increase strictly, and are assigned in
/// commit order, so the documents after the recorded watermark up to the head are exactly the new ones.
/// Each of them has a higher watermark than anything already projected, so a record key that appears
/// among them is won — by the fold's own rule, the latest document — by one of them: removing whatever
/// the key's earlier documents left (row and skips) and adding what the new winner yields is what the
/// fold over everything would give. Keys that do not appear, and documents without a key, are untouched
/// by the fold too. Skips stay in the fold's order: the withdrawn ones leave, and the new ones, all
/// later than every survivor, are appended after them.
/// </remarks>
public sealed class Projector : IProjector
{
    /// <summary>
    /// Key under which a failed rebuild's <see cref="Exception.Data"/> carries the exception the
    /// state-cleanup path itself threw. Durable state shares infrastructure with the projection
    /// store, so the outage that failed the rebuild often fails the cleanup too — the cleanup
    /// failure rides along here instead of replacing the original cause.
    /// </summary>
    public const string ClearFailureDataKey = "Formbase.Projection.ClearFailure";

    /// <summary>
    /// Key under which a failed rebuild's <see cref="Exception.Data"/> carries the exception the
    /// best-effort "mark unverified" fallback threw, when the state cleanup and this fallback both
    /// fail (the same outage hits both). Its presence means the recorded state may still overclaim
    /// integrity — the strongest signal available when every recovery path is down.
    /// </summary>
    public const string MarkUnverifiedFailureDataKey = "Formbase.Projection.MarkUnverifiedFailure";

    private readonly IRawStore _rawStore;
    private readonly ISchemaProposer _proposer;
    private readonly IProjectionStore _projectionStore;
    private readonly IProjectionState _projectionState;
    private readonly IFieldHintSource? _declarations;
    private readonly IFieldHintHistory? _history;
    private readonly ProjectionWindow _window;

    // One run per form type at a time in this process: two incremental runs from the same stamp would
    // both apply their documents. Across processes the state's compare-and-set catches the second.
    private readonly ConcurrentDictionary<FormTypeRef, SemaphoreSlim> _runGates = new();

    public Projector(
        IRawStore rawStore,
        ISchemaProposer proposer,
        IProjectionStore projectionStore,
        IProjectionState projectionState,
        IFieldHintSource? declarations = null,
        ProjectionWindow? window = null)
    {
        _window = window ?? ProjectionWindow.Default;
        _rawStore = rawStore;
        _proposer = proposer;
        _projectionStore = projectionStore;
        _projectionState = projectionState;
        // The declarations a document was accepted under, when they keep a history: a field a document lacks is
        // told apart from one the document's own declaration did not yet have (ProjectionResult.NotYetDeclaredFieldCounts).
        _declarations = declarations;
        _history = declarations as IFieldHintHistory;
    }

    public async Task<IReadOnlyList<string>> WithdrawAsync(FormTypeRef type, IReadOnlyCollection<DocumentId> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var declarations = await DeclarationsEverAsync(type, cancellationToken).ConfigureAwait(false);
        var sections = declarations.SelectMany(d => d.Relations ?? []).Where(r => r.SectionField is not null).Select(r => r.Target).Distinct().ToList();

        var uncleared = new List<string>(await WithdrawFromAsync(type, declarations, documents, cancellationToken).ConfigureAwait(false));
        foreach (var section in sections)
        {
            uncleared.AddRange(await WithdrawFromAsync(
                section, await DeclarationsEverAsync(section, cancellationToken).ConfigureAwait(false), documents, cancellationToken).ConfigureAwait(false));
        }

        return [.. uncleared.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The declaration in force and, where they are kept, those before it: a table one of them named may still be there, with its rows.</summary>
    private async Task<IReadOnlyList<FormTypeHints>> DeclarationsEverAsync(FormTypeRef type, CancellationToken cancellationToken)
    {
        var declarations = new List<FormTypeHints>();
        if (_history is not null)
        {
            declarations.AddRange((await _history.ListRevisionsAsync(type, cancellationToken).ConfigureAwait(false)).Select(r => r.Declaration));
        }

        if (_declarations is not null && await _declarations.GetHintsAsync(type, cancellationToken).ConfigureAwait(false) is { } current)
        {
            declarations.Add(current);
        }

        return declarations;
    }

    /// <summary>
    /// Removes the documents' rows, and what the last run recorded of them, from one form type's tables. The recorded stamp stays
    /// as it is: the table is what a rebuild over the raw stream would leave, at the same watermark.
    /// </summary>
    private async Task<IReadOnlyList<string>> WithdrawFromAsync(
        FormTypeRef type, IReadOnlyList<FormTypeHints> declarations, IReadOnlyCollection<DocumentId> documents, CancellationToken cancellationToken)
    {
        var gate = _runGates.GetOrAdd(type, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stamp = await _projectionState.GetAsync(type, cancellationToken).ConfigureAwait(false);
            var tables = declarations.Select(d => d.TableName).ToHashSet(StringComparer.Ordinal);
            if (stamp is not null)
            {
                tables.Add(stamp.TableName);
            }
            else if (tables.Count == 0 && await _proposer.ProposeAsync(type, cancellationToken).ConfigureAwait(false) is { } proposed)
            {
                // Nobody declared it and no run is recorded: a run that failed may have left the table a proposal named.
                tables.Add(proposed.TableName);
            }

            var uncleared = new List<string>();
            foreach (var table in tables)
            {
                try
                {
                    if (await _projectionStore.TableExistsAsync(table, cancellationToken).ConfigureAwait(false))
                    {
                        await _projectionStore.ReplaceRowsAsync(table, [], documents, [], cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One table that does not answer keeps no other from being cleared; it is named to the caller.
                    uncleared.Add(table);
                }
            }

            if (stamp is null)
            {
                return uncleared;
            }

            var ids = documents.ToHashSet();
            var settled = !await _projectionState.ChangePendingAsync(type, cancellationToken).ConfigureAwait(false);
            if (settled && stamp.Verified
                && ((await _projectionState.GetSkipsAsync(type, cancellationToken).ConfigureAwait(false)).Any(s => ids.Contains(s.DocumentId))
                    || (await _projectionState.GetFieldSkipsAsync(type, cancellationToken).ConfigureAwait(false)).Any(s => ids.Contains(s.DocumentId))))
            {
                settled = await _projectionState.ApplyProjectedDeltaAsync(type, stamp.Watermark, stamp, [], documents, [], [], cancellationToken).ConfigureAwait(false);
            }

            // A run of another process over the same stores may have read the content before it was erased and be writing it
            // now: it said it is changing the table, or it recorded itself while this looked.
            if (!settled || await _projectionState.GetAsync(type, cancellationToken).ConfigureAwait(false) != stamp)
            {
                uncleared.Add(stamp.TableName);
            }

            return uncleared;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ProjectionResult> ProjectAsync(FormTypeRef type, CancellationToken cancellationToken = default)
    {
        var gate = _runGates.GetOrAdd(type, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ProjectExclusiveAsync(type, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ProjectionResult> ProjectExclusiveAsync(FormTypeRef type, CancellationToken cancellationToken)
    {
        var schema = await _proposer.ProposeAsync(type, cancellationToken).ConfigureAwait(false);
        if (schema is null)
        {
            // No proposed schema (e.g. no field hints yet): nothing to project, state untouched.
            return ProjectionResult.NoSchema();
        }

        var stream = ProjectionStream.Of(type, schema);
        var rawHead = await _rawStore.HeadAsync(stream, cancellationToken).ConfigureAwait(false);
        var stamp = await _projectionState.GetAsync(type, cancellationToken).ConfigureAwait(false);
        if (stamp is not null
            && !await _projectionState.ChangePendingAsync(type, cancellationToken).ConfigureAwait(false)
            && await CanBringForwardAsync(stamp, schema, rawHead, cancellationToken).ConfigureAwait(false))
        {
            return await BringForwardAsync(type, stream, schema, stamp, rawHead, cancellationToken).ConfigureAwait(false);
        }

        return await RebuildAsync(type, stream, schema, stamp, rawHead, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Decided here, at run time, rather than from why a trigger fired: the declaration may change
    /// between the trigger and the run, and a run asked for directly has no trigger at all. Anything
    /// that leaves the recorded table or skips in doubt rebuilds — and so does a run that began changing
    /// the table and never recorded how it ended (<see cref="IProjectionState.ChangePendingAsync"/>): its
    /// process was gone before it could mark the table itself.
    /// </summary>
    private async Task<bool> CanBringForwardAsync(ProjectionStamp stamp, TableSchema schema, Watermark rawHead, CancellationToken cancellationToken) =>
        stamp.Verified
        && stamp.SkipsCurrent
        && stamp.TableName == schema.TableName
        && stamp.SchemaFingerprint == ProjectedShape.Fingerprint(schema)
        && stamp.Watermark <= rawHead
        && await _projectionStore.TableExistsAsync(schema.TableName, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Rewrites the table record by record, without emptying it first: a reader of the table — through
    /// Formbase or straight from the store — sees each record as the last projection left it or as this one
    /// writes it, never missing. The table is reshaped keeping its rows, with every column allowed to be empty
    /// while the rows are rewritten (a column the declaration added has no value in the rows not yet
    /// rewritten); the stream is then read a window at a time (<see cref="ProjectionWindow"/>) and each
    /// window's standing documents replace their records' rows; last, the columns are required as declared.
    /// What the run holds is one window and, per record key, the watermark of its latest document — the
    /// one the first read of the stream finds, so a window never writes a record a later window overwrites.
    /// </summary>
    /// <remarks>
    /// The raw store only appends, so a row an earlier projection of this stream left is named again here: by
    /// its key when it has one (a key whose latest document retires it is removed and not written), by its
    /// document when it has none. A row of another stream is not — the table was another form type's before, or
    /// the form type's own documents filled it before it became a section — and it is swept
    /// (<see cref="SweepLeftoversAsync"/>).
    /// </remarks>
    private async Task<ProjectionResult> RebuildAsync(FormTypeRef type, FormTypeRef stream, TableSchema schema, ProjectionStamp? startedFrom, Watermark rawHead, CancellationToken cancellationToken)
    {
        try
        {
            // Said before the table is touched, so a process that dies from here on leaves word of it.
            await _projectionState.BeginChangeAsync(type, cancellationToken).ConfigureAwait(false);
            var physical = PhysicalSchema(schema);
            await _projectionStore.ShapeTableAsync(Relaxed(physical), cancellationToken).ConfigureAwait(false);

            var latest = await LatestByKeyAsync(stream, rawHead, cancellationToken).ConfigureAwait(false);
            var mapped = new Mapped([], [], [], new Dictionary<string, int>(StringComparer.Ordinal), new Dictionary<string, int>(StringComparer.Ordinal));
            var inserted = 0;
            var from = Watermark.Zero;
            var undeclared = new UndeclaredFields(UndeclaredFields.ReadBy(schema));
            DeclaredColumns? history = null;
            while (true)
            {
                var (documents, more) = await ReadWindowAsync(stream, from, rawHead, cancellationToken).ConfigureAwait(false);
                var standing = documents.Where(d => d.Key is not { } key || latest[key] == d.Watermark).ToList();
                var declared = history ?? await DeclaredColumnsAsync(type, schema, standing, cancellationToken).ConfigureAwait(false);
                if (declared.ReadFromHistory)
                {
                    history = declared;
                }

                var window = Map(standing, schema, declared, undeclared);
                if (standing.Count > 0)
                {
                    var keys = standing.Where(d => d.Key is not null).Select(d => d.Key!.Value).ToList();
                    var ids = standing.Where(d => d.Key is null).Select(d => d.Id).ToList();
                    inserted += await _projectionStore.ReplaceRowsAsync(schema.TableName, keys, ids, window.Rows, cancellationToken).ConfigureAwait(false);
                }

                window.Rows.Clear();
                mapped.Add(window);
                if (!more)
                {
                    break;
                }

                from = documents[^1].Watermark;
            }

            // Before the columns are required: a row this run did not write may have no value in one of them.
            await SweepLeftoversAsync(schema.TableName, stream, latest, inserted, rawHead, cancellationToken).ConfigureAwait(false);
            await _projectionStore.ShapeTableAsync(physical, cancellationToken).ConfigureAwait(false);

            // Recorded only if no other host recorded this form type since this run began: the run gate
            // is per process, so a second host over the same stores may have reset and refilled the same
            // table in between, and the rows now in it are not one run's. The loser gets the failure
            // path below — the state is cleared and the next projection rebuilds from raw.
            var recorded = await _projectionState.SetProjectedIfUnchangedAsync(
                type, startedFrom, StampFor(schema, rawHead), mapped.Skips, mapped.FieldSkips, cancellationToken).ConfigureAwait(false);
            if (!recorded)
            {
                throw new InvalidOperationException(
                    $"Another projection of '{type.Value}' recorded its state while this run rebuilt the table; the rows in it may belong to both runs, so the recorded state was cleared and the next projection rebuilds from raw.");
            }

            return Completed(schema, mapped, undeclared, inserted, rawHead, ProjectionMode.Rebuild);
        }
        catch (Exception ex)
        {
            // The rebuild did not finish; the table holds some records as this run wrote them and the rest
            // as the last projection left them, perhaps with a column still empty. Make the recorded
            // state honestly report "not projected" so a Record query returns NotProjected, not stale data.
            // A run its caller abandoned is no different: reshaping is the first thing a rebuild does, so
            // a cancellation reaches here with the table already in doubt, and the stamp it leaves behind
            // would pass that table as the last projection.
            try
            {
                await _projectionState.ClearAsync(type, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception clearFailure)
            {
                // The caller must always see the rebuild failure — a cleanup exception escaping here
                // would replace it and hide the original cause.
                ex.Data[ClearFailureDataKey] = clearFailure;

                // Clear failed, so a prior stamp may now overclaim this half-built table as fresh.
                // Best-effort fallback: mark it unverified so a query refuses it. If this also fails
                // (the same outage), we are no worse off — the original cause still carries the clear
                // failure above.
                await MarkUnverifiedAsync(type, ex).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Brings the table forward a window of documents at a time (<see cref="ProjectionWindow"/>), recording
    /// each window as it lands: what the run holds is one window, however far behind the table was, and a
    /// run that stops between two windows leaves a table that is whole as of the last one.
    /// </summary>
    private async Task<ProjectionResult> BringForwardAsync(FormTypeRef type, FormTypeRef stream, TableSchema schema, ProjectionStamp stamp, Watermark rawHead, CancellationToken cancellationToken)
    {
        var total = new Mapped([], [], [], new Dictionary<string, int>(StringComparer.Ordinal), new Dictionary<string, int>(StringComparer.Ordinal));
        var inserted = 0;
        var from = stamp.Watermark;
        var undeclared = new UndeclaredFields(UndeclaredFields.ReadBy(schema));
        DeclaredColumns? history = null;
        var changing = false;
        try
        {
            while (true)
            {
                var (documents, more) = await ReadWindowAsync(stream, from, rawHead, cancellationToken).ConfigureAwait(false);
                var declared = history ?? await DeclaredColumnsAsync(type, schema, documents, cancellationToken).ConfigureAwait(false);
                if (declared.ReadFromHistory)
                {
                    // Read once for the run, not once a window.
                    history = declared;
                }

                var mapped = Map(documents, schema, declared, undeclared);

                // Every key among the window's documents is won by one of them, so whatever the key's earlier
                // documents left goes; every one of its documents' own ids is removed too, so applying the same
                // documents again after a failure below leaves the table as applying them once. A section's
                // rows carry their parent's key and document id, so the same removal takes every row the
                // parent's earlier document held.
                var keys = documents.Where(d => d.Key is not null).Select(d => d.Key!.Value).Distinct().ToList();
                var ids = documents.Select(d => d.Id).ToList();
                if (documents.Count > 0)
                {
                    // Said before the table is touched, so a process that dies from here on leaves word of
                    // it; the write that records the window takes the word back.
                    changing = true;
                    await _projectionState.BeginChangeAsync(type, cancellationToken).ConfigureAwait(false);
                    inserted += await _projectionStore.ReplaceRowsAsync(schema.TableName, keys, ids, mapped.Rows, cancellationToken).ConfigureAwait(false);
                }

                // The last window records the head this run saw: documents may end before it (the head is
                // read first, and nothing after it is this run's), and a run with nothing new still records it.
                var to = more ? documents[^1].Watermark : rawHead;
                var applied = await _projectionState.ApplyProjectedDeltaAsync(
                    type, from, StampFor(schema, to), keys, ids, mapped.Skips, mapped.FieldSkips, cancellationToken).ConfigureAwait(false);
                if (!applied)
                {
                    // Another run moved the stamp between our read and our write; the rows we applied may
                    // overlap its own. Leave the table to the next run, which rebuilds over an unverified stamp.
                    throw new InvalidOperationException(
                        $"The projection of '{type.Value}' moved past watermark {from.Value} while this run brought it forward; it was marked unverified and the next projection rebuilds it.");
                }

                // The table is whole as of this window: a run abandoned from here until the next window
                // begins changing it leaves nothing in doubt.
                changing = false;
                total.Add(mapped);
                if (!more)
                {
                    return Completed(schema, total, undeclared, inserted, rawHead, ProjectionMode.Incremental);
                }

                from = to;
            }
        }
        catch (Exception ex) when (changing || ex is not OperationCanceledException)
        {
            // The table holds the last projection plus some of this run's changes. Its recorded stamp is
            // still the last recorded window's and would pass that as fresh, so mark it unverified: a query
            // refuses it, and the next run rebuilds rather than bringing forward a table in doubt.
            // A run its caller abandoned while it was changing the table leaves the same doubt — rows
            // removed and not yet written again; one abandoned before that has changed nothing.
            await MarkUnverifiedAsync(type, ex).ConfigureAwait(false);
            throw;
        }
    }

    private async Task MarkUnverifiedAsync(FormTypeRef type, Exception cause)
    {
        try
        {
            await _projectionState.MarkUnverifiedAsync(type, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception markFailure)
        {
            cause.Data[MarkUnverifiedFailureDataKey] = markFailure;
        }
    }

    /// <summary>
    /// The proposed schema with the system columns added, keeping the declared relations and version —
    /// the store must receive the full declaration, not just the column list. A reference column is
    /// relaxed to nullable on the way: its value is computed when the row is read (or, without a lookup,
    /// never), so the projected row carries nothing for it, and carrying the declared NOT NULL through
    /// would have the store reject every row the engine itself left empty. The declaration is
    /// unchanged — only the physical column this stage can honor.
    /// </summary>
    private static TableSchema PhysicalSchema(TableSchema schema) => schema with
    {
        Columns =
        [
            .. ProjectionSystemColumns.Of(schema),
            .. schema.Columns.Select(c => c.Binding == FieldBinding.Reference && !c.Nullable
                ? c with { Nullable = true }
                : c),
        ],
    };

    /// <summary>The physical schema with every column allowed to be empty, while a rebuild rewrites the rows.</summary>
    private static TableSchema Relaxed(TableSchema physical) => physical with
    {
        Columns = [.. physical.Columns.Select(c => c.Nullable ? c : c with { Nullable = true })],
    };

    /// <summary>
    /// Per record key, the watermark of its latest document up to this run's snapshot of the head — the
    /// document that stands for the record, or retires it. Read by streaming, holding no document.
    /// </summary>
    private async Task<Dictionary<RecordKey, Watermark>> LatestByKeyAsync(FormTypeRef type, Watermark rawHead, CancellationToken cancellationToken)
    {
        var latest = new Dictionary<RecordKey, Watermark>();
        await foreach (var document in _rawStore.StreamAsync(type, Watermark.Zero, cancellationToken).ConfigureAwait(false))
        {
            if (document.Watermark <= rawHead && document.Key is { } key
                && (!latest.TryGetValue(key, out var seen) || document.Watermark > seen))
            {
                latest[key] = document.Watermark;
            }
        }

        return latest;
    }

    /// <summary>
    /// Removes the rows a rebuild found in the table that belong to no document of its stream. A rebuild
    /// writes every record of the stream, so the table then holds exactly the rows it wrote; the count says
    /// whether it does, and only when it does not is the table read for the rows to remove.
    /// </summary>
    private async Task SweepLeftoversAsync(
        string tableName, FormTypeRef stream, Dictionary<RecordKey, Watermark> latest, long written, Watermark rawHead, CancellationToken cancellationToken)
    {
        while ((await _projectionStore.AggregateAsync(tableName, AggregateSpec.CountAll, cancellationToken).ConfigureAwait(false))[0].Count != written)
        {
            var keys = new HashSet<RecordKey>();
            var documents = new HashSet<DocumentId>();
            for (var offset = 0; ; offset += SweepPageSize)
            {
                var page = await _projectionStore.QueryAsync(
                    tableName, new QuerySpec(Limit: SweepPageSize, Offset: offset, OrderBy: SweepOrder), cancellationToken).ConfigureAwait(false);
                foreach (var row in page)
                {
                    if (row.GetValueOrDefault(ProjectionSystemColumns.RecordKey) is string text)
                    {
                        var key = RecordKey.Create(text);
                        if (!latest.ContainsKey(key))
                        {
                            keys.Add(key);
                        }
                    }
                    else
                    {
                        var id = row[ProjectionSystemColumns.DocumentId]!;
                        documents.Add(DocumentId.From(id is Guid guid ? guid : Guid.Parse(id.ToString()!)));
                    }
                }

                if (page.Count < SweepPageSize)
                {
                    break;
                }
            }

            if (documents.Count > 0)
            {
                await foreach (var document in _rawStore.StreamAsync(stream, Watermark.Zero, cancellationToken).ConfigureAwait(false))
                {
                    if (document.Watermark <= rawHead && document.Key is null)
                    {
                        documents.Remove(document.Id);
                    }
                }
            }

            if (keys.Count == 0 && documents.Count == 0)
            {
                // Every row is the stream's own, so another host is writing the same table; the
                // compare-and-set that records this run answers for that.
                return;
            }

            await _projectionStore.ReplaceRowsAsync(tableName, keys, documents, [], cancellationToken).ConfigureAwait(false);
        }
    }

    private const int SweepPageSize = 1000;

    private static readonly IReadOnlyList<OrderKey> SweepOrder =
        [new OrderKey(ProjectionSystemColumns.Watermark), new OrderKey(ProjectionSystemColumns.Record)];

    /// <summary>
    /// The stamp fingerprints the projected shape of the *proposed* schema (<see cref="ProjectedShape"/>):
    /// status evaluation compares it against the proposer's current output, which never carries the
    /// system columns, so they are folded in by the same function on both sides. Its skips are written
    /// as this version writes them, so a later run can bring it forward.
    /// </summary>
    private static ProjectionStamp StampFor(TableSchema schema, Watermark rawHead) =>
        new(rawHead, schema.TableName, ProjectedShape.Fingerprint(schema), Verified: true, SkipsCurrent: true);

    /// <summary>
    /// The next window of documents after <paramref name="after"/>, and whether the window closed on its
    /// bound rather than on the end of what this run may read. The stream is opened for the window and
    /// left: a read held open across the run would be held across the state writes between windows too.
    /// </summary>
    private async Task<(List<StoredDocument> Documents, bool More)> ReadWindowAsync(FormTypeRef type, Watermark after, Watermark rawHead, CancellationToken cancellationToken)
    {
        var documents = new List<StoredDocument>();
        long bytes = 0;
        await foreach (var document in _rawStore.StreamAsync(type, after, cancellationToken).ConfigureAwait(false))
        {
            if (document.Watermark > rawHead)
            {
                // Appended after this run's snapshot; belongs to the next projection.
                continue;
            }

            documents.Add(document);
            if (document.Body is { } body)
            {
                bytes += JsonMarshal.GetRawUtf8Value(body.Root).Length;
            }

            if (documents.Count >= _window.MaxDocuments || bytes >= _window.MaxBytes)
            {
                return (documents, true);
            }
        }

        return (documents, false);
    }

    private sealed record Mapped(
        List<IReadOnlyDictionary<string, object?>> Rows,
        List<ProjectionSkip> Skips,
        List<ProjectionFieldSkip> FieldSkips,
        Dictionary<string, int> AbsentCounts,
        Dictionary<string, int> NotYetDeclaredCounts)
    {
        /// <summary>Adds another window's outcome to this one: a run's result is the sum of its windows.</summary>
        public void Add(Mapped window)
        {
            Skips.AddRange(window.Skips);
            FieldSkips.AddRange(window.FieldSkips);
            foreach (var (field, count) in window.AbsentCounts)
            {
                AbsentCounts[field] = AbsentCounts.GetValueOrDefault(field) + count;
            }

            foreach (var (field, count) in window.NotYetDeclaredCounts)
            {
                NotYetDeclaredCounts[field] = NotYetDeclaredCounts.GetValueOrDefault(field) + count;
            }
        }
    }

    /// <summary>
    /// The columns each declaration of a form type had, by the declaration's sequence — what tells a field a document
    /// did not send from one its declaration did not yet ask for. <see cref="None"/> knows nothing, so every absence is
    /// counted as an absence, as it was before documents named their declaration.
    /// </summary>
    private sealed class DeclaredColumns
    {
        public static readonly DeclaredColumns None = new(null);

        private readonly Dictionary<int, HashSet<string>>? _bySequence;

        /// <summary>The declarations by sequence, or <see langword="null"/> when the run has no way to tell what any of them had.</summary>
        public DeclaredColumns(Dictionary<int, HashSet<string>>? bySequence) => _bySequence = bySequence;

        /// <summary>Whether this came from the declaration history, and so need not be read again in the same run.</summary>
        public bool ReadFromHistory => _bySequence is { Count: > 0 };

        /// <summary>
        /// Whether <paramref name="column"/> was declared under <paramref name="sequence"/>: false when no declaration was in
        /// force (<c>0</c>), and null when it is not known — the document names none, or the history has no such revision.
        /// </summary>
        public bool? WasDeclared(int? sequence, string column) => _bySequence is null ? null : sequence switch
        {
            null => null,
            0 => false,
            { } seq => _bySequence.TryGetValue(seq, out var columns) ? columns.Contains(column) : null,
        };
    }

    /// <summary>
    /// Reads the declaration history once for the run, when it is needed: the history is kept and the table is not a
    /// repeated section's (a section row's document names its parent's declaration, whose columns are not the section's) —
    /// otherwise nothing can be told (<see cref="DeclaredColumns.None"/>). The history is read only when some document names a
    /// declaration; a <c>0</c> needs none, since nothing was declared.
    /// </summary>
    private async Task<DeclaredColumns> DeclaredColumnsAsync(FormTypeRef type, TableSchema schema, IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        if (_history is null || schema.Section is not null)
        {
            return DeclaredColumns.None;
        }

        if (!documents.Any(d => d.DeclarationSeq is > 0))
        {
            return new DeclaredColumns([]);
        }

        var revisions = await _history.ListRevisionsAsync(type, cancellationToken).ConfigureAwait(false);
        return new DeclaredColumns(revisions.ToDictionary(
            revision => revision.Sequence,
            revision => revision.Declaration.Fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal)));
    }

    /// <summary>
    /// Folds before mapping: a record's superseded documents neither become rows nor count as skips —
    /// only the document that stands for the record is the projection's business.
    /// </summary>
    /// <remarks>
    /// A section's table folds its parent's documents, then cuts each standing one into rows
    /// (<see cref="SectionRows"/>): a parent whose section cannot be read is one skip, and a row that
    /// cannot be mapped is a skip of the parent document naming the row.
    /// </remarks>
    private static Mapped Map(IReadOnlyList<StoredDocument> documents, TableSchema schema, DeclaredColumns declared, UndeclaredFields undeclared)
    {
        var mapped = new Mapped([], [], [], new Dictionary<string, int>(StringComparer.Ordinal), new Dictionary<string, int>(StringComparer.Ordinal));
        foreach (var document in RecordFold.Latest(documents))
        {
            if (schema.Section is not { } section)
            {
                undeclared.Count(document.Body!.Root, document.Id);
                MapOne(mapped, schema, document, document.Body!.Root, ProjectionSystemColumns.RecordOf(document.Id, document.Key), row: null, reasonPrefix: null, declared);
                continue;
            }

            var expansion = SectionRows.Expand(document, section);
            if (expansion.Refusal is { } refusal)
            {
                mapped.Skips.Add(new ProjectionSkip(
                    document.Id, ProjectionSkipKind.SectionUnreadable, refusal, document.Key, section.SectionField, expansion.RefusedRow));
                continue;
            }

            if (expansion.IsAbsent)
            {
                // The parent never answered the section: counted under the section field, apart from a parent
                // whose section is empty (an answer — nothing chosen), which adds no rows and no count.
                mapped.AbsentCounts[section.SectionField] = mapped.AbsentCounts.GetValueOrDefault(section.SectionField) + 1;
            }

            foreach (var row in expansion.Rows)
            {
                undeclared.Count(row.Body, document.Id);
                MapOne(mapped, schema, document, row.Body, row.Record, row.Position, $"row {row.Position} of section '{section.SectionField}': ", declared);
            }
        }

        return mapped;
    }

    private static void MapOne(Mapped mapped, TableSchema schema, StoredDocument document, System.Text.Json.JsonElement root, string record, int? row, string? reasonPrefix, DeclaredColumns declared)
    {
        if (DocumentMapper.TryMap(document, root, record, row, schema.Columns, out var mappedRow, out var absentFields, out var emptied, out var skip))
        {
            mapped.Rows.Add(mappedRow);
            mapped.FieldSkips.AddRange(emptied);
            foreach (var field in absentFields)
            {
                // A field the document's own declaration did not yet have was not sent because it could not be: not an absence.
                var counts = declared.WasDeclared(document.DeclarationSeq, field) == false ? mapped.NotYetDeclaredCounts : mapped.AbsentCounts;
                counts[field] = counts.GetValueOrDefault(field) + 1;
            }
        }
        else
        {
            mapped.Skips.Add(skip! with { Reason = reasonPrefix + skip.Reason });
        }
    }

    private static ProjectionResult Completed(TableSchema schema, Mapped mapped, UndeclaredFields undeclared, int inserted, Watermark rawHead, ProjectionMode mode)
    {
        // A declaration-level fact, not a per-row one: a reference with no way to find its target
        // record (declared before lookups were required) is empty in every row, so this is read off
        // the schema rather than accumulated while mapping. A reference with a lookup is computed by
        // the store when it is read.
        var unresolvedReferences = schema.Columns
            .Where(c => c.Binding == FieldBinding.Reference && c.Reference is null)
            .Select(c => c.Name)
            .ToArray();
        return ProjectionResult.Completed(inserted, mapped.Skips, mapped.FieldSkips, mapped.AbsentCounts, unresolvedReferences, rawHead)
            with
        { Mode = mode, NotYetDeclaredFieldCounts = mapped.NotYetDeclaredCounts, UndeclaredFields = undeclared.Found, UndeclaredFieldsTruncated = undeclared.Truncated };
    }
}
