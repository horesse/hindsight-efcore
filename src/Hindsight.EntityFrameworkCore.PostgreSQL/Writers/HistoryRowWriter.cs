using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Hindsight.Writers;

/// <summary>Writes groups of pending history rows on the context's connection and transaction.</summary>
internal static class HistoryRowWriter
{
    private const string Infinity = "'infinity'::timestamptz";
    private static readonly string[] _contextColumns =
    [
        HindsightHistoryColumns.ChangedBy,
        HindsightHistoryColumns.ChangedByName,
        HindsightHistoryColumns.CorrelationId,
        HindsightHistoryColumns.Reason,
        HindsightHistoryColumns.Extra,
    ];

    // The plan identifies a model's mappings. The helper also matters when a model is shared across
    // service providers. Cache only the SQL and mappings, with neither a context nor values from a save.
    private static readonly ConditionalWeakTable<TemporalWritePlan, ConditionalWeakTable<ISqlGenerationHelper, HistoryTemplates>> _templates = new();

    public static void Write(
        DbContext context, DateTimeOffset timestamp, ChangeContext changeContext, IReadOnlyList<PendingHistoryRow> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var (connection, transaction, sqlHelper) = Resolve(context);
        using var parameterFactory = connection.CreateCommand();
        if (rows.Count == 1)
        {
            parameterFactory.Transaction = transaction;
            PrepareSingle(parameterFactory, sqlHelper, rows[0], timestamp, changeContext);
            parameterFactory.ExecuteNonQuery();
            return;
        }

        for (var start = 0; start < rows.Count; start += TemporalValues.RowsPerBatch)
        {
            using var batch = connection.CreateBatch();
            batch.Transaction = transaction;
            AppendCommands(batch, parameterFactory, sqlHelper, rows, timestamp, changeContext, start);
            batch.ExecuteNonQuery();
        }
    }

