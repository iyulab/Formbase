using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;

namespace Formbase.Core.Tests.Contracts;

/// <summary>
/// The behavioral contract every <see cref="IProjectionState"/> must honor. Runs against any
/// implementation supplied by <see cref="CreateState"/>, so the in-memory reference and the durable
/// Postgres adapter are held to the same guarantees.
/// </summary>
public abstract class ProjectionStateContractTests
{
    protected abstract IProjectionState CreateState();

    private static readonly FormTypeRef Qc = FormTypeRef.Create("qc");
    private static readonly FormTypeRef Work = FormTypeRef.Create("work");
    private const ProjectionSkipKind Mismatch = ProjectionSkipKind.ValueNotConvertible;

    private static ProjectionStamp Stamp(long watermark, string tableName = "qc", string fingerprint = "fp-1")
        => new(new Watermark(watermark), tableName, fingerprint);

    [Fact]
    public async Task Unprojected_form_type_has_no_stamp()
    {
        var state = CreateState();

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Set_then_get_returns_the_recorded_stamp_whole()
    {
        var state = CreateState();

        await state.SetProjectedAsync(Qc, Stamp(7, tableName: "quality_checks", fingerprint: "fp-abc"), [], [], TestContext.Current.CancellationToken);

        var stamp = await state.GetAsync(Qc, TestContext.Current.CancellationToken);
        stamp.Should().Be(new ProjectionStamp(new Watermark(7), "quality_checks", "fp-abc"));
    }

    [Fact]
    public async Task Clear_forgets_the_stamp()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);

        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Clearing_a_form_type_that_was_never_projected_is_a_no_op()
    {
        var state = CreateState();

        var act = () => state.ClearAsync(Qc);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Setting_again_replaces_the_stamp_rather_than_adding_one()
    {
        var state = CreateState();

        await state.SetProjectedAsync(Qc, Stamp(7, fingerprint: "fp-old"), [], [], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Qc, Stamp(9, fingerprint: "fp-new"), [], [], TestContext.Current.CancellationToken);

        // A second row for the same form type would make the read ambiguous; the write is an upsert.
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(9, fingerprint: "fp-new"));
    }

    [Fact]
    public async Task Form_types_keep_independent_stamps()
    {
        var state = CreateState();

        await state.SetProjectedAsync(Qc, Stamp(7, tableName: "qc"), [], [], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Work, Stamp(3, tableName: "work"), [], [], TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(7, tableName: "qc"));
        (await state.GetAsync(Work, TestContext.Current.CancellationToken)).Should().Be(Stamp(3, tableName: "work"));
    }

