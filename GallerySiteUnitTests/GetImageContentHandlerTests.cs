using Application.Features.Images.GetImageContent;
using Contracts;
using Entities.Exceptions;
using Entities.Models;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Service;
using Service.Contracts;

namespace GallerySiteUnitTests;

public sealed class GetImageContentHandlerTests
{
    [Fact]
    public async Task Handle_JpegSourceRequestedAsJpeg_ReturnsOriginalWithoutConversion()
    {
        var image = Image("image/jpeg", uploadedById: 7);
        var repositories = Repositories(image);
        var storage = new Mock<IImageStorage>();
        storage.Setup(service => service.Exists(image.StorageKey)).Returns(true);
        storage.Setup(service => service.OpenReadAsync(image.StorageKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([1, 2, 3]));
        var processor = new Mock<IImageProcessor>();
        var cache = new Mock<IImageDerivativeCache>();
        var handler = new Handler(repositories.Object, storage.Object, processor.Object, cache.Object, new TestUser(7));

        var result = await handler.Handle(new Command(image.Id, ImageContentFormat.Jpeg), CancellationToken.None);

        Assert.Equal("image/jpeg", result.ContentType);
        await using (result.Stream)
            Assert.Equal([1, 2, 3], await ReadAsync(result.Stream));
        cache.Verify(service => service.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<ImageDerivativeVariant>(),
            It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()), Times.Never);
        processor.Verify(service => service.ConvertToJpegAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_NonJpegSourceRequestedAsJpeg_UsesDerivativeCache()
    {
        var image = Image("image/png", uploadedById: 7);
        var repositories = Repositories(image);
        var storage = new Mock<IImageStorage>();
        storage.Setup(service => service.Exists(image.StorageKey)).Returns(true);
        var processor = new Mock<IImageProcessor>();
        var cache = new Mock<IImageDerivativeCache>();
        cache.Setup(service => service.GetOrCreateAsync(image.StorageKey, ImageDerivativeVariants.JpegV1,
                It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([4, 5]));
        var handler = new Handler(repositories.Object, storage.Object, processor.Object, cache.Object, new TestUser(7));

        var result = await handler.Handle(new Command(image.Id, ImageContentFormat.Jpeg), CancellationToken.None);

        Assert.Equal("image/jpeg", result.ContentType);
        await using (result.Stream)
            Assert.Equal([4, 5], await ReadAsync(result.Stream));
        cache.Verify(service => service.GetOrCreateAsync(image.StorageKey, ImageDerivativeVariants.JpegV1,
            It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_UnauthorizedImage_DoesNotAccessStorageOrCache()
    {
        var image = Image("image/png", uploadedById: 7);
        image.Visibility = ImageVisibility.Private;
        var storage = new Mock<IImageStorage>();
        var cache = new Mock<IImageDerivativeCache>();
        var handler = new Handler(Repositories(image).Object, storage.Object, new Mock<IImageProcessor>().Object,
            cache.Object, new TestUser(8));

        await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(new Command(image.Id, ImageContentFormat.Jpeg), CancellationToken.None));

        storage.Verify(service => service.Exists(It.IsAny<string>()), Times.Never);
        cache.Verify(service => service.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<ImageDerivativeVariant>(),
            It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_PreviewRequested_UsesPreviewDerivativeCache()
    {
        var image = Image("image/jpeg", uploadedById: 7);
        var repositories = Repositories(image);
        var storage = new Mock<IImageStorage>();
        storage.Setup(service => service.Exists(image.StorageKey)).Returns(true);
        var processor = new Mock<IImageProcessor>();
        var cache = new Mock<IImageDerivativeCache>();
        cache.Setup(service => service.GetOrCreateAsync(image.StorageKey, ImageDerivativeVariants.PreviewJpeg768V1,
                It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([6, 7]));
        var handler = new Handler(repositories.Object, storage.Object, processor.Object, cache.Object, new TestUser(7));

        var result = await handler.Handle(new Command(image.Id, ImageContentFormat.Preview), CancellationToken.None);

        Assert.Equal("image/jpeg", result.ContentType);
        await using (result.Stream)
            Assert.Equal([6, 7], await ReadAsync(result.Stream));
        cache.Verify(service => service.GetOrCreateAsync(image.StorageKey, ImageDerivativeVariants.PreviewJpeg768V1,
            It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_WarmPreviewWithAccessDeniedOrMissingOriginal_DoesNotConsultCache(bool unauthorized)
    {
        var image = Image("image/png", uploadedById: 7);
        image.Visibility = ImageVisibility.Private;
        var storage = new Mock<IImageStorage>();
        storage.Setup(service => service.Exists(It.IsAny<string>())).Returns(true);
        storage.Setup(service => service.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([8, 9]));
        using var realCache = new LocalImageDerivativeCache(storage.Object,
            NullLogger<LocalImageDerivativeCache>.Instance, Options.Create(new ImageStorageOptions()));
        await using (var warm = await realCache.GetOrCreateAsync(image.StorageKey,
                         ImageDerivativeVariants.PreviewJpeg768V1, (_, _) => throw new InvalidOperationException()))
            Assert.Equal([8, 9], await ReadAsync(warm));
        storage.Invocations.Clear();
        storage.Setup(service => service.Exists(image.StorageKey)).Returns(false);
        var cache = new Mock<IImageDerivativeCache>();
        cache.Setup(service => service.GetOrCreateAsync(It.IsAny<string>(), It.IsAny<ImageDerivativeVariant>(),
                It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()))
            .Returns((string key, ImageDerivativeVariant variant, Func<Stream, CancellationToken, Task<Stream>> factory,
                CancellationToken token) => realCache.GetOrCreateAsync(key, variant, factory, token));
        var handler = new Handler(Repositories(image).Object, storage.Object, new Mock<IImageProcessor>().Object,
            cache.Object, new TestUser(unauthorized ? 8 : 7));

        if (unauthorized)
        {
            await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(
                new Command(image.Id, ImageContentFormat.Preview), CancellationToken.None));
            storage.VerifyNoOtherCalls();
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(
                new Command(image.Id, ImageContentFormat.Preview), CancellationToken.None));
            storage.Verify(service => service.Exists(image.StorageKey), Times.Once);
            storage.VerifyNoOtherCalls();
        }
        cache.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ImageContentFormat.Original)]
    [InlineData(ImageContentFormat.Jpeg)]
    public async Task Handle_ReviewQueuePermission_RejectsFullContent(ImageContentFormat format)
    {
        var image = Image("image/jpeg", uploadedById: 7);
        var storage = new Mock<IImageStorage>(MockBehavior.Strict);
        var repositories = Repositories(image);
        Mock.Get(repositories.Object.AppImage)
            .Setup(repository => repository.GetReviewMetadataByIdAsync(image.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImageReadTestData.Metadata(image));
        var handler = new Handler(repositories.Object, storage.Object, Mock.Of<IImageProcessor>(),
            Mock.Of<IImageDerivativeCache>(), new TestUser(8, AccessPermission.ImagesReviewQueue));

        await Assert.ThrowsAsync<AppForbiddenException>(() =>
            handler.Handle(new Command(image.Id, format, ForModeration: true), CancellationToken.None));
    }

    [Fact]
    public async Task Handle_ReviewQueuePermission_UsesOnlyScopedPreviewMetadata()
    {
        var image = Image("image/jpeg", uploadedById: 7);
        var repositories = Repositories(image);
        var repository = Mock.Get(repositories.Object.AppImage);
        repository.Setup(value => value.GetReviewMetadataByIdAsync(image.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImageReadTestData.Metadata(image));
        var storage = new Mock<IImageStorage>();
        storage.Setup(value => value.Exists(image.StorageKey)).Returns(true);
        var cache = new Mock<IImageDerivativeCache>();
        cache.Setup(value => value.GetOrCreateAsync(image.StorageKey, ImageDerivativeVariants.PreviewJpeg768V1,
                It.IsAny<Func<Stream, CancellationToken, Task<Stream>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([6, 7]));
        var handler = new Handler(repositories.Object, storage.Object, Mock.Of<IImageProcessor>(), cache.Object,
            new TestUser(8, AccessPermission.ImagesReviewQueue));

        var result = await handler.Handle(new Command(image.Id, ImageContentFormat.Preview, ForModeration: true),
            CancellationToken.None);
        await using var stream = result.Stream;
        Assert.Equal([6, 7], await ReadAsync(stream));

        await Assert.ThrowsAsync<AppForbiddenException>(() =>
            handler.Handle(new Command(image.Id, ImageContentFormat.Preview), CancellationToken.None));
        repository.Verify(value => value.GetMetadataByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Mock<IRepositoryManager> Repositories(AppImage image)
    {
        var images = new Mock<IAppImageRepository>();
        images.Setup(repository => repository.GetReadableMetadataByIdAsync(image.Id, It.IsAny<ImageViewer>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => ImageReadTestData.Metadata(image));
        var repositories = new Mock<IRepositoryManager>();
        repositories.SetupGet(repository => repository.AppImage).Returns(images.Object);
        return repositories;
    }

    private static AppImage Image(string contentType, int uploadedById) => new UserMadeImage
    {
        Id = 42,
        UploadedById = uploadedById,
        UploadedAtUtc = DateTimeOffset.UtcNow,
        Visibility = ImageVisibility.Gallery,
        ModerationStatus = ModerationStatus.Pending,
        StorageKey = "uploads/source.png",
        ContentType = contentType,
        Width = 10,
        Height = 10
    };

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        return output.ToArray();
    }

    private sealed class TestUser(int userId, params string[] permissions) : IUserContext
    {
        public int? UserId => userId;
        public string? Login => "tester";
        public bool HasPermission(string permission) => permissions.Contains(permission);
        public void RequireAuthenticated() { }
    }
}
