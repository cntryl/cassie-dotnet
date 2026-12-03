# Provider design

Cassie .NET implements Cassie's pgwire contract directly through
`System.Data.Common`. The core uses .NET and Microsoft logging abstractions.
The optional DI package provides service registration and OpenTelemetry
builder extensions.

## Scope

The [Cassie roadmap](https://github.com/cntryl/cassie/blob/main/docs/product-roadmap.md)
sets the product boundaries. The
[feature contract](https://github.com/cntryl/cassie/blob/main/docs/feature-support.md)
describes current server behavior. The [ADO.NET](ado-net.md) and
[REST](rest-client.md) guides describe the SDK surface and its limitations.

## Boundaries

- The connection owns transport, the physical session, and its pool lease.
  An operation owns the wire until the reader drains, releases it, or retires
  the transport.
- Commands validate bindings before dispatch. Prepared statement caches use
  SQL, type, and session identity. Codecs share PostgreSQL type metadata and
  resolve installed vector types per database.
- Readers handle wire alignment, paging, and field access. Sequential readers
  stream fields under the same session ownership rules. Commit acknowledgement
  and write reconciliation follow the transaction contract.
- REST clients operate on explicit Cassie routes and use source-generated JSON
  metadata. DI adapters preserve the lifetime and ownership of registered
  services.

See the [ownership audit](solid-audit.md) for the rationale and regression
coverage behind these boundaries.

## Qualification

[Live tests](../test/Cassie.Tests/Live/README.md) cover the SDK against a
disposable Cassie server. Package restore, Native AOT execution, and performance
measurements each apply to the artifact, platform, and server used for the run.

The [original design and qualification log](https://github.com/cntryl/cassie-dotnet/blob/3c0caa12311edc7951047135f489e22a1e5b132d/docs/design.md)
records early codec, cancellation, pooling, portal, benchmark, and AOT
work with pinned revisions and test results. Those runs are historical.
