using Application.Helpers;
using Contracts;
using Entities.Exceptions;
using Entities.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Repository;
using Shared.DataTransferObjects;

namespace Infrastructure.Persistence;

public sealed class AppImageRepository(RepositoryContext context) : IAppImageRepository
{
    public Task<AppImage?> GetByIdAsync(int id, bool trackChanges, CancellationToken cancellationToken = default)
        => ImageQuery(trackChanges).SingleOrDefaultAsync(image => image.Id == id, cancellationToken);

    public Task<AppImage?> GetWithTagsByIdAsync(int id, CancellationToken cancellationToken = default)
        => context.Images.Include(image => image.Tags).SingleOrDefaultAsync(image => image.Id == id, cancellationToken);

    public Task<ImageMetadata?> GetMetadataByIdAsync(int id, CancellationToken cancellationToken = default)
        => ReadMetadataAsync(ImageQuery(false), id, false, cancellationToken);

    public Task<ImageMetadata?> GetReviewMetadataByIdAsync(int id, CancellationToken cancellationToken = default)
        => ReadMetadataAsync(ImageQuery(false).Where(image =>
                image.DeletedAtUtc != null || image.ModerationStatus == ModerationStatus.Pending), id, false,
            cancellationToken);

    public Task<ImageMetadata?> GetReadableMetadataByIdAsync(int id, ImageViewer viewer,
        CancellationToken cancellationToken = default)
        => ReadMetadataAsync(VisibleImageQuery(viewer), id, viewer.UserId is null, cancellationToken);

    private static Task<ImageMetadata?> ReadMetadataAsync(IQueryable<AppImage> query, int id, bool guestFiltered,
        CancellationToken cancellationToken)
        => query.Where(image => image.Id == id)
            .Select(image => new ImageMetadata(image.Id, image.UploadedById, image.Visibility,
                image.ModerationStatus, image.DeletedAtUtc, image.StorageKey, image.ContentType,
                image.Embedding != null, guestFiltered, image.MediaType, image.PosterKey))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<ImageCard?> GetCardByIdAsync(int id, ImageViewer viewer, CancellationToken cancellationToken = default)
        => ImageCardQuery.Project(VisibleImageQuery(viewer).Where(image => image.Id == id), viewer,
                guestFiltered: viewer.UserId is null)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<ImageCard?> GetManagementCardByIdAsync(int id, ImageViewer viewer,
        CancellationToken cancellationToken = default)
        => ImageCardQuery.Project(ImageQuery(false).Where(image => image.Id == id), viewer)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<(List<ImageCard> Images, int Total)> SearchAsync(SearchImageDto request, ImageViewer viewer,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(request.Page, 1);
        var pageSize = Math.Clamp(request.PageSize, 1, 50);
        var hasRandomSeed = RandomSortSeed.TryGetValue(request.RandomSeed, out var randomSeed);
        if (request.Sort == ImageSort.Random && !hasRandomSeed)
            throw new InvalidOperationException("A valid random sort seed is required.");
        var query = VisibleImageQuery(viewer).Where(IsDiscoverable());
        if (!request.IncludeVideos) query = query.Where(image => image.MediaType == MediaType.Image);
        query = request.Kind switch
        {
            ImageKind.Official => query.Where(image => image.Source == ImageSource.Scraped),
            ImageKind.Fan => query.Where(image => image.Source == ImageSource.UserUpload),
            _ => query
        };
        query = ApplyAiUsageFilter(query, request.AiUsage);

        query = ApplyTagFilters(query, request.Tags, request.ExcludedTags, request.Author);

        query = ApplySort(query, request.Sort, randomSeed);
        var total = await query.CountAsync(cancellationToken);
        var images = await ReadPageAsync(query, page, pageSize, total, viewer, cancellationToken);
        return (images, total);
    }

    public async Task<(List<ImageCard> Images, int Total)> GetUploadedByUserAsync(int userId, bool includeHidden,
        int page, int pageSize, ImageViewer viewer, CancellationToken cancellationToken = default,
        bool includeVideos = false)
    {
        var query = ImageQuery(false).ApplyViewerVisibility(context, viewer.UserId ?? userId).Where(image =>
            (includeVideos || image.MediaType == MediaType.Image) && image.UploadedById == userId &&
            (includeHidden || image.DeletedAtUtc == null));
        var total = await query.CountAsync(cancellationToken);
        var size = Math.Clamp(pageSize, 1, 50);
        var images = await ReadPageAsync(
            query.OrderByDescending(image => image.UploadedAtUtc).ThenByDescending(image => image.Id),
            page, size, total, viewer, cancellationToken);
        return (images, total);
    }

