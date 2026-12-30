# Design decisions

Living document. Each entry: decision, why, what would make us revisit it. When a spike confirms or
refutes something, edit the entry — don't append a correction below it.

## Terminology

- **System time** — when the row physically existed in the database. This is what Hindsight tracks.
- **Application (valid) time** — when the fact was true in the real world ("this tariff applies from March 1").
  PostgreSQL 19 supports it natively (`FOR PORTION OF`, `WITHOUT OVERLAPS`). Not in scope; the API
  leaves room to add it without breaking changes.

## D1. Two tables, not one table with a "current" flag

Main table stays untouched: existing queries, indexes and FKs don't change. History is a separate
table with the same columns plus period and context columns.

## D2. History table is a property-bag entity type in the model

`SharedTypeEntity<Dictionary<string, object>>("policies_history")`, built by a model-finalizing
convention from the `Hindsight:*` annotations. It is a real entity type, so `IMigrationsModelDiffer`
sees it and migrations come for free.

Why not a "shadow entity type": no such concept in EF Core — anything the differ doesn't see needs
custom `MigrationOperation`s wired into internals that break on minor releases.
Why not a shared-type entity type with the same CLR type: EF Core forbids a CLR type being both a
shared and a non-shared entity type.

**Type fidelity — resolved by spike, 2026-09-10.** A property-bag column declared only by CLR type
(`IndexerProperty(source.ClrType, name)`) loses the source's store type: `enum HasConversion<string>()`
→ `integer`, `jsonb` → `text`, `numeric(18,4)` → `numeric`, `varchar(8)` → `text`. Arrays (`text[]`)
survive because Npgsql infers them from the CLR type. The convention therefore **mirrors** each
source property's facets onto the history property, using only public APIs:
`GetColumnType()`, `GetValueConverter()` / `GetProviderClrType()`, `GetMaxLength()`, `IsUnicode()`,
`GetPrecision()` / `GetScale()`, and `GetValueComparer()`: a converted collection or mutable value
otherwise gets EF Core's reference comparer on the history side, which logs warning 10620 at model build
and compares history values by reference. The convention creates primitive collections with
`IConventionTypeBaseBuilder.PrimitiveCollection` and passes the source's element CLR type. EF Core
needs the element metadata to translate a global query filter such as `p.PartnerIds.Contains(id)`.
With mirroring the EF model and the PostgreSQL catalog match the main
table exactly for every case above, including a custom `ValueConverter`. These getters only return the
configured values once the source entity is fully configured, so the convention must run at/after
model finalization. Covered by `PropertyBagTypeFidelitySpike` in `Hindsight.IntegrationTests`.

Revisit if: a column kind still diverges after mirroring (ranges, composite/enum PG types,
`[Column(TypeName)]` on an owned type).

## D3. Two history writers, same contract

- `Interceptor`: a `SaveChangesInterceptor`. In `SavingChanges` it snapshots the tracked temporal
  entities (state + versioned column values + which non-excluded properties changed) and, if the
  caller has no transaction open, starts one so the data change and the history rows commit together
  (D3) — unless an ambient `System.Transactions.TransactionScope` is present, in which case starting a
  second, EF-managed transaction is exactly what EF Core refuses; `HistoryWriterTransaction` detects
  `System.Transactions.Transaction.Current` (public API) and opens the connection explicitly instead,
  so Npgsql enlists it in the ambient transaction and every command from here on — the data write, the
  history `INSERT`, the trigger writer's `set_config` push — rides that enlistment with no separate
  `DbTransaction`; commit/rollback is then the ambient scope's job (`docs/writing/transactions.md` →
  Ambient TransactionScope). In `SavedChanges` — after the batch, so store-generated keys are known — it binds inserted
  values and the full primary keys of updates. The update statement joins the source table on those
  keys so a partial attach or stale tracked value cannot leak into a version. History is written
  on the same connection and transaction
  via parameterised SQL (`ISqlGenerationHelper` for identifiers, each history column's
  `RelationalTypeMapping` for values). It commits only the transaction it started itself. History
  inserts read from a `VALUES` relation. Consecutive rows of the same entity type and operation share
  one statement, bounded by the 512-row batch size and PostgreSQL's bind-parameter limit. Closing a
  chain identified by a partially excluded composite key stays sequential because several source keys
  can share that chain. Both the history write and the delete snapshot cache their SQL shapes and
  bindings by model plan and SQL generation helper. A single row uses a prebuilt statement on one
  command, and each save binds its own values. Cross-hook state is keyed by the `DbContext` instance.
  An EF command tagged `CommandSource.SaveChanges` marks the save as active. A later interceptor
  can suppress a save with any result count, so completion without a save command discards the
  pending snapshots. This check never parses SQL or captures bulk operations (D4). Both writers
  release their own transactions on cancellation and failure without reusing a cancelled token.
  Timestamp from `TimeProvider`
  (`CoreOptionsExtension.ApplicationServiceProvider` → `TimeProvider` ?? `TimeProvider.System`), one
  per `SaveChanges`. Before deleting, a batched `SELECT ... FOR UPDATE` reads and locks source rows by
  their full primary key. An input ordinal ties each snapshot to its pending row and identifies a
  missing row before EF sends the delete. For each `Modified`/`Deleted` group, a data-modifying CTE
  closes the open versions with `GREATEST(@ts, valid_from + interval '1 microsecond')` and returns
  the boundary for each input ordinal. The outer `INSERT` joins grouped boundaries by ordinal, avoiding a scan per input. Multiple
  closures for one input yield a null start and fail the mandatory period constraint. It uses the boundary for the corresponding
  version (falling back to `@ts` when there was no open version), the same clamp the trigger applies.
  Guaranteed as a result: a version chain is always
  contiguous with strictly positive intervals and exactly one open version, whatever `@ts` a
  `SaveChanges` captured — including a transaction that captured `@ts` and then waited on the row
  lock while another one committed a newer version, and a clock that steps backwards between saves.
  Not guaranteed: that `valid_from` equals the captured `@ts` — when the clamp fires, the new version
  starts 1µs after the previous one, later than the instant the (behind) clock reported. Two app
  instances with skewed clocks therefore never overlap, but the version the slower clock writes is
  dated by the faster one; cross-instance ordering is only as good as the clocks. `ExecuteUpdate`/raw
  SQL bypass it. This is the current default writer. D20 plans the change to `Trigger`.
- `Trigger` (implemented 2026-09-11): `CREATE OR REPLACE FUNCTION <history_table>_write()` +
  `CREATE OR REPLACE TRIGGER <history_table>_trg AFTER INSERT OR UPDATE OR DELETE` on the main table,
  emitted into the migration from the same annotations by a decorator over the provider's
  `IMigrationsSqlGenerator` (D13). Timestamp `now()`; the previous version is closed with
  `GREATEST(now(), valid_from + interval '1 microsecond')` and that value is captured
  (`RETURNING … INTO`) so the next version starts exactly where it ended — contiguous even when two
  transactions race. An `UPDATE` whose versioned columns are `NOT DISTINCT FROM` the old row writes
  nothing (matches "only excluded → no row", and additionally skips no-op value writes — a deliberate,
  documented difference from Interceptor mode). Orphaned history columns (D6) are not written by the
  trigger: there is no `NEW`/`OLD` column for them. Needs only table ownership — no superuser, no
  extension.

Change context (changed by, changed-by name, correlation id, reason, extra) is supplied by the application
through an `IChangeContextProvider`, registered with `UseHindsight(h => h.WithChangeContext<T>())`.

- `Interceptor`: the provider is called **once per `SaveChanges`**, in `SavingChanges` alongside the
  timestamp, and its `ChangeContext` is captured into the cross-hook state (never a field). In
  `SavedChanges` the values go straight into the `INSERT` of each new history version — the "close
  previous version" `UPDATE` does not touch them, so an old row keeps the context it was written with.
  No provider registered → the columns are `NULL` and `SaveChanges` still succeeds; a provider
  exception propagates and the transaction rolls back. `DbContext.WithReason(string)` opens an
  `AsyncLocal` scope whose reason overrides `ChangeContext.Reason` for the enclosed `SaveChanges`
  calls. `ChangeContext.Extra` is a caller-serialised JSON string written through the `extra` column's
  `jsonb` type mapping — the package takes no serialisation dependency.
- `Trigger`: the same `ChangeContext` is captured once per `SaveChanges` that writes a temporal
  entity and pushed with `set_config('hindsight.<key>', value, true)` (transaction-local); the trigger
  reads it with `current_setting(..., true)`. This is done from an **`ISaveChangesInterceptor`**, not
  an `IDbTransactionInterceptor` as first sketched — the spike (2026-09-11) found that EF Core's
  default `AutoTransactionBehavior.WhenNeeded` runs a single-statement `SaveChanges` with no
  transaction at all, and a transaction-local setting is a no-op outside a transaction. So the
  interceptor also opens a transaction when the caller has none (mirroring the Interceptor writer) and
  commits it with the data, the trigger's rows and the pushed context together. One extra round-trip
  per `SaveChanges`; measured in the benchmarks. `ExecuteUpdate`/`ExecuteDelete` and raw SQL do not
  pass through it, so the trigger records their history with `NULL` context columns.
  **Under a retrying execution strategy (`EnableRetryOnFailure()`, on by default in Aspire) — changed
  2026-09-26.** A transaction opened in `SavingChanges` sits outside the strategy and would not survive a
  retry, so it used to be refused with a Hindsight message. With no caller transaction (and
  `AutoTransactionBehavior` not `Never`, under which EF Core bypasses the strategy) the interceptor now
  opens none: it sets `AutoTransactionBehavior.Always` for that one `SaveChanges` (restored in the
  terminal hook), so EF Core opens its own transaction *inside* the strategy on every attempt, and the
  same class, also an `IDbTransactionInterceptor`, pushes the captured context from `TransactionStarted`
  into each of them. A retried attempt gets a fresh transaction and a fresh push, so its history rows
  carry the context — covered by `RetryingExecutionStrategyTests` (a transient failure injected into
  the first attempt). The Interceptor writer still refuses: its history rows are written in
  `SavedChanges`, outside the strategy, so a retry cannot re-run them; wrapping the save in
  `CreateExecutionStrategy().Execute(...)` with the caller's own transaction stays the fix there.

`GetChangeContext` is synchronous: it runs inside both `SaveChanges` and `SaveChangesAsync`, and
blocking on an async source there would be sync-over-async. The provider type is resolved per
`SaveChanges` from `CoreOptionsExtension.ApplicationServiceProvider` (as `TimeProvider` is), falling
back to a parameterless constructor; no EF-internal service provider, no reflection on the per-row path.
This resolution is identical for both writers and lives once, in `ChangeContextProviderResolver`.

**`AddDbContextPool<T>()` / `AddDbContextFactory<T>()` and a `Scoped` provider — investigated
2026-09-12.** Confirmed empirically against EF Core 10.0.12: for these registration styles (pooled or
not), every context instance shares one `DbContextOptions` built once, so `ApplicationServiceProvider`
is whichever provider was active at that moment — normally the app's root container, never a request's
scope, unlike plain `AddDbContext<T>()`. Resolving a `Scoped` `IChangeContextProvider` from it either
throws (`ServiceProviderOptions.ValidateScopes` on — ASP.NET Core's Development default) or silently
returns a captive singleton carrying the first request's captured state forever (`ValidateScopes` off —
the common Production default). No registration pattern for the provider avoids this: the fixed point
is the captured `ApplicationServiceProvider` itself, not the provider's lifetime. Not detectable at
runtime either — `IServiceProvider.GetService` gives no public signal distinguishing a captive
singleton from a legitimately-already-constructed scoped instance, and `HindsightOptionsExtension.Validate`
runs before a service provider necessarily exists to inspect. Fixed the loud half only: the
`InvalidOperationException` from that resolution call is now wrapped with a Hindsight-specific message
naming the provider and the fix, instead of forwarding ASP.NET Core's generic one. The silent half is
a hard constraint, documented instead — see `docs/writing/change-context.md` → Pooled and
factory-created contexts for the safe pattern (a singleton provider reading per-request ambient state,
e.g. `IHttpContextAccessor`, fresh inside `GetChangeContext`).

The original design argument "a trigger can't know the user" is false — that's exactly what
`set_config` is for. Both writers implemented 2026-09-11. Trigger is the recommended mode; Interceptor
stays as a reference implementation and for environments where trigger creation is forbidden by policy.

