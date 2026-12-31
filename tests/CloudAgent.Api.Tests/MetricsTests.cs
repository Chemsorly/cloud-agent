using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class MetricsTests(ApiFixture api)
{
    [Fact]
    public async Task The_numbers_follow_what_happens_to_a_session()
    {
        var seen = new ConcurrentQueue<(string Name, double Value, string Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "CloudAgent")
                l.EnableMeasurementEvents(instrument);
        };
        void See(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            seen.Enqueue((instrument.Name, value, string.Join(',', tags.ToArray().Select(t => t.Value))));
        listener.SetMeasurementEventCallback<double>((i, v, t, _) => See(i, v, t));
        listener.SetMeasurementEventCallback<long>((i, v, t, _) => See(i, v, t));
        listener.SetMeasurementEventCallback<int>((i, v, t, _) => See(i, v, t));
        listener.Start();

        var session = await TestSession.CreateAsync(api.Postgres, api.Replicas[0], api.Replicas[1], start: false);
        using var controller = api.Replicas[0].Internal(Replica.ControllerKey);
        async Task ReportAsync(PodState pod, PodProblem? problem = null) => (await controller.PostAsJsonAsync(Routes.Controller,
            new ControllerReport([new SeenSession(session.Id, pod, HasDrive: true, Problem: problem)]), ContractJson.Options)).EnsureSuccessStatusCode();

        // Twice the same is one failure.
        await ReportAsync(PodState.CantStart, PodProblem.NoRoom);
        await ReportAsync(PodState.CantStart, PodProblem.NoRoom);
        // The report also ends turns that other tests have left open.
        Assert.Equal([("cloud_agent.failed_starts", 1, "NoRoom")], seen.Where(m => m.Name != "cloud_agent.turns"));
        listener.RecordObservableInstruments();
        Assert.Contains(seen, m => m is { Name: "cloud_agent.sessions", Value: >= 1, Tags: "cant_start" });

        seen.Clear();
        await session.StartRunnerAsync();
        Assert.Equal(("cloud_agent.wake_up.duration", "claude"), seen.Select(m => (m.Name, m.Tags)).Single());
        Assert.InRange(seen.Single().Value, 0, 60);

        // A crash is not a wake-up, but it interrupts.
        seen.Clear();
        await session.BeginTurnAsync();
        await session.StartRunnerAsync();
        Assert.Equal([("cloud_agent.turns", 1, "claude,Interrupted")], seen);
    }
}
