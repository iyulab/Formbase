using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Formbase.Core.Errors;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Schema;
using Microsoft.Extensions.AI;

namespace Formbase.SchemaIntelligence;

/// <summary>
/// LLM-backed <see cref="ISchemaProposer"/>: samples a form type's raw documents and asks a chat
/// model to propose a projection schema as a standard JSON Schema object. The model only ever
/// decides the shape — the table name derives from the form type, every proposed property must
/// appear in the sampled documents (a hallucinated field is rejected, not projected), and a
/// malformed proposal throws instead of being repaired. Returns null when there are no documents
/// to observe, which makes projection a no-op — the same "cannot propose" answer
/// <see cref="Formbase.Core.Projection.HintSchemaProposer"/> gives without hints.
/// </summary>
public sealed class LlmSchemaProposer : ISchemaProposer
{
    /// <summary>
    /// Upper bound on how many documents are shown to the model. Bounds the prompt: the earliest documents, and in
    /// place of the ones that add nothing, each later document that brought a key none of them holds. Deliberately
    /// not configurable until real usage shows the need.
    /// </summary>
    public const int SampleLimit = 20;

    private readonly IRawStore _rawStore;
    private readonly IChatClient _chatClient;
    private readonly ISchemaProposer? _declared;

    public LlmSchemaProposer(IRawStore rawStore, IChatClient chatClient)
    {
        _rawStore = rawStore;
        _chatClient = chatClient;
    }

    /// <summary>
    /// A proposer that answers beside a declaration, for composing with
    /// <see cref="Formbase.Core.Projection.DeclaredFirstSchemaProposer"/>: a proposed property whose name is a declared
    /// column's (ignoring case, as the stores do) or a key a declared column reads is left to the declaration before the
    /// proposal is checked, so nothing the model says about a declared field can refuse the whole proposal. What this
    /// proposes for such a form type is only what was never declared — null when that is nothing.
    /// </summary>
    /// <param name="rawStore">The documents the model is shown.</param>
    /// <param name="chatClient">The model.</param>
    /// <param name="declared">What answers for the declaration — the same proposer the composition puts first.</param>
    public LlmSchemaProposer(IRawStore rawStore, IChatClient chatClient, ISchemaProposer declared)
        : this(rawStore, chatClient)
    {
        ArgumentNullException.ThrowIfNull(declared);
        _declared = declared;
    }

    /// <summary>What one form type's stream has shown so far, and what the model last said of it.</summary>
    private sealed class Memo
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Observation Seen { get; set; } = new();

        public bool Has { get; set; }

        /// <summary>The documents the answer was given for, by their place in the stream.</summary>
        public IReadOnlyList<Watermark> Shown { get; set; } = [];

        public Claims Claimed { get; set; } = Claims.None;

