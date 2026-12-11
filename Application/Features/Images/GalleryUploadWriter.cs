using Application.Helpers;
using Contracts;
using Entities.Exceptions;
using Entities.Models;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace Application.Features.Images;

public sealed class GalleryUploadWriter(
    IRepositoryManager repositories,
    IUserContext currentUser,
    IRoleAccessService roleAccess,
    TimeProvider clock)
{
    public Task RequireUploaderAsync(CancellationToken cancellationToken)
        => EnsureUploadAllowedAsync(RequireUserId(),
            currentUser.HasPermission(AccessPermission.UploadsBypassRestrictions),
            cancellationToken);

    private int RequireUserId()
    {
        currentUser.RequireAuthenticated();
        return currentUser.UserId ?? throw new AppForbiddenException("You do not have permission to upload.");
    }

    private async Task EnsureUploadAllowedAsync(int userId, bool bypassRestrictions,
        CancellationToken cancellationToken)
    {
        var user = await repositories.AppUser.GetByIdAsync(userId, false, cancellationToken);
        if (user is null || !UploadAccess.IsAllowed(user, bypassRestrictions))
            throw new AppForbiddenException("You do not have permission to upload images.");
    }

    public static void ValidateAiUsage(AiUsageClassification aiUsage)
    {
        if (aiUsage == AiUsageClassification.Unknown || !Enum.IsDefined(aiUsage))
            throw new ImageUploadValidationError("aiUsage must be HumanMade, AiAssisted, or AiGenerated.");
    }

    public async Task<AppImageDto> PublishAsync(IStagedImage staged, IEnumerable<string> requestedTags,
        bool isPrivate, AiUsageClassification aiUsage, CancellationToken cancellationToken, string? author = null,
        string? description = null)
    {
        if (description is not null &&
            (description.Contains('\0') || System.Text.Encoding.UTF8.GetByteCount(description) > 4096))
            throw new ImageUploadValidationError(
                "Description may contain up to 4096 UTF-8 bytes and cannot contain null characters.");
        UserMadeImage image;
        // Keep the tag status check and link writes atomic with global tag moderation.
        await using (var transaction = await repositories.BeginSerializableTransactionAsync(cancellationToken))
        {
            var userId = RequireUserId();
            var access = await roleAccess.GetAccessAsync(userId, cancellationToken)
                         ?? throw new AppForbiddenException("You do not have permission to upload.");
            await EnsureUploadAllowedAsync(userId,
                access.Permissions.Contains(AccessPermission.UploadsBypassRestrictions),
                cancellationToken);
            var now = clock.GetUtcNow();
            var tags = await repositories.AppImage.GetOrCreateTagsAsync(
                AuthorCredit.WithAuthor(requestedTags, author), now, cancellationToken);
            if (tags.Any(tag => tag.ModerationStatus == TagModerationStatus.Rejected))
                throw new Base400BadRequestException("Rejected tags cannot be used.");
            image = new UserMadeImage
            {
                Source = ImageSource.UserUpload,
                UploadedById = userId,
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
                UploadedAtUtc = now,
                Visibility = isPrivate ? ImageVisibility.Private : ImageVisibility.Gallery,
                ModerationStatus = access.Permissions.Contains(AccessPermission.UploadsBypassReview)
                    ? ModerationStatus.Approved
                    : ModerationStatus.Pending,
                AiUsage = aiUsage,
                MediaType = staged.PosterKey is null ? MediaType.Image : MediaType.Video,
                PosterKey = staged.PosterKey,
                StorageKey = staged.StorageKey,
                ContentType = staged.Metadata.ContentType,
                Width = staged.Metadata.Width,
                Height = staged.Metadata.Height,
                Tags = tags,
                EmbeddingStatus = EmbeddingStatus.Pending
            };
            await repositories.AppImage.AddAsync(image, cancellationToken);
            await repositories.SaveAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Once commit starts, finish it even if the request disconnects.
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception) when (staged.PosterKey is not null && !CommitDefinitelyRejected(exception))
            {
                // A lost commit acknowledgement can leave a committed row. Retain its assets for reconciliation.
                staged.MarkPersisted();
                throw;
            }

            staged.MarkPersisted();
        }

        var card = await repositories.AppImage.GetManagementCardByIdAsync(image.Id,
                       ImageAuthorization.GetViewer(currentUser), cancellationToken)
                   ?? throw new InvalidOperationException("The saved image could not be read.");
        return ImageDtoMapper.ToDto(card, currentUser);
    }

    private static bool CommitDefinitelyRejected(Exception exception)
    {
        if (exception.GetBaseException() is not System.Data.Common.DbException { SqlState: { } state }) return false;
        // Integrity violations and transaction rollbacks are definitive. 40003 means statement completion unknown.
        return state.StartsWith("23", StringComparison.Ordinal) ||
               (state.StartsWith("40", StringComparison.Ordinal) && state != "40003");
    }
}