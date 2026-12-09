namespace Entities.Models;

public sealed class ImageTag
{
    public const int MaximumNameLength = 64;

    public int Id { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public TagModerationStatus ModerationStatus { get; set; }
    public List<AppImage> AppImages { get; set; } = [];
}

public enum TagModerationStatus
{
    Pending,
    Approved,
    Rejected
}