using Formbase.Core;
using Formbase.Core.Errors;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Schema;
using Formbase.Host.Contracts;
using Formbase.Host.Declarations;
using Formbase.Host.ErrorHandling;
using Formbase.Host.Projection;

namespace Formbase.Host.Endpoints;

/// <summary>
/// Reading and writing the declaration an instance holds.
/// <para>
/// A declaration is the shape the next projection builds, and the instance owns it — so replacing
/// one is a write like any other, with the two consequences that come with shared ownership:
/// whoever replaces it has to say which version they were replacing, and a shape that changed
/// leaves any existing projection stale.
/// </para>
/// <para>
/// Deleting one takes the projection with it. That is safe in a way it would not be in most systems:
/// the raw stream is the source of truth and is never touched here, so a deleted declaration can be
/// declared again and re-projected back to exactly what it was. Leaving the table behind would be
/// the unsafe choice — the form type would read <c>notProjected</c> while its rows sat there.
/// </para>
/// </summary>
internal static class DeclarationEndpoints
{
    public static IEndpointRouteBuilder MapDeclarationEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/formtypes/{type}/declaration", GetAsync)
            .WithName("GetDeclaration")
            .WithSummary("Reads the declaration a form type currently has")
            .WithDescription(
                "Answers with the declaration in force — the shape the next projection run will " +
                "build. A form type with none is not an error state: documents are accepted without " +
                "a declaration, and the raw store keeps them until one arrives.")
            .Produces<DeclarationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        routes.MapGet("/formtypes/{type}/declaration/history", GetHistoryAsync)
            .WithName("GetDeclarationHistory")
            .WithSummary("Lists the declarations a form type has had")
            .WithDescription(
                "Every declaration written for the form type, oldest first. A declaration's sequence is the " +
                "store's own count and only grows; its declarationVersion is the label the caller gave it, " +
                "which can repeat. Read one back as it was with GET …/declaration?seq=N. Deleting a " +
                "declaration does not delete its history.")
            .Produces<DeclarationHistoryResponse>()
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        routes.MapPut("/formtypes/{type}/declaration", DeclareAsync)
            .WithName("Declare")
            .WithSummary("Puts a declaration in force for a form type")
            .WithDescription(
                "Send expectedDeclarationVersion with the version you believe is in force. Omit it " +
                "only for a form type that has none: replacing a declaration without naming the one " +
                "being replaced is how one consumer silently discards another's. Nothing is rebuilt " +
                "here — the reply reports what the write did to the projection, and a rebuild drops " +
                "and refills the whole table, which is not a cost to spend on a caller's behalf " +
                "without being asked.")
            .Produces<DeclarationWriteResponse>()
            .Produces<DeclarationWriteResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapDelete("/formtypes/{type}/declaration", DeleteAsync)
            .WithName("DeleteDeclaration")
            .WithSummary("Removes a declaration and the projection it built")
            .WithDescription(
                "The projected table is dropped and the projection state forgotten, so the form type " +
                "goes back to having documents and no shape. The raw stream is untouched: declare " +
                "again and project, and the table comes back as it was. Documents accepted in the " +
                "meantime are included, because they were always in raw.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return routes;
    }

    private static async Task<IResult> GetHistoryAsync(
        string type,
        IFieldHintSource hints,
        CancellationToken cancellationToken)
    {
        var formType = FormTypeRef.Create(type);
        if (hints is not IFieldHintHistory history)
        {
            return HistoryUnsupported();
        }

        var revisions = await history.ListRevisionsAsync(formType, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new DeclarationHistoryResponse(
            formType.Value,
            [.. revisions.Select(r => new DeclaredRevisionResponse(r.Sequence, r.Declaration.DeclarationVersion, r.SavedAt))]));
    }

    private static IResult HistoryUnsupported() =>
        Results.Problem(
            detail: "This host's declaration source does not keep the declarations a form type has had.",
            statusCode: StatusCodes.Status501NotImplemented,
            title: "Declaration history is not kept",
            type: "/problems/declaration-history-unsupported");