**`HindsightOptionsExtension.Validate`'s provider check.** `UseHindsight()` must reject every provider but
Npgsql (README → Limitations: PostgreSQL only), without naming Npgsql's own `.Internal` options extension type
(golden rule 1). It instead finds the registered `IsDatabaseProvider` extension and reads the assembly its
concrete type was declared in — public `System.Reflection` metadata, nothing more than asking "which
package produced this object" — and compares that against `"Npgsql.EntityFrameworkCore.PostgreSQL"`. That
string is the same one `DbContext.Database.ProviderName` reports once a context built with `UseNpgsql(...)`
exists, verified against `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3; `Validate` runs earlier than that,
before a service provider exists to ask, hence reading the equivalent value straight off the extension's
declaring assembly instead. Revisit if Npgsql ever changes how its provider extension reports its owning
assembly (the `efcore-preview` canary covers this).

## D4. Bulk operations are not intercepted

`ExecuteUpdate`/`ExecuteDelete` are caught by the Trigger writer for free (verified 2026-09-11 —
`TriggerHistoryWriterTests`): the trigger fires on the resulting rows and writes history, with `NULL`
change-context columns since those paths do not go through `SaveChanges`. In Interceptor mode they
bypass history; this is documented, not worked around.

**Analyzer diagnostic — shipped 2026-09-17.** `HDST001` (`src/Hindsight.Analyzers`, bundled into the
main package's `analyzers/dotnet/cs`, not a separate NuGet package) flags an `ExecuteUpdate` /
`ExecuteUpdateAsync` / `ExecuteDelete` / `ExecuteDeleteAsync` call against an entity type the same
compilation configures with `IsTemporal()`.

**The precision question this needed resolving first: can the analyzer also tell which `HistoryWriter`
applies, so it only fires when that actually matters?** Three designs were on the table:

- (a) Prove both facts — `IsTemporal()` *and* the effective `HistoryWriter` — by walking the same
  `DbContext`-derived class's method bodies (`OnModelCreating` for the former, `OnConfiguring` for the
  latter). Rejected: `UseHindsight(...)` is at least as often called from `AddDbContext<T>(...)` in a
  completely different project — an ASP.NET host's `Program.cs` configuring a `DbContext` whose
  entities and repositories live in a separate class library — as from `OnConfiguring` on the context
  itself. A Roslyn analyzer sees one compilation at a time, so in that (common, not edge-case) shape the
  configuration call is invisible to it no matter how the same-class check is written. Solving that
  would need cross-project analysis, which is out of scope (golden rule 7).
- (b) Fire whenever `T` is provably `IsTemporal()`-configured **anywhere in the same compilation**,
  independent of writer mode, at `Info` severity, with the message explicitly saying "if you're using
  `HistoryWriter.Trigger`, this is fine". **Chosen.**
- A compilation-wide heuristic — suppress if `UseHistoryWriter(HistoryWriter.Trigger)` appears anywhere
  in the same compilation — was considered and rejected before implementation: it only helps the
  single-project shape (like this repo's own samples), and silently stops working the moment the
  configuration call moves to another project, which is exactly the layered shape (a) already ruled
  out. A heuristic that degrades exactly where it matters most is a false sense of precision, which is
  worse than an honest "go check" (rule 2, applied to diagnostic quality rather than query results).

(b) means the analyzer cannot avoid firing for a codebase that only ever uses
`HistoryWriter.Trigger` — under Trigger mode the flagged call is completely safe. `Info` severity (not
`Warning`) is the direct consequence: this is a "you probably want to check this" nudge that must never
be read as a claim that history is actually being lost, in either direction (a firing is not a
guarantee of loss; silence is not a guarantee of safety, since a `DbContext` configured in another
project is equally invisible to the "is `T` temporal at all" half of the check). `docs/writing/
interceptor.md` documents what triggers it and how to suppress a call site verified to use
`HistoryWriter.Trigger`. Covered by `Hindsight.Analyzers.Tests`
(`Microsoft.CodeAnalysis.CSharp.Analyzer.Testing`, `DefaultVerifier` — the xunit-specific testing
packages are deprecated upstream): fires on `DbSet<T>` and `context.Set<T>()`, on a composed query, and
even when `HistoryWriter.Trigger` is configured (documenting the trade-off above as a passing test, not
just prose); does not fire on a non-temporal entity or on an unrelated method that merely shares one of
the four names on some other type.

## D5. History columns

| column | type | note |
|---|---|---|
| `history_id` | `bigint generated always as identity` | surrogate PK |
| *(entity columns)* | as in the main table | minus excluded properties |
| `valid_from` | `timestamptz not null` | |
| `valid_to` | `timestamptz not null` | `'infinity'` for the current version — cheaper in indexes than `null`, compares correctly |
| `operation` | `smallint` | 1 insert, 2 update, 3 delete |
| `changed_by` | `text null` | |
| `changed_by_name` | `text null` | |
| `correlation_id` | `text null` | |
| `reason` | `text null` | |
| `extra` | `jsonb null` | |
| `db_session_user` | `text not null default session_user` | **opt-in only** (`IsTemporal(t => t.WithDbSessionUser())`); absent unless the entity opts in — see D16 |

The public API names the change-context members after these columns, on both sides:
`ChangeContext.ChangedBy` / `ChangedByName` go in, `Version<TEntity>.ChangedBy` / `ChangedByName` come
out. Through 1.3 the input side was `UserId` / `UserName`, so a user had to learn a mapping between
what they wrote and what they read back; 1.4 renamed the input to match (the value is not always a
user either — a service or a job is just as valid). The columns and the trigger's session settings
(`hindsight.changed_by*`) kept their names: they were already right, and renaming them would have
forced a history-table migration on every existing database (golden rule 3).

The old names were removed in a minor release, without an `[Obsolete]` period — a deliberate exception
to semantic versioning, decided by the maintainer. What made it acceptable: the members are set in one
place (the application's `IChangeContextProvider`), the break is a compile error that points at that
line, the fix is a rename with no behavior change, and there is no database step. Package validation
records the four removed accessors in `CompatibilitySuppressions.xml` against the 1.3.0 baseline; the
file goes when the baseline moves past 1.4.0. The upgrade guide lists it as the one code change 1.4 needs.

Indexes: `(pk columns, valid_from desc)` and GiST on `tstzrange(valid_from, valid_to)` (D14).
No FKs from history to the main table (parent may be deleted). All `not null` / unique / check
constraints of the original are dropped in history — a unique index on a history table is a reliable
way to break production on the second edit.

These column names, plus the entity's own configured period-start/period-end names, are reserved: a
source property whose column collides with one throws `InvalidOperationException` at model-build time
(`HistoryEntityTypeConvention.ValidateReservedColumnNames`). Without the check, `historyBuilder
.Property(fixedType, sameName)` in `AddContextColumns`/`AddPeriodColumns`/`AddSurrogateKey` silently
reconfigures the property `MirrorEntityColumns` already added under that name to the fixed CLR type,
so the collision is invisible at build time and only shows up later — as a duplicate-column or
identity-insert error from PostgreSQL in Interceptor mode, or as the entity's own value for that
column being silently dropped forever with no error at all in Trigger mode, since the migrations
generator excludes every fixed-name column from the trigger's versioned column list by name.

PostgreSQL truncates any identifier over 63 bytes (`NAMEDATALEN - 1`, UTF-8 bytes not characters)
silently, with no error — two identifiers that differ only after that point collide on the same
physical object. Hindsight generates several from the main table name: the history table itself
(`<table>_history`), the trigger function and trigger (`<history_table>_write`/`_trg`, Trigger mode
only), and two indexes (`ix_<history_table>_version`, `ix_<history_table>_period`, D14, both modes).
The tightest of these is the version index — `ix_` (3 bytes) + history table + `_version` (8 bytes),
on top of the history table's own `_history` (8 bytes), is 19 bytes of fixed overhead — so a main
table name of 44 ASCII bytes is the longest that keeps every generated identifier at or under 63
bytes; 45 already puts the version index one byte over. `HistoryEntityTypeConvention
.ValidateIdentifierLengths` computes every one of these identifiers for the entity's actual resolved
history table name (a `UseHistoryTable(...)` override if there is one, not just the default
derivation) and throws `InvalidOperationException` naming the offending identifier, its byte length,
and the fix, at the same model-build point as the other checks in this section. Checked
unconditionally rather than gated on `HistoryWriter.Trigger`, since a caller can switch writer modes
later with `UseHistoryWriter(...)` without rebuilding the model. Confirmed against real PostgreSQL
while investigating this bug: `CREATE TABLE`/`CREATE INDEX` on a collided name fails loudly ("relation
... already exists") the first time the migration is applied, but `CREATE OR REPLACE FUNCTION` does
not — it silently replaces the losing entity's trigger function body with the winning one's, and the
losing entity's own trigger (unaffected, since triggers are scoped per table, not global) goes on
calling the wrong function on every future write, corrupting that entity's history with no error
anywhere. `dotnet ef migrations add` itself catches none of this — EF Core has no concept of
PostgreSQL's identifier limit — so the collision would otherwise first surface as either of the above,
against a real database, arbitrarily long after the entities were defined.

Intervals are half-open `[valid_from, valid_to)`, everything is `timestamptz` in UTC.

**Row per operation.** Insert closes nothing and writes one open row ending at infinity.
Both writers look up the latest closed period by key in descending start order (D5 version index).
A reused key starts at the later of the captured time and that period's end. This preserves gaps
and prevents overlap when a deletion was advanced by the microsecond clamp in D3.
`update` closes the open row (`valid_to = @ts`) and writes a new open row. `delete` closes the open
row and writes a **tombstone**: `operation = 3`, `valid_from = valid_to = @ts` — an empty interval.
It never satisfies an `AsOf` predicate (`valid_from <= t AND valid_to > t`), so a deleted entity has
zero open versions, but the row still records *when* the delete happened and (once the change-context
provider ships) *who* did it, which a bare "close the last version" would lose and which the Trigger
writer's `AFTER DELETE` would record anyway. `AllVersions()` also excludes it (`operation <> 3`): it
carries the pre-delete column values but an empty interval, so it is a delete marker, not a state
version (D12). `History<T>()` is the one reader that returns it — that is where the *when* / *who* of
a delete is meant to be read (D12).

## D6. Schema evolution

- Column added to the entity → convention adds it to history → differ emits `AddColumn` for both.
- Column removed → **history keeps it, as a nullable orphaned column — resolved by spike, 2026-09-10.**
  The differ itself cannot be intercepted on public API (the only seam is a custom
  `IMigrationsModelDiffer`, whose interface's implementation namespace is
  `Microsoft.EntityFrameworkCore.Migrations.Internal` — golden rule 1). So the column is never allowed
  to disappear from the model in the first place. On every model build `HistoryEntityTypeConvention`
  resolves `IMigrationsAssembly.ModelSnapshot` (public API) and, for every property on the *previous*
  snapshot's history entity type that has no live source property behind it now, re-adds it to the
  current history entity type as a nullable shadow property tagged `Hindsight:Orphaned`, copying its
  store type / value converter / precision / scale / length straight from the snapshot property. The
  differ then sees no change (the column is still there and D5 already made it nullable), so it emits
  no `DropColumn` / `DropTable` / narrowing `AlterColumn` on a history table. Orphans accumulate
  across successive removals (each snapshot carries the previous ones); a re-run with no model change
  scaffolds an empty migration. Removing a **primary-key** property from a temporal entity throws
  `InvalidOperationException` — the history version index and the writer's close-previous-version step
  depend on the key columns. Building the snapshot model re-runs the finalizing conventions, so a
  thread-static guard stops the re-entrant pass from resolving the snapshot again. Nothing is
  intercepted, no differ subclass, no new public surface. Covered by `OrphanedHistoryColumnTests`
  (unit, incl. an `IMigrationsModelDiffer` assertion) and `HistoryColumnRetentionTests` (applies the
  generated DDL to real PostgreSQL and inspects `information_schema`).
- Column renamed → new column in history, old one stays as a nullable orphan (same mechanism). No
  rename magic.
- **Column's store type, precision/scale, max length or value converter changed while its column name
  stayed the same → rejected, added after a spike, 2026-09-16.** `MirrorEntityColumns` re-declares a
  live column under its existing name on every build, so from the differ's point of view a column whose
  facets changed looks identical to an untouched one — same identity, same name — and the differ emits a
  genuine `AlterColumnOperation` against the history table. Unlike a rename (previous bullet), there is
  no "keep the old one as an orphan" fallback here, because the column *name* did not change — the
  differ would alter the physical column in place, which golden rule 3 forbids (it can fail or silently
  reshape values a history row holds under the old type; `text` → `jsonb` is a concrete example: it
  fails outright against any existing history row that is not valid JSON). `HistoryEntityTypeConvention
  .ValidateNoStoreFacetChanges` compares each live column's resolved facets (`GetColumnType()`,
  converter/provider CLR type, max length, unicode, precision, scale) against the *previous snapshot's*
  history property of the same name and throws `InvalidOperationException` if they differ, naming the
  fix: give the property a different column name instead (the old column is then orphaned exactly like a
  rename), or write the type change as a hand-authored migration. `GetColumnType()` is compared only
  when both sides are non-null: `source` here is still mid model-finalizing (this convention's own pass),
  and an *unconfigured* property's default store type (e.g. plain `int` → `integer`) is only resolved by
  relational type mapping once the model is fully built, while `previous` is read from an already
  fully-built snapshot `IModel` — comparing "not yet resolved" against "resolved default" is a false
  mismatch on essentially every column nobody ever called `HasColumnType` on, so it is skipped rather
  than guessed at; `ResolvedStoreClrType`'s `ClrType` fallback (used when neither a converter nor an
  explicit column type is configured) still catches a plain CLR type change either way. The CLR type is
  compared as the *provider* CLR type, resolved through `IRelationalTypeMappingSource` when no converter
  is configured (fixed 2026-09-26): a generated `ModelSnapshot` declares every property by its provider
  type and drops the converter the provider's type mapping supplied — an enum with no `HasConversion` is
  `Property<int>`, an Npgsql `LTree` is `Property<string>` with `HasColumnType("ltree")` — so comparing
  the live property's model CLR type rejected the second migration after `IsTemporal()` for a column no
  one touched. Covered by `SchemaEvolutionModelTests`.
- `IsTemporal()` removed from an entity entirely (or the entity type removed from the model
  altogether) → **the whole history table is kept, tagged orphaned — extended to whole entity types,
  2026-09-11.** The mechanism above only orphans a *column* whose source property disappeared from an
  entity that is still in `temporalEntityTypes`; it never ran for an entity that left that set
  altogether, because there was no history entity type left to attach an orphaned column to. So
  `HistoryEntityTypeConvention` also tracks which history entity type names it actually rebuilt this
  pass and, after that loop, walks the previous `ModelSnapshot` for every entity type tagged
  `Hindsight:IsHistoryTable` that isn't among them. Each one is re-materialized into the current
  model as a `SharedTypeEntity` cloned from the snapshot's own history entity type — every column with
  its store type / converter / length / precision / scale / default value / value-generation strategy,
  the primary key, every index — and the entity type itself is tagged `Hindsight:Orphaned` (the same
  annotation D6 already uses for a column, now also valid at entity-type scope). There is no live
  source entity left to mirror from at this point; the snapshot's history entity type, already fully
  built by this same convention when it was current, is the only source of truth. The differ then sees
  the table unchanged and emits nothing — no `CreateTable`, no `DropTable`, no `AlterColumn` — the same
  "the column/table never leaves the model" trick D6 already relies on for columns. Detection doesn't
  care *why* the entity type left `temporalEntityTypes` (`IsTemporal()` removed vs. the CLR type/DbSet
  removed vs. `Ignore()`d), only that it's no longer being rebuilt — one mechanism covers all three.
  Querying is unaffected: `AsOf()` / `AllVersions()` / `History<T>()` already throw
  `InvalidOperationException` on a non-temporal entity (the `Hindsight:HistoryEntityType` annotation
  that names its history table is only set while an entity is temporal), so an orphaned whole table is
  simply invisible to querying, same as before this fix — nothing new to guard there. Once orphaned, a
  history entity type is pinned forever the same way an orphaned column is: it reappears in every
  subsequent snapshot, so every later build re-clones it. Only a hand-written migration removes it,
  same carve-out as the rest of golden rule 3. Covered by
  `HistoryTableRetentionOnDetemporalizeTests` (Testcontainers: applies the generated DDL to real
  PostgreSQL and confirms the table and its data survive).

  **False positive against `HistoryRepository`'s own bootstrap model — fixed 2026-09-16.** The whole-
  entity-type detection above only looks at `temporalEntityTypes` in the model being finalized; it
  never asked whether that model was meant to describe the whole application in the first place.
  `Database.MigrateAsync()`/`Migrate()` always call `IHistoryRepository.CreateIfNotExistsAsync()` once,
  unconditionally, *before* taking the migration lock — including against an already-fully-migrated
  database — to make `CREATE TABLE IF NOT EXISTS __EFMigrationsHistory` safe to race. That call builds
  its own throwaway model containing nothing but the public `HistoryRow` record, through the exact same
  per-context convention set `HindsightConventionSetPlugin` installs on the real `DbContext` (there is
  no way to tell the two callers apart from inside the plugin). Every temporal entity is therefore
  absent from `temporalEntityTypes` there — not because any of them stopped being temporal, but because
  that model was never going to contain the application's entities at all — so the mechanism above
  treated every history table in the last snapshot as freshly orphaned and cloned all of them into it.
  `HindsightMigrationsSqlGenerator` then saw a real `IModel` (not `null`, unlike the SQL text this call
  wraps for the history table itself) and appended each one's version index too, baking a full
  `CREATE TABLE`/`CREATE INDEX` for every history table into a script that runs and commits with no
  corresponding row in `__EFMigrationsHistory`. The real, locked migration path that follows still saw
  zero applied migrations, re-ran the first migration for real, and failed re-creating the same history
  table (`42P07`). Fixed by recognizing that one exact shape — `ProcessModelFinalizing` now returns
  immediately when the model being finalized has exactly one entity type and its CLR type is
  `Microsoft.EntityFrameworkCore.Migrations.HistoryRow` — before doing anything else; a real application
  model, even with every temporal entity removed, still carries its own entity types alongside whatever
  Hindsight added, so the check can't misfire the other way. Public API only: `HistoryRow` is not an
  `.Internal` type. Covered by `MigrateAsyncTests` (Testcontainers: `Database.MigrateAsync()` against a
  brand-new database with a real scaffolded migration, both writer modes, plus a second `MigrateAsync()`
  against the now-current database to confirm the fast path itself still works).
- **Existing non-empty table made temporal → seeded automatically, implemented 2026-09-17.** A brand-new
  history table starts empty even when its main table already has rows: until a row changes for the
  first time it has no version, so `AsOf` returns nothing for it and its history only starts at that
  first change — silently missing every row that existed before `IsTemporal()` was added, exactly the
  golden-rule-2 outcome this package exists to prevent. `HindsightMigrationsSqlGenerator` now emits one
  more piece of DDL next to the ones it already attaches to a history table's `CreateTableOperation`
  (the period-range index, D5/D14, and — Trigger mode only — the function and trigger, D13): an
  `INSERT INTO <history_table> (...) SELECT ..., now(), 'infinity', 1 FROM <main_table>` that seeds one
  version per existing row (`HistorySeedSqlGenerator.SeedInitialVersions`, model collected by
  `HindsightMigrationsSqlGenerator.CollectSeedModels`). The column list is the same versioned-column set
  the Trigger function's `insertColumns` uses (`CollectEntityColumns`, factored out of `BuildModel` so
  both share it) — every mirrored column minus the fixed Hindsight columns, the period columns, and any
  orphaned column — so a composite primary key needs no special handling: its columns are ordinary entity
  columns and fall out of the same list. `valid_from = now()` ("known since this migration": `AsOf`
  before that instant still correctly returns nothing), `valid_to = 'infinity'`, `operation = 1` (insert),
  same shape the manual workaround `docs/migrations/existing-tables.md` used to document by hand. The
  change-context columns (`changed_by`, `changed_by_name`, `correlation_id`, `reason`, `extra`, and the
  opt-in `db_session_user`) are left out of both the column list and the `SELECT` — there is no change
  context to attribute a migration-time seed to — so they come back `NULL`, and `db_session_user`, for an
  entity that opted in, gets its own `DEFAULT session_user` exactly as it would for any other `INSERT`
  that does not name it (D16).

  **Unconditional, deliberately, in both writer modes.** The statement is collected the same way the
  period-range index already is (`CollectPeriodIndexModels`'s sibling, `CollectSeedModels`, walking every
  live history table with a source, unconditionally on `historyWriter`) and is plain migration DDL,
  executed once by whatever runs the migration — neither writer's own code path touches it. It is emitted
  for *every* newly created history table, with no attempt to distinguish "the entity is brand new" (its
  main table is created empty in the very same migration, so the `SELECT` naturally returns zero rows — a
  harmless no-op, already exercised by every other test in this file that creates a temporal entity from
  scratch) from "an existing entity just had `IsTemporal()` added" (the main table already has rows — the
  case this exists for). Reliably telling the two apart at migration-generation time — the model the
  generator sees has no notion of how many rows a table physically holds — would be speculative
  complexity for no behavioral gain: the unconditional statement is correct and cheap either way. Emitted
  exactly once, next to the table's own creation, and never replayed by a later migration: a table already
  made temporal keeps growing its history through the ordinary writer path from that point on, not
  through seeding again — the same "runs only at `CreateTableOperation`" placement already governs the
  period-range index (D14) and the trigger's initial `CreateFunction`/`CreateTrigger` (D13).

  Covered by `HistorySeedingTests` (Testcontainers, both writer modes): an existing table with rows, built
  from a genuine previous snapshot exactly as `dotnet ef migrations add` would produce one (unlike every
  other schema-evolution test in this project, which starts an entity temporal from its very first
  migration), gets one seeded version per row with `valid_to = 'infinity'`, `operation = 1`, `valid_from`
  bounded by the migration's execution window, every change-context column `NULL`, and remains fully
  writable afterward; a brand-new temporal entity seeds zero rows and raises no error.

  `docs/migrations/existing-tables.md` no longer presents the manual `INSERT ... SELECT` as something a
  caller must write — it documents the automatic behavior and keeps the hand-written form only for
  customizing `valid_from` or excluding a column differently than `Exclude(...)` already does.

## D7. Historical queries are always no-tracking

`AsOf`, `AllVersions` and `History<T>` return untracked results. Attempting to save an entity that
came from history — re-attaching one with `Update` / `Attach` / `Add` / `Remove` and calling
`SaveChanges` — throws `InvalidOperationException` with a clear message; see D12 for the mechanism.

**`ExecuteUpdate` / `ExecuteDelete` on a marked query — resolved by spike, 2026-09-12.** The
save-back guard above only covers `SaveChanges`; `ExecuteUpdate`/`ExecuteDelete` bypass the change
tracker entirely and translate the `IQueryable` directly into SQL, so that guard does nothing for
them. Verified against real PostgreSQL what EF Core 10 actually does with, e.g.,
`db.Policies.AsOf(t).ExecuteUpdateAsync(...)`: after `HistoryQueryRootRewriter` rewrites the marker to
`historyRoot.Where(...).Select(h => new Policy {...}).AsNoTracking()`, `ExecuteUpdate`'s translator
looks through the `Select` to the underlying table and emits a real `UPDATE ... policies_history ...`
— it does **not** throw, and it does **not** touch the main table; it silently mutates the audit
trail (confirmed for `AsOf()`, `AllVersions()`, and `History<T>()`, the last targeting a `Version<T>`
member such as `Reason`). `ExecuteDelete` happens to be rejected by EF Core's own translator today
("requires an entity type ... non-entity projection"), but that is an accident of the translator, not
a guarantee, and inconsistent with `ExecuteUpdate` on the identical query shape. So Hindsight rejects
all four (`ExecuteUpdate`/`ExecuteUpdateAsync`/`ExecuteDelete`/`ExecuteDeleteAsync`) itself, before any
SQL can be generated: `IQueryExpressionInterceptor.QueryCompilationStarting` **is** invoked for the
`ExecuteUpdate`/`ExecuteDelete` code path — confirmed by the same repro, since the tree it received
already carried the outer `ExecuteUpdate`/`ExecuteDelete` call — so no new interception point was
needed. `MarkerScanner` (`HindsightQueryExpressionInterceptor`) detects the same
`EntityFrameworkQueryableExtensions.ExecuteUpdate`/`ExecuteUpdateAsync`/`ExecuteDelete`/`ExecuteDeleteAsync`
methods anywhere in the tree, the same way it already detects `Include`/`AsTracking`, and throws
`NotSupportedException` naming this section. Covered by `AsOf_with_ExecuteUpdate_throws_...` /
`AllVersions_with_ExecuteDelete_throws_...` / `History_with_ExecuteUpdate_throws_...` (and their
"writes nothing" companions) in the integration test suite.

## D8. `AsOf` + `Include` throws

It's an interval join on overlapping periods. A silently wrong answer is worse than no feature.

## D9. TPH hierarchies are rejected; table-split complex properties and owned references are versioned

TPH (and any inheritance hierarchy): one clear exception at model validation. Support is an issue, not a
stretch goal.

**Complex properties and owned references — resolved by spike, 2026-09-25** (it replaces the 2026-09-11
rejection of both). A table-split complex property (nested and optional ones included) or owned reference
(nested ones included) is versioned column by column; every other nested shape is still rejected. The
2026-09-11 entry rejected both because four places only looked at the owner's own `GetProperties()`:
mirroring, the Interceptor's change detection (a save touching only a nested member would have written
**no** row), the D6 checks and the D12 projection. It set the bar for lifting that: read and write move
together, no partial support. The spike tested each hypothesis on real PostgreSQL, raw EF Core first and
then through Hindsight:

- **Mirroring — confirmed.** One internal enumerator, `VersionedColumns.Collect`, walks the entity's
  properties, then its complex properties (recursively) and owned reference navigations (recursively),
  and is now the only definition of "a versioned column" — used by the convention (mirroring, reserved
  names, D6 facet check), both writers' helpers, the delete re-read, the rewriter and `Diff`. Found on the
  way: at model finalization `GetColumnName()` of a nested property is its *base* name (`City`); the
  table-split name EF actually uses (`Address_City`) comes only from `GetColumnName(StoreObjectIdentifier)`.
  Nested columns use the table overload; the entity's own properties keep `GetColumnName()` so no existing
  history column changes name. An owned type's key properties are skipped (they share the owner's key
  columns), and a column reached twice (table-splitting column sharing) is mirrored once.
- **Projection — confirmed, with one EF limit.** The member-init D12 builds nests one `new T { … }` per
  complex property / owned reference; `Where` / `OrderBy` / `Select` on `p.Address.City` compose into the
  one SQL statement. An optional member must come back `null` by EF's own rule for optional dependents:
  absent when its required property's column is `NULL`, or, with no required property, when every column
  is. EF translates a member access through `c == null ? null : new T { … }` only when the test is a
  one-column null check — `a == null && b == null`, `&`, `!(… || …)` and a chain of one-column
  conditionals all fail with "could not be translated" (verified). So the required-property form is used
  when there is one (full composition); otherwise a chain of one-column conditionals, which materializes
  correctly but cannot be filtered on in SQL — EF throws, nothing is returned wrong. Documented in
  `docs/configuration/nested-members.md` and `docs/reference/limitations.md`.
- **Change detection — confirmed.** A complex member's change is tracked on the owner's own entry
  (owner `Modified`, `ComplexPropertyEntry.IsModified`, `PropertyValues[IProperty]` reads nested leaves);
  replacing it with an equal value leaves the owner `Unchanged`, so no version, in both writers. An owned
  reference has its own entry — `Modified`, or `Added` + `Deleted` when replaced, `Deleted` when set to
  `null` — while the owner stays `Unchanged`, and after `= null` the owner's `Reference(...).TargetEntry`
  is `null`, so the owner cannot be found from its side. `TemporalChanges.Collect` goes the other way:
  a table-split owned entity's key is the ownership foreign key, position by position the owner's key at
  every nesting level, so owned entries are matched to their temporal owner's entry by (root entity type,
  key values); the owner gets one `Modified` version however many of its members changed. An owned entry
  whose owner is not tracked throws instead of writing nothing. The same lookup feeds the Trigger writer's
  "does this save touch a temporal entity" check (otherwise an owned-only save would push no change
  context) and the D7 snapshot guard (otherwise a re-attached snapshot with only an owned member changed
  would be saved).
- **JSON (`ToJson()`) — refuted, stays rejected.** A complex property cannot be declared on a property-bag
  entity type at all (EF 10: "Adding the complex property … as an indexer property isn't supported",
  dotnet/efcore#31244), so the history type can only hold the `jsonb` document as a scalar. Rebuilding the
  member from it needs client-side deserialization that neither composes with `Where` nor follows EF's
  JSON mapping (`HasJsonPropertyName`, converters) — a wrong value rather than an exception, golden rule
  2. Complex collections (JSON-only in EF 10) share this.
- **Trigger, seed, D6 — confirmed with no special case.** They already work from the history entity
  type's columns: the trigger copies `NEW.address_city` like any column, and adding / removing a nested
  member is `AddColumn` / an orphaned column (D6), including the function refresh after `AddColumn`.

Still rejected at model finalization with `NotSupportedException` naming the member
(`VersionedColumns.FindUnsupportedMember`, also the read-side defense in `HistoryQueryRootRewriter`):
owned collections, an owned reference mapped to a table of its own, JSON-mapped complex properties /
owned references, complex collections. `Exclude(...)` stays top-level; a nested property carrying the
`IsExcluded` annotation is honored by the enumerator but not offered as API.

`Diff` (D17) reports nested members leaf by leaf; `PropertyChange.Path` (new public member, `"Address.City"`)
names them, since two members can declare the same property name. Values are read with each path
segment's `IClrPropertyGetter.GetClrValue`, `null` through an absent optional member.

Covered by `NestedMemberHistoryTests` (both writers: insert; complex, nested complex, optional complex,
owned, nested owned changes; equal replacement; owned replaced and cleared; owner + member in one save;
delete-by-id tombstone; raw SQL under the trigger; `AsOf` / `AllVersions` / `FromTo` / `History<T>`
reconstruction; the no-required-property member; one-query composition; Verify SQL; snapshot guard;
`Diff` paths), `NestedMemberSchemaEvolutionTests` (both writers: add / remove nested members, history
only gains columns, writes continue) and `HistoryEntityTypeConventionTests` (mirrored column set, owned key
not repeated, each rejected shape, reserved name on a nested member).

Revisit if: EF Core allows complex properties on property-bag entity types (JSON could then be mirrored as
a complex property and rebuilt by EF itself), or translates a multi-column null check through a member
access (the no-required-property filter limit would go away).

## D10. Naming

Package `Hindsight.EntityFrameworkCore.PostgreSQL`, namespace `Hindsight`. `Chrono` was taken;
`Tempora`/`Temporalis` collide with `Temporalio` (Temporal.io SDK) in search results.

## D11. Versioning and release

MinVer derives the package version from the GitHub release tag. Publish a candidate as a prerelease
with a tag such as `v11.0.0-rc.1`, then use `v11.0.0` for the stable release. Release Drafter accepts an
exact prerelease version through its manual workflow. Publishing uses nuget.org Trusted Publishing
(OIDC) behind a reviewed `nuget` environment.
Package validation (`EnablePackageValidation`) and PublicAPI analyzers guard the public surface.

**Default writer milestone.** Track the switch to `Trigger` (D20) in a major release milestone.
Ship the migration instructions in the upgrade guide with the default change.

**Supported versions.** Hindsight 11.0 targets `net11.0` and supports the EF Core and Npgsql 11.x
lines. `Directory.Packages.props` sets the EF Core floor at 11.0.1, the current stable patch at the
time of the upgrade, and the Npgsql provider floor at 11.0.0. CI tests that pairing. Consumers can
resolve newer 11.x versions. SQLite is used only to test provider rejection and follows the same
EF Core floor.

The .NET 11 requirement is a breaking change. Package validation keeps the 1.4.3 baseline and
records the targeted removal of `net10.0` in `CompatibilitySuppressions.xml`. The shipped public
API remains guarded by the PublicAPI analyzer. The bundled HDST001 analyzer targets
`netstandard2.0` and uses Roslyn 5.12, the compiler in the minimum .NET 11 SDK.
MinVer uses 11.0 as the version floor for builds ahead of the first 11.0 tag.

**How the floors are maintained.** Dependabot leaves the EF Core and Npgsql floor pins alone.
When the supported floor changes, update this decision and explain why. CI tests the pinned
versions on every pull request. The weekly stable canary (`efcore-compat.yml`) floats to `11.*`
and opens an `efcore-compat` issue if the latest 11.x combination fails.

**How the preview canary works.** `efcore-preview.yml` targets `12.0.0-*` on `net12.0`. The weekly
run waits for a matching Npgsql version on NuGet. The workflow installs a preview SDK and rewrites
`global.json` to the exact installed version and `Directory.Build.props` to the next TFM in its
checkout. It maps Microsoft and System packages to NuGet and the dnceng feed so restore can resolve
the EF Core previews and their dependencies. Failures are non-blocking and reported under
`efcore-preview`.

Both canaries enable `CentralPackageFloatingVersionsEnabled` only in their temporary checkouts
and verify the package-version rewrite before running restore.

## D12. `AsOf` / `AllVersions` translate by query-root replacement — resolved by spike, 2026-09-10

`queryable.AsOf(at)` is a marker method. A public `IQueryExpressionInterceptor.QueryCompilationStarting`
hook rewrites the source entity's query root into
`historyRoot.Where(valid_from <= @asOf && valid_to > @asOf).Select(h => new Policy { ... }).AsNoTracking()`
over the property-bag history entity type, found via the `Hindsight:HistoryEntityType` annotation.
The instant is a closure member access, not `Expression.Constant`, so EF parameterises it and the
query cache is not busted per timestamp.

**`AllVersions()` uses the same mechanism (added 2026-09-10).** Same marker + hook + root
replacement, differing only in how the history source is shaped: no period predicate, and
`historyRoot.Where(operation <> 3).OrderByDescending(valid_from).Select(h => new Policy { ... }).AsNoTracking()`.
The projection, the `AsNoTracking`, and every guard (first operator, non-temporal, `Include`,
`AsTracking`, `ExecuteUpdate`/`ExecuteDelete`, TPH, unsupported nested members) are shared with `AsOf` in
`HistoryQueryRootRewriter`.
- **Tombstone excluded (`operation <> 3`).** The delete tombstone (D5) carries the last column
  values before the delete but an empty interval `[ts, ts)`. Returned as a "version" it would be a
  data-duplicate of the final real version with `ValidFrom == ValidTo` — meaningless as a state
  snapshot and misleading in a timeline. So `AllVersions()` returns only inserts and updates; a
  deleted entity's timeline ends at the version that was open when it was deleted. The *when* / *who*
  of the delete is `History<T>()`'s job.
- **Default order `valid_from DESC`, baked into the rewrite.** `AllVersions()` returns
  `IQueryable<T>` (not `IOrderedQueryable<T>`), so a caller cannot append a bare `ThenBy`; a caller
  `OrderBy` / `OrderByDescending` replaces the default (standard LINQ — EF drops the overridden
  `ORDER BY`), a trailing `ThenBy` keeps newest-first primary.

**`FromTo()` / `ContainedIn()` use the same mechanism (added 2026-09-25)**: the `AllVersions` source
with a `tstzrange` overlap / containment predicate added — see D18.

**`History<T>()` uses the same mechanism, wrapping the entity in `Version<TEntity>` (added
2026-09-10).** `db.History<Policy>()` is an extension on `DbContext` (not `DbSet` — the doc shape
`db.History<Policy>()` won, and there is nothing a caller could put "before" a `DbContext`); it
builds `context.Set<TEntity>()` + a `MarkHistory` marker and lets the same hook rewrite it. The
history source has **no filter at all** and is ordered
`OrderByDescending(valid_from).ThenByDescending(history_id)`; the projection is a nested member-init
`h => new Version<TEntity> { Entity = new TEntity { … }, ValidFrom = …, ValidTo = …,
Operation = (VersionOperation)…, ChangedBy = …, … }`, then `AsNoTracking()`. Every guard (first
operator, non-temporal, `Include`, `AsTracking`, `ExecuteUpdate`/`ExecuteDelete`, TPH, unsupported nested members)
and `BuildBindings` for the inner entity are shared with `AsOf` / `AllVersions` in
`HistoryQueryRootRewriter`.
- **Tombstone included.** This is the one place it should be: `History<T>()` is the audit view, and
  the `operation = 3` row carries *when* and *who* of a delete (D5). It comes back as a `Version`
  with `Operation == VersionOperation.Delete`, `ValidFrom == ValidTo` (empty interval) and
  `IsCurrent == false`.
- **`history_id DESC` secondary sort.** The identity surrogate key is the only thing that always
  separates two rows written in one transaction (the delete's "close previous version" `UPDATE`
  keeps its row's `valid_from`, the tombstone `INSERT` gets a fresh `history_id`), so it makes the
  order a stable total order for interval assertions in tests.
- **`ValidFrom` / `ValidTo` are `DateTimeOffset`.** Npgsql reads the `timestamptz` columns directly
  into UTC offsets. This preserves PostgreSQL's `'infinity'` as `DateTimeOffset.MaxValue` when EF Core
  11 materializes projected periods, so `Version<T>.IsCurrent` still identifies the open version (D5).
  Query arguments are normalized to offset zero. `Operation` is a public `enum VersionOperation : short { Insert = 1,
  Update = 2, Delete = 3 }` (mirrors the internal `HistoryOperation`; kept separate so the writer
  enum stays internal).

**The spike question — does root replacement survive composition with `Where`/`OrderBy`/`Select`/
`First`? — is answered yes.** `db.Policies.AsOf(t).Where(p => p.Premium > 0).OrderBy(p => p.Number)
.Select(p => p.Status).First()` compiles to one statement —
`SELECT p.status FROM policies_history AS p WHERE p.valid_from <= @asOf AND p.valid_to > @asOf AND p.premium > 0 ORDER BY p.number LIMIT 1`
— with no client evaluation. Covered by `AsOfQueryTests` in `Hindsight.IntegrationTests`
(Testcontainers): point-in-time between versions; empty before the first version; half-open boundary
at `valid_from`; deleted-entity tombstone never matched; composite key; enum-as-string / `jsonb` /
`text[]` projected back into the entity; `Concat` of two `AsOf`; `AsOf` on both sides of a join;
`AsOf` inside a `Contains` subquery — all translate. The canonical SQL has a Verify snapshot.
`AllVersionsQueryTests` covers the same ground for `AllVersions()`: N versions returned newest
first; `Where` / `Select` / `Count` composition; the caller `OrderBy` replacing the default order;
the tombstone excluded after a delete; composite key; enum / `jsonb` / `text[]` round-trip;
`Concat` of `AllVersions()` and `AsOf()` in one tree; and every guard. Its canonical SQL
(`… WHERE operation <> 3 AND … ORDER BY valid_from DESC`) has a Verify snapshot.
`HistoryQueryTests` covers `History<T>()`: every row returned including the tombstone, newest first;
contiguous intervals with `IsCurrent` only on the open one; the empty-interval tombstone; `Where` on
an `Entity` property and a `Select` mixing metadata and `Entity` properties each producing **one**
SQL query (no client evaluation — the nested member-init projection composes); the change-context
columns via a registered `IChangeContextProvider`; composite key; enum / `jsonb` / `text[]` on the
`Entity` snapshot; no-tracking; and every guard. Its canonical SQL (all entity + period + context
columns, `ORDER BY valid_from DESC, history_id DESC`) has a Verify snapshot. The shared rewrite
lives in `HistoryQueryRootRewriter`; the marker scan and Include/AsTracking rejection in
`HindsightQueryExpressionInterceptor` recognise all three markers.

`FromSql` (the fallback named below) also composes, but stays the fallback: it forces every mapped
property into the `SELECT` list, so an `Exclude()`-d non-nullable column needs a sentinel value in
the SQL — meaningless data in a real column, which rule 2 discourages.

Two things root replacement does not give for free, both handled in the rewrite (for `AsOf`,
`AllVersions` and `History<T>` alike — for `History<T>` the mapped entity is nested inside the
`Version<TEntity>` the `Select` produces, and EF tracks it just the same):
- **No-tracking (D7).** A `Select` that materialises a mapped entity with all key properties set is
  tracked by EF, so the rewrite appends `AsNoTracking()`. `.AsTracking()` throws — the hook
  rejects an explicit tracking operator rather than let it override.
- **`Include` (D8).** EF would throw its own `InvalidOperationException` about `Include`
  after `Select`; the hook detects `Include` / `ThenInclude` next to a history marker first and
  throws `NotSupportedException` naming D8.

Further rules the hook enforces (all three markers): the marker must be the first operator on the
query (else `InvalidOperationException` — move it before `Where`/`OrderBy`/…; not reachable for
`History<T>()`, which starts from the `DbContext`); on a non-temporal entity it
throws `InvalidOperationException` naming the entity; on an inheritance hierarchy or an entity with a
nested member D9 does not version (owned collection, JSON-mapped member, …) it throws
`NotSupportedException` (those column sets are not reconstructable from the history table — use
`FromSql`). Table-split complex properties and owned references are rebuilt as nested member-inits (D9) — both are now unreachable in practice, since `IsTemporal()`
itself already rejects either shape at model finalization (D9), but the guard stays as the same
defense-in-depth this file uses elsewhere.

**Blocking a re-attached snapshot from being saved (D7 sentence 2) — done, 2026-09-10.** The result
is detached and no-tracking, but nothing in EF stops `Update` / `Attach` / `Add` / `Remove` +
`SaveChanges` on it, which would write a stale snapshot back as the current version and generate
spurious history — the silent-wrong outcome rule 2 exists to prevent. No public materialization hook
fires for the rewriter's `new TEntity { … }` projection (spike: `IMaterializationInterceptor` is
skipped for a mapped-type `MemberInit`), and wrapping the projection body in a marker call is an
optimization barrier that stops `Where` / `OrderBy` / `Select` over the entity's members from
translating. So the mark is applied *outside* everything the caller composed:
`HindsightQueryExpressionInterceptor`, after the rewrite, appends a trailing client-evaluated
`Select(HistoryOrigin.Tag)` (or `TagVersion` for `History<T>`) when — and only when — the query's own
result sequence descends through `Where` / `OrderBy` / `Concat` / … to one of the rewriter's nodes
*and* still has that node's element type (a scalar / DTO projection, or a history query used only in
a subquery, is left alone). `HistoryOrigin` keeps the marks in a `ConditionalWeakTable`, so they add
no field to the user's type, do not root the instance, and survive `ChangeTracker.Clear()`.
`HistorySnapshotGuardInterceptor` (an `ISaveChangesInterceptor` registered in both writer modes)
runs before the history writer and throws `InvalidOperationException` if any `Added` / `Modified` /
`Deleted` entry is a marked instance. No new public surface — `Tag` / `TagVersion` are `internal`,
called from an expression EF compiles. The trailing `Select` makes the reconstructed entity no longer
the leaf projection, so the canonical-SQL Verify snapshots now show the history columns unaliased
(`SELECT p.id, p.status, …` instead of `p.id AS "Id", …`) — same table, columns and order, one query,
no client evaluation beyond the `Tag` call itself.

Revisit if: EF Core changes `IQueryExpressionInterceptor` semantics or removes the public
`EntityQueryRootExpression(IEntityType)` constructor (the `efcore-preview` canary covers this); or a
store type appears that the `EF.Property<T>` projection cannot round-trip.

**Global query filters on history (added 2026-10-03).** During model finalization, each source filter is
copied to its property-bag history entity with entity-property accesses mapped to their versioned
history columns. EF Core then applies its ordinary query-filter pipeline to rewritten history roots,
including runtime binding of current `DbContext` members and `IgnoreQueryFilters` semantics. Never
evaluate or reflect over context members in the query rewriter: doing so would embed a tenant value in
the cached query and could return another tenant's rows. A filter that cannot be represented on the
history property bag is recorded as a model annotation; current-data queries remain available, while
the first historical query for that entity throws `NotSupportedException` with the filter and member.
This avoids failing application startup when history is never queried and avoids returning an
unfiltered or partially filtered historical result. The mapping uses public convention metadata APIs
and does not depend on EF internals.

## D13. Trigger DDL is emitted by a decorator over `IMigrationsSqlGenerator` — resolved by spike, 2026-09-11

The Trigger writer (D3) needs the migration to emit `CREATE FUNCTION` + `CREATE TRIGGER`, and to
re-emit `CREATE OR REPLACE FUNCTION` whenever the versioned column set changes. **Spike question: can
that be done through EF Core / Npgsql public API only (golden rule 1)?** Yes.

`HindsightMigrationsSqlGenerator` is a decorator registered (in Trigger mode) as `IMigrationsSqlGenerator`
over the provider's own generator. In `Generate(operations, model, options)` it walks the operation
list and injects plain `SqlOperation` entries — the trigger function + trigger after a history table's
`CreateTableOperation` (or after the main table's, when that comes later in the same batch: EF Core sorts
creates by foreign-key dependency, so a main table with any foreign key follows its history table, and
`CREATE TRIGGER … ON` it, like the D6 seed, must wait for it — `TableOrderingDdlTests`), a `DROP FUNCTION … CASCADE` before its `DropTableOperation`, and one
`CREATE OR REPLACE FUNCTION` after any `AddColumn`/`DropColumn`/`AlterColumn`/`RenameColumn` on a
temporal main table or its history table — then hands the rewritten list to the inner generator.
Everything it needs (`Hindsight:IsHistoryTable`, `HistoryEntityType`, `IsTemporal`, `Orphaned`, the
mirrored column set, key columns, period column names) is read from the `IModel` passed to `Generate`;
those annotations reach it verbatim on both the design-time model and a migration's compiled
`TargetModel` (D6 established the same for the snapshot model).

**De-temporalizing an entity entirely** (`IsTemporal()` removed, or the entity type removed from the
model) is a different case from a dropped history table: D6's whole-entity-type orphaning clones the
history entity type unchanged from the previous snapshot precisely so the differ sees no difference and
never emits a `DropTableOperation` for it — which also means there is no operation to hang a
`DROP FUNCTION … CASCADE` on, and the trigger would otherwise keep firing on the main table forever,
silently writing into a history table the model no longer considers temporal at all. Fixing this at
`Generate` time would need the *previous* migration's model to compare against, which the generator does
not have. Instead the convention itself signals the transition, once: `CloneOrphanedHistoryEntityType`
tags the freshly orphaned history entity type with `Hindsight:OrphanedTriggerPending` only when the
previous snapshot's entity was not already `Orphaned` — i.e. only on the one migration where the
transition actually happens. That fact is then baked into that migration's compiled `TargetModel`
forever, the same mechanism that already makes `Orphaned` itself durable; a later `migrations add` sees
the snapshot already `Orphaned` and does not set the pending flag again. `Generate` reads
`OrphanedTriggerPending` independently of the trigger-model matching above (there is no live source left
to match it against) and appends one `DROP FUNCTION IF EXISTS … CASCADE` — `CASCADE` removes the
dependent trigger on the main table with it. Not a golden-rule-3 violation: dropping a trigger drops no
data, only a future write path.

**Why a decorator, not a subclass of `NpgsqlMigrationsSqlGenerator`:** that type's only public
constructor takes `Npgsql…Infrastructure.Internal.INpgsqlSingletonOptions` — an `.Internal` type,
which golden rule 1 forbids naming. The decorator resolves `NpgsqlMigrationsSqlGenerator` (a public
type) as a DI service so the container fills that parameter; Hindsight source never names the internal
type, and there is no `protected` override to break on a minor release. The extra DDL is `SqlOperation`
(core, stable), the identifiers pass through `ISqlGenerationHelper.DelimitIdentifier`.

Covered by `TriggerDdlTests` (generates the DDL through the real pipeline, applies it to PostgreSQL,
inspects `pg_proc` / `pg_trigger` / `information_schema`, drives insert/update/delete with raw SQL and
asserts half-open intervals + tombstone; Verify snapshot of the function + trigger),
`TriggerHistoryWriterTests` (every history scenario in both writer modes), and
`OrphanedHistoryTriggerTests` (unit: the pending flag is set on the transition migration only and not on
any later one; integration: migrates a temporal entity, removes `IsTemporal()`, migrates again for real,
and asserts a raw SQL insert against the main table no longer writes a history row).

Revisit if: Npgsql stops registering `NpgsqlMigrationsSqlGenerator` as a resolvable concrete service,
or changes `MigrationsSqlGenerator.Generate`'s contract (the `efcore-preview` canary covers this).

## D14. Period-range GiST index — implemented 2026-09-11

D5 has promised a GiST index on the period range since before any code existed; it was never actually
built (found while auditing D5 against the convention that builds history tables — no regression, a
doc that got ahead of the code). `AsOf(t)` and `History<T>`'s range-overlap predicate
(`valid_from <= t AND valid_to > t`) is served by the D5 `(pk columns, valid_from desc)` btree index
only when the query also filters on the leading key columns; a query that does not (or a bare
`AllVersions()`/`History<T>()` scan filtered on a non-key column) forces a sequential scan of the whole
history table. A real range index closes that gap.

**Shape:** one column, `gist (tstzrange(valid_from, valid_to))` — no primary-key columns included.
Range types have a native GiST opclass in PostgreSQL core, so this needs no extension; a composite
GiST index that also covered the key columns (an exclusion-constraint-style index) would need
`btree_gist` for the scalar key part, which would contradict README's "no database extensions, no
superuser" non-goal for a gain the version index — most `AsOf` calls do filter on the key — already
covers. A single-column range index also needs no change for a composite primary key, since it never
references key columns at all: there is exactly one index shape regardless of how the entity is keyed.

**Emission:** same mechanism as the Trigger DDL (D13) — `HindsightMigrationsSqlGenerator` reads
`Hindsight:IsHistoryTable` / `Hindsight:PeriodStart` / `Hindsight:PeriodEnd` off the `IModel` passed to
`Generate` and injects a `CREATE INDEX` `SqlOperation` right after the history table's
`CreateTableOperation`. Unlike the trigger function, the index is never re-emitted: a history table's
period columns and their types never change after creation, so there is nothing to keep in sync.
`HindsightMigrationsSqlGenerator` was previously registered as `IMigrationsSqlGenerator` only in
`HistoryWriter.Trigger` mode (nothing else needed it); the index has nothing to do with which writer is
configured, so the decorator is now registered in both modes, and takes the configured `HistoryWriter`
so it knows whether to also emit the trigger DDL.

**Surviving D6 orphaning:** whole-entity-type orphaning (D6) never drops or recreates a history table —
that is the entire point of `CloneOrphanedHistoryEntityType` — so an index created back when the entity
was still temporal is never touched by a later de-temporalizing migration; nothing had to be added to
the orphaning path itself. (This differs from the Trigger function, which does need an explicit
`DROP FUNCTION … CASCADE` on that transition — D13 — because the function lives outside the table and
the differ has no operation to hang it on. A physical index has no such problem: it is dropped only if
its table is, and D6 guarantees the table never is.)

Covered by `HistoryPeriodRangeIndexTests` (single-column-key and composite-key entities, both writer
modes — `pg_index`/`pg_am` confirm the `gist` access method and `pg_indexes` confirms the definition)
and `HistoryTableRetentionOnDetemporalizeTests` (the index survives the same de-temporalize migration
D6 already covers for the table itself).

## D15. History entity identity is independent of its table name — resolved 2026-09-12

A rename of a temporal entity's main table (`ToTable(...)`) or its history table
(`UseHistoryTable(...)`) must show up in the migration as a `RenameTableOperation`, so history is
renamed in place and keeps growing under the new name, instead of being dropped-and-recreated under a
fresh identity.

**The bug.** `HistoryEntityTypeConvention.BuildHistoryEntityType` used the history table's own
(possibly derived) name as *both* the model identity of its `SharedTypeEntity` and its mapped table
name (`modelBuilder.SharedTypeEntity(historyTableName, ...)`, then `.ToTable(historyTableName, ...)`).
The differ pairs shared-type entities by identity, not by mapped table name, so any change to that
name also changed the identity — the differ could never see "the same entity, renamed", only an
unrelated new entity appearing. D6's own retention mechanism then kept the *old* identity alive too
(correctly recognizing it as "no longer rebuilt this pass", the same signal a de-temporalized entity
gives it), so nothing was ever destroyed — but old and new history ended up split across two
disconnected tables, invisible to each other for `AsOf` / `AllVersions` / `History<T>`. Verified against
real PostgreSQL before any fix: renaming a temporal entity's `ToTable(...)` produced exactly this split,
with no crash and no data loss, just silently divergent history. (The originally suspected crash —
`INSERT INTO <stale name>` failing because a `RenameTableOperation` slipped past
`HindsightMigrationsSqlGenerator.Rewrite` unhandled — never occurs: a history table's identity coupling
to its own name meant the differ never emitted a `RenameTableOperation` for it in the first place, only
for the main table, and PostgreSQL's `ALTER TABLE ... RENAME` already carries a trigger to the renamed
table on its own, since a trigger is tracked by the relation's OID, not its name.)

**Fix.** The identity is now `<source>#History` — styled after EF's own generated names for entities
that don't come from a CLR type directly (e.g. `Blog.Owner#Owner`; `#` cannot appear in a CLR type
name, so this can't collide with a real entity) — stable across any later `ToTable` / `UseHistoryTable`
call. `ToTable(...)` on the history builder still points that stable identity at whatever the current
table-name computation produces, so a rename of either table is now a genuine, single-entity
`RenameTableOperation`.

