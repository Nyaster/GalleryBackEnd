using Microsoft.Extensions.Logging;
using Service.Contracts;

namespace Service;

public sealed class VideoStager(IImageStorage storage, VideoProcessor processor, ILogger<VideoStager> logger)
    : IVideoStager
{
    public async Task<IStagedImage> StageAsync(string temporaryPath, CancellationToken cancellationToken = default)
    {
        var (metadata, poster) = await processor.ProcessAsync(temporaryPath, cancellationToken);
        var prefix = $"uploads/{Guid.NewGuid():N}";
        var handle = new StagedVideo(storage, logger, prefix + metadata.Extension, prefix + ".poster.jpg", metadata);
        using var buffer = new MemoryStream(poster, writable: false);
        var posterPath = await storage.SaveTemporaryAsync(buffer, cancellationToken);
        try
        {
            await storage.MoveTemporaryToFinalAsync(posterPath, handle.PosterKey, cancellationToken);
        }
        catch
        {
            try { await storage.DeleteTemporaryAsync(posterPath, CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "VideoTemporaryPosterCleanupFailed {Path}", posterPath); }
            throw;
        }

        try
        {
            await storage.MoveTemporaryToFinalAsync(temporaryPath, handle.StorageKey, cancellationToken);
            return handle;
        }
        catch
        {
            await handle.DeleteOwnedAsync(handle.PosterKey);
            throw;
        }
    }

    private sealed class StagedVideo(IImageStorage storage, ILogger logger, string storageKey,
        string posterKey, InspectedImage metadata) : IStagedImage
    {
        private bool _released;
        public string StorageKey => storageKey;
        public string PosterKey => posterKey;
        public InspectedImage Metadata => metadata;

        public void MarkPersisted() => _released = true;

        public async ValueTask DisposeAsync()
        {
            if (_released) return;
            _released = true;
            await DeleteOwnedAsync(StorageKey);
            await DeleteOwnedAsync(PosterKey);
        }

        public async Task DeleteOwnedAsync(string key)
        {
            try { await storage.DeleteAsync(key, CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "VideoStagingCleanupFailed {StorageKey}", key); }
        }
    }
}
