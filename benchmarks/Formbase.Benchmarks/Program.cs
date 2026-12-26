using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Formbase.Benchmarks;
using Formbase.Core.Schema;

// Formbase.Benchmarks <host:port of PostgreSQL> <MorphDB url> [sizes=10000,100000,1000000] [changed=100000] — see benchmarks/README.md; benchmarks/run.sh starts both.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int Batch = 1000;
const int Rounds = 3;
var server = args[0].Split(':');
var sizes = (args.Length > 2 ? args[2] : "10000,100000,1000000").Split(',').Select(int.Parse).ToArray();
var changed = args.Length > 3 ? int.Parse(args[3]) : 100_000;
string Connection(string database, string user) => $"Host={server[0]};Port={server[1]};Database={database};Username={user};Maximum Pool Size=20";

using var http = new HttpClient { BaseAddress = new Uri(args[1]) };
using var created = await http.PostAsJsonAsync("/api/projects", new { name = "bench" });
created.EnsureSuccessStatusCode();
var project = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

await using var formbase = new FormbaseWay(Connection("formbase", "postgres"), args[1], project);
await using var kept = new SqlWay(Connection("kept", "postgres"));
await using var typed = new SqlWay(Connection("typed", "postgres"));
await using var marten = new MartenWay(Connection("marten", "postgres"));
await using var projected = new SqlWay(Connection("marten", "postgres")); // Marten's table is a plain one, read as one.

await WarmUpAsync();
await ChangesAsync(changed);
await RebuildsAsync();
await SingleWritesAsync();
return;

// ── 1. The form changes ────────────────────────────────────────────────────────────────────────────────────────────────

