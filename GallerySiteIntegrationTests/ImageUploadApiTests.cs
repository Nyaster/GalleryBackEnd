using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Entities.Models;
using Microsoft.EntityFrameworkCore;
using Shared.DataTransferObjects;
using SkiaSharp;

namespace GallerySiteIntegrationTests;

public sealed class ImageUploadApiTests(PostgresFixture database) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task StillContent_RevalidatesEachFormatAfterCheckingAccess()
    {
        var clock = new TestClock();
        await using var context = database.CreateContext();
        var auth = database.Authentication(context, clock);
        var owner = await auth.RegisterAsync(new("stillcacheowner", "strong-test-password"));
        var admin = await auth.RegisterAsync(new("stillcacheadmin", "strong-test-password"));
        context.AccountRoles.Add(new AccountRole { UserId = admin.Response.User.Id, RoleId = AccessRole.AdminId });
        await context.SaveChangesAsync();
        await context.AppUsers.Where(user => user.Id == owner.Response.User.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.CanUploadImages, true));

        await using var app = new ApiFactory(database, clock);
        using var ownerClient = app.Client();
        ownerClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", owner.Response.AccessToken);
        using var staff = app.Client();
        staff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin.Response.AccessToken);
        using var guest = app.Client();
        using var upload = await UploadPrivateImage(ownerClient);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var image = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var id = image.GetProperty("id").GetInt32();

        foreach (var (client, path) in new[]
                 {
                     (ownerClient, $"/api/images/{id}/content"),
                     (staff, $"/api/admin/images/{id}/content")
                 })
        {
            var tags = new HashSet<string>();
            foreach (var (format, mimeType) in new[]
                     {
                         ("original", "image/png"), ("jpeg", "image/jpeg"), ("preview", "image/jpeg")
                     })
            {
                var contentPath = $"{path}?format={format}";
                using var response = await client.GetAsync(contentPath);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(mimeType, response.Content.Headers.ContentType?.MediaType);
                Assert.NotEmpty(await response.Content.ReadAsByteArrayAsync());
                var tag = AssertStillContentCacheHeaders(response);
                Assert.True(tags.Add(tag.Tag), $"{format} reused another format's ETag.");

                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                {
                    using var conditional = new HttpRequestMessage(method, contentPath);
                    conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(tag.Tag, isWeak: true));
                    using var unchanged = await client.SendAsync(conditional);
                    Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
                    Assert.Equal(tag, AssertStillContentCacheHeaders(unchanged));
                    Assert.Empty(await unchanged.Content.ReadAsByteArrayAsync());
                }

                using var guestRequest = new HttpRequestMessage(HttpMethod.Get, contentPath);
                guestRequest.Headers.IfNoneMatch.Add(tag);
                using var denied = await guest.SendAsync(guestRequest);
                Assert.Equal(client == staff ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound,
                    denied.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Upload_WithRepeatedTagFieldsAndAuthor_PreservesUploaderAndTagModeration()
    {
        const string description = "Blue portrait 🎨\nPainted in summer.";
        var clock = new TestClock();
        await using var context = database.CreateContext();
        var session = await database.Authentication(context, clock)
            .RegisterAsync(new("uploader", "strong-test-password"));
        await context.AppUsers.Where(user => user.Id == session.Response.User.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.CanUploadImages, true));
        context.Tags.Add(new ImageTag
        {
            Name = "portrait", NormalizedName = "portrait", CreatedAtUtc = clock.GetUtcNow(),
            ModerationStatus = TagModerationStatus.Approved
        });
        await context.SaveChangesAsync();

        await using var app = new ApiFactory(database, clock);
        using var client = app.Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Response.AccessToken);
        using var bitmap = new SKBitmap(1, 1);
        bitmap.Erase(SKColors.Blue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(png.ToArray()), "imageFile", "image.png" },
            { new StringContent("HumanMade"), "aiUsage" },
            { new StringContent("portrait"), "tags" },
            { new StringContent("summer"), "tags" },
            { new StringContent("  sample artist  "), "author" },
            { new StringContent($"  {description}\t"), "description" }
        };

        using var response = await client.PostAsync("/api/images", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var image = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = image.GetProperty("id").GetInt32();
        var saved = await context.Images.Include(row => row.Tags).SingleAsync(row => row.Id == id);
        Assert.Equal(session.Response.User.Id, saved.UploadedById);
        Assert.Equal(ModerationStatus.Pending, saved.ModerationStatus);
        Assert.Equal(description, saved.Description);
        Assert.Equal(description, image.GetProperty("description").GetString());
        Assert.Equal(["author:sample artist", "portrait", "summer"], saved.Tags.Select(tag => tag.Name).Order());
        Assert.Equal("portrait", image.GetProperty("tags").EnumerateArray().Single().GetString());
        Assert.Equal(["author:sample artist", "summer"],
            image.GetProperty("pendingTags").EnumerateArray().Select(tag => tag.GetString()).Order());
        Assert.Empty(image.GetProperty("authors").EnumerateArray());
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/images/{id}");
        Assert.Equal(description, detail.GetProperty("description").GetString());
        var uploads = await client.GetFromJsonAsync<JsonElement>("/api/users/me/images");
        Assert.Equal(description, Assert.Single(uploads.GetProperty("images").EnumerateArray())
            .GetProperty("description").GetString());

        using var tooManyTags = new MultipartFormDataContent
        {
            { new ByteArrayContent(png.ToArray()), "imageFile", "image.png" },
            { new StringContent("HumanMade"), "aiUsage" },
            { new StringContent("sample artist"), "author" }
        };
        for (var index = 0; index < 20; index++)
            tooManyTags.Add(new StringContent($"topic-{index}"), "tags");
        using var denied = await client.PostAsync("/api/images", tooManyTags);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Equal(1, await context.Images.CountAsync(row => row.UploadedById == session.Response.User.Id));
    }

    [Fact]
    public async Task ExistingSession_UsesTrustedContributorGrantsAndRevocationsOnNewSubmissions()
    {
        var clock = new TestClock();
        await using var context = database.CreateContext();
        var auth = database.Authentication(context, clock);
        var owner = await auth.RegisterAsync(new("trustedowner", "strong-test-password"));
        var admin = await auth.RegisterAsync(new("trustedadmin", "strong-test-password"));
        context.AccountRoles.Add(new AccountRole { UserId = admin.Response.User.Id, RoleId = AccessRole.AdminId });
        await context.SaveChangesAsync();

        await using var app = new ApiFactory(database, clock);
        using var contributor = app.Client();
        contributor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.Response.AccessToken);
        using var manager = app.Client();
        manager.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin.Response.AccessToken);
        var accountPath = $"/api/admin/access/accounts/{owner.Response.User.Id}/roles";
        (await manager.PutAsJsonAsync(accountPath, new { roleIds = new[] { AccessRole.TrustedContributorId } }))
            .EnsureSuccessStatusCode();
        var roles = await manager.GetFromJsonAsync<AccessRoleDto[]>("/api/admin/access/roles");
        Assert.Equal(1, roles!.Single(role => role.Id == AccessRole.TrustedContributorId).MemberCount);
        var members = await manager.GetFromJsonAsync<AccessAccountDto[]>(
            $"/api/admin/access/roles/{AccessRole.TrustedContributorId}/members?page=1&pageSize=1");
        Assert.Equal(owner.Response.User.Id, Assert.Single(members!).Id);

        var profile = await contributor.GetFromJsonAsync<AppUserDto>("/api/auth/me");
        Assert.Contains("Trusted Contributor", profile!.Roles);
        var inspected = await manager.GetFromJsonAsync<AccountAccessDto>(
            $"/api/admin/access/accounts/{owner.Response.User.Id}/permissions");
        Assert.Equal(profile.Permissions.ToArray(), inspected!.Permissions.ToArray());
        Assert.Equal([AccessPermission.ImageTagsBypassReviewOnOwnImages, AccessPermission.UploadsBypassReview],
            profile.Permissions.Order(StringComparer.Ordinal));
        Assert.False(profile.CanUploadImages);
        using var denied = await UploadPrivateImage(contributor);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        (await manager.PutAsJsonAsync($"/api/admin/users/{owner.Response.User.Id}/upload-permission",
            new { canUploadImages = true })).EnsureSuccessStatusCode();
        using var accepted = await UploadPrivateImage(contributor);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var image = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Approved", image.GetProperty("moderationStatus").GetString());
        Assert.Equal("Private", image.GetProperty("visibility").GetString());
        Assert.Equal(JsonValueKind.Null, image.GetProperty("description").ValueKind);
        Assert.Empty(image.GetProperty("authors").EnumerateArray());
        var tagsPath = $"/api/images/{image.GetProperty("id").GetInt32()}/tags";
        using var edit = await contributor.PutAsJsonAsync(tagsPath, new { tags = new[] { "trustedtag" } });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var applied = await edit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Approved", applied.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, applied.GetProperty("reviewedByUserId").ValueKind);
        Assert.Equal(TagModerationStatus.Pending, (await context.Tags.SingleAsync(t => t.Name == "trustedtag")).ModerationStatus);

        using var replaceAuthor = await contributor.PutAsJsonAsync(tagsPath,
            new { tags = new[] { "trustedtag", "author:old credit" }, author = "new credit" });
        Assert.Equal(HttpStatusCode.OK, replaceAuthor.StatusCode);
        var credited = await replaceAuthor.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["author:new credit", "trustedtag"],
            credited.GetProperty("proposedTags").EnumerateArray().Select(tag => tag.GetString()).Order());

        (await manager.PutAsJsonAsync(accountPath, new { roleIds = Array.Empty<int>() })).EnsureSuccessStatusCode();
        using var proposal = await contributor.PutAsJsonAsync(tagsPath, new { tags = new[] { "afterrevocation" } });
        Assert.Equal(HttpStatusCode.Accepted, proposal.StatusCode);
        using var ordinary = await UploadPrivateImage(contributor, " \t\r\n ");
        Assert.Equal(HttpStatusCode.Created, ordinary.StatusCode);
        var ordinaryImage = await ordinary.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pending", ordinaryImage.GetProperty("moderationStatus").GetString());
        Assert.Equal(JsonValueKind.Null, ordinaryImage.GetProperty("description").ValueKind);
    }

    private static EntityTagHeaderValue AssertStillContentCacheHeaders(HttpResponseMessage response)
    {
        var cacheControl = Assert.IsType<CacheControlHeaderValue>(response.Headers.CacheControl);
        Assert.True(cacheControl.Private);
        Assert.True(cacheControl.NoCache);
        Assert.False(cacheControl.NoStore);
        Assert.Contains("Authorization", response.Headers.Vary);
        return Assert.IsType<EntityTagHeaderValue>(response.Headers.ETag);
    }

    private static async Task<HttpResponseMessage> UploadPrivateImage(HttpClient client, string? description = null)
    {
        using var bitmap = new SKBitmap(1, 1);
        bitmap.Erase(SKColors.Blue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(png.ToArray()), "imageFile", "private.png" },
            { new StringContent("HumanMade"), "aiUsage" },
            { new StringContent("true"), "isPrivate" }
        };
        if (description is not null)
            form.Add(new StringContent(description), "description");
        return await client.PostAsync("/api/images", form);
    }
}
