using EchoGarage.App.Services;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Logging;

namespace EchoGarage.Tests;

public sealed class CoverImageTests
{
    [Theory]
    [InlineData(2000, 1800, 1000, 1000, 900)]
    [InlineData(1800, 2000, 1000, 900, 1000)]
    [InlineData(3000, 2000, 1000, 1000, 667)]
    [InlineData(1000, 1000, 1000, 1000, 1000)]
    [InlineData(800, 600, 1000, 800, 600)]
    [InlineData(1001, 1001, 1000, 1000, 1000)]
    public void ScaleDown_PreservesAspectAndNeverUpscales(int width, int height, int maxEdge, int expectedWidth, int expectedHeight)
    {
        var (targetWidth, targetHeight) = CoverImageSizing.ScaleDown(width, height, maxEdge);

        Assert.Equal(expectedWidth, targetWidth);
        Assert.Equal(expectedHeight, targetHeight);
        Assert.True(Math.Max(targetWidth, targetHeight) <= maxEdge);
    }

    [Fact]
    public void ScaleDown_KeepsAspectRatioWithinOnePixel()
    {
        var (width, height) = CoverImageSizing.ScaleDown(1234, 987, 600);

        Assert.True(Math.Max(width, height) <= 600);
        var sourceRatio = 1234.0 / 987.0;
        var targetRatio = (double)width / height;
        Assert.True(Math.Abs(sourceRatio - targetRatio) < 0.01);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 100)]
    [InlineData(100, -1)]
    public void ScaleDown_InvalidInput_ReturnsOriginal(int width, int height)
    {
        Assert.Equal((width, height), CoverImageSizing.ScaleDown(width, height, 1000));
    }

    [Fact]
    public void ScaleDown_NoLimit_ReturnsOriginal()
    {
        Assert.Equal((4000, 3000), CoverImageSizing.ScaleDown(4000, 3000, 0));
    }

    [Fact]
    public void Policy_Downscaling_AlwaysConverts()
    {
        Assert.True(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: true, sourceWidth: 1200, sourceHeight: 1200, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 200_000));
    }

    [Fact]
    public void Policy_JpegSmallerThanTarget_IsKept()
    {
        Assert.False(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: true, sourceWidth: 800, sourceHeight: 600, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 50_000));
    }

    [Fact]
    public void Policy_NonJpegWithoutScaling_ConvertsOnlyWhenSmaller()
    {
        Assert.True(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: false, sourceWidth: 800, sourceHeight: 600, targetMaxEdge: 1000,
            originalSize: 200_000, convertedSize: 90_000));
        Assert.False(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: false, sourceWidth: 800, sourceHeight: 600, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 120_000));
    }

    [Fact]
    public void Policy_JpegAtTargetResolution_ConvertsOnlyWhenSmaller()
    {
        Assert.True(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: true, sourceWidth: 1000, sourceHeight: 1000, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 90_000));
        Assert.False(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: true, sourceWidth: 1000, sourceHeight: 1000, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 110_000));
    }

    [Fact]
    public void Policy_NoLimit_KeepsJpegButConvertsSmallerNonJpeg()
    {
        Assert.False(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: true, sourceWidth: 2000, sourceHeight: 2000, targetMaxEdge: 0,
            originalSize: 100_000, convertedSize: 50_000));
        Assert.True(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: false, sourceWidth: 2000, sourceHeight: 2000, targetMaxEdge: 0,
            originalSize: 300_000, convertedSize: 50_000));
    }

    [Fact]
    public void Policy_FailedEncoding_DoesNotConvert()
    {
        Assert.False(CoverConversionPolicy.ShouldConvert(
            sourceIsJpeg: false, sourceWidth: 800, sourceHeight: 600, targetMaxEdge: 1000,
            originalSize: 100_000, convertedSize: 0));
    }

    [Theory]
    [InlineData(1000, 1000, 1000)]
    [InlineData(1000, 900, 1000)]
    [InlineData(800, 1000, 1000)]
    public void AlreadyAtTargetEdge_JpegOnTheLimit_AsksBeforeRecompressing(
        int width, int height, int maxEdge)
    {
        Assert.True(CoverConversionPolicy.IsAlreadyAtTargetEdge(
            sourceIsJpeg: true, sourceWidth: width, sourceHeight: height, targetMaxEdge: maxEdge));
    }

    [Theory]
    [InlineData(1000, 1000, 1200)] // 还要缩小：属于正常的压缩，不提示。
    [InlineData(1000, 1000, 800)]  // 比限制小：策略本来就不会重新编码。
    [InlineData(1000, 1000, 0)]    // 没有分辨率限制。
    public void AlreadyAtTargetEdge_OtherSizes_DoNotAsk(int width, int height, int maxEdge)
    {
        Assert.False(CoverConversionPolicy.IsAlreadyAtTargetEdge(
            sourceIsJpeg: true, sourceWidth: width, sourceHeight: height, targetMaxEdge: maxEdge));
    }

    [Fact]
    public void AlreadyAtTargetEdge_NonJpeg_DoesNotAsk()
    {
        Assert.False(CoverConversionPolicy.IsAlreadyAtTargetEdge(
            sourceIsJpeg: false, sourceWidth: 1000, sourceHeight: 1000, targetMaxEdge: 1000));
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(1000, 0)]
    [InlineData(-1, 1000)]
    public void AlreadyAtTargetEdge_InvalidSize_DoesNotAsk(int width, int height)
    {
        Assert.False(CoverConversionPolicy.IsAlreadyAtTargetEdge(
            sourceIsJpeg: true, sourceWidth: width, sourceHeight: height, targetMaxEdge: 1000));
    }

    [Fact]
    public async Task CoverImageService_CancelingFirstCaller_DoesNotCancelSecondCoalescedCaller()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);

        var coverFile = workspace.Combine("cover.png");
        // Valid 1x1 PNG image bytes.
        byte[] pngBytes =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0x60, 0x60, 0x60, 0x60,
            0x00, 0x00, 0x00, 0x05, 0x00, 0x01, 0x87, 0xB8,
            0x14, 0xAB, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
            0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        ];
        await File.WriteAllBytesAsync(coverFile, pngBytes);

        var cache = new BlockingCoverCache(workspace.Root, coverFile);
        using var service = new CoverImageService(cache, logger);

        var request = new CoverRequest(
            workspace.Combine("track.flac"),
            "test-album-key",
            DateTime.UtcNow,
            1024);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var task1 = service.GetAsync(request, 64, cts1.Token);
        await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = service.GetAsync(request, 64, cts2.Token);
        cts1.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);

        cache.Release.TrySetResult(coverFile);
        var bitmap = await task2;

        Assert.NotNull(bitmap);
        Assert.Equal(64, bitmap!.PixelWidth);
        Assert.Equal(64, bitmap.PixelHeight);
        Assert.Equal(1, cache.EnsureCalls);
    }

    [Fact]
    public async Task CoverImageService_Invalidate_DropsInFlightLoadAndReloads()
    {
        using var workspace = new TempWorkspace();
        var paths = new AppPaths(workspace.Combine("state"));
        paths.EnsureCreated();
        var logger = new FileLogger(paths);

        var coverFile = workspace.Combine("cover.png");
        byte[] pngBytes =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
            0x54, 0x78, 0x9C, 0x63, 0x60, 0x60, 0x60, 0x60,
            0x00, 0x00, 0x00, 0x05, 0x00, 0x01, 0x87, 0xB8,
            0x14, 0xAB, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
            0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        ];
        await File.WriteAllBytesAsync(coverFile, pngBytes);

        var cache = new BlockingCoverCache(workspace.Root, coverFile);
        using var service = new CoverImageService(cache, logger);
        var request = new CoverRequest(
            workspace.Combine("track.flac"),
            "test-album-key",
            DateTime.UtcNow,
            1024);

        var first = service.GetAsync(request, 64);
        await cache.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Manual cover refresh invalidates while the old decode is still in flight. The
        // follow-up request must start a new load instead of joining the stale one.
        service.Invalidate("test-album-key");
        var second = service.GetAsync(request, 64);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref cache.EnsureCalls) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        cache.Release.TrySetResult(coverFile);
        Assert.NotNull(await first);
        Assert.NotNull(await second);
        Assert.Equal(2, cache.EnsureCalls);

        // The invalidated (old) load must not poison the memory cache with its result.
        Assert.NotNull(await service.GetAsync(request, 64));
        Assert.Equal(2, cache.EnsureCalls);
    }

    private sealed class BlockingCoverCache(string directory, string coverFile) : ICoverCache
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnsureCalls;

        public string CoversDirectory { get; } = directory;

        public string? Resolve(string? coverKey) => coverFile;

        public async Task<string?> EnsureAsync(CoverRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref EnsureCalls);
            Started.TrySetResult();
            return await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public void Invalidate(string? coverKey) { }

        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RelocateAsync(string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