**Backward compatibility (grandfathering).** Every entity already temporal before this fix has its
history identity equal to its own table name, as recorded in the last migration's `ModelSnapshot`.
Switching everyone unconditionally to the new `#History` scheme would make the differ see their live
history table disappear (wrong identity) and an unrelated one with the new identity appear —
`DropTable` + `CreateTable` for existing production history, on the very next migration after
upgrading Hindsight, with no rename involved at all (golden rule 3). Instead,
`HistoryEntityTypeConvention` reads the previous `IMigrationsAssembly.ModelSnapshot` (same mechanism D6
already uses for orphaning) and, when the source entity already has a recorded
`Hindsight:HistoryEntityType` identity there, reuses that identity forever — the same "propagate
forward" trick D6 uses for `Orphaned`. Only a source becoming temporal for the first time after this
fix gets the new `#History` scheme. A deployment that never renames anything sees no migration diff
from upgrading Hindsight alone; one that does rename later still gets a true `RenameTableOperation`,
because its grandfathered identity is stable too. (The snapshot is now resolved once per model-build
pass, shared by history-entity construction, orphaned-column restoration and orphaned-table
restoration, instead of once per call site as before — same guarded-by-`_resolvingSnapshotModel`
re-entrancy behavior, just computed once.)

**`HindsightMigrationsSqlGenerator.Rewrite` handles `RenameTableOperation`**, matched by whether the
operation's *new* (schema, name) is a live trigger model's history table or main table:

