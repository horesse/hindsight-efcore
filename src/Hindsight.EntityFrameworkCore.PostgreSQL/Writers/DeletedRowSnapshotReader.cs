using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Hindsight.Writers;

/// <summary>
/// Re-reads the versioned values by primary key and locks the source rows in the save's transaction.
/// An attached stub's original values can be CLR defaults, so every delete needs this read.
/// The lock holds until commit or rollback and the snapshot always precedes EF's DELETE.
/// </summary>
internal static class DeletedRowSnapshotReader
{
    private static readonly ConditionalWeakTable<TemporalWritePlan, ConditionalWeakTable<ISqlGenerationHelper, SelectTemplate>> _templates = new();

    public static void Read(DbContext context, IReadOnlyList<PendingHistoryRow> rows)
    {
        var (first, deleted) = DeletedRows(rows);
        if (first is null)
        {
            return;
        }

        var (connection, transaction, sqlHelper) = Resolve(context);
        using var parameterFactory = connection.CreateCommand();
        if (deleted is null)
        {
            parameterFactory.Transaction = transaction;
            var template = PrepareSingle(parameterFactory, sqlHelper, first);
            using var singleReader = parameterFactory.ExecuteReader();
            ApplyRow(singleReader, singleReader.Read(), first, 0, template);
            CheckResultEnd(singleReader.Read());
            return;
        }

        using var batch = connection.CreateBatch();
        batch.Transaction = transaction;

        var selections = AppendCommands(batch, parameterFactory, sqlHelper, deleted);
        using var reader = batch.ExecuteReader();
        foreach (var selection in selections)
        {
            for (var index = selection.Start; index < selection.End; index++)
            {
                ApplyRow(reader, reader.Read(), deleted[index], index, selection.Template);
            }

            CheckResultEnd(reader.Read());
            reader.NextResult();
        }
    }

    public static async Task ReadAsync(
        DbContext context, IReadOnlyList<PendingHistoryRow> rows, CancellationToken cancellationToken)
    {
        var (first, deleted) = DeletedRows(rows);
        if (first is null)
        {
            return;
        }

        var (connection, transaction, sqlHelper) = Resolve(context);
        await using var parameterFactory = connection.CreateCommand();
        if (deleted is null)
        {
            parameterFactory.Transaction = transaction;
            var template = PrepareSingle(parameterFactory, sqlHelper, first);
            await using var singleReader = await parameterFactory.ExecuteReaderAsync(cancellationToken);
            var found = await singleReader.ReadAsync(cancellationToken);
            ApplyRow(singleReader, found, first, 0, template);
            CheckResultEnd(await singleReader.ReadAsync(cancellationToken));
            return;
        }

        await using var batch = connection.CreateBatch();
        batch.Transaction = transaction;

        var selections = AppendCommands(batch, parameterFactory, sqlHelper, deleted);
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        foreach (var selection in selections)
        {
            for (var index = selection.Start; index < selection.End; index++)
            {
                var found = await reader.ReadAsync(cancellationToken);
                ApplyRow(reader, found, deleted[index], index, selection.Template);
            }

            CheckResultEnd(await reader.ReadAsync(cancellationToken));
            await reader.NextResultAsync(cancellationToken);
        }
    }

    private static (PendingHistoryRow? First, List<PendingHistoryRow>? Multiple) DeletedRows(IReadOnlyList<PendingHistoryRow> rows)
    {
        PendingHistoryRow? first = null;
        List<PendingHistoryRow>? deleted = null;
        foreach (var row in rows)
        {
            if (row.State != EntityState.Deleted)
            {
                continue;
            }

            if (first is null)
            {
                first = row;
            }
            else
            {
                (deleted ??= [first]).Add(row);
            }
        }

        return (first, deleted);
    }

    private static (DbConnection Connection, DbTransaction? Transaction, ISqlGenerationHelper SqlHelper) Resolve(DbContext context)
        => (context.Database.GetDbConnection(),
            context.Database.CurrentTransaction?.GetDbTransaction(),
            context.GetService<ISqlGenerationHelper>());

    private static SelectTemplate TemplateFor(TemporalWritePlan plan, ISqlGenerationHelper sqlHelper)
        => _templates.GetOrCreateValue(plan).GetOrAdd(sqlHelper, static (helper, key) => BuildTemplate(key, helper), plan);

