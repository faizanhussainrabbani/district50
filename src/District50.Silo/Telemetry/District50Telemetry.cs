using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace District50.Silo.Telemetry;

/// <summary>
/// Structured OpenTelemetry traces and metrics for District 50 (NFR-08).
/// Tracks fast-path latency histograms, inference queue depth, and validation rejections.
/// </summary>
public static class District50Telemetry
{
    public const string ServiceName = "District50.Silo";
    public static readonly ActivitySource ActivitySource = new(ServiceName, "1.1.0");
    public static readonly Meter Meter = new(ServiceName, "1.1.0");

    public static readonly Histogram<double> FastPathDurationMs = Meter.CreateHistogram<double>(
        "district50.fastpath.duration_ms",
        unit: "ms",
        description: "End-to-end synchronous fast-path request latency (NFR-01: P95 < 50 ms).");

    public static readonly Counter<long> ValidationRejections = Meter.CreateCounter<long>(
        "district50.validation.rejections",
        description: "AI action proposals rejected by deterministic District50.Domain invariants.");

    public static readonly Counter<long> WatchdogTimeouts = Meter.CreateCounter<long>(
        "district50.inference.watchdog_timeouts",
        description: "Count of 15-second GPU deliberation watchdog fallbacks.");
}
