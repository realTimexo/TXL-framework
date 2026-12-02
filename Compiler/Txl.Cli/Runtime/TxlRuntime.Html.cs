#nullable enable
using System.Text.RegularExpressions;

namespace TxlRuntime;

/// <summary>
/// Helpers for `html =` / `embed =`. YouTube refuses to play inside a page that sends no HTTP Referer and
/// shows "Fehler bei der Konfiguration des Players" (error 153). A page loaded with NavigateToString has no
/// real origin, so the generated app serves embedded HTML from the virtual https host <see cref="VirtualHost"/>
/// and makes sure every iframe sends a referrer.
/// </summary>
public static class TxlHtml
{
    public const string VirtualHost = "txl.app";
    public const string ReferrerPolicy = "strict-origin-when-cross-origin";
    private const string DefaultAllow = "accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share; fullscreen";

    private static readonly Regex IframeTag = new(@"<iframe\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // An embed that contains only an iframe fills the whole view: no default 8px body margin, no inline-baseline gap,
    // no page scrollbar and no white background around the frame.
    private const string FillStyle = "<style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:transparent}iframe{display:block;border:0;width:100%;height:100%}</style>";

    private static bool IsIframeOnly(string html)
    {
        var body = Regex.Replace(html, @"<!--.*?-->|<!doctype[^>]*>|<head\b.*?</head>|<script\b.*?</script>|<style\b.*?</style>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!IframeTag.IsMatch(body)) return false;
        body = Regex.Replace(body, @"<iframe\b.*?</iframe>|</?(html|body)\b[^>]*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return string.IsNullOrWhiteSpace(body);
    }

    /// <summary>Wraps a fragment in a full document and adds referrer/allow attributes to every iframe.</summary>
    public static string PrepareDocument(string html)
    {
        var withIframes = IframeTag.Replace(html, match =>
        {
            var tag = match.Value;
            var extra = "";
            if (!Regex.IsMatch(tag, @"(?<![\w-])referrerpolicy\s*=", RegexOptions.IgnoreCase)) extra += $" referrerpolicy=\"{ReferrerPolicy}\"";
            if (!Regex.IsMatch(tag, @"(?<![\w-])allow\s*=", RegexOptions.IgnoreCase)) extra += $" allow=\"{DefaultAllow}\"";
            if (!Regex.IsMatch(tag, @"(?<![\w-])allowfullscreen\b", RegexOptions.IgnoreCase)) extra += " allowfullscreen";
            return extra.Length == 0 ? tag : tag.Insert("<iframe".Length, extra);
        });
        var meta = $"<meta name=\"referrer\" content=\"{ReferrerPolicy}\">" + (IsIframeOnly(withIframes) ? FillStyle : "");
        if (Regex.IsMatch(withIframes, @"<head\b", RegexOptions.IgnoreCase))
            return Regex.Replace(withIframes, @"<head\b[^>]*>", m => m.Value + "<meta charset=\"utf-8\">" + meta, RegexOptions.IgnoreCase);
        if (Regex.IsMatch(withIframes, @"<html\b", RegexOptions.IgnoreCase))
            return Regex.Replace(withIframes, @"<html\b[^>]*>", m => m.Value + "<head><meta charset=\"utf-8\">" + meta + "</head>", RegexOptions.IgnoreCase);
        return "<!doctype html><html><head><meta charset=\"utf-8\">" + meta + "</head><body>" + withIframes + "</body></html>";
    }

    /// <summary>Converts watch/share/shorts/live/embed links for youtube.com, youtube-nocookie.com and youtu.be to an embed URL.</summary>
    public static bool TryYouTubeEmbed(Uri uri, out Uri embed)
    {
        embed = uri;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host.StartsWith("m.", StringComparison.Ordinal)) host = host[2..];
        string? id = null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = ParseQuery(uri.Query);
        var embedHost = "www.youtube.com";
        if (host == "youtu.be" && segments.Length >= 1) id = segments[0];
        else if (host is "youtube.com" or "youtube-nocookie.com")
        {
            if (host == "youtube-nocookie.com") embedHost = "www.youtube-nocookie.com";
            if (segments.Length >= 1 && segments[0] == "watch" && query.TryGetValue("v", out var v)) id = v;
            else if (segments.Length >= 2 && segments[0] is "embed" or "shorts" or "live" or "v") id = segments[1];
        }
        if (id is null || !Regex.IsMatch(id, @"^[A-Za-z0-9_-]{6,20}$")) return false;
        var parts = new List<string> { "origin=" + Uri.EscapeDataString("https://" + VirtualHost), "rel=0" };
        foreach (var key in new[] { "start", "end", "list", "autoplay", "loop", "mute" })
            if (query.TryGetValue(key, out var value) && Regex.IsMatch(value, @"^[A-Za-z0-9_-]{1,40}$")) parts.Add(key + "=" + value);
        if (query.TryGetValue("t", out var t) && Regex.IsMatch(t, @"^\d{1,6}s?$")) parts.Add("start=" + t.TrimEnd('s'));
        embed = new Uri($"https://{embedHost}/embed/{id}?{string.Join("&", parts)}");
        return true;
    }

    /// <summary>A small page hosting the YouTube player in an iframe that sends a referrer.</summary>
    public static string YouTubeWrapper(Uri embed, double width, double height)
    {
        var src = System.Security.SecurityElement.Escape(embed.AbsoluteUri);
        return $"<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"referrer\" content=\"{ReferrerPolicy}\"><style>html,body{{margin:0;height:100%;background:#000;overflow:hidden}}iframe{{border:0;width:100%;height:100%}}</style></head>"
             + $"<body><iframe width=\"{(int)width}\" height=\"{(int)height}\" src=\"{src}\" title=\"YouTube video player\" referrerpolicy=\"{ReferrerPolicy}\" allow=\"{DefaultAllow}\" allowfullscreen></iframe></body></html>";
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(at < 0 ? pair : pair[..at]);
            var value = at < 0 ? "" : Uri.UnescapeDataString(pair[(at + 1)..]);
            result[key] = value;
        }
        return result;
    }
}
