# ADO.NET support

`Cassie` implements the standard ADO.NET connection, command, parameter, reader,
transaction, and data source APIs for Cassie's pgwire interface. It targets
Cassie's documented SQL and type contract; it is not a general PostgreSQL
replacement.

## Connections

Create a `CassieDataSource` for a shared connection string, or create a
`CassieConnection` directly. Data source connections are caller-owned. Disposing
the data source stops new connections; it leaves existing connections, shared
connection pools, and its optional `ILoggerFactory` alone.

TLS certificate and host-name validation are on by default. Set
`SSL Root Certificate` when using a private CA. `SSL Mode=Prefer` allows a
cleartext fallback if the server declines TLS; `SSL Mode=Disable` opts out.
Cassie's current authentication contract uses a cleartext password inside the
TLS connection; SCRAM is not supported.

When Cassie rejects startup at capacity, it can return `53300`. The provider
exposes a transient `CassieException` for this case with static passwords and
password providers. Callback-path error details remain redacted.

Pooling is on by default. `Maximum Pool Size` defaults to 100. Returned sessions
are reset with `DISCARD ALL`; set `Pooling=false` to disable pooling. `Options`
passes startup settings such as `-c TimeZone=UTC` to Cassie.

`ChangeDatabase` reconnects with a different startup database and requires an
open connection with no active reader or transaction. When the database is
omitted, the username is used as the startup database.

The `CassieDataSource(connectionString, timeProvider)` and
`CassieConnection(timeProvider)` constructors accept a clock for open and
command deadlines, pool lifetimes, and recovery. The default is
`TimeProvider.System`. Connections with the same settings share a pool when
they use the same clock instance.

### Connection string keywords

Keywords are case-insensitive. An unrecognized keyword, or a value outside the
allowed range, fails when the connection opens rather than being ignored.

| Keyword | Default | Meaning |
| --- | --- | --- |
| `Host` | `localhost` | Server host name or address. |
| `Port` | `5432` | Server port, 1 to 65535. |
| `Database` | the user name | Startup database. |
| `Username` | none (required) | User name. |
| `Password` | empty | Password. |
| `SSL Mode` | `Require` | `Require`, `Prefer`, or `Disable`. |
| `SSL Root Certificate` | empty | Path to a PEM bundle of trusted roots; empty uses platform trust. |
| `Timeout` | `15` | Seconds allowed to open a connection; 0 disables the limit. |
| `Command Timeout` | `30` | Default command timeout in seconds; 0 disables it. |
| `Application Name` | `Cassie .NET` | Client application name reported to the server. |
| `Options` | empty | Startup options, such as `-c TimeZone=UTC`. |
| `Protocol Version` | `3.0` | Requires pgwire 3.0 or 3.2. With a server that supports 3.2, selecting it enables the server's longer cancellation keys. An explicit request for 3.2 fails if the server selects a lower version. |
| `Trace Context` | `false` | Propagates W3C trace context on supported query paths. |
| `Include Query Text` | `false` | Adds sanitized SQL text to sampled spans for individual parameterized commands. |
| `Pooling` | `true` | Whether physical connections are pooled. |
| `Maximum Pool Size` | `100` | Physical connections per pool, 1 to 1000. |
| `Connection Idle Lifetime` | `300` | Seconds an idle pooled session is kept; 0 disables the limit. |
| `Connection Lifetime` | `0` | Maximum age of a pooled session in seconds; 0 disables the limit. |
| `Fetch Size` | `128` | Rows requested per portal fetch for extended queries. |

Time values accept 0 to 2147483 seconds. Connections that use identical settings
share one pool for the process. `CassieConnection.ClearPool` and
`CassieConnection.ClearAllPools` close idle pooled sessions. `CassieConnectionStringBuilder.ValidateKeywords`
runs the same keyword and range checks without opening a connection.

## Commands and readers

Use `CassieCommand` with text commands and bound input parameters. Stored
procedures use `CommandType.StoredProcedure`; the provider quotes the procedure
name and sends positional input values in a `CALL`. Output parameters and result
rows from a procedure body are not part of Cassie's contract.