async Task ChangesAsync(int total)
{
    Console.WriteLine($"\n## The form changes three times ({total:N0} reports, a quarter under each form)\n");
    const int Late = 1000; // Reports of a changed form that arrive before anybody has reacted to it.
    var quarter = total / 4;

    FieldHint[] first =
    [
        new("lot", ColumnType.Text), new("product", ColumnType.Text), new("line", ColumnType.Text), new("inspectedOn", ColumnType.Date),
        new("qty", ColumnType.Integer), new("result", ColumnType.Text), new("temperature", ColumnType.Text),
    ];
    Read[] firstRead =
    [
        Read.Text("lot", "lot"), Read.Text("product", "product"), Read.Text("line", "line"), Read.Date("inspected_on", "inspectedOn"),
        Read.Integer("qty", "qty"), Read.Text("result", "result"), Read.Text("temperature", "temperature"),
    ];
    var columns = new List<(string Column, string Field, string Type)>
    {
        ("lot", "lot", "text"), ("product", "product", "text"), ("line", "line", "text"), ("inspected_on", "inspectedOn", "date"),
        ("qty", "qty", "bigint"), ("result", "result", "text"), ("temperature", "temperature", "text"),
    };

    await kept.RunAsync("CREATE TABLE changing (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), body jsonb NOT NULL)");
    await typed.RunAsync("CREATE TABLE changing (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), lot text, product text, line text, inspected_on date, qty bigint, result text, temperature text); CREATE INDEX ON changing (product)");

    async Task ArriveAsync(int from, int to)
    {
        for (var at = from; at < to; at += Batch)
        {
            var batch = Enumerable.Range(at, Math.Min(Batch, to - at)).Select(i => Reports.Json(i, Reports.Era(i, total))).ToArray();
            await formbase.AcceptAsync("changing", batch);
            await kept.KeepAsync("changing", batch);
            await typed.InsertAsync("changing", batch, [.. columns]);
            await marten.AppendAsync("changing", batch);
        }
    }

    const string FirstView = """
        CREATE MATERIALIZED VIEW reports AS SELECT id,
          body->>'lot' AS lot, body->>'product' AS product, body->>'line' AS line, (body->>'inspectedOn')::date AS inspected_on,
          (body->>'qty')::bigint AS qty, body->>'result' AS result, body->>'temperature' AS temperature
        FROM changing;
        CREATE UNIQUE INDEX ON reports (id); CREATE INDEX ON reports (product);
        """;
    var number = """CASE WHEN {0} ~ '^-?[0-9]+(\.[0-9]+)?$' THEN ({0})::numeric END""";

    // The person's part of each change: what they write for each way, run here as written.
    (string Name, FieldHint[] Declaration, string View, string Migration, Action Code, Read[] Projection)[] changes =
    [
        ("add `operator`",
            [.. first, new("operator", ColumnType.Text)],
            FirstView.Replace("AS temperature\n", "AS temperature,\n  body->>'operator' AS operator\n"),
            "ALTER TABLE changing ADD COLUMN operator text",
            () => columns.Add(("operator", "operator", "text")),
            [.. firstRead, Read.Text("operator", "operator")]),
        ("`qty` becomes `quantity`",
            [.. first[..4], new("quantity", ColumnType.Integer, FormerSourceKeys: ["qty"]), .. first[5..], new("operator", ColumnType.Text)],
            FirstView.Replace("AS temperature\n", "AS temperature,\n  body->>'operator' AS operator\n")
                .Replace("(body->>'qty')::bigint AS qty", "coalesce(body->>'quantity', body->>'qty')::bigint AS quantity"),
            "ALTER TABLE changing RENAME COLUMN qty TO quantity",
            () => columns[4] = ("quantity", "quantity", "bigint"),
            [.. firstRead[..4], Read.Integer("quantity", "quantity", "qty"), .. firstRead[5..], Read.Text("operator", "operator")]),
        ("`temperature` becomes a number",
            [.. first[..4], new("quantity", ColumnType.Integer, FormerSourceKeys: ["qty"]), first[5], new("temperature", ColumnType.Decimal, NumberAsText: true), new("operator", ColumnType.Text)],
            FirstView.Replace("body->>'temperature' AS temperature\n", string.Format(number, "body->>'temperature'") + " AS temperature,\n  body->>'operator' AS operator\n")
                .Replace("(body->>'qty')::bigint AS qty", "coalesce(body->>'quantity', body->>'qty')::bigint AS quantity"),
            $"ALTER TABLE changing ALTER COLUMN temperature TYPE numeric USING {string.Format(number, "temperature")}",
            () => columns[6] = ("temperature", "temperature", "numeric"),
            [.. firstRead[..4], Read.Integer("quantity", "quantity", "qty"), firstRead[5], Read.Number("temperature", "temperature"), Read.Text("operator", "operator")]),
    ];

    await marten.ShipAsync("changing", firstRead);
    await ArriveAsync(0, quarter);
    await AnalyzeAsync();
    await formbase.DeclareAndProjectAsync("changing", first);
    await kept.RunAsync(FirstView);
    await marten.RebuildAsync("changing");

    Console.WriteLine("| change | Formbase | documents + view | table + migration | Marten | what Formbase's run named |");
    Console.WriteLine("|---|---|---|---|---|---|");
    for (var n = 0; n < changes.Length; n++)
    {
        var (name, declaration, view, migration, code, projection) = changes[n];
        var from = quarter * (n + 1);
        await ArriveAsync(from, from + Late);
        await AnalyzeAsync();
        var before = await formbase.ProjectAsync("changing"); // What the engine says before anybody has changed anything.

        var clock = Stopwatch.StartNew();
        await formbase.DeclareAndProjectAsync("changing", declaration);
        var formbaseTook = clock.Elapsed;
        clock.Restart();
        await kept.RunAsync("DROP MATERIALIZED VIEW reports;\n" + view);
        var keptTook = clock.Elapsed;
        clock.Restart();
        await typed.RunAsync(migration);
        code();
        var typedTook = clock.Elapsed;
        clock.Restart();
        if (n == 2)
        {
            await projected.RunAsync("DROP TABLE changing.reports"); // Marten adds and drops columns itself; a column it has to retype it leaves to a person.
        }

        await marten.ShipAsync("changing", projection);
        await marten.RebuildAsync("changing");
        var martenTook = clock.Elapsed;

        var named = string.Join(", ", before.UndeclaredFields.Select(f => $"`{f.SourceKey}` undeclared in {f.Count:N0}")
            .Concat(before.AbsentFieldCounts.Where(a => a.Value > 0).Select(a => $"`{a.Key}` absent from {a.Value:N0}")));
        Console.WriteLine($"| {name} | {Took(formbaseTook)} | {Took(keptTook)} | {Took(typedTook)} | {Took(martenTook)} | {named} |");
        await ArriveAsync(from + Late, from + quarter);
    }

    var final = await formbase.ProjectAsync("changing");
    await kept.RunAsync("REFRESH MATERIALIZED VIEW reports");
    await marten.CatchUpAsync("changing");
    Console.WriteLine($"\nThe last run of Formbase was `{final.Mode}`.\n");

    Console.WriteLine("| after the three changes: rows with the right value · an empty one · a wrong one | Formbase | documents + view | table + migration | Marten |");
    Console.WriteLine("|---|---|---|---|---|");
    var tables = new[] { await formbase.ReadAllAsync("changing", "quantity"), await kept.ReadAllAsync("reports"), await typed.ReadAllAsync("changing"), await projected.ReadAllAsync("changing.reports") };
    Compare("`operator`", (s, i) => (s.Operator, Reports.Operator(i)));
    Compare("`quantity`, one column", (s, i) => (s.Quantity, Reports.Quantity(i)));
    Compare("`temperature`, as a number", (s, i) => (s.Temperature, Reports.Temperature(i, Reports.Era(i, total))));

    void Compare(string column, Func<Seen, int, (object? Found, object? Truth)> read) =>
        Console.WriteLine($"| {column} | " + string.Join(" | ", tables.Select(table =>
        {
            var pairs = table.Select(s => read(s, Reports.IndexOf(s.Lot))).ToList();
            var right = pairs.Count(p => Equals(p.Found, p.Truth));
            var empty = pairs.Count(p => p.Found is null && p.Truth is not null);
            return $"{right:N0} · {empty:N0} · {pairs.Count - right - empty:N0}{(pairs.Count == total ? "" : $" (of {pairs.Count:N0} rows)")}";
        })) + " |");

    Console.WriteLine("\nWritten by hand, as run:\n\n```sql");
    foreach (var (name, _, view, migration, _, _) in changes)
    {
        Console.WriteLine($"-- {name}: the view\n{view}\n-- {name}: the migration\n{migration};\n");
    }

    Console.WriteLine("```");
}

