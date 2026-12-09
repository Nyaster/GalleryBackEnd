using Entities.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Service.Contracts;

namespace Service;

public static class ServicesDiInjectionConfiguration
{
    public static void ConfigureServicesInjection(this IServiceCollection services)
    {
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddScoped<IAuthenticatorService, AuthenticatorService>();
        services.AddScoped<RoleAccessService>();
        services.AddScoped<IRoleAccessService>(provider => provider.GetRequiredService<RoleAccessService>());
        services.AddScoped<IRoleManagementService>(provider => provider.GetRequiredService<RoleAccessService>());
        services.AddSingleton<IForMeFeedCursorProtector, ForMeFeedCursorProtector>();
        services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
        services.AddSingleton<IImageStorage, LocalImageStorage>();
        services.AddSingleton<IImageProcessor, SkiaImageProcessor>();
        services.AddSingleton<VideoProcessor>();
        services.AddSingleton<IVideoStager, VideoStager>();
        services.AddSingleton<IImageStager, ImageStager>();
        services.AddSingleton<IImageDerivativeCache, LocalImageDerivativeCache>();
        services.AddScoped<IImageParserService, AppImageParserService>();
    }
}