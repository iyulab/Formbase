using Formbase.Core.Errors;
using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.SchemaIntelligence;
using Microsoft.Extensions.AI;

namespace Formbase.Core.Tests.Projection;

/// <summary>The LLM-backed proposer against the shared port contract (P3-1 acceptance criterion).</summary>
public sealed class LlmSchemaProposerContractTests : SchemaProposerContract
{
    private const string CanonicalProposal =
        """{"type":"object","properties":{"lot":{"type":"string"},"qty":{"type":"integer"}},"required":["lot"]}""";

    protected override Task<ISchemaProposer> CreateWithNoKnowledgeAsync() =>
        Task.FromResult<ISchemaProposer>(new LlmSchemaProposer(
            new InMemoryRawStore(),
            new ScriptedChatClient(CanonicalProposal)));

    protected override async Task<ISchemaProposer> CreateKnowingLotAndQtyAsync()
    {
        var raw = new InMemoryRawStore();
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1","qty":10}"""));
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-2"}"""));
        return new LlmSchemaProposer(raw, new ScriptedChatClient(CanonicalProposal));
    }
}

public class LlmSchemaProposerTests
{
    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");

    private static async Task<InMemoryRawStore> RawWith(params string[] documents)
    {
        var raw = new InMemoryRawStore();
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        foreach (var json in documents)
        {
            await intake.AcceptAsync(Qc, DocumentBody.Parse(json));
        }

        return raw;
    }

    [Fact]
    public async Task Maps_every_supported_json_schema_type()
    {
        var raw = await RawWith(
            """{"name":"a","count":1,"ratio":0.5,"ok":true,"at":"2026-07-22T00:00:00Z","id":"6f9619ff-8b86-d011-b42d-00c04fc964ff","meta":{},"tags":[]}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """
            {"type":"object","properties":{
              "name":{"type":"string"},
              "count":{"type":"integer"},
              "ratio":{"type":"number"},
              "ok":{"type":"boolean"},
              "at":{"type":"string","format":"date-time"},
              "id":{"type":"string","format":"uuid"},
              "meta":{"type":"object"},
              "tags":{"type":"array"}
            },"required":["name"]}
            """));

        var schema = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        schema!.Columns.Select(c => c.Type).Should().Equal(
            ColumnType.Text, ColumnType.Integer, ColumnType.Decimal, ColumnType.Boolean,
            ColumnType.Timestamp, ColumnType.Uuid, ColumnType.Jsonb, ColumnType.Jsonb);
    }

    [Fact]
    public async Task A_hallucinated_property_is_rejected_not_projected()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"},"invented":{"type":"string"}},"required":[]}"""));

        var act = () => proposer.ProposeAsync(Qc);

