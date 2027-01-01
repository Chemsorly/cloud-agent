using System.Text.Json;

namespace CloudAgent.Contracts.Tests;

/// <summary>
/// The samples are what earlier versions wrote. A change of the contracts that breaks one of these tests would break a runner
/// that is still at work. So from the first deployment on they are never changed, and a new version gets a file of its own.
/// </summary>
public sealed class ContractTests
{
    private static readonly JsonSerializerOptions Options = ContractJson.Options;

    private static IEnumerable<string> Files() =>
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Samples")).Select(f => Path.GetFileName(f)!);

    public static TheoryData<string> Samples() => [.. Files()];

    private static JsonElement Sample(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", file))).RootElement;

    private static void AssertSame(JsonElement expected, JsonElement actual) =>
        Assert.True(JsonElement.DeepEquals(expected, actual), $"Expected {expected}\nActual   {actual}");

    [Theory, MemberData(nameof(Samples))]
    public void Entries_of_every_version_are_read_and_written_without_loss(string file)
    {
        foreach (var json in Sample(file).GetProperty("entries").EnumerateArray())
        {
            var entry = json.Deserialize<SessionEvent>(Options)!;
            var data = entry.Read();

            Assert.NotNull(data);
            Assert.Equal(entry.Type, data.Type);
            AssertSame(json.GetProperty("data"), data.ToJson());
            AssertSame(json, JsonSerializer.SerializeToElement(entry, Options));
        }
    }

    [Theory, MemberData(nameof(Samples))]
    public void Calls_of_every_version_are_read_and_written_without_loss(string file)
    {
        foreach (var call in Sample(file).GetProperty("calls").EnumerateObject())
        {
            var type = typeof(ContractJson).Assembly.GetType($"CloudAgent.Contracts.{call.Name}", throwOnError: true)!;

            AssertSame(call.Value, JsonSerializer.SerializeToElement(call.Value.Deserialize(type, Options), type, Options));
        }
    }

    [Fact]
    public void Every_type_of_entry_has_a_sample()
    {
        var sampled = Files().Select(Sample)
            .SelectMany(s => s.GetProperty("entries").EnumerateArray())
            .Select(e => e.Deserialize<SessionEvent>(Options)!.Read()!.GetType());
        var all = typeof(EventData).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(EventData)) && !t.IsAbstract);

        Assert.Empty(all.Except(sampled));
    }

    [Fact]
    public void An_unknown_type_is_passed_on_unchanged()
    {
        var json = JsonDocument.Parse("""
            { "time": "2026-12-30T20:59:20+00:00", "turn": 1, "type": "hologram", "data": { "depth": 3 } }
            """).RootElement;

        var entry = json.Deserialize<RunnerEvent>(Options)!;

        Assert.Null(entry.Read());
        AssertSame(json, JsonSerializer.SerializeToElement(entry, Options));
    }

    [Fact]
    public void Missing_and_unknown_plan_values_fall_back_to_unknown()
    {
        var entry = JsonSerializer.Deserialize<SessionEvent>("""
            { "seq": 1, "time": "2027-01-01T12:00:00+00:00", "turn": 1, "type": "plan", "data": { "entries": [
              { "content": "A", "status": "inProgress", "priority": "high" },
              { "content": "B", "status": "future", "priority": "urgent" },
              { "content": "C" }
            ] } }
            """, Options)!;

        var plan = Assert.IsType<Plan>(entry.Read());
        Assert.Equal(
            [PlanStatus.InProgress, PlanStatus.Unknown, PlanStatus.Unknown],
            plan.Entries.Select(e => e.Status));
        Assert.Equal(
            [PlanPriority.High, PlanPriority.Unknown, PlanPriority.Unknown],
            plan.Entries.Select(e => e.Priority));
    }

    [Fact]
    public void Unknown_fields_and_values_are_no_error()
    {
        var entry = JsonSerializer.Deserialize<SessionEvent>("""
            { "seq": 1, "time": "2026-12-30T20:59:20+00:00", "type": "tool", "future": 1,
              "data": { "id": "c1", "kind": "teleport", "name": "Beam", "title": "Up", "state": "floating", "future": {} } }
            """, Options)!;

        Assert.Equal(new ToolCall("c1", ToolKind.Other, "Beam", "Up", ToolState.Unknown), entry.Read());
        // Still there for a reader that knows them.
        Assert.Equal("teleport", entry.Data.GetProperty("kind").GetString());
        Assert.Equal(InboxKind.Unknown,
            JsonSerializer.Deserialize<InboxItem>("""{ "id": 1, "kind": "sing" }""", Options)!.Kind);
    }

    [Fact]
    public void Routes_are_filled_in_order_and_escaped()
    {
        Assert.Equal("/api/sessions/a%2Fb/prompts/7", Routes.For(Routes.Prompt, "a/b", 7));
        Assert.Equal("/controller", Routes.For(Routes.Controller));
        Assert.Throws<ArgumentException>(() => Routes.For(Routes.Stop, "a", "b"));
    }
}
