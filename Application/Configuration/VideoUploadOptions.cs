using System.ComponentModel.DataAnnotations;

namespace Service;

public sealed class VideoUploadOptions
{
    public const long MaximumFileBytes = 150_000_000;
    public const long MaximumRequestBytes = MaximumFileBytes + 1_048_576;
    public bool Enabled { get; init; }
    [Range(1, 16)] public int MaximumConcurrentProcesses { get; init; } = 2;
    [Range(1, 300)] public int ProcessingTimeoutSeconds { get; init; } = 30;
    [Range(1, 100_000_000)] public int MaximumFramePixels { get; init; } = 16_777_216;
}