- **History table renamed:** the function's own name and its `INSERT INTO` target both embed the old
  table name literally, baked in at the last `CreateFunction` — genuinely stale after the rename.
  Recreating it is deferred until *after* every operation in the migration has been emitted, not done
  in place right after the `RenameTableOperation`: when the same migration also renames the main table
  (the default-suffix-naming case, since both names derive from the same source and rename together),
  that rename's own operation can appear *later* in the list, and emitting
  `CREATE TRIGGER ... ON <main table>` before that later rename has run would name a table that does
  not exist yet under that name. Deferring to the end (the same place `needsRefresh` already replays column-driven
  `CREATE OR REPLACE FUNCTION`s) guarantees every rename in the migration has already executed. Found
  by writing the naive in-place version first and watching it fail against real PostgreSQL with
  `relation "policies2" does not exist` — exactly the failure the fix now avoids.
- **Main table renamed, history table's own name unchanged** (an explicit, unchanged
  `UseHistoryTable(...)`): nothing is emitted. Verified against real PostgreSQL: a plain
  `ALTER TABLE ... RENAME` carries the trigger to the renamed table automatically (a trigger is tracked
  by the relation's OID, not its name), and the function body never names the main table at all (only
  `NEW` / `OLD`), so a write through the renamed table succeeds with zero additional DDL.

