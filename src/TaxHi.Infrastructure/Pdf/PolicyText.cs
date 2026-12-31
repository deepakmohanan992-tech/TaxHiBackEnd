using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TaxHi.Infrastructure.Pdf;

/// <summary>One printable piece of a vendor policy: a paragraph, or a list item when <see cref="Marker"/> is set.</summary>
public sealed record PolicyBlock(string Text, string? Marker = null);

/// <summary>
/// Turns the vendor's stored policy (rich-text HTML, or plain text) into blocks the PDF can lay out.
/// Markup is never printed; inline formatting is dropped.
/// </summary>
public static partial class PolicyText
{
    [GeneratedRegex(@"<(script|style)\b.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static IReadOnlyList<PolicyBlock> Parse(string? policy)
    {
        var blocks = new List<PolicyBlock>();
        if (string.IsNullOrWhiteSpace(policy)) return blocks;

        var html = Hidden().Replace(policy, " ");
        // Plain text keeps its own line breaks.
        if (!Tag().IsMatch(html)) html = html.Replace("\n", "<br>");

        var text = new StringBuilder();
        var lists = new Stack<int?>(); // next number of each open list; null for a bulleted list
        string? marker = null;

        void Flush()
        {
            var line = Spaces().Replace(WebUtility.HtmlDecode(text.ToString()), " ").Trim();
            text.Clear();
            if (line.Length == 0) return;
            blocks.Add(new PolicyBlock(line, marker));
            marker = null;
        }

        var position = 0;
        foreach (Match match in Tag().Matches(html))
        {
            text.Append(html, position, match.Index - position);
            position = match.Index + match.Length;

            var closing = match.Value[1] == '/';
            var name = new string(match.Value.Skip(closing ? 2 : 1).TakeWhile(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

            switch (name)
            {
                case "ul" or "ol":
                    Flush();
                    if (!closing) lists.Push(name == "ol" ? 1 : null);
                    else if (lists.Count > 0) lists.Pop();
                    break;
                case "li":
                    Flush();
                    marker = null;
                    if (closing) break;
                    if (lists.TryPeek(out var number) && number is { } n)
                    {
                        marker = $"{n}.";
                        lists.Pop();
                        lists.Push(n + 1);
                    }
                    else marker = "•";
                    break;
                case "p" or "div" or "br" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "tr" or "table" or "blockquote":
                    Flush();
                    break;
                case "td" or "th":
                    text.Append(' ');
                    break;
            }
        }

        text.Append(html, position, html.Length - position);
        Flush();
        return blocks;
    }
}
