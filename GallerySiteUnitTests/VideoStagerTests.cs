using Entities.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Service;
using Service.Contracts;
using SkiaSharp;

namespace GallerySiteUnitTests;

public sealed class VideoStagerTests
{
    [Theory]
    [InlineData("h264-aac.mp4", "video/mp4", 64, 48)]
    [InlineData("compatible-brand.mp4", "video/mp4", 64, 48)]
    [InlineData("h264-silent.mp4", "video/mp4", 64, 48)]
    [InlineData("rotated.mp4", "video/mp4", 48, 64)]
    [InlineData("vp8-opus.webm", "video/webm", 64, 48)]
    [InlineData("vp8-silent.webm", "video/webm", 64, 48)]
    [InlineData("vp9-opus.webm", "video/webm", 64, 48)]
    [InlineData("vp9-silent.webm", "video/webm", 64, 48)]
    public async Task SupportedClip_PreservesOriginalAndProducesUprightJpeg(string fixture, string mime,
        int width, int height)
    {
        using var files = new ImageStagingTestFiles();
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var stager = new VideoStager(files.Storage, processor, NullLogger<VideoStager>.Instance);
        var original = File.ReadAllBytes(Fixture(fixture));
        using var stream = new MemoryStream(original);
        var temporaryPath = await files.Storage.SaveTemporaryAsync(stream);
        await using var staged = await stager.StageAsync(temporaryPath);

        Assert.Equal(mime, staged.Metadata.ContentType);
        Assert.Equal((width, height), (staged.Metadata.Width, staged.Metadata.Height));
        Assert.False(File.Exists(temporaryPath));
        Assert.Equal(original, File.ReadAllBytes(files.FullPath(staged.StorageKey)));
        using var poster = SKCodec.Create(files.FullPath(staged.PosterKey!));
        Assert.Equal(SKEncodedImageFormat.Jpeg, poster.EncodedFormat);
        Assert.Equal((width, height), (poster.Info.Width, poster.Info.Height));

        staged.MarkPersisted();
        await staged.DisposeAsync();
        Assert.True(files.Storage.Exists(staged.StorageKey));
        Assert.True(files.Storage.Exists(staged.PosterKey!));
    }

    [Fact]
    public async Task ClipWithBlackOpening_UsesVisibleFrameForPoster()
    {
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var (_, bytes) = await processor.ProcessAsync(Fixture("black-opening.mp4"), CancellationToken.None);

        using var poster = SKBitmap.Decode(bytes);
        Assert.NotNull(poster);
        Assert.InRange(poster.GetPixel(poster.Width / 2, poster.Height / 2).Red, 200, 255);
    }

    [Fact]
    public async Task AnamorphicClip_UsesDisplayAspectRatioAndBoundsThePoster()
    {
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var (metadata, bytes) = await processor.ProcessAsync(Fixture("anamorphic.mp4"), CancellationToken.None);

        Assert.Equal((1600, 400), (metadata.Width, metadata.Height));
        using var poster = SKCodec.Create(new MemoryStream(bytes));
        Assert.Equal((768, 192), (poster.Info.Width, poster.Info.Height));
        using var bitmap = SKBitmap.Decode(bytes);
        Assert.NotNull(bitmap);
        Assert.InRange(bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).Red, 0, 10);
    }

    [Theory]
    [InlineData("unsupported.mp4")]
    [InlineData("generic-matroska.mkv")]
    [InlineData("unsupported-audio.webm")]
    public async Task UnsupportedFile_IsRejectedWithoutMovingCallerOwnedInput(string fixture)
    {
        using var files = new ImageStagingTestFiles();
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var stager = new VideoStager(files.Storage, processor, NullLogger<VideoStager>.Instance);
        using var source = File.OpenRead(Fixture(fixture));
        var input = await files.Storage.SaveTemporaryAsync(source);

        await Assert.ThrowsAsync<UnsupportedVideoFormatException>(() => stager.StageAsync(input));
        Assert.Equal([input], Directory.EnumerateFiles(files.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DisposalBeforeCommit_DeletesBothOwnedFiles()
    {
        using var files = new ImageStagingTestFiles();
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var stager = new VideoStager(files.Storage, processor, NullLogger<VideoStager>.Instance);
        using var source = File.OpenRead(Fixture("h264-silent.mp4"));
        var temporaryPath = await files.Storage.SaveTemporaryAsync(source);
        var staged = await stager.StageAsync(temporaryPath);

        await staged.DisposeAsync();
        await staged.DisposeAsync();

        Assert.Empty(Directory.EnumerateFiles(files.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OriginalMoveCollision_PreservesExistingFileAndRollsBackPoster()
    {
        using var files = new ImageStagingTestFiles();
        using var processor = new VideoProcessor(Options.Create(new VideoUploadOptions()));
        var storage = new Mock<IImageStorage>();
        string? collided = null;
        storage.Setup(s => s.SaveTemporaryAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Returns((Stream stream, CancellationToken token) => files.Storage.SaveTemporaryAsync(stream, token));
        storage.Setup(s =>
                s.MoveTemporaryToFinalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, string key, CancellationToken token) =>
            {
                if (key.EndsWith(".mp4", StringComparison.Ordinal))
                {
                    collided = files.FullPath(key);
                    File.WriteAllText(collided, "existing");
                }

                return files.Storage.MoveTemporaryToFinalAsync(path, key, token);
            });
        storage.Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken token) => files.Storage.DeleteAsync(key, token));
        var stager = new VideoStager(storage.Object, processor, NullLogger<VideoStager>.Instance);
        using var source = File.OpenRead(Fixture("h264-silent.mp4"));
        var temporaryPath = await files.Storage.SaveTemporaryAsync(source);

        await Assert.ThrowsAsync<IOException>(() => stager.StageAsync(temporaryPath));

        Assert.Equal("existing", File.ReadAllText(collided!));
        Assert.True(File.Exists(temporaryPath));
        Assert.Empty(Directory.EnumerateFiles(files.Root, "*.jpg", SearchOption.AllDirectories));
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", name);
}