**The period-range index (D5) also needs an explicit rename, in both writer modes.** Found by a
code-review hypothesis and confirmed against real PostgreSQL before writing any fix: `ALTER TABLE ...
RENAME` renames only the relation, never the objects built on it — an index created as
`ix_<old_history_table>_period` keeps that literal name after its table is renamed out from under it.
This is unrelated to whether `HistoryWriter` is `Trigger` or `Interceptor`: the index exists in both
modes (D5), so it goes stale in both. Left alone, two problems follow: the index's name silently falls
out of sync with `HistoryIndexSqlGenerator.IndexName`'s convention, and — the concrete failure mode —
the freed-up old name becomes a landmine for the next temporal entity whose default-derived history
table name happens to collide with it, whose own `CREATE INDEX ix_<that name>_period` then fails with
`relation "ix_<name>_period" already exists`. `HindsightMigrationsSqlGenerator.Rewrite` now detects a
history-table rename by matching the operation's new (schema, name) against the *index* model
dictionary (built for every history table regardless of writer, unlike the trigger model dictionary,
which is empty outside `HistoryWriter.Trigger`) and emits an `ALTER INDEX ... RENAME TO ...` for it —
the one part of this rename that is genuinely writer-mode-independent, alongside the Trigger-mode
function/trigger recreation described above. (The ordinary, EF-tracked `ix_<history_table>_version`
index needs no such handling: it is a first-class model index, not raw SQL, so EF Core's own differ
already emits its `RenameIndexOperation` — this only affects the hand-rolled GiST expression index,
which EF's fluent API cannot represent and which `HistoryIndexSqlGenerator` therefore builds as pure
SQL, invisible to the differ.)

