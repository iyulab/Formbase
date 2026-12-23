using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;

namespace Formbase.Core;

/// <summary>
/// The core engine surface a consumer (host, adapter) drives. A thin composition over the ports:
/// accept documents (raw-first, no declaration required), read a document (the human's question) or
/// a page of a form type's raw stream,
/// project a form type, query records (the system's question), and inspect projection status.
/// Holds no logic of its own beyond wiring and status derivation.
/// </summary>
public sealed class FormbaseEngine
{
    private readonly IIntakeService _intake;
    private readonly IRawStore _rawStore;
    private readonly IProjector _projector;
    private readonly IRecordQuery _recordQuery;
    private readonly IProjectionState _projectionState;
    private readonly ISchemaProposer _proposer;

    public FormbaseEngine(
        IIntakeService intake,
        IRawStore rawStore,
        IProjector projector,
        IRecordQuery recordQuery,
        IProjectionState projectionState,
        ISchemaProposer proposer)
    {
        _intake = intake;
        _rawStore = rawStore;
        _projector = projector;
        _recordQuery = recordQuery;
        _projectionState = projectionState;
        _proposer = proposer;
    }

    /// <summary>
    /// Accepts a document into the raw store. Never requires a declaration. A <paramref name="recordKey"/>
    /// makes the document a correction of the record it names — the projection shows that key's latest.
    /// </summary>
    public Task<DocumentId> AcceptAsync(FormTypeRef type, DocumentBody body, DocumentId? idempotencyId = null, RecordKey? recordKey = null, CancellationToken cancellationToken = default)
        => _intake.AcceptAsync(type, body, idempotencyId, recordKey, cancellationToken);

    /// <summary>
    /// Retires a record: the projection stops showing it, and its documents stay in the raw history.
    /// </summary>
    public Task<DocumentId> RetireAsync(FormTypeRef type, RecordKey recordKey, DocumentId? idempotencyId = null, CancellationToken cancellationToken = default)
        => _intake.RetireAsync(type, recordKey, idempotencyId, cancellationToken);

    /// <summary>
    /// Erases the content of one document or of every document of one record: from the raw store first, then from the
    /// projected tables. The documents keep their place in the stream and say when and why they were erased. This is not a
    /// retirement (<see cref="RetireAsync"/>), which keeps the history; what is erased cannot be read back from anywhere the engine keeps
    /// it. It does not reach backups, the database's own log and unreused pages, or whoever read the content before.
    /// </summary>
    /// <param name="type">The form type the documents were accepted under.</param>
    /// <param name="target">The document, or the record.</param>
    /// <param name="reason">Why, in one line (<see cref="DocumentErasure.IsReason"/>); kept and read back, so it must not repeat what is erased.</param>
    /// <param name="cancellationToken">Stops the erasure before the raw content is gone; from then on it runs to its end.</param>
    /// <returns>What was erased, and whether the projected tables are known to be clear of it.</returns>
    /// <exception cref="ArgumentException"><paramref name="reason"/> cannot be a reason.</exception>
    public async Task<ErasureResult> EraseAsync(FormTypeRef type, ErasureTarget target, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!DocumentErasure.IsReason(reason))
        {
            throw new ArgumentException($"An erasure's reason is one line of at most {DocumentErasure.MaxReasonLength} characters.", nameof(reason));
        }

        var erased = await _rawStore.EraseAsync(type, target, reason, cancellationToken).ConfigureAwait(false);
        if (erased.Count == 0)
        {
            return new ErasureResult(erased, ProjectionCleared: true, []);
        }

