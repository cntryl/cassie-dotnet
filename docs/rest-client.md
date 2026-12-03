# REST client

`Cntryl.Cassie.Rest` wraps Cassie's `/api/v1` routes for collections, vector
search, and administration. Probes and metrics live at the server root.

## Connection and authentication

```csharp
using Cntryl.Cassie.Rest;

using var client = new CassieRestClient(new Uri("https://cassie.example/"));
await client.LoginAsync(username, password, cancellationToken);
var collections = await client.ListCollectionsAsync(cancellationToken);
var result = await client.Admin.ExecuteQueryAsync(
    new("postgres", "SELECT 42 AS answer"), cancellationToken);
await client.LogoutAsync(cancellationToken);
```

The URI constructor owns the HTTP transport and a cookie container. HTTPS uses
platform certificate and revocation checks. The `HttpClient` constructor
borrows the supplied client and requires an absolute HTTP(S) `BaseAddress`.
The caller configures cookies and owns disposal. Both constructors preserve
a reverse-proxy base path.

Login obtains an opaque `cassie_session` cookie. Collection and administration
calls share that session. `GetSessionAsync` returns identity metadata.
`LogoutAsync` revokes the server session. Keep separate cookie containers
for unrelated sessions and call logout explicitly.

## Operations and routes

Paths are relative to the base address. Collection and projection identifiers
are individual path segments. Simple dot-qualified names and literal `$`
are preserved. The client rejects path separators, pre-encoded segments, URI
controls, and traversal segments before dispatch.

| Client method | HTTP route |
| --- | --- |
| `LoginAsync`, `GetSessionAsync`, `LogoutAsync` | `POST api/v1/auth/login`, `GET api/v1/auth/session`, `POST api/v1/auth/logout` |
| `ListCollectionsAsync`, `CreateCollectionAsync` | `GET` and `POST api/v1/collections` |
| `AddDocumentAsync` | `POST api/v1/collections/{collection}/documents` |
| `GetDocumentAsync`, `DeleteDocumentAsync` | `GET` and `DELETE api/v1/collections/{collection}/documents/{id}` |
| `CreateVectorIndexAsync` | `POST api/v1/collections/{collection}/indexes` |
| `SearchAsync` | `POST api/v1/collections/{collection}/search` |
| `Admin.ListDatabasesAsync`, `CreateDatabaseAsync` | `GET` and `POST api/v1/admin/databases` |
| `Admin.GetSchemaAsync` | `GET api/v1/admin/query/schema?database=...` |
| `Admin.ExecuteQueryAsync`, `ValidateQueryAsync`, `ExplainQueryAsync` | `POST api/v1/admin/query/execute`, `validate`, or `explain` |
| `Admin.CancelQueryAsync` | `DELETE api/v1/admin/query-operations/{operationId}` |
| `Admin.ExportVerificationManifestAsync` | `POST api/v1/admin/projections/{projection}/verification-manifests` |
| `Admin.CompareVerificationManifestsAsync` | `POST api/v1/admin/projection-consistency-checks` |
| `Admin.ListProjectionConsistencyReportsAsync` | `GET api/v1/admin/projection-consistency-reports` |
| `Admin.GetReadinessAsync`, `GetStartupAsync`, `GetLivenessAsync` | `GET readyz`, `startupz`, or `livez` |
| `Admin.GetTargetAsync`, `GetMetricsAsync` | `GET targetz` and `GET metrics` |

Use `ExecuteQueryAsync` for schema, table, role, and other supported
administration SQL. Cassie enforces authorization.

## Documents, vectors, and results

Create collections with `CassieCollectionDefinition`. Documents use
`JsonObject`. Add returns the server-issued ID and delete returns the
server's acknowledgement.

Create a vector index with `CassieVectorIndexDefinition` and its required
`source_field` option. Search sends query text to the server's configured
embedding provider. Documents may also carry explicit vectors as JSON arrays.
Search limits and offsets are optional. A zero limit requests an empty result.

Search and SQL return `CassieRestQueryResult` with columns, positional JSON
rows, and a command tag. Search rows contain the returned document fields
and identity. Explain plans use `JsonObject`; manifests and consistency reports
use typed metadata.

## Deadlines and errors

Every request accepts a cancellation token. A pre-canceled token prevents
dispatch. The wrapper applies the configured timeout to the full request and
deserializes successful response bodies from a bounded stream. A borrowed
`HttpClient` also retains its own transport timeout for response headers.
Either constructor accepts a `TimeProvider` for the wrapper deadline.

To cancel server-side administration SQL, send an `OperationId` on
`CassieAdminQueryRequest` and call `Admin.CancelQueryAsync` from the same
session. Canceling the HTTP request alone provides no server completion
evidence. A server HTTP 499 surfaces as `CassieRestException` when the local
request has not been canceled.

`CassieRestException` exposes the HTTP status and server error text. A missing
or unreadable error body falls back to the HTTP reason. Mutation retry policy
belongs to the application.

## Native AOT and qualification

The REST client uses source-generated JSON metadata and
`JsonObject`/`JsonElement` values. The scripted suite covers transport,
authentication, errors, and cancellation. The
[live suite](../test/Cassie.Tests/Live/README.md) checks the routes against a
disposable server, including vector search with a configured embedding provider.
CI uses `ghcr.io/cntryl/cassie:latest`. AOT, deployment, and release qualification
apply to the exact artifacts tested.
