using Formbase.Core.Primitives;
using Formbase.Core.Projection;

namespace Formbase.Core.Ports;

/// <summary>
/// Projects a form type's raw documents into a queryable table. Because the raw store is the source
/// of truth, a shape change needs no diffing of rows — the table is reshaped and every record rewritten.
/// A projection with no proposed schema is a no-op.
/// </summary>
public interface IProjector
{
    Task<ProjectionResult> ProjectAsync(FormTypeRef type, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the rows cut from <paramref name="documents"/> of <paramref name="type"/> out of every table they were
    /// projected into — the form type's, its repeated sections', and tables an earlier declaration named — without
    /// projecting anything, so it costs those rows and not a rebuild. For documents whose content the raw store has erased
    /// <em>already</em>: a run that begins afterwards reads them without content, and one under way in this process is
    /// waited for. Safe to repeat.
    /// </summary>
    /// <returns>The tables that may still hold such a row: the store did not answer for them, or a run of another process was changing them. Empty when every table is known to be clear.</returns>
    Task<IReadOnlyList<string>> WithdrawAsync(FormTypeRef type, IReadOnlyCollection<DocumentId> documents, CancellationToken cancellationToken = default);
}
