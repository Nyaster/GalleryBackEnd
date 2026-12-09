using Application.BackgroundService;
using Contracts;
using Entities.Models;
using GallerySiteBackend;
using GallerySiteBackend.Configuration;
using GallerySiteBackend.Extensions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.Extensions.Logging;
using Repository;
using Service;
using Service.Contracts;
using System.Text;
using Shared.Configuration;
using Shared.DataTransferObjects;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("secrets.json", optional: true, reloadOnChange: true);

var nlogConfiguration = new NLog.Config.XmlLoggingConfiguration(Path.Combine(builder.Environment.ContentRootPath, "nlog.config"));
nlogConfiguration.Variables["logDirectory"] = builder.Configuration["Observability:LogPath"] ?? "/app/logs";
nlogConfiguration.Variables["retentionDays"] = builder.Configuration["Observability:RetentionDays"] ?? "30";
LogManager.Configuration = nlogConfiguration;
builder.Logging.AddNLog();

builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier);
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddControllers().AddJsonOptions(options =>
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IUserContext, HttpUserContext>();
builder.Services.AddScoped<Application.Features.Images.GalleryUploadWriter>();
builder.Services.AddScoped(services => services.GetRequiredService<IHttpContextAccessor>().HttpContext?
    .Features.Get<AccountAccessDto>() ?? throw new Entities.Exceptions.AppUserUnauthorizedException("Authentication is required."));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ImageViewAccumulator>();
builder.Services.AddSingleton<IImageViewRecorder>(services => services.GetRequiredService<ImageViewAccumulator>());
builder.Services.AddScoped<IImageViewRepository, Infrastructure.Persistence.ImageViewRepository>();
builder.Services.AddHostedService<ImageViewFlushService>();
var authenticatorKeyPath = builder.Configuration["Authenticator:KeyRingPath"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "Data", "auth-keys");
var authenticatorKeyDirectory = OperatingSystem.IsWindows()
    ? Directory.CreateDirectory(authenticatorKeyPath)
    : Directory.CreateDirectory(authenticatorKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
builder.Services.AddDataProtection().SetApplicationName("Lilgallery")
    .PersistKeysToFileSystem(authenticatorKeyDirectory);
builder.Services.AddOptions<ObservabilityOptions>().Bind(builder.Configuration.GetSection("Observability"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<GuestBrowsingOptions>().Bind(builder.Configuration.GetSection("GuestBrowsing"))
    .ValidateDataAnnotations().ValidateOnStart();

builder.Services.AddOptions<JwtConfiguration>().Bind(builder.Configuration.GetSection("JwtConfig"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<ImageStorageOptions>().Bind(builder.Configuration.GetSection("ImageStorage"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<EmbeddingOptions>().Bind(builder.Configuration.GetSection("Embedding"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<VideoUploadOptions>().Bind(builder.Configuration.GetSection("VideoUpload"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<ForMeFeedOptions>().Bind(builder.Configuration.GetSection("ForMeFeed"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<ParserSettings>().Bind(builder.Configuration.GetSection("ParserSettings"));
builder.Services.AddOptions<DatabaseMigrationOptions>().Bind(builder.Configuration.GetSection("DatabaseMigrations"))
    .ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<BootstrapAdminOptions>().Bind(builder.Configuration.GetSection("BootstrapAdmin"));
builder.Services.AddOptions<RoleAssignmentOptions>().Bind(builder.Configuration.GetSection("RoleAssignments"));
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit =
    (builder.Configuration.GetValue<int?>("ImageStorage:MaximumUploadMegabytes") ?? 20) * 1024L * 1024L);

builder.Services.AddDbContext<RepositoryContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"), postgres => postgres.UseVector()));
builder.Services.ConfigureRepositoryManager();
builder.Services.ConfigureServicesInjection();
builder.Services.AddHttpClient();
builder.Services.AddMediatR(options => options.RegisterServicesFromAssembly(typeof(Application.AssemblyApplication).Assembly));
builder.Services.ConfigureCors(builder.Configuration);
builder.Services.ConfigureJwtToken(builder.Configuration);
builder.Services.AddAuthorization(options =>
{
    foreach (var permission in AccessPermission.AllKeys)
        options.AddPolicy(permission,
            policy => policy.RequireAuthenticatedUser().RequireClaim(AccessPermission.ClaimType, permission));
    options.AddPolicy("images.changeModeration", policy => policy.RequireAuthenticatedUser()
        .RequireClaim(AccessPermission.ClaimType, AccessPermission.ImagesModerate, AccessPermission.ImagesClassifyAi));
    options.AddPolicy("images.readReviewContent", policy => policy.RequireAuthenticatedUser()
        .RequireClaim(AccessPermission.ClaimType, AccessPermission.ImagesReviewQueue, AccessPermission.ImagesReadRestricted));
});
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, SecurityAuthorizationMiddlewareResultHandler>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var value in builder.Configuration.GetSection("ReverseProxy:TrustedProxies").Get<string[]>() ?? [])
        if (System.Net.IPAddress.TryParse(value, out var address)) options.KnownProxies.Add(address);
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, _) =>
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategories.Security);
        logger.LogWarning("RateLimitRejected {TimestampUtc} {TraceId} {Method} {Route} {ClientIp}",
            DateTimeOffset.UtcNow, context.HttpContext.TraceIdentifier, context.HttpContext.Request.Method,
            context.HttpContext.GetEndpoint() is Microsoft.AspNetCore.Routing.RouteEndpoint endpoint
                ? endpoint.RoutePattern.RawText ?? context.HttpContext.Request.Path.Value ?? "/"
                : context.HttpContext.Request.Path.Value ?? "/",
            context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        var policy = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        if (policy is "guest-read" or "for-me")
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too Many Requests", detail: policy == "for-me"
                    ? "The recommendation request limit was exceeded." : "The guest browsing request limit was exceeded.",
                extensions: new Dictionary<string, object?> { ["traceId"] = context.HttpContext.TraceIdentifier })
                .ExecuteAsync(context.HttpContext);
        }
    };
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("guest-read", context =>
    {
        if (context.User.Identity?.IsAuthenticated == true)
            return RateLimitPartition.GetNoLimiter("authenticated");
        var limit = context.RequestServices
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<GuestBrowsingOptions>>().Value.RequestsPerMinute;
        return RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            });
    });
    options.AddPolicy("upload", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("for-me", context =>
    {
        if (context.User.Identity?.IsAuthenticated != true)
            return RateLimitPartition.GetNoLimiter("anonymous");
        var continuation = context.Request.Query.ContainsKey("cursor");
        var userId = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return RateLimitPartition.GetFixedWindowLimiter($"{userId}:{continuation}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = continuation ? 120 : 10, Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0, AutoReplenishment = true
            });
    });
    options.AddPolicy("comment-write", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    options.AddPolicy("feedback-write", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromHours(1), QueueLimit = 0, AutoReplenishment = true }));
});
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

if (builder.Configuration.GetSection("Embedding").Get<EmbeddingOptions>()?.Enabled == true)
{
    builder.Services.AddSingleton<IImageEmbeddingGenerator, OnnxImageEmbeddingGenerator>();
    builder.Services.AddHostedService<ImageEmbeddingPollingService>();
}
else
{
    builder.Services.AddSingleton<IImageEmbeddingGenerator, DisabledImageEmbeddingGenerator>();
}
builder.Services.AddHostedService<ScrapeRunPollingService>();
builder.Services.AddHostedService<RankingSnapshotPollingService>();
builder.Services.AddHostedService<RefreshSessionCleanupService>();
builder.Services.AddHostedService<ForMeFeedCleanupService>();

var app = builder.Build();
var repairIndex = Array.FindIndex(args, value => value.Equals("--repair-video-posters", StringComparison.OrdinalIgnoreCase));
if (repairIndex >= 0)
{
    var storageKey = args.ElementAtOrDefault(repairIndex + 1);
    await using var scope = app.Services.CreateAsyncScope();
    var repair = ActivatorUtilities.CreateInstance<VideoPosterRepair>(scope.ServiceProvider);
    Environment.ExitCode = await repair.RunAsync(storageKey, CancellationToken.None);
    return;
}
if (args.Contains("--migrate", StringComparer.OrdinalIgnoreCase))
{
    await DatabaseMigrationService.MigrateAsync(app.Services, app.Logger, CancellationToken.None);
    return;
}
app.UseMiddleware<ApiRequestCorrelationMiddleware>();
app.UseExceptionHandler();
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseHsts();
if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.UseHttpsRedirection();
app.UseCors("CorsPolicy");
app.UseRouting();
app.UseMiddleware<ApiRequestObservabilityMiddleware>();
app.UseAuthentication();
app.UseMiddleware<GuestBrowsingMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
app.Run();

public partial class Program;
