using Entities.Exceptions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace GallerySiteBackend;

public sealed class GuestBrowsingMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != "guest-read")
        {
            await next(context);
            return;
        }

        context.Response.OnStarting(() =>
        {
            if (!context.Response.Headers.Vary.ToString().Split(',')
                    .Any(value => value.Trim().Equals(HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase)))
                context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.Authorization);
            if (context.Response.StatusCode >= StatusCodes.Status400BadRequest)
                context.Response.Headers.CacheControl = "private, no-store";
            else
                context.Response.Headers.TryAdd(HeaderNames.CacheControl, "private, no-store");
            return Task.CompletedTask;
        });

        // AllowAnonymous bypasses authorization even when JWT validation failed.
        // Explicit playback also requires an identity when the browser has already dropped an expired cookie.
        if (context.Request.Headers.ContainsKey(HeaderNames.Authorization) || PlaybackCookie.IsPlaybackRequest(context))
        {
            var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            if (!result.Succeeded)
                throw new AppUserUnauthorizedException("A valid access credential is required.");
        }

        await next(context);
    }
}