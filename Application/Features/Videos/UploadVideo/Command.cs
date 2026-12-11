using Entities.Models;
using MediatR;
using Shared.DataTransferObjects;

namespace Application.Features.Videos.UploadVideo;

public sealed record Command(
    string TemporaryPath,
    IReadOnlyList<string> Tags,
    bool IsPrivate,
    AiUsageClassification AiUsage,
    string? Author = null,
    string? Description = null) : IRequest<AppImageDto>;