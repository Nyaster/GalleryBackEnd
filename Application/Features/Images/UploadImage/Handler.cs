using Entities.Exceptions;
using MediatR;
using Microsoft.Extensions.Options;
using Service;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace Application.Features.Images.UploadImage;

public sealed class Handler(
    GalleryUploadWriter writer,
    IImageStager stager,
    IOptions<ImageStorageOptions> storageOptions) : IRequestHandler<Command, AppImageDto>
{
    public async Task<AppImageDto> Handle(Command request, CancellationToken cancellationToken)
    {
        await writer.RequireUploaderAsync(cancellationToken);
        GalleryUploadWriter.ValidateAiUsage(request.Request.AiUsage);
        var file = request.Request.ImageFile ?? throw new ImageUploadValidationError("An image file is required.");
        if (file.Length <= 0)
            throw new ImageUploadValidationError("The uploaded file is empty.");
        if (file.Length > storageOptions.Value.MaximumUploadMegabytes * 1024L * 1024L)
            throw new ImageUploadValidationError(
                $"Image size may not exceed {storageOptions.Value.MaximumUploadMegabytes} MB.");
        await using var source = file.OpenReadStream();
        await using var staged = await stager.StageAsync(source, "uploads/", cancellationToken);
        return await writer.PublishAsync(staged, request.Request.Tags, request.Request.IsPrivate,
            request.Request.AiUsage, cancellationToken, request.Request.Author, request.Request.Description);
    }
}