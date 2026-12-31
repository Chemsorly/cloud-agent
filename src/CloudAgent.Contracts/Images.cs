namespace CloudAgent.Contracts;

/// <summary>Kinds of images that browsers show and models understand. SVG is not one of them: it is a text that can contain scripts.</summary>
public static class Images
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp"
    };

    /// <returns>Null for everything that isn't one.</returns>
    public static string? TypeOf(string fileName) => Types.GetValueOrDefault(Path.GetExtension(fileName));

    public static bool IsType(string mediaType) => Types.ContainsValue(mediaType);
}
