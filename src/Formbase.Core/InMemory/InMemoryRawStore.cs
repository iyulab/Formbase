using System.Runtime.CompilerServices;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;

namespace Formbase.Core.InMemory;

/// <summary>
/// In-process, append-only <see cref="IRawStore"/>. Serves as both the reference implementation
/// (against which the raw-store contract is defined) and a usable single-process store.
/// Watermarks are globally monotonic, giving a total append order across all form types.
/// </summary>
public sealed class InMemoryRawStore : IRawStore
{
    private readonly Lock _gate = new();
    private readonly List<StoredDocument> _log = [];
    private readonly Dictionary<DocumentId, StoredDocument> _byId = [];
    private readonly TimeProvider _clock;
    private long _sequence;

    public InMemoryRawStore(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public Task<StoredDocument> AppendAsync(FormTypeRef type, DocumentId id, DocumentBody body, RecordKey? key = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Task.FromResult(Append(type, id, body, key));
    }

    public Task<StoredDocument> RetireAsync(FormTypeRef type, DocumentId id, RecordKey key, CancellationToken cancellationToken = default)
        => Task.FromResult(Append(type, id, body: null, key));

    public Task<StoredDocument> AppendAsync(FormTypeRef type, RawAppend append, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(append);
        return Task.FromResult(Append(type, append.Id, append.Body, append.Key, append.DeclarationSeq));
    }

    public Task<IReadOnlyList<StoredDocument>> AppendManyAsync(FormTypeRef type, IReadOnlyList<RawAppend> appends, CancellationToken cancellationToken = default)
    {
        var distinct = RawAppend.Distinct(type, appends);
        lock (_gate)
        {
            // Every check before the first write, so a refused batch leaves nothing behind.
            foreach (var append in distinct)
            {
                if (_byId.TryGetValue(append.Id, out var held))
                {
                    append.EnsureRepeats(type, held);
                }
            }

            var appendedAt = _clock.GetUtcNow();
            foreach (var append in distinct)
            {
                if (!_byId.ContainsKey(append.Id))
                {
                    var stored = new StoredDocument(append.Id, type, append.Body, new Watermark(++_sequence), appendedAt, append.Key, append.DeclarationSeq);
                    _log.Add(stored);
                    _byId[append.Id] = stored;
                }
            }

            IReadOnlyList<StoredDocument> result = appends.Select(append => _byId[append.Id]).ToArray();
            return Task.FromResult(result);
        }
    }

    private StoredDocument Append(FormTypeRef type, DocumentId id, DocumentBody? body, RecordKey? key, int? declarationSeq = null)
    {
        lock (_gate)
        {
            // Idempotent by id: re-appending a known id returns the original, first-written document.
            if (_byId.TryGetValue(id, out var existing))
            {
                return existing;
            }

            var stored = new StoredDocument(id, type, body, new Watermark(++_sequence), _clock.GetUtcNow(), key, declarationSeq);
            _log.Add(stored);
            _byId[id] = stored;
            return stored;
        }
    }

    public Task<IReadOnlyList<StoredDocument>> EraseAsync(FormTypeRef type, ErasureTarget target, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            var erasure = new DocumentErasure(_clock.GetUtcNow(), reason);
            var erased = new List<StoredDocument>();
            for (var i = 0; i < _log.Count; i++)
            {
                if (_log[i].Type != type || _log[i].IsRetirement || !target.Covers(_log[i]))
                {
                    continue;
                }

                if (_log[i].Erasure is null)
                {
                    _log[i] = _log[i] with { Body = null, Erasure = erasure };
                    _byId[_log[i].Id] = _log[i];
                }

                erased.Add(_log[i]);
            }

            return Task.FromResult<IReadOnlyList<StoredDocument>>(erased);
        }
    }

    public Task<StoredDocument?> GetAsync(DocumentId id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _byId.TryGetValue(id, out var stored);
            return Task.FromResult(stored);
        }
    }

    public async IAsyncEnumerable<StoredDocument> StreamAsync(FormTypeRef type, Watermark after, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        List<StoredDocument> snapshot;
        lock (_gate)
        {
            snapshot = _log.Where(d => d.Type == type && d.Watermark > after).ToList();
        }

        foreach (var stored in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return stored;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<Watermark> HeadAsync(FormTypeRef type, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var head = _log
                .Where(d => d.Type == type)
                .Select(d => d.Watermark)
                .DefaultIfEmpty(Watermark.Zero)
                .Max();
            return Task.FromResult(head);
        }
    }
}
