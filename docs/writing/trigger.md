---
order: 20
---

# Trigger writer

`HistoryWriter.Trigger` runs in PostgreSQL on each row inserted, updated or deleted from the main
table. It covers writes from `SaveChanges`, `ExecuteUpdate`, `ExecuteDelete`, raw SQL and other processes.
It is the recommended writer.
<<< @/snippets/GettingStarted.cs#register

## What the migration creates

For every temporal entity, the migration that creates the history table also creates:

- a plpgsql function, `<history_table>_write()`;
- an `AFTER INSERT OR UPDATE OR DELETE … FOR EACH ROW` trigger, `<history_table>_trg`, on the main
  table.

Both are added when the migration is turned into SQL (`dotnet ef database update`,
`dotnet ef migrations script`); they do not appear in the migration's C# file. Use
`dotnet ef migrations script` to review them.

::: details The generated function and trigger for a `policies` table
Exact output from Hindsight's test suite, for a table with `id`, `number`, `premium` and `status`
columns:

<<< @/../tests/Hindsight.IntegrationTests/TriggerDdlTests.Trigger_ddl_has_the_expected_shape.verified.sql
:::

## What it does

| statement | history |
|---|---|
| `INSERT` | opens a version ending at infinity with `operation = 1` |
| `UPDATE` | if no versioned column changed, nothing; otherwise closes the open version and inserts a new one that starts exactly where it ended, `operation = 2` |
| `DELETE` | closes the open version and inserts a tombstone with an empty period, `operation = 3` |

The open version is closed at `GREATEST(now(), valid_from + interval '1 microsecond')`. `now()` is the
transaction's start time, so two transactions racing on one row could otherwise close a version before
it began; the clamp keeps every period strictly positive and the chain contiguous.

Each insert starts at the transaction time unless the same key has a later recorded deletion.
In that case the new version starts at the deletion boundary. Deleting and reinserting a key in
one transaction therefore leaves a single matching version at each boundary.

## Change context

The trigger cannot see your application, so Hindsight hands it the
[change context](/writing/change-context) through transaction-local settings. Once per `SaveChanges`
that writes a temporal entity, it runs:

```sql
SELECT set_config('hindsight.changed_by', @changedBy, true),
       set_config('hindsight.correlation_id', @correlationId, true) /* …and the other three */;
```

and the trigger reads each value back with `current_setting('hindsight.changed_by', true)`.

- A transaction-local setting needs a transaction, so if you have none open, Hindsight opens one for
  that `SaveChanges` and commits it with the data. It only does this when there is a context to push,
  meaning a provider is registered or `WithReason` is active. See [Transactions](/writing/transactions).
- Inside a transaction you opened yourself, Hindsight pushes all five values on every `SaveChanges`,
  empty ones included, so a later save never inherits an earlier one's reason.
- `ExecuteUpdate`, `ExecuteDelete` and raw SQL bypass the provider. They inherit any change context
  already set in their transaction. Otherwise the context columns are `NULL`.
- The push adds one round trip per `SaveChanges`. See the
  [change-context benchmarks](/reference/benchmarks#change-context).

A client with write access can supply the same settings. See the
[trust model](/writing/change-context#trust-model).

## Schema changes

When a later migration adds, removes or renames a column of a temporal entity, it also replaces the
function (`CREATE OR REPLACE FUNCTION`) so that it writes the current set of columns. The trigger
definition itself does not change. See [Evolving a temporal entity](/migrations/schema-evolution).

## Privileges

Use a separate migration role to own the main table, history table and trigger function. It needs
`CREATE` on the schema to create the function. Give the application role schema `USAGE` and only
the operations it needs on the main table. Keep ownership, `TRIGGER`, `TRUNCATE` and schema `CREATE`
away from that role, including through inherited grants and `PUBLIC`. Use trusted schemas in the
[search path](https://www.postgresql.org/docs/17/ddl-schemas.html#DDL-SCHEMAS-PATH).

The generated function runs with the [caller's privileges](https://www.postgresql.org/docs/17/sql-createfunction.html).
For the `policies` example above, a role that inserts, updates and deletes policies needs these
[history table privileges](https://www.postgresql.org/docs/17/ddl-priv.html) even if it never queries history.

| Privilege on `policies_history` | What the trigger uses it for |
|---|---|
| `INSERT` on the versioned columns, period endpoints, operation and five change-context columns | Write a version or a delete marker. PostgreSQL supplies `history_id` and the optional `db_session_user`. |
| `SELECT` on `id`, `valid_from` and `valid_to` | Check the last closed period on insert and calculate closing times on update and delete. Include every key column for a composite key. |
| `UPDATE` on `valid_to` | Close the open version. |

These grants also let the application role insert history directly and change period ends. A
read-only grant on history makes normal trigger writes fail. Test the grants under the runtime login
after each schema change, especially when a migration adds a versioned column.

Give an audit reader `SELECT` on the history it needs. Keep history deletion and partition management
with a separate [retention job](/migrations/retention#pruning). Monitor ownership, grants, trigger
definitions, enabled state and function bodies. Send alerts outside the database. Keep backups under
separate credentials and test restoring the main tables, history and triggers together. See the
[trust model](/writing/change-context#trust-model) for independent evidence.

## Failures

The trigger writes history in the same statement as the change. Either both succeed or the statement
fails and `SaveChanges` throws before EF Core accepts any change, so there is nothing to recover.
