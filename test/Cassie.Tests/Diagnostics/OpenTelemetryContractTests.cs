using System.Diagnostics;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Cntryl.Cassie.Tests.Diagnostics;

[Collection(nameof(TraceContractTests))]
public sealed class OpenTelemetryContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldExportDatabaseSpansWithoutValuesGivenParametersWhenQueryExecutes(bool includeText)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        List<Activity> spans = [];
        List<Metric> metrics = [];
        using var meter = Sdk.CreateMeterProviderBuilder().AddCassieInstrumentation()
            .AddInMemoryExporter(metrics).Build();
        using Activity parent = new("otel-contract");
        _ = parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        using var tracer = Sdk.CreateTracerProviderBuilder().SetSampler(new TraceSampler(parent.TraceId))
            .AddCassieInstrumentation().AddInMemoryExporter(spans).Build();
        using ScriptedServer server = new(async session =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (parseTag, parsePayload) = await session.ReadFrameAsync();
                Assert.Equal((byte)'P', parseTag);
                Assert.True(parsePayload.AsSpan().IndexOf("id = $1"u8) >= 0);
                Assert.Equal((byte)'B', (await session.ReadFrameAsync()).Tag);
                Assert.Equal((byte)'D', (await session.ReadFrameAsync()).Tag);
                Assert.Equal((byte)'E', (await session.ReadFrameAsync()).Tag);
                Assert.Equal((byte)'H', (await session.ReadFrameAsync()).Tag);
                await session.WriteAsync((byte)'1', []);
                await session.WriteAsync((byte)'2', []);

                if (attempt == 0)
                {
                    await session.WriteIntRowDescriptionAsync();
                    await session.WriteTextRowAsync("1");
                    await session.WriteCommandCompleteAsync("SELECT 1");
                }
                else
                {
                    await session.WriteAsync((byte)'E', "SERROR\0C42P01\0Mprivate-server-detail\0\0"u8.ToArray());
                }

                Assert.Equal((byte)'S', (await session.ReadFrameAsync()).Tag);
                await session.WriteReadyAsync();
            }

            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        CassieConnectionStringBuilder settings = new(server.ConnectionString("Pooling=false"))
        {
            Database = "telemetry_db",
            IncludeQueryText = includeText
        };
        await using CassieConnection connection = new() { ConnectionString = settings.ConnectionString };
        await connection.OpenAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT value FROM t WHERE id = @id AND name = 'private-string'
              AND code = 78123.5e-12 AND note = $tag$private-block$tag$ AND NOT false /* private-comment */
            """;
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "id", Value = "private-bound" });

        // Act
        Assert.Equal(1, await command.ExecuteScalarAsync(token));
        _ = await Assert.ThrowsAsync<CassieException>(() => command.ExecuteScalarAsync(token));
        Assert.True(meter.ForceFlush());
        meter.Dispose();
        tracer.Dispose();

        // Assert
        var queries = spans.Where(span => span.ParentSpanId == parent.SpanId && span.DisplayName == "SELECT t").ToArray();
        Assert.Equal(2, queries.Length);
        Assert.All(queries, span =>
        {
            Assert.Equal(ActivityKind.Client, span.Kind);
            Assert.Equal("cassie", span.GetTagItem("db.system.name"));
            Assert.Equal("telemetry_db", span.GetTagItem("db.namespace"));
            Assert.Equal("SELECT", span.GetTagItem("db.operation.name"));
            Assert.Equal("t", span.GetTagItem("db.collection.name"));
            Assert.Equal("SELECT t", span.GetTagItem("db.query.summary"));
            Assert.Equal("127.0.0.1", span.GetTagItem("server.address"));
            Assert.Equal(server.Port, span.GetTagItem("server.port"));
            Assert.DoesNotContain(span.TagObjects, tag => tag.Value is string value &&
                (value.Contains("private-", StringComparison.Ordinal) || value.Contains("78123", StringComparison.Ordinal)));

            if (includeText)
            {
                Assert.Equal("SELECT value FROM t WHERE id = ? AND name = ? AND code = ? AND note = ? AND NOT ?",
                    span.GetTagItem("db.query.text"));
            }
            else
            {
                Assert.Null(span.GetTagItem("db.query.text"));
            }
        });
        Assert.Equal(1L, queries[0].GetTagItem("db.response.returned_rows"));
        Assert.Equal(ActivityStatusCode.Error, queries[1].Status);
        Assert.Equal("42P01", queries[1].GetTagItem("db.response.status_code"));
        Assert.Equal("42P01", queries[1].GetTagItem("error.type"));
        Assert.Contains(metrics, metric => metric.Name == "db.client.operation.duration" && metric.Unit == "s");
    }

    private sealed class TraceSampler(ActivityTraceId traceId) : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
        {
            return new SamplingResult(samplingParameters.TraceId == traceId
                ? SamplingDecision.RecordAndSample
                : SamplingDecision.Drop);
        }
    }
}