// ── 2. Building the table again, and what it all costs to write and keep ───────────────────────────────────────────────

async Task RebuildsAsync()
{
    var written = new List<string>();
    var built = new List<string>();
    var read = new List<string>();
    foreach (var size in sizes)
    {
        var form = $"size{size}";
        await kept.RunAsync($"CREATE TABLE {form} (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), body jsonb NOT NULL)");
        await typed.RunAsync($"CREATE TABLE {form} (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), lot text, product text, line text, inspected_on date, qty bigint, result text, temperature text, operator text); CREATE INDEX ON {form} (product)");
        (string, string, string)[] mapping =
        [
            ("lot", "lot", "text"), ("product", "product", "text"), ("line", "line", "text"), ("inspected_on", "inspectedOn", "date"),
            ("qty", "qty", "bigint"), ("result", "result", "text"), ("temperature", "temperature", "text"), ("operator", "operator", "text"),
        ];
        Read[] Projection(bool note) =>
        [
            Read.Text("lot", "lot"), Read.Text("product", "product"), Read.Text("line", "line"), Read.Date("inspected_on", "inspectedOn"),
            Read.Integer("qty", "qty"), Read.Text("result", "result"), Read.Text("temperature", "temperature"), Read.Text("operator", "operator"),
            .. note ? [Read.Text("note", "note")] : Array.Empty<Read>(),
        ];
        await marten.ShipAsync(form, Projection(false));
        var empty = await SizesAsync();

        // Written in turns, a batch each, so that a slower minute of the machine falls on all four.
        var took = new TimeSpan[4];
        async Task WriteAsync(int from, int to)
        {
            for (var at = from; at < to; at += Batch)
            {
                var batch = Enumerable.Range(at, Math.Min(Batch, to - at)).Select(i => Reports.Json(i, 0)).ToArray();
                took[0] += await TimeAsync(() => formbase.AcceptAsync(form, batch));
                took[1] += await TimeAsync(() => kept.KeepAsync(form, batch));
                took[2] += await TimeAsync(() => typed.InsertAsync(form, batch, mapping));
                took[3] += await TimeAsync(() => marten.AppendAsync(form, batch));
            }
        }

        await WriteAsync(0, size);
        var stored = await SizesAsync();
        await AnalyzeAsync();

        FieldHint[] Declaration(bool note) =>
        [
            new("lot", ColumnType.Text), new("product", ColumnType.Text), new("line", ColumnType.Text), new("inspectedOn", ColumnType.Date),
            new("qty", ColumnType.Integer), new("result", ColumnType.Text), new("temperature", ColumnType.Text), new("operator", ColumnType.Text),
            .. note ? [new FieldHint("note", ColumnType.Text)] : Array.Empty<FieldHint>(),
        ];
        string Select(bool note) =>
            $"SELECT id, body->>'lot' AS lot, body->>'product' AS product, body->>'line' AS line, (body->>'inspectedOn')::date AS inspected_on, (body->>'qty')::bigint AS qty, body->>'result' AS result, body->>'temperature' AS temperature, body->>'operator' AS operator{(note ? ", body->>'note' AS note" : "")} FROM {form}";
        string View(bool note) =>
            $"CREATE MATERIALIZED VIEW {form}_reports AS {Select(note)}; CREATE UNIQUE INDEX ON {form}_reports (id); CREATE INDEX ON {form}_reports (product)";

        var firstBuild = new[] { await TimeAsync(() => formbase.DeclareAndProjectAsync(form, Declaration(false))), await TimeAsync(() => kept.RunAsync(View(false))), await TimeAsync(() => marten.RebuildAsync(form)) };
        var withTable = await SizesAsync();
        await kept.RunAsync($"CREATE VIEW {form}_plain AS {Select(false)}; ANALYZE {form}; ANALYZE {form}_reports");
        await typed.RunAsync($"ANALYZE {form}");
        await projected.RunAsync($"ANALYZE {form}.reports");

        long Bytes(long[] now, long[] then, int way) => (now[way] - then[way]) / size;
        written.Add($"| {size:N0} | {size / took[0].TotalSeconds:N0} | {size / took[1].TotalSeconds:N0} | {size / took[2].TotalSeconds:N0} | {size / took[3].TotalSeconds:N0} | {Bytes(stored, empty, 0):N0} + {Bytes(withTable, stored, 0):N0} B | {Bytes(stored, empty, 1):N0} + {Bytes(withTable, stored, 1):N0} B | {Bytes(stored, empty, 2):N0} B | {Bytes(stored, empty, 3):N0} + {Bytes(withTable, stored, 3):N0} B |");

        // Reads, with the table as it was first built.
        var product = 0;
        string Next() => $"P-{product++ * 7 % 5000:D4}";
        string ofProduct = "SELECT * FROM {0} WHERE product = $1 ORDER BY id LIMIT 1000", perLine = "SELECT line, count(*), avg(qty) FROM {0} GROUP BY line";
        foreach (var (name, times, ways) in new (string, int, Func<Task>[])[]
        {
            ("the reports of one product", 200,
            [
                () => formbase.OfProductAsync(form, Next()), () => kept.CountRowsAsync(string.Format(ofProduct, $"{form}_reports"), Next()),
                () => kept.CountRowsAsync(string.Format(ofProduct, $"{form}_plain"), Next()), () => typed.CountRowsAsync(string.Format(ofProduct, form), Next()),
                () => projected.CountRowsAsync(string.Format(ofProduct, $"{form}.reports"), Next()),
            ]),
            ("average quantity per line", 10,
            [
                () => formbase.PerLineAsync(form), () => kept.CountRowsAsync(string.Format(perLine, $"{form}_reports")),
                () => kept.CountRowsAsync(string.Format(perLine, $"{form}_plain")), () => typed.CountRowsAsync(string.Format(perLine, form)),
                () => projected.CountRowsAsync(string.Format(perLine, $"{form}.reports")),
            ]),
        })
        {
            var samples = ways.Select(_ => new List<TimeSpan>()).ToArray();
            for (var n = 0; n < (size >= 1_000_000 ? Math.Max(times / 10, 5) : times); n++)
            {
                for (var way = 0; way < ways.Length; way++)
                {
                    samples[way].Add(await TimeAsync(ways[way]));
                }
            }

            read.Add($"| {size:N0} | {name} | " + string.Join(" | ", samples.Select(s => Took(Median(s)))) + " |");
        }

        // The declaration and the view change by one field each round, so each round builds the whole table.
        var again = new[] { new List<TimeSpan>(), new List<TimeSpan>(), new List<TimeSpan>() };
        for (var round = 0; round < (size >= 1_000_000 ? 1 : Rounds); round++)
        {
            var note = round % 2 == 0;
            again[0].Add(await TimeAsync(() => formbase.DeclareAndProjectAsync(form, Declaration(note))));
            again[1].Add(await TimeAsync(() => kept.RunAsync($"DROP MATERIALIZED VIEW {form}_reports; {View(note)}")));
            again[2].Add(await TimeAsync(async () =>
            {
                await marten.ShipAsync(form, Projection(note));
                await marten.RebuildAsync(form);
            }));
        }

        var forward = new[] { new List<TimeSpan>(), new List<TimeSpan>(), new List<TimeSpan>() };
        for (var round = 0; round < Rounds; round++)
        {
            await WriteAsync(size + (round * Batch), size + ((round + 1) * Batch));
            forward[0].Add(await TimeAsync(() => formbase.ProjectAsync(form)));
            forward[1].Add(await TimeAsync(() => kept.RunAsync($"REFRESH MATERIALIZED VIEW {form}_reports")));
            forward[2].Add(await TimeAsync(() => marten.CatchUpAsync(form)));
        }

        built.Add($"| {size:N0} | {Took(firstBuild[0])} | {Took(firstBuild[1])} | {Took(firstBuild[2])} | {Range(again[0])} | {Range(again[1])} | {Range(again[2])} | {Range(forward[0])} | {Range(forward[1])} | {Range(forward[2])} |");
        Console.Error.WriteLine($"{size:N0} done");
    }

    Console.WriteLine("\n## Building the table again\n");
    Console.WriteLine("| reports | first build: Formbase | first build: view | first build: Marten | after a changed field: Formbase | after a changed field: view | after a changed field: Marten | after 1,000 more reports: Formbase | after 1,000 more reports: view | after 1,000 more reports: Marten |\n|---|---|---|---|---|---|---|---|---|---|");
    built.ForEach(Console.WriteLine);
    Console.WriteLine("\n## Writing, 1,000 reports at a time, and what is kept per report\n");
    Console.WriteLine("| reports | per second: Formbase | documents | typed table | Marten | kept: Formbase, documents + table | documents + view | typed table | Marten, events + table |\n|---|---|---|---|---|---|---|---|---|");
    written.ForEach(Console.WriteLine);
    Console.WriteLine("\n## Reading\n");
    Console.WriteLine("| reports | question | Formbase | materialized view | plain view | typed table | Marten |\n|---|---|---|---|---|---|---|");
    read.ForEach(Console.WriteLine);
}