Covered by `TableRenameTriggerDdlTests` (Testcontainers: a main-table rename with default history
naming — asserts both `RenameTableOperation`s, that no `CreateTable`/`DropTable` appears, and that
history continues under the new name with no gap across the rename; a history-only rename via
`UseHistoryTable`; a main-table rename with a fixed history name, asserting no function/trigger DDL is
emitted at all; a history-table rename in both writer modes, asserting the period-range index's name
before and after the rename via `pg_indexes`, plus a regression that a later, unrelated temporal entity
whose default history table name collides with the freed-up old name still migrates cleanly) and the
existing `HistoryEntityTypeConventionTests` / `OrphanedHistoryColumnTests` /
`OrphanedHistoryTriggerTests` (updated to resolve a temporal entity's history entity type through its
`Hindsight:HistoryEntityType` annotation — the same idiom production code already used — rather than
assuming the identity equals the table name, which was only ever true by construction, not by
contract).

**A `RenameTableOperation` also covers a pure schema move** (`Name` unchanged, only `NewSchema` set) —
found and fixed 2026-09-16 while adding schema-rename test coverage; not previously exercised by any
test in this section, which only varied table names. The fix above ("Rewrite handles
`RenameTableOperation`") already gets the trigger function right for this case for free: a function is
its own standalone object, never moved by `ALTER TABLE ... SET SCHEMA`, so locating it under the *old*
schema to drop it and creating the replacement under the *new* one (from the live trigger model) was
already correct. The period-range index rename was not: unlike a function, `ALTER TABLE ... SET SCHEMA`
moves every object the table owns — its indexes included — into the new schema automatically, with no
DDL of its own (confirmed against real PostgreSQL). By the time the deferred `ALTER INDEX ... RENAME`
runs (after the table's own `RenameTableOperation`, earlier in the same migration), the index already
lives in the *new* schema even though it kept its *old* name — so locating it under the old schema, as
the original (name-only-rename-only) implementation did, fails with `relation ... does not exist` for
any migration that changes schema. Fixed by locating the index under the *current* model's schema
instead of the operation's old one. A second, related bug surfaced once the first was fixed: a *pure*
schema move (table name unchanged) does not need an index rename at all — the index's name was never
stale, only its schema (moved automatically, same as above) — and issuing `ALTER INDEX x RENAME TO x`
fails with `relation ... already exists` (renaming to one's own current name is a self-conflict in
PostgreSQL, not an accepted no-op). Fixed by skipping the `ALTER INDEX` entirely when the history table's
name did not change. Covered by `SchemaRenameTriggerDdlTests` (Testcontainers: moves a temporal entity's
main table to a new schema with default history naming, applies the generated DDL to real PostgreSQL,
and confirms a write after the move still produces a history row — this would have failed with either
bug above before the fix).

Revisit if: EF Core's differ starts pairing shared-type entities by something other than their `Name`;
or the grandfathering lookup needs to survive the *source* entity itself being renamed (a different CLR
type mapped onto the same table) — untested, and likely already broken the same way any EF entity
identity change is.

## D16. Change-context trust model, and the opt-in `db_session_user` audit column

**Documented, 2026-09-12.** The application supplies `changed_by`, `changed_by_name`, `correlation_id`,
`reason` and `extra`. The trigger reads transaction-local settings that any session with permission to
write the main row can supply. The interceptor binds the values as parameters. Neither authenticates
the end user. See the trust model in `docs/writing/change-context.md`.

**Capture the database session identity as a second, opt-in column (2026-09-17).** Both writers
omit `db_session_user` from their inserts. PostgreSQL supplies `text not null default session_user`.
This distinguishes a support login from a shared service login. Anyone using the service credentials
gets the same value as the service. A default supplies an omitted value, so direct history writes
with sufficient column privileges can supply their own value.

**Audit protection ([#106](https://github.com/horesse/hindsight-efcore/issues/106)).** Keep the
history contract and public API as they are for this major release. The generated trigger runs as the
invoker. It needs to insert versions and update `valid_to` on earlier versions (D5). The interceptor
issues those writes directly. Both rely on a trusted writing role. Separate ownership and narrow grants
limit accidental damage, but a compromised runtime role can still write history and supply arbitrary
change context. A table owner can disable capture. See the trigger privileges and trust model in
`docs/writing/trigger.md` and `docs/writing/change-context.md`.

Keep independent evidence in the deployment. A hash chain stored alongside the rows shares their
trust boundary. Closing an interval updates a row, retention removes rows (D19), and migrations can
seed history without an application event (D6). A chain over stored rows would need rules for all three.
An application callback would also miss writes from other processes (D4) and could publish a change
before its transaction commits. Use an independent consumer of committed changes when those guarantees
matter. The deployment controls archive retention, signing keys, checkpoint frequency and recovery
after an interrupted export. Revisit an export API when a concrete consumer needs a contract for
commit order, replay and pruning that it cannot get from PostgreSQL.

**Final shape, resolving the two open points below:**

1. **Opt-in, not part of the base column set (D5).** `IsTemporal(t => t.WithDbSessionUser())`
   (`TemporalEntityTypeBuilder<TEntity>.WithDbSessionUser`, gated by the
   `HindsightAnnotationNames.HasDbSessionUser` entity-type annotation) — resolving "base column set or
   opt-in" in favor of opt-in, per the reasoning above: a pooled connection's `session_user` is usually
   one shared service role, not a human identity, so the column is not universally useful and every
   history table should not pay for it by default.
2. **Capture `session_user`.** It usually identifies the login that authenticated the connection.
   `SET ROLE` and `SECURITY DEFINER` functions can change the effective role (`current_user`) while
   preserving the session identity. An initially authenticated superuser can change the latter with
   `SET SESSION AUTHORIZATION`.
3. **The column name is reserved unconditionally**, in `HistoryEntityTypeConvention
   .ValidateReservedColumnNames`'s `reservedColumns` — whether or not a given entity opts in — so a
   source property named `db_session_user` is rejected the same way `reason` or `extra` are, rather than
   working today and breaking silently the day the entity opts in later.
4. **`Version<TEntity>.DbSessionUser`** exposes it to `History<T>()` callers: `string?`, `null` when the
   entity did not opt in (the column does not exist on its history table in that case — there is no
   precedent among the other context columns for a *conditionally present* one, since `changed_by` and
   friends are always on the table and only their per-row *value* is nullable; here the column itself is
   sometimes absent, so `null` on `Version<T>` does double duty for "no provider value" on the base
   columns and "opted out" on this one). `HistoryQueryRootRewriter.WrapInVersion` binds it to
   `EF.Property<string>(h, "db_session_user")` only when the history entity type actually has that
   property, else to a literal `null`, so `History<T>()` never throws for an entity that did not opt in.
5. **Migration generation.** `HindsightMigrationsSqlGenerator.BuildModel`'s `fixedColumns` set (the one
   that tells the Trigger-mode function builder which history columns are *not* mirrored entity columns)
   also excludes `db_session_user` unconditionally, for the same reason as point 3: without it, an
   opted-in entity's trigger function would try to read a `NEW.db_session_user` off the *main* table,
   which does not exist there. An entity newly calling `WithDbSessionUser()` gets an ordinary
   `ALTER TABLE ... ADD COLUMN db_session_user text NOT NULL DEFAULT session_user` in its next migration
   — the same add-column path any other new fixed column would use — and existing rows are backfilled
   with whichever `session_user` ran the migration (PostgreSQL evaluates a non-constant `DEFAULT` once
   per `ALTER TABLE ADD COLUMN`, not per pre-existing row), consistent with D6 treating pre-existing gaps
   as immutable history rather than attempting a retroactive backfill.
6. **Opting back out later does not drop the column.** `AddDbSessionUserColumn` simply stops adding the
   property; the already-generic `RestoreOrphanedColumns` pass (the same one that keeps a removed
   *entity* property's history column alive, D6) sees it missing from the freshly built history entity
   type but present in the previous snapshot, and re-adds it nullable and tagged `Orphaned` — no
   special-casing needed for this column, golden rule 3 holds for free.

**Investigation (spike, not shipped — reverted after confirming the mechanism):** is
`DEFAULT session_user` really "free" — no interceptor or trigger-function code change at all?

Both writers already construct their `INSERT`'s column list *explicitly*, naming only the columns they
know about, rather than relying on `INSERT INTO table VALUES (...)` positional-all-columns form:
- `HistoryRowWriter.TemplateCache.Build` (Interceptor) builds `columns`/`placeholders` from
  `row.VersionedColumns`, then the five context columns (`Writers/HistoryRowWriter.cs`) — nothing else.
- `HistoryTriggerSqlGenerator.CreateFunction`'s `insertColumns` is `model.EntityColumns` plus the fixed
  period/operation/context columns (`Migrations/HistoryTriggerSqlGenerator.cs`) — nothing else.

Neither list is generated from "every column on the history table minus some exclusion set" — it is
built up from what each writer explicitly knows to write. `history_id` is already proof this works:
it's a real `not null` column on every history table (`bigint generated always as identity`, added by
`HistoryEntityTypeConvention.AddSurrogateKey`) that appears in **neither** column list above, and
PostgreSQL fills it in on every physical `INSERT` regardless of writer mode, today, with zero
interceptor/trigger code aware of it. A plain `DEFAULT session_user` column follows the exact same
path: as long as `AddContextColumns` (or a new sibling method) adds it to the history entity type via
`HasDefaultValueSql("session_user")` without adding it to `HistoryRowWriter`'s or
`HistoryTriggerSqlGenerator`'s explicit column-building code, PostgreSQL populates it on every `INSERT`
those statements issue, in both writer modes, including bulk `ExecuteUpdate`/`ExecuteDelete` and raw
SQL under `HistoryWriter.Trigger` (D4) — those go straight through the trigger's own `INSERT`, which is
built the same way. Confirmed empirically against real PostgreSQL: added the column with an `ALTER
TABLE ... ADD COLUMN db_session_user text NOT NULL DEFAULT session_user` after the normal migration,
then exercised an insert/update/delete through `HistoryWriter.Interceptor` and through
`HistoryWriter.Trigger` (including a raw-SQL `UPDATE` bypassing `SaveChanges` entirely) — every
resulting history row had `db_session_user` populated with the connection's actual `session_user`,
with no change to `HistoryRowWriter` or `HistoryTriggerSqlGenerator`. The throwaway spike test that
proved this was removed after confirming the finding; it is not part of the tree.

**No wrinkle found on the "is it free" question** — Npgsql's batched/parameterised `INSERT` (Interceptor
mode) does not enumerate "all columns"; it enumerates exactly the placeholders `HistoryRowWriter` built,
so a column absent from that list is, from Npgsql's point of view, simply not mentioned, and PostgreSQL
applies its `DEFAULT` exactly as it would for any manual `INSERT` that omits a column. Same reasoning
for the trigger's plpgsql `INSERT`.

**What the spike said was *not* free, and how the shipped PR addressed each point:** the column addition
is a real, permanent public-surface and schema change, not just a code-path trick:
- a new entry in `HindsightHistoryColumns.cs` (`DbSessionUser = "db_session_user"`), documented as an
  opt-in fixed column in D5's table;
- `Version<TEntity>.DbSessionUser` (point 4 above) is the new public read-side property; XML doc,
  `PublicAPI.Unshipped.txt` entry, and `docs/querying/history.md` / `docs/writing/change-context.md`
  updated; `HistoryQueryRootRewriter`'s projection binds it conditionally, per point 4;
- the existing DDL Verify snapshot (`TriggerDdlTests`) and every test asserting a history table's exact
  column set needed no change, because none of them opt in — `db_session_user` only appears on a history
  table whose entity calls `WithDbSessionUser()`; the opt-in model-building tests
  (`HistoryEntityTypeConventionTests`) and the writer-mode integration tests (`DbSessionUserTests`, both
  `HistoryWriter` modes plus `ExecuteUpdate`/`ExecuteDelete`/raw SQL under Trigger) cover the new column
  directly instead;
- the migration-generation concern (point 5 above) — existing history tables predating this column need
  `ADD COLUMN ... DEFAULT session_user` when an entity newly opts in — is handled by the ordinary
  add-column differ path; no backfill runs, consistent with D6.

The audit-trail-value question (is a write that bypassed the application's role entirely worth a column
on every history table, given it does not defend against the more likely threat of a legitimate
credential holder abusing them outside the app) is left to each caller: opt-in means the caller who
decides it is worth it pays for it, and the caller who does not is unaffected — the trust-model
docs above (`docs/writing/change-context.md` → Trust model) explain the trade-off either way.

## D17. `Diff` compares two versions in memory, from the model — added 2026-09-25

`db.Diff(older, newer)` returns the versioned properties whose values differ between two versions of
one entity, as `PropertyChange { IProperty Property, object? OldValue, object? NewValue }`. Two
overloads, both extensions on `DbContext` (`HindsightDbContextExtensions`, now `partial`): one over
`Version<TEntity>` for `History<T>()` results, one over plain `TEntity` for `AsOf` / `AllVersions`
snapshots or a loaded current entity.

- **In memory, not in SQL.** The inputs are already-materialized snapshots; comparing them needs only
  the model. A SQL `lag()` window would mean a fourth rewrite in `HistoryQueryRootRewriter` for
  something the caller can do with a list they already hold, and would not help the `AsOf`-vs-now case.
- **The model comes from the `DbContext`.** `Version<TEntity>` is a projection the rewriter builds
  (D12); carrying an `IModel` on it would put metadata into every row and couple the read path to this
  feature. The per-entity plan — versioned properties, key properties — is computed once and cached as
  a runtime annotation (`HindsightAnnotationNames.DiffPlan`).
- **Which properties.** The same selection as the Interceptor writer (`VersionedColumns.Collect`,
  D9): not `Exclude(...)`-d, and mirrored onto the history table, members of table-split complex
  properties and owned references included, leaf by leaf with `PropertyChange.Path`. Period and
  change-context columns are not source properties, so they never appear. Order is `GetProperties()`
  order (key first), then complex properties, then owned references.
- **Equality is the property's `ValueComparer`** (`IReadOnlyProperty.GetValueComparer()`, public API),
  so arrays (`text[]`, `bytea`), collections and converted values compare by content, exactly as change
  tracking does; the key check uses `GetKeyValueComparer()`. Values are read with
  `IPropertyBase.GetGetter()`. No `*.Internal`, no reflection (golden rule 1). Verified on real
  PostgreSQL with both writers for `text[]`, `jsonb`, `bytea` and enum-as-string.
- **Throws rather than guesses (golden rule 2).** Different keys, `older` not strictly before `newer`
  (the `Version` overload; for one entity, two state versions always have strictly increasing
  `ValidFrom`, D3/D5), or a delete tombstone on either side → `ArgumentException`. The tombstone repeats
  the last state's values (D5), so a diff against it would almost always be empty and read as "deleted,
  nothing changed"; the delete is read from `Operation`. `older == null` is "against nothing": every
  versioned property, key included, with a `null` old value.
- **Versioned shadow properties → `NotSupportedException`.** History records them, but the snapshot
  the rewriter reconstructs binds CLR members only (D12 `BuildBindings` skips shadow properties), so a
  change to, say, a shadow foreign key would be invisible and the diff partial. Carrying shadow values
  would need the read side to change; revisit together with it.
- **The no-op update is not hidden.** The Interceptor writer records a version when EF marks a
  versioned property modified with an unchanged value (D3); its diff is empty, and the docs say so.
- **No change-context fields on `PropertyChange`.** Who/when stay on `Version<TEntity>`, so the diff
  adds no third set of names for the same data (D5).
- **Not added:** a helper that turns a whole `History<T>()` sequence into per-version change sets. It
  needs grouping by key and rules around delete / re-insert that callers may want differently; the
  pairwise call covers it in a short loop (`docs/querying/diff.md`). Revisit on demand.

Tests: `VersionDiffTests` in `Hindsight.Tests` (comparison and every rejected argument, on hand-built
versions) and in `Hindsight.IntegrationTests` (both writers, what `History<T>()` returns).

## D18. Time-range operators `FromTo` / `ContainedIn` — implemented 2026-09-25

`queryable.FromTo(from, to)` and `queryable.ContainedIn(from, to)` answer window questions ("every
version valid at some point in Q3", "every version that started and ended inside this period"), next to
`AsOf` (one instant) and `AllVersions` (the whole timeline). Same mechanism as D12: a marker call, the
same `IQueryExpressionInterceptor` hook, root replacement in `HistoryQueryRootRewriter`, the same
projection, `AsNoTracking()`, save-back tag (D7) and every guard (first operator, non-temporal,
`Include`, `AsTracking`, `ExecuteUpdate`/`ExecuteDelete`, TPH, unsupported nested members). The history source is
`AllVersions`' with a range predicate added to its filter:

| operator | SQL | as comparisons |
|---|---|---|
| `FromTo` | `operation <> 3 AND tstzrange(valid_from, valid_to) && tstzrange(@FromUtc, @ToUtc)` | `valid_from < @to AND valid_to > @from` |
| `ContainedIn` | `operation <> 3 AND tstzrange(valid_from, valid_to) <@ tstzrange(@FromUtc, @ToUtc)` | `valid_from >= @from AND valid_to <= @to` |

- **Two operators, no `Between`.** SQL Server's `FROM a TO b` and `BETWEEN a AND b` differ only in
  whether the window's upper bound is inclusive. With half-open periods everywhere (D5) the window is
  half-open too, `[from, to)`, which is exactly `FROM..TO`; `BETWEEN` would be the one closed bound in
  the API, equal to `FromTo(from, to + 1µs)`, and in .NET the name reads as "inclusive at both ends".
  Adding it later is non-breaking if a real need appears.
- **Boundaries follow the range semantics.** A version ending exactly at `from` or starting exactly at
  `to` never overlaps the window; `ContainedIn` includes a version starting at `from` and one ending at
  `to`. `DateTimeOffset.MaxValue` becomes `'infinity'` (Npgsql's default conversion), so it means "no
  upper bound" — the only way the open current version is contained in a window.
- **`from == to` returns nothing; `from > to` throws `ArgumentOutOfRangeException` at the call.**
  `tstzrange(t, t)` is empty and overlaps nothing. SQL Server's `FROM t TO t` instead returns versions
  strictly spanning `t` — a quirk of its comparisons, not a semantic worth copying; `AsOf(t)` is the
  instant query. An empty window computed from data is a legitimate input with a correct empty
  answer, so it does not throw. `from > to` would make PostgreSQL raise "range lower bound must be less
  than or equal to range upper bound" at execution, naming neither the operator nor the argument.
- **Tombstone excluded, as in `AllVersions`**, for the same reason (D12), and one more: the tombstone's
  period is the empty range `[ts, ts)`, and PostgreSQL's `<@` holds for an empty range against *every*
  range. Without `operation <> 3`, `ContainedIn` would return each delete in the window as a
  data-duplicate of the last real version. For `&&` the filter is redundant (an empty range overlaps
  nothing) and kept for one shape.
- **Order `valid_from DESC`**, baked in exactly like `AllVersions`; a caller `OrderBy` replaces it.
- **Written on `tstzrange(valid_from, valid_to)` so the D14 GiST index applies.** Plain column
  comparisons cannot use an expression index. Npgsql does not translate `new NpgsqlRange<DateTimeOffset>(col,
  col)`, so Hindsight maps an internal stub `PeriodRangeFunction.TstzRange(DateTimeOffset, DateTimeOffset)` to the
  built-in function with the public `HasDbFunction(...).HasName("tstzrange").IsBuiltIn()` — registered
  by `PeriodRangeFunctionConvention` (an `IModelInitializedConvention`) on every Hindsight model — and
  applies Npgsql's public `NpgsqlRangeDbFunctionsExtensions.Overlaps` / `ContainedBy`. No EF Core or
  Npgsql `*.Internal` types, no `FromSql`. A function mapping is not part of the migrations model, so it
  adds no DDL and nothing to a model snapshot. `TimeRangeQueryTests` proves the index is *applicable*
  with `EXPLAIN` under `SET LOCAL enable_seqscan = off` (on three rows the planner rightly prefers a
  sequential scan; whether it chooses the index on real data is its call).
- **Parameterised.** Both bounds are member accesses on one captured `RangeParameter` object, not
  `Expression.Constant`, so they reach SQL as `@FromUtc` / `@ToUtc` and every window shares one
  compiled query (as for `AsOf`, D12).
- **No `History<T>` overload.** `db.History<T>().Where(v => v.ValidFrom >= from && v.ValidFrom < to)`
  ("changes made in the window", tombstones included) or an overlap filter on `ValidFrom` / `ValidTo`
  already compose; they compare the columns through the `::timestamptz` cast and do not use the GiST
  index. An indexed `History<T>` window is a separate, additive change if needed.

`AsOf` itself still compiles to `valid_from <= @t AND valid_to > @t`, served by the version index when
the key is filtered; moving it onto `tstzrange(...) @> @t` is a separate decision, not taken here.

Covered by `TimeRangeQueryTests` (Testcontainers: every boundary above, empty window, `MaxValue`,
non-UTC offsets, tombstone exclusion for both operators, composition with `Where`/`Select`/`Count`/
`Concat`/`AsOf`, one SQL text for two windows, no-tracking, save-back guard, composite key, the
`EXPLAIN` test, each guard, and a Verify SQL snapshot per operator) and `TimeRangeOperatorTests`
(unit: argument validation and the `tstzrange` mapping).

## D19. History retention and partitioning — resolved by spike, 2026-09-25

History grew without bound. Two needs: **retention** (remove history older than a cutoff) and
**partitioning** (split a large history table so retention is cheap and queries skip old data). Hard
constraints: nothing is deleted by a migration (golden rule 3); a query must never answer from history
that was removed as if it were complete (golden rule 2); the open version is never removed; no
`*.Internal` (golden rule 1); additive to 1.x.

**Retention is an explicit runtime call, `db.PruneHistoryAsync<T>(olderThan, batchSize, ct)`.** It
deletes the rows whose period *ended* at or before the cutoff — `valid_to <= cutoff`: closed versions
and delete tombstones. The open version (`valid_to = 'infinity'`, D5) never qualifies, so the predicate
itself protects it; `DateTimeOffset.MaxValue` (`<= 'infinity'` would match everything) and a cutoff after
the database's `now()` (history still being written; the horizon would make `AsOf(now)` throw) are
rejected with `ArgumentOutOfRangeException`. Why `AsOf(t)` stays exact for every `t >= cutoff`: any
version valid at `t` has `valid_to > t >= cutoff`, so it is kept — under both writers, including the
D3 clamp, since only `valid_to` is compared. Not an `ExecuteDelete` over `History<T>()`: D7 rejects
bulk operations on historical queries, and that shape could not guarantee the open version survives.
Tombstones go with everything else: an entity deleted before the cutoff leaves no history at all, which
is the correct answer for every instant at or after the horizon, and the only choice that keeps deleted
entities from accumulating forever. The delete is written on `tstzrange(valid_from, valid_to) <@
tstzrange('-infinity', @cutoff) AND valid_to <= @cutoff`, so the D14 GiST index finds the candidates
(the `<@` alone would also match every empty tombstone range; the second test narrows it).

**The retention horizon, and why queries before it throw.** Without a record of the cutoff, `AsOf(t)`
before it would silently answer "did not exist" for pruned entities. Decided shape:

- **Opt-in per entity**, `IsTemporal(t => t.WithRetention())` (`HindsightAnnotationNames.HasRetention`).
  `PruneHistoryAsync` on an entity without it throws `InvalidOperationException`. Opt-in because the
  guard costs a function call per historical query and adds a PL/pgSQL function; everyone else sees no
  migration diff from upgrading Hindsight.
- **Privileges.** PostgreSQL has no separate "create function" privilege: a role with `CREATE` on the
  schema, which the migration needs for the table anyway, creates the function too, and `USAGE` on
  `plpgsql` is granted to `PUBLIC` by default. Only when an administrator revoked that does the function
  fail, with `42501 permission denied for language plpgsql`. Verified against PostgreSQL 14: EF runs the
  migration in one transaction and PostgreSQL DDL is transactional, so the horizon table rolls back with it
  and nothing is half-applied. The failure is loud, at `database update`, and never at query time, so
  Hindsight adds no handling of its own; the docs name the error and the `GRANT` that fixes it. (This is
  unlike the trigger writer, whose `CREATE TRIGGER` needs the separate `TRIGGER` privilege on the table,
  D3.)
- **A metadata table in the EF model**, `hindsight_retention_horizon (history_entity text PK, horizon
  timestamptz NOT NULL)`, a property-bag entity type (`Hindsight#RetentionHorizon`, tagged
  `IsRetentionHorizonTable`) the convention adds once any entity opts in, so the differ creates it in the
  next migration with no raw DDL. Keyed by the history entity's *identity* (D15), which survives table
  renames. Kept in the model once a snapshot has it, even after no entity uses retention any more (never
  dropped, like D6's orphans). No schema of its own: it follows the model's default schema like every
  other table, and a default-schema change moves it with an ordinary `RenameTableOperation`.
- **A guard function**, `hindsight_history_retained(history_entity text, at timestamptz) RETURNS boolean`
  (plpgsql, `STABLE PARALLEL SAFE`), emitted by the D13 decorator right after the table's
  `CreateTableOperation`, and dropped and recreated when the table changes schema (a function is a
  standalone object that `SET SCHEMA` leaves behind). It raises SQLSTATE `HS001` when `at` is before the
  horizon. The rewriter (D12/D18) adds `AND hindsight_history_retained('<identity>', @t)` to `AsOf` (with
  `@t`) and to `FromTo` / `ContainedIn` (with `@from`: any window starting before the horizon may have lost
  versions) for entities with `WithRetention()`. The call has no column argument, so PostgreSQL plans it
  as a **one-time filter**, evaluated once before the scan whether or not any row matches (spike, PG 14
  and 17: `EXPLAIN` shows `One-Time Filter`; `AsOf(t).Where(id == missing)` still raises). If a plan never
  executes the guarded scan at all — a join whose other side is empty, a `LIMIT` satisfied by an earlier
  `Concat` branch — the historical rows could not have changed the answer either, so no wrong result is
  possible. Mapped as a DbFunction (`RetentionGuardFunction`, registered at model initialization like
  D18's `tstzrange`, so the relational type-mapping conventions see it); no `FromSql`, no internals.
- **The error is a `PostgresException` with `SqlState == "HS001"`, not an `InvalidOperationException`.**
  The spike tried wrapping it in an `IDbCommandInterceptor.CommandFailed` override: that works when the
  error arrives with the command, but when it arrives while EF is already reading rows (the second branch
  of a `Concat`), EF raises it from `DbDataReader.Read` and calls no interceptor, so users would get either
  type depending on the plan. One predictable type beats a nicer one some of the time; the message names
  the history entity, the horizon and the instant, and the SQLSTATE is documented.
- **Rejected alternatives:** caching the horizon in .NET (another instance's prune makes the cache stale,
  and stale means wrong); a `COMMENT` on the history table (user tooling overwrites comments); a cast-error
  trick without a function (unreadable error); a marker row in the history table (every reader would have
  to filter it out).
- **Removing `WithRetention()` once a snapshot has it throws** at model build (like removing a key
  property, D6): history may already be pruned, and without the guard `AsOf` before the horizon would
  silently answer from what is left.
- **`AllVersions()` / `History<T>()` are not guarded**: they have no instant to check, and throwing on
  every pruned table would make them useless there. They return the retained history, whose first version
  may be an update; `GetHistoryHorizonAsync<T>()` returns the horizon (`null` if never pruned) so a caller
  can tell. Documented as a known trade-off.

**Order of operations instead of one transaction.** The horizon is recorded first —
`INSERT … ON CONFLICT DO UPDATE SET horizon = GREATEST(old, new)`, so it only moves forward, `WHERE
@cutoff <= now()` — as its own statement, and only then are rows deleted, in batches of `batchSize`
(`DELETE … WHERE history_id IN (SELECT … LIMIT n)`), each its own transaction. One transaction over
millions of rows would mean long lock waits and bloat; with the horizon committed first, a failure
part-way leaves only rows no guarded query can reach, and the next call deletes them. Inside a caller's
transaction every statement joins it and everything rolls back together (that is also how a partition
detach and the horizon are made atomic, below).

**Partitioning is documented SQL, not generated DDL — key `valid_to`.**

- **`valid_to`, not `valid_from`.** With `valid_from`, dropping an old partition would drop the open
  version of an entity created long ago and never updated; retention would still need row deletes, and
  `AsOf(now)` would prune nothing (`valid_from <= t` only excludes future partitions). With `valid_to`,
  every open version sits in a `FROM ('infinity') TO (MAXVALUE)` partition, dropping a partition wholly
  below the cutoff can never take an open version, and `valid_to > @t` prunes every partition that ended
  before `t` (spike: plan-time pruning with Npgsql's bound parameters, `Subplans Removed` for a generic
  plan).
- **Row movement.** Closing a version moves its row out of the current partition (PostgreSQL does it as
  delete + insert: one extra row write per update, no HOT). Both writers close a version only under the
  row lock on the *main* table (D3), so two transactions never race to move the same history row; the
  concurrent-update test passes unchanged on a partitioned table under both writers.
- **Keys and indexes.** A partitioned table's primary key must include the partition key:
  `(history_id, valid_to)`. It stays a surrogate key, so CLAUDE.md's "no unique index on a history table"
  (about entity columns) is not crossed. Identity columns on a partitioned parent work from PostgreSQL 14
  (spike). The D5 version index and the D14 GiST expression index both work as partitioned indexes. The
  D13 trigger and the Interceptor's close-and-insert CTE work unchanged: an `INSERT` into the parent is
  routed, and plpgsql re-resolves the table name after the swap.
- **Why not generated.** EF Core migrations cannot express `PARTITION BY` (it would mean rewriting the
  inner generator's `CREATE TABLE` text), new monthly partitions are a runtime job rather than a
  migration, and converting an existing table is a data migration (golden rule 3). So
  `docs/snippets/PartitionHistory.sql` is the procedure: rename the old table and its indexes aside,
  `CREATE TABLE … (LIKE … INCLUDING DEFAULTS INCLUDING IDENTITY) PARTITION BY RANGE (valid_to)`, a current
  partition, monthly partitions, a `DEFAULT` partition as a safety net, the key and both indexes under
  Hindsight's names, `INSERT … OVERRIDING SYSTEM VALUE`, `setval`. The old table is kept. The integration
  test executes that file verbatim, so the page and the test cannot drift. Retention on a partitioned
  table is `DETACH PARTITION` plus `PruneHistoryAsync(partition upper bound)` in one transaction (the
  horizon and the detach commit together), then `DROP TABLE`.
- **Known gap:** EF renames a primary key by dropping and re-adding it on `history_id` alone, which fails
  loudly on a partitioned table, so renaming a partitioned history table (D15) needs a hand-edited
  migration. Documented.

Covered by `HistoryRetentionTests` (Testcontainers, both writers: `AsOf` identical before and after
pruning at every boundary ± 1 µs from the cutoff on; the open version never pruned; a deleted entity
gone; retained `AllVersions`/`History<T>`; writes after pruning contiguous; `AsOf`/`FromTo`/`ContainedIn`
before the horizon raise `HS001` even with no matching row and inside a `Concat`; no horizon before any
prune; horizon monotonic; per-entity; argument and configuration errors; batching; rollback in a caller
transaction; the delete can use the GiST index; a default-schema move keeps the horizon and the guard
working; Verify snapshots of the DDL and of the guarded `AsOf` SQL), `PartitionedHistoryTests`
(PostgreSQL 14 and 17: the documented conversion keeps every row, both writers keep writing, open
versions live in the current partition, both indexes on the parent, `EXPLAIN` of `AsOf` skips old
partitions, detach + prune in one transaction, concurrent updates stay contiguous) and
`RetentionModelTests` (unit: the table appears only with `WithRetention()`, adding it creates only that
table, removing it throws, the table survives the entity leaving the model, a default-schema move emits
the function's drop and re-create in order).

Revisit if: users need a generated partitioned table (then an annotation such as
`PartitionHistoryByValidTo()` and a decorator rewrite of the history `CREATE TABLE`); `AllVersions()` /
`History<T>()` need to signal truncation in-band; or EF Core gains an interception point for reader
errors, which would allow an `InvalidOperationException` consistently.

## D20. Trigger as the default history writer — planned for a future major release

Make `UseHindsight()` select `HistoryWriter.Trigger` by default. `Trigger` records changes from
`ExecuteUpdate`, `ExecuteDelete`, raw SQL and other processes (D4), and uses PostgreSQL `now()` as
the transaction timestamp (D3). Keep `HistoryWriter.Interceptor` available as an explicit choice
for applications that use `TimeProvider` or whose migration role cannot create functions and triggers.
Implementation is tracked in [#74](https://github.com/horesse/hindsight-efcore/issues/74).

**Why existing databases need a cutover.** A PostgreSQL 17 probe with the current writers found
that changing only `UseHistoryWriter(...)` produces zero migration operations. A Trigger-configured
`SaveChanges` against that schema can commit with no history. Installing the trigger while an
Interceptor instance is still writing can add two versions for one update, because the trigger
writes during the statement and the interceptor writes after it.

**Required migration and startup check.** Before running in Trigger mode, an existing database
without the expected Hindsight triggers must apply an explicit migration that installs them. A
database that already has the expected triggers enabled needs no additional migration. At application
startup in Trigger mode, check the actual PostgreSQL schema. If any temporal table is missing its
expected trigger or has it disabled, fail startup before serving traffic or starting background jobs.
The error identifies the affected tables and tells the operator to apply the trigger migration.
Creating and applying migrations must remain possible before the triggers are installed.

**Cutover with a brief write pause.** Existing deployments can pin
`UseHistoryWriter(HistoryWriter.Interceptor)` before upgrading and schedule the database cutover
separately. When switching an existing database from Interceptor to Trigger, follow these steps.

1. Pause writes to the affected temporal tables from every writer, including background jobs, and
   wait for in-flight write transactions to finish.
2. Apply an explicit, transactional migration that installs the Hindsight functions and triggers
   on the existing tables. Keep existing history rows and their periods intact and skip reseeding.
3. Configure all application writers to use `Trigger`. Start the application and resume writes only
   after the startup check succeeds.

The startup check protects new instances. It cannot stop an Interceptor instance that is already
running, so draining the old writers before installing the triggers is required.

To roll back to `Interceptor`, pause and drain writes again, remove the triggers with a compensating
migration, and confirm the application writer configuration before resuming writes. Use the same
history tables and preserve the versions written during the rollout.

**Before shipping.** Cover startup with missing, disabled and enabled triggers, plus the cutover and
rollback, with Testcontainers. Verify that migrations can run before the startup check passes and
snapshot the migration DDL with Verify. Check the number of versions per change, the continuity of
the half-open periods `[valid_from, valid_to)`, the open version ending at `'infinity'`, and the
delete tombstone. Document the required migration, startup error, write pause, explicit Interceptor
pin and change from `TimeProvider` to `now()` in `docs/reference/upgrading.md` and
`docs/writing/history-writers.md` in the same release as the default change.
