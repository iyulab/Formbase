using System.Globalization;
using Formbase.Core.Ports;
using Formbase.Core.Primitives;
using Formbase.Core.Projection;
using Formbase.Core.Query;
using Formbase.Core.Schema;

namespace Formbase.Core.InMemory;

/// <summary>
/// In-process <see cref="IProjectionStore"/> — the reference target for projection, and the store the
/// projector/record-query are tested against without a real database. Create fails if the table
/// exists; insert, replace and query fail if it does not.
/// </summary>
public sealed class InMemoryProjectionStore : IProjectionStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Table> _tables = new(StringComparer.Ordinal);

    public Task<bool> TableExistsAsync(string tableName, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_tables.ContainsKey(tableName));
        }
    }

    public Task DropTableAsync(string tableName, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _tables.Remove(tableName);
            return Task.CompletedTask;
        }
    }

    public Task CreateTableAsync(TableSchema schema, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_tables.ContainsKey(schema.TableName))
            {
                throw new InvalidOperationException($"Table '{schema.TableName}' already exists; drop it before creating.");
            }

            _tables[schema.TableName] = new Table(schema);
            return Task.CompletedTask;
        }
    }

    public Task ShapeTableAsync(TableSchema schema, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        lock (_gate)
        {
            if (!_tables.TryGetValue(schema.TableName, out var existing))
            {
                _tables[schema.TableName] = new Table(schema);
                return Task.CompletedTask;
            }

            var was = existing.Schema.Columns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            var kept = schema.Columns.Where(c => was.TryGetValue(c.Name, out var type) && type == c.Type).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var required = schema.Columns.Where(c => !c.Nullable).Select(c => c.Name).ToList();
            var rows = existing.Rows
                .Select(row => row.Where(field => kept.Contains(field.Key)).ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal))
                .ToList();
            if (rows.FirstOrDefault(row => required.Any(column => row.GetValueOrDefault(column) is null)) is { } empty)
            {
                var column = required.First(c => empty.GetValueOrDefault(c) is null);
                throw new InvalidOperationException($"Column '{column}' of '{schema.TableName}' may not be empty, and a row has no value in it.");
            }

            var shaped = new Table(schema);
            shaped.Rows.AddRange(rows);
            _tables[schema.TableName] = shaped;
            return Task.CompletedTask;
        }
    }

    public Task<int> BulkInsertAsync(string tableName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var table = Require(tableName);
            foreach (var row in rows)
            {
                table.Rows.Add(new Dictionary<string, object?>(row, StringComparer.Ordinal));
            }

            return Task.FromResult(rows.Count);
        }
    }

    public Task<int> ReplaceRowsAsync(
        string tableName,
        IReadOnlyCollection<RecordKey> removeKeys,
        IReadOnlyCollection<DocumentId> removeDocuments,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken cancellationToken = default)
    {
        var keys = removeKeys.Select(k => k.Value).ToHashSet(StringComparer.Ordinal);
        var documents = removeDocuments.Select(d => d.Value).ToHashSet();
        lock (_gate)
        {
            var table = Require(tableName);
            table.Rows.RemoveAll(row =>
                (row.TryGetValue(ProjectionSystemColumns.RecordKey, out var key) && key is string k && keys.Contains(k))
                || (row.TryGetValue(ProjectionSystemColumns.DocumentId, out var id) && id is Guid g && documents.Contains(g)));
            foreach (var row in rows)
            {
                table.Rows.Add(new Dictionary<string, object?>(row, StringComparer.Ordinal));
            }

            return Task.FromResult(rows.Count);
        }
    }

    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(string tableName, QuerySpec spec, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var table = Require(tableName);
            IEnumerable<Dictionary<string, object?>> query = Resolved(table, spec.ReferenceSources);

            if (spec.Filters is { Count: > 0 } filters)
            {
                query = query.Where(row => filters.All(f => Matches(row, f)));
            }

            if (spec.Children is { Count: > 0 } children)
            {
                var having = HavingChildren(children);
                query = query.Where(having);
            }

            if (spec.OrderBy is { Count: > 0 } orderBy)
            {
                query = ApplyOrder(query, orderBy);
            }

            if (spec.Offset is { } offset)
            {
                query = query.Skip(offset);
            }

            if (spec.Limit is { } limit)
            {
                query = query.Take(limit);
            }

            IReadOnlyList<IReadOnlyDictionary<string, object?>> result = query
                .Select(row => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(row, StringComparer.Ordinal))
                .ToList();

            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<AggregateGroup>> AggregateAsync(string tableName, AggregateSpec spec, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var table = Require(tableName);
            var groupBy = spec.GroupBy ?? [];
            var rows = Resolved(table);
            var kept = spec.Filters is { Count: > 0 } filters
                ? rows.Where(row => filters.All(f => Matches(row, f))).ToList()
                : rows;
            if (spec.Children is { Count: > 0 } children)
            {
                kept = [.. kept.Where(HavingChildren(children))];
            }

            if (groupBy.Count == 0)
            {
                // Ungrouped counts are one answer even when nothing is kept — COUNT(*) over no rows is 0,
                // not an absent row.
                IReadOnlyList<AggregateGroup> total =
                    [new AggregateGroup(new Dictionary<string, object?>(StringComparer.Ordinal), kept.Count, RecordsOf(kept, spec.RecordsPerGroup), Measure(kept, spec.Measures))];
                return Task.FromResult(total);
            }

            IReadOnlyList<AggregateGroup> groups = kept
                .GroupBy(row => new GroupKey(groupBy.Select(column => row.GetValueOrDefault(column)).ToArray()))
                .Select(group => new AggregateGroup(
                    groupBy.Select((column, i) => (column, value: group.Key.Values[i]))
                        .ToDictionary(pair => pair.column, pair => pair.value, StringComparer.Ordinal),
                    group.LongCount(),
                    RecordsOf(group, spec.RecordsPerGroup),
                    Measure(group.ToList(), spec.Measures)))
                .ToList();

            return Task.FromResult(groups);
        }
    }

    /// <summary>
    /// The table's rows with each reference column computed from its target table as it stands now —
    /// the row the via column identifies, the latest accepted when several match, null when none does
    /// or the target cannot answer — its table does not exist, or was built without the column read or
    /// the column matched. Filters, orders and groups then read the computed value like any other.
    /// With <paramref name="sources"/>, each reference also carries the target row it was read from.
    /// </summary>
    private List<Dictionary<string, object?>> Resolved(Table table, bool sources = false)
    {
        var references = table.Schema.Columns.Where(c => c.Reference is not null).ToList();
        if (references.Count == 0)
        {
            return table.Rows;
        }

        var rows = table.Rows.Select(row => new Dictionary<string, object?>(row, StringComparer.Ordinal)).ToList();
        foreach (var column in references)
        {
            var reference = column.Reference!;
            var target = _tables.TryGetValue(reference.TargetTable, out var found) && Answers(found, reference) ? found : null;
            foreach (var row in rows)
            {
                var read = target is null ? null : Read(target, reference, row.GetValueOrDefault(reference.ViaColumn));
                row[column.Name] = read?.GetValueOrDefault(reference.ValueColumn);
                if (sources)
                {
                    row[ProjectionSystemColumns.SourceDocumentOf(column.Name)] = read?.GetValueOrDefault(ProjectionSystemColumns.DocumentId);
                    row[ProjectionSystemColumns.SourceKeyOf(column.Name)] = read?.GetValueOrDefault(ProjectionSystemColumns.RecordKey);
                    row[ProjectionSystemColumns.SourceRowOf(column.Name)] = read?.GetValueOrDefault(ProjectionSystemColumns.Row);
                    row[ProjectionSystemColumns.SourceAnswersOf(column.Name)] = target is not null;
                }
            }
        }

        return rows;
    }

    /// <summary>Whether <paramref name="target"/> was built with the column a reference reads and the column it matches.</summary>
    private static bool Answers(Table target, ReferenceDef reference)
    {
        var matched = reference.Lookup is TargetLookup.FieldLookup field ? field.Name : ProjectionSystemColumns.Record;
        return target.Schema.Columns.Any(c => c.Name == reference.ValueColumn)
            && target.Schema.Columns.Any(c => c.Name == matched);
    }

    /// <summary>
    /// The target row <paramref name="via"/> identifies — the latest accepted when several do, and of a
    /// section's rows sharing that document, the first by position — or null.
    /// </summary>
    private static Dictionary<string, object?>? Read(Table target, ReferenceDef reference, object? via)
    {
        if (via is null)
        {
            return null;
        }

        Dictionary<string, object?>? latest = null;
        foreach (var candidate in target.Rows)
        {
            if (Identifies(candidate, reference.Lookup, via) && (latest is null || Later(candidate, latest)))
            {
                latest = candidate;
            }
        }

        return latest;
    }

    private static bool Later(Dictionary<string, object?> candidate, Dictionary<string, object?> latest)
    {
        var byWatermark = ValueOrder.Compare(candidate.GetValueOrDefault(ProjectionSystemColumns.Watermark), latest.GetValueOrDefault(ProjectionSystemColumns.Watermark));
        return byWatermark > 0
            || (byWatermark == 0 && ValueOrder.Compare(candidate.GetValueOrDefault(ProjectionSystemColumns.Row), latest.GetValueOrDefault(ProjectionSystemColumns.Row)) < 0);
    }

    /// <summary>
    /// Whether <paramref name="row"/> is the target row <paramref name="via"/> identifies: by the
    /// lookup field's value, or by record identity — <see cref="ProjectionSystemColumns.Record"/>,
    /// compared as the other stores compare it, one text equality. A row without the column (built
    /// before it existed) identifies nothing, as a target that cannot answer.
    /// </summary>
    private static bool Identifies(Dictionary<string, object?> row, TargetLookup lookup, object via) => lookup switch
    {
        TargetLookup.FieldLookup field => Equals(row.GetValueOrDefault(field.Name), via),
        _ => row.GetValueOrDefault(ProjectionSystemColumns.Record) is string record
            && string.Equals(record, via as string, StringComparison.Ordinal),
    };

    /// <summary>
    /// Each measure over the group's rows: the values present in the column, summed, averaged,
    /// bounded or told apart — null when none is, except a distinct count, which is zero. Sums and averages are exact decimal arithmetic, as the
    /// SQL backends' numeric sums are.
    /// </summary>
    private static List<MeasureValue> Measure(IReadOnlyCollection<Dictionary<string, object?>> rows, IReadOnlyList<AggregateMeasure>? measures) =>
        (measures ?? [])
            .Select(measure =>
            {
                var values = rows.Select(row => row.GetValueOrDefault(measure.Column)).Where(value => value is not null).ToList();
                object? result = measure.Function == MeasureFunction.CountDistinct
                    ? (long)values.Distinct().Count()
                    : values.Count == 0
                    ? null
                    : measure.Function switch
                    {
                        MeasureFunction.Sum => values.Sum(value => ExactNumber.ToDecimal(value!)),
                        MeasureFunction.Average => values.Sum(value => ExactNumber.ToDecimal(value!)) / values.Count,
                        MeasureFunction.Min => values.Min(ValueOrder.Comparer),
                        MeasureFunction.Max => values.Max(ValueOrder.Comparer),
                        _ => throw new ArgumentOutOfRangeException(nameof(measures), measure.Function, null),
                    };
                return new MeasureValue(measure, result, values.Count);
            })
            .ToList();

    /// <summary>The first <paramref name="limit"/> rows' records in the order they were accepted, or null when none were asked for.</summary>
    private static List<RecordRef>? RecordsOf(IEnumerable<Dictionary<string, object?>> rows, int? limit) =>
        limit is { } n
            ? rows
                .OrderBy(row => row.GetValueOrDefault(ProjectionSystemColumns.Watermark), ValueOrder.Comparer)
                .ThenBy(row => row.GetValueOrDefault(ProjectionSystemColumns.Row), ValueOrder.Comparer)
                .Take(n)
                .Select(row => new RecordRef(
                    DocumentId.From((Guid)row[ProjectionSystemColumns.DocumentId]!),
                    row.GetValueOrDefault(ProjectionSystemColumns.RecordKey) is string key ? RecordKey.Create(key) : null,
                    row.GetValueOrDefault(ProjectionSystemColumns.Row) is long position ? (int)position : null))
                .ToList()
            : null;

    private static IEnumerable<Dictionary<string, object?>> ApplyOrder(
        IEnumerable<Dictionary<string, object?>> query, IReadOnlyList<OrderKey> orderBy)
    {
        IOrderedEnumerable<Dictionary<string, object?>>? ordered = null;
        foreach (var key in orderBy)
        {
            var column = key.Column;
            object? Selector(Dictionary<string, object?> row) => row.GetValueOrDefault(column);

            ordered = ordered is null
                ? (key.Descending ? query.OrderByDescending(Selector, ValueOrder.Comparer) : query.OrderBy(Selector, ValueOrder.Comparer))
                : (key.Descending ? ordered.ThenByDescending(Selector, ValueOrder.Comparer) : ordered.ThenBy(Selector, ValueOrder.Comparer));
        }

        return ordered ?? query;
    }

    /// <summary>
    /// The parent rows that, for every child filter, have at least one child row joined to it that the
    /// condition keeps — or, for a <see cref="ChildQuantifier.None"/> filter, have none: an <c>EXISTS</c> or
    /// <c>NOT EXISTS</c> per filter, as a SQL store answers it (a parent whose join column is null has no
    /// child row). The parent values that have one are gathered once per filter, so each parent row is a
    /// set lookup.
    /// </summary>
    private Func<Dictionary<string, object?>, bool> HavingChildren(IReadOnlyList<ChildFilter> children)
    {
        var sets = children.Select(child =>
        {
            var join = child.Join ?? throw new ArgumentException($"The child filter on '{child.Relation}' arrived without its join; the record query sets it.", nameof(children));
            var linked = Resolved(Require(join.ChildTable))
                .Where(row => child.Condition is not { } condition || Matches(row, condition))
                .Select(row => row.GetValueOrDefault(join.ChildKeyColumn))
                .Where(value => value is not null)
                .ToHashSet();
            return (join.ParentColumn, Linked: linked, Wanted: child.Quantifier == ChildQuantifier.Any);
        }).ToList();

        return row => sets.All(set => (row.GetValueOrDefault(set.ParentColumn) is { } value && set.Linked.Contains(value)) == set.Wanted);
    }

    /// <summary>
    /// SQL's reading of a filter, which is the one a real store gives: a null column matches only an
    /// equality with null, text matching ignores case, and a value of another type than the column's
    /// matches nothing (the caller has coerced values to the declared type already).
    /// </summary>
    private static bool Matches(Dictionary<string, object?> row, FieldFilter filter)
    {
        row.TryGetValue(filter.Column, out var actual);

        switch (filter.Operator)
        {
            case FilterOperator.Equal:
                return Equals(actual, filter.Value);
            case FilterOperator.IsNull:
                return actual is null;
            case FilterOperator.IsNotNull:
                return actual is not null;
            case FilterOperator.In:
                return actual is not null && filter.Value is IEnumerable<object?> values && values.Contains(actual);
        }

        if (actual is null || filter.Value is null)
        {
            return false;
        }

        return filter.Operator switch
        {
            FilterOperator.Contains => actual is string text && filter.Value is string part
                && text.Contains(part, StringComparison.OrdinalIgnoreCase),
            FilterOperator.StartsWith => actual is string text && filter.Value is string prefix
                && text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase),
            _ => actual.GetType() == filter.Value.GetType() && filter.Operator switch
            {
                FilterOperator.GreaterThan => ValueOrder.Compare(actual, filter.Value) > 0,
                FilterOperator.GreaterThanOrEqual => ValueOrder.Compare(actual, filter.Value) >= 0,
                FilterOperator.LessThan => ValueOrder.Compare(actual, filter.Value) < 0,
                FilterOperator.LessThanOrEqual => ValueOrder.Compare(actual, filter.Value) <= 0,
                _ => false,
            },
        };
    }

    /// <summary>A group's key values, compared element by element so equal combinations form one group.</summary>
    private sealed class GroupKey(object?[] values) : IEquatable<GroupKey>
    {
        public object?[] Values { get; } = values;

        public bool Equals(GroupKey? other) =>
            other is not null && Values.Length == other.Values.Length && Values.Zip(other.Values).All(pair => Equals(pair.First, pair.Second));

        public override bool Equals(object? obj) => Equals(obj as GroupKey);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in Values)
            {
                hash.Add(value);
            }

            return hash.ToHashCode();
        }
    }

    private Table Require(string tableName)
        => _tables.TryGetValue(tableName, out var table)
            ? table
            : throw new InvalidOperationException($"Table '{tableName}' does not exist.");

    private sealed class Table(TableSchema schema)
    {
        public TableSchema Schema { get; } = schema;

        public List<Dictionary<string, object?>> Rows { get; } = [];
    }
}
