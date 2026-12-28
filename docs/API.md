# HTTP API

> The released version is **0.44.0**, and the documents that describe it are the tree at its tag —
> open a file at `v0.44.0` to read the reference for what you can install today.
>
> A `Since x.y.z` marker names a **Formbase** version. Statements about the MorphDB a deployment
> runs against are written in prose, because that version moves on its own line.

The host serves the engine over HTTP so a consumer does not have to be a .NET process in the same
container. The library stays what it is: embedding the engine directly remains supported, and this
surface is a packaging of it rather than a replacement.

Everything here follows from one property of the engine — **the raw store is the source of truth and
a declaration is never required to accept a document.** Intake and raw reads therefore work
unconditionally; everything about projections is a state a caller can read rather than a
precondition they must satisfy.

```yaml
POST   /formtypes/{type}/documents     # Accept a document
GET    /formtypes/{type}/documents     # Read a form type's stream, page by page
GET    /formtypes/{type}/rows          # Read a repeated section's rows, through its parent's stream
GET    /documents/{id}                 # Read a stored document
GET    /formtypes/{type}/declaration   # Read the declaration in force
GET    /formtypes/{type}/declaration/history   # List the declarations the form type has had
PUT    /formtypes/{type}/declaration   # Put a declaration in force
DELETE /formtypes/{type}/declaration   # Remove it, and the projection it built
POST   /formtypes/{type}/projection    # Build the projected table, or bring it forward
GET    /formtypes/{type}/projection    # Read projection state
GET    /formtypes/{type}/projection/skips  # Read what the projection could not map
GET    /formtypes/{type}/records       # Query projected records
DELETE /formtypes/{type}/records       # Retire a record (?recordKey=)
POST /formtypes/{type}/erasures       # Erase the content of a document or a record (needs an erasing key; Since 0.43.0)
GET    /settings                       # What this instance was composed as
GET    /openapi/v1.json                # The generated OpenAPI document
```

The OpenAPI document is generated from the endpoints themselves, so it is the machine-readable form
of this page and cannot drift from what is served.

---

## What this instance is

```http
GET /settings
```

```json
{
  "namespace": "default",
  "storeProfile": "durable",
  "durable": true,
  "storage": { "schema": "formbase", "morphDbProjectId": "6f1a6f6e-0000-4000-8000-000000000001" },
  "schemaIntelligence": { "installed": true, "model": "gpt-4o-mini" }
}
```

Deployment choices, fixed when the process started — so this is a read. A settings write would be
offering to change what stores are behind the ports of a running host, and the answer to that is a
new process.

**`durable` is the one to check.** An in-process host answers every request exactly as a durable one
does and loses the documents at the next restart; nothing else about a response distinguishes them.

**`storage` is where a durable host keeps its data** — the PostgreSQL schema and the MorphDB project;
`null` for the in-process stores. It is reported apart from `namespace` because the two are not the
same thing: two hosts reporting the same `storage` read and write the same data, whatever namespace
each serves (see below). The connection itself is not reported.

**`schemaIntelligence` is an extension, not a requirement.** Supply a model endpoint, key and name
and the engine infers structure for fields nobody declared; supply none and every other capability is
unchanged — the host starts without model credentials, always. Supplying only some of the three is
the one thing refused at startup: a host with half of them looks like it has intelligence installed
and fails on the first proposal. Credentials are never reported back.

---

## Who may call

```
Formbase__Access__Keys__0=<a generated key of at least 32 characters>
```

With no key configured — the default — the host answers every caller that can reach it, and logs a
warning saying so when it starts; keep such a host on a network only its callers reach. With one or
more keys configured, every request except the probes (`/health`, `/health/live`, `/health/ready`) must
present one of them:

```http
Authorization: Bearer <key>
```

