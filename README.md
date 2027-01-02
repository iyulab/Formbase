# Formbase

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](https://opensource.org/licenses/Apache-2.0)
[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)

**A raw-first document engine that lets you store data before you design its schema — then projects a queryable structure once you declare one.**

Formbase sits on top of [MorphDB](https://github.com/iyulab/MorphDB) (runtime-flexible relational storage) and adds the layer MorphDB deliberately leaves out: turning a stream of documents into a typed, queryable table on your terms. It is the engine realization of [Formology](https://github.com/iyulab/formology)'s system layer — humans write documents, Formbase derives typed data from them. Cross-form entity and relationship inference (Formology's intelligence layer) is [Eyu](https://github.com/iyulab/Eyu)'s job, not Formbase's — Formbase's own `ISchemaProposer` port only ever infers a single FormType's flat schema.

> Status: **core engine, in active development (0.x).** The raw-first intake, hint-driven projection, MorphDB adapter, and a hint-driven + LLM-backed schema proposer (`Formbase.SchemaIntelligence`, composed declared-first) are implemented and tested — all scoped to a single FormType. Cross-FormType ontology inference is out of scope here; see [Eyu](https://github.com/iyulab/Eyu). See [Roadmap](#roadmap).

Background article: [Store first, decide the table later](https://research.iyulab.com/en/technology/formbase/) ([한국어](https://research.iyulab.com/technology/formbase/))

## The idea

```
── Human layer: documents ───────────────────────────────
  Input adapters (M3L, a form UI, an external system)
        │  each produces { FormType, Document }
        ▼
── System layer: data ───────────────────────────────────
  [Intake]        accept documents — no declaration required
        ▼
  [Raw store]     append-only source of truth (formbase-owned)
        ▼  (once field hints are declared)
  [Projection]    build a typed table in MorphDB — rebuilt on a shape
                  change, brought forward when only documents arrive
        ▼
  [Record query]  query / aggregate the projected records

── Intelligence layer: schema intelligence (optional) ──
  Formbase.SchemaIntelligence plugs into the same port: an
  LLM-backed proposer, composed declared-first, proposes the
  schema of one FormType. Cross-form ontology is Eyu's job.
```

Three things make this different from "define a table, then insert rows":

- **Declaration is never required to accept data.** Documents land in the raw store immediately. Structure is declared later, and the raw stream is the source of truth — the typed table is a rebuildable projection of it.
- **`FormType` is the unit of typing, and it stays inside Formbase.** MorphDB only ever sees a generic table; the form concept never leaks into it.
- **Less-derived is a state, not a failure.** The engine never demands that input be complete. No hints means no projection — but intake still succeeds and raw reads always work. An unmappable document becomes a recorded `ProjectionSkip`, not an exception — and an optional field whose value cannot be converted empties just that field, recorded as a `ProjectionFieldSkip`, rather than hiding the whole row. What the input has not decided stays empty rather than being filled with a plausible default, because **a wrong value is never discovered while an empty one can still be filled in.**

## How it works

A document's life:

1. **Intake** — `AcceptAsync(formType, body)` appends the document to the raw store and returns immediately. First-seen form types auto-register; a caller-supplied id makes re-submission idempotent. Success means the data is durable, whether or not a projection exists. `AcceptManyAsync(formType, documents)` accepts a batch in one durable write — all of it or none — which is how to fill a store: each single accept waits for its own commit. Send a large import as several batches of a few thousand — other writers wait while a batch commits.
   A repeated block inside one form — the lines of an order, the items of a checklist — is declared as its own form type, named on the parent's child relation as its section field (`RelationHint.SectionField`). The parent's documents carry it; projecting the section's form type cuts each array item into a row of its own table, carrying the parent's key, and a correction of the parent replaces every row it held. The section accepts no documents of its own; over HTTP its declaration names the parent it is cut from (`sectionOf`), so a reader starting from the section finds the documents.
2. **Projection** — when a form type has declared field hints, `ProjectAsync(formType)` drops any existing table, recreates it from the proposed schema, streams the raw documents through deterministic value mapping (recording — never discarding — any that can't be mapped, and counting per column how many documents never carried the field at all, as opposed to answering `null`), and records the watermark it reached. Because raw is the source of truth, a schema change needs no `ALTER` diffing: the table is simply rebuilt. When to re-project is a pluggable policy (`IProjectionTrigger`): the built-in trigger fires immediately on a shape change and at a configurable document-lag threshold for new data; drive `ProjectionSupervisor.RunOnceAsync` from whatever cadence your host owns.
3. **Reading** — there are two questions with two paths:
   - *"Show me this document"* → the raw store, always available.
   - *"Query / aggregate these records"* → the projected table. If there is no projection yet you get a distinct `NotProjectedException` (never a misleading empty result); if raw has advanced past the projection the result is flagged `Stale`; if a table the answer read could not project some documents, the result says how many (`SkippedDocuments` — `GetProjectionSkipsAsync` names them and why), since a document missing from a table is in none of its rows — and a filter on the rows a parent lacks may have kept a parent whose section could not be read; if the backing store is down you get `ProjectionUnavailableException`. Results carry a total order (any `QuerySpec.OrderBy` keys, then the system watermark as a tie-breaker — and, in a repeated section's table, the row's position), so `Limit`/`Offset` paging is deterministic. Filters compare with equality, ranges (numbers, instants and calendar days) or case-insensitive text matching (`Contains`, `StartsWith`), or ask whether a column is empty (`IsNull`, `IsNotNull`); a child filter (`QuerySpec.Children`, `ChildFilter`) keeps the rows that have at least one row of a child relation — a repeated section's included — that its condition keeps, as OData's `any()` asks: the inspections with a dent checked, the orders with a line over 100 — or, with `ChildQuantifier.None`, the rows that have none, as `not any()` asks; without a condition every child row counts, so `new ChildFilter("options", Quantifier: ChildQuantifier.None)` keeps the documents with no row of options — the ones that answered with none checked, and also the ones that never carried the field (a document from before the form had it) and the ones whose options could not be read, which the result counts in `SkippedDocuments`. Each row says which record it is (`RecordRow.Record`: the document it stands on now, and its record key when it has one — the key is what stays the same across corrections) beside its declared fields (`RecordRow.Fields`). `AggregateAsync` counts the records a filter keeps, optionally per group, with the same guarantees — and, when asked (`RecordsPerGroup`), each group carries the records its count is made of, as the same identities the rows carry, read with the count so the two cannot disagree; `AggregateSpec.RecordsOf(group)` is the query for all of a group's records. `AggregateSpec.Measures` adds a sum, average, minimum or maximum of a numeric column (minimum and maximum also of a timestamp or a date, a reference column included) to each group, with how many of its records had a value there — a record with the column empty takes no part, and a group with no values gets no value rather than a zero. A distinct count (`CountDistinct`) applies to any column but JSON and counts zero for a group with no values. `AggregateSpec.OrderBy` ranks the groups by count, by a grouping column or by a measure (`GroupOrder`), ties falling back to key order, and `AggregateSpec.Limit` keeps the first N — the same top N from every store.

## Install

Current release: **0.44.0**. Formbase projects into MorphDB over its client, so the two move
together — **`Formbase.* 0.44.0` pairs with MorphDB `0.49.x`** (it also runs on `0.46.x`, which it
was released against). Pin the MorphDB server image to that line
(`ghcr.io/iyulab/morphdb:0.49.0`); the compatible pair is stated with every release in
[CHANGELOG.md](CHANGELOG.md).

Start with the core and the DI helpers, then add only the adapters you actually run:

```bash
dotnet add package Formbase.Core                 # engine, ports, in-memory implementations
dotnet add package Formbase.DependencyInjection  # AddFormbaseCore / AddFormbaseInMemory
dotnet add package Formbase.MorphDb              # IProjectionStore over MorphDB
dotnet add package Formbase.Postgres             # durable raw store, projection state, field hints
dotnet add package Formbase.SchemaIntelligence   # optional: LLM-backed ISchemaProposer
dotnet add package Formbase.Sqlite               # raw store, projection store, state and hints in one file — no database server
dotnet add package Formbase.Formdown             # optional: formdown forms in — a getSchema() result to field hints, filled forms to typed documents
dotnet add package Microsoft.Extensions.DependencyInjection  # the container the quick start builds; skip it if your host already has one
```

`Formbase.Core` has zero external package dependencies, and the in-memory profile below needs
no service running — only a DI container to compose it in (`Formbase.DependencyInjection` depends
on the container abstractions, not on an implementation, so a console app adds one; an ASP.NET Core
or generic host already has it). The adapters are what bring in Npgsql, the MorphDB client,
`Microsoft.Data.Sqlite` and `Microsoft.Extensions.AI`.

**Or run it as a service.** `Formbase.Host` serves the engine over HTTP so a consumer does not have
to be a .NET process in the same container — see the [HTTP API reference](https://github.com/iyulab/Formbase/blob/v0.44.0/docs/API.md)
(the one for the release below; the copy on `main` may describe what is not released yet). The host is a packaging
of the library rather than a replacement for it: embedding the engine directly stays supported, and
the packages above are unchanged by its existence.

```bash
dotnet run --project src/Formbase.Host
```

A published image is the same artifact, built from the same Dockerfile the release workflow verifies
before it pushes — pull it instead of building from source:

```bash
docker pull ghcr.io/iyulab/formbase:0.44.0
docker run -p 127.0.0.1:8080:8080 ghcr.io/iyulab/formbase:0.44.0
```

`127.0.0.1:` keeps it on this machine: with no access key configured — the default — the host answers every caller that can
reach it (*Who may call* in the API reference). Then, from another terminal, the whole path from a document to a row:

```bash
H='Content-Type: application/json'; B=http://127.0.0.1:8080
curl -X POST $B/formtypes/orders/documents -H "$H" -d '{ "customer": "ada", "total": 42 }'        # accept a document — no declaration needed
curl -X PUT  $B/formtypes/orders/declaration -H "$H" -d '{ "tableName": "orders", "declarationVersion": 1,
  "fields": [ { "name": "customer", "type": "text" }, { "name": "total", "type": "integer" } ] }'  # say what its fields are
curl -X POST $B/formtypes/orders/projection                                                        # build the table from what was accepted
curl "$B/formtypes/orders/records?filter=customer:ada&orderBy=-total"                              # read rows back
```

A read before the projection answers `409 /problems/not-projected` and names the request that builds it.

By default it composes the in-process stores, which needs nothing else running and loses everything
on restart. A deployment selects the durable profile instead:

```bash
Formbase__Store=Durable ConnectionStrings__Formbase='Host=db;Database=formbase;Username=formbase;Password=…' Formbase__MorphDb__Url=http://morphdb:8080 Formbase__MorphDb__ProjectId=<the id POST /api/projects returned> Formbase__MorphDb__Secret=<a MorphDB secret, when it enforces them> dotnet run --project src/Formbase.Host
```

PostgreSQL then holds the raw stream, the projection state and the declarations; MorphDB holds the
projected tables. `Formbase__Schema` (default `formbase`) isolates the Postgres side, and
`FORMBASE_MORPHDB_URL` overrides the MorphDB address for a run. **The namespace (`Formbase__Namespace`)
is a name, not a location:** hosts sharing one PostgreSQL and one MorphDB each need their own schema
and project. The schema records the namespace that first used it, and a host serving another name
over it refuses to start; the project is not checked, so two namespaces sharing one replace each
other's projected tables. Upgrading hosts that already share a schema needs an order — see the API
reference, *Upgrading a deployment where two namespaces already share a schema*.

**A durable profile missing any of those refuses to start** — the process exits with code `78`
(`EX_CONFIG`) and says which setting, as it does for every configuration it refuses. Falling back to
the in-process stores would leave the host running, answering, and losing every document on restart
— a failure the operator would meet as missing data long after the configuration that caused it.
Provisioning the MorphDB project stays theirs: the engine never administers MorphDB. It does read the
project as it starts, and a project MorphDB says it does not have — never created, or deleted — is
refused the same way; a MorphDB it cannot reach is an outage it starts through.

**Schema intelligence is an extension.** Supply a model endpoint, key and name and the engine infers
structure for fields nobody declared; supply none and every other capability is unchanged — the host
starts without model credentials, always. A declaration is not up for proposal: what the model says about a declared
column's name or the key it reads is left out before its answer is checked. The model is not asked on every read: the shape it
proposed stands until what it is shown changes — up to 20 documents, the earliest and any later one that brings a field none of them has — or the
declaration takes or releases a name (a restart asks again). A model that cannot be reached is not remembered as an answer. A proposed column is
required only while every document answers it, shown to the model or not.

```bash
Formbase__Llm__Endpoint=https://api.openai.com Formbase__Llm__ApiKey=… Formbase__Llm__Model=gpt-4o-mini dotnet run --project src/Formbase.Host
```

`FORMBASE_LLM_ENDPOINT` / `_API_KEY` / `_MODEL` work too — the same names the LLM live suite reads,
so an endpoint you have already pointed that at works here unchanged. Supplying only some of the
three is refused at startup: a host with half of them looks like it has intelligence installed and
fails on the first proposal.

`GET /settings` reports what an instance was composed as — its namespace, whether it is durable, where
a durable one keeps its data (schema and MorphDB project), and whether intelligence is installed. Credentials are never reported back.

## Quick start

<!-- snippet: compile packages="Formbase.Core Formbase.DependencyInjection Microsoft.Extensions.DependencyInjection" -->
```csharp
using Microsoft.Extensions.DependencyInjection;
using Formbase.Core;
using Formbase.Core.InMemory;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Query;
using Formbase.Core.Schema;

var services = new ServiceCollection();
services.AddFormbaseInMemory();          // self-contained, no external dependencies
await using var provider = services.BuildServiceProvider();

var engine = provider.GetRequiredService<FormbaseEngine>();
var hints  = provider.GetRequiredService<InMemoryFieldHintSource>();

var qc = FormTypeRef.Create("quality-check");

// 1) Accept documents with no schema declared.
await engine.AcceptAsync(qc, DocumentBody.Parse("""{"lot":"L-1","qty":10}"""));
await engine.AcceptAsync(qc, DocumentBody.Parse("""{"lot":"L-2","qty":20}"""));

// 2) Declare structure after the fact, then project.
hints.Declare(new FormTypeHints(qc, "quality_checks",
[
    new FieldHint("lot", ColumnType.Text, Nullable: false),
    new FieldHint("qty", ColumnType.Integer),
]));
await engine.ProjectAsync(qc);

// 3) Now the records are queryable.
var result = await engine.QueryAsync(qc, new QuerySpec(
    Filters: [FieldFilter.Equal("qty", 20)]));
// result.Rows -> the L-2 record: its Record (document, key) and its Fields

// 4) Or count them — here, lots with qty of at least 10, per lot.
var counts = await engine.AggregateAsync(qc, new AggregateSpec(
    GroupBy: ["lot"],
    Filters: [new FieldFilter("qty", FilterOperator.GreaterThanOrEqual, 10)]));
// counts.Groups -> one group per lot, each with its Count

// 5) Or ask which records each count is made of — the first 50 per lot, in the order accepted.
var traced = await engine.AggregateAsync(qc, new AggregateSpec(GroupBy: ["lot"], RecordsPerGroup: 50));
// traced.Groups[i].Records -> the records behind Count, as a query row's Record names them
// (fewer than Count when cut at 50)

// 6) Or measure a column per group — the total and the largest qty of each lot.
var totals = await engine.AggregateAsync(qc, new AggregateSpec(
    GroupBy: ["lot"],
    Measures: [AggregateMeasure.Sum("qty"), AggregateMeasure.Max("qty")]));
// totals.Groups[i].Measures -> one MeasureValue per measure, in that order: its Value (a decimal for
// a sum or an average, null when no record has a qty) and ValueCount, the records it was computed from
```

### Records and references, in one file

The same engine over `Formbase.Sqlite` — raw documents, projected tables, projection state and
declarations in one SQLite file — with the two things the first example leaves out: a record that is
corrected, and a column whose value is read from another record.

<!-- snippet: compile packages="Formbase.Core Formbase.DependencyInjection Formbase.Sqlite Microsoft.Extensions.DependencyInjection" -->
```csharp
using Microsoft.Extensions.DependencyInjection;
using Formbase.Core;
using Formbase.Core.Primitives;
using Formbase.Core.Query;
using Formbase.Core.Schema;
using Formbase.Sqlite;

var services = new ServiceCollection();
services.AddFormbaseCore();                              // the engine, with no store chosen
services.AddSqliteRawStore("Data Source=formbase.db");   // raw documents ...
services.AddSqliteProjection("Data Source=formbase.db"); // ... tables, state and declarations: one file
await using var provider = services.BuildServiceProvider();

var engine = provider.GetRequiredService<FormbaseEngine>();
var hints  = provider.GetRequiredService<SqliteFieldHintSource>();

var suppliers   = FormTypeRef.Create("supplier");
var inspections = FormTypeRef.Create("inspection");

// 1) A record key names the record a document is a version of.
await engine.AcceptAsync(suppliers, DocumentBody.Parse("""{"name":"Acme"}"""),
    recordKey: RecordKey.Create("S-1"));
await engine.AcceptAsync(inspections, DocumentBody.Parse("""{"lot":"L-1","supplierId":"S-1"}"""));

// 2) A reference says where its value lives and how to find the record: supplierName is the
//    name of the supplier whose record key is this row's supplierId.
await hints.DeclareAsync(new FormTypeHints(suppliers, "suppliers",
[
    new FieldHint("name", ColumnType.Text),
]));
await hints.DeclareAsync(new FormTypeHints(inspections, "inspections",
[
    new FieldHint("lot", ColumnType.Text, Nullable: false),
    new FieldHint("supplierId", ColumnType.Text),
    new FieldHint("supplierName", ColumnType.Text, Binding: FieldBinding.Reference,
        Target: new EntityRef(suppliers, "name", TargetLookup.Record, "supplierId")),
]));
await engine.ProjectAsync(suppliers);
await engine.ProjectAsync(inspections);

var before = await engine.QueryAsync(inspections, new QuerySpec());
// before.Rows[0].Fields["supplierName"] -> "Acme"

// 3) Correct the supplier: a new document under the same key, and only the supplier projected again.
await engine.AcceptAsync(suppliers, DocumentBody.Parse("""{"name":"Acme Ltd"}"""),
    recordKey: RecordKey.Create("S-1"));
// Until then the inspections read Stale: a record they compute from has a version not yet projected.
await engine.ProjectAsync(suppliers);

var after = await engine.QueryAsync(inspections, new QuerySpec());
// after.Rows[0].Fields["supplierName"] -> "Acme Ltd"; the supplier is still one record, its latest version
```

`TargetLookup.Field("code")` finds the target by one of its declared fields instead of its record key.
A reference declared without the lookup pair cannot be computed and projects empty (see
[Reading a declaration back](#reading-a-declaration-back)).

### A formdown form in

`Formbase.Formdown` takes a form written in [formdown](https://github.com/iyulab/formdown): the
schema formdown core's `getSchema()` returns becomes the form type's declaration — a label someone
wrote becomes the field's `BusinessName` — and a filled form, whose values formdown hands over as
text, becomes a document typed by that declaration. What the declaration has no slot for (option
lists, ranges, patterns, formulas) comes back as gaps instead of being dropped silently. A checkbox group
is not a column: it becomes a repeated section of values (`schema.Sections`), one row per checked option,
so options can be filtered on, grouped and counted — declare `schema.Declarations`. A form keeps the
value of a field its conditions hide; pass `getConditionStates()` beside the data
(`AdaptData(data, schema.Hints, states)`) and a field that was hidden or disabled is left out of the
document — counted as absent, not as a blank answer.

<!-- snippet: compile packages="Formbase.Core Formbase.DependencyInjection Formbase.Formdown Microsoft.Extensions.DependencyInjection" -->
```csharp
using Microsoft.Extensions.DependencyInjection;
using Formbase.Core;
using Formbase.Core.InMemory;
using Formbase.Core.Primitives;
using Formbase.Core.Query;
using Formbase.Formdown;

var services = new ServiceCollection();
services.AddFormbaseInMemory();
await using var provider = services.BuildServiceProvider();

var engine = provider.GetRequiredService<FormbaseEngine>();
var hints  = provider.GetRequiredService<InMemoryFieldHintSource>();

var inspection = FormTypeRef.Create("inspection");

// 1) The schema getSchema() returned for the form, read as JSON — formdown's parser stays the only one.
var schema = FormdownAdapter.AdaptSchema("""
    {"lot":{"type":"text","required":true},
     "qty":{"type":"number","validation":{"min":0}},
     "result":{"type":"radio","options":[{"value":"pass"},{"value":"fail"}]}}
    """, inspection, "inspections");
foreach (var declaration in schema.Declarations)  // the form, and a section per checkbox group
    hints.Declare(declaration);
// schema.Gaps -> what the declaration cannot carry: min=0 on qty, the options of result

// 2) A filled form: its values arrive as text, and are typed by the declaration.
await engine.AcceptAsync(inspection, FormdownAdapter.AdaptData(
    """{"lot":"L-1","qty":"12","result":"pass"}""", schema.Hints));
await engine.ProjectAsync(inspection);

var rows = (await engine.QueryAsync(inspection, QuerySpec.All)).Rows;
// rows[0].Fields["qty"] -> 12, a number the projection can sum
```

## Architecture

Ten ports define the engine; everything else composes them.

| Port | Responsibility |
|------|----------------|
| `IRawStore` | Append-only source of truth. Owned by Formbase. A correction is a new append naming its record; a retirement is an append too. The one exception: a document's content can be erased, and its place stays. |
| `IIntakeService` | Accept documents (raw-first, no declaration required), optionally as a version of a keyed record, and retire records. |
| `IFieldHintSource` | Supply the declared structure for a form type — the input to schema proposal. |
| `IFieldHintHistory` | Keep every declaration a form type has had, named by a sequence the store counts — so a declaration can be read back as it was. The built-in sources implement it beside `IFieldHintSource`. |
| `ISchemaProposer` | Propose a table schema for a form type — the seam where schema intelligence plugs in. |
| `IProjector` | Rebuild the projected table from raw — brought to the declaration and rewritten record by record, never emptied, so a reader of the table finds every record throughout (on MorphDB the same table, so what is bound to it stays). |
| `IProjectionState` | Record what the last completed projection did — the watermark it reached, and the `ProjectionSkip`s and `ProjectionFieldSkip`s it produced. |
| `IProjectionTrigger` | Decide whether a form type's projection should run *now* — the seam where projection-automation policy plugs in. Pure decision; the host owns the cadence. |
| `IRecordQuery` | Query projected records; distinguish not-projected / stale / unavailable. |
| `IProjectionStore` | The typed-table target — the adapter seam over the backing database. |

**Projects**

- `Formbase.Core` — primitives, the ports above, the projector/intake/query services, and in-memory implementations. **Zero external package dependencies.**
- `Formbase.MorphDb` — `IProjectionStore` implemented over `MorphDB.Client`, plus `AddMorphDbProjectionStore`. A thin translation layer; all projection policy stays in the core.
- `Formbase.Postgres` — the durable, append-only `IRawStore` over PostgreSQL (direct Npgsql, never through MorphDB), plus the durable `IProjectionState` and `IFieldHintSource` adapters. Registration helpers: `AddPostgresRawStore`, `AddPostgresProjectionState`, `AddPostgresFieldHints`. Appends are serialized so watermark assignment order equals commit order.
- `Formbase.Sqlite` — `IRawStore`, `IProjectionStore`, `IProjectionState` and `IFieldHintSource` in one SQLite file, for a process with no database server: `AddSqliteRawStore(cs)` and `AddSqliteProjection(cs)` over the same connection string (two different files are refused — projection state names raw positions). Raw watermarks are never reused, so a restarted process finds its documents and its projections current; delete the file to start over. Erased content is overwritten in the file and its `-wal` log is emptied, so it is in neither's bytes; where another connection was reading at that moment the log keeps it until the erasure is repeated or the last connection closes, and a file an earlier version removed content from needs one `VACUUM`. Decimals, instants and case-insensitive text compare as they do on every other store (the shared contract tests run against it). Declared relations are not materialized. The file also keeps Formbase's own tables, under the `fb_` prefix every declaration writer reserves — a declaration naming an `fb_` table, or a table another form type already projects into, is refused (`DeclaredTableName`, `TableNameInUseException`).
- `Formbase.DependencyInjection` — `AddFormbaseCore` / `AddFormbaseInMemory` wiring. Each adapter package ships its own registration helper, so this package stays free of adapter dependencies.

**Design decisions worth knowing**

- **`ISchemaProposer` is the seam for schema intelligence.** `HintSchemaProposer` reads declared field hints, and the LLM-backed proposer in `Formbase.SchemaIntelligence` plugs into the same port, composed declared-first — no core change. Both stay within one FormType; inferring an ontology across FormTypes is not built on this port and is [Eyu](https://github.com/iyulab/Eyu)'s job. The port's job is to **read what a form already declares**, not to invent structure from values: looking at a `product_name` column alone can never tell you whether it is a snapshot, a denormalization, or a mistake. The form can — a "filled-in" box and an "attached" box are different boxes.
- **Raw lives in Formbase, not MorphDB.** Formbase owns its source of truth, so a MorphDB outage never blocks intake or document reads, and re-projection is a full scan Formbase controls rather than something tunneled through a REST API.
- **`FormType` never reaches MorphDB.** Projected tables are generic; the form concept is a Formbase-internal string.
- **Layout is outside; structure is inside.** How a form is laid out, rendered, or printed is an adapter/UI concern and never enters the engine. Which parts of a form define an entity boundary is *derivation policy* and belongs in the core; the vocabulary that carries the distinction is declared through `FieldHint`/`RelationHint` (see below).

### Reading a declaration back

A form type's declared vocabulary — the identity/display split (`SourceKey`), the time binding
(`FieldBinding` plus its target), relations, and the declaration version — travels declaration →
proposal → projection → fingerprint. To read it back, resolve the proposer the engine itself
projects through:

```csharp
var proposer = provider.GetRequiredService<ISchemaProposer>();
var schema   = await proposer.ProposeAsync(qc);   // null when nothing is declared yet

foreach (var column in schema!.Columns)
{
    // column.Name          — the projected column
    // column.ExtractionKey — the raw key it reads from (SourceKey when it differs)
    // column.Binding       — Stored / Snapshot / Reference
    // column.BindingTarget — "table.column" for a bound field
}
// schema.Relations, schema.DeclarationVersion
```

What that call does and does not answer:

- It reports **what the current declaration proposes**, not what the projected table currently
  holds. `engine.GetProjectionStatusAsync(qc)` closes the gap: a redeclaration changes the
  fingerprint, so the status reads `Stale` even when no new document arrived.
- With `Formbase.SchemaIntelligence` registered the same call returns declaration and inference
  composed — declared axes carried through unchanged, undeclared columns answered by the model,
  the declaration winning on conflict. The read-back is the same call either way.
- A `FieldBinding.Reference` column whose target carries a lookup pair (`EntityRef` with a lookup
  and a via field) is computed when it is read. One declared **without the pair cannot be
  resolved**: it projects empty, and each `ProjectAsync` names those columns in
  `ProjectionResult.UnresolvedReferences`.
- A query that sets `QuerySpec.ReferenceSources` gets, on each row, where each reference value was
  read from (`RecordRow.References`): the target record, and whether one was found (`Resolved` —
  its field may still be empty), none matched (`NoTarget`), or the target could not answer
  (`TargetUnavailable`) — read with the value, so a value can be cited by its record.

Declaring is deliberately not on this port — it belongs to whichever `IFieldHintSource` you
registered (see the durable composition below).

### Durable composition

`Formbase.Postgres` needs PostgreSQL 15 or later, the oldest major the PostgreSQL project still
supports. Its live contract runs against both ends of that range: PostgreSQL 15 and the newest
released major, 19. From 18 the official `postgres` image keeps its data in a directory named for the
major version under `/var/lib/postgresql` and refuses a volume mounted at `/var/lib/postgresql/data`;
with an 18 or later image, mount the volume at `/var/lib/postgresql`. Changing only the image tag of an
existing database does not upgrade its data — that needs `pg_upgrade`, or a dump and restore.

The three Postgres registrations belong together. Registering only the raw store leaves the
projection state and the field hints in process memory, so a restart forgets the projection —
a query then answers `NotProjected` even though both databases still hold the data.

Every MorphDB schema and data request is scoped to a project, so the composition also needs a
provisioned project: a one-time `POST /api/projects` (the response body carries the `id`),
which stays the consumer's responsibility — the engine never administers MorphDB. Register the
store with that id:

```csharp
services.AddFormbaseCore();
services.AddPostgresRawStore(connectionString);        // raw = source of truth
services.AddPostgresProjectionState(connectionString); // the engine's own ledger
services.AddPostgresFieldHints(connectionString);      // what a form type projects into
services.AddMorphDbProjectionStore(morphDbUrl, provisionedProjectId, morphDbSecret); // secret: null when MorphDB does not enforce them
```

The bare `AddMorphDbProjectionStore(morphDbUrl)` overload leaves the client unscoped: intake
still works (raw-first), but the first projection fails with the server's `MISSING_PROJECT`.
Use it only when the client factory overload supplies the scope another way.

One operational note: the durable stores share a connection pool, so an outage that fails a
rebuild can also fail the state cleanup that follows. The caller always sees the original
rebuild failure — the cleanup's own exception rides on `Exception.Data` under
`Projector.ClearFailureDataKey`, where a host can log it.

Declare hints through the concrete source, since declaring is not on the port:

```csharp
var hints = provider.GetRequiredService<PostgresFieldHintSource>();
await hints.DeclareAsync(new FormTypeHints(type, "qc_table",
    [new FieldHint("serial", ColumnType.Text, Nullable: false)]));
```

### Running the whole instance

Embedding the engine is one way to use it. The other is to run it: `docker-compose.yml` stands up
the host, the MorphDB it projects into, and the PostgreSQL both keep their state in.

```bash
cp .env.example .env
docker compose up -d --build
curl http://127.0.0.1:8080/health/ready
```

`--build` is not optional the way it usually is. The host service is built from this tree rather
than pulled, and `up` on its own reuses whatever image the last build left behind — so a checkout
that has moved on since then comes up serving the older one, silently. The readiness endpoint is
what tells the two apart: it is the one that answers for the stores, and a build that predates them
answers `404` where a current one answers `200`. `GET /settings` answers either way, which is why
it is not the check to open with.

Two things about the shape are worth knowing, because both are decisions rather than defaults.

**The project id is written down, not discovered.** `POST /api/projects` answers with the id it
generated, but a manifest is authored before anything runs and has nowhere to put a value that
appears at startup. So `.env` names the id, the start-up step creates the project under it, and the
host is configured with the same constant. Re-running is a no-op rather than a second project.

**The two services are split by database, not by schema.** MorphDB creates, drops and rebuilds
physical schemas — that is what it is for — and Formbase keeps the raw stream those projections are
rebuilt from. Both still run in one PostgreSQL container; the boundary costs nothing and does not
depend on a neighbour staying out of reach.

Point the host at a MorphDB you already run with `FORMBASE_MORPHDB_URL`. The project named in
`.env` is then created on that instance, and the bundled one can come out of the file.

## Measured beside Marten and doing it by hand

[benchmarks/README.md](https://github.com/iyulab/Formbase/blob/main/benchmarks/README.md) sets Formbase beside Marten, a `jsonb` column with a hand-written view, and a typed table with
migrations: what each one still holds after a form has changed three times, how long the table takes to build again, and what
writing and keeping cost. Formbase is ahead at saying what a changed form left out and at keeping the table whole while it is built again, and behind on time.

## Building and testing

```bash
dotnet build Formbase.slnx
dotnet test --solution Formbase.slnx   # default suite — no Docker required
```

Live tests stand up real backing services via Testcontainers and are excluded from the default build. The two suites need different things, so each has its own switch:

```bash
dotnet test --solution Formbase.slnx -p:IncludePostgresLiveTests=true   # Docker only — self-contained
dotnet test --solution Formbase.slnx -p:IncludeMorphDbLiveTests=true    # Docker only — the fixture seeds its own project
dotnet test --solution Formbase.slnx -p:IncludeLiveTests=true           # umbrella: both
```

The durable suite also runs **the HTTP host itself** over both live services — intake, declaration,
projection, query and removal, plus a second host over the same databases seeing everything the first
one did. Testing the surface against the in-process stores proves it is wired to *a* store; this is
what proves it works over the ones a deployment runs.

Both suites are self-contained: each fixture starts what it needs and, for MorphDB, provisions the project its requests are scoped to. Set `FORMBASE_MORPHDB_URL` to run the MorphDB suite against an already-running service instead of starting one. Readiness waits are bounded at two minutes, so an unreachable service fails the run rather than stalling it.

The deployable shape has a check of its own:

```bash
scripts/compose-durability-check.sh    # Docker only — stands the compose file up and tears it down
```

It writes a document, restarts the host, and reads the document back. That sequence is the point:
leave `Formbase__Store` out of the compose file and the host starts on its in-process stores and
answers every request exactly as a durable one does — the only difference visible from outside is
what is still there after a restart.

## Roadmap

Implemented:

- Raw-first intake, append-only raw store, idempotent re-submission
- **Record identity** — a document may name its record with a `RecordKey`; the projection shows each record once, its latest document, and a retirement takes it out while the raw stream keeps every version (`RecordFold` is the same fold for any reader of the stream)
- **Durable Postgres raw store** — Formbase-owned source of truth over Npgsql, contract-verified against a real PostgreSQL (including concurrent appends); the in-memory raw store remains the reference implementation
- **Durable Postgres projection state and field hints** — `PostgresProjectionState` and `PostgresFieldHintSource` survive a restart alongside the raw store, closing the gap where a restarted process forgot a projection that both databases still held
- Hint-driven projection (a rebuild on a shape change — on MorphDB in place, keeping the table and the row-level security policies, webhooks and subscriptions bound to it; only the documents appended since the last run when nothing else changed — with the same result), deterministic value mapping, skip recording, staleness detection
- **Shape-aware staleness** — the projection state records a `ProjectionStamp` (watermark + table name + schema fingerprint of what was materialized). Redeclaring hints without re-projecting reads `Stale` even though no document arrived; a declaration that moved to a new table name reads `NotProjected` instead of masquerading as a transient backend outage
- Record query with not-projected / stale / unverified / unavailable distinction, and deterministic ordering/paging
- MorphDB projection-store adapter — the projection-store contract runs end-to-end against the published MorphDB server image; the `morphdb-live` CI job repeats that run on every push, watching for client/server drift
- **HTTP surface** (`Formbase.Host`) — intake with a first-class idempotency key, raw reads (a document by id, or a form type's stream page by page — every field, declared or not), declarations read, put in force and removed, projection runs and state, and record queries, described by a generated OpenAPI document and held to the [API reference](https://github.com/iyulab/Formbase/blob/v0.44.0/docs/API.md) by a parity gate. A container image is — published to `ghcr.io/iyulab/formbase` from the same Dockerfile `docker-compose.yml` builds (see [Install](#install))
- DI composition and contract test suites for the store ports
- **Absence accounting** — a projection distinguishes a field a document never had from one explicitly written `null`: `ProjectionResult.AbsentFieldCounts` reports, per column, how many landed rows left out a field their own declaration asked for, and `NotYetDeclaredFieldCounts` how many came from documents accepted before that column was declared. The other direction is named too: `UndeclaredFields` lists what the documents carry and no column reads. Each document remembers the declaration it was accepted under (`declarationSeq`), and the declarations a form type has had are kept and can be read back, so a document is read by the form it was written on ([Formology](https://github.com/iyulab/Formology) rule 17). A document stored before this was recorded reads back with an unknown declaration and keeps the earlier counting
- **Projection triggers** — `IProjectionTrigger` (watermark-lag policy) plus `ProjectionSupervisor`; the hosting cadence (timer, hook) stays with the host
- **LLM schema proposer** — `Formbase.SchemaIntelligence` implements `ISchemaProposer` over any `IChatClient` (provider-agnostic via Microsoft.Extensions.AI), with strict proposal parsing and a hallucination guard; graduated from its spike after live-model quality measurement (100% parse/projection survival, zero required-flag violations across a six-shape catalog). Registering it **composes** over the declared structure rather than replacing it — the declaration answers for what it states, the model for the rest, and the declaration wins on conflict, because a proposer that reads values never held the fact
- **Declaration vocabulary** — a form type's hints carry four axes beyond name/type/nullability: identity-vs-display (`SourceKey`, so a renamed field keeps its data — a top-level key or a JSON Pointer to a nested value — and `BusinessName`, the name a person reads it by — a field's, and the form type's own), computed fields (`Derivation`: a Unix time as a timestamp, a time rounded down to a unit, or one part of a time — computed at projection in UTC and stored as an ordinary column), time binding (`FieldBinding` Stored/Snapshot/Reference with a target), relations (`RelationHint`, each form type still its own table), and a declaration version. Each survives declaration → proposal → projection → fingerprint, and is readable back through the proposer (see [Reading a declaration back](#reading-a-declaration-back)); defaults reproduce the pre-vocabulary shape
- **Tri-state projection integrity** — if a failed rebuild's state cleanup also fails, the stamp is marked unverified and a query throws `ProjectionUnverifiedException` rather than serving a half-built table as fresh

Known gaps (audited 2026-07-20 against Formology):

- **A reference without a lookup is declared, not executed** — a `FieldBinding.Reference` (true-now) column whose target says how to find the record (`EntityRef` with a lookup and a via field) is computed when it is read, in every store; one declared without a lookup cannot be, so it projects **empty** and the column is named in `ProjectionResult.UnresolvedReferences`; it is never filled with the document's own copy, which would be a wrong value wearing a plausible face.
- **`RelationHint.Kind.Reference` is not materialized as a virtual FK** — the MorphDB adapter now materializes `RelationHint.Kind.Child` relations (a redeclared parent creates one against MorphDB once the child table it names exists, non-enforcing so a rebuild orders freely), but `Reference`'s declaration axis names only the FK column on the declaring side, not which column it matches on the target — `Child`'s answer (the same field name on both sides) does not carry over. The FK column data projects normally either way; only the optional relation link is what stays undeclared to MorphDB for `Reference`.

Planned (later stages, each its own effort):

- More input adapters that produce `FormType` + `Document` — `Formbase.Formdown` ships for formdown forms; the `Formbase.M3L` spike now fills the vocabulary axes it once measured as gaps, and productizing it is a separate decision
- Non-blocking re-projection

## License

Apache License 2.0 — see [LICENSE](./LICENSE).

That is the license of Formbase itself, and what the server image's `licenses` label names. The image also carries .NET, parts of Ubuntu and NuGet
packages under their own licenses: they are in `/licenses` in the image, and for the images up to `0.44.0`, which have no such folder,
in [docs/image-notices](docs/image-notices/README.md).
