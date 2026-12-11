using Entities.Models;
using Application.Helpers;
using Contracts;
using Entities.Exceptions;
using MediatR;
using Service.Contracts;

namespace Application.Features.Images.GetImageContent;

public sealed class Handler(
    IRepositoryManager repositories,
    IImageStorage storage,
    IImageProcessor processor,
    IImageDerivativeCache derivativeCache,
    IUserContext currentUser)
    : IRequestHandler<Command, ImageContent>
{
    public async Task<ImageContent> Handle(Command request, CancellationToken cancellationToken)
    {
        ImageMetadata image;
        if (request.ForModeration)
        {
            currentUser.RequireAuthenticated();
            var canReadRestricted = currentUser.HasPermission(AccessPermission.ImagesReadRestricted);
            if (!canReadRestricted && !currentUser.HasPermission(AccessPermission.ImagesReviewQueue))
                throw new AppForbiddenException("Review content access is required.");

            var metadata = canReadRestricted
                ? await repositories.AppImage.GetMetadataByIdAsync(request.Id, cancellationToken)
                : await repositories.AppImage.GetReviewMetadataByIdAsync(request.Id, cancellationToken);
            image = metadata ?? throw new Base404ReturnException("Image not found.");
            if (!canReadRestricted && image.MediaType == MediaType.Image &&
                request.Format != ImageContentFormat.Preview)
                throw new AppForbiddenException("Only image previews are available with your permissions.");
        }
        else
        {
            image = await ImageAuthorization.GetReadableMetadataAsync(repositories.AppImage, request.Id,
                currentUser, cancellationToken);
        }

        if (!storage.Exists(image.StorageKey))
            throw new InvalidOperationException("Image data is unavailable.");

        if (image.MediaType == MediaType.Video)
        {
            var original = request.Format == ImageContentFormat.Original;
            var storageKey = original
                ? image.StorageKey
                : image.PosterKey ?? throw new InvalidOperationException("Video poster is unavailable.");
            return new ImageContent(await storage.OpenReadAsync(storageKey, cancellationToken),
                original ? image.ContentType : "image/jpeg", storageKey, EnableRanges: original);
        }

        if (request.Format == ImageContentFormat.Original ||
            (request.Format == ImageContentFormat.Jpeg &&
             string.Equals(image.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)))
            return new ImageContent(await storage.OpenReadAsync(image.StorageKey, cancellationToken),
                image.ContentType, image.StorageKey);

        return request.Format switch
        {
            ImageContentFormat.Jpeg => await GetDerivativeAsync(ImageDerivativeVariants.JpegV1,
                processor.ConvertToJpegAsync),
            ImageContentFormat.Preview => await GetDerivativeAsync(ImageDerivativeVariants.PreviewJpeg768V1,
                processor.CreatePreviewJpegAsync),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Format,
                "Unsupported image content format.")
        };

        async Task<ImageContent> GetDerivativeAsync(ImageDerivativeVariant variant,
            Func<Stream, CancellationToken, Task<Stream>> convert)
        {
            var stream = await derivativeCache.GetOrCreateAsync(image.StorageKey, variant, convert, cancellationToken);
            return new ImageContent(stream, "image/jpeg", $"{image.StorageKey}:{variant.CacheKey}", IsDerivative: true);
        }
    }
}

public sealed record ImageContent(
    Stream Stream,
    string ContentType,
    string VersionKey,
    bool EnableRanges = false,
    bool IsDerivative = false);