    private static async Task<IResult> GetAsync(
        string type,
        IFieldHintSource hints,
        CancellationToken cancellationToken,
        int? seq = null)
    {
        var formType = FormTypeRef.Create(type);
        if (seq is { } wanted)
        {
            if (hints is not IFieldHintHistory history)
            {
                return HistoryUnsupported();
            }

            var revision = await history.GetRevisionAsync(formType, wanted, cancellationToken).ConfigureAwait(false);
            return revision is null
                ? Results.Problem(
                    detail: $"Form type '{formType}' has no declaration with sequence {wanted}. List the ones it has with GET …/declaration/history.",
                    statusCode: StatusCodes.Status404NotFound,
                    title: "No such declaration",
                    type: "/problems/no-such-declaration")
                : Results.Ok(Describe(revision.Declaration, section: null));
        }

        var declaration = await hints.GetHintsAsync(formType, cancellationToken).ConfigureAwait(false);

        return declaration is null
            ? Results.Problem(
                detail: $"Form type '{formType}' has no declaration. Documents are accepted without " +
                        "one and are kept in the raw store, so this is a state to read, not a failure " +
                        "to recover from.",
                statusCode: StatusCodes.Status404NotFound,
                title: "The form type has no declaration",
                type: "/problems/no-declaration")
            : Results.Ok(Describe(declaration, await hints.GetSectionSourceAsync(formType, cancellationToken).ConfigureAwait(false)));
    }

    private static async Task<IResult> DeclareAsync(
        string type,
        DeclarationRequest request,
        IFieldHintSource hints,
        IDeclarationWriter writer,
        FormbaseEngine engine,
        LastProjectionRunTracker runTracker,
        CancellationToken cancellationToken)
    {
        var formType = FormTypeRef.Create(type);

        if (NullMember(request) is { } member)
        {
            return Results.Problem(
                detail: $"The request body gives null for a required member: '{member}'. See docs/API.md for the shape of this request.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "The request could not be read",
                type: "/problems/invalid-request");
        }

        if (Rejected(request) is { } invalid)
        {
            return invalid;
        }

        var existing = await hints.GetHintsAsync(formType, cancellationToken).ConfigureAwait(false);
        if (Conflict(existing, request.ExpectedDeclarationVersion) is { } conflict)
        {
            return conflict;
        }

        try
        {
            // The check above spares a write that cannot succeed and answers it with the same words; the
            // one that decides is the store's, made in the step that writes — another declaration may have
            // landed since the read above, and two requests that both passed it must not both succeed.
            var expectation = request.ExpectedDeclarationVersion is { } expected
                ? DeclarationExpectation.InForce(expected)
                : DeclarationExpectation.Absent;
            await writer.DeclareAsync(ToEngine(formType, request), expectation, cancellationToken).ConfigureAwait(false);
        }
        catch (DeclarationVersionConflictException e)
        {
            return Conflicted(ConflictDetail(e.ActualVersion, e.ExpectedVersion));
        }
        catch (ArgumentException e)
        {
            // What only the engine can judge — a bound target naming a field that does not exist, or
            // half of a lookup pair — is still a fault in this declaration, not in the form type the
            // route names, so it answers as one.
            return Invalid(RefusalText.Of(e));
        }

        // Read back rather than echo: the caller needs what is in force, and only the store knows
        // whether it stored what it was handed.
        var stored = await hints.GetHintsAsync(formType, cancellationToken).ConfigureAwait(false);
        var status = await engine.GetProjectionStatusAsync(formType, cancellationToken).ConfigureAwait(false);
        var section = await hints.GetSectionSourceAsync(formType, cancellationToken).ConfigureAwait(false);
        var body = new DeclarationWriteResponse(Describe(stored!, section), Describe(status, runTracker.TryGet(formType)));

        return existing is null
            ? Results.Created($"/formtypes/{formType}/declaration", body)
            : Results.Ok(body);
    }