    private static SelectTemplate PrepareSingle(DbCommand command, ISqlGenerationHelper sqlHelper, PendingHistoryRow row)
    {
        var template = TemplateFor(row.Plan, sqlHelper);
        command.CommandText = template.SingleSql;
        template.Input.BindSingle(command, row);
        return template;
    }

    private static List<Selection> AppendCommands(
        DbBatch batch, DbCommand parameterFactory, ISqlGenerationHelper sqlHelper, List<PendingHistoryRow> rows)
    {
        var selections = new List<Selection>();
        var start = 0;
        while (start < rows.Count)
        {
            var plan = rows[start].Plan;
            var template = TemplateFor(plan, sqlHelper);
            var limit = Math.Min(start + template.Input.RowsPerStatement(), rows.Count);
            var end = start + 1;
            while (end < limit && rows[end].Plan == plan)
            {
                end++;
            }

            var command = batch.CreateBatchCommand();
            var values = template.Input.BindBatch(command, parameterFactory, rows, start, end);
            command.CommandText = template.SqlBeforeInput + values + template.SqlAfterInput;
            batch.BatchCommands.Add(command);
            selections.Add(new Selection(start, end, template));
            start = end;
        }

        return selections;
    }

    private static void ApplyRow(DbDataReader reader, bool found, PendingHistoryRow row, int ordinal, SelectTemplate template)
    {
        // The ordinal comes from the input key, so a missing row cannot shift the remaining snapshots.
        if (!found || reader.GetInt32(0) != ordinal)
        {
            throw RowNotFound(row);
        }

        for (var i = 0; i < template.SelectColumns.Count; i++)
        {
            var column = template.SelectColumns[i];
            var raw = reader.IsDBNull(i + 1) ? null : reader.GetValue(i + 1);
            row.Values[column.Name] = column.Mapping.Converter is { } converter ? converter.ConvertFromProvider(raw) : raw;
        }
    }

    private static void CheckResultEnd(bool hasExtraRow)
    {
        if (hasExtraRow)
        {
            throw new InvalidOperationException("Hindsight found more than one source row for a temporal entity key before deletion.");
        }
    }

    private static InvalidOperationException RowNotFound(PendingHistoryRow row)
    {
        var table = row.SourceEntityType.GetTableName();
        return new InvalidOperationException(
            $"Hindsight could not record a delete tombstone for '{row.SourceEntityType.DisplayName()}': "
            + $"no matching row was found in '{table}' when it re-read the row's current values just "
            + "before deleting it. Either another transaction deleted the same row concurrently, or "
            + "the entity was removed without ever being loaded (e.g. Remove(new T { Id = id })) and "
            + "its key does not match any existing row — EF Core's own DELETE would fail the same way. "
            + "Load the entity first (e.g. FindAsync) before removing it.");
    }

    private static SelectTemplate BuildTemplate(TemporalWritePlan plan, ISqlGenerationHelper sqlHelper)
    {
        var entityType = plan.SourceEntityType;
        var table = sqlHelper.DelimitIdentifier(entityType.GetTableName()!, entityType.GetSchema());
        // Includes table-split and complex columns through the same write plan the history writer uses.
        var selectColumns = plan.Columns.Select(versioned =>
            new TemporalValues.Column(versioned.Column, ((IProperty)versioned.Property).GetRelationalTypeMapping())).ToList();
        var columnList = string.Join(", ", selectColumns.Select(column => "s." + sqlHelper.DelimitIdentifier(column.Name)));
        var keys = entityType.FindPrimaryKey()!.Properties.Select(property =>
            new TemporalValues.Column(property.GetColumnName()!, property.GetRelationalTypeMapping())).ToList();
        var predicates = string.Join(" AND ", keys.Select((key, index) =>
            $"s.{sqlHelper.DelimitIdentifier(key.Name)} = i.{TemporalValues.ColumnName(index)}"));
        var input = new TemporalValues(keys);
        var prefix = $"SELECT i.row_index, {columnList} FROM {table} AS s JOIN (";
        var suffix = $") AS i({input.ColumnNames}) ON {predicates} ORDER BY i.row_index FOR UPDATE OF s";
        return new SelectTemplate(prefix, suffix, prefix + input.SingleRowSql + suffix, selectColumns, input);
    }

    private readonly record struct Selection(int Start, int End, SelectTemplate Template);

    private sealed record SelectTemplate(
        string SqlBeforeInput, string SqlAfterInput, string SingleSql, List<TemporalValues.Column> SelectColumns, TemporalValues Input);
}