    public async Task<(List<ImageCard> Images, int Total)> GetLikedByUserAsync(int userId, int page, int pageSize,
        ImageViewer viewer, CancellationToken cancellationToken = default,
        IReadOnlyList<AiUsageClassification>? aiUsage = null, bool includeVideos = false)
    {
        // An authenticated personal feed can project cards without viewer-specific details.
        var visible = ImageQuery(false).ApplyViewerVisibility(context, viewer.UserId ?? userId);
        if (!includeVideos) visible = visible.Where(image => image.MediaType == MediaType.Image);
        var discoverable = ApplyAiUsageFilter(visible.Where(IsDiscoverable()), aiUsage);
        // Join the unique (ImageId, UserId) like instead of looking its timestamp up
        // for every candidate. The existing user/time/image index can supply page order.
        var query = context.ImageLikes.AsNoTracking().Where(like => like.UserId == userId)
            .Join(discoverable, like => like.ImageId, image => image.Id,
                (like, image) => new { Image = image, like.CreatedAtUtc });
        var total = await query.CountAsync(cancellationToken);
        var size = Math.Clamp(pageSize, 1, 50);
        var ordered = query.OrderByDescending(like => like.CreatedAtUtc)
            .ThenByDescending(like => like.Image.Id).Select(like => like.Image);
        var images = await ReadPageAsync(ordered, page, size, total, viewer, cancellationToken);
        return (images, total);
    }

    public async Task<(List<ImageCard> Images, int Total)> GetRecommendationsAsync(int imageId, int page, int pageSize,
        ImageViewer viewer, CancellationToken cancellationToken = default,
        IReadOnlyList<AiUsageClassification>? aiUsage = null, bool includeVideos = false)
    {
        var visible = VisibleImageQuery(viewer);
        var embedding = await visible.Where(image => image.Id == imageId)
            .Select(image => image.Embedding).SingleOrDefaultAsync(cancellationToken);
        if (embedding is null)
            return ([], 0);
        var size = Math.Clamp(pageSize, 1, 50);
        var normalizedPage = Math.Max(page, 1);
        var query = visible.Where(IsDiscoverable())
            .Where(image => includeVideos || image.MediaType == MediaType.Image)
            .Where(image => image.Id != imageId && image.Embedding != null);
        query = ApplyAiUsageFilter(query, aiUsage);
        query = query
            .OrderBy(image => image.Embedding!.L2Distance(embedding))
            .ThenBy(image => image.Id);
        var total = await query.CountAsync(cancellationToken);
        var images = await ReadPageAsync(query, normalizedPage, size, total, viewer, cancellationToken);
        return (images, total);
    }

    public Task<List<ImageCard>> GetPendingAsync(int page, int pageSize, ImageViewer viewer,
        CancellationToken cancellationToken = default, bool includeVideos = false)
        => ReadModerationPageAsync(ImageQuery(false).Where(image => includeVideos || image.MediaType == MediaType.Image)
                .Where(image => image.DeletedAtUtc == null && image.ModerationStatus == ModerationStatus.Pending)
                .OrderBy(image => image.UploadedAtUtc).ThenBy(image => image.Id), page, pageSize, viewer,
            cancellationToken);

    public Task<List<ImageCard>> GetHiddenAsync(int page, int pageSize, ImageViewer viewer,
        CancellationToken cancellationToken = default, bool includeVideos = false)
        => ReadModerationPageAsync(ImageQuery(false).Where(image => image.DeletedAtUtc != null &&
                                                                    (includeVideos ||
                                                                     image.MediaType == MediaType.Image))
                .OrderByDescending(image => image.DeletedAtUtc).ThenByDescending(image => image.Id),
            page, pageSize, viewer, cancellationToken);

    public Task<List<ImageTag>> GetByNormalizedNamesAsync(IEnumerable<string> normalizedTags,
        CancellationToken cancellationToken = default)
    {
        var names = normalizedTags.Distinct().ToArray();
        return context.Tags.Where(tag => names.Contains(tag.NormalizedName)).ToListAsync(cancellationToken);
    }

