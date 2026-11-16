using System.Text.RegularExpressions;

namespace XiaomiOcr.Services;

public sealed record MathTextPart(string Text, bool IsMath, bool IsDisplay = false);

public static partial class MathText
{
    [GeneratedRegex(@"\\\[(?<math>[\s\S]*?)\\\]|\\\((?<math>[\s\S]*?)\\\)|\$\$(?<math>[\s\S]*?)\$\$|(?<![\\$])\$(?<math>[^$\r\n]+)\$(?!\$)")]
    private static partial Regex Delimiters();

    public static IReadOnlyList<MathTextPart> Split(string text, bool formulaOnly = false)
    {
        var parts = new List<MathTextPart>();
        int position = 0;
        foreach (Match match in Delimiters().Matches(text))
        {
            if (match.Index > position) parts.Add(new(text[position..match.Index], false));
            parts.Add(new(match.Groups["math"].Value.Trim(), true, match.Value.StartsWith(@"\[") || match.Value.StartsWith("$$")));
            position = match.Index + match.Length;
        }
        if (position < text.Length) parts.Add(new(text[position..], formulaOnly && parts.Count == 0, formulaOnly));
        return parts;
    }
}
