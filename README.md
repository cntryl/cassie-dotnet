# Cassie .NET

Cassie .NET is the .NET 11 client for [Cassie](https://github.com/cntryl/cassie).
Use ADO.NET for SQL, transactions, and streaming COPY over pgwire. Use the REST
client for collections, vector search, and administration.

## Install

Configure [GitHub Packages authentication](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry)
with a classic personal access token that has `read:packages`. Install from
the Cntryl feed.

```sh
dotnet nuget add source https://nuget.pkg.github.com/cntryl/index.json --name cntryl
dotnet add package Cntryl.Cassie
```

## Quick start

Supply the connection string from your application configuration.

```csharp
using Cntryl.Cassie.Connection;

await using var source = new CassieDataSource(connectionString);
await using var connection = await source.OpenConnectionAsync();
await using var command = connection.CreateCommand();
command.CommandText = "SELECT 1";

Console.WriteLine(await command.ExecuteScalarAsync());
```

Add `Cntryl.Cassie.DependencyInjection` to register a data source, scoped
connections, REST clients, or the Cassie activity source and meter.

## Guides

| Task | Guide |
| --- | --- |
| Configure connections, execute SQL, or bulk load rows | [ADO.NET](https://github.com/cntryl/cassie-dotnet/blob/main/docs/ado-net.md) |
| Use cookie authentication, vector search, or administration | [REST](https://github.com/cntryl/cassie-dotnet/blob/main/docs/rest-client.md) |
| Register clients or OpenTelemetry | [Dependency injection](https://github.com/cntryl/cassie-dotnet/tree/main/src/Cassie.DependencyInjection#readme) |
| Run against a disposable Cassie server | [Live tests](https://github.com/cntryl/cassie-dotnet/tree/main/test/Cassie.Tests/Live#readme) |

## Development

Run the suite with the .NET 11 SDK and access to the Cntryl package feed.

```sh
dotnet test --solution Cassie.slnx -c Release --filter-not-trait Isolation=Server
```

See [Contributing](https://github.com/cntryl/cassie-dotnet/blob/main/CONTRIBUTING.md).
