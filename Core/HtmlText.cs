using System.Net;
using System.Text.RegularExpressions;

namespace LocalAIAgent.Core;

public static class HtmlText
{
    private static readonly Regex ScriptStyle = new(
        @"<(script|style|noscript)[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex BrTag = new(@"<br\s*/?>", RegexOptions.IgnoreCase);
    private static readonly Regex BlockEnd = new(
        @"</(p|div|li|h[1-6]|tr|section|article)>", RegexOptions.IgnoreCase);
    private static readonly Regex AnyTag = new(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex Spaces = new(@"[ \t\r\f\v]+");
    private static readonly Regex BlankLines = new(@"\n\s*\n+");

    public static string ToText(string raw)
    {
        raw = ScriptStyle.Replace(raw, " ");
        raw = BrTag.Replace(raw, "\n");
        raw = BlockEnd.Replace(raw, "\n");
        raw = AnyTag.Replace(raw, " ");
        var text = WebUtility.HtmlDecode(raw);
        text = Spaces.Replace(text, " ");
        text = BlankLines.Replace(text, "\n\n");
        return text.Trim();
    }
}