*Since 0.43.0.* Erasing content takes a key of its own. `Formbase__Access__EraseKeys__0` configures one — it is an access key that may
also [erase](#erasing-content) — and with none configured nobody may, on a host without access keys too.

A missing key and a wrong one are refused alike, with `401` and `/problems/access-key-required`.
`/settings` and `/openapi` are not exempt: they name where the data is kept.

A key identifies a calling **service**, not a person — the host still knows nothing about who uses the
data it holds. Configure two keys while rotating one, so callers can move to the new key before the
old one is removed. A key shorter than 32 characters is refused at startup as a configuration error.

### What the host trusts, and what leaves it

- **The key is the only credential, and it opens the whole host.** Any request carrying a valid key may read every
  stored document, every projected record and `/settings`, and may write through every endpoint. The host has no
  per-caller permissions to narrow that; put them in the service that holds the key.
- **No other header establishes anything.** The `Formbase-Namespace` header only says which namespace the caller
  believes it is addressing; a request naming another namespace than the one this host serves is refused with `404`
  (`/problems/unknown-namespace`), never answered from this host's data. Client addresses and forwarding headers are
  not read.
- **The host does not configure TLS.** The key travels as a bearer token, so serve the host behind a TLS-terminating
  proxy or keep it on a network only its callers reach; a key sent over plain HTTP can be read by anyone on the path.
- **The probes carry no data.** `/health`, `/health/live` and `/health/ready` answer without a key and report status
  only.
- **Documents leave the host only through the optional model.** When a model endpoint is configured and a form type
  has fields nobody declared, projecting that form type sends up to 20 of its stored documents, in full, to that
  endpoint to infer the missing structure: the earliest ones, and (*Since 0.43.0*) a later one that brings a field none of those has, in
  place of one that adds nothing. Superseded documents are among them, since the stream is the history. With no model configured nothing is sent anywhere. Choose the endpoint as
  you would choose where the documents themselves may be stored.

---

## Which data a request is addressed to

A host serves one namespace — the connection, schema and projection target it was composed with.

```http
Formbase-Namespace: orders-eu
```

**Omit the header and the request addresses the host's own namespace**, which is what makes a
single-namespace deployment usable without every caller knowing its name. A request naming a
namespace this host does not serve is refused with `404` rather than answered from the one it does:
answering would hand back someone else's rows under the name that was asked for.

The name comes from configuration (`Formbase:Namespace`, `default` when unset). The header is on the
surface even where the selection is degenerate, because one added later would mean rewriting every
request written without it.

The namespace's contents are the triple the host was composed with — the PostgreSQL connection and
schema holding the raw stream, and the MorphDB project holding the projected tables. **The name does
not choose them.** The `404` above checks which host a request reached, not where that host's data
lives, so several namespaces sharing one PostgreSQL and one MorphDB need a different
`Formbase__Schema` and `Formbase__MorphDb__ProjectId` each; `GET /settings` reports both as `storage`,
so two hosts can be compared.

**The schema remembers the namespace it holds.** The first durable host to use a schema records its
namespace there, and a host configured with another name over that schema refuses to start. A host
whose database could not be reached when it started makes the same check before its first request,
answering `503` `/problems/namespace-unverified` until the check passes (`/settings` still answers),
and stops if it finds the schema holding another name. Either way the process exits with code `78`
(`EX_CONFIG`), the code every configuration the host refuses ends with. **The MorphDB project's tables
remember the raw stream they were built from.** Every projected table carries the store id of the
schema whose documents filled it (a value generated with the namespace record, so two schemas configured
under the same namespace name still differ), and a host whose projection would replace a table built
from another schema refuses with `409` `/problems/projection-table-owned-elsewhere` and leaves that table
as it was. Tables built before this carry no mark and are replaced as before; the rebuild marks them.
Keeping the project apart per namespace is still the configuration to use — the mark turns a mistake
from silent replacement into an error.

**Upgrading a deployment where two namespaces already share a schema.** Hosts from before the schema
recorded its namespace could share one, each serving the other's documents. The first host to start
over such a schema claims it, and the others then refuse — so decide which namespace keeps the schema,
and start that host first and alone rather than all of them together, which leaves the choice to
whichever starts first. Give each other namespace its own schema and project. The documents they wrote
while sharing stay where they are, under the namespace that claimed the schema: the raw stream does
not record which host wrote a document, so they cannot be told apart afterwards. A host running the in-process stores has that triple
only notionally, and loses it on restart; see the README for selecting the durable profile.

> Authentication and authorization are not on this surface. Namespacing says *which data*, not *who
> you are* — put the host behind a proxy that answers the second question.

---

## Accepting a document

```http
POST /formtypes/orders/documents
Idempotency-Key: 0f0e9a2c-3d4b-4c11-9a1e-6b8d5f2a7c33
Content-Type: application/json

{ "customer": "ada", "total": 42 }
```

```json
{ "documentId": "0f0e9a2c-3d4b-4c11-9a1e-6b8d5f2a7c33", "formType": "orders", "recordKey": null }
```

The document is stored **verbatim**. Nothing interprets it at intake — not a declaration, not a
type check — so a form type with no declaration accepts documents exactly as one with a declaration
does, and they wait in raw until a shape is declared for them. Six things are refused: a body that is
not a JSON object (`400` `/problems/invalid-request`) — a document is a set of fields, so an array, a
number, a string or `null` is not one, and an array of documents sent to this route is refused instead of
being stored as one document whose body is the array; an object that names a property twice (`400`
`/problems/invalid-request`) — JSON leaves its meaning open and stores disagree on it, so it could not be
given back as it was sent; a string or property name — or a record key — that carries the character U+0000
(`400` `/problems/invalid-document`, naming where) — a durable store (PostgreSQL's `jsonb`) cannot hold it
and refuses it for good, so it is refused the same on every store instead of being answered as an outage to
retry; a string or property name that carries half of a surrogate pair (an escape such as `\ud800` without its
other half — `400` `/problems/invalid-document`), which no store can hold as text either; a body that nests
objects and arrays deeper than 32 levels (`400` `/problems/invalid-document`, naming where) — a stored document
comes back wrapped in a response, and one that fills a reader's usual limit of 64 by itself could be stored and
not read back (past 64 levels the body is not read at all: `400` `/problems/invalid-request`; both of these
refusals are *Since 0.40.0* — until then half a surrogate pair answers `500` and nesting is accepted to 64 levels)
— and a document under a form type that is a [repeated section](#repeated-sections)
of another (`409` `/problems/form-type-is-a-section`), whose rows arrive inside the parent's documents.

**`Idempotency-Key` makes a retry safe.** The key becomes the document's identity, so re-sending the
same request lands on the same document rather than a second copy, takes no new position in the
stream, and answers exactly as the first call did — a reply that revealed which attempt it was would
teach callers to tell them apart, which is the opposite of what the key is for.

**A key belongs to one request.** Sent again with another form type, or with the same form type and
a different body or record key, it is refused with `422` `/problems/idempotency-key-reused` — that is a second
request wearing the first one's key, not a retry of it, and answering it as a retry would report a
document that was never stored while dropping the one that was sent. The document already held under
the key is unchanged. Bodies are compared as JSON values: property order and whitespace do not make a
retry a different request, and a number is the same number however it is written (`100`, `1e2`).

The key travels in a header rather than in the body, and that is forced rather than chosen: the body
is kept verbatim, so a key written into it would become part of the document. It must be a UUID; a
value that cannot be an identity is refused rather than ignored, since ignoring it would stop
deduplicating without saying so.

Without the key, each submission is a separate document.

---

## Correcting and retiring a record

A document is never changed once stored — **a correction is a new append**. To say which record it
corrects, name the record with `recordKey`:

```http
POST /formtypes/orders/documents?recordKey=order-1041
Content-Type: application/json

{ "customer": "ada", "total": 45 }
```

```json
{ "documentId": "7c2e4b1a-9d3f-4e5a-8b6c-1d2e3f4a5b6c", "formType": "orders", "recordKey": "order-1041" }
```

Every document sent under the same key is a version of one record. **The projection shows each record
once — its latest document** (the highest watermark), so a corrected record is one row with the
corrected values and a count counts it once. The earlier documents stay in the raw stream: the history
is kept, the projection shows the present.

To take a record out, retire it:

```http
DELETE /formtypes/orders/records?recordKey=order-1041
```

```json
{ "documentId": "3a4b5c6d-7e8f-4a1b-9c2d-e3f4a5b6c7d8", "formType": "orders", "recordKey": "order-1041" }
```

**Retiring is not erasing.** A retirement is an append too — a document with no body — so the record's history stays
readable and the projection stops showing it. To take the content itself out, [erase it](#erasing-content) (*Since 0.43.0*). Sending a document under the key again brings the record back.
Nothing checks that the key was ever used; retiring an unknown key appends a retirement and changes
no row. `Idempotency-Key` works here as it does for intake.

- **The key is yours and opaque.** It is compared exactly as sent — not trimmed, not case-folded,
  not Unicode-normalized — and any string works, including a path or non-ASCII text; percent-encode it
  in the query. It is scoped to the form type: the same key under two form types names two records.
- **Normalize keys you derive from names.** The same text in two normalization forms is two keys, and
  file names in particular arrive in either form depending on the system that wrote them (NFC on most,
  NFD from some). Pick one form — NFC is the usual choice — and apply it before sending.
- **It travels in the query**, not a header (a key is often not ASCII, which headers do not carry
  well) and not the body (which is stored verbatim).
- A blank `recordKey` is refused with `400` rather than read as absent — a caller that meant to name a
  record and sent nothing would otherwise add a second one.
- **A document without a key is a record of its own**, as every document was before keys existed.
  Keyed and unkeyed documents can share a form type.
- **A record read says which record each row is** — `record.key` is the key (null for a document sent
  without one), `record.document` the document the record stands on now. After a correction the key is
  the same and the document is the correcting one, so remember a record by its key; a document without
  a key cannot be corrected, so its document is its identity. The key is not one of the row's `fields`.
  See [Querying records](#querying-records).

---

## Erasing content

*Since 0.43.0.* A stored document is never changed, with one exception: its content can be taken out — a password sent by mistake, personal
data somebody asked to have removed.

```http
POST /formtypes/orders/erasures
Authorization: Bearer <an erasing key>
Content-Type: application/json

{ "recordKey": "order-1041", "reason": "removal requested by the customer" }
```

```json
{
  "formType": "orders",
  "documents": [
    {
      "documentId": "7c2e4b1a-9d3f-4e5a-8b6c-1d2e3f4a5b6c",
      "watermark": 14,
      "recordKey": "order-1041",
      "erased": { "at": "2026-12-23T09:30:00+00:00", "reason": "removal requested by the customer" }
    }
  ],
  "projectionCleared": true,
  "unclearedTables": [],
  "notReached": [
    "backups of the stores",
    "the database's own log, and space it has not reused yet",
    "whoever read the content before: applications, exports and webhooks of the projected table, a configured model"
  ]
}
```

Name either `recordKey` — every document stored so far under it — or `documentId`, one document. It cannot be undone.

- **Who may.** Only a caller presenting a key configured under `Formbase:Access:EraseKeys`; an access key that may write
  may not erase, and with no erasing key configured the request is `403` `/problems/erasure-not-allowed` for everybody.
- **What stays.** The document's place: its id, watermark, record key, append time and declaration. It reads back with a null
  `body`, `"retired": false` and `erased`, which gives the time and the reason. A record key is not content — if yours names a
  person, it stays.
- **The reason is kept.** One line of at most 200 characters; do not repeat in it what is being erased.
- **The projection.** The rows are removed from the form type's table, from its repeated sections' tables and from tables an
  earlier declaration named, without a rebuild. An erased document counts as a retirement does: when it was its record's
  latest, the record leaves the projection, and the version before it does not come back. A document sent under the record
  key later, with a new `Idempotency-Key`, is a record again.
- **`projectionCleared: false`** means the content is gone from the raw store and a projected table may still answer it — the
  projection store did not answer, or another host over the same stores was projecting at that moment. `unclearedTables` names the
  tables when they are known. Send the same request again; repeating it is always safe, and the first reason stands.
- **The same `Idempotency-Key` stores nothing again**: `410` `/problems/document-erased`, so a sender that retries does not
  put the content back.
- **What it does not reach** is in `notReached`, in every reply. A copy somebody already read is theirs to remove.
- **In an application that embeds `Formbase.Sqlite`** the file is the application's own, and the content leaves its bytes too: it is
  overwritten where it stood and the `-wal` log is emptied. Two cases are left to the application. A connection that was reading
  while the content was erased keeps the log; erase again when it is done, or let the last connection close. And a
  file that 0.43.0 or earlier wrote may hold removed content in its free space: run `VACUUM` and then
  `PRAGMA wal_checkpoint(TRUNCATE)` on it once.

Nothing with content under the name is `404` `/problems/no-such-document`; a retirement has no content to erase.

---

## Reading a document

```http
GET /documents/0f0e9a2c-3d4b-4c11-9a1e-6b8d5f2a7c33
```

```json
{
  "documentId": "0f0e9a2c-3d4b-4c11-9a1e-6b8d5f2a7c33",
  "formType": "orders",
  "watermark": 12,
  "appendedAt": "2026-08-04T09:30:00+00:00",
  "body": { "customer": "ada", "total": 42 },
  "recordKey": null,
  "retired": false,
  "declarationSeq": 2,
  "erased": null
}
```

**This always works.** It reads the raw store, so it answers whether or not the form type has ever
been projected — the body comes back as it was sent, and `watermark` is the document's position in
that form type's append-only stream.

A retirement reads back with `"retired": true`, its `recordKey`, and `"body": null`. Read `retired`
rather than testing the body: a document whose content is the JSON value `null` has a null body too.

**`erased`** (*Since 0.43.0*) is null for a document that holds its content. Where the content was [erased](#erasing-content) it says when and
why, with `"body": null` and `"retired": false`.

**`declarationSeq`** says which declaration the document was accepted under: the `sequence` that
`GET /formtypes/orders/declaration/history` lists, so `GET /formtypes/orders/declaration?seq=2` reads the form
as it was when the document came in. It is stamped once, at intake, and a declaration written later does not
change it. **`0`** means no declaration was in force — intake does not need one, so a document is accepted before
the first is written, or after it was deleted. **`null`** means it is not known: the document was stored before the
store kept this, or it is a retirement (which has no content to read against a declaration), or the host's
declaration source keeps no history. The declaration and the raw store are two stores, so a declaration written in
the instant between intake reading the declaration and storing the document is not seen: the stamp is the
declaration intake saw.

---

## Reading a form type's stream

```http
GET /formtypes/orders/documents?after=12&limit=100
```

```json
{
  "documents": [
    {
      "documentId": "5b1d0c7e-8a0f-4f5e-9c2d-3e4f5a6b7c8d",
      "formType": "orders",
      "watermark": 13,
      "appendedAt": "2026-08-04T09:31:00+00:00",
      "body": { "customer": "ada", "total": 42, "note": "rush" },
      "recordKey": null,
      "retired": false,
      "declarationSeq": 2,
      "erased": null
    }
  ],
  "rawHead": 13
}
```

Each document carries **`declarationSeq`**, the declaration it was accepted under — see *Reading a document*.

**This always works, too** — it reads the raw store, so it answers before a declaration exists and
after one does, and it carries every field the documents were sent with. That is what it is for: a
declared projection answers only for its declared columns, and a single read needs an id you were
handed at intake, so this is the one place a caller that did not send the documents can see what
nothing has declared yet.

Each document has the shape a single read returns. They come oldest first — every append, corrections
and retirements included, because the stream is the history. A reader that wants the current records
keeps, per `recordKey`, only the latest document and drops a key whose latest is a retirement or was [erased](#erasing-content) (*Since 0.43.0*, with the `erased` member above).

**Page by watermark.** `after` is the last watermark you received (omit it, or send `0`, to start
from the beginning); the next page begins after it. `rawHead` is the form type's latest watermark,
read before the page, and the page never reaches past it — so you have read everything when the last
watermark you received equals `rawHead`, and a page read at that point comes back empty rather than
refused. Documents appended while you page wait for your next request.

- **`limit`** — defaults to `100`, at most `1000`. `limit=0` returns no documents and only
  `rawHead`: the cheap way to ask whether anything new has arrived.
- A `limit` outside `0`–`1000` or a negative `after` is refused with `400`
  `/problems/invalid-request` rather than adjusted. A page cut short to the server's maximum without
  saying so would read as the end of the stream.

A form type that has never received a document answers an empty page with `rawHead: 0`.

The stream is read-only and unfiltered by design. Selecting documents by their content is what a
declaration and its projection are for; the raw store is append-only, so nothing here changes it.

---

## Reading the declaration

```http
GET /formtypes/orders/declaration
```

```json
{
  "formType": "orders",
  "tableName": "orders",
  "declarationVersion": 1,
  "fields": [
    { "name": "total", "type": "integer", "nullable": false, "sourceKey": null,
      "binding": "stored", "bindingState": "stored", "target": null, "businessName": "Order total", "formerSourceKeys": ["amount"] },
    { "name": "customerName", "type": "text", "nullable": true, "sourceKey": null,
      "binding": "reference", "bindingState": "reference", "target": { "formType": "customers", "valueField": "name",
                                          "lookupKey": "id", "viaField": "customerId" },
      "businessName": null },
    { "name": "customerId", "type": "text", "nullable": true, "sourceKey": null,
      "binding": null, "bindingState": "stored", "target": null, "businessName": null }
  ],
  "relations": [
    { "name": "lines", "kind": "child", "target": "orderlines", "keyField": "orderId" }
  ],
  "businessName": "Sales order",
  "indexes": [ { "fields": ["customerId"] } ],
  "sectionOf": null
}
```

A field that left its `binding` out reads `"binding": null`, and **`bindingState`** says what the declaration amounts to for it.

This is the shape the next projection run will build. A form type with no declaration answers `404`
`/problems/no-declaration` — a state to read, not a failure to recover from.

#### Reading an earlier declaration

Every declaration written for a form type is kept, oldest first, and deleting the declaration does not delete them.

```http
GET /formtypes/orders/declaration/history
```

```json
{ "formType": "orders",
  "revisions": [
    { "sequence": 1, "declarationVersion": 1, "savedAt": "2026-11-13T04:02:11+00:00" },
    { "sequence": 2, "declarationVersion": 1, "savedAt": "2026-11-13T05:40:09+00:00" } ] }
```

A declaration is named by its **`sequence`** — the store's own count of the declarations written for the form type, which only
grows, one per write. Its `declarationVersion` is the label the caller chose, and the same caller can write the same one twice
(the example does), so it does not tell two declarations apart. Read one back as it was with
`GET /formtypes/orders/declaration?seq=1`: the same shape as above, without `sectionOf`. A sequence the form type never had
answers `404` `/problems/no-such-declaration`; a form type that was never declared has an empty list. A host whose declaration
source does not keep the history answers `501` `/problems/declaration-history-unsupported` to both reads — the built-in
in-memory, SQLite and PostgreSQL sources keep it.

- **`type`** — `text`, `integer`, `decimal`, `boolean`, `timestamp`, `uuid`, `jsonb`, `date`.
  Before 0.38.0 a number its column cannot hold was rounded and looser date text was guessed at.
  An `integer` takes a JSON number whose value is whole and fits 64 bits, however it is written —
  `100`, `1e2` and `100.0` are the same value, and a store that keeps the raw document may normalize one into
  another; `1.5`, or a number past 64 bits, is not read (the field is skipped), never rounded. A `decimal` takes a
  JSON number it can hold exactly — 28 to 29 significant digits, at most 28 decimal places; `1e-30`, or a number with
  more digits, is not read either. Only the value counts: `1e3`, `1000` and `1000.00` are the same number. The
  stored document keeps the number as it was written.
  A `date` is a calendar day, not a point in time: a document carries it as `yyyy-MM-dd` and a filter
  names it the same way; a timestamp string in a `date` field is not read (the field is skipped).
  A `timestamp` is written `yyyy-MM-dd`, alone or followed by `T` (or one space), `HH:mm` with optional seconds and
  fraction, and an optional offset `Z` or `±hh:mm`; no other text is read (`01/02/2026`, `2 January` and `2026. 1. 2.`
  are skipped). A value without an offset — a date alone, or a date and time with no zone — is read as UTC, in
  documents and in query filters alike; a value with an offset keeps it. A fraction finer than 100 ns is cut, never
  rounded up.
- **`sourceKey`** — where in the document the field is read from, when it differs from the column
  name. A top-level key — a rename that keeps already-stored documents readable — or a JSON Pointer
  ([RFC 6901](https://www.rfc-editor.org/rfc/rfc6901)) for a nested value: `/commit/collection`
  reads `collection` inside `commit`, `/tags/0` the first item of `tags`, and `~1` · `~0` stand for
  `/` · `~` inside a key. A key that starts with `/` is always a pointer, so a top-level key whose name
  starts with `/` is written `/~1…`. A nested value the document does not reach reads as absent, like a
  missing top-level key. A malformed pointer (a `~` not followed by `0` or `1`) is refused with `400`.
  The key field of a repeated section is written into each row, so it must stay a top-level key.
- **`formerSourceKeys`** (*Unreleased*) — the keys the same field was sent under before its sender renamed it, each written as
  `sourceKey` is: `{"name": "quantity", "type": "integer", "formerSourceKeys": ["qty"]}` reads `quantity`, and `qty` in a
  document that carries no `quantity`, so documents from before and after the rename fill one column. They are tried in the order
  given, and only where the ones before are missing: a `null` is an answer and ends the search, and a document that carries both
  is read by the current key alone. A field read by any of its keys counts neither as absent nor as undeclared. A key named twice is refused
  with `400`, and so are former keys on the key field of a repeated section — they belong on the parent's field, which the section then
  follows. Changing them rebuilds the projection.
- **`numberAsText`** (*Unreleased*) — `true` lets an `integer` or `decimal` field also read a number written as text, for a sender that
  wrote `"21.5"` before it wrote `21.5`, or still does. The text must be the number as JSON writes one: `"1,234"`, `"21,5"`, `"007"`,
  `"+5"`, `" 21.5"` and `"n/a"` are not read, and are listed in `skippedFields` as before. Without it a number written as text is not read,
  and its skip says that this field would read it. On any other type, or a computed field, it is refused with `400`. Changing it rebuilds the projection.
- **`derivation`** — makes the field a computed one: the column holds a value computed when the document
  is projected, from the value `sourceKey` (or the field's name) reads, and filters, orders and groups like
  any other column in every store. Three kinds, all in UTC whatever the host's or the store's time zone:
  `{"kind": "fromEpoch", "epoch": "microseconds"}` — a Unix time as a `timestamp`;
  `{"kind": "truncateTo", "unit": "hour"}` — a time rounded down to the start of its `minute`, `hour`,
  `day`, `month` or `year`, a `timestamp`; `{"kind": "partOf", "part": "hour"}` — one part of a time
  (`year`, `month`, `day`, `hour` 0–23, `minute`, `dayOfWeek` Monday 1 to Sunday 7) as an `integer`.
  `truncateTo` and `partOf` read a timestamp string, or a Unix time when `epoch` (`seconds`,
  `milliseconds`, `microseconds`, `nanoseconds`) is given. The field's `type` must be what the kind
  computes and its `binding` `stored`; otherwise, or when a kind lacks its own parameter or carries
  another kind's, the declaration is refused with `400`. A value that is not a time leaves the field
  empty and is listed among the projection's field skips, like any value that does not convert.
  Changing a derivation changes the table's shape, so the projection is rebuilt. A derivation reads
  the one document it is projecting. A figure *between* records — the hours from a dispatch form to the
  arrival form that shares its lot, say — is not declared here: project both forms, then read it in
  MorphDB as a view that joins the two tables on the shared column and computes the difference in a
  column over both (`EXTRACT(EPOCH FROM (arrivals.arrivedAt - dispatches.sentAt)) / 3600`), where it
  filters and orders like any other column and a row with no partner stays in the view with an empty
  value. A projected table's columns carry the names the declaration gave its fields, and the view
  writes them as they are — unquoted, qualified by the table's name.
- **`businessName`** — the name a person reads the field by, when one is declared (ODCS v3.1
  `businessName`) — say a label in the language of the form, beside a column name in ASCII. It is
  declaration only: it never becomes part of the projected table, so changing it rebuilds nothing.
  Blank is refused with `400`. The declaration has one too, top-level: the name a person reads the form
  by, on the same terms.
- **`binding`** — `stored` (the document's own value), `snapshot` (copied and fixed at write time),
  or `reference` (reads the target's current value); you may omit it when the declaration does not decide, and
  it reads back as `null`. An undecided field is materialized as a stored value, exactly as a declared
  `stored` one — only the declaration keeps the difference. **`bindingState`** is what the declaration
  amounts to, one of `stored`, `snapshot`, `reference` or `undecided`: the declared binding when there
  is one; `undecided` for a field that takes its value from another form type (it has a `target`, or it
  is the `keyField` of a `reference` relation) and does not say whether that value is read now or was
  fixed then; otherwise `stored`. A `reference` whose target says which record it
  belongs to (`lookupKey` or `lookupRecord`, with `viaField`) is **computed when it is read**: the
  target record's `valueField` as it is now — the latest accepted when several match, `null` when none
  does — and it filters, orders and groups like any other field. A result is `stale` while a target it
  reads is not current, including a target not yet projected or not yet rebuilt into its declared shape
  (its references read `null` meanwhile). A `reference` without that is named among
  `unresolvedReferences` and left empty rather than filled with the document's own fixed-then copy,
  which would be a different answer wearing the same column name.
- **`target`** on a bound field — `formType` is where the value comes from, and `valueField` is the
  field on that form type whose value this field carries: the column a `snapshot` was copied from, or
  the one a `reference` reads (`customers.name` above). It is not a lookup key. **`lookupKey`** and
  **`viaField`** say which record the value belongs to: the field on the target that identifies a
  record (`customers.id`), and the field of this declaration whose value is that record's key
  (`customerId`). **`lookupRecord: true`** in place of `lookupKey` matches the target record itself:
  `viaField` then carries its record key, or — for a record appended without one — its document id as
  the API writes it (lower case, with hyphens); prefer the key for a record that is corrected, since
  each correction is a new document. A lookup comes with `viaField` — one without the other is refused,
  as are `lookupKey` and `lookupRecord` together.
  A declaration is refused (`400` `/problems/invalid-declaration`) when `viaField` is not one of its
  own fields, when `valueField` or `lookupKey` is not a field of the target form type's declaration,
  when a `lookupRecord` `viaField` is not `text`, or when a computed `reference` and the `valueField` it
  reads, or its `viaField` and the `lookupKey` it is matched against, differ in `type`.
  A target form type that is not declared yet is accepted unchecked, and a target redeclared later
  without the column is not re-checked.
- **`kind`** on a relation — `child` (an owned entity whose key field points back here) or
  `reference` (a link out).
- **`sectionField`** on a `child` relation — the array field of this form type's documents whose items
  are the target's rows. See [Repeated sections](#repeated-sections).
- **`indexes`** — the indexes the projected table is built with, each `{"fields": [...]}`: declared field
  names in index order, the leading one first (`[{"fields": ["kind", "collection", "time_us"]}]` serves
  filters on `kind`, on `kind` and `collection`, and those plus a range of `time_us`). An index changes how
  fast a query is answered, never what it answers. The SQLite and MorphDB stores build each one with the
  table, so a rebuilt projection has it again; the in-memory store has nothing to index. A field may
  appear once per index; a field that is not declared, a `reference` field (its value is looked up when
  the row is read) and two indexes over the same fields in the same order are refused with `400`. The
  document id and record key columns are indexed already and are not declared. Changing the set changes
  the table's shape, so the projection is rebuilt. Read back, a declaration without indexes answers `[]`.

### Repeated sections

A paper form often repeats a block inside one sheet — the lines of an order, the items of an
inspection checklist. Declare the block as its own form type, and name the array that holds it on the
parent's `child` relation:

```http
PUT /formtypes/orders/declaration
{
  "tableName": "orders", "declarationVersion": 1,
  "fields": [ { "name": "orderNo", "type": "text" }, { "name": "customer", "type": "text" } ],
  "relations": [ { "name": "lines", "kind": "child", "target": "orderlines",
                   "keyField": "orderNo", "sectionField": "lines" } ]
}

PUT /formtypes/orderlines/declaration
{
  "tableName": "orderlines", "declarationVersion": 1,
  "fields": [ { "name": "orderNo", "type": "text" }, { "name": "product", "type": "text" },
              { "name": "qty", "type": "integer" } ]
}
```

Documents are sent to the parent, sections and all —
`{ "orderNo": "A-7", "customer": "ada", "lines": [ { "product": "bolt", "qty": 3 }, { "product": "nut", "qty": 5 } ] }` —
and projecting `orderlines` cuts them into rows: one per array item, with `orderNo` set to the parent's
value (the parent's value wins over an item property of the same name; a parent that declares no field
named like `keyField` gives each row its record identity instead). The parent's own table does not carry
the array.

- **The section's declaration names its parent.** Read back, `orderlines`' declaration carries
  `"sectionOf": { "formType": "orders", "relation": "lines", "sectionField": "lines", "keyField": "orderNo" }`
  — the documents its rows are cut from, so a reader that starts from the section can find them. Every
  other form type answers `"sectionOf": null`.
- **The section has no documents of its own.** A document or retirement sent under `orderlines` is
  refused with `409` `/problems/form-type-is-a-section`. Its projection status, staleness and trigger
  follow the parent's stream, so a new order makes `orderlines` stale. Documents it received before it
  became a section stay readable in its raw stream and are not projected.
- **A row is part of its parent's record.** Its record identity is the parent's, a slash and the item's
  position (`o-1/0`); it shares the parent's document and record key, and a record query names it with
  `record.row`, its position. Correcting or retiring the parent replaces every row it held.
- **A section's rows are read through its parent.** `GET /formtypes/orderlines/rows?after=0&limit=100` reads the
  parent's stream as `GET /formtypes/{type}/documents` does and answers each parent document — `documentId`,
  `watermark`, `recordKey`, `retired` — with the `rows` it holds, cut as the projection cuts them: `position`, `body`
  (the item with the parent's key value written under the section's key field), `record` (the projection's identity,
  `o-1/0`) and `name`, the row's **citation** — the parent *document's* id, a slash and the position
  (`7b0c2f1e-…/0`). Cite a row by its `name` and take it as given: a document is one version of a record, so the
  citation names the version a row was cut from while `record` stays the same across the record's corrections.
  A document whose section cannot be read answers `refusal` (the reason the projection's skip gives) and no rows; a
  retirement holds none, and neither does a document whose content was erased (*Since 0.43.0*: `erased` says when and why). A form type that is not a repeated section is `404` `/problems/not-a-section`.
- **A section of values.** When the section declares one field beside its `keyField`, an item may be a
  value instead of an object — a checkbox group's chosen options, a list of tags — and each value becomes
  that field of its row: `"tags": ["rush", "fragile"]` is two rows. Each value can then be filtered on,
  grouped and counted like any column, the way a multiple choice is a one-to-many table.
- **What cannot be read is a skip of the parent document.** A section that is not an array, or an item
  that is neither an object nor (in a section of values) a value, skips the parent; a row missing a required
  field is a skip of the parent whose reason names the row (`row 1 of section 'lines': …`).
- **A missing section is told apart from an empty one.** A parent with no section, or `null`, holds no rows
  and is counted under the section field in the section projection's `absentFieldCounts`; an empty array is
  an answer — no lines, nothing chosen — and holds no rows without being counted.
- **Declarations are checked.** `sectionField` is refused (`400` `/problems/invalid-declaration`) on a
  `reference` relation, when the parent also declares it as a field, when another form type already names
  the same section, when either side would nest sections, and when the section does not declare the
  relation's `keyField`. Changing `sectionField` is a new shape, and the next projection rebuilds.

### Putting a declaration in force

```http
PUT /formtypes/orders/declaration
{
  "tableName": "orders",
  "declarationVersion": 2,
  "expectedDeclarationVersion": 1,
  "fields": [ { "name": "total", "type": "integer", "nullable": false } ]
}
```

**Say which version you are replacing.** `expectedDeclarationVersion` is the version you believe is
in force; omit it only for a form type that has none. Two opposite mistakes answer `409`
`/problems/declaration-version-conflict`: expecting a version when none is in force, and omitting one
when there is. A blind overwrite is how one consumer silently discards another's declaration, so the
surface does not offer it.

The declaration's own `declarationVersion` is yours to choose — it is what the *next* writer will
have to expect.

A first declaration answers `201`; a replacement answers `200`. Both carry the declaration as it
will now read back, together with what the write did to the projection:

```json
{
  "declaration": { "formType": "orders", "declarationVersion": 2, "…": "…" },
  "projection": { "state": "stale", "projectedWatermark": 12, "rawHead": 12 }
}
```

**Nothing is rebuilt.** A declaration whose shape changed leaves an existing projection `stale`
without any document arriving — that is the shape axis of staleness, and the watermarks alone cannot
show it. Run a projection when you want the table to match; a rebuild rewrites every record of the
table, which is not a cost to spend on your behalf without being asked.

**Nothing required is filled in for you.** (Before 0.38.0 a missing member was filled with its type's default.) A request carries `tableName`, `declarationVersion` and `fields`; each
field its `name` and `type`; each relation its `name`, `kind`, `target` and `keyField`; a derivation its `kind`;
a target its `formType` and `valueField`; an index its `fields` — the members the OpenAPI document marks required.
Leaving one out, or sending `null` for it, is `400` `/problems/invalid-request`, and nothing is declared.

A declaration is refused with `400` `/problems/invalid-declaration` when it names an empty table, names a
table starting with `fb_` (the engine's own namespace — its system columns, and on a single-file store
its own tables, live there), carries no fields, declares one field twice, or names a field starting with
`fb_` (it would be a column beside the engine's own, or replace one) — each would otherwise land
as a projected table nobody meant to declare, or replace one the engine keeps.

A table belongs to one form type. Declaring a form type into a table another form type already
projects into is refused with `409` `/problems/table-name-in-use`, and names are compared ignoring
case: two form types in one table would each rebuild it from their own documents, so a query of
either would read the other's rows. Move the other form type to another table first, or choose
another name. Redeclaring a form type into the table it already has is not a conflict.

### Removing a declaration

```http
DELETE /formtypes/orders/declaration
```

`204` when it is gone, `404` when there was none.

**The projection goes with it** — the projected table is dropped and the projection state forgotten,
so the form type goes back to having documents and no shape. Leaving the table behind would be the
unsafe choice: the form type would read `notProjected` while its rows sat there.

**The raw stream is untouched**, which is what makes this safe. Declare again, project, and the table
comes back as it was — including any documents accepted in the meantime, because they were always in
raw. That is the difference between deleting a shape and deleting data, and only the first is on
offer here.

If dropping the table fails, the declaration is left in place so you can retry: removing it first
would leave a table nothing points at and no way to ask for it again.

---

## Projecting

```http
POST /formtypes/orders/projection
```

```json
{
  "projected": true,
  "inserted": 2,
  "projectedWatermark": 12,
  "skipped": [{ "documentId": "…", "kind": "requiredFieldAbsent", "reason": "…", "recordKey": "lot-7", "field": "deadline", "row": null }],
  "skippedFields": [{ "documentId": "…", "field": "receivedAt", "kind": "valueNotConvertible", "reason": "…", "recordKey": null, "row": null }],
  "absentFieldCounts": { "total": 1 },
  "unresolvedReferences": ["customerName"],
  "notProjectedReason": null,
  "mode": "rebuild",
  "notYetDeclaredFieldCounts": { "deadline": 3 },
  "undeclaredFields": [{ "sourceKey": "dueDate", "count": 2, "documentId": "…" }],
  "undeclaredFieldsTruncated": false
}
```

**Safe to repeat and safe to retry.** Two runs over an unchanged stream leave the same table, and a
run is bounded to the raw head it saw when it started, so documents arriving mid-run are left for the
next run rather than landing under a watermark that does not cover them.

**A run rebuilds the table, or brings it forward — with the same result.** `mode` says which:

| `mode` | When | What the counts cover |
|---|---|---|
| `rebuild` | The first run; the declaration or its table changed; a failed run left the table in doubt (`unverified`); or the recorded state predates this behavior. The table is brought to the declaration and every record rewritten from its latest document, without emptying the table first: a reader finds each record as the last projection left it or as this one writes it (*Since 0.42.0* — until then the table was emptied first). Rows that belong to none of the form type's documents — a table another form type left — are removed before the run is recorded. A column the declaration added is empty in the records not yet rewritten. On MorphDB it is the same table, so what is bound to it there (row-level security policies, webhooks, subscriptions) stays | Every document in the stream |
| `incremental` | Nothing but documents changed since the last run. Only documents appended since its watermark are read: records they correct or retire lose their old row, and their own rows and skips are added | Only the documents this run read |

The table and [`GET …/projection/skips`](#what-a-projection-skipped) are what a rebuild would have produced either
way; only `inserted`, `skipped`, `skippedFields`, `absentFieldCounts`, `notYetDeclaredFieldCounts` and `undeclaredFields` change meaning, describing
the documents the run read. A run that fails partway through marks the projection `unverified`, and
the next run rebuilds it. So does a run its caller gives up on (a closed connection, a client timeout) once it has
begun changing the table (*Since 0.41.0* — until then such a run left the table short of the rows it had removed
and the state `stale`); one given up on before that has changed nothing, and the state stays as it was. A rebuild
given up on answers `notProjected` afterwards, as a failed one does. `mode` is `null` when `projected` is `false`.

**A host that stops in the middle of a run** (*Since 0.41.0*) — killed, out of memory, the machine gone — can
mark nothing. The run leaves word in the state store before it first touches the table, and a host starting over
that store marks every projection whose word was never taken back `unverified`, so the table is refused until
its next run rebuilds it. Until then such a table kept answering `stale` and `200`, short of the rows the run had
removed. A host stopped with notice (`SIGTERM`) is given its shutdown grace to finish the run first. Where several
hosts serve one store, one starting while another's run is alive marks that run's table as well: the run then
fails, and the table is rebuilt by the next — a rebuild more than was needed, never a short table passed as whole.

**An `incremental` run works through its backlog a window at a time** (*Since 0.41.0*): up to 10,000 documents
or 32 MB of bodies, in append order, each window recorded before the next is read. What a run holds in memory is
one window, however far behind the table was, and a run that stops between two windows leaves the table whole as
of the last one — `stale`, and the next run carries on from there. Its counts are the sum of its windows: a
record corrected in two windows of one run is written in each and counted in each, as it would be by two runs.
A `rebuild` still reads the whole stream at once.

`projected: false` means no declaration proposed a schema **and** schema intelligence (see
[What this instance is](#what-this-instance-is)) had nothing to observe either. That is not an
error — documents are accepted without one — and nothing about the recorded state changes.
The diagnostic fields are empty on such a run, because no run happened for them to describe;
**`notProjectedReason`** is what says so, and what would change the answer:

| `notProjectedReason` | Meaning | What to do |
|---|---|---|
| `noDeclaration` | Nothing is declared and schema intelligence is not installed — a declaration is the only thing that can give the form type a shape | Declare field hints; running the projection again changes nothing |
| `nothingToInfer` | Nothing is declared and schema intelligence is installed, but found nothing to infer from (no documents yet, or none with an object body) | Declare field hints, or append documents and run again |

It is `null` whenever `projected` is `true`.

**When schema intelligence is installed and a form type has no declaration, this endpoint asks the
model instead of answering `projected: false`.** A model failure is not silent: an unreadable or
unshaped proposal answers `400` `/problems/schema-proposal-invalid`, and a model that could not be
reached at all (connection, timeout, auth, rate limit) answers `503`
`/problems/schema-proposer-unavailable` — see [Errors](#errors).

Four fields exist so that silence stays visible:

- **`absentFieldCounts`** — per declared column, how many projected rows came from documents that did
  not carry the field at all, **though the declaration they were accepted under asked for it** (a column the
  document's own declaration did not yet have is counted in `notYetDeclaredFieldCounts` instead). An explicit
  `null` in a document is an answer and is not counted here. The projected NULL conflates the two; this is
  what makes the conflation visible.
- **`notYetDeclaredFieldCounts`** — per declared column, how many projected rows came from documents
  accepted under a declaration that did not yet have the column. A document cannot leave out a field nobody had
  asked for, so these rows are counted here and not in `absentFieldCounts` — which is what a field added to a
  form type after its first documents arrived would otherwise fill with false absences. Each document is
  held to the declaration it names (`declarationSeq` on [its read](#reading-a-document)): `0`, no
  declaration in force, holds it to nothing, and `null` — a document stored before the store kept this, or a
  host whose declaration source keeps no history — holds it to nothing *known*, so its absences stay in
  `absentFieldCounts` as they always were. A repeated section's table never counts here: its documents name the
  parent's declaration, not the section's.
- **`undeclaredFields`** — the other direction (*Since 0.43.0*): fields the documents carry and no declared column reads, the most
  carried first, each with how many records carry it and one document to look at. A field renamed at the sender shows in both
  lists — the old name in `absentFieldCounts`, the new one here — and a field newly added at the sender shows here alone. The
  value is kept in the raw document; to project it, declare a field with that `sourceKey` and run again — or, for a field
  that was renamed, make it the column's `sourceKey` and put the old name in `formerSourceKeys`. A member of an object some column
  reads only in part is named by its JSON Pointer (`/customer/phone`); inside an array, or a value a `jsonb` column keeps whole, nothing is
  named. Records that could not be projected count too. The array a repeated section is cut from is not listed on the parent: the section's own
  projection names what its rows carry undeclared. A run names at most 100 distinct fields — documents whose member names are
  themselves values would have no end of them — and `undeclaredFieldsTruncated` is `true` when there were more.
- **`unresolvedReferences`** — declared columns left empty because their binding could not be
  resolved: a `reference` declared without a lookup. Named rather than silently blank: an empty column with no explanation reads as absent
  data.

`skipped` carries documents that could not be mapped into the declared shape — a required field
missing, null, or holding a value its column type cannot take. A mapping failure skips one document
and never touches raw. Each entry names the document and — when it was sent under a `recordKey` — the record it stood for
(`recordKey`, `null` for a document that is a record of its own), so the caller can say which of their records was dropped.

`skippedFields` carries the smaller loss: an **optional** field whose value its column type cannot
take (`"next week"` in a `timestamp`, an array in a `text`). The row lands with that column empty, and
the field is named here with the document and the reason — fix the value in the document and run
again to fill it. It is counted neither in `skipped` (the row is there) nor in `absentFieldCounts`
(the document did carry a value).

Each entry in both lists says what happened in `kind`, from a closed set, so a caller can put it in its
own words; `reason` is the same fact as an English sentence for whoever reads it as written, and its
wording is not a contract.

| `kind` | What happened | In `skipped` | In `skippedFields` |
|---|---|---|---|
| `requiredFieldAbsent` | The document does not carry a required field | yes | |
| `requiredFieldNull` | The document carries a required field as `null` | yes | |
| `valueNotConvertible` | A value is there and the column's type cannot hold it | yes | yes |
| `derivationFailed` | A computed field's source value cannot be computed from | yes | yes |
| `sectionUnreadable` | A repeated section is not an array of rows | yes | |

`field` names the column that could not be filled — for `sectionUnreadable`, the section field. In a
repeated section's table, `row` is the position in the section (from 0) of the row concerned; it is
`null` otherwise, and when a section is unreadable as a whole. `kind` (and with it `field` on a
`skipped` entry) is `null` only for a skip recorded by a version before 0.39.0; the first projection
after the upgrade rebuilds such a table and records them.

---

## Projection state

```http
GET /formtypes/orders/projection
```

```json
{
  "state": "stale",
  "projectedWatermark": 8,
  "rawHead": 12,
  "lastRun": { "insertedCount": 8, "skippedCount": 2, "skippedFieldCount": 1, "observedAt": "2026-08-19T10:00:00Z" }
}
```

**Branch on all four states.**

**`lastRun` is what this host instance itself observed, not a durable record.** It is `null` until
this host has run the projection at least once since it started — a different instance, or this one
after a restart, answers `null` for a form type it has genuinely projected before. This is what
turns "148 documents silently missing" into a number a caller can see instead of a fact only the raw
stream still knows: run the projection again to refresh it, the same way `state` is never a stale
answer you cannot correct.

| `state` | What it means | What to do |
|---|---|---|
| `notProjected` | No projected table exists for the current declaration | Declare, then run a projection |
| `projected` | The projection reflects the current raw head and declaration | Query it |
| `stale` | Raw documents arrived, or the declaration changed, after the run | Run a projection when freshness matters |
| `unverified` | A run failed, or (*Since 0.41.0*) was given up on by its caller or stopped with its host, after it began changing the table — the projection's integrity is unconfirmed | Re-project; do not read it as fresh |

`unverified` is the one that is easy to miss. A projection exists and names the current table, so it
is not `notProjected` — but nothing vouches for its rows.

Staleness has two axes. **Data**: the raw stream advanced past what was projected. **Shape**: the
declaration was re-declared after the run. A redeclaration never moves the watermark, so the
watermarks alone cannot show the second one.

---

## What a projection skipped

An entry also carries `kind`, `field` and `row`, as in the projection's own answer.

```http
GET /formtypes/orders/projection/skips
```

```json
{
  "skipped": [
    { "documentId": "0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55", "kind": "requiredFieldAbsent", "reason": "required field 'deadline' is absent from the document", "recordKey": "lot-7", "field": "deadline", "row": null }
  ],
  "count": 1,
  "skippedFields": [
    { "documentId": "7a1d4b90-3e2f-4c88-b5d1-6f0e2a9c1b37", "field": "receivedAt", "kind": "valueNotConvertible", "reason": "field 'receivedAt' is not convertible to Timestamp", "recordKey": null, "row": null }
  ],
  "fieldCount": 1
}
```

`state` answers whether the projection caught up with raw; this answers what it left behind getting
there. **A run that inserted 2 of 150 documents is `projected` and current** — the watermark reached
the head, because the 148 documents it could not map were read and recorded rather than skipped over
silently. Those 148 reasons are here, and nowhere else.

**Unlike `lastRun`, this is durable.** It is recorded with the projection itself, so it survives a
restart and answers for a run a different instance performed. It describes the table as it stands —
what a rebuild of the current stream would leave behind: a rebuild replaces it, and a run that brings
the table forward withdraws the skips of records it corrected and adds its own. After a re-declaration
that fixes the mismatch, the run (a rebuild) leaves `count: 0`.

`count: 0` means the same thing for "the last run mapped everything" and "this form type was never
projected" — read `GET /formtypes/{type}/projection` to tell those apart (`projected` versus
`notProjected`).

---

## Querying records

```http
GET /formtypes/orders/records?filter=total:42&orderBy=-total&limit=20&offset=0
```

```json
{
  "rows": [
    {
      "record": { "document": "7c2e4b1a-9d3f-4e5a-8b6c-1d2e3f4a5b6c", "key": "order-1041" },
      "fields": { "total": 42 }
    }
  ],
  "stale": false,
  "skippedDocuments": 0,
  "hasMore": false
}
```

`hasMore` is `true` when the query matches rows beyond this page, so the rows are not the whole answer — read the next page
with `offset` advanced by the page's size. A page that ends exactly where the rows do answers `false`.

`skippedDocuments` is how many accepted documents the form type's projection could not project
(`GET /formtypes/{type}/projection/skips` names them and why). Those documents are in none of the rows, so a
non-zero count says the answer is not over every document — a filter on an empty field, say, cannot have
seen them.

Each row is **which record it is** and **its declared fields**:

- **`record`** — `key` is the record's key, or `null` for a document sent without one (always present,
  never left out). `document` is the document the record's values come from now — the one
  `GET /documents/{id}` reads back in full. A correction moves a keyed record to a new document and
  keeps its key, so the key is what identifies a record across reads; a document without a key is a
  record of its own, and its document is its identity.
- **`fields`** — **exactly the columns of the projected schema**: the declared ones, and, on a host with schema
  intelligence, after them the ones it added for fields nobody declared. The projection's own bookkeeping is not part of what
  a caller reads, because an internal that leaked here would calcify into their contract; which record
  a row is reaches the caller as `record` instead.
  Each value is written as its column's type whichever store the projection lives in: a `timestamp`
  as an ISO 8601 instant with an offset (`2026-10-21T00:00:00+00:00`), a `date` as `yyyy-MM-dd`, a
  `uuid` as its text, a `jsonb` as a string holding the JSON the document carried.

The parameters:

- **`filter`** — repeatable, `column:value`, equality only. The **first** colon separates the two, so
  a value may contain colons. Values are compared as the declared column's type, so `total:42`
  matches a number. A value the column's type cannot take — `abc` or `1.5` for an `integer`, a `decimal` with more
  digits than the column holds — matches no row, on every store: it is never rounded onto one. A filter that cannot be read is refused rather than dropped: dropping one widens
  the result, and the caller reads rows they asked to exclude. A `jsonb` column cannot be filtered: the stores
  read two JSON values as equal differently, so the same filter would match on one and not another
  (`400` `/problems/invalid-query`).
- **`orderBy`** — comma-separated column list; a leading `-` reverses that column. An ordering key
  that cannot be read is refused for the same reason in the other direction: rows left in an order
  nobody asked for are indistinguishable from ordered ones until a second page disagrees with the
  first.

**The column and the value are refused differently, and the line is between the question and the
answer.** A name that is not a declared column — in a filter or in `orderBy` — is a question the
projection cannot be asked: `400` `/problems/invalid-query`. A value that does not fit the column it
names asks something answerable, and the answer is no rows: `200` with an empty page. Told "no rows"
for a mistyped column name, a caller would go looking at their data when what needs fixing is what
they sent.

The projection's bookkeeping columns are not declared columns, so they cannot be filtered or ordered
by either — rows never carry them as fields, and a caller ordering by a name they can never read back
would be depending on an internal.
- **`limit` / `offset`** — paging is deterministic whether or not the caller orders, because the
  projection's watermark is appended as a final tie-breaker. `limit` defaults to `100` and is at most `1000`; a larger
  one is refused with `400` `/problems/invalid-query`, because a page of any size is bounded and `hasMore` says whether
  another follows. A read that names no limit therefore returns one page, not every row. `limit=0` returns no rows and
  `hasMore` then says whether the query matches any, which makes it an existence check; a loop that advances `offset` by the
  size of the page it got must use a `limit` of at least `1`, because the size of an empty page is zero.
  <!-- docs-only: the `limit=0` sentence describes behaviour 0.36.0 already had -->
- **`referenceSources=true`** — each row also carries **`references`**: for every reference field,
  where its value was read from, in the same read as the value.

  ```json
  "references": {
    "supplierName": { "target": { "document": "1f0c…", "key": "supplier-7" }, "outcome": "resolved" }
  }
  ```

  `outcome` is `resolved` (a target record was found — its field may still be empty, and `target`
  names it), `noTarget` (the via field is empty or matches no target record; a retired record is not
  in the target's projection, so it reads as no target too) or `targetUnavailable` (the target's
  projection does not exist, or is not yet rebuilt into the shape the reference reads — the result
  is `stale` until it is). `target` is `null` unless `resolved`. Without the parameter, rows carry no
  `references` at all.

**`stale: true` still carries rows.** An answer a caller knows is from an earlier point in the stream
is more useful than a refusal; whether it is good enough is theirs to decide.

A form type with no projection **refuses** rather than reading empty — see below.

---

## MCP door (read-only)

A host can answer [Model Context Protocol](https://modelcontextprotocol.io) clients, so an agent can read a form type
without writing REST calls. It is off by default and it only reads.

```bash
Formbase__Mcp__Enabled=true      # the door, at /mcp (Formbase__Mcp__Path)
Formbase__Mcp__MaxRows=100       # the most rows (or documents) one query_records or list_documents call returns
```

`Formbase__Mcp__MaxRows` is between 1 and 1000 — the most one REST read of records or documents answers. A value outside
that, or a path that does not start with `/`, is a configuration error: the host refuses to start, with the door on or off.

It is the same host, not a second one: a request passes the access key and the namespace selection first, and the tools
read through the same paths as the REST endpoints, answering in their JSON. A host that asks for no access key refuses to
start with the door on (see [Who may call](#who-may-call)). Streamable HTTP, stateless.

**An access key opens the whole host.** Formbase knows no individual callers, so whoever holds a key given to an MCP client can
read everything that key reads. Give an agent a key meant for it and rotate it like any other.

| Tool | Reads |
|---|---|
| `describe_form_type` | The declaration in force — [Reading the declaration](#reading-the-declaration) |
| `query_records` | A window of the projected records — `filter` (`column:value`), `orderBy`, `limit`, `offset`, `referenceSources` as on `GET /formtypes/{type}/records`, with the window applied (`limit` is capped at `MaxRows`). The answer carries `stale` and `skippedDocuments` as the REST answer does |
| `projection_status` | `notProjected`, `projected`, `stale` or `unverified` — [Projection state](#projection-state) |
| `list_documents` | A page of the form type's raw stream, oldest first — `after` (a watermark; `0` is the start) and `limit` (capped at `MaxRows`; default 20) as on `GET /formtypes/{type}/documents`, whether or not the type has a declaration or a projection. The answer carries `rawHead`: continue from the last watermark you received until it equals `rawHead` |
| `get_document` | One stored document by id, as on `GET /documents/{id}` — from the raw store, so it answers whether or not the form type has ever been projected |

There is no tool that writes. What the REST API refuses (a form type never projected, a filter it cannot read) is the tool's
error, in the same words.

A tool answers only the arguments it declares. An argument it does not take — `filters` for `filter` — is the tool's error
(`isError`), naming the argument and listing the ones the tool takes, and no records come back: left unread, it would narrow
nothing and the answer would be every record the host holds.

## Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details. **Branch on `type`**,
which is stable; `title` and `detail` are prose.

```json
{
  "type": "/problems/not-projected",
  "title": "The form type has no projection yet",
  "status": 409,
  "detail": "Form type 'orders' has a declared shape that has not been projected yet; trigger a projection. Run one with POST /formtypes/orders/projection."
}
```

The `not-projected` detail names the one remedy that applies: *trigger a projection* (with the request that does it) when a shape is
declared but not built yet, *declare field hints first* when nothing is declared — a projection run
in that state projects nothing ([`notProjectedReason`](#projecting) says why).

| Status | `type` | When |
|---|---|---|
| 400 | `/problems/invalid-form-type` | The path named something that cannot be a form type |
| 400 | `/problems/invalid-request` | The request could not be read at all: the body was not JSON (or named a property twice), the idempotency key was not a UUID, or a parameter did not bind |
| 400 | `/problems/invalid-document` | A document or record key carries the character U+0000 or half of a surrogate pair, which a durable store cannot hold, or (*Since 0.40.0*, with the surrogate case) the document nests deeper than 32 levels; nothing was stored — fix it and send again |
| 400 | `/problems/invalid-query` | A filter or ordering key could not be read, or named a column the declaration does not have |
| 400 | `/problems/invalid-declaration` | A declaration named no table, a reserved `fb_` table or field, carried no fields, or declared one twice |
| 400 | `/problems/schema-proposal-invalid` | Schema intelligence is installed and the model responded, but the proposal was not valid JSON, not the requested shape, or named a property never observed in the sampled documents |
| 401 | `/problems/access-key-required` | The host requires an access key and the request presented none, or not one of its keys |
| 403 | `/problems/erasure-not-allowed` | *Since 0.43.0.* Erasing was asked for without a key configured under `Formbase:Access:EraseKeys` |
| 404 | `/problems/no-such-document` | No document has that id, or an erasure named nothing that has content |
| 404 | `/problems/no-declaration` | The form type has no declaration |
| 404 | `/problems/no-such-declaration` | The form type never had a declaration with that sequence |
| 404 | `/problems/unknown-namespace` | The request named a namespace this host does not serve |
| 409 | `/problems/not-projected` | Records were queried before any projection was built |
| 409 | `/problems/projection-unverified` | A failed rebuild left the projection's integrity unconfirmed |
| 409 | `/problems/declaration-version-conflict` | The declaration in force is not the one the request expected |
| 409 | `/problems/projection-table-owned-elsewhere` | The projection would replace a table another host built from its own raw stream in the same MorphDB project; nothing was dropped |
| 409 | `/problems/projection-refused` | The projection store is reachable but does not accept the table the declaration describes — a table or field name it refuses (a reserved name, one that is too long or starts with an underscore, a name the host adds to every row itself) or a row of a document (a value it does not accept for the column — the detail names the document and its record key); correct the declaration, or that document, and project again |
| 409 | `/problems/table-name-in-use` | Another form type already projects into the table the declaration names |
| 404 | `/problems/not-a-section` | Rows were read of a form type that is not a repeated section of another |
| 409 | `/problems/form-type-is-a-section` | A document or retirement was sent under a form type that is a repeated section of another; send the row inside the parent document's section array |
| 410 | `/problems/document-erased` | *Since 0.43.0.* The document stored under the idempotency key was erased; nothing is stored under it again |
| 422 | `/problems/idempotency-key-reused` | The idempotency key already identifies another request: a document of another form type, or with a different body |
| 501 | `/problems/declaration-history-unsupported` | The host's declaration source does not keep the declarations a form type has had |
| 503 | `/problems/namespace-unverified` | The host could not confirm that its store holds the namespace it serves: the store was unreachable, or holds another namespace |
| 503 | `/problems/intake-failed` | The document could not be written to the raw store |
| 503 | `/problems/projection-store-missing` | The MorphDB project the host projects into was deleted after it started; retrying does not help — give the host a project again and restart (documents are still accepted) |
| 503 | `/problems/projection-unavailable` | The projection store is not reachable right now |
| 503 | `/problems/store-unavailable` | The durable store did not answer a request (connection refused or lost, timeout); retrying later is right |
| 503 | `/problems/schema-proposer-unavailable` | Schema intelligence is installed but the model could not be reached (connection, timeout, auth, rate limit) |

The three refusals a query can meet are deliberately separate, because their remedies are: run a
projection, rebuild it, or retry later.

**A caller's mistake is never a `5xx`.** A form type is validated where it is constructed, so every
route that takes one from the path can meet the same refusal; it is translated in one place rather
than guarded at each endpoint, because the route most likely to be missing a guard is the one added
after the guards were written.

`type` is a relative reference. It identifies the problem stably and resolves against whatever host
is serving, rather than naming a site that may not exist.
