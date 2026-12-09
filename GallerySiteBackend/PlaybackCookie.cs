using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;

namespace GallerySiteBackend;

[AttributeUsage(AttributeTargets.Method)]
public sealed class PlaybackContentAttribute : Attribute;

public sealed class PlaybackCookie(IDataProtectionProvider provider)
{
    internal const string Name = "gallery_playback";
    internal const string ExpiryHeader = "Playback-Cookie-Expires";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    internal ITimeLimitedDataProtector Protector { get; } =
        provider.CreateProtector("Lilgallery.PlaybackCookie.v1").ToTimeLimitedDataProtector();

    internal static bool IsPlaybackRequest(HttpContext context) =>
        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
        context.GetEndpoint()?.Metadata.GetMetadata<PlaybackContentAttribute>() is not null &&
        context.Request.Query.TryGetValue("playback", out var values) && values.Count == 1 && values[0] == "1";

    internal static Task ReadAsync(MessageReceivedContext context)
    {
        if (context.Request.Headers.ContainsKey("Authorization") || !IsPlaybackRequest(context.HttpContext) ||
            !context.Request.Cookies.TryGetValue(Name, out var value))
            return Task.CompletedTask;

        try
        {
            var cookie = context.HttpContext.RequestServices.GetRequiredService<PlaybackCookie>();
            context.Token = cookie.Protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            context.Fail("The supplied playback cookie is invalid or expired.");
        }

        return Task.CompletedTask;
    }

    internal static CookieOptions Options(bool secure, DateTimeOffset? expires = null) => new()
    {
        HttpOnly = true,
        Secure = secure,
        SameSite = SameSiteMode.Strict,
        Path = "/api",
        IsEssential = true,
        Expires = expires
    };
}