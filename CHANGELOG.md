# Changelog

## 0.6.0

- **Changed:** `Trace Context` now defaults to `true`. `BEGIN`, `COMMIT`, `ROLLBACK`, and `COPY` forward trace context too. Set `Trace Context=false` to opt out.
- **Changed:** Pooled opens and closes no longer create spans. `cassie.connection.open` covers only a new physical connection, and `cassie.connection.close` is gone. Both still count in the `cassie.client.*` metrics but no longer in `db.client.operation.duration`.
- **Changed:** Batch spans are named for their distinct operations, such as `BATCH INSERT UPDATE`, and report `db.operation.batch.size`.
- **Changed:** A wait for a pool slot is now the `db.client.connection.wait_time` attribute on the first command, replacing the `db.client.connection.wait` event.
- Report `cassie.response.affected_rows` for writes, and `db.response.returned_rows` only for statements that return rows.
- Give the activity source and meter the package version.
- **Changed:** `GetFieldValue<T>` returns null for a `NULL` field when `T` is a nullable value type such as `int?`. It threw `InvalidCastException`. Other types still throw.
- **Changed:** `GetFieldValue<T>` converts numbers and `Guid` as the matching typed getter does, so `long` reads an `int` column and `ulong` reads a `bigint` that is not negative.
- Fix `GetFieldValue<T>` for `decimal?`, `DateTime?`, `TimeSpan?`, `ulong?`, and `CassieTemporalValue?`, which threw `InvalidCastException` on values that are not `NULL`.
- Bind a named parameter in one call with `Parameters.AddWithValue(name, value)`, including through `DbCommand`, or with `new CassieParameter(name, value)`.
- Bind `List<T>`, `HashSet<T>`, and other collection classes as arrays, for example in `id = ANY(@ids)`.
- Bind an enum as its number when the parameter's `DbType` or `PostgresTypeOid` is a 16, 32, or 64-bit integer. Otherwise it still binds as its name.
- Add `new CassieCommand(commandText, connection, transaction)` and `new CassieConnection(connectionString)`.
- Read integers, floating-point numbers, `bool`, and `Guid` through `GetFieldValue<T>` without boxing.
- **Deprecated:** The `db.system` and `db.operation` attributes, in favor of `db.system.name` and `db.operation.name`.

## 0.5.1

- Stream binary and text fields incrementally with `CommandBehavior.SequentialAccess`. Preserve cancellation and timeout handling during field reads.
- Reject `CommandBehavior.KeyInfo` before dispatch because Cassie result columns lack origin metadata.

## 0.5.0

- Add typed binary bulk copy from `IEnumerable<T>`, `IAsyncEnumerable<T>`, and `DataTable`.
- Add opt-in pgwire 3.2, W3C trace propagation, and repeatable-read transactions. Preserve affected row counts across paged writes and expose zero-column results through ADO.NET.
- Add OpenTelemetry registration for traces and metrics, with opt-in sanitized query text.
- Report startup rejection, acknowledged transaction outcomes, and unconfirmed writes. Classify SQLSTATE `08P01` and `08007` as non-transient.

## 0.4.2

- Improve Cassie database spans and semantic duration metrics.
- Add the NuGet package icon.
