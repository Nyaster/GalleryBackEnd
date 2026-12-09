using Contracts;
using Entities.Exceptions;
using Entities.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using Service;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace GallerySiteUnitTests;

public sealed class UploadImagePersistenceTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    public async Task UploadImage_PersistenceOrResponseReadFails_OnlyDeletesUncommittedFile(bool saved, bool committed,
        bool trusted)
    {
        using var files = new ImageStagingTestFiles();
        AppImage? addedImage = null;
        var images = new Mock<IAppImageRepository>();
        images.Setup(repository => repository.GetOrCreateTagsAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        images.Setup(repository => repository.AddAsync(It.IsAny<AppImage>(), It.IsAny<CancellationToken>()))
            .Callback((AppImage image, CancellationToken _) => addedImage = image)
            .Returns(Task.CompletedTask);
        images.Setup(repository =>
                repository.GetManagementCardByIdAsync(It.IsAny<int>(), It.IsAny<ImageViewer>(),
                    It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Response read failed."));
        var users = new Mock<IAppUserRepository>();
        users.Setup(repository => repository.GetByIdAsync(7, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadAccount(blocked: false));
        var repositories = new Mock<IRepositoryManager>();
        repositories.SetupGet(repository => repository.AppUser).Returns(users.Object);
        repositories.SetupGet(repository => repository.AppImage).Returns(images.Object);
        var transaction = new Mock<IRepositoryTransaction>();
        repositories.Setup(repository => repository.BeginSerializableTransactionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(transaction.Object);
        if (committed)
            transaction.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        else
            transaction.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Commit failed."));
        if (saved)
            repositories.Setup(repository => repository.SaveAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        else
            repositories.Setup(repository => repository.SaveAsync(It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Save failed."));
        var file = new Mock<IFormFile>();
        file.SetupGet(value => value.Length).Returns(1);
        file.Setup(value => value.OpenReadStream()).Returns(() => new MemoryStream([1]));
        var handler = new Application.Features.Images.UploadImage.Handler(
            new Application.Features.Images.GalleryUploadWriter(repositories.Object, new Uploader(trusted),
                CurrentAccess(trusted), TimeProvider.System),
            files.Stager, Options.Create(new ImageStorageOptions()));

        await Assert.ThrowsAsync<IOException>(() => handler.Handle(new(new AppImageCreationDto
            { ImageFile = file.Object, AiUsage = AiUsageClassification.HumanMade }), CancellationToken.None));

        Assert.NotNull(addedImage);
        Assert.Equal(trusted ? ModerationStatus.Approved : ModerationStatus.Pending, addedImage.ModerationStatus);
        Assert.Equal(committed, files.Storage.Exists(addedImage.StorageKey));
        Assert.Matches(@"^uploads/[a-f0-9]{32}\.png$", addedImage.StorageKey);
        Assert.Equal(ImageStagingTestFiles.Metadata.ContentType, addedImage.ContentType);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(files.Root, ".tmp")));
        images.Verify(
            repository =>
                repository.GetManagementCardByIdAsync(It.IsAny<int>(), It.IsAny<ImageViewer>(),
                    It.IsAny<CancellationToken>()),
            committed ? Times.Once() : Times.Never());
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()),
            saved ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UploadImage_BlockedAtPublication_DoesNotPublishTrustedUpload(bool previouslyBlocked,
        bool previouslyExempt)
    {
        using var files = new ImageStagingTestFiles();
        var users = new Mock<IAppUserRepository>();
        users.SetupSequence(repository => repository.GetByIdAsync(7, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadAccount(blocked: previouslyBlocked))
            .ReturnsAsync(UploadAccount(blocked: true));
        var repositories = new Mock<IRepositoryManager>();
        repositories.SetupGet(repository => repository.AppUser).Returns(users.Object);
        repositories.Setup(repository => repository.BeginSerializableTransactionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IRepositoryTransaction>());
        var file = new Mock<IFormFile>();
        file.SetupGet(value => value.Length).Returns(1);
        file.Setup(value => value.OpenReadStream()).Returns(() => new MemoryStream([1]));
        var handler = new Application.Features.Images.UploadImage.Handler(
            new Application.Features.Images.GalleryUploadWriter(repositories.Object,
                new Uploader(trusted: true, previouslyExempt),
                CurrentAccess(true), TimeProvider.System),
            files.Stager, Options.Create(new ImageStorageOptions()));

        await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(new(new AppImageCreationDto
            { ImageFile = file.Object, AiUsage = AiUsageClassification.HumanMade }), CancellationToken.None));

        repositories.VerifyGet(repository => repository.AppImage, Times.Never);
        repositories.Verify(repository => repository.SaveAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(Directory.EnumerateFiles(files.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("save", false, false)]
    [InlineData("cancel", false, false)]
    [InlineData("lost acknowledgement", true, true)]
    [InlineData("23P01", true, false)] // exclusion constraint
    [InlineData("40001", true, false)] // serialization failure
    [InlineData("40003", true, true)] // statement completion unknown
    [InlineData("08007", true, true)] // transaction resolution unknown
    public async Task VideoAssets_RetainedOnlyWhenCommitOutcomeIsUncertain(string failure, bool commitAttempted,
        bool retainAssets)
    {
        using var request = new CancellationTokenSource();
        var staged = new Mock<IStagedImage>();
        staged.SetupGet(value => value.Metadata).Returns(new InspectedImage(320, 240, "video/mp4", ".mp4"));
        staged.SetupGet(value => value.StorageKey).Returns("videos/original.mp4");
        staged.SetupGet(value => value.PosterKey).Returns("videos/poster.jpg");
        var users = new Mock<IAppUserRepository>();
        users.Setup(value => value.GetByIdAsync(7, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadAccount(false));
        var images = new Mock<IAppImageRepository>();
        images.Setup(value => value.GetOrCreateTagsAsync(It.IsAny<IEnumerable<string>>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var transaction = new Mock<IRepositoryTransaction>();
        Exception error = failure is "save" or "cancel" or "lost acknowledgement"
            ? new IOException(failure)
            : new PostgresException("Commit failed", "ERROR", "ERROR", failure);
        transaction.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).ThrowsAsync(error);
        var repositories = new Mock<IRepositoryManager>();
        repositories.SetupGet(value => value.AppUser).Returns(users.Object);
        repositories.SetupGet(value => value.AppImage).Returns(images.Object);
        repositories.Setup(value => value.BeginSerializableTransactionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(transaction.Object);
        if (failure == "save")
            repositories.Setup(value => value.SaveAsync(It.IsAny<CancellationToken>())).ThrowsAsync(error);
        else if (failure == "cancel")
            repositories.Setup(value => value.SaveAsync(It.IsAny<CancellationToken>()))
                .Callback(() => request.Cancel()).Returns(Task.CompletedTask);
        // The request began with a review bypass that was revoked before the transaction.
        var writer = new Application.Features.Images.GalleryUploadWriter(repositories.Object, new Uploader(true),
            CurrentAccess(false), TimeProvider.System);
        Task Publish() => writer.PublishAsync(staged.Object, [], false, AiUsageClassification.HumanMade, request.Token);
        if (failure == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Publish);
        else Assert.Same(error, await Record.ExceptionAsync(Publish));
        images.Verify(value => value.AddAsync(It.Is<AppImage>(image => image.MediaType == MediaType.Video &&
                                                                       image.PosterKey == "videos/poster.jpg" &&
                                                                       image.ModerationStatus ==
                                                                       ModerationStatus.Pending),
            It.IsAny<CancellationToken>()));
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()),
            commitAttempted ? Times.Once() : Times.Never());
        staged.Verify(value => value.MarkPersisted(), retainAssets ? Times.Once() : Times.Never());
    }

    private static AppUser UploadAccount(bool blocked) => new()
    {
        Id = 7,
        Login = "uploader",
        NormalizedLogin = "UPLOADER",
        PasswordHash = "unused",
        CanUploadImages = true,
        UploadsBlocked = blocked
    };

    private static IRoleAccessService CurrentAccess(bool trusted)
    {
        var service = new Mock<IRoleAccessService>();
        service.Setup(value => value.GetAccessAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccountAccessDto([], trusted ? [AccessPermission.UploadsBypassReview] : []));
        return service.Object;
    }

    private sealed class Uploader(bool trusted, bool exempt = false) : IUserContext
    {
        public int? UserId => 7;
        public string? Login => "uploader";

        public bool HasPermission(string permission) =>
            trusted && permission == AccessPermission.UploadsBypassReview ||
            exempt && permission == AccessPermission.UploadsBypassRestrictions;

        public void RequireAuthenticated()
        {
        }
    }
}