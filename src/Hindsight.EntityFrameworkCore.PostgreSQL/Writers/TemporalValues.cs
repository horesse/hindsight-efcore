using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage;

namespace Hindsight.Writers;

/// <summary>Builds a typed, parameterised VALUES relation of pending rows, with a row ordinal.</summary>
internal sealed class TemporalValues(IReadOnlyList<TemporalValues.Column> columns)
{
    public const int RowsPerBatch = 512;

    private readonly string[] _singleRowParameters = [.. Enumerable.Range(0, columns.Count).Select(ParameterName)];

    public string ColumnNames { get; } = "row_index, " + string.Join(", ", Enumerable.Range(0, columns.Count).Select(ColumnName));

    public string SingleRowSql => "VALUES (0, " + string.Join(", ", _singleRowParameters) + ")";

    public int RowsPerStatement(int fixedParameters = 0)
        => Math.Min(RowsPerBatch, (ushort.MaxValue - fixedParameters) / columns.Count);

    public static string ColumnName(int index) => "v" + index.ToString(CultureInfo.InvariantCulture);

    private static string ParameterName(int index) => "@p" + index.ToString(CultureInfo.InvariantCulture);

    public void BindSingle(DbCommand command, PendingHistoryRow row)
    {
        for (var index = 0; index < columns.Count; index++)
        {
            var column = columns[index];
            command.Parameters.Add(column.Mapping.CreateParameter(
                command, _singleRowParameters[index], row.Values.GetValueOrDefault(column.Name)));
        }
    }

    public string BindBatch(
        DbBatchCommand command, DbCommand parameterFactory, IReadOnlyList<PendingHistoryRow> rows, int start, int end)
    {
        var sql = new StringBuilder("VALUES ");
        var parameterIndex = 0;
        for (var index = start; index < end; index++)
        {
            if (index != start)
            {
                sql.Append(", ");
            }

            sql.Append(CultureInfo.InvariantCulture, $"({index}");
            foreach (var column in columns)
            {
                var name = ParameterName(parameterIndex++);
                command.Parameters.Add(column.Mapping.CreateParameter(
                    parameterFactory, name, rows[index].Values.GetValueOrDefault(column.Name)));
                sql.Append(", ").Append(name);
            }

            sql.Append(')');
        }

        return sql.ToString();
    }

    public readonly record struct Column(string Name, RelationalTypeMapping Mapping);
}
