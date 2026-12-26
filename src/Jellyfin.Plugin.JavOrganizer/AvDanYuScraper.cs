using System.Net;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Scrapes avdanyuwiki.com — a Japanese wiki of male performers. Its article
/// pages carry one labelled metadata block (配信開始日 / 商品発売日 /
/// 収録時間 / 出演者 / 出演男優 / 監督 / シリーズ / メーカー), which makes the
/// site the one source in the fan-out that reliably names the <em>male</em>
/// cast of a title; the streaming catalogues usually list the actresses only.
/// </summary>
/// <remarks>
/// The site is WordPress behind Cloudflare: the search route is
/// <c>?s=&lt;code&gt;</c> and each result is a dated permalink, so the code
/// never appears in the URL. Every candidate page is verified against the
/// code its affiliate widget names before it is accepted, and a wrong result
/// simply passes the slot to the next site.
/// </remarks>
public sealed class AvDanYuScraper(ILogger logger) : SiteScraper(logger, "https://avdanyuwiki.com/")
{
    /// <summary>Dated WordPress permalink of a work article.</summary>
    private static readonly Regex ArticleUrl = new(
        @"^https://avdanyuwiki\.com/\d{4}/\d{2}/\d{2}/.+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Code carried by the page's affiliate widget ("p=ABP-982").</summary>
    private static readonly Regex PageCode = new(
        @"(?:sku|p|cid)=([A-Za-z]{2,7}-?\d{2,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>配信開始日 / 商品発売日 as YYYY/MM/DD.</summary>
    private static readonly Regex DateField = new(
        @"(?:配信開始日|商品発売日)[:：]\s*(\d{4})/(\d{1,2})/(\d{1,2})",
        RegexOptions.Compiled);

    /// <summary>収録時間 as "221分".</summary>
    private static readonly Regex RuntimeField = new(
        @"収録時間[:：]\s*(\d{2,3})\s*分",
        RegexOptions.Compiled);

    /// <summary>Title suffix the theme appends to every &lt;title&gt;.</summary>
    private static readonly Regex TitleSuffix = new(
        @"\s*[|｜]\s*AV男優まとめ\s*$",
        RegexOptions.Compiled);

    /// <summary>
    /// Labels of the metadata block, in page order. Each value ends at the
    /// next label, which is how one description string yields every field.
    /// </summary>
    private static readonly string[] MetaLabels =
        ["配信開始日", "商品発売日", "収録時間", "出演者", "出演男優", "監督", "シリーズ", "メーカー"];

    /// <inheritdoc />
    protected override string SiteName => "AvDanYuWiki";

    /// <inheritdoc />
    public override async Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct)
    {
        var keyword = JavCodeParser.ToSearchKeyword(code);
        if (keyword.Length == 0)
        {
            return null;
        }

        var normalized = JavCodeParser.Normalize(code);
        var searchHtml = await GetHtmlAsync($"?s={Uri.EscapeDataString(keyword)}", ct).ConfigureAwait(false);
        if (searchHtml is null)
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(searchHtml);
        var candidates = SelectAttributes(doc, "//a[@href]", "href")
            .Select(ToAbsoluteUrl)
            .Where(url => ArticleUrl.IsMatch(url) && !url.Contains('#') && !url.Contains("/feed/", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        Logger.LogDebug("{Site}: {Count} article candidates for {Code}", SiteName, candidates.Count, normalized);
        var inspected = 0;
        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var html = await GetHtmlAsync(candidate, ct).ConfigureAwait(false);
            if (html is null)
            {
                continue;
            }

            inspected++;
            var video = ParseVideoPage(html, normalized);
            Logger.LogDebug("{Site}: {Url} => {Result}", SiteName, candidate, video is null ? "no record" : "record");
            if (video is not null)
            {
                return video;
            }

            // WordPress ranks an exact content match first. When even the top
            // hit never mentions the code, the site does not document this
            // title and the remaining hits are unrelated recent posts — stop
            // instead of downloading several more ~450 KB pages.
            if (inspected == 1 && !MentionsCode(html, normalized))
            {
                break;
            }
        }

        return null;
    }

    /// <summary>
    /// Reports whether a page mentions the code in any of the spellings these
    /// sites use ("ABP-982", "abp982", "abp00982"), script URLs included.
    /// </summary>
    /// <param name="html">Page HTML.</param>
    /// <param name="normalized">Canonical code.</param>
    /// <returns><c>true</c> when the page names the code.</returns>
    internal static bool MentionsCode(string html, string normalized)
    {
        var dash = normalized.LastIndexOf('-');
        if (dash <= 0 || dash == normalized.Length - 1)
        {
            return false;
        }

        var label = Regex.Escape(normalized[..dash]);
        var trimmedDigits = normalized[(dash + 1)..].TrimStart('0');
        var digits = Regex.Escape(trimmedDigits.Length == 0 ? "0" : trimmedDigits);
        var pattern = label + @"[-_ ]?0*" + digits + @"\b";
        return Regex.IsMatch(html, pattern, RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Parses one work article. The page's own code is read from the
    /// affiliate widget and must agree with the requested one, so a search
    /// hit for a different title never becomes a record.
    /// </summary>
    /// <param name="html">Article HTML.</param>
    /// <param name="normalized">Canonical requested code.</param>
    /// <returns>The parsed record, or <c>null</c> when the page is not this code's article.</returns>
    internal JavVideo? ParseVideoPage(string html, string normalized)
    {
        // A page can carry several affiliate widgets (this title plus related
        // ones), so any code match counts, not just the first widget's.
        var matched = false;
        foreach (Match widget in PageCode.Matches(html))
        {
            if (GenericSiteScraper.CodesAgree(JavCodeParser.Normalize(widget.Groups[1].Value), normalized))
            {
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var title = FirstNonEmpty(
            SelectText(doc, "//h1[contains(@class,'entry-title')]"),
            TitleSuffix.Replace(SelectText(doc, "//title"), string.Empty));
        if (string.IsNullOrWhiteSpace(title) || SiteScraper.IsErrorTitle(title))
        {
            Logger.LogDebug("{Site}: title rejected ('{Title}')", SiteName, title);
            return null;
        }

        // One description string carries the whole labelled block. It is
        // bounded (about 120 characters), so the last field is dropped when
        // the theme truncated it with an ellipsis rather than kept half-cut.
        var meta = SelectAttribute(doc, "//meta[@name='description']", "content");
        meta = WebUtility.HtmlDecode(meta ?? string.Empty);
        if (meta.Length == 0)
        {
            meta = Regex.Replace(WebUtility.HtmlDecode(doc.DocumentNode.InnerText), @"\s+", " ");
        }

        var video = new JavVideo
        {
            Code = normalized,
            Title = title.Trim(),
            Maker = FieldValue(meta, "メーカー", ["シリーズ"]),
            Director = FieldValue(meta, "監督", ["シリーズ", "メーカー"]),
        };

        // The article links every cast name to that performer's tag page, which
        // carries the aliases and reading used to merge name variants. URLs are
        // captured here and fetched lazily (one per performer, cached).
        var tagLinks = new List<(string Name, string Url)>();
        foreach (var anchor in doc.DocumentNode.SelectNodes("//a[@href]") ?? Enumerable.Empty<HtmlNode>())
        {
            var href = anchor.GetAttributeValue("href", string.Empty);
            var name = anchor.InnerText.Trim();
            if (name.Length == 0 || !href.Contains("/tag/", StringComparison.Ordinal))
            {
                continue;
            }

            if (!tagLinks.Any(link => string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                tagLinks.Add((name, ToAbsoluteUrl(href)));
            }
        }

        // The meta description separates names with spaces, which splits a
        // full name that itself contains a space. The tag anchors carry the
        // complete names, so reconcile split tokens back into the anchor form.
        var tagNames = tagLinks.Select(link => link.Name).ToList();
        video.Actresses = ReconcileCastNames(
            SplitNames(FieldValue(meta, "出演者", ["出演男優", "監督", "シリーズ", "メーカー"])),
            tagNames);
        video.MaleActors = ReconcileCastNames(
            SplitNames(FieldValue(meta, "出演男優", ["監督", "シリーズ", "メーカー"])),
            tagNames);

        foreach (var (name, url) in tagLinks)
        {
            if (video.Actresses.Concat(video.MaleActors)
                .Any(cast => string.Equals(cast, name, StringComparison.OrdinalIgnoreCase)))
            {
                video.PersonProfiles.TryAdd(name, url);
            }
        }

        var date = DateField.Match(meta);
        if (date.Success)
        {
            video.ReleaseDate = new DateTime(
                int.Parse(date.Groups[1].Value),
                int.Parse(date.Groups[2].Value),
                int.Parse(date.Groups[3].Value),
                0,
                0,
                0,
                DateTimeKind.Utc);
        }

        var runtime = RuntimeField.Match(meta);
        if (runtime.Success)
        {
            video.RuntimeMinutes = int.Parse(runtime.Groups[1].Value);
        }

        // The theme falls back to a placeholder thumbnail when the post has
        // no artwork; a placeholder must not become the library cover.
        var cover = SelectAttribute(doc, "//meta[@property='og:image']", "content");
        if (!string.IsNullOrWhiteSpace(cover)
            && !cover.Contains("no-image", StringComparison.OrdinalIgnoreCase))
        {
            video.CoverUrl = ToAbsoluteImageUrl(cover);
        }

        return video;
    }

    /// <summary>
    /// Reads one labelled value out of the metadata block, stopping at the
    /// next label so no field swallows its neighbour.
    /// </summary>
    /// <param name="meta">Description text (or body fallback).</param>
    /// <param name="label">Label to read.</param>
    /// <param name="nextLabels">Labels that end this value.</param>
    /// <returns>The trimmed value, or an empty string when absent/truncated.</returns>
    private static string FieldValue(string meta, string label, string[] nextLabels)
    {
        var stops = nextLabels.Union(MetaLabels).Where(l => !string.Equals(l, label, StringComparison.Ordinal));
        var stopPattern = string.Join('|', stops.Select(Regex.Escape));
        var match = Regex.Match(
            meta,
            Regex.Escape(label) + @"[:：]\s*(.*?)(?=(?:" + stopPattern + @")\s*[:：]|$)",
            RegexOptions.Singleline);
        if (!match.Success)
        {
            return string.Empty;
        }

        var value = match.Groups[1].Value.Trim(' ', '\u3000', '\t', '、');
        return value.EndsWith("...", StringComparison.Ordinal) || value.EndsWith('…')
            ? string.Empty
            : value;
    }

    /// <summary>Splits a field holding several performer names into tokens.</summary>
    /// <param name="value">Field value.</param>
    /// <returns>Distinct name tokens.</returns>
    private static List<string> SplitNames(string value)
        => value
            .Split([' ', '\u3000', '、', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => name.Length is > 0 and < 40)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Rebuilds cast names that contain spaces by replacing their split tokens
    /// with the complete name carried by the article's performer tag anchors.
    /// </summary>
    /// <param name="tokens">Names obtained from the description field.</param>
    /// <param name="tagNames">Complete performer names from /tag/ links.</param>
    /// <returns>Distinct names, with spaced anchor names restored.</returns>
    private static List<string> ReconcileCastNames(List<string> tokens, IReadOnlyList<string> tagNames)
    {
        foreach (var tag in tagNames)
        {
            var parts = tag.Split([' ', '\u3000'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length <= 1 || !parts.All(part => tokens.Contains(part, StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            var first = tokens.FindIndex(token => parts.Contains(token, StringComparer.OrdinalIgnoreCase));
            tokens.RemoveAll(token => parts.Contains(token, StringComparer.OrdinalIgnoreCase));
            tokens.Insert(Math.Clamp(first, 0, tokens.Count), tag);
        }

        return tokens.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
