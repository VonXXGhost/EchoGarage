using EchoGarage.Core.Models;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Logging;
using EchoGarage.Infrastructure.Tagging;

namespace EchoGarage.Tests;

public sealed class TagPicturePreservationTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly TagLibTagService _tags;

    public TagPicturePreservationTests()
    {
        var paths = new AppPaths(_workspace.Combine("state"));
        paths.EnsureCreated();
        _tags = new TagLibTagService(new FileLogger(paths));
    }

    [Fact]
    public void Write_ReplacingFrontCover_PreservesBackAndBookletPictures()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "preserve-on-replace.wav"));
        var originalFront = TestAudio.CoverBytes();
        var backCover = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x11 };
        var booklet = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x22, 0x33 };

        SeedPictures(
            path,
            new TagLib.Picture(new TagLib.ByteVector(originalFront))
            {
                Type = TagLib.PictureType.FrontCover,
                MimeType = "image/png",
                Description = "Front"
            },
            new TagLib.Picture(new TagLib.ByteVector(backCover))
            {
                Type = TagLib.PictureType.BackCover,
                MimeType = "image/jpeg",
                Description = "Back"
            },
            new TagLib.Picture(new TagLib.ByteVector(booklet))
            {
                Type = TagLib.PictureType.LeafletPage,
                MimeType = "image/png",
                Description = "Booklet"
            });

        var updatedFront = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x99 };
        _tags.Write(path, new TagEditModel
        {
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            Album = "Demo Album A",
            NewCoverBytes = updatedFront,
            NewCoverMime = "image/jpeg"
        });

        using var verify = TagLib.File.Create(path);
        var pictures = verify.Tag.Pictures;
        Assert.Equal(3, pictures.Length);

        var front = Assert.Single(pictures, p => p.Type == TagLib.PictureType.FrontCover);
        Assert.Equal(updatedFront, front.Data.Data);
        Assert.Equal("image/jpeg", front.MimeType);

        var back = Assert.Single(pictures, p => p.Type == TagLib.PictureType.BackCover);
        Assert.Equal(backCover, back.Data.Data);

        var leaflet = Assert.Single(pictures, p => p.Type == TagLib.PictureType.LeafletPage);
        Assert.Equal(booklet, leaflet.Data.Data);
    }

    [Fact]
    public void Write_RemoveCover_RemovesFrontCoverAndPreservesOtherPictures()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "preserve-on-remove.wav"));
        var frontCover = TestAudio.CoverBytes();
        var backCover = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x44 };

        SeedPictures(
            path,
            new TagLib.Picture(new TagLib.ByteVector(frontCover))
            {
                Type = TagLib.PictureType.FrontCover,
                MimeType = "image/png",
                Description = "Front"
            },
            new TagLib.Picture(new TagLib.ByteVector(backCover))
            {
                Type = TagLib.PictureType.BackCover,
                MimeType = "image/jpeg",
                Description = "Back"
            });

        _tags.Write(path, new TagEditModel
        {
            Title = "Demo Track 01",
            Artist = "Demo Artist",
            Album = "Demo Album A",
            RemoveCover = true
        });

        using var verify = TagLib.File.Create(path);
        var remaining = Assert.Single(verify.Tag.Pictures);
        Assert.Equal(TagLib.PictureType.BackCover, remaining.Type);
        Assert.Equal(backCover, remaining.Data.Data);
    }

    [Fact]
    public void Write_RemoveCover_WhenOnlyFallbackPictureExists_RemovesIt()
    {
        var path = TestAudio.CreateWav(_workspace.Combine("media", "remove-single-fallback.wav"));
        SeedPictures(
            path,
            new TagLib.Picture(new TagLib.ByteVector(TestAudio.CoverBytes()))
            {
                Type = TagLib.PictureType.Other,
                MimeType = "image/png",
                Description = "Single"
            });

        _tags.Write(path, new TagEditModel
        {
            Title = "Demo Track 01",
            RemoveCover = true
        });

        using var verify = TagLib.File.Create(path);
        Assert.Empty(verify.Tag.Pictures);
    }

    private static void SeedPictures(string path, params TagLib.IPicture[] pictures)
    {
        using var file = TagLib.File.Create(path);
        var tag = file.GetTag(TagLib.TagTypes.Id3v2, true);
        tag.Title = "Demo Track 01";
        tag.Performers = ["Demo Artist"];
        tag.Album = "Demo Album A";
        tag.Pictures = pictures;
        file.Save();
    }

    public void Dispose() => _workspace.Dispose();
}
