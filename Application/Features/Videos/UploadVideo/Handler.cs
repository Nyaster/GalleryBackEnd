using Application.Features.Images;
using MediatR;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace Application.Features.Videos.UploadVideo;

public sealed class Handler(IVideoStager stager, GalleryUploadWriter writer) : IRequestHandler<Command, AppImageDto>
{
    public async Task<AppImageDto> Handle(Command request, CancellationToken cancellationToken)
    {
        GalleryUploadWriter.ValidateAiUsage(request.AiUsage);
        await using var staged = await stager.StageAsync(request.TemporaryPath, cancellationToken);
        return await writer.PublishAsync(staged, request.Tags, request.IsPrivate,
            request.AiUsage, cancellationToken, request.Author, request.Description);
    }
}