        (await act.Should().ThrowAsync<SchemaProposalFormatException>())
            .WithMessage("*invented*");
    }

    [Fact]
    public async Task A_proposed_property_in_the_engines_reserved_namespace_fails_loud()
    {
        // A document key that matches an engine column would project into one beside it (or over it).
        // The declaration refuses such a name; inference has to say the same instead of building the table.
        var raw = await RawWith("""{"lot":"L-1","fb_record_key":"x"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"},"fb_record_key":{"type":"string"}},"required":[]}"""));

        var act = () => proposer.ProposeAsync(Qc);

        (await act.Should().ThrowAsync<SchemaProposalFormatException>())
            .WithMessage("*fb_record_key*fb_*");
    }

    [Fact]
    public async Task A_reserved_key_the_model_leaves_out_is_simply_not_projected()
    {
        var raw = await RawWith("""{"lot":"L-1","fb_record_key":"x"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"}},"required":[]}"""));

        var schema = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        schema!.Columns.Select(c => c.Name).Should().Equal(["lot"]);
    }

    [Fact]
    public async Task Two_proposed_properties_that_differ_only_by_case_fail_loud()
    {
        // The stores name columns ignoring case (SQLite: "duplicate column name"), so the table cannot be built.
        var raw = await RawWith("""{"Qty":1,"qty":2}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"Qty":{"type":"integer"},"qty":{"type":"integer"}},"required":[]}"""));

        var act = () => proposer.ProposeAsync(Qc);

        (await act.Should().ThrowAsync<SchemaProposalFormatException>())
            .WithMessage("*Qty*qty*");
    }

    /// <summary>
    /// Every read of a form type asks the proposer for its shape, so a proposer that asks the model each time puts a model call (and the
    /// model's outage, and its answer's wobble in <c>required</c>) under every read. What it proposes is a function of the documents it
    /// observed: until another is appended, it is the same shape, and is not asked for again.
    /// </summary>
    [Fact]
    public async Task The_same_documents_are_proposed_for_once_not_on_every_read()
    {
        var raw = new InMemoryRawStore();
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);
        var model = new ScriptedChatClient("""{"type":"object","properties":{"lot":{"type":"string"}},"required":["lot"]}""");
        var proposer = new LlmSchemaProposer(raw, model);

        var first = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);
        var second = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);
        var third = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        model.Calls.Should().Be(1);
        second.Should().BeEquivalentTo(first);
        third.Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task A_document_appended_since_asks_the_model_again()
    {
        var raw = new InMemoryRawStore();
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-1"}"""), cancellationToken: TestContext.Current.CancellationToken);
        var model = new ScriptedChatClient("""{"type":"object","properties":{"lot":{"type":"string"}},"required":[]}""");
        var proposer = new LlmSchemaProposer(raw, model);
        await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-2","qty":3}"""), cancellationToken: TestContext.Current.CancellationToken);
        await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        model.Calls.Should().Be(2, "a new document may bring a field the earlier proposal never saw");
    }

    /// <summary>The documents shown are held between questions; one erased meanwhile must not reach the model with the next.</summary>
    [Fact]
    public async Task An_erased_document_is_not_shown_to_the_model_again()
    {
        var raw = new InMemoryRawStore();
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        var erased = await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"SECRET-1"}"""), cancellationToken: TestContext.Current.CancellationToken);
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-2"}"""), cancellationToken: TestContext.Current.CancellationToken);
        var model = new ScriptedChatClient("""{"type":"object","properties":{"lot":{"type":"string"}},"required":[]}""");
        var proposer = new LlmSchemaProposer(raw, model);
        await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);
        string.Concat(model.LastMessages.Select(m => m.Text)).Should().Contain("SECRET-1");

        await raw.EraseAsync(Qc, ErasureTarget.Of(erased), "asked to", TestContext.Current.CancellationToken);
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-3","qty":3}"""), cancellationToken: TestContext.Current.CancellationToken);
        await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        model.Calls.Should().Be(2);
        string.Concat(model.LastMessages.Select(m => m.Text)).Should().Contain("L-3").And.Contain("L-2").And.NotContain("SECRET-1");
    }

    [Fact]
    public async Task A_failed_proposal_is_not_remembered()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var model = new FlakyChatClient("""{"type":"object","properties":{"lot":{"type":"string"}},"required":[]}""");
        var proposer = new LlmSchemaProposer(raw, model);

        var down = () => proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);
        await down.Should().ThrowAsync<SchemaProposerUnavailableException>();
        var up = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        up.Should().NotBeNull("the model came back, and a failure is not an answer to keep");
    }

    [Fact]
    public async Task A_non_json_reply_fails_loud()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient("Sure! Here is the schema:"));

        var act = () => proposer.ProposeAsync(Qc);

        await act.Should().ThrowAsync<SchemaProposalFormatException>();
    }

    [Fact]
    public async Task An_unsupported_type_fails_loud()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"tuple"}},"required":[]}"""));

        var act = () => proposer.ProposeAsync(Qc);

        (await act.Should().ThrowAsync<SchemaProposalFormatException>())
            .WithMessage("*tuple*");
    }

    [Fact]
    public async Task The_table_name_comes_from_the_form_type_not_the_model()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","title":"drop table students","properties":{"lot":{"type":"string"}},"required":[]}"""));

        var schema = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        schema!.TableName.Should().Be("qc");
    }

    [Fact]
    public async Task Column_order_follows_the_samples_not_the_models_output_order()
    {
        var raw = await RawWith("""{"lot":"L-1","qty":10}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"qty":{"type":"integer"},"lot":{"type":"string"}},"required":["lot"]}"""));

        var schema = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        schema!.Columns.Select(c => c.Name).Should().Equal(["lot", "qty"],
            "a reordered but otherwise identical proposal must not change the schema fingerprint");
    }

    [Fact]
    public async Task The_projector_accepts_the_llm_proposer_unchanged()
    {
        var raw = await RawWith("""{"lot":"L-1","qty":10}""", """{"lot":"L-2"}""");
        var proposer = new LlmSchemaProposer(raw, new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"},"qty":{"type":"integer"}},"required":["lot"]}"""));
        var store = new InMemoryProjectionStore();
        var projector = new Projector(raw, proposer, store, new InMemoryProjectionState());

        var result = await projector.ProjectAsync(Qc, TestContext.Current.CancellationToken);

        result.Projected.Should().BeTrue("swapping the schema intelligence must never touch the core");
        result.Inserted.Should().Be(2);
        result.AbsentFieldCounts.Should().Equal(new Dictionary<string, int> { ["qty"] = 1 });
        (await store.QueryAsync("qc", QuerySpec.All, TestContext.Current.CancellationToken)).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_unreachable_chat_client_fails_as_a_recognized_engine_error()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ThrowingChatClient(
            new HttpRequestException("No connection could be made")));

        var act = () => proposer.ProposeAsync(Qc);

        var thrown = await act.Should().ThrowAsync<SchemaProposerUnavailableException>();
        thrown.Which.FormType.Should().Be(Qc);
        thrown.Which.InnerException.Should().BeOfType<HttpRequestException>(
            "the original transport failure must still be inspectable, not replaced");
    }

    [Fact]
    public async Task Cancellation_from_the_chat_client_is_not_wrapped()
    {
        var raw = await RawWith("""{"lot":"L-1"}""");
        var proposer = new LlmSchemaProposer(raw, new ThrowingChatClient(
            new OperationCanceledException()));

        var act = () => proposer.ProposeAsync(Qc);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "cancellation is a caller-driven signal, not a proposer failure");
    }

    // A body that is not an object has no fields to observe. It must neither take one of the bounded sample places nor
    // be sent to the model, which would be handing it a document that cannot inform the structure it is asked for.
    [Fact]
    public async Task A_body_that_is_not_an_object_is_neither_sampled_nor_sent_to_the_model()
    {
        var raw = await RawWith("[1,2,3]", """{"lot":"L-1"}""", "\"plain text\"", "42");
        var client = new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"}},"required":["lot"]}""");

        await new LlmSchemaProposer(raw, client).ProposeAsync(Qc, TestContext.Current.CancellationToken);

        var prompt = client.LastMessages.Should().ContainSingle(m => m.Role == ChatRole.User).Subject.Text;
        prompt.Should().Contain("Sample documents (1)");
        prompt.Should().NotContain("[1,2,3]").And.NotContain("plain text");
    }

    [Fact]
    public async Task Sampling_is_bounded()
    {
        var documents = Enumerable.Range(1, LlmSchemaProposer.SampleLimit + 15)
            .Select(i => $$"""{"lot":"L-{{i}}"}""")
            .ToArray();
        var raw = await RawWith(documents);
        var client = new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"}},"required":["lot"]}""");

        await new LlmSchemaProposer(raw, client).ProposeAsync(Qc, TestContext.Current.CancellationToken);

        var prompt = client.LastMessages.Should().ContainSingle(m => m.Role == ChatRole.User).Subject.Text;
        prompt.Should().Contain($"Sample documents ({LlmSchemaProposer.SampleLimit})");
        prompt.Should().NotContain($"L-{LlmSchemaProposer.SampleLimit + 1}",
            "documents past the sample bound must not reach the prompt");
    }

    /// <summary>
    /// A form grows: a field nobody filled in the first documents must be shown to the model once a document brings it, or it is
    /// never proposed however many documents hold it.
    /// </summary>
    [Fact]
    public async Task A_field_that_first_appears_past_the_sample_bound_is_shown_and_proposed()
    {
        var early = Enumerable.Range(1, LlmSchemaProposer.SampleLimit + 5).Select(i => $$"""{"lot":"L-{{i}}"}""");
        var raw = await RawWith([.. early, """{"lot":"L-LATE","moisture":1.5}"""]);
        var client = new ScriptedChatClient(
            """{"type":"object","properties":{"lot":{"type":"string"},"moisture":{"type":"number"}},"required":["lot","moisture"]}""");

        var schema = await new LlmSchemaProposer(raw, client).ProposeAsync(Qc, TestContext.Current.CancellationToken);

        schema!.Columns.Select(c => (c.Name, c.Nullable)).Should().Equal(("lot", false), ("moisture", true));
        var prompt = client.LastMessages.Should().ContainSingle(m => m.Role == ChatRole.User).Subject.Text;
        prompt.Should().Contain("L-LATE").And.Contain($"Sample documents ({LlmSchemaProposer.SampleLimit})");
        prompt.Should().Contain("L-1\"").And.NotContain($"L-{LlmSchemaProposer.SampleLimit}\"", "the latest sample that adds no key gives up its place");
    }

    /// <summary>A sample that alone shows a key keeps its place, whatever arrives.</summary>
    [Fact]
    public async Task A_sample_that_alone_shows_a_key_is_not_displaced()
    {
        var each = Enumerable.Range(1, LlmSchemaProposer.SampleLimit).Select(i => $$"""{"f{{i}}":1}""");
        var raw = await RawWith([.. each, """{"late":1}"""]);
        var client = new ScriptedChatClient("""{"type":"object","properties":{"f1":{"type":"integer"}},"required":[]}""");

        await new LlmSchemaProposer(raw, client).ProposeAsync(Qc, TestContext.Current.CancellationToken);

        var prompt = client.LastMessages.Should().ContainSingle(m => m.Role == ChatRole.User).Subject.Text;
        prompt.Should().Contain($"\"f{LlmSchemaProposer.SampleLimit}\"").And.NotContain("late");
    }

    /// <summary>Past the bound a document with nothing new changes nothing the model is shown, so it is not asked — and only the new document is read.</summary>
    [Fact]
    public async Task A_document_that_shows_the_model_nothing_new_does_not_ask_it_again()
    {
        var raw = await RawWith([.. Enumerable.Range(1, LlmSchemaProposer.SampleLimit).Select(i => $$"""{"lot":"L-{{i}}"}""")]);
        var intake = new IntakeService(raw, new InMemoryFieldHintSource());
        var client = new ScriptedChatClient("""{"type":"object","properties":{"lot":{"type":"string"}},"required":["lot"]}""");
        var proposer = new LlmSchemaProposer(raw, client);
        var before = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":"L-MORE"}"""), cancellationToken: TestContext.Current.CancellationToken);
        var same = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);
        await intake.AcceptAsync(Qc, DocumentBody.Parse("""{"lot":null}"""), cancellationToken: TestContext.Current.CancellationToken);
        var loosened = await proposer.ProposeAsync(Qc, TestContext.Current.CancellationToken);

        client.Calls.Should().Be(1);
        same.Should().BeEquivalentTo(before);
        before!.Columns.Single().Nullable.Should().BeFalse();
        loosened!.Columns.Single().Nullable.Should().BeTrue("a document answers the field with null, sampled or not");
    }
}

/// <summary>
/// An <see cref="IChatClient"/> that replies with a fixed script and records what it was asked —
/// the deterministic stand-in that lets the proposer's parsing, validation and prompting be pinned
/// without a live model.
/// </summary>
internal sealed class ScriptedChatClient(string reply) : IChatClient
{
    public IReadOnlyList<ChatMessage> LastMessages { get; private set; } = [];

    /// <summary>How many times the model was asked.</summary>
    public int Calls { get; private set; }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls++;
        LastMessages = [.. messages];
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The proposer never streams.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>An <see cref="IChatClient"/> stand-in for a model that cannot be reached at all.</summary>
internal sealed class ThrowingChatClient(Exception toThrow) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw toThrow;

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The proposer never streams.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>A model that is unreachable on the first call and answers on the next ones.</summary>
internal sealed class FlakyChatClient(string reply) : IChatClient
{
    private int _calls;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        _calls++ == 0
            ? throw new HttpRequestException("connection refused")
            : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The proposer never streams.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
