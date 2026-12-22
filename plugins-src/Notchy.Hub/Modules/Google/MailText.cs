using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Notchy.Hub.Modules.Google;

/// <summary>The readable text of a Gmail message payload: its text/plain part, else its HTML without tags.</summary>
internal static partial class MailText
{
    private const int MaxChars = 60_000;

    public static string Extract(JsonElement payload)
    {
        string text = Find(payload, "text/plain") ?? "";
        if (string.IsNullOrWhiteSpace(text)) text = Strip(Find(payload, "text/html") ?? "");
        text = text.Trim();
        return text.Length > MaxChars ? text[..MaxChars] + "\n[e-mail cortado aqui: muito longo]" : text;
    }

    private static string? Find(JsonElement part, string mime)
    {
        bool isFile = part.TryGetProperty("filename", out var fn) && fn.GetString() is { Length: > 0 };
        if (!isFile && part.TryGetProperty("mimeType", out var mt) && mt.GetString() == mime
            && part.TryGetProperty("body", out var b) && b.TryGetProperty("data", out var d) && d.GetString() is { Length: > 0 } data)
            return Decode(data);
        if (part.TryGetProperty("parts", out var parts))
            foreach (var p in parts.EnumerateArray())
                if (Find(p, mime) is { } found) return found;
        return null;
    }

    private static string Decode(string base64Url)
    {
        string s = base64Url.Replace('-', '+').Replace('_', '/').TrimEnd('=');
        s += new string('=', (4 - s.Length % 4) % 4);
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch (FormatException) { return ""; }
    }

    internal static string Strip(string html)
    {
        html = Hidden().Replace(html, " ");
        html = Breaks().Replace(html, "\n");
        html = WebUtility.HtmlDecode(Tags().Replace(html, " "));
        return BlankLines().Replace(Spaces().Replace(html, " "), "\n\n").Trim();
    }

    [GeneratedRegex("<(style|script|head)\\b.*?</\\1>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex Hidden();
    [GeneratedRegex("<br\\s*/?>|</(p|div|tr|li|h[1-6])>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex("<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex("[ \\t\\u00A0\\u200B-\\u200F\\u034F]+")] private static partial Regex Spaces();
    [GeneratedRegex("\\n\\s*\\n\\s*")] private static partial Regex BlankLines();
}
