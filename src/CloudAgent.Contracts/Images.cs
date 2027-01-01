namespace CloudAgent.Contracts;

/// <summary>Kinds of images that browsers show and models understand. SVG is not one of them: it is a text that can contain scripts.</summary>
public static class Images
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp"
    };

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp"
    };

    /// <returns>Null for everything that isn't one.</returns>
    public static string? TypeOf(string fileName) => Types.GetValueOrDefault(Path.GetExtension(fileName));

    /// <returns>Null for everything that isn't one.</returns>
    public static string? ExtensionOf(string? mediaType) => mediaType is null ? null : Extensions.GetValueOrDefault(mediaType);

    public static bool IsType(string mediaType) => Types.ContainsValue(mediaType);
}
