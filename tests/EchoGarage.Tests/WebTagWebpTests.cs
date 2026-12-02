using System.Text;
using EchoGarage.Core.Models;
using EchoGarage.Infrastructure.WebTags;

namespace EchoGarage.Tests;

public sealed class WebTagWebpTests
{
    private static WebTagService CreateService(FakeHttpMessageHandler handler)
    {
        var logger = new RecordingLogger();
        var settings = new FakeSettingsService();
        var factory = new WebTagHttpClientFactory(() => handler);
        return new WebTagService([], settings, factory, logger);
    }

    [Fact]
    public async Task DownloadCoverAsync_ReturnsWebp()
    {
        byte[] validWebp =
        [
            (byte)'R', (byte)'I', (byte)'F', (byte)'F',
            0x18, 0x00, 0x00, 0x00,
            (byte)'W', (byte)'E', (byte)'B', (byte)'P',
            (byte)'V', (byte)'P', (byte)'8', (byte)' '
        ];
        var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Bytes(validWebp, "image/webp"));
        var service = CreateService(handler);

        var cover = await service.DownloadCoverAsync(
            "https://is1-ssl.mzstatic.com/image/thumb/demo-album-a/1200x1200bb.webp",
            CancellationToken.None);

        Assert.Equal("image/webp", cover.Mime);
        Assert.Equal(validWebp, cover.Bytes);
        Assert.Single(handler.RequestedUris);
    }

    [Fact]
    public async Task DownloadCoverAsync_InvalidWebpSignature_Throws()
    {
        byte[] riffWaveNotWebp =
        [
            (byte)'R', (byte)'I', (byte)'F', (byte)'F',
            0x18, 0x00, 0x00, 0x00,
            (byte)'W', (byte)'A', (byte)'V', (byte)'E',
            0x00, 0x00, 0x00, 0x00
        ];
        var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Bytes(riffWaveNotWebp, "image/webp"));
        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<WebTagSourceException>(() => service.DownloadCoverAsync(
            "https://is1-ssl.mzstatic.com/image/thumb/demo-album-a/1200x1200bb.webp",
            CancellationToken.None));

        Assert.Contains("WebP", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadCoverAsync_TruncatedWebpHeader_Throws()
    {
        var shortHeader = Encoding.ASCII.GetBytes("RIFF1234WEB");
        var handler = new FakeHttpMessageHandler(_ => HttpTestResponses.Bytes(shortHeader, "image/webp"));
        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<WebTagSourceException>(() => service.DownloadCoverAsync(
            "https://is1-ssl.mzstatic.com/image/thumb/demo-album-a/1200x1200bb.webp",
            CancellationToken.None));

        Assert.Contains("WebP", exception.Message, StringComparison.Ordinal);
    }
}