    [Fact]
    public async Task Clearing_one_form_type_leaves_the_others_alone()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Work, Stamp(3, tableName: "work"), [], [], TestContext.Current.CancellationToken);

        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
        (await state.GetAsync(Work, TestContext.Current.CancellationToken)).Should().Be(Stamp(3, tableName: "work"));
    }

    [Fact]
    public async Task A_recorded_stamp_is_verified()
    {
        var state = CreateState();

        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeTrue("a completed projection records verified integrity");
    }

    [Fact]
    public async Task Marking_unverified_flips_the_stamp_without_forgetting_it()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);

        await state.MarkUnverifiedAsync(Qc, TestContext.Current.CancellationToken);

        var stamp = await state.GetAsync(Qc, TestContext.Current.CancellationToken);
        stamp!.Verified.Should().BeFalse();
        stamp.Watermark.Should().Be(new Watermark(7), "the mark changes integrity, not what was recorded");
    }

    [Fact]
    public async Task Marking_an_unprojected_form_type_unverified_is_a_no_op()
    {
        var state = CreateState();

        await state.MarkUnverifiedAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull("nothing was projected, so there is nothing to distrust");
    }

    [Fact]
    public async Task Re_setting_a_projection_restores_verified()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.MarkUnverifiedAsync(Qc, TestContext.Current.CancellationToken);

        await state.SetProjectedAsync(Qc, Stamp(9, fingerprint: "fp-new"), [], [], TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeTrue("a fresh projection clears the unverified mark");
    }

    // The compare-and-set a full rebuild records with: it holds only while the stamp is still the one
    // the run read before it began, so a run that another host overtook cannot label the rows both
    // inserted as its own.

    [Fact]
    public async Task Recording_if_unchanged_records_when_nothing_was_expected_and_nothing_is_recorded()
    {
        var state = CreateState();
        var skip = Skip("unreadable");

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, null, Stamp(7), [skip], [], TestContext.Current.CancellationToken);

        recorded.Should().BeTrue();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(7));
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(skip);
    }

    [Fact]
    public async Task Recording_if_unchanged_replaces_the_stamp_and_both_skip_lists_when_the_expected_stamp_is_still_recorded()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [Skip("old")], [FieldSkip("qty", "old")], TestContext.Current.CancellationToken);
        var skip = Skip("new");

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, Stamp(7), Stamp(9, fingerprint: "fp-2"), [skip], [], TestContext.Current.CancellationToken);

        recorded.Should().BeTrue();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(9, fingerprint: "fp-2"));
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(skip);
        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Recording_if_unchanged_refuses_and_changes_nothing_when_another_run_recorded_since()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        var theirs = Skip("theirs");
        await state.SetProjectedAsync(Qc, Stamp(8), [theirs], [], TestContext.Current.CancellationToken);

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, Stamp(7), Stamp(9), [Skip("mine")], [], TestContext.Current.CancellationToken);

        recorded.Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(8));
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(theirs);
    }

    [Fact]
    public async Task Recording_if_unchanged_refuses_when_nothing_was_expected_but_a_stamp_is_recorded()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(8), [], [], TestContext.Current.CancellationToken);

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, null, Stamp(9), [], [], TestContext.Current.CancellationToken);

        recorded.Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(8));
    }

    [Fact]
    public async Task Recording_if_unchanged_refuses_when_a_stamp_was_expected_but_it_was_cleared()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, Stamp(7), Stamp(9), [], [], TestContext.Current.CancellationToken);

        recorded.Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Recording_if_unchanged_refuses_when_only_the_verified_mark_moved()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.MarkUnverifiedAsync(Qc, TestContext.Current.CancellationToken);

        var recorded = await state.SetProjectedIfUnchangedAsync(Qc, Stamp(7), Stamp(9), [], [], TestContext.Current.CancellationToken);

        recorded.Should().BeFalse("the stamp is no longer the one the run read: a failed run left it in doubt");
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task Of_many_runs_recording_from_the_same_starting_stamp_exactly_one_wins()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => state.SetProjectedIfUnchangedAsync(Qc, Stamp(7), Stamp(100 + i), [], [], TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));

        outcomes.Count(won => won).Should().Be(1);
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.Watermark.Value.Should().BeInRange(100, 107);
    }

    [Fact]
    public async Task Of_many_first_projections_of_a_form_type_exactly_one_records()
    {
        var state = CreateState();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => state.SetProjectedIfUnchangedAsync(Qc, null, Stamp(100 + i), [], [], TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));

        outcomes.Count(won => won).Should().Be(1);
    }

    private static ProjectionSkip Skip(string reason) => new(DocumentId.New(), Mismatch, reason);

    private static ProjectionFieldSkip FieldSkip(string field, string reason) => new(DocumentId.New(), field, Mismatch, reason);

    [Fact]
    public async Task An_unprojected_form_type_has_no_skips()
    {
        var state = CreateState();

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_skips_of_the_last_run_are_readable_in_the_order_they_were_produced()
    {
        var state = CreateState();
        var skips = new[]
        {
            Skip("field 'deadline' is not convertible to Timestamp"),
            Skip("field 'amount' is not convertible to Numeric"),
        };

        await state.SetProjectedAsync(Qc, Stamp(7), skips, [], TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken))
            .Should().Equal(skips, "a caller asking why rows are missing reads document and reason, "
                + "and the order it reads them in is the order the run produced");
    }

    [Fact]
    public async Task A_later_run_replaces_the_previous_runs_skips()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [Skip("first run")], [], TestContext.Current.CancellationToken);

        await state.SetProjectedAsync(Qc, Stamp(9), [Skip("second run")], [], TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken))
            .Should().ContainSingle().Which.Reason.Should().Be("second run",
                "skips describe one run, and the previous run's answer stops being true when a new one completes");
    }

    [Fact]
    public async Task A_clean_run_after_a_skipping_one_leaves_no_skips_behind()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [Skip("not convertible")], [], TestContext.Current.CancellationToken);

        await state.SetProjectedAsync(Qc, Stamp(9), [], [], TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty(
            "every document mapped this time — a stale reason left behind would report a loss that "
            + "the current table does not have");
    }

    [Fact]
    public async Task Clearing_a_form_type_forgets_its_skips()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [Skip("not convertible")], [], TestContext.Current.CancellationToken);

        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty(
            "the table is gone, so the reasons rows are missing from it describe nothing");
    }

    [Fact]
    public async Task Skips_are_kept_per_form_type()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [Skip("qc reason")], [], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Work, Stamp(3, tableName: "work"), [Skip("work reason")], [], TestContext.Current.CancellationToken);

        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Work, TestContext.Current.CancellationToken))
            .Should().ContainSingle().Which.Reason.Should().Be("work reason");
    }

    [Fact]
    public async Task The_field_skips_of_the_last_run_are_readable_in_the_order_they_were_produced()
    {
        var state = CreateState();
        var fieldSkips = new[]
        {
            FieldSkip("deadline", "field 'deadline' is not convertible to Timestamp"),
            FieldSkip("amount", "field 'amount' is not convertible to Decimal"),
        };

        await state.SetProjectedAsync(Qc, Stamp(7), [], fieldSkips, TestContext.Current.CancellationToken);

        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken))
            .Should().Equal(fieldSkips, "a reader fixing values reads document, field and reason, in the order the run produced them");
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty(
            "an emptied field is not a dropped document");
    }

    [Fact]
    public async Task A_later_run_replaces_the_previous_runs_field_skips()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [FieldSkip("deadline", "first run")], TestContext.Current.CancellationToken);

        await state.SetProjectedAsync(Qc, Stamp(9), [], [], TestContext.Current.CancellationToken);

        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty(
            "field skips describe one run, like skips");
    }

    [Fact]
    public async Task Clearing_a_form_type_forgets_its_field_skips_and_keeps_other_types()
    {
        var state = CreateState();
        await state.SetProjectedAsync(Qc, Stamp(7), [], [FieldSkip("deadline", "qc reason")], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Work, Stamp(3, tableName: "work"), [], [FieldSkip("due", "work reason")], TestContext.Current.CancellationToken);

        await state.ClearAsync(Qc, TestContext.Current.CancellationToken);

        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().BeEmpty();
        (await state.GetFieldSkipsAsync(Work, TestContext.Current.CancellationToken))
            .Should().ContainSingle().Which.Reason.Should().Be("work reason");
    }

    private static readonly RecordKey K1 = RecordKey.Create("k1");
    private static readonly RecordKey K2 = RecordKey.Create("k2");

    [Fact]
    public async Task Skip_keys_and_the_keyed_flag_round_trip()
    {
        var state = CreateState();
        var skips = new[] { new ProjectionSkip(DocumentId.New(), Mismatch, "keyed", K1), new ProjectionSkip(DocumentId.New(), Mismatch, "unkeyed") };
        var fieldSkips = new[] { new ProjectionFieldSkip(DocumentId.New(), "amount", Mismatch, "keyed", K2) };

        await state.SetProjectedAsync(Qc, Stamp(7) with { SkipsCurrent = true }, skips, fieldSkips, TestContext.Current.CancellationToken);

        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.SkipsCurrent.Should().BeTrue();
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(skips);
        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(fieldSkips);
    }

    [Fact]
    public async Task Skip_kinds_fields_and_rows_round_trip_recorded_and_appended()
    {
        var state = CreateState();
        ProjectionSkip[] skips =
        [
            .. Enum.GetValues<ProjectionSkipKind>().Select((kind, i) => new ProjectionSkip(DocumentId.New(), kind, "r", K1, $"f{i}", i)),
            new(DocumentId.New(), Kind: null, "recorded without a kind"),
        ];
        ProjectionFieldSkip[] fieldSkips =
        [
            new(DocumentId.New(), "amount", ProjectionSkipKind.DerivationFailed, "r", K2, 3),
            new(DocumentId.New(), "amount", Kind: null, "recorded without a kind"),
        ];
        await state.SetProjectedAsync(Qc, Stamp(7) with { SkipsCurrent = true }, skips, fieldSkips, TestContext.Current.CancellationToken);
        var added = new ProjectionSkip(DocumentId.New(), ProjectionSkipKind.SectionUnreadable, "appended", Field: "lines", Row: 2);
        var addedField = new ProjectionFieldSkip(DocumentId.New(), "qty", Mismatch, "appended", Row: 0);

        await state.ApplyProjectedDeltaAsync(Qc, new Watermark(7), Stamp(9) with { SkipsCurrent = true }, [], [], [added], [addedField], TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal([.. skips, added]);
        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal([.. fieldSkips, addedField]);
    }

    [Fact]
    public async Task A_delta_withdraws_by_key_and_by_document_and_appends_after_the_rest_in_order()
    {
        var state = CreateState();
        var (byKey, byDocument, kept) = (new ProjectionSkip(DocumentId.New(), Mismatch, "corrected later", K1), new ProjectionSkip(DocumentId.New(), Mismatch, "same document again"), new ProjectionSkip(DocumentId.New(), Mismatch, "kept", K2));
        var keptField = new ProjectionFieldSkip(DocumentId.New(), "amount", Mismatch, "kept", K2);
        await state.SetProjectedAsync(Qc, Stamp(7) with { SkipsCurrent = true }, [byKey, byDocument, kept], [new ProjectionFieldSkip(DocumentId.New(), "amount", Mismatch, "corrected later", K1), keptField], TestContext.Current.CancellationToken);
        var (added1, added2) = (new ProjectionSkip(DocumentId.New(), Mismatch, "new 1", K1), new ProjectionSkip(DocumentId.New(), Mismatch, "new 2"));
        var addedField = new ProjectionFieldSkip(DocumentId.New(), "amount", Mismatch, "new field");

        var applied = await state.ApplyProjectedDeltaAsync(Qc, new Watermark(7), Stamp(12) with { SkipsCurrent = true }, [K1], [byDocument.DocumentId], [added1, added2], [addedField], TestContext.Current.CancellationToken);

        applied.Should().BeTrue();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(12) with { SkipsCurrent = true });
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(kept, added1, added2);
        (await state.GetFieldSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(keptField, addedField);
    }

    [Fact]
    public async Task A_delta_from_a_stamp_that_moved_changes_nothing()
    {
        var state = CreateState();
        var skip = new ProjectionSkip(DocumentId.New(), Mismatch, "kept", K1);
        await state.SetProjectedAsync(Qc, Stamp(9), [skip], [], TestContext.Current.CancellationToken);

        var applied = await state.ApplyProjectedDeltaAsync(Qc, new Watermark(7), Stamp(12), [K1], [], [new ProjectionSkip(DocumentId.New(), Mismatch, "new")], [], TestContext.Current.CancellationToken);

        applied.Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(Stamp(9));
        (await state.GetSkipsAsync(Qc, TestContext.Current.CancellationToken)).Should().Equal(skip);
    }

    [Fact]
    public async Task A_delta_over_no_stamp_or_an_unverified_one_changes_nothing()
    {
        var state = CreateState();

        (await state.ApplyProjectedDeltaAsync(Qc, new Watermark(0), Stamp(3), [], [], [], [], TestContext.Current.CancellationToken)).Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();

        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.MarkUnverifiedAsync(Qc, TestContext.Current.CancellationToken);

        (await state.ApplyProjectedDeltaAsync(Qc, new Watermark(7), Stamp(12), [], [], [], [], TestContext.Current.CancellationToken)).Should().BeFalse();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken))!.Verified.Should().BeFalse();
    }

    [Fact]
    public async Task A_delta_touches_only_its_own_form_type()
    {
        var state = CreateState();
        var other = new ProjectionSkip(DocumentId.New(), Mismatch, "other type", K1);
        await state.SetProjectedAsync(Qc, Stamp(7), [], [], TestContext.Current.CancellationToken);
        await state.SetProjectedAsync(Work, Stamp(7), [other], [], TestContext.Current.CancellationToken);

        await state.ApplyProjectedDeltaAsync(Qc, new Watermark(7), Stamp(9), [K1], [], [], [], TestContext.Current.CancellationToken);

        (await state.GetSkipsAsync(Work, TestContext.Current.CancellationToken)).Should().Equal(other);
        (await state.GetAsync(Work, TestContext.Current.CancellationToken)).Should().Be(Stamp(7));
    }

    // ---- a change begun and not recorded as ended ----

    [Fact]
    public async Task Beginning_a_change_on_an_unprojected_form_type_marks_nothing()
    {
        var state = CreateState();

        await state.BeginChangeAsync(Qc, TestContext.Current.CancellationToken);

        (await state.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeFalse();
        (await state.MarkInterruptedUnverifiedAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task A_change_begun_stays_pending_until_an_outcome_is_recorded()
    {
        var state = CreateState();
        var stamp = new ProjectionStamp(new Watermark(3), "qc", "fp-1");
        await state.SetProjectedAsync(Qc, stamp, [], [], TestContext.Current.CancellationToken);
        (await state.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeFalse();

        await state.BeginChangeAsync(Qc, TestContext.Current.CancellationToken);
        await state.BeginChangeAsync(Qc, TestContext.Current.CancellationToken);

        (await state.ChangePendingAsync(Qc, TestContext.Current.CancellationToken)).Should().BeTrue();
        (await state.GetAsync(Qc, TestContext.Current.CancellationToken)).Should().Be(stamp, "beginning a change says nothing about the table yet");
    }

    public static TheoryData<string> Outcomes() => ["set", "set-if-unchanged", "delta", "mark-unverified", "clear"];

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task Every_recorded_outcome_ends_the_pending_change(string outcome)
    {
        var ct = TestContext.Current.CancellationToken;
        var state = CreateState();
        var stamp = new ProjectionStamp(new Watermark(3), "qc", "fp-1");
        var next = stamp with { Watermark = new Watermark(5) };
        await state.SetProjectedAsync(Qc, stamp, [], [], ct);
        await state.BeginChangeAsync(Qc, ct);

        switch (outcome)
        {
            case "set": await state.SetProjectedAsync(Qc, next, [], [], ct); break;
            case "set-if-unchanged": (await state.SetProjectedIfUnchangedAsync(Qc, stamp, next, [], [], ct)).Should().BeTrue(); break;
            case "delta": (await state.ApplyProjectedDeltaAsync(Qc, stamp.Watermark, next, [], [], [], [], ct)).Should().BeTrue(); break;
            case "mark-unverified": await state.MarkUnverifiedAsync(Qc, ct); break;
            default: await state.ClearAsync(Qc, ct); break;
        }

        (await state.ChangePendingAsync(Qc, ct)).Should().BeFalse();
        (await state.MarkInterruptedUnverifiedAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Marking_the_interrupted_flips_exactly_the_projections_left_mid_change()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = CreateState();
        var other = FormTypeRef.Create("other");
        var stamp = new ProjectionStamp(new Watermark(3), "qc", "fp-1");
        await state.SetProjectedAsync(Qc, stamp, [new ProjectionSkip(DocumentId.New(), null, "kept")], [], ct);
        await state.SetProjectedAsync(other, stamp with { TableName = "other" }, [], [], ct);
        await state.BeginChangeAsync(Qc, ct);

        var marked = await state.MarkInterruptedUnverifiedAsync(ct);

        marked.Should().Equal(Qc);
        (await state.GetAsync(Qc, ct))!.Verified.Should().BeFalse();
        (await state.GetAsync(Qc, ct))!.Watermark.Should().Be(stamp.Watermark);
        (await state.GetSkipsAsync(Qc, ct)).Should().ContainSingle();
        (await state.GetAsync(other, ct))!.Verified.Should().BeTrue();
        (await state.ChangePendingAsync(Qc, ct)).Should().BeFalse();
        (await state.MarkInterruptedUnverifiedAsync(ct)).Should().BeEmpty("it was marked once");
    }

    /// <summary>
    /// A run still alive when another host marked its table must not hand the table back as verified:
    /// its next write finds the stamp unverified and is refused.
    /// </summary>
    [Fact]
    public async Task A_delta_onto_a_projection_marked_interrupted_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var state = CreateState();
        var stamp = new ProjectionStamp(new Watermark(3), "qc", "fp-1");
        await state.SetProjectedAsync(Qc, stamp, [], [], ct);
        await state.BeginChangeAsync(Qc, ct);
        await state.MarkInterruptedUnverifiedAsync(ct);

        var applied = await state.ApplyProjectedDeltaAsync(Qc, stamp.Watermark, stamp with { Watermark = new Watermark(5) }, [], [], [], [], ct);

        applied.Should().BeFalse();
        (await state.GetAsync(Qc, ct))!.Verified.Should().BeFalse();
    }
}