    public async Task<List<ImageTag>> GetOrCreateTagsAsync(IEnumerable<string> tagNames, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var cleaned = tagNames.Select(NormalizeTag).Where(tag => tag.Length > 0).Distinct().Take(20).ToArray();
        if (cleaned.Any(tag => tag.Contains('\0') || tag.EnumerateRunes().Count() > ImageTag.MaximumNameLength))
            throw new Base400BadRequestException(
                $"Tags may contain up to {ImageTag.MaximumNameLength} characters and cannot contain null characters.");
        var existing = await GetByNormalizedNamesAsync(cleaned, cancellationToken);
        var known = existing.Select(tag => tag.NormalizedName).ToHashSet();
        var newTags = cleaned.Where(tag => known.Add(tag)).Select(tag => new ImageTag
        {
            Name = tag,
            NormalizedName = tag,
            CreatedAtUtc = now,
            ModerationStatus = TagModerationStatus.Pending
        }).ToList();
        if (newTags.Count > 0)
            await context.Tags.AddRangeAsync(newTags, cancellationToken);
        existing.AddRange(newTags);
        return existing;
    }

    public Task<List<ImageTag>> GetTagSuggestionsAsync(string normalizedQuery, int limit, ImageViewer viewer,
        CancellationToken cancellationToken = default, bool includeVideos = false)
    {
        var images = VisibleImageQuery(viewer).Where(IsDiscoverable());
        if (!includeVideos) images = images.Where(image => image.MediaType == MediaType.Image);
        var eligible = images.Select(image => image.Id);
        return context.Tags.AsNoTracking().Where(tag => tag.ModerationStatus == TagModerationStatus.Approved)
            .Where(tag => tag.AppImages.Any(image => eligible.Contains(image.Id)))
            .Where(tag => EF.Functions.ILike(tag.NormalizedName, $"{EscapeLike(normalizedQuery)}%", "\\"))
            .OrderByDescending(tag => tag.AppImages.Count(image => eligible.Contains(image.Id)))
            .ThenBy(tag => tag.Name).Take(Math.Clamp(limit, 1, 50)).ToListAsync(cancellationToken);
    }

    public async Task<(List<AdminTagDto> Tags, int Total)> GetTagsAsync(TagModerationStatus status, int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var query = context.Tags.AsNoTracking().Where(tag => tag.ModerationStatus == status)
            .OrderBy(tag => tag.CreatedAtUtc).ThenBy(tag => tag.Id);
        var total = await query.CountAsync(cancellationToken);
        var size = Math.Clamp(pageSize, 1, 50);
        var offset = ((long)Math.Max(page, 1) - 1) * size;
        if (offset >= total)
            return ([], total);
        var tags = await query.Skip((int)offset).Take(size)
            .Select(tag => new AdminTagDto(tag.Id, tag.Name, tag.ModerationStatus, tag.CreatedAtUtc,
                tag.AppImages.Count))
            .ToListAsync(cancellationToken);
        return (tags, total);
    }

    public Task<ImageTag?> GetTagByIdAsync(int id, bool trackChanges, CancellationToken cancellationToken = default)
    {
        var query = trackChanges ? context.Tags : context.Tags.AsNoTracking();
        return query.Include(tag => tag.AppImages).ThenInclude(image => image.Tags)
            .SingleOrDefaultAsync(tag => tag.Id == id, cancellationToken);
    }

    public Task<List<AppImage>> GetByExternalMediaIdsAsync(IEnumerable<int> mediaIds, bool trackChanges,
        CancellationToken cancellationToken = default)
    {
        var ids = mediaIds.Distinct().ToArray();
        return ImageQuery(trackChanges).Include(image => image.Tags)
            .Where(image => image.Source == ImageSource.Scraped && image.ExternalMediaId != null &&
                            ids.Contains(image.ExternalMediaId.Value))
            .ToListAsync(cancellationToken);
    }

    public Task AddAsync(AppImage image, CancellationToken cancellationToken = default)
        => context.Images.AddAsync(image, cancellationToken).AsTask();

    public Task AddRangeAsync(IEnumerable<AppImage> images, CancellationToken cancellationToken = default)
        => context.Images.AddRangeAsync(images, cancellationToken);

    public async Task<List<int>> ClaimPendingEmbeddingsAsync(int batchSize, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var leaseExpires = now.AddMinutes(15);
        // Materialize the non-composable UPDATE directly, returning only the claimed IDs.
        return await context.Database.SqlQuery<int>($"""
                                                     UPDATE "Images" SET "EmbeddingStatus" = {"Processing"}, "EmbeddingAttempts" = "EmbeddingAttempts" + 1,
                                                         "EmbeddingError" = NULL, "EmbeddingLeaseExpiresAtUtc" = {leaseExpires}
                                                     WHERE "Id" IN (
                                                         SELECT "Id" FROM "Images"
                                                         WHERE "DeletedAtUtc" IS NULL AND ("EmbeddingStatus" = {"Pending"} OR
                                                             ("EmbeddingStatus" = {"Processing"} AND "EmbeddingLeaseExpiresAtUtc" < {now}))
                                                         ORDER BY "UploadedAtUtc" FOR UPDATE SKIP LOCKED LIMIT {Math.Clamp(batchSize, 1, 50)}
                                                     ) RETURNING "Id" AS "Value"
                                                     """).ToListAsync(cancellationToken);
    }

