using Entities.Exceptions;

namespace Application.Helpers;

public static class AuthorCredit
{
    private const string Prefix = "author:";

    public static string ToTag(string name) => Prefix + name.Trim();

    public static IEnumerable<string> WithAuthor(IEnumerable<string> tags, string? author)
    {
        if (string.IsNullOrWhiteSpace(author)) return tags;

        var result = tags.Select(tag => tag.Trim())
            .Where(tag => tag.Length > 0 && !tag.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .Append(ToTag(author))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (result.Length > 20)
            throw new Base400BadRequestException("An author credit and the other tags must fit within 20 tags.");
        return result;
    }

    internal static string[] Names(IReadOnlyList<string> tags) => tags
        .Where(tag => tag.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && tag.Length > Prefix.Length)
        .Select(tag => tag[Prefix.Length..])
        .ToArray();
}
