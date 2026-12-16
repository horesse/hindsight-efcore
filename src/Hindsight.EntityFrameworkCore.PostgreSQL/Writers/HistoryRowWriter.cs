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
        templates.Input.BindSingle(command, row);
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
            var values = templates.Input.BindBatch(command, parameterFactory, rows, index, next);
            command.CommandText = templates.SqlBeforeInput + values + statement.SqlAfterInput;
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

        var maxRows = input.RowsPerStatement(contextBindings.Length + 2);
        var updateMaxRows = plan.KeyColumns.Count == plan.SourceEntityType.FindPrimaryKey()!.Properties.Count ? maxRows : 1;
        var keyMatch = string.Join(" AND ", plan.KeyColumns.Select(key =>
            $"h.{sqlHelper.DelimitIdentifier(key)} = i.{TemporalValues.ColumnName(columns.FindIndex(column => column.Name == key))}"));
        var close = $"""
            , closed AS (
                UPDATE {table} AS h SET {validTo} = GREATEST(@ts, h.{validFrom} + INTERVAL '1 microsecond')
                FROM input AS i WHERE {keyMatch} AND h.{validTo} = {Infinity}
                RETURNING i.row_index, h.{validTo} AS closed_at
            )
            """;
        // The scalar lookup also keeps the cardinality error if a chain has multiple open rows.
        // Tombstones reuse the same clamped instant for both sides of their empty interval.
        const string start = "COALESCE((SELECT closed_at FROM closed WHERE closed.row_index = i.row_index), @ts)";
        var add = $" {insertInto} SELECT {insertValues}, @ts, {Infinity}, @op FROM input AS i ORDER BY i.row_index";
        var update = close + $" {insertInto} SELECT {insertValues}, {start}, {Infinity}, @op FROM input AS i ORDER BY i.row_index";
        var delete = close + $"""
            , version_starts AS MATERIALIZED (SELECT i.*, {start} AS starts_at FROM input AS i)
            {insertInto} SELECT {insertValues}, i.starts_at, i.starts_at, @op FROM version_starts AS i ORDER BY i.row_index
            """;

        var prefix = $"WITH input({input.ColumnNames}) AS (";
        var singlePrefix = prefix + input.SingleRowSql;
        return new HistoryTemplates(input, contextBindings, prefix,
            new Statement(add, singlePrefix, HistoryOperation.Insert, maxRows),
            new Statement(update, singlePrefix, HistoryOperation.Update, updateMaxRows),
            new Statement(delete, singlePrefix, HistoryOperation.Delete, updateMaxRows));
    }

    private sealed record HistoryTemplates(
        TemporalValues Input, (string Name, RelationalTypeMapping Mapping)[] ContextBindings, string SqlBeforeInput,
        Statement Insert, Statement Update, Statement Delete)
    {
        public Statement For(EntityState state) => state switch
        {
            EntityState.Added => Insert,
            EntityState.Modified => Update,
            EntityState.Deleted => Delete,
            _ => throw new UnreachableException(),
        };
    }

    private sealed class Statement(string sqlAfterInput, string singlePrefix, HistoryOperation operation, int maxRows)
    {
        public string SqlAfterInput { get; } = ")" + sqlAfterInput;
        public string SingleSql { get; } = singlePrefix + ")" + sqlAfterInput;
        public short Operation { get; } = (short)operation;
        public int MaxRows { get; } = maxRows;
    }
}
