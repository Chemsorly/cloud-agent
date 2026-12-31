using System.Globalization;
using System.Text;

namespace CloudAgent.Acp;

/// <summary>
/// Repairs one flaw agents have: they cut a text in the middle of a character of two halves, such as an emoji. The JSON is
/// valid, but .NET throws when it reads such a text.
/// </summary>
internal static class BrokenText
{
    private const string Replacement = @"\ufffd";

    /// <summary>Replaces half characters in a line of JSON.</summary>
    public static string Repair(string json)
    {
        if (!json.Contains(@"\ud", StringComparison.OrdinalIgnoreCase))
            return json;

        StringBuilder? repaired = null;
        var copied = 0;
        for (var i = 0; i < json.Length - 1; i++)
        {
            if (json[i] != '\\')
                continue;
            var unit = Unit(json, i);
            if (unit is null)
            {
                i++; // Another escape, such as \\ or \n: its second character is not a beginning.
                continue;
            }
            if (char.IsHighSurrogate(unit.Value) && Unit(json, i + 6) is { } next && char.IsLowSurrogate(next))
            {
                i += 11;
                continue;
            }
            if (char.IsSurrogate(unit.Value))
            {
                repaired ??= new StringBuilder(json.Length);
                repaired.Append(json, copied, i - copied).Append(Replacement);
                copied = i + 6;
            }
            i += 5;
        }
        return repaired is null ? json : repaired.Append(json, copied, json.Length - copied).ToString();
    }

    /// <summary>The character of a <c>\uXXXX</c> at this place.</summary>
    private static char? Unit(string json, int index) =>
        index + 6 <= json.Length && json[index] == '\\' && json[index + 1] == 'u'
        && ushort.TryParse(json.AsSpan(index + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit)
            ? (char)unit
            : null;
}