    public static async Task WriteAsync(
        DbContext context, DateTimeOffset timestamp, ChangeContext changeContext,
        IReadOnlyList<PendingHistoryRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var (connection, transaction, sqlHelper) = Resolve(context);
        await using var parameterFactory = connection.CreateCommand();
        if (rows.Count == 1)
        {
            parameterFactory.Transaction = transaction;
            PrepareSingle(parameterFactory, sqlHelper, rows[0], timestamp, changeContext);
            await parameterFactory.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        for (var start = 0; start < rows.Count; start += TemporalValues.RowsPerBatch)
        {
            await using var batch = connection.CreateBatch();
            batch.Transaction = transaction;
            AppendCommands(batch, parameterFactory, sqlHelper, rows, timestamp, changeContext, start);
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static (DbConnection Connection, DbTransaction? Transaction, ISqlGenerationHelper SqlHelper) Resolve(DbContext context)
        => (context.Database.GetDbConnection(),
            context.Database.CurrentTransaction?.GetDbTransaction(),
            context.GetService<ISqlGenerationHelper>());

    private static HistoryTemplates TemplatesFor(TemporalWritePlan plan, ISqlGenerationHelper sqlHelper)
        => _templates.GetOrCreateValue(plan).GetOrAdd(sqlHelper, static (helper, key) => BuildTemplates(key, helper), plan);

    private static void PrepareSingle(
        DbCommand command, ISqlGenerationHelper sqlHelper, PendingHistoryRow row,
        DateTimeOffset timestamp, ChangeContext changeContext)
    {
        var templates = TemplatesFor(row.Plan, sqlHelper);
        var statement = templates.For(row.State);
        command.CommandText = statement.SingleSql;
        statement.Input.BindSingle(command, row);
        BindSharedParameters(command.Parameters, command, templates, statement.Operation, timestamp, changeContext);
    }

    private static void AppendCommands(
        DbBatch batch, DbCommand parameterFactory, ISqlGenerationHelper sqlHelper,
        IReadOnlyList<PendingHistoryRow> rows, DateTimeOffset timestamp, ChangeContext changeContext, int start)
    {
        var end = Math.Min(start + TemporalValues.RowsPerBatch, rows.Count);
        var index = start;
        while (index < end)
        {
            var row = rows[index];
            var templates = TemplatesFor(row.Plan, sqlHelper);
            var statement = templates.For(row.State);
            var limit = Math.Min(index + statement.MaxRows, end);
            var next = index + 1;
            // Keep the original write order across types and operations. Within a group EF tracks
            // one entry per full key. A partially excluded key can identify the same history chain
            // on several entries, so those closes must remain separate statements.
            while (next < limit && rows[next].Plan == row.Plan && rows[next].State == row.State)
            {
                next++;
            }

            var command = batch.CreateBatchCommand();
            var values = statement.Input.BindBatch(command, parameterFactory, rows, index, next);
            command.CommandText = statement.SqlBeforeInput + values + statement.SqlAfterInput;
            BindSharedParameters(command.Parameters, parameterFactory, templates, statement.Operation, timestamp, changeContext);
            batch.BatchCommands.Add(command);
            index = next;
        }
    }

    private static void BindSharedParameters(
        DbParameterCollection parameters, DbCommand parameterFactory, HistoryTemplates templates,
        short operation, DateTimeOffset timestamp, ChangeContext changeContext)
    {
        ReadOnlySpan<string?> values =
            [changeContext.ChangedBy, changeContext.ChangedByName, changeContext.CorrelationId, changeContext.Reason, changeContext.Extra];
        for (var i = 0; i < values.Length; i++)
        {
            var (name, mapping) = templates.ContextBindings[i];
            parameters.Add(mapping.CreateParameter(parameterFactory, name, values[i]));
        }

        AddParameter(parameters, parameterFactory, "@op", operation);
        AddParameter(parameters, parameterFactory, "@ts", timestamp);
    }

    private static void AddParameter(DbParameterCollection parameters, DbCommand parameterFactory, string name, object value)
    {
        var parameter = parameterFactory.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        parameters.Add(parameter);
    }

    private static HistoryTemplates BuildTemplates(TemporalWritePlan plan, ISqlGenerationHelper sqlHelper)
    {
        var historyType = plan.HistoryEntityType;
        var table = sqlHelper.DelimitIdentifier(historyType.GetTableName()!, historyType.GetSchema());
        var validFrom = sqlHelper.DelimitIdentifier(plan.PeriodStartColumn);
        var validTo = sqlHelper.DelimitIdentifier(plan.PeriodEndColumn);
        var operationColumn = sqlHelper.DelimitIdentifier(HindsightHistoryColumns.Operation);

        var columns = plan.Columns.Select(versioned => new TemporalValues.Column(
            versioned.Column, historyType.FindProperty(versioned.Column)!.GetRelationalTypeMapping())).ToList();
        var input = new TemporalValues(columns);
        var contextBindings = _contextColumns.Select((column, index) => (
            "@c" + index.ToString(CultureInfo.InvariantCulture),
            historyType.FindProperty(column)!.GetRelationalTypeMapping())).ToArray();
        var insertColumns = string.Join(", ", columns.Select(column => sqlHelper.DelimitIdentifier(column.Name))
            .Concat(_contextColumns.Select(column => sqlHelper.DelimitIdentifier(column))));
        var insertValues = string.Join(", ", Enumerable.Range(0, columns.Count)
            .Select(index => "i." + TemporalValues.ColumnName(index))
            .Concat(contextBindings.Select(binding => binding.Item1)));
        var insertInto = $"INSERT INTO {table} ({insertColumns}, {validFrom}, {validTo}, {operationColumn})";

        var keys = plan.SourceEntityType.FindPrimaryKey()!.Properties.Select(key =>
            new TemporalValues.Column(key.GetColumnName()!, key.GetRelationalTypeMapping())).ToList();
        var keyInput = new TemporalValues(keys);
        var source = sqlHelper.DelimitIdentifier(plan.SourceEntityType.GetTableName()!, plan.SourceEntityType.GetSchema());
        var sourceMatch = string.Join(" AND ", keys.Select((key, index) =>
            $"s.{sqlHelper.DelimitIdentifier(key.Name)} = i.{TemporalValues.ColumnName(index)}"));
        var storedValues = string.Join(", ", columns.Select(column => $"s.{sqlHelper.DelimitIdentifier(column.Name)}")
            .Concat(contextBindings.Select(binding => binding.Item1)));

        string Match(List<TemporalValues.Column> fields) => string.Join(" AND ", plan.KeyColumns.Select(key =>
            $"h.{sqlHelper.DelimitIdentifier(key)} = i.{TemporalValues.ColumnName(fields.FindIndex(column => column.Name == key))}"));

        // The latest closed period can end after the clock value, even in a single transaction.
        var add = $"""
            {insertInto}
            SELECT {insertValues}, GREATEST(@ts, (SELECT h.{validTo} FROM {table} AS h
                WHERE {Match(columns)} AND h.{validTo} <> {Infinity} ORDER BY h.{validFrom} DESC LIMIT 1)), {Infinity}, @op
            FROM input AS i ORDER BY i.row_index
            """;

        // Join once instead of rescanning closed for every input. An ambiguous chain must
        // still fail: a NULL boundary violates the mandatory valid_from constraint.
        string Close(string match) => $"""
            , closed AS (
                UPDATE {table} AS h SET {validTo} = GREATEST(@ts, h.{validFrom} + INTERVAL '1 microsecond')
                FROM input AS i WHERE {match} AND h.{validTo} = {Infinity}
                RETURNING i.row_index, h.{validTo} AS closed_at
            ), boundaries AS (
                SELECT row_index, CASE WHEN count(*) = 1 THEN max(closed_at) END AS starts_at
                FROM closed GROUP BY row_index
            )
            """;
        const string start = "CASE WHEN b.row_index IS NULL THEN @ts ELSE b.starts_at END";
        // An attached stub or stale tracked entity cannot supply a complete snapshot.
        // Fail on a missing source row (including an invisible row under RLS).
        var update = $"""
            {Close(Match(keys))}
            {insertInto}
            SELECT {storedValues}, CASE WHEN s.{sqlHelper.DelimitIdentifier(keys[0].Name)} IS NOT NULL THEN {start} END, {Infinity}, @op
            FROM input AS i LEFT JOIN boundaries AS b ON b.row_index = i.row_index
            LEFT JOIN {source} AS s ON {sourceMatch} ORDER BY i.row_index
            """;
        var delete = $"""
            {Close(Match(columns))}
            {insertInto} SELECT {insertValues}, {start}, {start}, @op
            FROM input AS i LEFT JOIN boundaries AS b ON b.row_index = i.row_index ORDER BY i.row_index
            """;

        var shared = contextBindings.Length + 2;
        var fullKey = plan.KeyColumns.Count == keys.Count;
        return new HistoryTemplates(contextBindings,
            new Statement(input, add, HistoryOperation.Insert, input.RowsPerStatement(shared)),
            new Statement(keyInput, update, HistoryOperation.Update, fullKey ? keyInput.RowsPerStatement(shared) : 1),
            new Statement(input, delete, HistoryOperation.Delete, fullKey ? input.RowsPerStatement(shared) : 1));
    }

    private sealed record HistoryTemplates(
        (string Name, RelationalTypeMapping Mapping)[] ContextBindings, Statement Insert, Statement Update, Statement Delete)
    {
        public Statement For(EntityState state) => state switch
        {
            EntityState.Added => Insert,
            EntityState.Modified => Update,
            EntityState.Deleted => Delete,
            _ => throw new UnreachableException(),
        };
    }

    private sealed class Statement(TemporalValues input, string sqlAfterInput, HistoryOperation operation, int maxRows)
    {
        public TemporalValues Input { get; } = input;
        public string SqlBeforeInput { get; } = $"WITH input({input.ColumnNames}) AS (";
        public string SqlAfterInput { get; } = ") " + sqlAfterInput;
        public string SingleSql { get; } = $"WITH input({input.ColumnNames}) AS ({input.SingleRowSql}) {sqlAfterInput}";
        public short Operation { get; } = (short)operation;
        public int MaxRows { get; } = maxRows;
    }
}
