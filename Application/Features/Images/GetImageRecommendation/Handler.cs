using Application.Helpers;
using Contracts;
using Entities.Exceptions;
using MediatR;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace Application.Features.Images.GetImageRecommendation;

public sealed class Handler(IRepositoryManager repositories, IUserContext currentUser) : IRequestHandler<Command, PageableRecommendationsDto>
{
    public async Task<PageableRecommendationsDto> Handle(Command request, CancellationToken cancellationToken)
    {
        var image = await ImageAuthorization.GetReadableMetadataAsync(repositories.AppImage, request.Id,
            currentUser, cancellationToken);
        if (!image.HasEmbedding)
            throw new Base409ConflictException("Recommendations are not ready for this image.");
        var page = Math.Max(request.Page, 1);
        var pageSize = Math.Clamp(request.PageSize, 1, 50);
        var result = await repositories.AppImage.GetRecommendationsAsync(image.Id, page, pageSize, ImageAuthorization.GetViewer(currentUser), cancellationToken, request.AiUsage, request.IncludeVideos);
        return new PageableRecommendationsDto(page, pageSize, result.Total,
            result.Images.Select(recommendation => ImageDtoMapper.ToDto(recommendation, currentUser)).ToList());
    }
}
