using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Hindsight.Writers;

/// <summary>The kind of change a history row records; stored in the <c>operation</c> column (DESIGN.md D5).</summary>
internal enum HistoryOperation : short
{
    Insert = 1,
    Update = 2,
    Delete = 3,
}

/// <summary>
/// A tracked temporal change captured before <c>SaveChanges</c> and completed afterwards.
/// </summary>
internal sealed class PendingHistoryRow
{
    /// <summary>The model metadata shared by rows of this entity type.</summary>
    public required TemporalWritePlan Plan { get; init; }

    /// <summary>
    /// The history operation's state: <c>Added</c>, <c>Modified</c> or <c>Deleted</c>. <c>Modified</c> also
    /// for an owner the change tracker reports <c>Unchanged</c> whose owned reference changed (DESIGN.md D9).
    /// </summary>
    public required EntityState State { get; init; }

    /// <summary>
    /// The tracked entry, kept for <c>Added</c>/<c>Modified</c> so store-generated values can be
    /// re-read once the save has completed. <see langword="null"/> for <c>Deleted</c> — the entry is
    /// detached by then, so its values are captured up front.
    /// </summary>
    public required EntityEntry? Entry { get; init; }

    public IEntityType SourceEntityType => Plan.SourceEntityType;

    /// <summary>
    /// For deletes, start with the full source key and let <see cref="DeletedRowSnapshotReader"/>
    /// fill the stored values before EF deletes the row. Insert values are collected
    /// after the save. Updates only bind the full key and read the saved row in SQL.
    /// </summary>
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// What the Interceptor writer needs for one temporal entity type, resolved once per model and cached as
/// a runtime annotation (<see cref="HindsightAnnotationNames.WritePlan"/>).
/// </summary>
internal sealed class TemporalWritePlan
{
    public required IEntityType SourceEntityType { get; init; }
    public required IEntityType HistoryEntityType { get; init; }

    /// <summary>The <see cref="VersionedColumns.Collect"/> columns that the history table actually has.</summary>
    public required IReadOnlyList<VersionedColumn> Columns { get; init; }

    public required IReadOnlyList<string> KeyColumns { get; init; }

    public required string PeriodStartColumn { get; init; }

    public required string PeriodEndColumn { get; init; }

    /// <summary>
    /// Whether the entity has owned references. Their changes are tracked on entries of their own, so the
    /// owner's entry must be found for them (DESIGN.md D9).
    /// </summary>
    public required bool HasOwnedReferences { get; init; }

    /// <summary>The cached plan, or <see langword="null"/> when the model has no history entity type for it.</summary>
    public static TemporalWritePlan? For(IEntityType entityType)
    {
        if (entityType[HindsightAnnotationNames.HistoryEntityType] is not string historyTypeName
            || entityType.Model.FindEntityType(historyTypeName) is not { } historyType)
        {
            return null;
        }

        return entityType.GetOrAddRuntimeAnnotationValue(
            HindsightAnnotationNames.WritePlan,
            static state => Build(state.EntityType, state.HistoryType),
            (EntityType: entityType, HistoryType: historyType));
    }

