using System.Security.Cryptography;
using Entities.Models;
using Microsoft.EntityFrameworkCore;
using Repository;
using Service;
using Service.Contracts;

namespace GallerySiteBackend;

internal sealed class VideoPosterRepair(RepositoryContext db, IImageStorage storage, VideoProcessor processor,
    ILogger<VideoPosterRepair> logger)
{
    public async Task<int> RunAsync(string? storageKey, CancellationToken token)
    {
        var afterId = 0;
        var examined = 0;
        var repaired = 0;
        var failed = 0;
        while (true)
        {
            var clips = await db.Images.Where(image => image.MediaType == MediaType.Video &&
                    image.DeletedAtUtc == null && image.Id > afterId && (storageKey == null || image.StorageKey == storageKey))
                .OrderBy(image => image.Id).Select(image => new { image.Id, image.StorageKey, image.PosterKey })
                .Take(100).ToListAsync(token);
            if (clips.Count == 0) break;
            examined += clips.Count;
            foreach (var clip in clips)
            {
                try
                {
                    repaired += await RepairAsync(clip.Id, clip.StorageKey, clip.PosterKey!, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "Video poster repair failed for clip {ClipId}", clip.Id);
                }
            }
            afterId = clips[^1].Id;
        }
        if (storageKey != null && examined == 0)
        {
            logger.LogError("No active clip uses storage key {StorageKey}", storageKey);
            return 1;
        }
        logger.LogInformation("Video poster repair finished. Examined {Examined}, repaired {Repaired}, failed {Failed}",
            examined, repaired, failed);
        return failed == 0 ? 0 : 1;
    }

    private async Task<int> RepairAsync(int id, string originalKey, string previousKey, CancellationToken token)
    {
        await using var previous = await storage.OpenReadAsync(previousKey, token);
        using var buffer = new MemoryStream();
        await previous.CopyToAsync(buffer, token);
        if (!VideoProcessor.IsDarkPoster(buffer.ToArray())) return 0;

        await using var original = await storage.OpenReadAsync(originalKey, token);
        var path = await storage.SaveTemporaryAsync(original, token);
        byte[] replacement;
        try
        {
            (_, replacement) = await processor.ProcessAsync(path, token);
        }
        finally
        {
            await storage.DeleteTemporaryAsync(path, CancellationToken.None);
        }
        if (VideoProcessor.IsDarkPoster(replacement)) return 0;

        var hash = Convert.ToHexStringLower(SHA256.HashData(replacement));
        var key = $"uploads/{id}.{hash}.poster.jpg";
        if (!storage.Exists(key))
        {
            using var stream = new MemoryStream(replacement, writable: false);
            var temporary = await storage.SaveTemporaryAsync(stream, token);
            try
            {
                await storage.MoveTemporaryToFinalAsync(temporary, key, token);
            }
            catch (IOException) when (storage.Exists(key))
            {
                // A concurrent repair published the same bytes.
            }
            finally
            {
                await storage.DeleteTemporaryAsync(temporary, CancellationToken.None);
            }
        }
        // Readers that already resolved previousKey may still need that immutable file.
        return await db.Images.Where(image => image.Id == id && image.StorageKey == originalKey &&
                image.PosterKey == previousKey && image.DeletedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(image => image.PosterKey, key), token);
    }
}
