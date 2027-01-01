using CloudAgent.Contracts;

namespace CloudAgent.Contracts.Tests;

public sealed class ImagesTests
{
    [Theory]
    [InlineData("image/png", ".png")]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/webp", ".webp")]
    public void Supported_types_have_an_extension(string mediaType, string extension) =>
        Assert.Equal(extension, Images.ExtensionOf(mediaType));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("image/svg+xml")]
    [InlineData("application/octet-stream")]
    public void Other_types_have_none(string? mediaType) =>
        Assert.Null(Images.ExtensionOf(mediaType));
}
