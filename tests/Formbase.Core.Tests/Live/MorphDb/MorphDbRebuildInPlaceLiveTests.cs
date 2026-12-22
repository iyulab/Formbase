using Formbase.Core.InMemory;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.MorphDb;
using MorphDB.Client.Models;

namespace Formbase.Core.Tests.Live.MorphDb;

/// <summary>
/// A rebuild refreshes a MorphDB table in place: the columns follow the declaration and the rows stay until
/// the rebuild writes them again, and the table stays the same table — so a row-level security policy bound to it survives. Dropping and
/// recreating it removed the policy without a word and left every row readable. Requires Docker
/// (category: Live).
/// </summary>
[Collection(MorphDbCollection.Name)]
[Trait("Category", "Live.MorphDb")]
public sealed class MorphDbRebuildInPlaceLiveTests(MorphDbFixture fixture)
{
    private static TableSchema Schema(string table, params ColumnDef[] columns) =>
        new(table, [.. ProjectionSystemColumns.All, .. columns], Indexes: [new IndexDef(["inspector"])]);

    private async Task<TableInfo> ProjectedWithPolicyAsync(string table)
    {
        var client = fixture.CreateClient();
        var store = new MorphDbProjectionStore(client);
        await store.ShapeTableAsync(Schema(table,
            new ColumnDef("inspector", ColumnType.Text, Nullable: true),
            new ColumnDef("result", ColumnType.Text, Nullable: true)), Ct);
        await client.Data.InsertAsync(table, new Dictionary<string, object?>
        {
            [ProjectionSystemColumns.DocumentId] = Guid.NewGuid(),
            [ProjectionSystemColumns.Watermark] = 1L,
            [ProjectionSystemColumns.Record] = "r1",
            ["inspector"] = "alice",
            ["result"] = "pass",
        }, Ct);
        await client.Security.CreatePolicyAsync(new CreateSecurityPolicyRequest
        {
            Name = "own_rows",
            TableName = table,
            PolicyType = PolicyType.Select,
            Expression = "inspector = {{user_id}}",
        }, Ct);
        return (await client.Schema.GetTableAsync(table, Ct))!;
    }

    [Fact]
    public async Task A_rebuild_keeps_the_table_and_the_policy_bound_to_it_and_brings_the_columns_to_the_declaration()
    {
        var table = $"rb_{Guid.NewGuid():N}"[..20];
        var before = await ProjectedWithPolicyAsync(table);
        var client = fixture.CreateClient();

        // The declaration changes: a column is added, one changes type, one is kept as it was.
        await new MorphDbProjectionStore(client).ShapeTableAsync(Schema(table,
            new ColumnDef("inspector", ColumnType.Text, Nullable: true),
            new ColumnDef("result", ColumnType.Integer, Nullable: true),
            new ColumnDef("note", ColumnType.Text, Nullable: true)), Ct);

        var after = (await client.Schema.GetTableAsync(table, Ct))!;
        after.Id.Should().Be(before.Id, "the table is refreshed, not replaced");
        after.Columns.Single(c => c.Name == "inspector").Id.Should().Be(before.Columns.Single(c => c.Name == "inspector").Id,
            "a column whose shape is unchanged is kept, so a policy naming it keeps naming it");
        after.Columns.Single(c => c.Name == "result").Type.Should().Be("biginteger");
        after.Columns.Should().Contain(c => c.Name == "note");
        after.Indexes.Where(i => i.Name.StartsWith("fb_dx_", StringComparison.Ordinal)).Select(i => string.Join(',', i.Columns))
            .Should().Equal("inspector");
        (await client.Security.GetPoliciesAsync(table, Ct)).Select(p => p.Name).Should().Equal("own_rows");
        var row = (await client.Data.QueryAsync(table, new QueryRequest(), Ct)).Data.Should().ContainSingle(
            "the rows stay until the rebuild writes them again, so a reader never finds the table empty").Subject;
        row.Data["inspector"]!.ToString().Should().Be("alice", "a column whose shape is unchanged keeps its values");
        (row.Data.TryGetValue("result", out var result) ? result : null).Should().BeNull("a retyped column is empty until its row is written again");
    }

    [Fact]
    public async Task A_rebuild_that_would_change_the_column_a_policy_names_fails_rather_than_open_the_table()
    {
        var table = $"rp_{Guid.NewGuid():N}"[..20];
        await ProjectedWithPolicyAsync(table);
        var client = fixture.CreateClient();

        var act = () => new MorphDbProjectionStore(client).ShapeTableAsync(Schema(table,
            new ColumnDef("inspector", ColumnType.Integer, Nullable: true),
            new ColumnDef("result", ColumnType.Text, Nullable: true)), Ct);

        await act.Should().ThrowAsync<Exception>();
        (await client.Security.GetPoliciesAsync(table, Ct)).Select(p => p.Name).Should().Equal(
            ["own_rows"], "the policy is still there: the table did not become readable");
    }

    /// <summary>
    /// The rows a table holds from another form type are not the new owner's: its rebuild removes them, and
    /// only then can MorphDB hold a column they have no value in to being required.
    /// </summary>
    [Fact]
    public async Task A_table_another_form_type_left_holds_only_the_records_of_the_one_that_takes_it()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (former, taker, table) = (FormTypeRef.Create($"former_{suffix}"), FormTypeRef.Create($"taker_{suffix}"), $"handed_{suffix}");
        var raw = new InMemoryRawStore();
        var hints = new InMemoryFieldHintSource();
        var store = new MorphDbProjectionStore(fixture.CreateClient());
        var projector = new Projector(raw, new HintSchemaProposer(hints), store, new InMemoryProjectionState());
        hints.Declare(new FormTypeHints(former, table, [new FieldHint("lot", ColumnType.Text)]));
        for (var i = 0; i < 1_200; i++)
        {
            await raw.AppendAsync(former, DocumentId.New(), DocumentBody.Parse($$"""{"lot":"F-{{i}}"}"""), i % 2 == 0 ? null : RecordKey.Create($"k{i}"), Ct);
        }

        await projector.ProjectAsync(former, Ct);
        hints.Declare(new FormTypeHints(former, table + "_moved", [new FieldHint("lot", ColumnType.Text)]));
        await projector.ProjectAsync(former, Ct);

        hints.Declare(new FormTypeHints(taker, table, [new FieldHint("lot", ColumnType.Text), new FieldHint("site", ColumnType.Text, Nullable: false)]));
        await raw.AppendAsync(taker, DocumentId.New(), DocumentBody.Parse("""{"lot":"T-0","site":"S"}"""), null, Ct);
        await raw.AppendAsync(taker, DocumentId.New(), DocumentBody.Parse("""{"lot":"T-1","site":"S"}"""), RecordKey.Create("k1"), Ct);
        await projector.ProjectAsync(taker, Ct);

        (await store.QueryAsync(table, QuerySpec.All, Ct)).Select(row => row["lot"]).Should().BeEquivalentTo(["T-0", "T-1"]);
        (await fixture.CreateClient().Schema.GetTableAsync(table, Ct))!.Columns.Single(c => c.Name == "site").Nullable.Should().BeFalse();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
