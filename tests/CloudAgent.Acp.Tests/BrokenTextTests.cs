using System.Text.Json;

namespace CloudAgent.Acp.Tests;

public sealed class BrokenTextTests
{
    [Theory]
    [InlineData(@"half \ud83d", "half \ufffd")]
    [InlineData(@"\ude00 half", "\ufffd half")]
    [InlineData(@"\ud83d\ud83d\ude00\ud83d", "\ufffd\ud83d\ude00\ufffd")]
    [InlineData(@"whole \uD83D\uDE00, \n, \u00e4", "whole \ud83d\ude00, \n, \u00e4")]
    [InlineData(@"C:\\ud83d and \\\ud83d", @"C:\ud83d and \" + "\ufffd")]
    [InlineData(@"\ud83d", "\ufffd")]
    public void Half_characters_are_replaced_and_nothing_else(string json, string text) =>
        Assert.Equal(text, JsonDocument.Parse(BrokenText.Repair($"\"{json}\"")).RootElement.GetString());

    [Fact]
    public void A_record_keeps_only_the_newest_messages()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "acp.jsonl");
        for (var start = 0; start < 3; start++)
            using (var recorder = new AcpRecorder(path, keep: 20_000))
                for (var i = 0; i < 300; i++)
                    recorder.Record(AcpDirection.AgentToClient, $$"""{"start":{{start}},"i":{{i}}}""");

        var files = new[] { $"{path}.old", path };
        Assert.InRange(files.Sum(f => new FileInfo(f).Length), 10_000, 21_000);
        var numbers = files.SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("msg"))
            .Select(m => m.GetProperty("start").GetInt32() * 300 + m.GetProperty("i").GetInt32()).ToList();
        Assert.Equal(Enumerable.Range(900 - numbers.Count, numbers.Count), numbers);
    }
}
