using System.Text.RegularExpressions;

namespace ChatTwo.Util;

public static partial class Tokenizer
{
    /// <summary>
    /// Matches URLs like:
    /// - https://example.com
    /// - http://example.com
    /// - www.example.com
    /// - https://sub.example.com
    /// - example.com
    /// - sub.example.com
    /// </summary>
    [GeneratedRegex(
        @"(?<URL>((https?:\/\/|www\.)[a-z0-9-]+(\.[a-z0-9-]+)*|([a-z0-9-]+(\.[a-z0-9-]+)*\.(com|net|org|co|io|app)))(:[\d]{1,5})?(\/[^\s]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    public static partial Regex UrlRegex();

    public static bool MightContainUrl(ReadOnlySpan<char> text)
        => text.IndexOf('.') >= 0 || text.IndexOf("://", StringComparison.Ordinal) >= 0;

    public static bool IsWordChar(char c)
    {
        // Matches BasicLatin characters (0x00..0x7F) that are not token delimiters.
        if (c > 0x7F)
            return false;

        return c switch
        {
            ')' or ',' or '.' or '?' or '!' or ';' or '=' or '(' => false,
            _ => !char.IsWhiteSpace(c),
        };
    }
}