// ── 3. One report at a time ────────────────────────────────────────────────────────────────────────────────────────────

async Task SingleWritesAsync()
{
    await kept.RunAsync("CREATE TABLE single (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), body jsonb NOT NULL)");
    await typed.RunAsync("CREATE TABLE single (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, received_at timestamptz NOT NULL DEFAULT now(), lot text, product text, qty bigint); CREATE INDEX ON single (product)");
    await marten.ShipAsync("single", Read.Text("lot", "lot"), Read.Text("product", "product"), Read.Integer("qty", "qty"));
    var samples = new[] { new List<TimeSpan>(), new List<TimeSpan>(), new List<TimeSpan>(), new List<TimeSpan>() };
    for (var i = 0; i < 3000; i++)
    {
        var json = Reports.Json(i, 0);
        samples[0].Add(await TimeAsync(() => formbase.AcceptAsync("single", json)));
        samples[1].Add(await TimeAsync(() => kept.KeepAsync("single", [json])));
        samples[2].Add(await TimeAsync(() => typed.InsertAsync("single", [json], ("lot", "lot", "text"), ("product", "product", "text"), ("qty", "qty", "bigint"))));
        samples[3].Add(await TimeAsync(() => marten.AppendAsync("single", [json])));
    }

    Console.WriteLine("\n## One report at a time (p50 · p95)\n\n| Formbase | documents | typed table | Marten |\n|---|---|---|---|");
    Console.WriteLine("| " + string.Join(" | ", samples.Select(s => { s.Sort(); return $"{s[s.Count / 2].TotalMilliseconds:0.00} · {s[s.Count * 95 / 100].TotalMilliseconds:0.00} ms"; })) + " |");
}