        public IReadOnlyList<ColumnDef> Columns { get; set; } = [];
    }

    /// <summary>
    /// A form type's documents as far as they were read: which are shown to the model, the order keys first came in, and how
    /// many documents answered each key. Read once and brought forward, so a read of the shape costs only what was appended since.
    /// </summary>
    private sealed class Observation
    {
        private readonly List<(Watermark At, DocumentId Id, JsonElement Root)> _samples = new(SampleLimit);
        private readonly List<string> _keys = [];
        private readonly Dictionary<string, int> _answered = new(StringComparer.Ordinal);
        private int _objects;

        public Watermark ReadTo { get; private set; } = Watermark.Zero;

        public IReadOnlyList<Watermark> Shown => [.. _samples.Select(s => s.At)];

        public IReadOnlyList<DocumentId> SampleIds => [.. _samples.Select(s => s.Id)];

        public IReadOnlyList<JsonElement> Samples => [.. _samples.Select(s => s.Root)];

        /// <summary>
        /// The keys of the documents shown, in the order the stream first held them: column order must be deterministic from the
        /// raw stream, never from the model's output order — a reordered but otherwise identical proposal would change the
        /// schema fingerprint and trigger a spurious stale rebuild.
        /// </summary>
        public IReadOnlyList<string> ShownKeys => [.. _keys.Where(k => _samples.Any(s => s.Root.TryGetProperty(k, out _)))];

        /// <summary>Whether every document with fields answered <paramref name="key"/> with something other than null.</summary>
        public bool AlwaysAnswered(string key) => _answered.GetValueOrDefault(key) == _objects;

        public void Read(StoredDocument document)
        {
            ReadTo = document.Watermark;

            // A retirement carries no fields to observe. A superseded document still does: this observes the shapes the form
            // type has held, not only its current records, so it reads the stream as it comes rather than folding it. And only
            // an object has fields: a body of any other shape neither shows the model a structure nor earns a place among the
            // samples — and it is not sent to the model for nothing.
            if (document.Body is not { } body || body.Root is not { ValueKind: JsonValueKind.Object } root)
            {
                return;
            }

            _objects++;
            var answered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (_answered.TryAdd(property.Name, 0))
                {
                    _keys.Add(property.Name);
                }

                if (property.Value.ValueKind != JsonValueKind.Null && answered.Add(property.Name))
                {
                    _answered[property.Name]++;
                }
            }

            if (_samples.Count < SampleLimit)
            {
                _samples.Add((document.Watermark, document.Id, root));
            }
            else if (root.EnumerateObject().Any(p => !Shows(p.Name, except: -1))
                && Enumerable.Range(0, SampleLimit).Reverse().FirstOrDefault(i => AddsNothing(i, root), -1) is >= 0 and var spare)
            {
                _samples.RemoveAt(spare);
                _samples.Add((document.Watermark, document.Id, root));
            }
        }

        private bool Shows(string key, int except) =>
            _samples.Where((_, i) => i != except).Any(s => s.Root.TryGetProperty(key, out _));

        /// <summary>Whether every key of the sample at <paramref name="index"/> is still shown once <paramref name="arriving"/> stands in its place.</summary>
        private bool AddsNothing(int index, JsonElement arriving) =>
            _samples[index].Root.EnumerateObject().All(p => arriving.TryGetProperty(p.Name, out _) || Shows(p.Name, except: index));
    }

    private readonly ConcurrentDictionary<FormTypeRef, Memo> _memos = new();

    /// <summary>The column names and raw keys a declaration already holds.</summary>
    private sealed class Claims
    {
        // A column name is a store's, which compares names ignoring case; a raw key is a JSON key, compared as written.
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

        public static Claims None { get; } = new();

        public static Claims Of(TableSchema? declared)
        {
            if (declared is null)
            {
                return None;
            }

            var claims = new Claims();
            foreach (var column in declared.Columns)
            {
                claims._names.Add(column.Name);
                claims._keys.UnionWith(column.ExtractionKeys);
            }

            return claims;
        }

        public bool Hold(string property) => _names.Contains(property) || _keys.Contains(property);

        public bool SameAs(Claims other) => _names.SetEquals(other._names) && _keys.SetEquals(other._keys);
    }

    /// <remarks>
    /// Every read of a form type asks its proposer for the shape, so a proposer that asks the model each time puts a model call under every
    /// read — its latency, its outage, and the wobble of its answer in <c>required</c>, which changes the shape's fingerprint and
    /// reads as a stale projection. What the model says is a function of what it is shown: the sampled documents and the names a
    /// declaration beside it holds. Until one of those changes, its last answer stands, however many more documents are appended. What
    /// the documents themselves settle is not left to it: a column is required only while every document answers it, sampled or not. A
    /// failure is not an answer and is not kept. The memory is the instance's: a restart reads the stream and asks again.
    /// </remarks>
    public async Task<TableSchema?> ProposeAsync(FormTypeRef type, CancellationToken cancellationToken = default)
    {
        var head = await _rawStore.HeadAsync(type, cancellationToken).ConfigureAwait(false);
        var claimed = _declared is null
            ? Claims.None
            : Claims.Of(await _declared.ProposeAsync(type, cancellationToken).ConfigureAwait(false));
        var memo = _memos.GetOrAdd(type, static _ => new Memo());

        await memo.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReadOnAsync(type, memo.Seen, head, cancellationToken).ConfigureAwait(false);
            if (NeedsAsking() && await AnyErasedAsync(memo.Seen.SampleIds, cancellationToken).ConfigureAwait(false))
            {
                // Kept from before it was erased: what was taken out of the store is not sent to a model from memory.
                memo.Seen = new Observation();
                await ReadOnAsync(type, memo.Seen, head, cancellationToken).ConfigureAwait(false);
            }

            var keys = memo.Seen.ShownKeys;
            if (keys.Count == 0)
            {
                // Nothing to observe — no documents, or none with object bodies. Cannot propose.
                return null;
            }

            if (NeedsAsking())
            {
                var shown = memo.Seen.Shown;
                memo.Columns = await AskAsync(type, memo.Seen.Samples, keys, claimed, cancellationToken).ConfigureAwait(false);
                memo.Shown = shown;
                memo.Claimed = claimed;
                memo.Has = true;
            }

            return memo.Columns.Count == 0
                ? null
                : new TableSchema(type.Value, [.. memo.Columns.Select(c => c with { Nullable = c.Nullable || !memo.Seen.AlwaysAnswered(c.Name) })]);
        }
        finally
        {
            memo.Gate.Release();
        }

        bool NeedsAsking() => !memo.Has || !memo.Shown.SequenceEqual(memo.Seen.Shown) || !memo.Claimed.SameAs(claimed);
    }

    private async Task ReadOnAsync(FormTypeRef type, Observation seen, Watermark head, CancellationToken cancellationToken)
    {
        if (head > seen.ReadTo)
        {
            await foreach (var document in _rawStore.StreamAsync(type, seen.ReadTo, cancellationToken).ConfigureAwait(false))
            {
                seen.Read(document);
            }
        }
    }

    private async Task<bool> AnyErasedAsync(IReadOnlyList<DocumentId> samples, CancellationToken cancellationToken)
    {
        foreach (var id in samples)
        {
            if (await _rawStore.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Erasure: not null })
            {
                return true;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<ColumnDef>> AskAsync(
        FormTypeRef type, IReadOnlyList<JsonElement> samples, IReadOnlyList<string> keys, Claims claimed, CancellationToken cancellationToken)
    {
        ChatResponse response;
        try
        {
            response = await _chatClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, SystemPrompt),
                    new ChatMessage(ChatRole.User, BuildUserPrompt(type, samples)),
                ],
                new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any failure reaching the model — connection refused, timeout, auth, rate limit —
            // is translated here so callers see one engine-recognized failure mode instead of
            // whatever transport exception the chat client happens to throw.
            throw new SchemaProposerUnavailableException(type, ex);
        }

        return ParseProposal(response.Text, keys, claimed);
    }

    private const string SystemPrompt =
        """
        You infer a relational projection schema from sample JSON documents of one form type.
        Respond with a single JSON Schema (draft 2020-12) object and nothing else:
        {"type":"object","properties":{"<field>":{"type":"..."}},"required":["<field>", ...]}
        Rules:
        - Use only property names that appear in the samples. Never invent a property.
        - Allowed property types: "string" (optionally with "format":"date-time" or "format":"uuid"),
          "integer", "number", "boolean", "object", "array".
        - List a property in "required" only when every sample carries a non-null value for it.
        """;

    /// <summary>A sample as one line of JSON, written without the serializer's reflection path (Native AOT, trimmed hosts).</summary>
    private static string Compact(JsonElement sample)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            sample.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildUserPrompt(FormTypeRef type, IReadOnlyList<JsonElement> samples)
    {
        var prompt = new StringBuilder()
            .Append("Form type: ").Append(type.Value).Append('\n')
            .Append("Sample documents (").Append(samples.Count).Append("):\n");
        foreach (var sample in samples)
        {
            prompt.Append(Compact(sample)).Append('\n');
        }

        return prompt.ToString();
    }

    private static List<ColumnDef> ParseProposal(string text, IReadOnlyList<string> observedFields, Claims claimed)
    {
        JsonDocument proposal;
        try
        {
            proposal = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new SchemaProposalFormatException("The schema proposal is not valid JSON.", ex);
        }

        using (proposal)
        {
            var root = proposal.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                throw new SchemaProposalFormatException(
                    "The schema proposal is not a JSON Schema object with 'properties'.");
            }

            var required = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in requiredElement.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        required.Add(entry.GetString()!);
                    }
                }
            }

            var proposed = new Dictionary<string, ColumnDef>(StringComparer.Ordinal);
            // The stores name columns ignoring case, so two properties that differ only by case are one
            // column to them — the table could not be built (SQLite: "duplicate column name").
            var byFoldedName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var leftToDeclaration = false;
            foreach (var property in properties.EnumerateObject())
            {
                // Before any check: what is said about a name the declaration holds is never used.
                if (claimed.Hold(property.Name))
                {
                    leftToDeclaration = true;
                    continue;
                }

                if (!observedFields.Contains(property.Name))
                {
                    throw new SchemaProposalFormatException(
                        $"The proposal names a property '{property.Name}' that appears in no sampled document.");
                }

                // The same rule a declaration is held to: a column in the engine's namespace would sit
                // beside the engine's own columns, or replace one. Left out of the proposal it is merely
                // not projected, so only a proposed property is refused.
                if (DeclaredFieldName.IsReserved(property.Name))
                {
                    throw new SchemaProposalFormatException(
                        $"The proposal names a property '{property.Name}' that starts with '{DeclaredTableName.ReservedPrefix}', " +
                        "which the engine reserves for its own columns. Declare the field under another name, reading this key.");
                }

                if (!byFoldedName.TryAdd(property.Name, property.Name))
                {
                    throw new SchemaProposalFormatException(
                        $"The proposal names the properties '{byFoldedName[property.Name]}' and '{property.Name}', which differ only by case " +
                        "and would be one column in a store. Declare them under names that differ by more than case.");
                }

                proposed[property.Name] = new ColumnDef(
                    property.Name,
                    MapType(property.Name, property.Value),
                    Nullable: !required.Contains(property.Name));
            }

            if (proposed.Count == 0 && !leftToDeclaration)
            {
                throw new SchemaProposalFormatException("The proposal contains no properties.");
            }

            // Column order follows first observation in the samples, not the model's output order —
            // see Observation.ShownKeys.
            return [.. observedFields.Where(proposed.ContainsKey).Select(name => proposed[name])];
        }
    }

    private static ColumnType MapType(string name, JsonElement definition)
    {
        var type = definition.ValueKind == JsonValueKind.Object
            && definition.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;

        var format = definition.ValueKind == JsonValueKind.Object
            && definition.TryGetProperty("format", out var formatElement)
            && formatElement.ValueKind == JsonValueKind.String
                ? formatElement.GetString()
                : null;

        return (type, format) switch
        {
            ("string", "date-time") => ColumnType.Timestamp,
            ("string", "date") => ColumnType.Date,
            ("string", "uuid") => ColumnType.Uuid,
            ("string", _) => ColumnType.Text,
            ("integer", _) => ColumnType.Integer,
            ("number", _) => ColumnType.Decimal,
            ("boolean", _) => ColumnType.Boolean,
            ("object", _) or ("array", _) => ColumnType.Jsonb,
            _ => throw new SchemaProposalFormatException(
                $"Property '{name}' has unsupported JSON Schema type '{type ?? "(none)"}'."),
        };
    }
}
