using System.Text.Json;

namespace CloudAgent.Contracts;

/// <summary>
/// Something that happened in a session. <paramref name="Data"/> stays JSON, so an entry can be stored and passed on without
/// loss even when this version doesn't know its type or all of its fields.
/// </summary>
/// <param name="Turn">Empty for what an agent reports outside of a turn.</param>
/// <param name="Type">See <see cref="EventData"/>.</param>
public record Entry(int? Turn, string Type, JsonElement Data)
{
    /// <summary>The typed data, or null when this version doesn't know the type.</summary>
    public EventData? Read() => EventData.Read(Type, Data);
}

/// <summary>An entry of the chat log.</summary>
/// <param name="Seq">Counts up per session without gaps. Given by the API.</param>
public sealed record SessionEvent(long Seq, DateTimeOffset Time, int? Turn, string Type, JsonElement Data)
    : Entry(Turn, Type, Data);

/// <summary>An entry on its way from the runner to the API.</summary>
/// <param name="Number">Counts up from 1 per start of the runner. The API ignores a number it already has.</param>
public sealed record RunnerEvent(long Number, DateTimeOffset Time, int? Turn, string Type, JsonElement Data)
    : Entry(Turn, Type, Data);