async Task WarmUpAsync()
{
    var batch = Enumerable.Range(0, Batch).Select(i => Reports.Json(i, 0)).ToArray();
    await kept.RunAsync("CREATE TABLE warm (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, body jsonb NOT NULL)");
    await typed.RunAsync("CREATE TABLE warm (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, lot text, product text)");
    Read[] few = [Read.Text("lot", "lot"), Read.Text("product", "product")];
    for (var n = 0; n < 5; n++)
    {
        await marten.ShipAsync("warm", n % 2 == 0 ? few : [.. few, Read.Text("line", "line")]);
        await marten.AppendAsync("warm", batch);
        await marten.RebuildAsync("warm");
        await formbase.AcceptAsync("warm", batch);
        await kept.KeepAsync("warm", batch);
        await typed.InsertAsync("warm", batch, ("lot", "lot", "text"), ("product", "product", "text"));
        await formbase.DeclareAndProjectAsync("warm", n % 2 == 0
            ? [new("lot", ColumnType.Text), new("product", ColumnType.Text)]
            : [new("lot", ColumnType.Text), new("product", ColumnType.Text), new("line", ColumnType.Text)]);
        await formbase.OfProductAsync("warm", "P-0001");
    }
}

// PostgreSQL plans by statistics it gathers on its own a minute or so after a load. Building a table before that measures the wait, not the way:
// one of them took several times its usual time.
async Task AnalyzeAsync()
{
    foreach (var database in new[] { "formbase", "morphdb", "kept", "typed", "marten" })
    {
        await using var one = new SqlWay(Connection(database, "postgres"));
        await one.RunAsync("ANALYZE");
    }
}

