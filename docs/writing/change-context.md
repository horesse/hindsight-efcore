---
order: 40
---

# Change context

The database knows that a row changed. Your application knows who was acting, on behalf of which
request, and why. Hindsight stores that *change context* on every version, in five columns:

| `ChangeContext` member | history column | type |
|---|---|---|
| `ChangedBy` | `changed_by` | `text` |
| `ChangedByName` | `changed_by_name` | `text` |
| `CorrelationId` | `correlation_id` | `text` |
| `Reason` | `reason` | `text` |
| `Extra` | `extra` | `jsonb` |

They are `NULL` until you register a provider.

## Write a provider

Implement `IChangeContextProvider`. This one reads the signed-in user and the current trace id in an
ASP.NET Core application:

<<< @/snippets/ChangeContext.cs#http-provider

- A `null` member leaves its column `NULL`.
- `Extra` is written into the `jsonb` column as is, so it must be valid JSON; serialize it yourself.
- `GetChangeContext` is synchronous: it runs inside `SaveChangesAsync` too, and blocking on an async
  source there would be sync-over-async. Read ambient state; don't call a database or a web service.

## Register it

<<< @/snippets/ChangeContext.cs#register-provider

- The provider is called **once per `SaveChanges`** that writes a temporal entity, never once per row.
- It is resolved from the application's service provider, so it can take dependencies. A type with a
  parameterless constructor is created directly.
- If it throws, `SaveChanges` fails and the whole transaction, including the change, rolls back.
- Hindsight ships no default provider; mapping claims to a user id is your application's decision.

Register the provider as a **singleton** and read per-request state inside `GetChangeContext`, as
above. That works with every kind of context registration; a scoped provider does not (see below).

## A reason for one operation

`WithReason` sets the reason for the saves inside a `using` block, overriding
`ChangeContext.Reason`:

<<< @/snippets/ChangeContext.cs#with-reason

- It works with or without a provider.
- Scopes nest; the innermost one wins.
- It applies to that `DbContext` instance only. A save on another context inside the same block is not
  affected.

## Pooled and factory-created contexts

::: danger Never register the provider as scoped with pooling or a context factory
With `AddDbContextPool`, `AddDbContextFactory` or `AddPooledDbContextFactory`, every context shares
options built once, from the application's root service provider. A scoped provider is then resolved
from the root:

- with scope validation on (ASP.NET Core's Development default), every save throws;
- with it off (the usual Production setting), you silently get one captive instance, and **every
  version is stamped with whatever the first request captured**.
:::

Register a singleton that reads per-request state when it is called. `IHttpContextAccessor` is itself a
singleton backed by `AsyncLocal`, so the provider above needs nothing else:

<<< @/snippets/ChangeContext.cs#register-pooled

Hindsight cannot detect the silent case at runtime; a captive instance and a correctly scoped one look
the same from inside the container. It can only improve the loud case: the exception names the
provider and points here.

## Writes that bypass `SaveChanges`

`ExecuteUpdate`, `ExecuteDelete` and raw SQL never call the provider. The interceptor misses these
writes. The trigger reads whatever change context is in the transaction when the statement runs.
Normally the columns are `NULL`. A previous `SaveChanges` in the same transaction can leave its values
in place until the transaction ends.

## Trust model

A history row can tell you which policy changed and what the application reported about the change.
Whether you can trust the actor and whether you can detect a later edit are separate questions.

| Who can write? | What you can rely on |
|---|---|
| An application that accidentally bypasses `SaveChanges` | An enabled Hindsight trigger covers ordinary row inserts, updates and deletes from other clients too. The interceptor only sees tracked saves. Neither writer records `TRUNCATE`. |
| Someone with the application's database credentials | They can supply any `ChangedBy`, `ChangedByName`, `Reason`, `CorrelationId` or `Extra`. The [permissions the writer needs](/writing/trigger#privileges) also allow direct changes to history. |
| A table owner or a PostgreSQL superuser | They can disable the trigger or alter history. Evidence you need to retain against that threat must leave their control. |

The interceptor sends change context as parameters. The trigger reads transaction-local settings
such as `hindsight.changed_by`. A client with permission to update a policy can set those values too.
If a row names Alice, use its correlation id to look up an independently recorded authorization
event before attributing the change to her. Treat the correlation id itself as a claim.

## Database session user

Enable `WithDbSessionUser()` to distinguish a write from a support login from one made through the
application's pooled login.

<<< @/snippets/Configuration.cs#with-db-session-user

Both writers omit `db_session_user` from their history inserts. PostgreSQL fills the column from
`DEFAULT session_user`. For example, a row with `ChangedBy = "alice"` and `DbSessionUser = "api"`
records the application's claim about Alice and the database session identity `api`. Anyone using
the same login gets the same default.

- `SET ROLE` changes the effective role (`current_user`) and leaves `session_user` alone. A session
  authenticated as a superuser can [change its session identity](https://www.postgresql.org/docs/17/sql-set-session-authorization.html).
- Setting `hindsight.changed_by` leaves the default alone. A role with permission to supply
  `db_session_user` on a direct history insert or update can still choose the stored value.
- Adding the column to an existing history table gives old rows the migration session's identity.
  The same applies to initial versions seeded by a migration. Those values identify the migration
  session. The original login cannot be recovered from them.
- `Version<T>.DbSessionUser` returns `null` for an entity that has not opted in. The opted-in column
  is `text not null`. See [D16](/reference/design) for the mapping.

## Keeping independent evidence

If a database administrator is in your threat model, send committed changes to a separately
administered, append-only archive. Give the collector its own credentials. Track its last confirmed
position, alert on gaps and lag, and reconcile the archive with the database after a restore.
Export before [pruning history](/migrations/retention#pruning) and record approved cutoffs separately.

A signed checkpoint binds a digest of archived events to a known position. A chain of
hashes stored only with the history shares the same permissions and backup policy as the rows.
Keep the signing key and the last accepted checkpoint outside the database administrator's control.
Changes since that checkpoint remain unverified. A valid signature says nothing about an event
omitted before capture or an incorrect `ChangedBy`. If the signing key is compromised, rely on
independently retained evidence to establish which checkpoints you can still trust.
