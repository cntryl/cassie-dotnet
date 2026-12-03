using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Cntryl.Cassie.Connection;

namespace Cntryl.Cassie.Diagnostics;

internal static class CassiePoolDiagnostics
{
    private const string PoolName = "db.client.connection.pool.name";
    private const string State = "db.client.connection.state";
    private static readonly ConditionalWeakTable<CassieConnectionPool, string> Pools = [];
    private static readonly Histogram<double> WaitTime = CreateInstruments();
    private static int _sequence;

    private static Histogram<double> CreateInstruments()
    {
        var meter = CassieDiagnostics.Meter;
        _ = meter.CreateObservableUpDownCounter("db.client.connection.count", ObserveConnectionCount, "{connection}");
        _ = meter.CreateObservableUpDownCounter("db.client.connection.max", ObserveConnectionMaximum, "{connection}");
        return meter.CreateHistogram<double>("db.client.connection.wait_time", "s");
    }

    internal static string Register(CassieConnectionPool pool)
    {
        return Pools.GetValue(pool,
            static _ => "cassie-pool-" + Interlocked.Increment(ref _sequence).ToString(CultureInfo.InvariantCulture));
    }

    internal static void RecordWait(string pool, TimeSpan duration)
    {
        try
        {
            WaitTime.Record(duration.TotalSeconds, new KeyValuePair<string, object?>(PoolName, pool));
            _ = Activity.Current?.AddEvent(new ActivityEvent("db.client.connection.wait",
                tags: new ActivityTagsCollection { { "db.client.connection.wait_time", duration.TotalSeconds } }));
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
        {
            // Meter listeners run inline. A listener failure must leave the acquired slot with its caller.
        }
    }

    private static IEnumerable<Measurement<int>> ObserveConnectionCount()
    {
        foreach (var (pool, name) in Pools)
        {
            if (pool.GetDiagnosticsSnapshot() is { } snapshot)
            {
                yield return new Measurement<int>(snapshot.Idle, [new(PoolName, name), new(State, "idle")]);
                yield return new Measurement<int>(snapshot.Used, [new(PoolName, name), new(State, "used")]);
            }
        }
    }

    private static IEnumerable<Measurement<int>> ObserveConnectionMaximum()
    {
        foreach (var (pool, name) in Pools)
        {
            if (pool.GetDiagnosticsSnapshot() is { } snapshot)
            {
                yield return new Measurement<int>(snapshot.Max, new KeyValuePair<string, object?>(PoolName, name));
            }
        }
    }
}