    private IQueryable<AppImage> ImageQuery(bool trackChanges)
        => trackChanges ? context.Images : context.Images.AsNoTracking();

    private IQueryable<AppImage> VisibleImageQuery(ImageViewer viewer)
    {
        var query = ImageQuery(false).ApplyViewerVisibility(context, viewer.UserId);
        return viewer.UserId is null ? query.Where(GuestImageQuery.IsEligible) : query;
    }

    private static Task<List<ImageCard>> ReadPageAsync(IQueryable<AppImage> query, int page, int pageSize,
        int total, ImageViewer viewer, CancellationToken cancellationToken)
    {
        var offset = ((long)Math.Max(page, 1) - 1) * pageSize;
        return offset >= total
            ? Task.FromResult(new List<ImageCard>())
            : ImageCardQuery.Project(query.Skip((int)offset).Take(pageSize), viewer).ToListAsync(cancellationToken);
    }

    private static Task<List<ImageCard>> ReadModerationPageAsync(IQueryable<AppImage> query, int page, int pageSize,
        ImageViewer viewer, CancellationToken cancellationToken)
    {
        var size = Math.Clamp(pageSize, 1, 50);
        var offset = ((long)Math.Max(page, 1) - 1) * size;
        return offset > int.MaxValue
            ? Task.FromResult(new List<ImageCard>())
            : ImageCardQuery.Project(query.Skip((int)offset).Take(size), viewer).ToListAsync(cancellationToken);
    }

    private static System.Linq.Expressions.Expression<Func<AppImage, bool>> IsDiscoverable()
        => image => image.DeletedAtUtc == null && image.Visibility == ImageVisibility.Gallery &&
                    image.ModerationStatus == ModerationStatus.Approved;

    internal static IQueryable<AppImage> ApplySort(IQueryable<AppImage> query, ImageSort sort, long randomSeed)
        => sort switch
        {
            ImageSort.Oldest => query.OrderBy(image => image.UploadedAtUtc).ThenBy(image => image.Id),
            ImageSort.MediaId => query.OrderByDescending(image => image.ExternalMediaId)
                .ThenByDescending(image => image.UploadedAtUtc),
            ImageSort.Random => query.OrderBy(image => PostgreSqlHashFunctions.HashInt4Extended(image.Id, randomSeed))
                .ThenBy(image => image.Id),
            _ => query.OrderByDescending(image => image.FirstImportedAtUtc ?? image.UploadedAtUtc)
                .ThenByDescending(image => image.Id)
        };

    private static IQueryable<AppImage> ApplyAiUsageFilter(IQueryable<AppImage> query,
        IReadOnlyList<AiUsageClassification>? aiUsage)
    {
        if (aiUsage is null || aiUsage.Count == 0)
            return query;
        var values = aiUsage.Distinct().ToArray();
        return query.Where(image => values.Contains(image.AiUsage));
    }

    internal static IQueryable<AppImage> ApplyTagFilters(IQueryable<AppImage> query,
        IReadOnlyList<string>? tags, IReadOnlyList<string>? excludedTags, string? author = null)
    {
        var normalizedTags = NormalizeTags(tags);
        var normalizedExcludedTags = NormalizeTags(excludedTags);
        if (!string.IsNullOrWhiteSpace(author))
            normalizedTags.Add(NormalizeTag(AuthorCredit.ToTag(author)));

        if (normalizedTags.Count > 0)
            query = query.Where(image => normalizedTags.All(tag => image.Tags.Any(imageTag =>
                imageTag.NormalizedName == tag && imageTag.ModerationStatus == TagModerationStatus.Approved)));

        if (normalizedExcludedTags.Count > 0)
            query = query.Where(image => !image.Tags.Any(imageTag =>
                normalizedExcludedTags.Contains(imageTag.NormalizedName) &&
                imageTag.ModerationStatus == TagModerationStatus.Approved));

        return query;
    }

    private static List<string> NormalizeTags(IReadOnlyList<string>? tags)
        => tags?.Select(NormalizeTag).Where(tag => tag.Length > 0).Distinct().Take(20).ToList() ?? [];

    private static string NormalizeTag(string value) => value.Trim().ToLowerInvariant();

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}