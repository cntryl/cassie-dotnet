# ADO.NET support

Use `Cntryl.Cassie` for ADO.NET connections, commands, readers, transactions,
batches, and COPY over pgwire. The [Cassie feature contract](https://github.com/cntryl/cassie/blob/main/docs/feature-support.md)
defines the SQL, types, and catalog behavior available to the client.

## Connections

Share a `CassieDataSource` across the application and dispose each connection
after use. Disposing the data source prevents new connections. Callers own
open connections and the logger factory. Physical pools are shared by
connection settings, clock instance, and password-provider identity. A
returned session is reset with `DISCARD ALL`. Use `CassieConnection.ClearPool`
or `ClearAllPools` to close idle sessions.

TLS and certificate hostname validation are enabled by default. Set
`SSL Root Certificate` for a private CA. `SSL Mode=Prefer` permits plaintext
when the server declines TLS. TLS protects Cassie's cleartext password
handshake. SCRAM is unsupported.

Omit `Password` and construct a
`CassieDataSource(connectionString, TimeProvider.System, passwordProvider)`
for short-lived credentials such as Cassie AWS IAM tokens. The callback accepts
the open cancellation token and can run concurrently for new physical
connections. Pool reuse skips it. Use verified TLS with the callback.
Startup capacity rejection `53300` is a transient `CassieException`;
credential callbacks keep error details redacted.

`CassieDataSource(connectionString, timeProvider)` sets the clock for deadlines
and pool lifetimes. `ChangeDatabase` reconnects with a different startup
database. It requires an open connection with no active reader or transaction.

### Connection string keywords

Keywords are case-insensitive. `CassieConnectionStringBuilder.ValidateKeywords()`
checks keyword names. The builder's typed properties validate values.

| Keyword | Default | Meaning |
| --- | --- | --- |
| `Host` | `localhost` | Server host name or address. |
| `Port` | `5432` | Server port, 1–65,535. |
| `Username` | Required | Login name. |
| `Database` | User name | Startup database. |
| `Password` | Empty | Login password. |
| `SSL Mode` | `Require` | `Require`, `Prefer`, or `Disable`. |
| `SSL Root Certificate` | Platform trust | PEM bundle of trusted roots. |
| `Timeout` | `15` | Open deadline in seconds. Zero disables the deadline. |
| `Command Timeout` | `30` | Default command deadline in seconds. Zero disables the deadline. |
| `Application Name` | `Cassie .NET` | Application name reported at startup. |
| `Options` | Empty | Startup options such as `-c TimeZone=UTC`. |
| `Protocol Version` | `3.0` | Explicitly select pgwire `3.0` or `3.2`. A requested `3.2` must be negotiated successfully. |
| `Trace Context` | `true` | Forward W3C trace context with each statement, so server spans join the caller's trace. |
| `Include Query Text` | `false` | Add sanitized text to sampled spans for eligible parameterized commands. |
| `Pooling` | `true` | Reuse physical connections. |
| `Maximum Pool Size` | `100` | Physical connections per pool, 1–1,000. |
| `Connection Idle Lifetime` | `300` | Idle seconds before eviction. Zero disables the limit. |
| `Connection Lifetime` | `0` | Maximum physical session age in seconds. Zero disables the limit. |
| `Fetch Size` | `128` | Rows requested per portal fetch for extended queries. |

Time settings accept 0–2,147,483 seconds. Pgwire 3.2 enables longer server
cancellation keys.

## Commands and readers

Use `CassieCommand` with SQL and bound input parameters. With
`CommandType.StoredProcedure`, the driver quotes the procedure name and sends
positional inputs in `CALL`. Cassie's limited `CALL` workflow provides command
metadata. Output parameters and procedure body result rows are unsupported.

Bind a named value in one call. Null and `DBNull` bind SQL `NULL`. A list binds
as an array, so use `= ANY` instead of building an `IN` list.

```csharp
await using CassieCommand command = new("SELECT * FROM items WHERE owner = @owner AND id = ANY(@ids)", connection);
command.Parameters.AddWithValue("owner", owner);
command.Parameters.AddWithValue("ids", ids);
```

`AddWithValue` also works through `DbCommand` when you import
`Cntryl.Cassie.Commands`. An enum binds as its name unless the parameter's
`DbType` or `PostgresTypeOid` is an integer type.

`Prepare` and `PrepareAsync` register a reusable server statement. Changing
the SQL, parameter types, or physical session causes re-preparation.
`DbProviderFactories.GetFactory(connection)` returns
`CassieProviderFactory.Instance`, which creates typed commands, parameters,
connections, and batches.

### Wire formats

Results use text by default. `BinaryResults=true` requests binary for **every
result column**. Each returned type needs a binary result codec supported by
both Cassie and the provider. Use text results for a query that includes a
text-only type such as anonymous `record`.

Parameter format is independent of result format. `CassieParameter.ParameterFormat`
defaults to `Auto`, which selects a binary codec when available and text
otherwise. Use `Text` or `Binary` to override one parameter. An unsupported
explicit binary format fails before the request is sent.

### Reader behavior

- The default reader buffers a row and decodes fields on demand.
  `CommandBehavior.SequentialAccess` reads fields in order from the connection.
  `GetStream` and `GetBytes` stream `bytea`. `GetTextReader` and `GetChars`
  stream supported text columns sent as UTF-8. `GetValue` materializes the selected field, as
  does a `GetChars` call with a null buffer to get the character count.
- After opening a text reader, use it for the rest of the field. Advancing
  skips unread field data and invalidates earlier streams. Canceling an active
  field read can close the physical connection to preserve wire alignment.
- Closing a reader drains remaining results for reuse when the wire state
  permits it. Extended queries page results by portal. Paged `RETURNING`
  exposes the total mutation count after the reader drains. A result can
  contain rows with zero columns.
- `GetSchema`, `GetSchemaAsync`, `GetSchemaTable`, and `GetColumnSchema` expose
  available catalog and wire metadata. `KeyInfo` throws
  `NotSupportedException` before dispatch because Cassie omits column origins.
  Use the catalogs for a specific table's key definitions.

Synchronous methods use blocking I/O on the calling thread. Canceling or timing
out a blocking operation can close its physical session. Async connection,
command, reader, transaction, and COPY methods accept cancellation tokens.

### Contract details

- `GetOrdinal` tries an exact name match, then a case-insensitive match.
  An unknown name or out-of-range ordinal throws `IndexOutOfRangeException`.
  An out-of-order sequential read, closed reader, or missing current row throws
  `InvalidOperationException`.
- A typed getter can convert a text value. For example, `GetInt32` parses a
  text integer and reports a malformed or overflowing value as
  `FormatException` or `OverflowException`.
- `GetFieldValue<T>` returns null for a `NULL` field when `T` is a nullable value
  type such as `decimal?`. Any other type throws `InvalidCastException`,
  including `string`, so check `IsDBNull` first.
- `GetFieldValue<T>` converts numbers and `Guid` as the matching typed getter
  does.
- `GetSchemaTable` returns null when there is no result set and throws
  `InvalidOperationException` after close.
- `CassieParameter.DbType` defaults to `DbType.Object` to infer the type from the
  value. Parameter collection names and indexes outside the collection throw
  `IndexOutOfRangeException`.
- `RecordsAffected` sums reported row counts or returns -1 when the statements
  provide none.
- Output parameters, XML parameters, and `System.Transactions` enlistment are
  unsupported.

## Transactions

`BeginTransaction` defaults to `READ COMMITTED`. Both
`IsolationLevel.RepeatableRead` and `IsolationLevel.Snapshot` select
`REPEATABLE READ`. Other levels throw `NotSupportedException`. A connection
allows one active transaction. A command with a transaction must use that
connection's active transaction.

Use `Save`, `Rollback(name)`, and `Release` for savepoints. `Commit` reports
an acknowledged rollback as a `CassieException`. Disposal gives an active
transaction five seconds to roll back. If a reader owns the connection or
rollback cannot be confirmed, the driver closes the physical session. Returning
a pooled session rolls back any active transaction. The transaction's
`Connection` becomes null when the transaction ends or the connection closes.

### Recovering from failed writes

Use `CassieException.Kind` for the SQLSTATE category and
`CassieException.Outcome` for dispatch or completion evidence.
`IsTransient` indicates a fault that may clear. Replay depends on the outcome
and your application's idempotency.

| Evidence | Recovery |
| --- | --- |
| Startup `RejectedBeforeDispatch`, such as `53300` | Back off before opening another connection. The rejected connection dispatched no SQL. |
| Statement failure `40001` or `40P01` | Roll back any active transaction and retry the entire unit from a fresh view if its external effects allow it. |
| Cancellation, `57014`, or timeout | Honor the cancellation or deadline. Check the transaction outcome and roll back an active failed transaction before reuse. |
| Protocol violation `08P01` | Diagnose the protocol error and confirm preceding writes before retrying. |
| Unconfirmed outcome `08007`, `40003`, or storage error `58030` | Reconcile application state before resubmitting. Storage may need recovery first. |

After a commit or rollback error, read `CassieTransaction.Outcome` on the
existing transaction handle.

- `Active` means the transaction remains associated with the connection.
  Cancellation before COMMIT leaves it active.
- `Committed` requires the COMMIT tag and idle ReadyForQuery. Caller
  cancellation can still be reported if it races that acknowledgement.
- `RolledBack` means Cassie acknowledged rollback or rejected COMMIT with a
  transaction conflict and returned to idle.
- `Unconfirmed` means the driver lacks completion evidence. A lost or partial
  reply after COMMIT leaves the write outcome unresolved.

Cassie's buffered write policy acknowledges commit before a synchronous
durability fence. Write projector mutations and their checkpoint together, and
retain the upstream events. After an uncertain write, recover and read the
durable checkpoint or idempotency record before replaying. This also applies
to autocommit writes whose reply was lost. Replay is application-managed.
[Cassie write recovery contract](https://github.com/cntryl/cassie/blob/main/docs/sql-replayable-transaction-contract.md#durability-and-recovery)

## Batches

`CassieBatch` pipelines Parse, Bind, Describe, and Execute for each command
and ends with one Sync. Batch results stream without portal paging. The driver
validates and encodes parameters before sending the batch or opening a
connection for a connectionless batch.

```csharp
await using CassieBatch batch = new(connection, transaction);
batch.BatchCommands.Add("INSERT INTO ledger (name) VALUES (@name)")
    .Parameters.AddWithValue("name", "alpha");
batch.BatchCommands.Add("SELECT count(*) FROM ledger");
await using DbDataReader reader = await batch.ExecuteReaderAsync();
do { while (await reader.ReadAsync()) { /* consume rows */ } }
while (await reader.NextResultAsync());
```

- Readers expose result sets in command order and skip commands with no
  result set. `ExecuteNonQuery` sums row counts. `ExecuteScalar` returns the
  first field of the first row of the first result with columns and drains
  the rest of the batch.
- `CassieBatchCommand.RecordsAffected` reflects the command tag. A completed
  statement without a row count reports -1. Failed or skipped commands
  report 0.
- The server skips commands after the first error. `CassieException.BatchCommand`
  identifies the failed command. The connection can be reused after the reader
  recovers to ReadyForQuery. Earlier reported counts can precede rollback
  of an implicit transaction. Use an explicit transaction to control atomicity.
- `Prepare` prepares each statement on the assigned connection. SQL, parameter
  type, or session changes trigger re-preparation, and disposal releases the
  statements. For a data-source batch, `Prepare` only validates because execution
  opens its own connection. Connectionless batches cannot take a transaction.
- Batch timeout and cancellation apply to the whole operation.
  Batches reject `CommandBehavior.SchemaOnly`; use an individual command
  to describe its result.

## Observability

The activity source and meter both use `Cntryl.Cassie`
(`CassieDiagnostics.Name`). Register them through
[`AddCassieInstrumentation()`](../src/Cassie.DependencyInjection/README.md#opentelemetry)
or with `AddSource` and `AddMeter`.

| Signal | Contents |
| --- | --- |
| Query spans | Operation, known relation and namespace, server endpoint, and SQLSTATE on failure. `db.response.returned_rows` appears when a statement returns rows, and `cassie.response.affected_rows` when it reports a change count. A write that matched nothing reports zero. |
| Batch spans | `db.operation.batch.size`, the distinct operations in `db.query.summary`, and the total affected rows. A batch of one is described as that statement and has no size. |
| Transaction spans | Begin, commit, and rollback with the effective isolation level. |
| Connection spans | `cassie.connection.open`, only when a physical connection is opened: password lookup, connect, TLS, and authentication. Pooled opens and closes have no span. |
| Metrics | `db.client.operation.duration` in seconds, `db.client.connection.count` by state, `db.client.connection.max`, and `db.client.connection.wait_time` in seconds. The legacy `cassie.client.operations` and `cassie.client.operation.duration` in milliseconds also remain available. |
| Logs | Set `LoggerFactory` on the connection or data source for connection lifecycle and operation failures. |

Telemetry excludes bound values, credentials, and server error details.
Spans and summaries can contain database, schema, table, and graph identifiers.
SQL text is off by default. `Include Query Text=true` adds sanitized
`db.query.text` to sampled spans for eligible parameterized commands. It
replaces values and literals with placeholders, removes comments, masks
quoted identifiers, and omits text it cannot safely sanitize.

An open that waited because the pool was full reports the seconds as
`db.client.connection.wait_time` on the first command that uses the connection.

Statements forward the current W3C parent context, including `BEGIN`, `COMMIT`,
`ROLLBACK`, and `COPY`. Simple queries carry it in a leading comment. Extended
commands and batches carry it only when the server advertises its prepared-query
carrier at startup. Nothing is sent when no activity is current. Set
`Trace Context=false` to turn it off.

`db.system` and `db.operation` duplicate `db.system.name` and
`db.operation.name`. They are deprecated and will be removed in a later minor
release, so move queries and dashboards to the newer names.

## Values and COPY

The provider maps supported Cassie types to CLR values. `CassieNumeric`
preserves exact `NUMERIC` values. Binary array results use `CassieArray` to
preserve element type, rank, dimensions, and lower bounds. Text array results
use strings. Cassie vectors require the applicable vector extension and
database-specific type identity.

`CopyFromAsync` and `CopyToAsync` forward streams for server-supported COPY
forms. With raw `COPY ... FROM STDIN WITH (FORMAT BINARY)`, supply the binary
header, encoded fields, and trailer. COPY commands take no parameters.
`DbDataAdapter` supports table filling. `Update` requires caller-supplied
commands and may require trimming annotations.

### Bulk load typed rows

Map destination columns to selectors for an `IEnumerable<T>` or
`IAsyncEnumerable<T>`. The driver looks up the column types and encodes
compatible values as it pulls rows.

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

The `DataTable` overload uses current row values and column names, skipping
deleted rows. Both `null` and `DBNull.Value` become SQL NULL.

```csharp
var loaded = await connection.BulkCopyAsync("public.events", dataTable, cancellationToken);
```

Each call uses one COPY statement and joins the connection's active
transaction when present. Keep the destination schema stable. Cassie's
server-side COPY limits still apply. Async sources and cleanup must cooperate
with cancellation.

## Product scope

Cassie is a single-node read-model database. The
[server feature contract](https://github.com/cntryl/cassie/blob/main/docs/feature-support.md)
owns SQL, catalog, and wire compatibility. Distributed SQL, native PostgreSQL
extensions, general stored programs, triggers, and replication fall outside
the product scope. See [REST](rest-client.md) for administrative workflows and
[live tests](../test/Cassie.Tests/Live/README.md) for fixture requirements.

## API stability

The build checks public API declarations in the projects'
`PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` files. Record additions in
the unshipped list. Removing or changing a shipped signature is a breaking
change.