    private static async Task<IResult> DeleteAsync(
        string type,
        IFieldHintSource hints,
        IDeclarationWriter writer,
        IProjectionStore projections,
        IProjectionState state,
        CancellationToken cancellationToken)
    {
        var formType = FormTypeRef.Create(type);

        if (await hints.GetHintsAsync(formType, cancellationToken).ConfigureAwait(false) is null)
        {
            return Results.Problem(
                detail: $"Form type '{formType}' has no declaration to remove.",
                statusCode: StatusCodes.Status404NotFound,
                title: "The form type has no declaration",
                type: "/problems/no-declaration");
        }

        // The stamp names the table that was actually built, which is not always the one the current
        // declaration names — a redeclaration can move it. Dropping what exists is the only reading
        // that leaves nothing behind.
        var stamp = await state.GetAsync(formType, cancellationToken).ConfigureAwait(false);

        // Order matters. The table goes first: if dropping it fails, the declaration that names it is
        // still there and the caller can retry. Removing the declaration first would leave a table
        // nothing points at and no way to ask for it again.
        if (stamp is not null)
        {
            await projections.DropTableAsync(stamp.TableName, cancellationToken).ConfigureAwait(false);
            await state.ClearAsync(formType, cancellationToken).ConfigureAwait(false);
        }

        await writer.DeleteAsync(formType, cancellationToken).ConfigureAwait(false);
        return Results.NoContent();
    }