The provider's own types are available without casts: `connection.CreateCommand()`
returns a `CassieCommand`, `command.Parameters` is a `CassieParameterCollection`,
and `command.Connection`, `command.Transaction`, `connection.BeginTransaction()`,
and `connection.CreateBatch()` are typed the same way. Assigning a connection or
transaction from another provider through the base-class properties throws
`InvalidCastException`. `DbProviderFactories.GetFactory(connection)` returns
`CassieProviderFactory.Instance`.

`Prepare` and `PrepareAsync` register a server statement for reuse. Changing SQL,
parameter types, or the underlying server session triggers re-preparation.
`BinaryResults` requests binary results where the provider has a matching codec;
results use text format by default.

Parameter values are sent in binary when the provider has a binary codec for the
type and in text otherwise. `CassieParameter.ParameterFormat` overrides that
choice for one parameter: `Auto` (the default), `Text`, or `Binary`. Requesting
`Binary` for a type without a binary codec fails before anything is sent.

Async connection, command, reader, transaction, and COPY methods support
cancellation. The reader drains results when it closes so the connection can be
reused. Extended queries fetch up to 128 rows per portal request by default.
Paged `RETURNING` reports the complete mutation count after the reader drains.
A zero-column result can still have rows. `GetStream`
and `GetTextReader` wrap values already buffered for the current row; they do not
stream individual fields directly from the socket.

`GetSchema`, `GetSchemaAsync`, `GetSchemaTable`, and `GetColumnSchema` expose the
metadata Cassie reports. Base-table origin, nullability, and key constraints
remain unknown when they are absent from the server's row description.

## Transactions

`BeginTransaction` and `BeginTransactionAsync` use `READ COMMITTED` by default.
`IsolationLevel.RepeatableRead` and `IsolationLevel.Snapshot` both select
Cassie's `REPEATABLE READ` isolation. Other levels throw
`NotSupportedException`. A connection has at most one active transaction.
A command that names a transaction must name the connection's active one.

Savepoints are supported (`SupportsSavepoints` is `true`) through `Save`,
`Rollback(name)`, and `Release`, with async counterparts. `Commit` and
`CommitAsync` throw `CassieException` if the server reports a rollback.
Disposal gives an active transaction five seconds to roll back. If a reader
owns the connection or the server cannot confirm rollback, disposal closes the
physical connection. Returning a pooled connection also rolls back any active
transaction before reuse. `Connection` returns `null` once the transaction ends
or the connection closes.