// Formbase keeps the documents in one database and the table in MorphDB's; the others have one each.
async Task<long[]> SizesAsync()
{
    await kept.RunAsync("CHECKPOINT");
    return
    [
        await kept.ScalarAsync("SELECT pg_database_size('formbase') + pg_database_size('morphdb')"),
        await kept.ScalarAsync("SELECT pg_database_size('kept')"),
        await kept.ScalarAsync("SELECT pg_database_size('typed')"),
        await kept.ScalarAsync("SELECT pg_database_size('marten')"),
    ];
}

static async Task<TimeSpan> TimeAsync(Func<Task> work)
{
    var clock = Stopwatch.StartNew();
    await work();
    return clock.Elapsed;
}

static TimeSpan Median(List<TimeSpan> samples) => samples.Order().ElementAt(samples.Count / 2);

static string Took(TimeSpan took) => took.TotalSeconds >= 1 ? $"{took.TotalSeconds:0.0} s" : took.TotalMilliseconds >= 10 ? $"{took.TotalMilliseconds:0} ms" : $"{took.TotalMilliseconds:0.0} ms";

static string Range(List<TimeSpan> samples) => samples.Count == 1 ? Took(samples[0]) : $"{Took(Median(samples))} ({Took(samples.Min())}–{Took(samples.Max())})";
