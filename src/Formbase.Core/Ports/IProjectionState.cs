using Formbase.Core.Primitives;
using Formbase.Core.Projection;

namespace Formbase.Core.Ports;

/// <summary>
/// Stores, per form type, the <see cref="ProjectionStamp"/> of the last completed projection
/// (absent when never projected): the watermark it reached plus the table name and schema
/// fingerprint it materialized, and the <see cref="ProjectionSkip"/> and <see cref="ProjectionFieldSkip"/>
/// records that run produced. The
/// derived <see cref="ProjectionStatus"/> — including staleness against both the raw head and the
/// current declaration — is computed by <see cref="ProjectionStatus.Evaluate"/>.
/// </summary>
/// <remarks>
/// The skips sit here rather than in a store of their own because they are part of the same fact:
/// what the last completed projection did. One write records both, one clear forgets both, and
/// there is no way to record a run while staying silent about what it dropped — which is what
/// <c>CONSTITUTION.md</c> means by calling a mapping failure a record rather than an exception.
/// They are a derivative, not a second source of truth: raw is the truth and re-projecting
/// regenerates them, which is why storing them adds no authority and why only the last run's are
/// kept.
/// </remarks>
public interface IProjectionState
{
    /// <summary>The stamp of the last completed projection, or null if this form type was never projected.</summary>
    Task<ProjectionStamp?> GetAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that a projection completed with <paramref name="stamp"/>, together with the
    /// <paramref name="skips"/> (documents dropped) and <paramref name="fieldSkips"/> (optional
    /// fields emptied in rows that landed) it produced — each empty when nothing was dropped. Replaces
    /// both previously recorded lists for this form type — a run's skips describe that run, and the
    /// previous run's answer to "what was dropped" stops being true the moment a new one completes.
    /// </summary>
    Task SetProjectedAsync(
        FormTypeRef type,
        ProjectionStamp stamp,
        IReadOnlyList<ProjectionSkip> skips,
        IReadOnlyList<ProjectionFieldSkip> fieldSkips,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="SetProjectedAsync"/> that holds only when the recorded stamp is still
    /// <paramref name="expected"/> — the stamp the caller read before it began, or null when there was
    /// none — and records nothing otherwise. What a full rebuild uses: it resets the table, refills it
    /// and only then records, and another host that rebuilt the same form type in between has already
    /// recorded its own stamp, so a blind write would label rows two runs inserted as one run's. Returns
    /// false and changes nothing when the recorded stamp is not <paramref name="expected"/>.
    /// </summary>
    /// <remarks>
    /// The default reads and then writes, which is correct for one writer and not atomic for several; a
    /// store several hosts share overrides it with a single atomic compare-and-set (every built-in
    /// durable state does). Equality is the whole stamp, <see cref="ProjectionStamp.Verified"/> included.
    /// </remarks>
    async Task<bool> SetProjectedIfUnchangedAsync(
        FormTypeRef type,
        ProjectionStamp? expected,
        ProjectionStamp stamp,
        IReadOnlyList<ProjectionSkip> skips,
        IReadOnlyList<ProjectionFieldSkip> fieldSkips,
        CancellationToken cancellationToken = default)
    {
        if (await GetAsync(type, cancellationToken).ConfigureAwait(false) != expected)
        {
            return false;
        }

        await SetProjectedAsync(type, stamp, skips, fieldSkips, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Records that a projection brought the table forward from the stamp at
    /// <paramref name="expectedWatermark"/> to <paramref name="stamp"/> without rebuilding it: the stamp
    /// is replaced, every recorded skip and field skip whose <see cref="ProjectionSkip.Key"/> is one of
    /// <paramref name="withdrawnKeys"/> or whose document is one of <paramref name="withdrawnDocuments"/>
    /// is removed — the records those documents stood for were replaced — and
    /// <paramref name="addedSkips"/> and <paramref name="addedFieldSkips"/> are appended after the rest,
    /// in order. Returns false and changes nothing when the recorded stamp is not at
    /// <paramref name="expectedWatermark"/>, is unverified, or there is none: another projection got
    /// there first, or a failed rebuild left the table in doubt, and the caller cannot know what its own
    /// run now overlaps.
    /// </summary>
    Task<bool> ApplyProjectedDeltaAsync(
        FormTypeRef type,
        Watermark expectedWatermark,
        ProjectionStamp stamp,
        IReadOnlyCollection<RecordKey> withdrawnKeys,
        IReadOnlyCollection<DocumentId> withdrawnDocuments,
        IReadOnlyList<ProjectionSkip> addedSkips,
        IReadOnlyList<ProjectionFieldSkip> addedFieldSkips,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The skips recorded by the last completed projection, in the order the projector produced
    /// them; empty when that run skipped nothing, and also empty when this form type was never
    /// projected (<see cref="GetAsync"/> is what distinguishes those two — a caller that needs to
    /// tell them apart reads the stamp).
    /// </summary>
    Task<IReadOnlyList<ProjectionSkip>> GetSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// The field skips recorded by the last completed projection, in the order the projector produced
    /// them; empty when that run emptied no field, and also empty when this form type was never
    /// projected — the same reading as <see cref="GetSkipsAsync"/>.
    /// </summary>
    Task<IReadOnlyList<ProjectionFieldSkip>> GetFieldSkipsAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets any projection state for a form type (e.g. after its table is dropped), including its
    /// recorded skips and field skips.
    /// </summary>
    Task ClearAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an existing stamp's integrity as unconfirmed (a no-op when none exists). The projector's
    /// best-effort fallback when a failed rebuild's <see cref="ClearAsync"/> also fails: the recorded
    /// stamp may now overclaim a half-built table as fresh, so a later query reads
    /// <see cref="Projection.ProjectionState.Unverified"/> and refuses rather than serving partial
    /// rows. Best-effort by nature — the outage that failed the clear may fail this too — but when it
    /// succeeds it closes the silent-wrong-answer window.
    /// </summary>
    Task MarkUnverifiedAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that a run is about to change the form type's projected table. Every write that records a
    /// run's outcome — <see cref="SetProjectedAsync"/>, <see cref="SetProjectedIfUnchangedAsync"/>,
    /// <see cref="ApplyProjectedDeltaAsync"/>, <see cref="ClearAsync"/>, <see cref="MarkUnverifiedAsync"/> —
    /// takes the record away again, so one still there says a run began changing the table and never
    /// said how it ended: its process stopped. A form type with no recorded projection has nothing to
    /// mark, and the call does nothing.
    /// </summary>
    Task BeginChangeAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>Whether a change recorded by <see cref="BeginChangeAsync"/> is still there.</summary>
    Task<bool> ChangePendingAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks unverified every projection whose change was begun and never recorded as ended, and returns
    /// those form types. For a host to call as it starts: the runs that left such a record died with the
    /// process before it, and their tables may be short of the rows they had removed.
    /// </summary>
    Task<IReadOnlyList<FormTypeRef>> MarkInterruptedUnverifiedAsync(CancellationToken cancellationToken = default);
}
