using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Entities.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace GallerySiteIntegrationTests;

public sealed class VideoUploadApiTests(PostgresFixture database) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task InvalidTrailingFields_ReturnBadRequestAndRemoveAllUploadAssets()
    {
        var clock = new TestClock();
        await using var db = database.CreateContext();
        var owner = await database.Authentication(db, clock).RegisterAsync(new("invalidvideo", "strong-test-password"));
        await db.AppUsers.Where(u => u.Id == owner.Response.User.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.CanUploadImages, true));
        await using var factory = new ApiFactory(database, clock);
        await using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("VideoUpload:Enabled", "true"));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", owner.Response.AccessToken);
        var clip = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video",
            "h264-silent.mp4"));
        var root = Path.Combine(database.RootPath, "images");
        Directory.CreateDirectory(root);
        var existingFiles = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray();

        foreach (var (name, value) in new[]
                 {
                     ("videoFile", ""), ("isPrivate", "invalid"), ("aiUsage", "HumanMade,AiAssisted"),
                     ("tags", new string('a', ImageTag.MaximumNameLength + 1)), ("tags", "null\0character")
                 })
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(clip), "videoFile", "clip.mp4" } };
            if (name != "aiUsage") form.Add(new StringContent("HumanMade"), "aiUsage");
            if (name == "videoFile") form.Add(new ByteArrayContent(clip), name, "second.mp4");
            else form.Add(new StringContent(value), name);
            using var response = await client.PostAsync("/api/videos", form);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(await db.Images.AnyAsync(row => row.UploadedById == owner.Response.User.Id));
            Assert.Equal(existingFiles, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray());
        }
    }

    [Fact]
    public async Task Upload_EnforcesInclusiveDecimalByteLimit()
    {
        const int limit = 150_000_000;
        var clock = new TestClock();
        await using var db = database.CreateContext();
        var owner = await database.Authentication(db, clock).RegisterAsync(new("boundary", "strong-test-password"));
        await db.AppUsers.Where(u => u.Id == owner.Response.User.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.CanUploadImages, true));
        await using var factory = new ApiFactory(database, clock);
        await using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("VideoUpload:Enabled", "true"));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", owner.Response.AccessToken);

        var clip = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video",
            "h264-silent.mp4"));
        var path = Path.Combine(database.RootPath, "boundary.mp4");
        // Pad the fixture with a valid ISO BMFF free-space box. The sparse test input uses little disk.
        var boxHeader = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(boxHeader, limit - clip.Length);
        "free"u8.CopyTo(boxHeader.AsSpan(4));
        await using (var file = File.Create(path))
        {
            await file.WriteAsync(clip);
            await file.WriteAsync(boxHeader);
            file.SetLength(limit);
        }

        foreach (var size in new[] { limit, limit + 1 })
        {
            var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
            stream.SetLength(size);
            using var form = new ChunkedForm
            {
                { new StringContent("HumanMade"), "aiUsage" },
                { new StreamContent(stream), "videoFile", "clip.mp4" }
            };
            Assert.Null(form.Headers.ContentLength);
            using var response = await client.PostAsync("/api/videos", form);
            Assert.Equal(size == limit ? HttpStatusCode.Created : HttpStatusCode.RequestEntityTooLarge,
                response.StatusCode);
        }

        Assert.Equal(1, await db.Images.CountAsync(row => row.UploadedById == owner.Response.User.Id));
    }

    private sealed class ChunkedForm : MultipartFormDataContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Theory]
    [InlineData("h264-aac.mp4", "video/mp4")]
    [InlineData("vp9-silent.webm", "video/webm")]
    public async Task PrivateClip_StreamsOriginalAndPoster_WhileReviewerIsEligible(string fixture, string mime)
    {
        var clock = new TestClock();
        await using var db = database.CreateContext();
        var auth = database.Authentication(db, clock);
        var owner = await auth.RegisterAsync(new("owner" + Guid.NewGuid().ToString("N")[..8], "strong-test-password"));
        var reviewer =
            await auth.RegisterAsync(new("staff" + Guid.NewGuid().ToString("N")[..8], "strong-test-password"));
        await db.AppUsers.Where(u => u.Id == owner.Response.User.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.CanUploadImages, true));
        var name = $"queue-{reviewer.Response.User.Id}";
        db.AccountRoles.Add(new AccountRole
        {
            UserId = reviewer.Response.User.Id,
            Role = new AccessRole
            {
                Name = name, NormalizedName = name.ToUpperInvariant(),
                Permissions = [new() { PermissionKey = AccessPermission.ImagesReviewQueue }]
            }
        });
        await db.SaveChangesAsync();

        await using var factory = new ApiFactory(database, clock);
        await using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("VideoUpload:Enabled", "true"));
        var options = new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://gallery.test"), HandleCookies = false };
        using var uploader = app.CreateClient(options);
        using var staff = app.CreateClient(options);
        using var guest = app.CreateClient(options);
        uploader.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", owner.Response.AccessToken);
        staff.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", reviewer.Response.AccessToken);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", fixture));
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(bytes), "videoFile", "clip.bin" },
            { new StringContent("HumanMade"), "aiUsage" },
            { new StringContent("true"), "isPrivate" }
        };
        using var response = await uploader.PostAsync("/api/videos", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var card = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Video", card.GetProperty("mediaType").GetString());
        var id = card.GetProperty("id").GetInt32();
        var original = card.GetProperty("playbackUrl").GetString()!;
        Assert.Equal(bytes, await uploader.GetByteArrayAsync(original));
        var poster = await uploader.GetByteArrayAsync(card.GetProperty("thumbnailUrl").GetString());
        Assert.True(poster.AsSpan().StartsWith(new byte[] { 0xff, 0xd8 }));
        using var hidden = await guest.GetAsync(original);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        var reviewPath = $"/api/admin/images/{id}/content";
        using var head = await staff.SendAsync(new HttpRequestMessage(HttpMethod.Head, reviewPath));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(mime, head.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes.LongLength, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        staff.DefaultRequestHeaders.Range = new RangeHeaderValue(7, 31);
        using var part = await staff.GetAsync(reviewPath);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(new ContentRangeHeaderValue(7, 31, bytes.Length), part.Content.Headers.ContentRange);
        Assert.Equal(bytes[7..32], await part.Content.ReadAsByteArrayAsync());
        staff.DefaultRequestHeaders.Range = new RangeHeaderValue(bytes.Length, null);
        using var pastEnd = await staff.GetAsync(reviewPath);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, pastEnd.StatusCode);

        await db.Images.Where(row => row.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ModerationStatus, ModerationStatus.Approved));
        using var afterApproval = await staff.GetAsync(reviewPath);
        Assert.Equal(HttpStatusCode.NotFound, afterApproval.StatusCode);
        staff.DefaultRequestHeaders.Range = new RangeHeaderValue(null, 8);
        var saved = await db.Images.Include(row => row.Tags).SingleAsync(row => row.Id == id);
        saved.DeletedAtUtc = clock.GetUtcNow();
        await db.SaveChangesAsync();
        using var hiddenQueue = await staff.GetAsync(reviewPath);
        Assert.Equal(HttpStatusCode.PartialContent, hiddenQueue.StatusCode);
        Assert.Equal(bytes[^8..], await hiddenQueue.Content.ReadAsByteArrayAsync());
        db.AccountRoles.Remove(await db.AccountRoles.SingleAsync(row =>
            row.UserId == reviewer.Response.User.Id && row.Role.Name == name));
        await db.SaveChangesAsync();
        using var afterRevocation = await staff.GetAsync(reviewPath);
        Assert.Equal(HttpStatusCode.Forbidden, afterRevocation.StatusCode);

        saved.DeletedAtUtc = null;
        saved.Visibility = ImageVisibility.Gallery;
        saved.Tags.Add(await db.Tags.SingleOrDefaultAsync(tag => tag.NormalizedName == "sfw") ??
                       new ImageTag
                           { Name = "sfw", NormalizedName = "sfw", ModerationStatus = TagModerationStatus.Approved });
        await db.SaveChangesAsync();
        guest.DefaultRequestHeaders.Range = new RangeHeaderValue(7, 31);
        using var guestRange = await guest.GetAsync(original);
        Assert.Equal(HttpStatusCode.PartialContent, guestRange.StatusCode);
        Assert.Equal(bytes[7..32], await guestRange.Content.ReadAsByteArrayAsync());
        guest.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid");
        using var invalidBearer = await guest.GetAsync(original);
        Assert.Equal(HttpStatusCode.Unauthorized, invalidBearer.StatusCode);
    }
}