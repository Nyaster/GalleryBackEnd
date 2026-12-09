using Application.Features.Images;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Service;
using Service.Contracts;
using Shared.DataTransferObjects;

namespace GallerySiteBackend.Presentation;

[ApiController]
[Authorize]
[Route("api/videos")]
public sealed class VideoController(GalleryUploadWriter writer, IImageStorage storage, IMediator mediator,
    IOptions<VideoUploadOptions> options, ILogger<VideoController> logger) : ControllerBase
{
    [HttpPost]
    [EnableRateLimiting("upload")]
    [StreamMultipart]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(VideoUploadOptions.MaximumRequestBytes)]
    [ProducesResponseType<AppImageDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<AppImageDto>> Upload(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) return NotFound();
        await writer.RequireUploaderAsync(cancellationToken);
        await using var form = new VideoMultipartReader(storage, logger);
        var command = await form.ReadAsync(Request, cancellationToken);
        var card = await mediator.Send(command, cancellationToken);
        return CreatedAtRoute("GetImage", new { id = card.Id }, card);
    }

    // MVC otherwise reads multipart data to build form value providers before the action runs.
    private sealed class StreamMultipartAttribute : Attribute, IResourceFilter
    {
        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
            context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
            context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
        }

        public void OnResourceExecuted(ResourceExecutedContext context) { }
    }
}
