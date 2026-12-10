namespace Shared.DataTransferObjects;

public sealed record ReplaceImageTagsDto(IReadOnlyList<string> Tags, string? Author = null);