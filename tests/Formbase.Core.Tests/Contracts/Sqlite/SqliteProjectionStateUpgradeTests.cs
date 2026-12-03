using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Sqlite;
using Microsoft.Data.Sqlite;

namespace Formbase.Core.Tests.Contracts.Sqlite;

/// <summary>
/// A file written before skips carried record keys. Its stamp must read back as not keyed and its skips
/// without keys — what tells the next projection to rebuild rather than bring the table forward on skips
/// it cannot attribute to a record — and the upgraded file must take keyed skips and deltas.
/// </summary>
public sealed class SqliteProjectionStateUpgradeTests : IDisposable
{
    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");
    private static readonly Guid OldSkipped = Guid.NewGuid();

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"formbase-state-upgrade-{Guid.NewGuid():N}.db");

    public SqliteProjectionStateUpgradeTests()
    {
        // The state tables exactly as the earlier version created them, holding one run with one skip.
        using var connection = new SqliteConnection($"Data Source={_path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            $$"""
            CREATE TABLE fb_projection_state (
                form_type          TEXT    PRIMARY KEY,
                watermark          INTEGER NOT NULL,
                table_name         TEXT    NOT NULL,
                schema_fingerprint TEXT    NOT NULL,
                verified           INTEGER NOT NULL
            );
            CREATE TABLE fb_projection_skips (
                form_type   TEXT    NOT NULL,
                ordinal     INTEGER NOT NULL,
                document_id TEXT    NOT NULL,
                reason      TEXT    NOT NULL,
                PRIMARY KEY (form_type, ordinal)
            );
            CREATE TABLE fb_projection_field_skips (
                form_type   TEXT    NOT NULL,
                ordinal     INTEGER NOT NULL,
                document_id TEXT    NOT NULL,
                field       TEXT    NOT NULL,
                reason      TEXT    NOT NULL,
                PRIMARY KEY (form_type, ordinal)
            );
            INSERT INTO fb_projection_state VALUES ('qc', 5, 'qc', 'fp-1', 1);
            INSERT INTO fb_projection_skips VALUES ('qc', 0, '{{OldSkipped:D}}', 'old reason');
            """;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_run_recorded_before_the_upgrade_reads_back_unkeyed()
    {
        using var database = new SqliteDatabase($"Data Source={_path}");
        var state = new SqliteProjectionState(database);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(new ProjectionStamp(new Watermark(5), "qc", "fp-1", Verified: true, SkipsCurrent: false));
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(new ProjectionSkip(DocumentId.From(OldSkipped), Kind: null, "old reason"));
    }

    [Fact]
    public async Task An_upgraded_file_takes_keyed_skips_and_deltas()
    {
        using var database = new SqliteDatabase($"Data Source={_path}");
        var state = new SqliteProjectionState(database);
        var keyed = new ProjectionSkip(DocumentId.New(), ProjectionSkipKind.ValueNotConvertible, "keyed", RecordKey.Create("a"));
        await state.SetProjectedAsync(Qc, new ProjectionStamp(new Watermark(6), "qc", "fp-1", SkipsCurrent: true), [keyed], [], TestContext.Current.CancellationToken);

        var applied = await state.ApplyProjectedDeltaAsync(Qc, new Watermark(6), new ProjectionStamp(new Watermark(8), "qc", "fp-1", SkipsCurrent: true), [RecordKey.Create("a")], [], [], [], TestContext.Current.CancellationToken);

        applied.Should().BeTrue();
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_keyed_run_recorded_before_kinds_reads_back_as_outdated_and_a_run_that_skipped_nothing_does_not()
    {
        var path = Path.Combine(Path.GetTempPath(), $"formbase-state-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = connection.CreateCommand();
                // The shape that kept record keys and no kinds: one run that skipped a document, one that
                // emptied a field, one that dropped nothing.
                command.CommandText =
                    $$"""
                    CREATE TABLE fb_projection_state (
                        form_type TEXT PRIMARY KEY, watermark INTEGER NOT NULL, table_name TEXT NOT NULL,
                        schema_fingerprint TEXT NOT NULL, verified INTEGER NOT NULL, skips_keyed INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE fb_projection_skips (
                        form_type TEXT NOT NULL, ordinal INTEGER NOT NULL, document_id TEXT NOT NULL, reason TEXT NOT NULL,
                        record_key TEXT NULL, PRIMARY KEY (form_type, ordinal));
                    CREATE TABLE fb_projection_field_skips (
                        form_type TEXT NOT NULL, ordinal INTEGER NOT NULL, document_id TEXT NOT NULL, field TEXT NOT NULL,
                        reason TEXT NOT NULL, record_key TEXT NULL, PRIMARY KEY (form_type, ordinal));
                    INSERT INTO fb_projection_state VALUES ('qc', 5, 'qc', 'fp-1', 1, 1), ('work', 5, 'work', 'fp-1', 1, 1), ('clean', 5, 'clean', 'fp-1', 1, 1);
                    INSERT INTO fb_projection_skips VALUES ('qc', 0, '{{OldSkipped:D}}', 'old reason', 'a');
                    INSERT INTO fb_projection_field_skips VALUES ('work', 0, '{{OldSkipped:D}}', 'qty', 'old reason', NULL);
                    """;
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            using var database = new SqliteDatabase($"Data Source={path}");
            var state = new SqliteProjectionState(database);

            (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.SkipsCurrent.Should().BeFalse("its skip has no kind, so the next projection rebuilds");
            (await state.GetAsync(FormTypeRef.Create("work"), TestContext.Current.CancellationToken))!.SkipsCurrent.Should().BeFalse("its field skip has no kind");
            (await state.GetAsync(FormTypeRef.Create("clean"), TestContext.Current.CancellationToken))!.SkipsCurrent.Should().BeTrue("there is nothing to record again");
            (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should()
                .Equal(new ProjectionSkip(DocumentId.From(OldSkipped), Kind: null, "old reason", RecordKey.Create("a")));
        }
        finally
        {
            TemporarySqliteFile.ClearPool($"Data Source={path}");
            File.Delete(path);
        }
    }

    public void Dispose()
    {
        TemporarySqliteFile.ClearPool($"Data Source={_path}");
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Another test's pool may still hold it; the temp directory is the OS's to clean.
            }
        }
    }
}
