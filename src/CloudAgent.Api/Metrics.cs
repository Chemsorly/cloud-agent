using System.Diagnostics.Metrics;
using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>
/// The few numbers that show whether sessions work. They leave through OpenTelemetry, when the usual variable
/// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.
/// </summary>
internal static class Metrics
{
    public const string Name = "CloudAgent";

    /// <summary>After this long without a report, the other replica has the newer one.</summary>
    private static readonly TimeSpan ReportAge = TimeSpan.FromMinutes(1);

    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> WakeUp = Meter.CreateHistogram("cloud_agent.wake_up.duration", "s",
        "From the wish to be awake until the runner is there.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [2, 5, 10, 15, 20, 30, 45, 60, 120, 300, 900] });
    private static readonly Counter<long> Turns = Meter.CreateCounter<long>("cloud_agent.turns", null, "Turns that have ended, by reason.");
    private static readonly Counter<long> FailedStarts = Meter.CreateCounter<long>("cloud_agent.failed_starts", null, "Pods that can't start, by problem.");

    private static (DateTimeOffset Time, Dictionary<string, int> Sessions)? _report;

    static Metrics() => Meter.CreateObservableGauge("cloud_agent.sessions",
        () => _report is var (time, sessions) && DateTimeOffset.UtcNow - time < ReportAge
            ? sessions.Select(s => new Measurement<int>(s.Value, KeyValuePair.Create("state", (object?)s.Key)))
            : [], null, "Sessions by state. Two replicas can report the same ones: take the highest, not the sum.");

    public static void WokeUp(string agent, TimeSpan duration) => WakeUp.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("agent", agent));

    public static void TurnEnded(string agent, TurnEnd reason) =>
        Turns.Add(1, new KeyValuePair<string, object?>("agent", agent), new KeyValuePair<string, object?>("reason", $"{reason}"));

    public static void StartFailed(PodProblem? problem) =>
        FailedStarts.Add(1, new KeyValuePair<string, object?>("problem", $"{problem ?? PodProblem.Other}"));

    /// <summary>Also the states without a session, so a graph goes down to zero.</summary>
    public static void Report(IEnumerable<string> states)
    {
        var counts = new Dictionary<string, int> { ["asleep"] = 0, ["awake"] = 0, ["cant_start"] = 0 };
        foreach (var state in states)
            counts[state]++;
        _report = (DateTimeOffset.UtcNow, counts);
    }
}