    /// <summary>
    /// What the store cannot be asked to hold. Each of these would otherwise land as a projected
    /// table nobody meant to declare.
    /// </summary>
    private static IResult? Rejected(DeclarationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TableName))
        {
            return Invalid("The declaration must name the table its projection builds.");
        }

        if (DeclaredTableName.IsReserved(request.TableName))
        {
            return Invalid(
                $"The table name '{request.TableName}' starts with '{DeclaredTableName.ReservedPrefix}', which the " +
                "engine reserves for its own tables and columns. Declare the projection under another name.");
        }

        if (request.Fields is not { Count: > 0 })
        {
            return Invalid(
                "The declaration must carry at least one field. A declaration with none would " +
                "propose a table with nothing in it, which is not the same as having no declaration.");
        }

        // A JSON null where the contract lists an object binds without complaint and fails later, on first use.
        if (request.Fields.Any(f => f is null))
        {
            return Invalid("A declared field must be an object, not null.");
        }

        if (request.Relations?.Any(r => r is null) == true)
        {
            return Invalid("A declared relation must be an object, not null.");
        }

        if (request.Indexes?.Any(i => i is null) == true)
        {
            return Invalid("A declared index must be an object, not null.");
        }

        var blank = request.Fields.FirstOrDefault(f => string.IsNullOrWhiteSpace(f.Name));
        if (blank is not null)
        {
            return Invalid("A declared field must have a name.");
        }

        var duplicate = request.Fields
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);

        return duplicate is null
            ? null
            : Invalid(
                $"The fields {string.Join(" and ", duplicate.Select(f => $"'{f.Name}'"))} name the same column " +
                "(field names are compared ignoring case). One of them would land in " +
                "the projected column and the other would vanish without being reported.");
    }

    /// <summary>
    /// The version check. A first declaration has nothing to expect and a replacement has to name
    /// what it replaces — the two mistakes this catches are opposite beliefs about whether a
    /// declaration is already there.
    /// </summary>
    private static IResult? Conflict(FormTypeHints? existing, int? expected) =>
        existing?.DeclarationVersion == expected ? null : Conflicted(ConflictDetail(existing?.DeclarationVersion, expected));

    private static string ConflictDetail(int? inForce, int? expected) => (inForce, expected) switch
    {
        (null, not null) =>
            $"No declaration is in force, but the request expected version {expected}. " +
            "Omit expectedDeclarationVersion to declare for the first time.",
        (not null, null) =>
            $"A declaration is already in force at version {inForce}. " +
            "Send expectedDeclarationVersion to replace it deliberately.",
        _ =>
            $"The declaration in force is version {inForce}, not {expected}. " +
            "Read it back and replace the one that is actually there.",
    };

    private static FormTypeHints ToEngine(FormTypeRef formType, DeclarationRequest request) =>
        new(
            formType,
            request.TableName,
            [.. request.Fields.Select(f => new FieldHint(
                f.Name,
                f.Type.ToEngine(),
                f.Nullable,
                f.SourceKey,
                f.Binding.ToEngine(),
                f.Target is null
                    ? null
                    : new EntityRef(FormTypeRef.Create(f.Target.FormType), f.Target.ValueField, LookupOf(f.Target), f.Target.ViaField),
                f.BusinessName,
                f.Derivation?.ToEngine(),
                f.FormerSourceKeys,
                f.NumberAsText))],
            request.Relations is null
                ? null
                : [.. request.Relations.Select(r => new RelationHint(
                    r.Name, r.Kind.ToEngine(), FormTypeRef.Create(r.Target), r.KeyField, r.SectionField))],
            request.DeclarationVersion,
            request.BusinessName,
            request.Indexes is null ? null : [.. request.Indexes.Select(i => new IndexHint([.. i.Fields ?? []]))]);

    /// <summary>The engine lookup a wire target names: a field, the record identity, or none.</summary>
    private static TargetLookup? LookupOf(DeclaredTargetResponse target) =>
        target.LookupRecord
            ? target.LookupKey is null
                ? TargetLookup.Record
                : throw new ArgumentException($"The target on '{target.FormType}' names both a lookup field and a lookup by record; give one.")
            : target.LookupKey is null ? null : TargetLookup.Field(target.LookupKey);

    internal static DeclarationResponse Describe(FormTypeHints declaration, SectionSource? section) =>
        new(
            declaration.Type.Value,
            declaration.TableName,
            declaration.DeclarationVersion,
            [.. declaration.Fields.Select(f => new DeclaredFieldResponse(
                f.Name,
                f.Type.ToWire(),
                f.Nullable,
                f.SourceKey,
                f.Binding.ToWire(),
                f.Target is null
                    ? null
                    : new DeclaredTargetResponse(
                        f.Target.Entity.Value,
                        f.Target.ValueField,
                        (f.Target.Lookup as TargetLookup.FieldLookup)?.Name,
                        f.Target.ViaField,
                        f.Target.Lookup is TargetLookup.RecordLookup),
                f.BusinessName,
                f.Derivation?.ToWire(),
                declaration.BindingStateOf(f).ToWire(),
                f.FormerSourceKeys,
                f.NumberAsText))],
            [.. (declaration.Relations ?? []).Select(r => new DeclaredRelationResponse(
                r.Name,
                r.Kind.ToWire(),
                r.Target.Value,
                r.KeyField,
                r.SectionField))],
            declaration.BusinessName,
            [.. (declaration.Indexes ?? []).Select(i => new DeclaredIndex([.. i.Fields]))],
            section is null
                ? null
                : new DeclaredSectionOfResponse(section.Parent.Type.Value, section.Relation.Name, section.SectionField, section.Relation.KeyField));

    internal static ProjectionStatusResponse Describe(ProjectionStatus status, LastProjectionRun? lastRun) =>
        new(status.State.ToWire(), status.ProjectedWatermark.Value, status.RawHead.Value, LastRunResponse.FromTracked(lastRun));

    /// <summary>
    /// The path of the first required member the request gives as null, or null when there is none. The
    /// deserializer refuses a missing one; a null written out reaches here. A null in place of a whole
    /// field, relation or index is answered by the declaration's own checks.
    /// </summary>
    private static string? NullMember(DeclarationRequest request)
    {
        if (request.TableName is null)
        {
            return "$.tableName";
        }

        if (request.Fields is null)
        {
            return "$.fields";
        }

        for (var i = 0; i < request.Fields.Count; i++)
        {
            var field = request.Fields[i];
            if (field is null)
            {
                continue;
            }

            var missing = field.Name is null ? "name"
                : field.Target is { FormType: null } ? "target.formType"
                : field.Target is { ValueField: null } ? "target.valueField"
                : null;
            if (missing is not null)
            {
                return $"$.fields[{i}].{missing}";
            }
        }

        for (var i = 0; i < (request.Relations?.Count ?? 0); i++)
        {
            var relation = request.Relations![i];
            if (relation is null)
            {
                continue;
            }

            var missing = relation.Name is null ? "name" : relation.Target is null ? "target" : relation.KeyField is null ? "keyField" : null;
            if (missing is not null)
            {
                return $"$.relations[{i}].{missing}";
            }
        }

        for (var i = 0; i < (request.Indexes?.Count ?? 0); i++)
        {
            if (request.Indexes![i] is { Fields: null })
            {
                return $"$.indexes[{i}].fields";
            }
        }

        return null;
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            title: "The declaration could not be read",
            type: "/problems/invalid-declaration");

    private static IResult Conflicted(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status409Conflict,
            title: "The declaration in force is not the one the request expected",
            type: "/problems/declaration-version-conflict");
}
