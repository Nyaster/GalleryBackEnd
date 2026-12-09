using Contracts;
using Entities.Exceptions;
using Entities.Models;
using Microsoft.Extensions.Options;
using Moq;
using Service;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace GallerySiteUnitTests;

public sealed class UploadPermissionHandlerTests
{
    public static IEnumerable<object[]> AccessCases()
    {
        foreach (var admin in new[] { false, true })
        foreach (var approved in new[] { false, true })
        foreach (var enrolled in new[] { false, true })
        foreach (var blocked in new[] { false, true })
            yield return [admin, approved, enrolled, blocked, admin || (!blocked && (approved || enrolled))];
    }

    [Theory]
    [MemberData(nameof(AccessCases))]
    public async Task UploadAccess_EnforcesAllPermissionCombinations(bool admin, bool approved, bool enrolled,
        bool blocked, bool allowed)
    {
        var role = admin ? AppUserRole.Admin : AppUserRole.User;
        var user = User(7, approved, role);
        user.AuthenticatorEnabledAtUtc = enrolled ? DateTimeOffset.UtcNow : null;
        user.UploadsBlocked = blocked;
        var repositories = Repositories(UserRepository(user));
        var stager = new Mock<IImageStager>();
        var handler = UploadHandler(repositories.Object, new TestUser(7, role), stager);
        if (allowed)
            await Assert.ThrowsAsync<ImageUploadValidationError>(() =>
                handler.Handle(UploadCommand(), CancellationToken.None));
        else
            await Assert.ThrowsAsync<AppForbiddenException>(() =>
                handler.Handle(UploadCommand(), CancellationToken.None));
        var reported =
            await new Application.Features.Administration.GetUserUploadPermission.Handler(repositories.Object,
                    new TestUser(1, AppUserRole.Admin), Access(user))
                .Handle(new(7), CancellationToken.None);
        Assert.Equal(allowed, reported.CanUploadImages);
        Assert.Equal(approved, reported.UploadPermissionGranted);
        Assert.Equal(enrolled, reported.AuthenticatorEnabled);
        Assert.Equal(blocked, reported.UploadsBlocked);
        var snapshot = await Access(user).GetAccessAsync(user.Id, CancellationToken.None);
        Assert.Equal(allowed, Shared.DataTransferObjects.AppUserDto.FromUser(user, snapshot!).CanUploadImages);
        stager.Verify(
            service => service.StageAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UploadBlock_PersistsAcrossLegacyGrantsAndRevocations_AndCanBeExplicitlyCleared()
    {
        var user = User(7, false);
        user.AuthenticatorEnabledAtUtc = DateTimeOffset.UtcNow;
        var handler = new Application.Features.Administration.UpdateUserUploadPermission.Handler(
            Repositories(UserRepository(user)).Object, new TestUser(1, AppUserRole.Admin), Access(user));
        Assert.False((await handler.Handle(new(7, true, true), CancellationToken.None)).CanUploadImages);
        Assert.False((await handler.Handle(new(7, false), CancellationToken.None)).CanUploadImages);
        Assert.False((await handler.Handle(new(7, true), CancellationToken.None)).CanUploadImages);
        var restored = await handler.Handle(new(7, false, false), CancellationToken.None);
        Assert.True(restored.CanUploadImages);
        Assert.False(restored.UploadPermissionGranted);
    }

    [Fact]
    public async Task UploadImage_UngrantedModerator_ThrowsForbiddenBeforeFileProcessing()
    {
        var users = UserRepository(User(7, canUploadImages: false));
        var stager = new Mock<IImageStager>();
        var handler = UploadHandler(Repositories(users).Object, new TestUser(7, AppUserRole.Moderator), stager);

        await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(UploadCommand(), CancellationToken.None));

        stager.Verify(
            service => service.StageAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UploadImage_GrantedModerator_ProceedsPastPermissionGate()
    {
        var users = UserRepository(User(7, canUploadImages: true));
        var handler = UploadHandler(Repositories(users).Object, new TestUser(7, AppUserRole.Moderator));

        await Assert.ThrowsAsync<ImageUploadValidationError>(() =>
            handler.Handle(UploadCommand(), CancellationToken.None));
    }

    [Fact]
    public async Task UploadImage_MissingCurrentUserRecord_ThrowsForbidden()
    {
        var users = new Mock<IAppUserRepository>();
        users.Setup(repository => repository.GetByIdAsync(7, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppUser?)null);
        var handler = UploadHandler(Repositories(users).Object, new TestUser(7));

        await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(UploadCommand(), CancellationToken.None));
    }

    [Fact]
    public async Task UpdateUploadPermission_GrantAndRevoke_PersistsBothValues()
    {
        var user = User(12, canUploadImages: false);
        var users = UserRepository(user);
        var repositories = Repositories(users);
        var handler =
            new Application.Features.Administration.UpdateUserUploadPermission.Handler(repositories.Object,
                new TestUser(1, AppUserRole.Admin), Access(user));

        var granted =
            await handler.Handle(new Application.Features.Administration.UpdateUserUploadPermission.Command(12, true),
                CancellationToken.None);
        var revoked =
            await handler.Handle(new Application.Features.Administration.UpdateUserUploadPermission.Command(12, false),
                CancellationToken.None);

        Assert.Equal(12, granted.Id);
        Assert.Equal("target", granted.Login);
        Assert.True(granted.CanUploadImages);
        Assert.False(revoked.CanUploadImages);
        Assert.False(user.CanUploadImages);
        repositories.Verify(repository => repository.SaveAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadPermission_UnknownUser_ReturnsNotFound(bool isUpdate)
    {
        var users = new Mock<IAppUserRepository>();
        users.Setup(repository => repository.GetByIdAsync(404, isUpdate, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppUser?)null);
        var repositories = Repositories(users);

        if (isUpdate)
        {
            var handler =
                new Application.Features.Administration.UpdateUserUploadPermission.Handler(repositories.Object,
                    new TestUser(1, AppUserRole.Admin), Access());
            await Assert.ThrowsAsync<Base404ReturnException>(() => handler.Handle(
                new Application.Features.Administration.UpdateUserUploadPermission.Command(404, true),
                CancellationToken.None));
        }
        else
        {
            var handler =
                new Application.Features.Administration.GetUserUploadPermission.Handler(repositories.Object,
                    new TestUser(1, AppUserRole.Admin), Access());
            await Assert.ThrowsAsync<Base404ReturnException>(() => handler.Handle(
                new Application.Features.Administration.GetUserUploadPermission.Command(404), CancellationToken.None));
        }
    }

    [Fact]
    public async Task UploadPermission_Moderator_IsForbidden()
    {
        var users = new Mock<IAppUserRepository>();
        var handler = new Application.Features.Administration.GetUserUploadPermission.Handler(
            Repositories(users).Object, new TestUser(1, AppUserRole.Moderator), Access());

        await Assert.ThrowsAsync<AppForbiddenException>(() => handler.Handle(
            new Application.Features.Administration.GetUserUploadPermission.Command(12), CancellationToken.None));

        users.Verify(
            repository => repository.GetByIdAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Application.Features.Images.UploadImage.Handler UploadHandler(IRepositoryManager repositories,
        IUserContext currentUser,
        Mock<IImageStager>? stager = null)
        => new(
            new Application.Features.Images.GalleryUploadWriter(repositories, currentUser, Access(),
                TimeProvider.System),
            (stager ?? new Mock<IImageStager>()).Object,
            Options.Create(new ImageStorageOptions()));

    private static Application.Features.Images.UploadImage.Command UploadCommand()
        => new(new AppImageCreationDto());

    private static Mock<IAppUserRepository> UserRepository(AppUser user)
    {
        var repository = new Mock<IAppUserRepository>();
        repository.Setup(service => service.GetByIdAsync(user.Id, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        return repository;
    }

    private static Mock<IRepositoryManager> Repositories(Mock<IAppUserRepository> users)
    {
        var repositories = new Mock<IRepositoryManager>();
        repositories.SetupGet(repository => repository.AppUser).Returns(users.Object);
        repositories.Setup(repository => repository.SaveAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return repositories;
    }

    private static IRoleAccessService Access(AppUser? user = null)
    {
        var access = new Mock<IRoleAccessService>();
        if (user is not null)
            access.Setup(service => service.GetAccessAsync(user.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AccountAccessDto([], user.Roles.Contains(AppUserRole.Admin)
                    ? [AccessPermission.UploadsBypassRestrictions]
                    : []));
        return access.Object;
    }

    private static AppUser User(int id, bool canUploadImages, params AppUserRole[] roles) => new()
    {
        Id = id,
        Login = "target",
        NormalizedLogin = "TARGET",
        PasswordHash = "unused",
        Roles = roles.Length == 0 ? [AppUserRole.User] : [.. roles],
        CanUploadImages = canUploadImages,
        CreatedAtUtc = DateTimeOffset.UtcNow
    };

    private sealed class TestUser(int? userId, params AppUserRole[] roles) : IUserContext
    {
        public int? UserId => userId;
        public string? Login => "tester";

        public bool HasPermission(string permission) => roles.Any(role =>
            Entities.Models.AccessPermission.HasLegacyPermission(role.ToString(), permission));

        public void RequireAuthenticated()
        {
        }
    }
}