using OmniDownloader.WinUI.Core.Models;
using Xunit;
namespace OmniDownloader.WinUI.Tests;
public sealed class ImageFormatRoutingTests
{
    [Theory]
    [InlineData("photo.HEIC")][InlineData("photo.heif")][InlineData("photo.jxl")]
    [InlineData("photo.psd")][InlineData("photo.tga")][InlineData("photo.tiff")]
    [InlineData("photo.tif")][InlineData("photo.svg")][InlineData("photo.ico")]
    [InlineData("photo.dds")][InlineData("photo.apng")][InlineData("photo.webp")]
    public void NativeImageFormatsRouteToGallery(string file)
    {
        Assert.True(OmniDomainLogic.IsSupportedImageFileName(file));
        Assert.Equal(MediaViewKind.Image,OmniDomainLogic.ResolveMediaViewKind(new DownloadTask { LocalFilePath=file }));
    }
}