        try
        {
            // The raw content is gone, so a caller that leaves now must not leave the tables behind.
            var uncleared = await _projector.WithdrawAsync(type, [.. erased.Select(d => d.Id)], CancellationToken.None).ConfigureAwait(false);
            return new ErasureResult(erased, uncleared.Count == 0, uncleared);
        }
        catch (Exception)
        {
            // Whatever failed, the raw content is erased, and a failure in place of that answer would hide it.
            return new ErasureResult(erased, ProjectionCleared: false, []);
        }
    }

    /// <summary>
    /// Accepts a batch of one form type's documents and retirements in one durable write — all or none
    /// (see <see cref="IIntakeService.AcceptManyAsync"/>). The way to fill a store: each accept on its own
    /// waits for its own durable commit.
    /// </summary>
    public Task<IReadOnlyList<DocumentId>> AcceptManyAsync(FormTypeRef type, IReadOnlyList<IntakeDocument> documents, CancellationToken cancellationToken = default)
        => _intake.AcceptManyAsync(type, documents, cancellationToken);

    /// <summary>Reads a single document by id — the human's question. Always available.</summary>
    public Task<StoredDocument?> GetDocumentAsync(DocumentId id, CancellationToken cancellationToken = default)
        => _rawStore.GetAsync(id, cancellationToken);

    /// <summary>
    /// Reads a page of a form type's raw stream after <paramref name="after"/>, oldest first — the
    /// documents as they were accepted, whether or not anything has been declared or projected for
    /// them. The head is read first and the page stops at it, so documents appended while the page is
    /// being read wait for the next page rather than appearing past the head it reports.
    /// </summary>
    public async Task<DocumentPage> ReadDocumentsAsync(FormTypeRef type, Watermark after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        var head = await _rawStore.HeadAsync(type, cancellationToken).ConfigureAwait(false);
        var documents = new List<StoredDocument>();
        if (limit == 0 || after >= head)
        {
            return new DocumentPage(documents, head);
        }

        await foreach (var document in _rawStore.StreamAsync(type, after, cancellationToken).ConfigureAwait(false))
        {
            if (document.Watermark > head || documents.Count == limit)
            {
                break;
            }

            documents.Add(document);
        }

        return new DocumentPage(documents, head);
    }

    /// <summary>
    /// Reads a page of the rows of a repeated section after <paramref name="after"/>, as they are cut from the parent's
    /// documents the way the section's projection cuts them (<see cref="SectionRows"/>): the parent's stream, oldest first,
    /// each document with the rows it holds. Null when <paramref name="section"/> is not a repeated section of another form
    /// type — a section has no documents of its own, so there is no stream to read for any other type.
    /// </summary>
    public async Task<SectionRowPage?> ReadSectionRowsAsync(FormTypeRef section, Watermark after, int limit, CancellationToken cancellationToken = default)
    {
        if ((await _proposer.ProposeAsync(section, cancellationToken).ConfigureAwait(false))?.Section is not { } definition)
        {
            return null;
        }

        var page = await ReadDocumentsAsync(definition.ParentType, after, limit, cancellationToken).ConfigureAwait(false);
        return new SectionRowPage(
            [.. page.Documents.Select(d => new SectionDocumentRows(d, d.Body is null ? null : SectionRows.Expand(d, definition)))],
            page.RawHead);
    }

    /// <summary>Projects a form type's raw documents into its queryable table.</summary>
    public Task<ProjectionResult> ProjectAsync(FormTypeRef type, CancellationToken cancellationToken = default)
        => _projector.ProjectAsync(type, cancellationToken);

    /// <summary>Queries projected records — the system's question.</summary>
    public Task<QueryResult> QueryAsync(FormTypeRef type, QuerySpec spec, CancellationToken cancellationToken = default)
        => _recordQuery.QueryAsync(type, spec, cancellationToken);

    /// <summary>Counts projected records, optionally per group — the system's question, aggregated.</summary>
    public Task<AggregateResult> AggregateAsync(FormTypeRef type, AggregateSpec spec, CancellationToken cancellationToken = default)
        => _recordQuery.AggregateAsync(type, spec, cancellationToken);

    /// <summary>Reports whether a form type is projected, and if so whether the projection is current.</summary>
    public async Task<ProjectionStatus> GetProjectionStatusAsync(FormTypeRef type, CancellationToken cancellationToken = default)
    {
        var stamp = await _projectionState.GetAsync(type, cancellationToken).ConfigureAwait(false);
        var schema = await _proposer.ProposeAsync(type, cancellationToken).ConfigureAwait(false);
        var rawHead = await _rawStore.HeadAsync(ProjectionStream.Of(type, schema), cancellationToken).ConfigureAwait(false);
        return ProjectionStatus.Evaluate(stamp, rawHead, schema);
    }

    /// <summary>
    /// The documents the last completed projection could not map, and why — empty both when that run
    /// mapped everything and when the form type was never projected. A caller that needs to tell
    /// those apart reads <see cref="GetProjectionStatusAsync"/>, where the first answers
    /// <c>projected</c> and the second <c>notProjected</c>.
    /// </summary>
    public Task<IReadOnlyList<ProjectionSkip>> GetProjectionSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default)
        => _projectionState.GetSkipsAsync(type, cancellationToken);

    /// <summary>
    /// The optional fields the last completed projection of <paramref name="type"/> left empty because
    /// their values could not be converted — the rows landed. Empty when none were, and when the form
    /// type was never projected.
    /// </summary>
    public Task<IReadOnlyList<ProjectionFieldSkip>> GetProjectionFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default)
        => _projectionState.GetFieldSkipsAsync(type, cancellationToken);
}
