# Provider ownership audit

The 2026-10-29 audit separated request construction from transport recovery
and assigned focused owners to reader, statement, and codec state. The
[original audit](https://github.com/cntryl/cassie-dotnet/blob/3c0caa12311edc7951047135f489e22a1e5b132d/docs/solid-audit.md)
retains the complete findings, test counts, and historical server revisions.

## Compatibility boundary

The audit moved connections, commands, readers, diagnostics, and value types
into their respective namespaces. Consumers of the original namespaces
needed updated imports and a rebuild. `CassieProviderFactory` and
`CassieException` remain in `Cntryl.Cassie`.

## Ownership boundaries

| Area | Owner |
| --- | --- |
| Frames, packet construction, row descriptions, and error payloads | [Protocol](../src/Cassie/Protocol) |
| Socket, authentication, TLS, session settings, and pool lease | [Connection](../src/Cassie/Connection) |
| Reader cancellation, schema, and field access | [Data](../src/Cassie/Data) |
| Parameter binding, SQL scanning, and prepared identity | [Commands](../src/Cassie/Commands) |
| Built-in OIDs, CLR mappings, and codecs | [Types](../src/Cassie/Types) |
| HTTP session and response handling | [REST](../src/Cassie/Rest) |

The connection operation gate protects wire ownership and cancellation serials.
Simultaneous operations on one connection are outside the provider contract.

## Remediated findings

### F1 — Separate local validation from transport failure

[Parameter encoding](../src/Cassie/Connection/ParameterizedQueryBatch.cs)
validates values, counts, and formats before a request can reach the wire.
Local rejection preserves the connection and its transaction. A partial write
retires the session when framing is uncertain.

### F2 — Bound the entire COPY recovery exchange

[COPY recovery](../src/Cassie/Connection/CassieConnection.Copy.cs) uses one
five-second budget for CopyFail or CancelRequest and the subsequent drain.
An acknowledged ReadyForQuery permits reuse. Expiry retires the transport and
releases its pool reservation while preserving the original error.

### F3 — Give command translation and prepared identity separate owners

[SQL lexical traversal](../src/Cassie/Commands/SqlLexicalTraversal.cs)
shares token boundaries across parameter discovery, rewriting, and DateStyle
function detection. [Prepared statement leases](../src/Cassie/Commands/PreparedStatementLease.cs)
key reuse and release to the SQL, types, and owning session.

### F4 — Declare built-in metadata once

[The type map](../src/Cassie/Types/CassieTypeMap.cs) declares built-in names,
OIDs, array pairs, CLR types, and codec capabilities. Encoding and decoding
remain explicit in the codecs.

## Verification boundary

[PR #1](https://github.com/cntryl/cassie-dotnet/pull/1) and the
[historical verification record](https://github.com/cntryl/cassie-dotnet/blob/3c0caa12311edc7951047135f489e22a1e5b132d/docs/solid-audit.md#verification-boundary)
record the checks at the time of the audit. Current changes are tested by
the [managed and live suites](../test/Cassie.Tests/Live/README.md).

## Dependency injection follow-up

The [DI package](../src/Cassie.DependencyInjection/README.md) preserves
existing registration lifetimes and instance ownership. Scoped REST clients
own separate cookie containers. Framework ADO.NET types provide the shared
provider contracts.
