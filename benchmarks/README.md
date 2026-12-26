# Formbase beside Marten and doing it by hand

The same documents and the same three questions, answered four ways on one PostgreSQL:

- **Formbase** — documents in its raw store, the table projected into MorphDB from a declaration.
- **documents + view** — documents in a `jsonb` column, the table a materialized view somebody writes.
- **table + migration** — a typed table the application inserts into, changed with `ALTER TABLE`. What a document carries beside the
  columns is not kept.
- **[Marten](https://martendb.io)** — each document an event that starts a stream, the table an asynchronous projection written in C#
  and built by Marten's daemon ([MartenWay.cs](Formbase.Benchmarks/MartenWay.cs)). The event holds the whole document; an event typed as a C# record would keep
  only that record's fields.

```bash
benchmarks/run.sh [sizes=10000,100000,1000000] [changed=100000]
```

It starts a throwaway PostgreSQL and the MorphDB release this checkout is paired with on the loopback interface, measures, and removes
both. It needs `initdb` and `pg_ctl` on the `PATH` (or `PG_BIN`), git and the .NET SDK. It takes about ten minutes, and two more to build MorphDB.

Formbase 0.43.0 and the changes since · MorphDB 0.46.0 · Marten 10.7.0 · PostgreSQL 18.6 · .NET 11.0.101 · Apple M5 Ultra (30 cores), macOS ·
2026-12-26. Generated inspection reports of about 200 bytes, nine fields. The machine was running other work, so the ways take turns within a run,
and the whole was run twice. Formbase stood on the same side of the other three in every cell both times. The figures are the second run's, on a
quieter machine; most of the first run's were slower, a few by twice, and Marten's rebuild of a million took 45 s instead of 17.

`formerSourceKeys` and `numberAsText`, used below, came out of this comparison and are not in 0.43.0, which fills 50,000 rows of `quantity` and
26,448 of `temperature` where the first table says 100,000.

## In short

| if this matters most | choose |
|---|---|
| least time and space, and somebody who writes SQL looks after the view | documents + view |
| the form does not change, or nobody will ask for what was not kept | table + migration |
| a large table that stays current, in a .NET application whose own code says how each form is read | Marten |
| the form is declared as data, by somebody or something other than the application's code; being told what a changed form left out; a table that stays whole while it is built again | Formbase |

On speed alone Formbase is not the choice. Marten is faster at everything here but writing in batches, a materialized view at everything but keeping a
large table current. What Formbase adds is that a form is a declaration sent to it rather than code or SQL shipped, and that each run says what it could not read.

## When the form changes

100,000 reports, a quarter under each form. The form changes three times, and 1,000 reports of the changed form arrive before anybody reacts:

1. Somebody wants `operator`, which the documents carried all along and no table had.
2. The sender writes `quantity` where it wrote `qty`.
3. The sender writes the temperature as a number (`21.5`) where it was typed as text (`"21.5"`, sometimes `"n/a"`).

Rows holding the right value after all three, of 100,000. The others are empty; none of the four ways left a wrong value.

| column | Formbase | documents + view | table + migration | Marten |
|---|---|---|---|---|
| `operator` | **100,000** | **100,000** | 74,000 — the first 26,000 were never kept | **100,000** |
| `quantity`, in one column | **100,000** | **100,000** | 99,000 — 1,000 arrived before the migration | **100,000** |
| `temperature`, as a number | **100,000** | **100,000** | **100,000** — and what was typed is gone | **100,000** |

- **Whoever kept the documents brings everything back; the table cannot.** The declaration says that `quantity` used to come
  as `qty` (`formerSourceKeys`) and that the temperature may be a number written as text (`numberAsText`); the view says both in SQL, the Marten projection in C#.
- **Formbase alone says what happened.** Before anybody had changed anything, its next run named `quantity` as carried by 1,000
  documents and declared by nobody, and `qty` as absent from 1,000. Values it could not read are listed by document. The other
  three hold empty cells and say nothing, unless the person who writes the SQL or the C# thinks of it.

What a person writes, and how long until the table shows it:

| change | Formbase: one field of the declaration | documents + view: one expression, the view dropped and created | table + migration: one `ALTER TABLE`, and the insert code | Marten: one line of the projection, the application shipped, the projection rebuilt |
|---|---|---|---|---|
| `operator` | 1.8 s | 25 ms | 0.6 ms | 563 ms |
| `quantity` | 3.5 s | 65 ms | 0.6 ms | 1.4 s |
| `temperature` | 5.6 s | 83 ms | 64 ms | 2.0 s — Marten does not retype a column, so somebody drops the table first |

The run prints the SQL it used. What readers find meanwhile differs. While Formbase builds, they keep the table they had. Dropping the view takes it from them until the
new one is there. Rebuilding the Marten projection in place empties the table and fills it again as they look; avoiding that takes a second version of the
projection beside the first, which was not measured.

## Building the table again

Median of three rounds, slowest and fastest in brackets; one round after a change at a million reports.

| reports | after a changed field: Formbase | view | Marten | after 1,000 more reports: Formbase | view | Marten |
|---|---|---|---|---|---|---|
| 10,000 | 728 ms (709–732) | 12 ms (12–13) | 246 ms (244–259) | 44 ms (43–56) | 12 ms (11–13) | 22 ms (20–23) |
| 100,000 | 9.2 s (7.2–9.9) | 112 ms (89–129) | 2.5 s (2.4–3.0) | 55 ms (51–59) | 110 ms (102–115) | **26 ms** (23–29) |
| 1,000,000 | 64.4 s | 1.2 s | 17.0 s | 60 ms (53–66) | 1.3 s (1.2–2.2) | **22 ms** (21–24) |

- **A changed form costs Formbase about fifty to eighty times what it costs the view, and two to four times what it costs Marten.** The view is built inside the
  database. Marten reads the events out and writes the rows straight back. Formbase converts and checks each field against the declaration, and writes through
  MorphDB's API.
- **New documents cost Formbase and Marten the same whatever the table's size**, because they read only those. A materialized view is refreshed whole, so from
  about a hundred thousand reports on it is the slowest. A plain view is never behind, and pays when it is read (below).
- The run gathers PostgreSQL's statistics after each load. Without that, Marten's first build of 100,000 took ten times as long.

## Writing and keeping

| | Formbase | documents | typed table | Marten |
|---|---|---|---|---|
| 1,000 reports at a time, a million in all: per second | 37,174 | 259,789 | 185,396 | 20,694 |
| one report at a time: p50 · p95 | 0.36 · 0.47 ms | 0.10 · 0.12 ms | 0.11 · 0.13 ms | 0.17 · 0.21 ms |
| bytes kept per report: documents + table | 461 + 321 | 304 + 122 (view) | 132 | 650 + 152 |

Accepting a report takes Formbase three to four times as long as a bare `INSERT`, and in batches about seven: each one gets an id, its place in one order
across all writers and the declaration it was accepted under. It takes 1.8 times the space of documents and a view, about as much as Marten, and six times that of the table
alone. Marten keeps a stream for every report here; it also has a bulk path for imports, which was not used.

## Reading

Medians.

| reports | question | Formbase | materialized view | plain view | typed table | Marten |
|---|---|---|---|---|---|---|
| 100,000 | the reports of one product | 3.1 ms | 0.3 ms | 8.0 ms | 0.4 ms | 0.3 ms |
| 100,000 | average quantity per line | 14 ms | 10 ms | 65 ms | 11 ms | 11 ms |
| 1,000,000 | the reports of one product | 3.4 ms | 0.6 ms | 78 ms | 1.0 ms | 0.4 ms |
| 1,000,000 | average quantity per line | 53 ms | 38 ms | 505 ms | 39 ms | 43 ms |

Every Formbase read is an HTTP request to MorphDB, a few milliseconds each. The more a question reads, the smaller that share. The table a Marten projection
fills is a plain one, read with SQL.

## What it does not say

- Formbase runs as a library inside the program that measures. Its HTTP host adds a request to each call.
- Everything is on one machine and the loopback interface. The commits wait for a fast local disk.
- One shape of document, flat and small, one writer at a time. No corrections, no repeated sections.
- The view, the migration and the Marten projection are written by somebody who knows what changed. The figures leave out how they found out.
- Marten is set up as its documentation describes, by people who know Formbase better. Its other shapes — documents instead of events, a projection updated in the
  same transaction as the write — are not measured, and neither are other libraries.
- Compare runs of the same machine only.
