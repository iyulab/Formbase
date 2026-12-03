using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Tests.Contracts;
using Formbase.Postgres;

namespace Formbase.Core.Tests.Live.Postgres;

/// <summary>
/// Runs the projection-state contract against a real PostgreSQL. Each test gets a fresh schema so no
/// row survives from a neighbor. Requires Docker (category: Live.Postgres).
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Live.Postgres")]
public sealed class PostgresProjectionStateLiveContractTests : ProjectionStateContractTests
{
    private readonly PostgresFixture _fixture;

    public PostgresProjectionStateLiveContractTests(PostgresFixture fixture) => _fixture = fixture;

    protected override IProjectionState CreateState()
        => new PostgresProjectionState(_fixture.DataSource, "fb_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task A_run_recorded_before_kinds_reads_back_as_outdated_after_the_upgrade()
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = "fb_" + Guid.NewGuid().ToString("N");
        var (qc, clean) = (FormTypeRef.Create("qc"), FormTypeRef.Create("clean"));
        var stamp = new ProjectionStamp(new Watermark(5), "qc", "fp-1", SkipsCurrent: true);
        var skip = new ProjectionSkip(DocumentId.New(), ProjectionSkipKind.ValueNotConvertible, "old reason", RecordKey.Create("a"), "qty");
        using (var earlier = new PostgresProjectionState(_fixture.DataSource, schema))
        {
            await earlier.SetProjectedAsync(qc, stamp, [skip], [], ct);
            await earlier.SetProjectedAsync(clean, stamp, [], [], ct);
        }

        // Back to the columns the version before kinds had.
        await using (var command = _fixture.DataSource.CreateCommand(
            $"""
            ALTER TABLE "{schema}".projection_skips DROP COLUMN kind, DROP COLUMN field, DROP COLUMN section_row;
            ALTER TABLE "{schema}".projection_field_skips DROP COLUMN kind, DROP COLUMN section_row;
            """))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        using var upgraded = new PostgresProjectionState(_fixture.DataSource, schema);

        (await upgraded.GetAsync(qc, ct))!.SkipsCurrent.Should().BeFalse("its skip has no kind, so the next projection rebuilds");
        (await upgraded.GetAsync(clean, ct))!.SkipsCurrent.Should().BeTrue("there is nothing to record again");
        (await upgraded.GetSkipsAsync(qc, ct)).Should().Equal(skip with { Kind = null, Field = null });
    }
}