    private static TemporalWritePlan Build(IEntityType entityType, IEntityType historyType)
    {
        var keyColumns = new List<string>();
        foreach (var keyProperty in entityType.FindPrimaryKey()!.Properties)
        {
            if (keyProperty.GetColumnName() is { } column && historyType.FindProperty(column) is not null)
            {
                keyColumns.Add(column);
            }
        }

        return new TemporalWritePlan
        {
            SourceEntityType = entityType,
            HistoryEntityType = historyType,
            Columns = VersionedColumns.Collect(entityType)
                .Where(column => historyType.FindProperty(column.Column) is not null)
                .ToList(),
            KeyColumns = keyColumns,
            PeriodStartColumn = (string?)entityType[HindsightAnnotationNames.PeriodStartColumnName]
                ?? TemporalEntityTypeBuilderExtensions.DefaultPeriodStartColumnName,
            PeriodEndColumn = (string?)entityType[HindsightAnnotationNames.PeriodEndColumnName]
                ?? TemporalEntityTypeBuilderExtensions.DefaultPeriodEndColumnName,
            HasOwnedReferences = VersionedColumns.HasOwnedReferences(entityType),
        };
    }
}

/// <summary>
/// Builds the list of <see cref="PendingHistoryRow"/> from a context's change tracker. Pure: reads
/// metadata and tracked values, performs no I/O. A <c>Deleted</c> row's values are only a placeholder
/// at this point — see <see cref="DeletedRowSnapshotReader"/>, which must run before any row this
/// method returns is written to history.
/// </summary>
internal static class HistoryRowPlan
{
    public static IReadOnlyList<PendingHistoryRow> BuildPending(DbContext context)
    {
        // HistorySnapshotGuardInterceptor.Guard runs first on SaveChanges (registered before this
        // writer in HindsightOptionsExtension) and already walked ChangeTracker.Entries() once. With
        // AutoDetectChangesEnabled on — the default — that call already ran the one DetectChanges()
        // pass this SaveChanges needs; nothing mutates a tracked entity's properties between the two
        // calls, so redoing it here would just re-scan the same graph (every tracked entity, not only
        // temporal ones) for the same answer. A benchmark (ChangeTrackerOverheadBenchmarks in
        // benchmarks/Hindsight.Benchmarks) showed this second scan scaling linearly with the number of
        // tracked-but-unrelated entities in the context — real cost, not noise. Suppressing detection
        // here is safe either way: if the caller left AutoDetectChangesEnabled on, Guard's call already
        // did the work; if the caller turned it off themselves, this is a no-op. Always restored in
        // `finally`, never left disabled for the rest of SaveChanges.
        var tracker = context.ChangeTracker;
        var autoDetectChangesEnabled = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            var changes = TemporalChanges.Collect(tracker);
            if (changes.Count == 0)
            {
                return [];
            }

            var rows = new List<PendingHistoryRow>(changes.Count);
            foreach (var (entry, state) in changes)
            {
                if (TemporalWritePlan.For(entry.Metadata) is not { } plan)
                {
                    continue;
                }

                if (plan.KeyColumns.Count == 0)
                {
                    // HistoryEntityTypeConvention.ValidateTemporalEntityType rejects a temporal entity whose
                    // entire primary key is Exclude()-d at model build time, so that specific cause can no
                    // longer reach a SaveChanges. This stays as a defensive fallback rather than an assert:
                    // keyColumns can in principle also end up empty via a PK property with no column mapping,
                    // or one the history type never mirrored for some other reason, and neither of those is
                    // covered by that check. Skip rather than write a history row with no way to address the
                    // previous version.
                    continue;
                }

                var row = new PendingHistoryRow
                {
                    Plan = plan,
                    State = state,
                    Entry = state == EntityState.Deleted ? null : entry,
                };

                if (state == EntityState.Deleted)
                {
                    // The lock query always identifies the original row by its full source key.
                    foreach (var key in entry.Metadata.FindPrimaryKey()!.Properties)
                    {
                        row.Values[key.GetColumnName()!] = entry.OriginalValues[key];
                    }
                }

                rows.Add(row);
            }

            return rows;
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetectChangesEnabled;
        }
    }

    /// <summary>
    /// Reads inserted values and updated keys after the save completes, so
    /// store-generated keys and database defaults land in history.
    /// </summary>
    public static void FillGeneratedValues(IReadOnlyList<PendingHistoryRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.Entry is not { } entry)
            {
                continue;
            }

            if (row.State == EntityState.Modified)
            {
                foreach (var key in entry.Metadata.FindPrimaryKey()!.Properties)
                {
                    row.Values[key.GetColumnName()!] = entry.CurrentValues[key];
                }

                continue;
            }

            foreach (var column in row.Plan.Columns)
            {
                row.Values[column.Column] = ReadCurrentValue(entry, column);
            }
        }
    }

    // A nested column is read off the entry that holds it: the owner's own entry for its complex
    // properties (EF tracks them there), the owned reference's entry for an owned member. A missing owned
    // reference (set to null, or never set) has no entry, and a null optional complex property has no
    // value: both contribute NULL columns — exactly what the main table holds for them.
    private static object? ReadCurrentValue(EntityEntry entry, VersionedColumn column)
    {
        var holder = entry;
        ComplexPropertyEntry? complex = null;
        foreach (var member in column.Path)
        {
            if (member is INavigation navigation)
            {
                holder = holder.Reference(navigation).TargetEntry;
                complex = null;
                if (holder is null)
                {
                    return null;
                }
            }
            else
            {
                var complexProperty = (IComplexProperty)member;
                complex = complex is null ? holder.ComplexProperty(complexProperty) : complex.ComplexProperty(complexProperty);
                if (complex.CurrentValue is null)
                {
                    return null;
                }
            }
        }

        return holder.CurrentValues[(IProperty)column.Property];
    }
}
