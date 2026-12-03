using Cntryl.Cassie.Diagnostics;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Cntryl.Cassie.DependencyInjection;

/// <summary>Registers the Cassie activity source and meter with OpenTelemetry.</summary>
public static class CassieOpenTelemetryExtensions
{
    /// <summary>Subscribes the tracer provider to Cassie client activities.</summary>
    public static TracerProviderBuilder AddCassieInstrumentation(this TracerProviderBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddSource(CassieDiagnostics.Name);
    }

    /// <summary>Subscribes the meter provider to Cassie client metrics.</summary>
    public static MeterProviderBuilder AddCassieInstrumentation(this MeterProviderBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddMeter(CassieDiagnostics.Name);
    }
}
