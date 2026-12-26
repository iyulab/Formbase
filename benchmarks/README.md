# Formbase beside doing it by hand

The same documents and the same three questions, answered three ways on one PostgreSQL:

- **Formbase** — documents in its raw store, the table projected into MorphDB from a declaration.
- **documents + view** — documents in a `jsonb` column, the table a materialized view somebody writes.
- **table + migration** — a typed table the application inserts into, changed with `ALTER TABLE`. What a document carries beside the
  columns is not kept.

```bash
benchmarks/run.sh [sizes=10000,100000,1000000] [changed=100000]
```

It starts a throwaway PostgreSQL and the MorphDB release this checkout is paired with on the loopback interface, measures, and removes
both. It needs `initdb` and `pg_ctl` on the `PATH` (or `PG_BIN`), git and the .NET SDK. It takes about five minutes, and two more to build MorphDB.

Formbase 0.43.0 · MorphDB 0.46.0 · PostgreSQL 18.6 · .NET 11.0.101 · Apple M5 Ultra (30 cores), macOS · 2026-12-26. Generated inspection
reports of about 200 bytes, nine fields. The machine was running other work; the three ways take turns within a run, and a second run
put Formbase on the same side of the others in every cell, most figures within a quarter. The section on a changing form
was measured again, twice, after this comparison led to `formerSourceKeys` and `numberAsText`. Neither is in 0.43.0, which fills 50,000 rows
of `quantity` and 26,448 of `temperature` where the table below says 100,000.

## In short

| if this matters most | choose |
|---|---|
| least time and space, and somebody who writes SQL looks after the view | documents + view |
| the form does not change, or nobody will ask for what was not kept | table + migration |
| documents keep arriving into a large table that must stay current; being told what a changed form left out; no SQL to write per form | Formbase |

Formbase is slower than a materialized view at everything but keeping a large table current.

## When the form changes

100,000 reports, a quarter under each form. The form changes three times, and 1,000 reports of the changed form arrive before anybody reacts:

1. Somebody wants `operator`, which the documents carried all along and no table had.
2. The sender writes `quantity` where it wrote `qty`.
3. The sender writes the temperature as a number (`21.5`) where it was typed as text (`"21.5"`, sometimes `"n/a"`).

Rows holding the right value after all three, of 100,000. The others are empty; none of the three ways left a wrong value.

| column | Formbase | documents + view | table + migration |
|---|---|---|---|
| `operator` | **100,000** | **100,000** | 74,000 — the first 26,000 were never kept |
| `quantity`, in one column | **100,000** | **100,000** | 99,000 — 1,000 arrived before the migration |
| `temperature`, as a number | **100,000** | **100,000** | **100,000** — and what was typed is gone |

- **Formbase and the view bring everything back; the table cannot.** Both kept the documents. The declaration says that `quantity` used to come
  as `qty` (`formerSourceKeys`) and that the temperature may be a number written as text (`numberAsText`); the view says both in SQL.
- **Formbase alone says what happened.** Before anybody had changed anything, its next run named `quantity` as carried by 1,000
  documents and declared by nobody, and `qty` as absent from 1,000. Values it could not read are listed by document. The view and the
  table hold empty cells and say nothing.

What a person writes, and how long until the table shows it:

| change | Formbase: one field of the declaration | documents + view: one expression, the view dropped and created | table + migration: one `ALTER TABLE`, and the insert code |
|---|---|---|---|
| `operator` | 2.1 s | 29 ms | 0.7 ms |
| `quantity` | 3.8 s | 50 ms | 0.7 ms |
| `temperature` | 5.8 s | 91 ms | 68 ms |

The run prints the SQL it used. While Formbase builds, readers keep the table they had; dropping the view takes it from them until the new one is there.

## Building the table again

Median of three rounds, slowest and fastest in brackets; one round after a change at a million reports.

| reports | after a changed field: Formbase | view | after 1,000 more reports: Formbase | view |
|---|---|---|---|---|
| 10,000 | 912 ms (880–917) | 14 ms (13–23) | 55 ms (54–72) | 14 ms (14–16) |
| 100,000 | 9.4 s (9.1–10.7) | 113 ms (113–122) | **77 ms** (75–113) | 128 ms (122–135) |
| 1,000,000 | 93.4 s | 1.6 s | **71 ms** (62–85) | 1.5 s (1.4–1.7) |

- **A changed form costs Formbase sixty to ninety times what it costs the view.** The view is built inside the database. Formbase reads every document out,
  converts and checks each field, and writes the rows back through MorphDB's API.
- **New documents cost Formbase the same whatever the table's size**, because it reads only them. A materialized view is refreshed whole, so from
  about a hundred thousand reports on it is the slower one. A plain view is never behind, and pays when it is read (below).

## Writing and keeping

| | Formbase | documents | typed table |
|---|---|---|---|
| 1,000 reports at a time, a million in all: per second | 38,466 | 344,462 | 228,555 |
| one report at a time: p50 · p95 | 0.83 · 1.74 ms | 0.19 · 0.41 ms | 0.21 · 0.43 ms |
| bytes kept per report: documents + table | 461 + 320 | 304 + 123 (view) | 132 |

Accepting a report takes about four times as long as a bare `INSERT`, and in batches about nine: each one gets an id, its place in one order
across all writers and the declaration it was accepted under. It takes 1.8 times the space of documents and a view, and six times that of the table alone.

## Reading

Medians.

| reports | question | Formbase | materialized view | plain view | typed table |
|---|---|---|---|---|---|
| 100,000 | the reports of one product | 2.3 ms | 0.2 ms | 7.0 ms | 0.3 ms |
| 100,000 | average quantity per line | 15 ms | 10 ms | 55 ms | 11 ms |
| 1,000,000 | the reports of one product | 5.8 ms | 0.6 ms | 95 ms | 1.3 ms |
| 1,000,000 | average quantity per line | 64 ms | 46 ms | 627 ms | 47 ms |

Every Formbase read is an HTTP request to MorphDB, a few milliseconds each. The more a question reads, the smaller that share.

## What it does not say

- Formbase runs as a library inside the program that measures. Its HTTP host adds a request to each call.
- Everything is on one machine and the loopback interface. The commits wait for a fast local disk.
- One shape of document, flat and small, one writer at a time. No corrections, no repeated sections.
- The view and the migration are written by somebody who knows what changed. The figures leave out how they found out.
- Other libraries that keep documents and project them are not measured yet.
- Compare runs of the same machine only.