Cassie's buffered write policy acknowledges commit before a synchronous
durability fence. Keep projection writes and their Cassie checkpoint in the
same transaction. Recover from the stored checkpoint and retain the upstream
events needed to replay after recovery. [Cassie write recovery contract](https://github.com/cntryl/cassie/blob/main/docs/sql-replayable-transaction-contract.md#durability-and-recovery)

### Recovering from failed writes

Use `CassieException.Kind` for the SQLSTATE category and
`CassieException.Outcome` for the dispatch or completion evidence.
`IsTransient` indicates a fault that may clear. Replay depends on the outcome
and your application's idempotency.

| Evidence | Recovery |
| --- | --- |
| `RejectedBeforeDispatch` during startup, such as capacity SQLSTATE `53300` | Apply a bounded backoff before opening a connection again. This connection dispatched no SQL. |
| `StatementFailed` with `40001` or `40P01` | Roll back any remaining transaction, then retry the entire unit of work from a fresh view if its external effects permit replay. |
| Cancellation, `57014`, or a timeout | Honor the caller's cancellation or deadline. Check the transaction outcome and roll back an active failed transaction before reusing it. A synchronized, acknowledged session can be reused. |
| Protocol violation `08P01` | Diagnose the protocol error. Confirm any preceding writes before retrying. |
| `Unconfirmed`, including `08007`, `40003`, or storage failure `58030` | Reconcile with application state before resubmitting writes. Storage recovery may be required before reads can establish what happened. |

After `CommitAsync` or `RollbackAsync` throws, check
`CassieTransaction.Outcome` on the existing transaction object:

- `Active` means the transaction is still associated with the connection.
  A token canceled before sending COMMIT leaves the transaction active.
- `Committed` requires Cassie's COMMIT tag and idle ReadyForQuery. A caller
  cancellation may still be reported if it races this acknowledgement.
- `RolledBack` means rollback was acknowledged, or Cassie rejected the commit
  with a transaction conflict and returned to idle.
- `Unconfirmed` means the driver lacks enough evidence. Losing the session
  after sending COMMIT can leave the write durable even when the call throws
  an I/O or cancellation exception. A COMMIT tag without idle ReadyForQuery
  is also unconfirmed.

For a projector, use a fresh connection after recovery and read the checkpoint
that was written in the same transaction as the projection. If the checkpoint
already covers the attempted events, advance from that position. Otherwise,
resume from the durable checkpoint. Use the equivalent idempotency record for
other writes. A lost reply from an autocommit write also requires reconciliation
when its dispatch is uncertain. The driver performs no automatic write replay.

## Contract details

The provider follows the documented `System.Data.Common` contracts. These are the
points where callers most often depend on exact behavior.

- **Synchronous members do real blocking I/O.** `Open`, `Close`, `ExecuteReader`,
  `Read`, `NextResult`, `Prepare`, and the transaction methods run on the calling
  thread and do not wait on the thread pool. A blocking call cannot observe a
  cancellation token, so a timeout or `Cancel` during a synchronous call closes
  the connection underneath it; the call then fails with the timeout or
  cancellation error.
- **Reader buffering.** The default reader buffers a row and decodes fields on
  demand. `CommandBehavior.SequentialAccess` consumes fields in order directly
  from the connection. `GetStream` and `GetBytes` stream `bytea`. `GetTextReader`
  and `GetChars` stream textual fields sent as UTF-8. `GetValue` materializes
  the selected field, as does querying a text field's character count with
  `GetChars` and a null buffer. After opening a text reader, use it for
  the rest of that field. Advancing skips unread data and invalidates
  older field streams. Canceling an in-progress field read can close the
  physical connection to preserve wire synchronization.
- **Column ordinals.** A getter called with an ordinal outside the result throws
  `IndexOutOfRangeException`, as ADO.NET specifies. Getters throw
  `InvalidOperationException` when the reader is closed or not positioned on a
  row, and when `CommandBehavior.SequentialAccess` columns are read out of order.
- **Column names.** `GetOrdinal` matches the exact name first and then ignores
  case. An unknown name throws `IndexOutOfRangeException` naming the column, as
  ADO.NET specifies.
- **Typed getters convert leniently.** `GetInt32` on a text column parses the
  text. A value that cannot be converted throws `FormatException` or
  `OverflowException` rather than `InvalidCastException`.
- **`GetSchemaTable`** returns `null` when the current statement produced no result
  set, and throws `InvalidOperationException` once the reader is closed.
- **Parameters.** `CassieParameter.DbType` defaults to `DbType.Object`, which means
  "infer the type from the value"; ADO.NET documents `String` as the default. An
  index outside the collection throws `IndexOutOfRangeException`, and so does
  reading, assigning, or removing a parameter by a name that is not in the
  collection. Parameters are input-only.
- **`RecordsAffected`** is -1 for statements that report no row count, and the sum
  of the counts otherwise.
- **Not supported:** output parameters, XML parameters,
  `System.Transactions` enlistment, `CommandBehavior.KeyInfo`, and
  `CommandBehavior.SchemaOnly` for batches. Cassie currently omits result column
  origins on pgwire, so `KeyInfo` throws `NotSupportedException` before running
  the command. Use the database catalogs when you need a table's key definitions.

## Batches

`CassieBatch` (`connection.CreateBatch()`, `CassieProviderFactory.CreateBatch()`,
or `CassieDataSource.CreateBatch()`) runs several commands in one network round
trip. Each command is sent as Parse, Bind, Describe, and Execute, and one Sync
ends the pipeline, so the batch is written once and the responses are read
afterwards. Parameters bind as they do for `CassieCommand`. Batch commands are
not paged: each streams its whole result.

```csharp
await using CassieBatch batch = new(connection, transaction);
batch.BatchCommands.Add("INSERT INTO ledger (name) VALUES (@name)")
    .Parameters.Add(new CassieParameter { ParameterName = "name", Value = "alpha" });
batch.BatchCommands.Add("SELECT count(*) FROM ledger");
await using DbDataReader reader = await batch.ExecuteReaderAsync();
do { while (await reader.ReadAsync()) { /* rows of this command */ } }
while (await reader.NextResultAsync());
```

- `ExecuteReader` yields one result per command that returns a result set, in
  order. Commands that return none, such as `INSERT`, are skipped, exactly as
  for a multi-statement `CassieCommand`; their row counts are on each
  `CassieBatchCommand`. `reader.RecordsAffected` is the sum.
  `ExecuteNonQuery` returns that sum. `ExecuteScalar` returns the first column of
  the first row of the first result that has columns; the rest of the batch still
  runs and is read.
- `CassieBatchCommand.RecordsAffected` is set per command as the server reports
  it: the row count, or -1 for a completed statement without one such as
  `SELECT`. It is 0 for a command that affected no rows, failed, or was skipped.
- Every parameter of every command is validated and encoded before anything is
  sent (and before a connectionless batch opens a connection), so a bad parameter
  fails without closing the connection or its transaction.
- With one Sync, the server skips the commands after the first error. That error
  is thrown as `CassieException` when the reader reaches the failing command (or
  from the `Execute` method), after the response has been read to
  ReadyForQuery, so the connection stays usable. `CassieException.BatchCommand`
  is the command that failed. Commands that completed before
  the failure keep their `RecordsAffected`; the failing and skipped commands
  report 0. Outside an explicit transaction the server may treat the pipeline as one
  implicit transaction and undo the completed commands, so use a transaction
  when the commands must succeed or fail together.
- `Timeout`, `Cancel`, and cancellation tokens work as for commands and cover the
  whole batch. Synchronous members use blocking I/O on the calling thread.
- `Prepare` and `PrepareAsync` validate the batch (connection, transaction, and
  parameter binding) and then prepare each command as a server statement. Later
  executions bind to those statements instead of parsing the SQL again, and a
  command is prepared again when its SQL, parameter types, or session changes.
  Disposing the batch closes the statements. A batch from a data source is only
  validated, because each execution uses a new connection.
- A batch from a `DbDataSource` has no connection: each execution opens a pooled
  connection and closes it when the reader is closed. It cannot take a
  transaction. `CommandBehavior.SchemaOnly` is not supported for batches.

## Observability

The provider reports through the standard .NET diagnostics types, all named
`Cntryl.Cassie` (`CassieDiagnostics.Name`).

- **Tracing.** `CassieDiagnostics.ActivitySource` starts a client activity named
  `cassie.<operation>` for connection and batch operations. SQL operations use
  `<operation> <collection>` where the collection can be inferred safely, for example
  `SELECT ledger`. Activities carry `db.system.name=cassie`, `db.operation.name`,
  `db.collection.name`, a structural `db.query.summary`, the database namespace,
  and server address and port where available. The namespace includes the
  schema when one is explicit in a single relation. Query spans include the number
  of received rows. Failed operations record the SQLSTATE when available
  and use it as the error type.
  Transaction begin, commit, and rollback spans include the effective isolation
  in `cassie.transaction.isolation_level`.
- **Metrics.** `CassieDiagnostics.Meter` publishes the counter
  `cassie.client.operations` and the histogram `cassie.client.operation.duration`
  (milliseconds), plus `db.client.operation.duration` (seconds). Legacy provider metrics
  and semantic-convention tags include `db.system`, `db.operation`, `db.system.name`,
  `db.operation.name`, and `outcome` (`success` or `error`).
  Pool instruments report `db.client.connection.count` (idle and used slots),
  `db.client.connection.max`, and `db.client.connection.wait_time` in seconds.
- **Logging.** Set `CassieConnection.LoggerFactory` or
  `CassieDataSource.LoggerFactory` to receive connection opened and closed events
  at Information and operation failures at Warning.

Parameter values, credentials, and server error details are excluded from
activities, metrics, and logs. Span attributes and summaries can contain
database, schema, table, and graph identifiers. SQL text is off by default.
`Include Query Text=true` enables `db.query.text` for individual commands that
use bound parameters. The provider replaces placeholders and SQL literals
with `?`, removes comments, masks quoted identifiers in the text, and omits
text it cannot sanitize safely. Keep sensitive data in parameters and use
static identifiers. Query text is only a span attribute.

Use `AddCassieInstrumentation()` on the tracer and meter builders with
[Cntryl.Cassie.DependencyInjection](../src/Cassie.DependencyInjection/README.md).
For direct registration, pass `CassieDiagnostics.Name` to `AddSource` and
`AddMeter`. Enable `Trace Context=true` to
join the server span to the current W3C trace. Standalone Simple Query uses a
leading trace comment. Extended execution sends its parent only when Cassie
announces support for the prepared-query carrier at startup. Each command in
an opted-in batch uses the batch's client span as its parent.

## Values and COPY

The provider uses binary parameters when a matching codec exists and otherwise
uses text. Supported values include common scalar types, UUID, date/time types,
network and MAC addresses, bit strings, intervals, LSNs, vectors, and registered
arrays. `CassieNumeric` preserves exact `NUMERIC` values. `CassieArray` preserves
PostgreSQL array rank, dimensions, lower bounds, and element type for binary
results; text-format array results remain strings. See the type and value
contracts in the tests for detailed mappings and edge cases.

`CopyFromAsync` and `CopyToAsync` stream raw `COPY` data, including PostgreSQL
binary data on server-supported types and COPY forms. Select `FORMAT BINARY` in
the SQL and pass a stream of already encoded binary rows to `CopyFromAsync`.
The SDK forwards the bytes. The caller supplies the binary header, field
encodings, and trailer when writing data. COPY does not accept command
parameters. The provider also supports `DbDataAdapter` table filling;
`Update` requires caller-supplied modification commands and uses reflection-based
ADO.NET behavior that may need trimming annotations.

### Bulk load typed rows

`BulkCopyAsync` accepts an `IEnumerable<T>` or `IAsyncEnumerable<T>`. Pair
each destination column name with a value selector. The provider looks up
the column types, writes binary COPY framing, and pulls rows as needed.
Each value's CLR type must be supported by the destination codec.

```csharp
var loaded = await connection.BulkCopyAsync(
    "public.events",
    events,
    [
        ("id", static item => item.Id),
        ("event_type", static item => item.EventType)
    ],
    cancellationToken);
```

For a `DataTable`, the overload uses its column names and current field values.
Deleted rows are skipped. Both `null` and `DBNull.Value` become SQL NULL.

```csharp
var loaded = await connection.BulkCopyAsync("public.events", dataTable, cancellationToken);
```

Each call uses one COPY statement and the connection's active transaction when
present. The target schema must stay stable during a load. Cassie applies its
server-side COPY input limits even though the SDK streams the source.
Async sources receive the COPY cancellation token. A source and its cleanup
must cooperate with cancellation for the provider to retire COPY promptly.

## Product scope

Cassie is a single-node read-model database. Its supported SQL, type, catalog,
and client workflows follow the Cassie product contract. Distributed SQL, native
PostgreSQL extension loading, general stored-program execution, triggers,
replication, and unsupported PostgreSQL forms are outside that contract.

`CassieDiagnostics.ActivitySource` and `CassieDiagnostics.Meter` publish
connection, query, and streaming COPY activity and duration data. Setting
`CassieConnection.LoggerFactory` enables lifecycle and failure logs; logs omit
SQL text, parameter values, credentials, and server error details.

For vectors, REST administration, and authenticated session setup, see the
[REST guide](rest-client.md). For runnable integration-test configuration, see
the [live test setup](../test/Cassie.Tests/Live/README.md).

## API stability

The public API is locked. Every public type and member of `Cntryl.Cassie` and
`Cntryl.Cassie.DependencyInjection` is listed in `PublicAPI.Shipped.txt` next to
its project, and the build fails if the code and the list disagree. Adding to
the API means adding the new member to `PublicAPI.Unshipped.txt` in the same
change; removing or altering a listed member is a breaking change and shows up
as an edit to the shipped list.
