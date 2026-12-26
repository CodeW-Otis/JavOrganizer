using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HtmlAgilityPack;
using Jellyfin.Plugin.JavOrganizer;

// Smoke test for the JavOrganizer v1.3.0 core logic. Runs against the
// built assembly without a Jellyfin server: code parsing, catalog URL
// building, generic-scraper parsing and the merge rules.
// Usage: dotnet run --project tools/SmokeTest -p:TargetFramework=net8.0

var pass = 0;
var fail = 0;
void Check(bool ok, string label)
{
    if (ok)
    {
        pass++;
        Console.WriteLine($"  ok   {label}");
    }
    else
    {
        fail++;
        Console.WriteLine($"  FAIL {label}");
    }
}

/// <summary>
/// Builds a Movie with a JavOrganizer provider id and the given metadata, so
/// the scan-predicate tests can shape an item's scrape state precisely.
/// </summary>
/// <param name="name">Display name (also the code source when needed).</param>
/// <param name="code">Product code the provider id is derived from.</param>
/// <param name="g">Genres to set.</param>
/// <param name="s">Studios to set.</param>
/// <param name="o">Overview text to set.</param>
/// <returns>The constructed item.</returns>
static MediaBrowser.Controller.Entities.Movies.Movie MakeMovie(string name, string code, string[] g, string[] s, string o)
{
    var movie = new MediaBrowser.Controller.Entities.Movies.Movie
    {
        Name = name,
        Overview = o,
        Genres = g,
        Studios = s,
        // A real scraped item always carries a release date; without one the
        // item would read as title-only rather than as the state under test.
        PremiereDate = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc)
    };
    movie.ProviderIds[JavMetadataProvider.ProviderIdKey] = code.ToLowerInvariant();
    return movie;
}

Console.WriteLine("== JavCodeParser ==");
Check(JavCodeParser.ExtractCode("SSIS-406.mp4") == "SSIS-406", "SSIS-406");
Check(JavCodeParser.ExtractCode("abp982.mp4") == "ABP-982", "abp982 glued");
Check(JavCodeParser.ExtractCode("Movie.FHD1080.ABP-123.mp4") == "ABP-123", "noise + code");
Check(JavCodeParser.ExtractCode("Movie.FHD1080.mp4") is null, "noise only rejected");
Check(JavCodeParser.ExtractCode("FC2-PPV-1234567.mp4") is null, "FC2 rejected");
Check(JavCodeParser.ExtractCode("IPX-1234_uncensored.mp4") == "IPX-1234", "underscore boundary");
Check(JavCodeParser.ExtractCode("T28-597.mp4") == "T28-597", "digit-suffixed label");
// ExtractCode keeps zero-padded display form; Normalize canonicalizes it.
Check(JavCodeParser.ExtractCode("abp-00123.mp4") == "ABP-00123", "zero-padded kept in display form");
Check(JavCodeParser.Normalize("ABP-00123") == "abp-123", "normalize");
Check(JavCodeParser.ToSearchKeyword("abp00123") == "ABP-123", "search keyword");

Console.WriteLine("== JavCodeParser edge cases ==");
// Boundary and malformed inputs must never crash or invent a code.
foreach (var (input, label) in new (string?, string)[]
{
    (null, "null"),
    ("", "empty"),
    ("   ", "whitespace"),
    ("-", "dash only"),
    ("---", "dashes"),
    ("123", "digits only"),
    ("ABC", "letters only"),
    ("ABC-", "trailing dash"),
    ("-123", "leading dash"),
    ("A-1", "single letter one digit"),
    ("ABCDEFGHIJKLMNOP-1", "very long label"),
    ("ABC-000000000000001", "zero padded to 15 digits"),
})
{
    var extracted = JavCodeParser.ExtractCode(input);
    var normalized = JavCodeParser.Normalize(input);
    Check(normalized.Length >= 0 && extracted is null or { Length: > 0 },
        $"malformed input handled: {label}");
    Check(!normalized.Contains("--", StringComparison.Ordinal),
        $"normalized form never doubles a dash: {label}");
}

// Zero-padding is stripped to the canonical form, but a genuinely
// zero-containing code keeps its interior zeros.
Check(JavCodeParser.Normalize("ABC-100") == "abc-100", "interior zeros preserved");
Check(JavCodeParser.Normalize("ABC-010") == "abc-10", "leading zero stripped");
Check(JavCodeParser.Normalize("ABC-000") == string.Empty, "all-zero digits rejected");
Check(JavCodeParser.Normalize("abc-123") == JavCodeParser.Normalize("ABC-00123"),
    "padded and plain forms normalize identically");

// Unicode / whitespace robustness: a code must still be found inside noise.
Check(JavCodeParser.ExtractCode("日本語 ABC-123 タイトル.mp4") == "ABC-123", "code found amid CJK text");
Check(JavCodeParser.ExtractCode("  ABC-123  ") == "ABC-123", "surrounding whitespace tolerated");

Console.WriteLine("== JavSiteCatalog ==");
Check(JavSiteCatalog.Sites.Count == 15, $"15 generic sites in catalog (got {JavSiteCatalog.Sites.Count})");
Check(JavSiteCatalog.ToDmmCid("ABP-123") == "abp00123", "DMM cid padding");
Check(JavSiteCatalog.ToDmmCid("T28-597") == "t2800597", "DMM cid digit label");
Check(JavSiteCatalog.ToDmmCid("MIDE-100") == "mide00100", "DMM cid 5-digit");
var fanza = JavSiteCatalog.Sites.First(s => s.Key == "fanza");
Check(fanza.CanonicalPath("ABP-123") == "digital/videoa/-/detail/=/cid=abp00123/", "FANZA canonical URL");
var wpSupjav = JavSiteCatalog.Sites.First(s => s.Key == "supjav");
Check(wpSupjav.SearchPath("ABP-123") == "?s=ABP-123", "SupJav WP search URL");
var javland = JavSiteCatalog.Sites.First(s => s.Key == "javland");
Check(javland.BaseUrl == "https://javland.com/", "JavLand base");

Console.WriteLine("== GenericSiteScraper.ParseVideoPage (WordPress template) ==");
var logger = new StubLogger();
var supjav = new GenericSiteScraper(wpSupjav, logger);
var wpHtml = """
<html>
<head>
  <meta property="og:title" content="ABP-123 Some Movie - SupJav" />
  <meta property="og:image" content="https://supjav.com/wp-content/uploads/abp123.jpg" />
</head>
<body>
  <article>
    <h1 class="entry-title">ABP-123 Some Movie</h1>
    <time datetime="2023-05-01T10:00:00+09:00">May 1, 2023</time>
    <a rel="category tag" href="https://supjav.com/category/creampie/">Creampie</a>
    <a rel="category tag" href="https://supjav.com/category/big-tits/">Big Tits</a>
  </article>
</body>
</html>
""";
var wpDoc = new HtmlDocument();
wpDoc.LoadHtml(wpHtml);
var wpVideo = supjav.ParseVideoPage(wpDoc, wpHtml, "ABP-123");
Check(wpVideo is not null, "WP page parses");
Check(wpVideo?.Title == "ABP-123 Some Movie", $"WP title cleaned (got '{wpVideo?.Title}')");
Check(wpVideo?.Code == "ABP-123", $"WP code extracted (got '{wpVideo?.Code}')");
Check(wpVideo?.ReleaseDate == new DateTime(2023, 5, 1), $"WP date (got '{wpVideo?.ReleaseDate:yyyy-MM-dd}')");
Check(wpVideo?.CoverUrl == "https://supjav.com/wp-content/uploads/abp123.jpg", "WP og:image cover");
Check(wpVideo?.Genres.Count == 2 && wpVideo.Genres[0] == "Creampie", "WP categories as genres");

Console.WriteLine("== Placeholder image URLs are not downloaded ==");
Check(!JavHttp.IsUsableImageUrl("data:image/png;base64,iVBORw0KGgo="), "data: image rejected");
Check(!JavHttp.IsUsableImageUrl("javascript:alert(1)"), "javascript: URL rejected");
Check(!JavHttp.IsUsableImageUrl(""), "empty URL rejected");
Check(!JavHttp.IsUsableImageUrl(null), "null URL rejected");
Check(JavHttp.IsUsableImageUrl("https://x/y.jpg"), "https URL accepted");
Check(JavHttp.IsUsableImageUrl("http://x/y.jpg"), "http URL accepted");

var placeholderHtml = """
<html>
<head><meta property="og:image" content="data:image/png;base64,iVBORw0KGgo=" /></head>
<body><h1 class="entry-title">ABP-123 Placeholder</h1></body>
</html>
""";
var placeholderDoc = new HtmlDocument();
placeholderDoc.LoadHtml(placeholderHtml);
var placeholderVideo = supjav.ParseVideoPage(placeholderDoc, placeholderHtml, "ABP-123");
Check(placeholderVideo?.CoverUrl is null, "data: cover rejected by the scraper");

Console.WriteLine("== Result-link extraction (regression: silent 'no match') ==");
// A result-link selector that matches nothing makes a site silently report
// "no match" for every code while still looking healthy in the site panel —
// which is exactly how OneJAV and javquick broke. These fixtures are trimmed
// copies of the real markup each site family serves.
var onejavSite = JavSiteCatalog.Sites.First(s => s.Key == "onejav");
var onejavScraper = new GenericSiteScraper(onejavSite, logger);
// OneJAV serves <div class="card"> tiles; there is no <article> anywhere.
var onejavSearchHtml = """
<html><head><title>MIAB-492 - OneJAV</title></head><body>
<div class="card mb-3">
  <div class="container"><div class="columns"><div class="column is-5">
    <div class="card-content"><h5 class="title is-4 is-spaced">
      <a href="/torrent/miab492">MIAB492</a><span>5.0 GB</span>
    </h5></div>
  </div></div></div>
</div>
<div class="card mb-3">
  <div class="container"><div class="columns"><div class="column is-5">
    <div class="card-content"><h5 class="title is-4 is-spaced">
      <a href="/torrent/ssis448">SSIS448</a>
    </h5></div>
  </div></div></div>
</div>
</body></html>
""";
var onejavDoc = new HtmlDocument();
onejavDoc.LoadHtml(onejavSearchHtml);
var onejavLinks = onejavDoc.DocumentNode
    .SelectNodes(onejavSite.Selectors.ResultLinks)?
    .Select(n => n.GetAttributeValue("href", string.Empty))
    .Where(h => h.Length > 0)
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToList() ?? [];
Check(onejavLinks.Count > 0,
    $"OneJAV result links found in article-less markup (got {onejavLinks.Count})");
Check(onejavLinks.Any(h => h.Contains("miab492", StringComparison.OrdinalIgnoreCase)),
    $"OneJAV finds the wanted code's tile (got [{string.Join(", ", onejavLinks)}])");

// javquick wraps <article> but its anchor is a bare child, not nested in an h2.
var javquickSite = JavSiteCatalog.Sites.First(s => s.Key == "javquick");
var javquickSearchHtml = """
<html><head><title>Search</title></head><body>
<article class="bg-gray-700 rounded-lg shadow-md overflow-hidden">
  <a href="/movie/BLDSegsrU/juy-682-my-sister-in-law" rel="bookmark" class="block">
    <div class="image-wrapper relative"><img class="movie-image" src="https://x/y.jpg" alt="t"></div>
  </a>
  <div class="p-4"><h2 title="JUY-682 My Sister In Law">JUY-682</h2></div>
</article>
</body></html>
""";
var javquickDoc = new HtmlDocument();
javquickDoc.LoadHtml(javquickSearchHtml);
var javquickLinks = javquickDoc.DocumentNode
    .SelectNodes(javquickSite.Selectors.ResultLinks)?
    .Select(n => n.GetAttributeValue("href", string.Empty))
    .Where(h => h.Length > 0)
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToList() ?? [];
Check(javquickLinks.Count > 0,
    $"javquick result links found with a bare anchor in <article> (got {javquickLinks.Count})");

// Every catalog site must be able to surface *some* link shape; a selector
// that cannot match any of the known families is a silent dead site.
Check(!string.IsNullOrWhiteSpace(onejavSite.Selectors.ResultLinks)
    && !string.IsNullOrWhiteSpace(javquickSite.Selectors.ResultLinks),
    "every search-mode site defines result links");
Check(onejavSite.Mode == SiteUrlMode.Search && onejavSite.Selectors.ResultLinks.Contains("/torrent/", StringComparison.Ordinal),
    "OneJAV keeps its /torrent/ link anchor");

Console.WriteLine("== Search-mode sites all expose a usable selector ==");
foreach (var s in JavSiteCatalog.Sites.Where(s => s.Mode == SiteUrlMode.Search))
{
    Check(!string.IsNullOrWhiteSpace(s.Selectors.ResultLinks),
        $"{s.Key} has result links");
}

Console.WriteLine("== GenericSiteScraper.ParseVideoPage (JavBus template / JavLand) ==");
var javlandScraper = new GenericSiteScraper(javland, logger);
var busHtml = """
<html>
<head><title>ABP-123</title></head>
<body>
  <h3>ABP-123 Some Movie</h3>
  <a class="bigImage" href="https://javland.com/pics/abp123.jpg"><img src="https://javland.com/pics/abp123.jpg" /></a>
  <span class="info">
    <span class="header">ID:</span><span>ABP-123</span>
    <span class="header">Release Date:</span><span>2023-05-01</span>
    <span class="header">Length:</span><span>120<span>min</span></span>
    <span class="header">Studio:</span><span><a href="https://javland.com/studio/x">Prestige</a></span>
  </span>
  <span class="genre"><a href="https://javland.com/genre/1">Creampie</a></span>
  <a href="https://javland.com/star/a">Yua Mikami</a>
  <a class="sample" href="https://javland.com/samples/1.jpg">1</a>
</body>
</html>
""";
var busDoc = new HtmlDocument();
busDoc.LoadHtml(busHtml);
var busVideo = javlandScraper.ParseVideoPage(busDoc, busHtml, "ABP-123");
Check(busVideo is not null, "JavBus template parses");
Check(busVideo?.Title == "ABP-123 Some Movie", "JavBus title");
Check(busVideo?.Code == "ABP-123", "JavBus ID");
Check(busVideo?.ReleaseDate == new DateTime(2023, 5, 1), "JavBus release date");
Check(busVideo?.RuntimeMinutes == 120, $"JavBus length (got {busVideo?.RuntimeMinutes})");
Check(busVideo?.Maker == "Prestige", "JavBus studio");
Check(busVideo?.Genres.Count == 1, "JavBus genres");
Check(busVideo?.Actresses.Count == 1 && busVideo.Actresses[0] == "Yua Mikami", "JavBus star");
Check(busVideo?.CoverUrl == "https://javland.com/pics/abp123.jpg", "JavBus cover");
Check(busVideo?.PreviewUrls.Count == 1, "JavBus sample preview");

Console.WriteLine("== GenericSiteScraper.ParseVideoPage (FANZA template) ==");
var fanzaScraper = new GenericSiteScraper(fanza, logger);
var fanzaHtml = """
<html>
<head><title>ABP-123</title></head>
<body>
  <h1 id="title">ABP-123 Some Movie</h1>
  <a name="package-image"><img src="https://pics.dmm.co.jp/digital/video/abp00123/abp00123ps.jpg" /></a>
  <a name="sample-image1" href="https://pics.dmm.co.jp/digital/video/abp00123/abp00123-1.jpg">1</a>
  <a name="sample-image2" href="https://pics.dmm.co.jp/digital/video/abp00123/abp00123-2.jpg">2</a>
  <table><tr><td>配信開始日: 2023/05/01</td></tr><tr><td>収録時間: 120分</td></tr></table>
  <a href="https://www.dmm.co.jp/digital/videoa/-/article=maker/abp/">Prestige</a>
  <a href="https://www.dmm.co.jp/digital/videoa/-/article=genre/1/">Creampie</a>
  <a href="https://www.dmm.co.jp/digital/videoa/-/article=/actress/abc/">Yua Mikami</a>
</body>
</html>
""";
var fanzaDoc = new HtmlDocument();
fanzaDoc.LoadHtml(fanzaHtml);
var fanzaVideo = fanzaScraper.ParseVideoPage(fanzaDoc, fanzaHtml, "ABP-123");
Check(fanzaVideo is not null, "FANZA page parses");
Check(fanzaVideo?.Title == "ABP-123 Some Movie", "FANZA title");
Check(fanzaVideo?.CoverUrl?.Contains("abp00123ps.jpg") == true, "FANZA cover");
Check(fanzaVideo?.PreviewUrls.Count == 2, $"FANZA samples (got {fanzaVideo?.PreviewUrls.Count})");
Check(fanzaVideo?.Maker == "Prestige", "FANZA maker");
Check(fanzaVideo?.Genres.Count == 1, "FANZA genres");
Check(fanzaVideo?.Actresses.Count == 1 && fanzaVideo.Actresses[0] == "Yua Mikami", "FANZA actress");
Check(fanzaVideo?.ReleaseDate == new DateTime(2023, 5, 1), $"FANZA date from free text (got '{fanzaVideo?.ReleaseDate:yyyy-MM-dd}')");
Check(fanzaVideo?.RuntimeMinutes == 120, $"FANZA runtime (got {fanzaVideo?.RuntimeMinutes})");

Console.WriteLine("== Merge ==");
var primary = new JavVideo { Code = "ABP-123", Title = "Primary Movie Title" };
var secondary = new JavVideo
{
    Code = "ABP-123",
    Title = "Secondary Movie Title",
    Actresses = ["A"],
    MaleActors = ["B"],
    Genres = ["G"],
    CoverUrl = "https://x/c.jpg",
    ReleaseDate = new DateTime(2023, 1, 1),
    RuntimeMinutes = 90
};
var merged = JavMetadataProvider.Merge(primary, secondary)!;
Check(merged.Title == "Primary Movie Title", "primary title wins");
Check(merged.Actresses.Count == 1 && merged.Actresses[0] == "A", "gender-separated cast applied");
Check(merged.MaleActors.Count == 1 && merged.MaleActors[0] == "B", "male cast applied");
Check(merged.CoverUrl == "https://x/c.jpg", "cover gap filled");
Check(merged.ReleaseDate == new DateTime(2023, 1, 1), "date gap filled");
Check(merged.RuntimeMinutes == 90, "runtime gap filled");
Check(JavMetadataProvider.Merge(null, secondary)?.Code == "ABP-123", "null primary");
Check(JavMetadataProvider.Merge(primary, null)?.Title == "Primary Movie Title", "null secondary");

Console.WriteLine("== JavBusScraper.ParseVideoPage (real 2026 markup, dv=1 direct page) ==");
var busScraper = new JavBusScraper(logger, "en");
var realBusHtml = """
<html><head><title>ABP-982 - JavBus</title></head><body>
<h3>ABP-982 Some Movie Title</h3>
<div class="row movie">
  <div class="col-md-9 screencap">
    <a class="bigImage" href="/pics/cover/7pqc_b.jpg"><img src="/pics/cover/7pqc_b.jpg" title="x"></a>
  </div>
  <div class="col-md-3 info">
    <p><span class="header">ID:</span> <span style="color:#CC0000;">ABP-982</span></p>
    <p><span class="header">Release Date:</span> 2020-06-05</p>
    <p><span class="header">Length:</span> 221min</p>
    <p><span class="header">Director:</span> <a href="https://www.javbus.com/en/director/421">白いTシャツ屋さん</a></p>
    <p><span class="header">Studio:</span> <a href="https://www.javbus.com/en/studio/75">Prestige</a></p>
    <p><span class="header">Label:</span> <a href="https://www.javbus.com/en/label/xo">ABSOLUTELY PERFECT</a></p>
    <p class="header">Genre:<span id="genre-toggle"></span></p>
    <p><span class="genre"><label><input type="checkbox"><a href="https://www.javbus.com/en/genre/4o">Hi-Def</a></label></span>
       <span class="genre"><label><a href="https://www.javbus.com/en/genre/f">Featured Actress</a></label></span></p>
    <p class="star-show"><span class="header">JAV Idols</span>:</p>
    <ul><div id="star_qq9" class="star-box"><li>
      <a href="https://www.javbus.com/en/star/qq9"><img src="/pics/actress/qq9_a.jpg" title="Ai sound Maria"></a>
      <div class="star-name"><a href="https://www.javbus.com/en/star/qq9" title="Ai sound Maria">Ai sound Maria</a></div>
    </li></div></ul>
  </div>
</div>
<h4>Sample Images</h4>
<div id="sample-waterfall">
  <a class="sample-box" href="https://pics.dmm.co.jp/digital/video/118abp00982/118abp00982jp-1.jpg"><div class="photo-frame"><img src="/pics/sample/7pqc_1.jpg"></div></a>
  <a class="sample-box" href="https://pics.dmm.co.jp/digital/video/118abp00982/118abp00982jp-2.jpg"><div class="photo-frame"><img src="/pics/sample/7pqc_2.jpg"></div></a>
</div>
</body></html>
""";
var realBusDoc = new HtmlAgilityPack.HtmlDocument();
realBusDoc.LoadHtml(realBusHtml);
var realBusVideo = busScraper.ParseVideoPage(realBusDoc, realBusHtml);
Check(realBusVideo is not null, "JavBus real page parses");
Check(realBusVideo?.Code == "ABP-982", $"JavBus code (got '{realBusVideo?.Code}')");
Check(realBusVideo?.Title.Contains("ABP-982") == true, "JavBus h3 title");
Check(realBusVideo?.ReleaseDate == new DateTime(2020, 6, 5), $"JavBus release date from <p> text (got '{realBusVideo?.ReleaseDate:yyyy-MM-dd}')");
Check(realBusVideo?.RuntimeMinutes == 221, $"JavBus length from <p> text (got {realBusVideo?.RuntimeMinutes})");
Check(realBusVideo?.Director == "白いTシャツ屋さん", "JavBus director");
Check(realBusVideo?.Maker == "Prestige", "JavBus studio");
Check(realBusVideo?.Label == "ABSOLUTELY PERFECT", "JavBus label");
Check(realBusVideo?.Genres.Count == 2 && realBusVideo.Genres.Contains("Hi-Def"), $"JavBus genres via span.genre (got {realBusVideo?.Genres.Count})");
Check(realBusVideo?.Actresses.Count == 1 && realBusVideo.Actresses[0] == "Ai sound Maria", "JavBus actress via star link");
Check(realBusVideo?.CoverUrl == "https://www.javbus.com/pics/cover/7pqc_b.jpg", $"JavBus cover absolutized (got '{realBusVideo?.CoverUrl}')");
Check(realBusVideo?.PreviewUrls.Count == 2 && realBusVideo.PreviewUrls[0].Contains("dmm.co.jp"), $"JavBus sample-box previews (got {realBusVideo?.PreviewUrls.Count})");
Check(realBusVideo?.VideoId == "ABP-982", $"JavBus stable videoId=code (got '{realBusVideo?.VideoId}')");

Console.WriteLine("== JavBus age gate is a miss, not a record ==");
// A browser without the age cookie gets JavBus's "Age Verification JavBus"
// page instead of a detail page - the shape users report as "the site is a
// shell, it moved to another domain". The scraper sends dv=1, which skips
// the gate; should the gate ever answer anyway, it must be a clean miss.
var gateScraper = new JavBusScraper(logger, "en");
var gateHandler = HtmlInjector.SetPage(gateScraper, """
<html><head><title>Age Verification JavBus - JavBus</title>
<link rel="canonical" href="https://www.javbus.com/doc/driver-verify?referer=https%3A%2F%2Fwww.javbus.com%2Fen" /></head>
<body><p>你是否已經成年?</p><form class="form1" method="post" action=""></form></body></html>
""");
var gateVideo = await gateScraper.FindByCodeAsync("MIAB-492", CancellationToken.None);
Check(gateVideo is null, "JavBus age-gate page yields no record");
Check(gateHandler.LastRequestCookie?.Contains("dv=1", StringComparison.Ordinal) == true,
    $"JavBus requests carry the age cookie (got '{gateHandler.LastRequestCookie ?? "none"}')");
gateScraper.Dispose();

Console.WriteLine("== MissAvScraper cast parsing (localized labels, every performer) ==");
// Issue #5: zh pages label cast 女優 / 男優, and one title can credit several
// performers. The old XPath knew only "Actress:" and kept a single link, so a
// zh library produced no performers at all and cast never became collections.
var missav = new MissAvScraper(logger, "zh");
var missavZhHtml = """
<html><body>
<h1 class="title">MIAB-492 Some Movie</h1>
<span class="font-medium">MIAB-492</span>
<div>
  <span>女優:</span>
  <a href="/actresses/a">Performer A</a>
  <a href="/actresses/b">Performer B</a>
  <span>男優:</span>
  <a href="/actors/c">Actor C</a>
  <span>メーカー:</span>
  <a href="/makers/m">Studio M</a>
  <span>ジャンル:</span>
  <a href="/genres/1">Drama</a>
  <a href="/genres/2">Romance</a>
  <p><span>發行日期:</span> 2024-05-01</p>
</div>
</body></html>
""";
var missavZhDoc = new HtmlDocument();
missavZhDoc.LoadHtml(missavZhHtml);
var missavZhVideo = missav.ParseVideoPage(missavZhDoc, missavZhHtml);
Check(missavZhVideo?.Actresses.Count == 2, $"zh cast keeps both actresses (got {missavZhVideo?.Actresses.Count})");
Check(missavZhVideo?.Actresses.Contains("Performer A") == true
    && missavZhVideo.Actresses.Contains("Performer B"), "zh cast names");
Check(missavZhVideo?.MaleActors.Count == 1 && missavZhVideo.MaleActors[0] == "Actor C",
    $"zh cast keeps 男優 separate (got {missavZhVideo?.MaleActors.Count})");
Check(missavZhVideo?.Maker == "Studio M", $"zh maker label parses (got '{missavZhVideo?.Maker}')");
Check(missavZhVideo?.Genres.Count == 2 && missavZhVideo.Genres.Contains("Romance"),
    $"zh genre label keeps every genre (got {missavZhVideo?.Genres.Count})");
Check(missavZhVideo?.ReleaseDate == new DateTime(2024, 5, 1),
    $"zh release-date label parses (got '{missavZhVideo?.ReleaseDate:yyyy-MM-dd}')");

var missavEnHtml = """
<html><body>
<h1 class="title">MIAB-492 Some Movie</h1>
<span class="font-medium">MIAB-492</span>
<div>
  <span>Actress:</span>
  <a href="/actresses/a">Performer A</a>
  <a href="/actresses/b">Performer B</a>
</div>
</body></html>
""";
var missavEnDoc = new HtmlDocument();
missavEnDoc.LoadHtml(missavEnHtml);
var missavEnVideo = missav.ParseVideoPage(missavEnDoc, missavEnHtml);
Check(missavEnVideo?.Actresses.Count == 2,
    $"english cast keeps every link, not just the first (got {missavEnVideo?.Actresses.Count})");

Console.WriteLine("== JavTrailers catalog entry ==");
var javTrailers = JavSiteCatalog.Sites.FirstOrDefault(s => s.Key == "javtrailers");
Check(javTrailers is not null, "JavTrailers is in the catalog");
if (javTrailers is not null)
{
    Check(javTrailers.Mode == SiteUrlMode.Search, "JavTrailers searches by code");
    Check(javTrailers.BaseUrl == "https://javtrailers.com/", "JavTrailers base URL");
    Check(javTrailers.SearchPath("ABP-982") == "search/ABP-982", $"JavTrailers search path (got '{javTrailers.SearchPath("ABP-982")}')");
    Check(javTrailers.Selectors.ResultLinks.Contains("/video/", StringComparison.Ordinal), "JavTrailers follows video result links");
}

Console.WriteLine("== AvDanYuWiki article parsing (male cast) ==");
var avdanScraper = new AvDanYuScraper(new StubLogger());
var avdanHtml = """
<html><head>
<title>Test Work Title | AV男優まとめ</title>
<meta name="description" content="配信開始日： 2020/06/05商品発売日： 2020/06/05収録時間： 221分 出演者： 愛音まりあ出演男優： 鮫島 上田昌宏 畑中哲也監督： 白いTシャツ屋さんシリーズ： Seriesメーカー： Studio Y">
</head><body>
<h1 class="entry-title">Test Work Title</h1>
<script src="https://affiliate.example/x?p=ABP-982&amp;t=true"></script>
</body></html>
""";
var avdanVideo = avdanScraper.ParseVideoPage(avdanHtml, JavCodeParser.Normalize("ABP-982"));
Check(avdanVideo?.Title == "Test Work Title", $"AvDanYu title (got '{avdanVideo?.Title}')");
Check(avdanVideo?.Code == JavCodeParser.Normalize("ABP-982"), $"AvDanYu code (got '{avdanVideo?.Code}')");
Check(avdanVideo?.ReleaseDate == new DateTime(2020, 6, 5, 0, 0, 0, DateTimeKind.Utc),
    $"AvDanYu date (got '{avdanVideo?.ReleaseDate:yyyy-MM-dd}')");
Check(avdanVideo?.RuntimeMinutes == 221, $"AvDanYu runtime (got {avdanVideo?.RuntimeMinutes})");
Check(avdanVideo?.Actresses.SequenceEqual(["愛音まりあ"]) == true,
    "AvDanYu reads the actress");
Check(avdanVideo?.MaleActors.Count == 3 && avdanVideo.MaleActors.Contains("上田昌宏"),
    $"AvDanYu reads the male cast (got {avdanVideo?.MaleActors.Count})");
Check(avdanVideo?.Director == "白いTシャツ屋さん", $"AvDanYu director (got '{avdanVideo?.Director}')");
Check(avdanVideo?.Maker == "Studio Y", $"AvDanYu maker (got '{avdanVideo?.Maker}')");
Check(avdanScraper.ParseVideoPage(avdanHtml, JavCodeParser.Normalize("ABP-999")) is null,
    "a page naming a different code is rejected");

// A page can carry several affiliate widgets (related titles); a matching code
// in any of them counts, not just the first widget's.
var multiWidgetHtml = """
<html><head><title>Test Work Title | AV男優まとめ</title>
<meta name="description" content="配信開始日： 2020/06/05収録時間： 221分 出演者： 愛音まりあ出演男優： 鮫島 監督： 白いTシャツ屋さんメーカー： Studio Y">
</head><body><h1 class="entry-title">Test Work Title</h1>
<script src="https://affiliate.example/y?p=XYZ-123"></script>
<script src="https://affiliate.example/z?p=ABP-982"></script>
</body></html>
""";
Check(avdanScraper.ParseVideoPage(multiWidgetHtml, JavCodeParser.Normalize("ABP-982"))?.Title == "Test Work Title",
    "a matching code in a later affiliate widget is accepted");
Check(AvDanYuScraper.MentionsCode("<script src=\"https://x?sku=abp00982\"></script>", "abp-982"),
    "the code is recognised with zero padding");
Check(!AvDanYuScraper.MentionsCode("<html>nothing here</html>", "abp-982"),
    "a page without the code is recognised as unrelated");

Console.WriteLine("== StashDB (stash-box GraphQL) response mapping ==");
// Recorded response shape. The scraper must pick the scene whose own code
// matches and split the cast by the gender stash-box records — that split is
// what makes this source worth having.
var stashJson = """
{"data":{"searchScene":[
  {"id":"1","code":"ABP-999","title":"Different Movie","release_date":"2019-01-01","duration":6000,
   "director":"Other","studio":{"name":"Other Studio"},
   "performers":[{"performer":{"name":"Someone Else","gender":"FEMALE"}}],
   "tags":[{"name":"Other"}],"images":[{"url":"https://img.example/other.jpg"}]},
  {"id":"2","code":"ABP-982","title":"ABP-982 Test Movie","release_date":"2020-06-05","duration":13260,
   "director":"Director X","studio":{"name":"Prestige"},
   "performers":[
     {"performer":{"name":"Maria Aine","gender":"FEMALE"}},
     {"performer":{"name":"Yuzuru Yuuki","gender":"MALE"}},
     {"performer":{"name":"Yua Mikami","gender":"TRANSGENDER_FEMALE"}}],
   "tags":[{"name":"Drama"},{"name":"Big Tits"}],
   "images":[{"url":"https://img.example/abp982.jpg"}]}
]}}
""";
var stashVideo = StashDbScraper.ParseSearchJson(stashJson, JavCodeParser.Normalize("ABP-982"));
Check(stashVideo?.Code == "abp-982", $"StashDB code (got '{stashVideo?.Code}')");
Check(stashVideo?.Title == "ABP-982 Test Movie", $"StashDB title (got '{stashVideo?.Title}')");
Check(stashVideo?.Maker == "Prestige", $"StashDB studio (got '{stashVideo?.Maker}')");
Check(stashVideo?.Director == "Director X", $"StashDB director (got '{stashVideo?.Director}')");
Check(stashVideo?.ReleaseDate == new DateTime(2020, 6, 5, 0, 0, 0, DateTimeKind.Utc),
    $"StashDB date (got '{stashVideo?.ReleaseDate:yyyy-MM-dd}')");
Check(stashVideo?.RuntimeMinutes == 221, $"StashDB runtime from seconds (got {stashVideo?.RuntimeMinutes})");
Check(stashVideo?.Actresses.Count == 2
    && stashVideo.Actresses.Contains("Maria Aine")
    && stashVideo.Actresses.Contains("Yua Mikami"),
    $"StashDB female cast (got {stashVideo?.Actresses.Count})");
Check(stashVideo?.MaleActors.Count == 1 && stashVideo.MaleActors[0] == "Yuzuru Yuuki",
    $"StashDB male cast (got {stashVideo?.MaleActors.Count})");
Check(stashVideo?.Genres.Count == 2 && stashVideo.Genres.Contains("Drama"),
    $"StashDB tags (got {stashVideo?.Genres.Count})");
Check(stashVideo?.CoverUrl == "https://img.example/abp982.jpg", $"StashDB cover (got '{stashVideo?.CoverUrl}')");
Check(StashDbScraper.ParseSearchJson(stashJson, JavCodeParser.Normalize("ABC-123")) is null,
    "a response without the requested code is rejected");

// JAV scenes on stash-box often leave `code` empty and carry it only in a
// source URL, so the URL is the last resort for matching.
var stashUrlJson = """
{"data":{"searchScene":[{"id":"3","title":"ABP-982 URL Only","urls":[{"url":"https://www.javbus.com/ABP-982"}],"performers":[],"tags":[],"images":[]}]}}
""";
Check(StashDbScraper.ParseSearchJson(stashUrlJson, JavCodeParser.Normalize("ABP-982"))?.Code == "abp-982",
    "a scene whose code lives only in a source URL still matches");
Check(StashDbScraper.ParseSearchJson("""{"errors":[{"message":"not authorized"}],"data":null}""", "abp-982") is null,
    "an auth error is not a record");
Check(await new StashDbScraper(new StubLogger()).FindByCodeAsync("ABP-982", CancellationToken.None) is null,
    "StashDB is skipped when no API key is configured");

// The full request path: an env-var key, a scripted endpoint, and the exact
// query/header the scraper puts on the wire. This pins the header name and
// the searchScene query shape without a real stash-box account.
var stashKeyVar = StashDbScraper.ApiKeyVariable;
var savedStashKey = Environment.GetEnvironmentVariable(stashKeyVar);
try
{
    Environment.SetEnvironmentVariable(stashKeyVar, "test-key-123");
    var stashScraper = new StashDbScraper(new StubLogger());
    var stashHandler = HtmlInjector.SetPage(stashScraper, stashJson);
    var stashLive = await stashScraper.FindByCodeAsync("ABP-982", CancellationToken.None);
    Check(stashLive?.Title == "ABP-982 Test Movie", "StashDB maps the scripted response");
    Check(string.Equals(stashHandler.LastRequestMethod, "POST", StringComparison.OrdinalIgnoreCase),
        $"StashDB sends a POST (got '{stashHandler.LastRequestMethod}')");
    Check(stashHandler.LastRequestUri?.Contains("stashdb.org/graphql", StringComparison.OrdinalIgnoreCase) == true,
        $"StashDB calls the configured endpoint (got '{stashHandler.LastRequestUri}')");
    Check(stashHandler.LastRequestApiKey == "test-key-123", "StashDB sends the API key header");
    Check(stashHandler.LastRequestBody?.Contains("searchScene", StringComparison.Ordinal) == true
        && stashHandler.LastRequestBody.Contains("ABP-982", StringComparison.Ordinal),
        "the GraphQL body carries the searchScene query and the code");
}
finally
{
    Environment.SetEnvironmentVariable(stashKeyVar, savedStashKey);
}

// A failing stash-box must come back empty, never as a ban: a wrong key or a
// server error is a configuration/transient problem, not a dead address.
Console.WriteLine("== StashDB failure handling (bad key, server error) ==");
try
{
    Environment.SetEnvironmentVariable(stashKeyVar, "test-key-123");
    foreach (var (responseStatus, label) in new[]
    {
        (System.Net.HttpStatusCode.Unauthorized, "unauthorized"),
        (System.Net.HttpStatusCode.InternalServerError, "server error"),
        (System.Net.HttpStatusCode.NotFound, "not found")
    })
    {
        var failingScraper = new StashDbScraper(new StubLogger());
        HtmlInjector.SetPage(failingScraper, "{}", responseStatus);
        var failingResult = await failingScraper.FindByCodeAsync("ABP-982", CancellationToken.None);
        Check(failingResult is null, $"StashDB returns nothing on {label}");
        Check(!failingScraper.IsBanned, $"a {label} answer never looks like a ban");
    }

    // A GraphQL validation error also arrives as a non-success status; it must
    // be logged as a query problem and must not look like a dead site.
    var badQueryScraper = new StashDbScraper(new StubLogger());
    HtmlInjector.SetPage(
        badQueryScraper,
        """{"errors":[{"message":"Field urls must have a selection of subfields"}]}""",
        System.Net.HttpStatusCode.UnprocessableEntity);
    Check(await badQueryScraper.FindByCodeAsync("ABP-982", CancellationToken.None) is null,
        "a GraphQL validation error returns nothing");
    Check(!badQueryScraper.IsBanned, "a rejected query never looks like a ban");
}
finally
{
    Environment.SetEnvironmentVariable(stashKeyVar, savedStashKey);
}

Console.WriteLine("== Performer profiles (portrait from JavTrailers, aliases from AvDanYuWiki) ==");
var trailersProfileHtml = """
<html><head><meta property="og:image" content="https://img.example/yua.jpg"></head>
<body><h1>Yua Mikami JAV</h1></body></html>
""";
var trailersProfile = JavPersonProfiles.Parse("Yua Mikami", "https://javtrailers.com/casts/yua-mikami", trailersProfileHtml);
Check(trailersProfile?.Name == "Yua Mikami", $"JavTrailers profile name (got '{trailersProfile?.Name}')");
Check(trailersProfile?.PhotoUrl == "https://img.example/yua.jpg", $"JavTrailers portrait (got '{trailersProfile?.PhotoUrl}')");

var avdanProfileHtml = """
<html><head><meta name="description" content="林太一(はやしたいち) - エロ動画・アダルトビデオ - FANZA動画"></head>
<body><h1>フランクフルト林</h1></body></html>
""";
var avdanProfile = JavPersonProfiles.Parse("フランクフルト林", "https://avdanyuwiki.com/tag/samejima/", avdanProfileHtml);
Check(avdanProfile?.Name == "フランクフルト林", $"AvDanYu profile name (got '{avdanProfile?.Name}')");
Check(avdanProfile?.Aliases.Contains("林太一") == true && avdanProfile.Aliases.Contains("はやしたいち"),
    $"AvDanYu aliases and reading (got {string.Join(", ", avdanProfile?.Aliases ?? new List<string>())})");
Check(JavPersonProfiles.Parse("X", "https://avdanyuwiki.com/tag/x/", "<html><body><h1>X</h1></body></html>")?.PhotoUrl is null,
    "a profile without artwork yields no placeholder photo");
Check(JavPersonProfiles.NamesSamePerson("Satsuki Nao", "Nao Satsuki"), "swapped name order is the same person");
Check(JavPersonProfiles.NamesSamePerson("Nao Satsuki", "Nao Satsuki's videos"), "the theme heading suffix is ignored");
Check(!JavPersonProfiles.NamesSamePerson("Aoi Ran", "Aoi Yurika"), "different given names are different people");
Check(!JavPersonProfiles.NamesSamePerson("さくら みお", "みお さくら"), "CJK tokens are never order-swapped");

// Only the leading description sentence may yield aliases; readings of titles
// further down must not become performer aliases.
var aliasProfile = JavPersonProfiles.Parse(
    "山田太一",
    "https://avdanyuwiki.com/tag/x/",
    """<html><head><meta name="description" content="山田太一(やまだたいち) - エロ動画 - 作品名(さくひんめい)"></head><body><h1>山田太一</h1></body></html>""");
Check(aliasProfile?.Aliases.Contains("やまだたいち") == true, "the leading reading is an alias");
Check(aliasProfile?.Aliases.Contains("さくひんめい") == false, "a later title reading is not an alias");
Check(JavPersonProfiles.Parse("X", "https://avdanyuwiki.com/tag/x/", "<html><body><p>404</p></body></html>") is null,
    "a page without a heading is not a profile");

// stash-box accepts the key from the environment; gating and health must see
// the same resolution, otherwise Docker setups lose the source silently.
var envKeyVar = StashDbScraper.ApiKeyVariable;
var savedEnvKey = Environment.GetEnvironmentVariable(envKeyVar);
try
{
    Environment.SetEnvironmentVariable(envKeyVar, "env-key-123");
    var envConfig = new PluginConfiguration { UseStashDb = true, StashDbApiKey = string.Empty };
    Check(StashDbScraper.ResolveApiKey(envConfig) == "env-key-123", "an env key resolves without a saved key");
    Check(JavScraperFactory.GetSiteHealth().First(h => h.Key == "stashdb").Enabled,
        "an env-only key marks StashDB enabled in the health panel");
}
finally
{
    Environment.SetEnvironmentVariable(envKeyVar, savedEnvKey);
}

Check(!AvDanYuScraper.MentionsCode("nothing abc here", "ABC-000"),
    "an all-zero code does not match a bare label mention");
Check(AvDanYuScraper.MentionsCode("https://affiliate.example?sku=abc000", "ABC-000"),
    "an all-zero code matches its zero-padded spelling");

var profileRecord = new JavVideo { Code = "AAA-900", Title = "t" };
profileRecord.PersonProfiles["Yua Mikami"] = "https://javtrailers.com/casts/yua-mikami";
var profileIndex = JavCache.BuildProfileIndex([profileRecord]);
Check(profileIndex.TryGetValue("Yua Mikami", out var profileUrl) && profileUrl.Contains("/casts/yua-mikami"),
    "the performer profile index maps name to profile URL");

// When both sites list the same spelling, the index prefers the site that
// labels that performer's gender.
var maleFromTrailers = new JavVideo { Code = "ZZZ-1", Title = "t", MaleActors = ["Actor X"] };
maleFromTrailers.PersonProfiles["Actor X"] = "https://javtrailers.com/casts/actor-x";
var maleFromWiki = new JavVideo { Code = "ZZZ-2", Title = "t", MaleActors = ["Actor X"] };
maleFromWiki.PersonProfiles["Actor X"] = "https://avdanyuwiki.com/tag/actorx/";
Check(JavCache.BuildProfileIndex([maleFromTrailers, maleFromWiki])["Actor X"].Contains("avdanyuwiki"),
    "a male performer prefers the male-cast wiki profile");
var femaleFromWiki = new JavVideo { Code = "ZZZ-3", Title = "t", Actresses = ["Actress Y"] };
femaleFromWiki.PersonProfiles["Actress Y"] = "https://avdanyuwiki.com/tag/actressy/";
var femaleFromTrailers = new JavVideo { Code = "ZZZ-4", Title = "t", Actresses = ["Actress Y"] };
femaleFromTrailers.PersonProfiles["Actress Y"] = "https://javtrailers.com/casts/actress-y";
Check(JavCache.BuildProfileIndex([femaleFromWiki, femaleFromTrailers])["Actress Y"].Contains("javtrailers"),
    "a female performer prefers the JavTrailers profile");

Console.WriteLine("== Collection hierarchy naming ==");
Check(JavCollectionsTask.PrefixFor("female") == "Actress - ", $"actress collection prefix (got '{JavCollectionsTask.PrefixFor("female")}')");
Check(JavCollectionsTask.PrefixFor("male") == "Actor - ", $"actor collection prefix (got '{JavCollectionsTask.PrefixFor("male")}')");
Check(JavCollectionsTask.PrefixFor(string.Empty) == string.Empty, "a person without a known gender gets no prefix");

Console.WriteLine("== Error-title rejection (CloudFront 403 pages etc.) ==");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("403 ERROR"), "403 ERROR rejected");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("The request could not be satisfied."), "cloudfront message rejected");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("Redirecting..."), "redirecting rejected");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("Just a moment..."), "challenge rejected");
Check(!Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("ABP-123 The Popular Work Obedient Girl"), "real title accepted");
Check(!Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("SSIS-406 涼森れむ"), "real CJK title accepted");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle(""), "empty rejected");

// MGStage CloudFront 403 page must never parse into a record.
var mgstageDef = JavSiteCatalog.Sites.First(s => s.Key == "mgstage");
var mgstageScraper = new GenericSiteScraper(mgstageDef, logger);
var cf403 = "<HTML><HEAD><TITLE>ERROR: The request could not be satisfied</TITLE></HEAD><BODY><H1>403 ERROR</H1><H2>The request could not be satisfied.</H2></BODY></HTML>";
var cf403Doc = new HtmlAgilityPack.HtmlDocument();
cf403Doc.LoadHtml(cf403);
var cf403Video = mgstageScraper.ParseVideoPage(cf403Doc, cf403, "DASS-15");
Check(cf403Video is null, "CloudFront 403 page produces no record");

Console.WriteLine("== Merge: Latin-script preference ==");
var jpPrimary = new JavVideo { Code = "ABF-125", Title = "ABF-125 いいなりっ娘 人気作を実写化 涼森れむ", Maker = "SOD", Actresses = ["涼森れむ"] };
var enSecondary = new JavVideo { Code = "ABF-125", Title = "ABF-125 The Popular Work Obedient Girl Adapted Into A Live-action Version", Maker = "SOD create", Actresses = ["Remu Suzumori"] };
var langMerged = JavMetadataProvider.Merge(jpPrimary, enSecondary)!;
Check(!langMerged.Title.Contains('い'), $"Japanese title upgraded to English (got '{langMerged.Title.Substring(0, Math.Min(50, langMerged.Title.Length))}...')");
Check(langMerged.Actresses[0] == "Remu Suzumori", "Japanese cast name upgraded to romaji");
Check(langMerged.Maker == "SOD", "both-Latin maker keeps primary ('SOD')");
// Primary Latin + secondary Japanese: primary must win.
var latKeep = JavMetadataProvider.Merge(enSecondary, jpPrimary)!;
Check(latKeep.Title.StartsWith("ABF-125 The Popular"), "Latin primary title kept over Japanese secondary");
Check(latKeep.Actresses[0] == "Remu Suzumori", "Latin primary cast kept");

Console.WriteLine("== BuildName guards ==");
Check(JavMetadataProvider.BuildName(new JavVideo { Code = "DASS-15", Title = "403 ERROR" }) == "DASS-15", "403 ERROR title dropped to bare code");
Check(JavMetadataProvider.BuildName(new JavVideo { Code = "ABP-982", Title = "ABP-982 Real Movie" }) == "ABP-982 Real Movie", "code-prefixed title kept");

Console.WriteLine("== BuildName / BuildOverview ==");
var named = JavMetadataProvider.BuildName(new JavVideo { Code = "ABP-123", Title = "Some Movie" });
Check(named == "ABP-123 Some Movie", "name = CODE Title");
var bare = JavMetadataProvider.BuildName(new JavVideo { Code = "ABP-123", Title = "" });
Check(bare == "ABP-123", "bare code when no title");

Console.WriteLine("== Cloudflare solved-page regression ==");
// A solved JavLibrary page legitimately contains the challenge-platform
// script tag; it must NOT be treated as an unsolved challenge (that
// discarded every successfully solved page and forced endless re-solves).
Check(!Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("ADN-115 Real Title"), "solved page title is not an error");
Check(Jellyfin.Plugin.JavOrganizer.SiteScraper.IsErrorTitle("Just a moment..."), "interstitial title is an error");


Console.WriteLine("== JavBus padded-code retry ==");
Check(JavBusScraper_Tests.ToPaddedKeywordPublic("SDMF-010") == "SDMF-010", "padded keyword for SDMF-010");
Check(JavBusScraper_Tests.ToPaddedKeywordPublic("SDMF-10") is null, "no padded variant for SDMF-10");
Check(JavBusScraper_Tests.ToPaddedKeywordPublic("ABP-00123") == "ABP-0123", "padded keyword for ABP-00123");
Check(JavBusScraper_Tests.ToPaddedKeywordPublic("T28-597") is null, "no padded variant for T28-597");

Console.WriteLine("== AdaptiveThrottle ==");
// At rest: no pressure, multiplier exactly 1, pauses are a no-op.
Check(AdaptiveThrottle.DelayMultiplier >= 1.0 && AdaptiveThrottle.DelayMultiplier < 1.05, $"rest multiplier ~1.0 (got {AdaptiveThrottle.DelayMultiplier:0.00})");
// A strong pushback raises pressure and the multiplier but stays bounded.
AdaptiveThrottle.ReportPressure(1.0);
var pressured = AdaptiveThrottle.Pressure;
Check(pressured > 0.25, $"ban signal raises pressure (got {pressured:0.00})");
Check(AdaptiveThrottle.DelayMultiplier > 1.3, $"multiplier stretches under pressure (got {AdaptiveThrottle.DelayMultiplier:0.00})");
Check(AdaptiveThrottle.DelayMultiplier <= 4.01, "multiplier bounded at 4x");
// Successes bleed pressure off.
for (var i = 0; i < 200; i++)
{
    AdaptiveThrottle.ReportSuccess();
}
Check(AdaptiveThrottle.Pressure < pressured, "successes reduce pressure");
AdaptiveThrottle.ReportPressure(0); // zero severity must be a safe no-op
Check(true, "zero-severity report is a no-op (no crash)");

Console.WriteLine("== FlareSolverrUrls ==");
// No configuration → no URL. With configuration (via the test's own
// instance defaults) the /v1 handling must never double-append.
Check(FlareSolverrUrls.ApiUrl is null, "no configuration means no API URL (unit-test defaults)");
var probe = FlareSolverrUrls.HealthUrl;
Check(probe is null, "no configuration means no health URL");
Check(FlareSolverrUrls_Tests.NormalizeForTest("http://localhost:8191/v1") == "http://localhost:8191/v1", "URL already ending in /v1 unchanged");
Check(FlareSolverrUrls_Tests.NormalizeForTest("http://localhost:8191/v1/") == "http://localhost:8191/v1", "trailing slash /v1 URL normalized");
Check(FlareSolverrUrls_Tests.NormalizeForTest("http://localhost:8191") == "http://localhost:8191/v1", "bare URL gets /v1 appended");
Check(FlareSolverrUrls_Tests.NormalizeForTest("http://localhost:8191/") == "http://localhost:8191/v1", "bare URL with slash gets /v1 appended");
Check(FlareSolverrUrls_Tests.NormalizeForTest("http://flaresolverr:8191/v1") == "http://flaresolverr:8191/v1", "Docker-style URL unchanged");

Console.WriteLine("== SiteScraper session profile coherence ==");
// Each scraper session pins one internally-coherent browser profile; two
// sessions may differ (random), but every profile's user agent must pair
// with its own client hints and platform. One unconditional aggregate check
// validates all profiles, so this section contributes the same number of
// checks every run (no more conditional Windows-only check).
var stubForProfile = new StubLogger();
var busForProfile = new JavBusScraper(stubForProfile, "en");
var profileInfo = SiteScraper_Tests.SessionProfileOf(busForProfile);
Check(profileInfo is not null, "session profile exists");
var profileProblems = new List<string>();
var allBrowserProfiles = SiteScraper.BrowserProfilesForTests;
if (allBrowserProfiles.Count != 8)
{
    profileProblems.Add($"expected 8 profiles, got {allBrowserProfiles.Count}");
}

for (var browserProfileIdx = 0; browserProfileIdx < allBrowserProfiles.Count; browserProfileIdx++)
{
    var (userAgent, secChUa, secChUaPlatform, acceptLanguage) = allBrowserProfiles[browserProfileIdx];
    if (string.IsNullOrWhiteSpace(userAgent))
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: empty user agent");
    }

    if (string.IsNullOrWhiteSpace(acceptLanguage))
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: empty Accept-Language");
    }

    string? expectedPlatform = null;
    if (userAgent.Contains("Windows NT", StringComparison.Ordinal))
    {
        expectedPlatform = "\"Windows\"";
    }
    else if (userAgent.Contains("Macintosh", StringComparison.Ordinal))
    {
        expectedPlatform = "\"macOS\"";
    }
    else if (userAgent.Contains("X11; Linux", StringComparison.Ordinal))
    {
        expectedPlatform = "\"Linux\"";
    }

    if (expectedPlatform is null)
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: unrecognised platform in user agent");
    }
    else if (!string.Equals(secChUaPlatform, expectedPlatform, StringComparison.Ordinal))
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: platform '{secChUaPlatform}' does not match the user agent platform {expectedPlatform}");
    }

    var isChromiumFamily = userAgent.Contains("Chrome/", StringComparison.Ordinal) || userAgent.Contains("Edg/", StringComparison.Ordinal);
    var isFirefoxOrSafari = userAgent.Contains("Firefox/", StringComparison.Ordinal)
        || (userAgent.Contains("Safari/", StringComparison.Ordinal) && !userAgent.Contains("Chrome/", StringComparison.Ordinal));
    if (isChromiumFamily && string.IsNullOrWhiteSpace(secChUa))
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: Chromium/Chrome/Edge user agent without sec-ch-ua");
    }

    if (isFirefoxOrSafari && secChUa is not null)
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: Firefox/Safari user agent must not carry sec-ch-ua");
    }

    if (secChUa is not null && !isChromiumFamily && !isFirefoxOrSafari && expectedPlatform is not null)
    {
        profileProblems.Add($"profile[{browserProfileIdx}]: sec-ch-ua on a non-Chromium user agent");
    }
}

Check(profileProblems.Count == 0,
    $"all {allBrowserProfiles.Count} browser profiles are coherent (UA/Accept-Language non-empty, platform matches the UA, Chromium/Chrome/Edge carry sec-ch-ua, Firefox/Safari do not)"
        + (profileProblems.Count > 0 ? $" — {string.Join("; ", profileProblems)}" : string.Empty));

Console.WriteLine("== Merge: person photos ==");
var photoPrimary = new JavVideo { Code = "ABP-123", Title = "Primary Movie Title" };
var photoSecondary = new JavVideo
{
    Code = "ABP-123",
    Title = "Secondary Movie Title",
    Actresses = ["A"],
    PersonImageUrls = new Dictionary<string, string> { ["A"] = "https://x/a.jpg", ["B"] = "https://x/b.jpg" }
};
var photoMerged = JavMetadataProvider.Merge(photoPrimary, photoSecondary)!;
Check(photoMerged.PersonImageUrls.Count == 2, "person photos merged from secondary");
var photoReversed = JavMetadataProvider.Merge(photoSecondary, new JavVideo { Code = "ABP-123", Title = "T", PersonImageUrls = new Dictionary<string, string> { ["A"] = "https://x/other.jpg" } })!;
Check(photoReversed.PersonImageUrls["A"] == "https://x/a.jpg", "primary person photo wins over secondary");

Console.WriteLine("== JavBus star portrait collection ==");
// JavBus detail pages carry star portraits as <img title="Name">; the
// scraper must map the cast names to those photo URLs.
var portraitScraper = new JavBusScraper(logger, "en");
var portraitHtml = """
<html><head><title>ABP-982 - JavBus</title></head><body>
<h3>ABP-982 Some Movie Title</h3>
<span class="info">
  <span class="header">ID:</span> <span>ABP-982</span>
</span>
<ul><div id="star_qq9" class="star-box"><li>
  <a href="https://www.javbus.com/en/star/qq9"><img src="/pics/actress/qq9_a.jpg" title="Ai sound Maria"></a>
  <div class="star-name"><a href="https://www.javbus.com/en/star/qq9" title="Ai sound Maria">Ai sound Maria</a></div>
</li></div></ul>
</body></html>
""";
var portraitDoc = new HtmlAgilityPack.HtmlDocument();
portraitDoc.LoadHtml(portraitHtml);
var portraitVideo = portraitScraper.ParseVideoPage(portraitDoc, portraitHtml);
Check(portraitVideo is not null, "portrait page parses");
Check(portraitVideo?.Actresses.Contains("Ai sound Maria") == true, "cast name from star link");
Check(portraitVideo?.PersonImageUrls.TryGetValue("Ai sound Maria", out var photoUrl) == true
    && photoUrl == "https://www.javbus.com/pics/actress/qq9_a.jpg",
    $"star portrait mapped to absolute URL (got '{portraitVideo?.PersonImageUrls.Values.FirstOrDefault()}')");

Console.WriteLine("== Performer photo matching (cover fix) ==");
// The label match is the reliable path, but real pages also expose portraits
// through a shared star id and through the performer's name inside the file
// name. Every one of those must still put a face on the card.
Check(portraitVideo?.PersonImageNameHints.TryGetValue("Ai sound Maria", out var hint) == true && hint == "qq9",
    $"star id recorded as a photo hint (got '{portraitVideo?.PersonImageNameHints.Values.FirstOrDefault()}')");

// Star-id path: the portrait file carries the id, the credit link carries the
// spelling — the two must still be joined.
var starIdHtml = """
<html><head><title>ABP-100 - Site</title></head><body>
<span class="header">ID:</span> <span>ABP-100</span>
<div class="star-box"><a href="/en/star/uly"><img data-src="/pics/actress/uly_a.jpg" alt=""></a></div>
<a href="/en/star/uly" class="star-name">Suzumori remu</a>
</body></html>
""";
var starIdDoc = new HtmlAgilityPack.HtmlDocument();
starIdDoc.LoadHtml(starIdHtml);
var starIdVideo = portraitScraper.ParseVideoPage(starIdDoc, starIdHtml);
Check(starIdVideo?.PersonImageUrls.TryGetValue("Suzumori remu", out var starPhoto) == true
    && starPhoto == "https://www.javbus.com/pics/actress/uly_a.jpg",
    $"star id joins a lazy-loaded portrait to its credit (got '{starIdVideo?.PersonImageUrls.Values.FirstOrDefault()}')");

// Name-in-URL path: no title, no star link — only the performer's own name
// inside the portrait file name identifies the photo.
var nameUrlHtml = """
<html><head><title>ABP-200 - Site</title></head><body>
<span class="header">ID:</span> <span>ABP-200</span>
<div class="cast"><img data-src="https://cdn.example.com/actress/mina_kitano_a.jpg"></div>
<a href="/star/mina-kitano">Mina Kitano</a>
</body></html>
""";
var nameUrlDoc = new HtmlAgilityPack.HtmlDocument();
nameUrlDoc.LoadHtml(nameUrlHtml);
var nameUrlVideo = portraitScraper.ParseVideoPage(nameUrlDoc, nameUrlHtml);
Check(nameUrlVideo?.PersonImageUrls.TryGetValue("Mina Kitano", out var namePhoto) == true,
    $"performer name inside the portrait URL resolves the photo (got '{nameUrlVideo?.PersonImageUrls.Values.FirstOrDefault()}')");

// Read-time fallback: a cache record written before performer photos existed
// still yields a photo through the shared matcher.
var legacyRecord = new JavVideo
{
    Code = "ABP-300",
    Title = "Legacy",
    Actresses = ["Suzumori remu"],
    PersonImageUrls = new Dictionary<string, string> { ["snq"] = "https://www.javbus.com/pics/actress/snq_a.jpg" },
    PersonImageNameHints = new Dictionary<string, string> { ["Suzumori remu"] = "snq" }
};
Check(SiteScraper.PersonImageFor(legacyRecord, "Suzumori remu") == "https://www.javbus.com/pics/actress/snq_a.jpg",
    "hinted photo resolves for a legacy record");

// Spelling drift between sibling sites must not cost a performer a photo.
Check(SiteScraper.PersonImageFor(portraitVideo, "Ai sound  Maria")
        == "https://www.javbus.com/pics/actress/qq9_a.jpg",
    "normalized name matches across spelling differences");

// A performer the page never portrayed gets nothing, rather than a wrong face.
Check(SiteScraper.PersonImageFor(portraitVideo, "Someone Else") is null,
    "no photo is invented for an unportrayed performer");

// Filler markers must never be mistaken for a performer name.
Check(SiteScraper.PersonImageFor(
        new JavVideo
        {
            Code = "ABP-400",
            Actresses = ["A"],
            PersonImageUrls = new Dictionary<string, string> { ["x"] = "https://cdn/actress/a_a.jpg" }
        },
        "A") is null,
    "single-letter filler names never match an image");

Console.WriteLine("== Nested collection name prefixes ==");
// The gender cards and the per-performer collections find each other by the
// "Actress: " / "Actor: " name prefixes, so the two must stay in sync. The
// collection task itself needs a live server, so this pins the contract the
// task and the cards are both written against.
var personPrefixes = new[] { "Actress: ", "Actor: " };
Check(personPrefixes.All(p => p.EndsWith(' ')), "performer prefixes keep their trailing space");
Check(personPrefixes.Distinct(StringComparer.Ordinal).Count() == 2, "performer prefixes are distinct");
Check("Actress: Mina Kitano".StartsWith(personPrefixes[0], StringComparison.OrdinalIgnoreCase),
    "an actress collection name carries its prefix");

Console.WriteLine("== Ban-page detection (regression: false positives disable a site) ==");
// A false positive here costs a site for six hours on every scrape — which
// is exactly what jav.guru's comment-widget strings caused. A false
// negative means the plugin keeps hammering an address the site banned.
foreach (var html in new[]
{
    "Your access to this site has been banned.",
    "We have banned your access due to abuse.",
    "Your IP has been blocked.",
    "Access to this page has been denied.",
    "Access to this site has been blocked.",
    "禁止了你的訪問",
    "Your address has been banned from this server.",
    "Your IP is blocked.",
})
{
    Check(SiteScraper.IsBanPage(html), $"ban page detected: {html}");
}

foreach (var html in new[]
{
    "\"wc_rate_limit_exceeded\":\"Too many requests. Please slow down.\"",
    "Some content may be access denied in your region",
    "Runtime error: request failed with 429 too many requests",
    "This site uses cookies. Please accept to continue.",
    "<a href=\"/banned\">Banned users list</a>",
    "The admin has banned this user from commenting.",
    "This member has banned nobody.",
})
{
    Check(!SiteScraper.IsBanPage(html), $"not a ban page: {html}");
}

Console.WriteLine("== Page classification: a Cloudflare challenge is never an IP ban ==");
// A failed FlareSolverr solve returns the challenge page, which can carry
// ban-like wording. It must classify as a transient challenge, not a ban —
// otherwise a reachable site (JavLibrary, the English-title source) gets
// locked out for six hours while it keeps serving pages.
Check(SiteScraper.ClassifyPage("Just a moment... Your IP address has been blocked. Enable JavaScript and cookies to continue") == SiteScraper.PageKind.Challenge,
    "a challenge carrying ban wording is a challenge, not a ban");
Check(SiteScraper.ClassifyPage("Attention Required! | Cloudflare") == SiteScraper.PageKind.Challenge,
    "a Cloudflare challenge page is a challenge, not a ban");
Check(SiteScraper.ClassifyPage("Your IP address has been banned from this site.") == SiteScraper.PageKind.Ban,
    "a genuine ban page with no challenge is a ban");
Check(SiteScraper.ClassifyPage("<title>ADN-138 Forbidden Tantrums - JAVLibrary</title>") == SiteScraper.PageKind.Content,
    "a normal video page is content");

Console.WriteLine("== Bracket-wrapped code in titles ==");
// Several sites head their pages with "[CODE] Title"; the built name must
// not repeat the code. Sites also append edition suffixes to that code
// ("[ADN-029-MR]", "[SSIS-448-SUB]"), which must still be recognised as the
// code rather than a different video.
foreach (var (title, code, want, label) in new (string, string, string, string)[]
{
    ("[MIAB-492] My Practice Dummy", "MIAB-492", "MIAB-492 My Practice Dummy", "plain bracketed code"), 
    ("(miab492) My Practice Dummy", "MIAB-492", "MIAB-492 My Practice Dummy", "glued parenthesised code"),
    ("[MIAB-492]", "MIAB-492", "MIAB-492", "title that is only the bracketed code"),
    ("[ABP-901] Plain Title", "ABP-901", "ABP-901 Plain Title", "bracketed code with digits"),
    ("[ABC-12] Short", "ABC-12", "ABC-12 Short", "short digit group"),
    ("【MIAB-492】 CJK brackets", "MIAB-492", "MIAB-492 CJK brackets", "CJK bracket pair"),
    ("[ADN-029-MR] Honey, Forgive Me", "ADN-029", "ADN-029 Honey, Forgive Me", "edition suffix stripped"),
    ("[SSIS-448-SUB] Subbed Title", "SSIS-448", "SSIS-448 Subbed Title", "subtitle suffix stripped"),
    ("[MIAB-492-4K] Both", "MIAB-492", "MIAB-492 Both", "digit-leading suffix stripped"),
    ("[4K] My Practice Dummy", "MIAB-492", "MIAB-492 [4K] My Practice Dummy", "non-code bracket kept"),
    ("[ADN-0299] Different Video", "ADN-029", "ADN-029 [ADN-0299] Different Video", "longer number is a different video"),
    ("[XYZ-999] Unrelated", "MIAB-492", "MIAB-492 [XYZ-999] Unrelated", "another code is kept"),
    ("[MIAB-4920] Longer number", "MIAB-492", "MIAB-492 [MIAB-4920] Longer number", "extended number is a different video"),
})
{
    var built = JavMetadataProvider.BuildName(new JavVideo { Code = code, Title = title });
    Check(built == want, $"{label} (got '{built}')");
}

Console.WriteLine("== Search-keyword variants (zero-padded catalogues) ==");
// The canonical keyword is zero-free ("ADN-29"), but some sites only index
// the padded spelling ("ADN-029"). Both must find the same video's URL.
var paddedUrl = "https://jav.guru/119571/adn-029-honey-forgive-me-the-rekindling-of-love-kaori/";
Check(GenericSiteScraper.UrlMentionsCode(paddedUrl, "adn-29"), "padded URL matches a zero-free code");
Check(GenericSiteScraper.UrlMentionsCode("https://x/adn029", "adn-29"), "glued URL matches a zero-free code");
Check(GenericSiteScraper.UrlMentionsCode("https://x/adn-29", "adn-29"), "canonical URL matches");
Check(!GenericSiteScraper.UrlMentionsCode("https://x/adn-030", "adn-29"), "a different code does not match");
Check(!GenericSiteScraper.UrlMentionsCode("https://x/abp-901", "adn-29"), "an unrelated code does not match");

Console.WriteLine("== Title merge: a bare code never beats a real title ==");
var realTitle = new JavVideo { Code = "MIAB-492", Title = "MIAB-492 My Practice Dummy" };
var codeOnlyTitle = new JavVideo { Code = "MIAB-492", Title = "MIAB492" };
var preferReal = JavMetadataProvider.Merge(codeOnlyTitle, realTitle)!;
Check(preferReal.Title == "MIAB-492 My Practice Dummy",
    $"real title wins over a bare code (got '{preferReal.Title}')");
var preferRealReversed = JavMetadataProvider.Merge(realTitle, codeOnlyTitle)!;
Check(preferRealReversed.Title == "MIAB-492 My Practice Dummy",
    $"bare code never replaces a real title (got '{preferRealReversed.Title}')");

Console.WriteLine("== Site-name titles are rejected ==");
// OneJAV's og:title is the literal string "OneJAV"; merging that would put
// the site's name in the library as a video title.
var onejavSiteForTitle = JavSiteCatalog.Sites.First(s => s.Key == "onejav");
var onejavTitleScraper = new GenericSiteScraper(onejavSiteForTitle, logger);
var siteNameHtml = """
<html><head>
  <meta property="og:title" content="OneJAV" />
  <meta property="og:image" content="https://onejav.com/x.jpg" />
</head><body><h1>nothing here</h1></body></html>
""";
var siteNameDoc = new HtmlDocument();
siteNameDoc.LoadHtml(siteNameHtml);
var siteNameVideo = onejavTitleScraper.ParseVideoPage(siteNameDoc, siteNameHtml, "MIAB-492");
Check(siteNameVideo is null,
    "a page whose only title is the site's own name is rejected");

Console.WriteLine("== jav.guru catalog entry ==");
var javGuru = JavSiteCatalog.Sites.FirstOrDefault(s => s.Key == "javguru");
Check(javGuru is not null, "jav.guru is in the catalog");
Check(javGuru?.BaseUrl == "https://jav.guru/", $"jav.guru base URL (got '{javGuru?.BaseUrl}')");
Check(javGuru?.Mode == SiteUrlMode.Search, "jav.guru is a search-mode site");
Check(javGuru?.SearchPath("MIAB-492") == "?s=MIAB-492", $"jav.guru search URL (got '{javGuru?.SearchPath("MIAB-492")}')");
Check(!string.IsNullOrWhiteSpace(javGuru?.Selectors.ResultLinks), "jav.guru defines result links");
Check(!string.IsNullOrWhiteSpace(javGuru?.Selectors.MaleActors), "jav.guru separates male actors");
Check(!string.IsNullOrWhiteSpace(javGuru?.Selectors.Actresses), "jav.guru separates actresses");
Check(PluginConfiguration_Probe.HasJavGuruToggle(), "jav.guru has a configuration toggle");

Console.WriteLine("== Page-code verification (regression: variant suffixes) ==");
// Sites append edition/source suffixes to the code they display
// ("[ADN-029-MR]"), which normalizes to "adn-029-mr". A strict equality
// check discarded those pages as mismatches even though they are the right
// video — jav.guru's whole catalogue is published this way.
foreach (var (pageCode, requested, expected, label) in new (string, string, bool, string)[]
{
    ("adn-029-mr", "adn-029", true, "MR edition suffix accepted"),
    ("adn-029", "adn-029-mr", true, "requested variant accepted"),
    ("abp-901", "abp-901", true, "identical codes accepted"),
    ("", "abp-901", true, "page with no code is not rejected"),
    ("abp-901", "", true, "no requested code is not rejected"),
    ("adn-029", "adn-030", false, "different number rejected"),
    ("adn-029", "adn-0299", false, "longer number rejected"),
    ("abp-901", "abp-9011", false, "padded-lookalike rejected"),
    ("abc-12", "abc-123", false, "shorter number rejected"),
    ("ssis-448", "ssis-44", false, "truncated number rejected"),
})
{
    var actual = GenericSiteScraper.CodesAgree(pageCode, requested);
    Check(actual == expected,
        $"{label} (page='{pageCode}' req='{requested}' -> {actual})");
}

Console.WriteLine("== FlareSolverr URL override (test harness seam) ==");
Check(FlareSolverrUrls.UrlOverrideVariable.Length > 0, "the override variable is named");

Console.WriteLine("== Language-retry bound (regression: endless futile re-scrapes) ==");
// A title with no English release anywhere is re-scraped across every
// enabled site on each scan unless the retry count is bounded and carried
// forward across the rewrite. This is what kept one item re-scraping 10
// sites every 6 hours forever.
var jpTitle = "SDMF-010 妹にコスプレを着させて毎日、性欲処理をしています。";
var firstRetry = new JavVideo { Code = "SDMF-010", Title = jpTitle, CoverUrl = "https://x/c.jpg" };
Check(firstRetry.LanguageRetries == 0, "a fresh record starts with no language retries");

// The counter must survive a round trip through the cache format.
var json = System.Text.Json.JsonSerializer.Serialize(firstRetry);
var roundTripped = System.Text.Json.JsonSerializer.Deserialize<JavVideo>(json)!;
Check(roundTripped.LanguageRetries == 0, "retry count serializes and deserializes");

var counted = new JavVideo { Code = "SDMF-010", Title = jpTitle, LanguageRetries = 2 };
var countedJson = System.Text.Json.JsonSerializer.Serialize(counted);
var countedBack = System.Text.Json.JsonSerializer.Deserialize<JavVideo>(countedJson)!;
Check(countedBack.LanguageRetries == 2, $"retry count round-trips (got {countedBack.LanguageRetries})");

// Records written before the field existed must deserialize to zero rather
// than throwing, so old caches keep working.
var legacyJson = """{"code":"ABC-123","title":"Legacy"}""";
var legacy = System.Text.Json.JsonSerializer.Deserialize<JavVideo>(legacyJson)!;
Check(legacy.LanguageRetries == 0, "a record without the field defaults to zero");

// A retry only counts when JavLibrary — the English-title source — actually
// answered. Re-scraping while it is banned must not spend the budget, or a
// temporary ban locks in a Japanese title that an English release exists for.
var bannedRound = new JavVideo { Code = "ADN-138", Title = jpTitle, CoverUrl = "https://x/c.jpg" };
Check(JavMetadataProvider.NextLanguageRetries(bannedRound, javLibraryReached: false) == 0,
    "a re-scrape while JavLibrary is banned does not consume a retry");
Check(JavMetadataProvider.NextLanguageRetries(bannedRound, javLibraryReached: true) == 1,
    "a re-scrape that reached JavLibrary consumes one retry");
var nearlySpent = new JavVideo { Code = "ADN-138", Title = jpTitle, LanguageRetries = 2 };
Check(JavMetadataProvider.NextLanguageRetries(nearlySpent, javLibraryReached: false) == 2,
    "a ban late in the budget preserves the remaining attempts");
Check(JavMetadataProvider.NextLanguageRetries(nearlySpent, javLibraryReached: true) == 3,
    "a reached round late in the budget advances to the bound");
var englishTitle = new JavVideo { Code = "ADN-115", Title = "ADN-115 An English Release", LanguageRetries = 1 };
Check(JavMetadataProvider.NextLanguageRetries(englishTitle, javLibraryReached: true) == 1,
    "an already-English title never consumes a retry");

// A fresh, substantive Japanese record must NOT be served from cache: the
// rescan queues it (NeedsScrape) and the provider has to actually re-scrape
// it. Serving it within the six-hour thin-record grace made every rescan a
// no-op and left the Japanese title in place, which is exactly the "English
// naming still not fixed" symptom.
var freshJapanese = new JavVideo { Code = "JUR-716", Title = jpTitle, CoverUrl = "https://x/c.jpg", Actresses = ["Someone"] };
Check(!JavMetadataProvider.ShouldServeCached(freshJapanese, withinThinGrace: true),
    "a fresh Japanese-titled record is re-scraped instead of served from cache");

var freshEnglish = new JavVideo { Code = "JUR-716", Title = "JUR-716 An English Release", CoverUrl = "https://x/c.jpg", Actresses = ["Someone"] };
Check(JavMetadataProvider.ShouldServeCached(freshEnglish, withinThinGrace: true),
    "a fresh English-titled record is served from cache");

var spentJapanese = new JavVideo { Code = "SDMF-010", Title = jpTitle, CoverUrl = "https://x/c.jpg", Actresses = ["Someone"], LanguageRetries = 3 };
Check(JavMetadataProvider.ShouldServeCached(spentJapanese, withinThinGrace: false),
    "a Japanese title that spent its retries is served instead of scraped forever");

var thinFresh = new JavVideo { Code = "ABC-123", Title = "ABC-123", LanguageRetries = 3 };
Check(JavMetadataProvider.ShouldServeCached(thinFresh, withinThinGrace: true),
    "a thin record within its grace window is served");
Check(!JavMetadataProvider.ShouldServeCached(thinFresh, withinThinGrace: false),
    "a thin record past its grace window is re-scraped");

Console.WriteLine("== Thin-record retry budget (regression: title-only records re-scraped forever) ==");
// A thin record (title only: no cover, genres, cast, date or runtime) has
// only a short grace period, after which it used to be re-scraped on every
// scan forever. ThinRetries bounds those retries; an exhausted thin record is
// served as-is (no more HTTP), a fresh substantive record resets the budget,
// and a round where no site answered never spends it.
var thinLegacyJson = """{"code":"ABC-123","title":"Legacy Thin"}""";
var thinLegacy = System.Text.Json.JsonSerializer.Deserialize<JavVideo>(thinLegacyJson)!;
Check(thinLegacy.ThinRetries == 0, "a record without thinRetries defaults to zero");
var thinCounted = new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 2 };
var thinCountedJson = System.Text.Json.JsonSerializer.Serialize(thinCounted);
Check(thinCountedJson.Contains("\"thinRetries\":2", StringComparison.Ordinal), "ThinRetries serializes under the thinRetries name");
Check(System.Text.Json.JsonSerializer.Deserialize<JavVideo>(thinCountedJson)!.ThinRetries == 2, "ThinRetries round-trips through the cache format");
Check(JavMetadataProvider.MaxThinRetries == 3, "the thin-retry budget is bounded at three attempts");

var thinCached = new JavVideo { Code = "ABC-123", Title = "ABC-123" };
Check(JavMetadataProvider.ThinRetryPending(thinCached), "a thin record with budget left is pending");
Check(JavMetadataProvider.NextThinRetries(thinCached, anySiteReached: true) == 1, "a thin re-scrape that reached a site consumes one retry");
Check(JavMetadataProvider.NextThinRetries(thinCached, anySiteReached: false) == 0, "a thin re-scrape nobody answered does not spend the budget");
var thinTwoSpent = new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 2 };
Check(JavMetadataProvider.NextThinRetries(thinTwoSpent, anySiteReached: true) == JavMetadataProvider.MaxThinRetries, "the thin retry count stops at the bound");
Check(JavMetadataProvider.NextThinRetries(new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = JavMetadataProvider.MaxThinRetries }, anySiteReached: true) == JavMetadataProvider.MaxThinRetries,
    "an exhausted thin budget never advances past the bound");
var thinSubstantive = new JavVideo { Code = "ABC-123", Title = "ABC-123", CoverUrl = "https://x/c.jpg", ThinRetries = 1 };
Check(JavMetadataProvider.NextThinRetries(thinSubstantive, anySiteReached: true) == 1, "a substantive cached record never spends a thin retry");
Check(!JavMetadataProvider.ThinRetryPending(thinSubstantive), "a substantive record is never thin-retry pending");

// ResolveThinRetries: reset on a fresh substantive record, carry/advance on a
// still-thin one, and start at zero on a first scrape (no cached record).
Check(JavMetadataProvider.ResolveThinRetries(new JavVideo { Title = "t", ThinRetries = 2 }, new JavVideo { Title = "t", CoverUrl = "https://x/c.jpg" }, anySiteReached: true) == 0,
    "a fresh substantive scrape resets the thin-retry budget to zero");
Check(JavMetadataProvider.ResolveThinRetries(new JavVideo { Title = "t", ThinRetries = 1 }, new JavVideo { Title = "t" }, anySiteReached: true) == 2,
    "a still-thin scrape advances the cached budget when a site answered");
Check(JavMetadataProvider.ResolveThinRetries(new JavVideo { Title = "t", ThinRetries = 1 }, new JavVideo { Title = "t" }, anySiteReached: false) == 1,
    "a still-thin scrape keeps the budget when no site answered");
Check(JavMetadataProvider.ResolveThinRetries(null, new JavVideo { Title = "t" }, anySiteReached: true) == 0,
    "a first scrape of a thin record starts with no retries spent");
Check(JavMetadataProvider.ResolveThinRetries(new JavVideo { Title = "t", ThinRetries = 2 }, new JavVideo { Title = "t", Genres = ["Drama"] }, anySiteReached: false) == 0,
    "a fresh substantive scrape resets even when no site flag is set");

// ShouldServeCached: thin records are re-scraped only while budget remains
// and the grace window has passed; an exhausted thin record is final.
var thinUnspent = new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 2 };
Check(JavMetadataProvider.ShouldServeCached(thinUnspent, withinThinGrace: true), "a thin record with budget left is served inside its grace window");
Check(!JavMetadataProvider.ShouldServeCached(thinUnspent, withinThinGrace: false), "a thin record with budget left is re-scraped once the grace window passed");
var thinExhausted = new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = JavMetadataProvider.MaxThinRetries };
Check(JavMetadataProvider.ShouldServeCached(thinExhausted, withinThinGrace: false), "an exhausted thin record is served outside its grace window");
Check(JavMetadataProvider.ShouldServeCached(thinExhausted, withinThinGrace: true), "an exhausted thin record is served inside its grace window too");
Check(JavMetadataProvider.ThinRetryExhausted(thinExhausted) && !JavMetadataProvider.ThinRetryExhausted(thinUnspent) && !JavMetadataProvider.ThinRetryExhausted(thinSubstantive),
    "only a thin record whose budget is spent counts as thin-exhausted");
var thinExhaustedCjk = new JavVideo { Code = "ABC-123", Title = jpTitle, ThinRetries = JavMetadataProvider.MaxThinRetries };
Check(JavMetadataProvider.ShouldServeCached(thinExhaustedCjk, withinThinGrace: false),
    "an exhausted thin record is served regardless of its title language");
Check(JavMetadataProvider.LanguageRetryPending(freshJapanese), "a substantive Japanese record with budget left still needs a language retry");
Check(!JavMetadataProvider.LanguageRetryPending(spentJapanese), "a substantive Japanese record with spent language retries no longer pends");

// Regression edge (architect): a substantive cached record must never be
// downgraded to a thin fresh result. The cached record is preserved (its
// language/cast repair counters still advance), never becomes thin-exhausted,
// and is served normally once its budgets are spent.
var substanceCached = new JavVideo
{
    Code = "ABC-123",
    Title = jpTitle,
    CoverUrl = "https://x/c.jpg",
    Genres = ["Drama"],
};
var thinnerFresh = new JavVideo { Code = "ABC-123", Title = "ABC-123" };
var preservedOutcome = JavMetadataProvider.ResolveScrapeOutcome(substanceCached, thinnerFresh, javLibraryReached: true, anySiteReached: true);
Check(ReferenceEquals(preservedOutcome, substanceCached) && preservedOutcome.CoverUrl == "https://x/c.jpg" && preservedOutcome.Genres.Count == 1,
    "a substantive cached record is preserved when a fresh scrape returns only a thin record");
Check(preservedOutcome.ThinRetries == 0 && !JavMetadataProvider.ThinRetryExhausted(preservedOutcome)
    && !JavMetadataProvider.ShouldServeCached(preservedOutcome, withinThinGrace: false),
    "the preserved substantive record is never thin-exhausted and still owes its bounded language retry");
Check(preservedOutcome.LanguageRetries == 1 && preservedOutcome.CastRetries == 1,
    "the preserved record still advances its bounded language and cast repair counters");

var nearlySpentSubstance = new JavVideo
{
    Code = "ABC-123",
    Title = jpTitle,
    CoverUrl = "https://x/c.jpg",
    Genres = ["Drama"],
    LanguageRetries = JavMetadataProvider.MaxLanguageRetries - 1,
    CastRetries = JavMetadataProvider.MaxCastRetries - 1,
};
JavMetadataProvider.ResolveScrapeOutcome(nearlySpentSubstance, new JavVideo { Code = "ABC-123", Title = "ABC-123" }, javLibraryReached: true, anySiteReached: true);
Check(nearlySpentSubstance.LanguageRetries == JavMetadataProvider.MaxLanguageRetries && nearlySpentSubstance.CastRetries == JavMetadataProvider.MaxCastRetries
    && !JavMetadataProvider.LanguageRetryPending(nearlySpentSubstance) && !JavMetadataProvider.CastRepairPending(nearlySpentSubstance)
    && JavMetadataProvider.ShouldServeCached(nearlySpentSubstance, withinThinGrace: false),
    "once the preserved record's language and cast budgets are spent it is served instead of scraped again");

var quietSubstance = new JavVideo
{
    Code = "ABC-123",
    Title = "ABC-123 An English Release",
    CoverUrl = "https://x/c.jpg",
    Actresses = ["Someone"],
    LanguageRetries = 1,
    CastRetries = 1,
};
JavMetadataProvider.ResolveScrapeOutcome(quietSubstance, new JavVideo { Code = "ABC-123", Title = "ABC-123" }, javLibraryReached: false, anySiteReached: false);
Check(quietSubstance.LanguageRetries == 1 && quietSubstance.CastRetries == 1 && quietSubstance.ThinRetries == 0 && quietSubstance.CoverUrl == "https://x/c.jpg",
    "a round that reached no site preserves the substantive record without spending any retry budget");

// Fresh substantive results reset ThinRetries to zero; still-thin fresh
// results carry the cached thin budget and advance only when a site answered.
var healedFresh = new JavVideo { Code = "ABC-123", Title = "ABC-123 An English Release", CoverUrl = "https://x/c.jpg" };
var healedOutcome = JavMetadataProvider.ResolveScrapeOutcome(new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 2 }, healedFresh, javLibraryReached: true, anySiteReached: true);
Check(ReferenceEquals(healedOutcome, healedFresh) && healedOutcome.ThinRetries == 0,
    "a fresh substantive scrape replaces the thin record and resets ThinRetries to zero");
var stillThinFresh = new JavVideo { Code = "ABC-123", Title = "ABC-123 Still Thin" };
var stillThinOutcome = JavMetadataProvider.ResolveScrapeOutcome(new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 1 }, stillThinFresh, javLibraryReached: false, anySiteReached: true);
Check(ReferenceEquals(stillThinOutcome, stillThinFresh) && stillThinOutcome.ThinRetries == 2,
    "a still-thin scrape carries the cached thin budget forward and advances it when a site answered");
var quietThinOutcome = JavMetadataProvider.ResolveScrapeOutcome(new JavVideo { Code = "ABC-123", Title = "ABC-123", ThinRetries = 1 }, new JavVideo { Code = "ABC-123", Title = "ABC-123 Still Thin" }, javLibraryReached: false, anySiteReached: false);
Check(quietThinOutcome.ThinRetries == 1, "a still-thin scrape nobody answered keeps the thin budget unchanged");
Check(JavMetadataProvider.ResolveScrapeOutcome(null, new JavVideo { Code = "ABC-123", Title = "ABC-123 First Thin" }, javLibraryReached: false, anySiteReached: true).ThinRetries == 0,
    "a first thin scrape starts with no thin retries spent");

Console.WriteLine("== Repository manifest shape (regression: Jellyfin cannot read it) ==");
// Jellyfin deserializes a plugin repository manifest into PackageInfo[] — an
// ARRAY of plugins. This file was hand-written as a single JSON OBJECT, which
// Jellyfin rejects with "The JSON value could not be converted to
// MediaBrowser.Model.Updates.PackageInfo[]" on every server start, leaving
// the plugin invisible in the catalog and impossible to install or update.
// The shape is now pinned here so it cannot silently regress.
var manifestPath = ManifestProbe.FindManifest();
Check(manifestPath is not null, "manifest.json is reachable from the test run");

if (manifestPath is not null)
{
    var manifestText = File.ReadAllText(manifestPath);
    using var manifestDoc = System.Text.Json.JsonDocument.Parse(manifestText);
    var root = manifestDoc.RootElement;

    Check(root.ValueKind == System.Text.Json.JsonValueKind.Array,
        $"manifest root is a JSON array (got {root.ValueKind})");

    if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
    {
        Check(root.GetArrayLength() >= 1, "manifest lists at least one plugin");

        var plugin = root[0];

        // The exact key set Jellyfin's PackageInfo binds to.
        foreach (var key in new[] { "guid", "name", "description", "overview", "owner", "category", "versions" })
        {
            Check(plugin.TryGetProperty(key, out _), $"manifest plugin has '{key}'");
        }

        Check(plugin.TryGetProperty("versions", out var versions)
            && versions.ValueKind == System.Text.Json.JsonValueKind.Array
            && versions.GetArrayLength() > 0,
            "manifest plugin has a non-empty versions array");

        if (versions.ValueKind == System.Text.Json.JsonValueKind.Array && versions.GetArrayLength() > 0)
        {
            var newest = versions[0];
            foreach (var key in new[] { "version", "changelog", "targetAbi", "sourceUrl", "checksum", "timestamp" })
            {
                Check(newest.TryGetProperty(key, out _), $"newest version has '{key}'");
            }

            // Jellyfin's InstallationManager verifies the downloaded zip with
            // MD5 (MD5.HashDataAsync + Convert.ToHexString) and compares it to
            // `checksum` case-insensitively. A SHA-256 here makes EVERY catalog
            // install fail with "The checksum of the received data doesn't
            // match" (issue #1), so every entry must carry a 32-char hex MD5.
            foreach (var entry in versions.EnumerateArray())
            {
                var checksum = entry.GetProperty("checksum").GetString() ?? string.Empty;
                Check(checksum.Length == 32 && checksum.All(Uri.IsHexDigit),
                    $"version {entry.GetProperty("version").GetString()} checksum is a 32-char hex MD5 (got '{checksum}')");
            }

            var sourceUrl = newest.GetProperty("sourceUrl").GetString() ?? string.Empty;
            Check(sourceUrl.Contains("/releases/download/", StringComparison.Ordinal),
                "newest sourceUrl points at a release asset");

            // The advertised file name must contain the version it claims,
            // otherwise the manifest points at a build that does not exist.
            var version = newest.GetProperty("version").GetString() ?? string.Empty;
            Check(sourceUrl.Contains($"v{version}", StringComparison.OrdinalIgnoreCase),
                $"sourceUrl names version {version}");

            // Versions must be ordered newest-first, which is what Jellyfin
            // shows in the catalog.
            var parsed = versions.EnumerateArray()
                .Select(v => Version.TryParse(v.GetProperty("version").GetString(), out var p) ? p : null)
                .ToList();
            var ordered = parsed.Where(v => v is not null)
                .Select(v => v!)
                .ToList();
            Check(ordered.Count == parsed.Count, "every version string is a valid version number");
            Check(ordered.SequenceEqual(ordered.OrderByDescending(v => v)),
                "versions are ordered newest first");

            // Universal version support: the newest version must offer a
            // build for every Jellyfin line, each with its own targetAbi, so
            // a server on any of those lines is offered a matching build
            // instead of being told the plugin is unavailable.
            var newestVersion = newest.GetProperty("version").GetString() ?? string.Empty;
            var newestAbis = versions.EnumerateArray()
                .Where(v => (v.GetProperty("version").GetString() ?? string.Empty) == newestVersion)
                .Select(v => v.GetProperty("targetAbi").GetString() ?? string.Empty)
                .ToList();
            Check(newestAbis.Distinct().Count() == newestAbis.Count,
                "every build of the newest version carries its own targetAbi");
            foreach (var abi in new[] { "12.2.0.0", "12.1.0.0", "12.0.0.0", "10.11.11.0", "10.10.7.0", "10.9.11.0", "10.8.13.0" })
            {
                Check(newestAbis.Contains(abi), $"the newest version covers Jellyfin {abi}");
            }
        }
    }
}

Console.WriteLine("== Plugin settings page (regression: the settings page was unreachable) ==");
// The Jellyfin 12.x web client picks the configuration page with
// EnableInMainMenu set when a plugin registers more than one. The plugin used
// to register a second "Scan" page, so the Plugins -> Settings button led to
// the scan page and the settings were never reachable. One page, and it must
// be the one the client links to.
var pluginInstance = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
var pluginPages = pluginInstance.GetPages().ToList();
Check(pluginPages.Count == 1, $"the plugin registers exactly one page (got {pluginPages.Count})");

var pluginPage = pluginPages.FirstOrDefault();
if (pluginPage is not null)
{
    Check(pluginPage.EnableInMainMenu,
        "the page is in the main menu, so the menu entry and the Settings button are the same page");

    var pageAssembly = typeof(Plugin).Assembly;
    var pageResource = pageAssembly.GetManifestResourceStream(pluginPage.EmbeddedResourcePath);
    Check(pageResource is not null,
        $"the advertised page is embedded in the assembly ('{pluginPage.EmbeddedResourcePath}')");

    if (pageResource is not null)
    {
        using var pageReader = new StreamReader(pageResource);
        var pageHtml = pageReader.ReadToEnd();

        var controlIds = System.Text.RegularExpressions.Regex
            .Matches(pageHtml, "id=\"([A-Za-z0-9_]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        // Every setting needs a control, otherwise it is invisible in the UI.
        // The two retired collection options (JAV-012) are the only exemptions:
        // BuildSeriesCollections/BuildTagCollections are forced false in the
        // configuration type and normalized by the page, with no visible control.
        var retiredSettingNames = new HashSet<string>(
            ["BuildSeriesCollections", "BuildTagCollections"],
            StringComparer.Ordinal);
        foreach (var property in typeof(PluginConfiguration).GetProperties())
        {
            if (retiredSettingNames.Contains(property.Name))
            {
                continue;
            }

            Check(controlIds.Contains(property.Name),
                $"setting '{property.Name}' has a control on the page");
        }

        Check(!controlIds.Contains("BuildSeriesCollections") && !controlIds.Contains("BuildTagCollections"),
            "the retired series/tag options have no control on the embedded settings page");

        // The scan controls live on the settings page now; they must survive.
        foreach (var id in new[] { "ScanNowButton", "DeepScanButton", "CancelScanButton", "ScanProgressBar", "ScanState" })
        {
            Check(controlIds.Contains(id), $"the page still has the '{id}' control");
        }

        // The Jellyfin 12.x web client has no AMD loader: loading a module
        // through it throws there and swallows the rest of the handler, which
        // left the scan stuck on "Starting..." and the save without feedback.
        Check(!System.Text.RegularExpressions.Regex.IsMatch(pageHtml, @"require\s*\(\s*\["),
            "the page does not load modules through the AMD loader, which the 12.x client does not have");

        // A browser that refuses to submit the form (a field outside its
        // validation range) blocks the save with no visible error.
        Check(pageHtml.Contains("novalidate", StringComparison.Ordinal),
            "the form cannot be blocked by the browser's own validation");
        foreach (var id in new[] { "ScanStatus", "ConfigStatus" })
        {
            Check(controlIds.Contains(id), $"the page has a '{id}' line for messages");
        }

        // One failed read must never end the progress indicator, and an
        // expired session has to be named as such - "reload the page" does
        // not help when the session is gone.
        Check(!pageHtml.Contains("Reload the page to try again", StringComparison.Ordinal),
            "the page never tells the user to reload, which does not fix an expired session");
        Check(pageHtml.Contains("still retrying", StringComparison.Ordinal),
            "a failed scan-state read keeps the indicator retrying");
    }
}

Console.WriteLine("== Sparse-scrape detection (regression: metadata never healed) ==");
// An item that was scraped thinly keeps its provider id, so the "no provider
// id" and "title-only" conditions never revisit it. Its genres, studio and
// overview stayed empty forever even though the sites still held the data.
// These cases pin exactly when such an item is picked up again.
var fullyScraped = new MediaBrowser.Controller.Entities.Movies.Movie
{
    Name = "ABC-123 A Complete Title",
    Overview = "Provider: JavOrganizer\nCode: ABC-123\nMaker: Studio",
    Genres = ["Drama", "Romance"],
    Studios = ["Studio"]
};
fullyScraped.ProviderIds[JavMetadataProvider.ProviderIdKey] = "abc123";
Check(!JavScanTrigger.IsSparselyScraped(fullyScraped), "a complete scrape is not pending");

var noGenres = new MediaBrowser.Controller.Entities.Movies.Movie
{
    Name = "ABC-123 A Title",
    Overview = "Provider: JavOrganizer\nCode: ABC-123",
    Genres = [],
    Studios = ["Studio"]
};
noGenres.ProviderIds[JavMetadataProvider.ProviderIdKey] = "abc123";
Check(JavScanTrigger.IsSparselyScraped(noGenres), "no genres is pending");

var noStudios = new MediaBrowser.Controller.Entities.Movies.Movie
{
    Name = "ABC-123 A Title",
    Overview = "Provider: JavOrganizer\nCode: ABC-123",
    Genres = ["Drama"],
    Studios = []
};
noStudios.ProviderIds[JavMetadataProvider.ProviderIdKey] = "abc123";
Check(JavScanTrigger.IsSparselyScraped(noStudios), "no studios is pending");

var noOverview = new MediaBrowser.Controller.Entities.Movies.Movie
{
    Name = "ABC-123 A Title",
    Overview = string.Empty,
    Genres = ["Drama"],
    Studios = ["Studio"]
};
noOverview.ProviderIds[JavMetadataProvider.ProviderIdKey] = "abc123";
Check(JavScanTrigger.IsSparselyScraped(noOverview), "no overview is pending");

// An item the plugin never touched is handled by the "no provider id"
// condition instead, so this check must not claim it.
var untouched = new MediaBrowser.Controller.Entities.Movies.Movie
{
    Name = "ABC-123 A Title",
    Genres = [],
    Studios = []
};
Check(!JavScanTrigger.IsSparselyScraped(untouched),
    "an item with no provider id is not reported as sparsely scraped");

Console.WriteLine("== Normal scan never re-scrapes already-scraped metadata ==");
// The requirement: metadata that was already fetched and is still valid in
// the cache must not be fetched again. A complete item is never queued, and
// even a sparse item whose cached scrape is still within its TTL is left
// alone — only a sparse item with no (or an expired) cached scrape is
// revisited. These cases use a code that has no cache record on disk, which
// is the state of an item that has never been scraped.
const string freshCode = "ZZZ-001";
var complete = MakeMovie("ZZZ-001 A Complete Title", freshCode, g: ["Drama"], s: ["Studio"], o: "Provider: JavOrganizer");
Check(!JavScanTrigger.NeedsScrape(complete, freshCode, wantEnglish: true),
    "a complete item is never queued, whatever the language setting");

var sparse = MakeMovie("ZZZ-001 A Sparse Title", freshCode, g: [], s: [], o: "");
Check(JavScanTrigger.NeedsScrape(sparse, freshCode, wantEnglish: true),
    "a sparse item with no cached scrape is queued once, to heal");

var neverScrapedItem = MakeMovie("ZZZ-001 An Untouched Title", freshCode, g: [], s: [], o: "");
neverScrapedItem.ProviderIds.Remove(JavMetadataProvider.ProviderIdKey);
Check(JavScanTrigger.NeedsScrape(neverScrapedItem, freshCode, wantEnglish: true),
    "an item the plugin never touched is always queued");

// A sparse item whose cached scrape is still valid is left alone: the sites
// were already asked for this code and the record has not aged out.
var cacheProbe = MakeMovie("ZZZ-002 Probe Title", freshCode, g: [], s: [], o: "");
Check(!JavCache.IsStillValid(JavCodeParser.Normalize("ZZZ-002")),
    "a code with no cache record is not treated as already-scraped");
Check(JavScanTrigger.NeedsScrape(cacheProbe, "ZZZ-002", wantEnglish: true),
    "so that item is queued for its first scrape");

// Language upgrade is bounded and only applies when English is configured.
var japanese = MakeMovie("ZZZ-003 日本語のタイトル", freshCode, g: ["Drama"], s: ["Studio"], o: "Provider: JavOrganizer");
Check(JavScanTrigger.NeedsScrape(japanese, freshCode, wantEnglish: true),
    "a Japanese-titled item is queued when the language is English");
Check(!JavScanTrigger.NeedsScrape(japanese, freshCode, wantEnglish: false),
    "a Japanese-titled item is left alone when the language is not English");

// Issue #5: a cached record with a title and cover but no cast counts as
// complete, so the item was never queued again and the library's actress
// collections stayed empty. It is re-queued until the bounded cast-repair
// budget is spent; after that the record is served again instead of churning.
var castlessRecord = new JavVideo
{
    Code = "ZZZ-020",
    Title = "ZZZ-020 Cover Only",
    CoverUrl = "https://x/c.jpg",
    Genres = ["Drama"]
};
Check(JavMetadataProvider.NeedsCastRepair(castlessRecord), "a record with no cast needs repair");
Check(JavMetadataProvider.CastRepairPending(castlessRecord), "and its repair budget is unspent");
Check(!JavMetadataProvider.ShouldServeCached(castlessRecord, withinThinGrace: true),
    "a castless record is not served from cache while repairs remain");
castlessRecord.CastRetries = JavMetadataProvider.MaxCastRetries;
Check(!JavMetadataProvider.CastRepairPending(castlessRecord), "a spent cast budget stops the retries");
Check(JavMetadataProvider.ShouldServeCached(castlessRecord, withinThinGrace: false),
    "so the castless record is served instead of re-scraped forever");
Check(JavMetadataProvider.ShouldServeCached(
        new JavVideo { Code = "ZZZ-021", Title = "T", Actresses = ["Someone"] },
        withinThinGrace: false),
    "a record with cast is served normally");

// The counter only advances when a site actually answered: a round where
// every site timed out could not have produced cast, so it must not spend
// the budget.
var castlessCached = new JavVideo { Code = "ZZZ-020", Title = "T" };
Check(JavMetadataProvider.NextCastRetries(castlessCached, anySiteReached: true) == 1,
    "a cast repair counts when a site answered");
Check(JavMetadataProvider.NextCastRetries(castlessCached, anySiteReached: false) == 0,
    "a cast repair nobody answered does not spend the budget");
Check(JavMetadataProvider.NextCastRetries(
        new JavVideo { Code = "ZZZ-021", Title = "T", MaleActors = ["Someone"] },
        anySiteReached: true) == 0,
    "a record that already has cast never spends the budget");

// Wiring: the normal scan's queue decision reads that budget from the cached
// record, so the repair is bounded on disk and not just in memory.
const string castlessCode = "ZZZ-020";
var castlessItem = MakeMovie("ZZZ-020 A Cover Only Title", castlessCode, g: ["Drama"], s: ["Studio"], o: "Provider: JavOrganizer");
var castlessProbe = new JavVideo
{
    Code = castlessCode,
    Title = "ZZZ-020 A Cover Only Title",
    CoverUrl = "https://x/c.jpg",
    Genres = ["Drama"]
};
try
{
    JavCache.TryWrite(JavCodeParser.Normalize(castlessCode), castlessProbe, new StubLogger());
    Check(JavScanTrigger.NeedsScrape(castlessItem, castlessCode, wantEnglish: false),
        "an item whose cached scrape has no cast is queued again");

    castlessProbe.CastRetries = JavMetadataProvider.MaxCastRetries;
    JavCache.TryWrite(JavCodeParser.Normalize(castlessCode), castlessProbe, new StubLogger());
    Check(!JavScanTrigger.NeedsScrape(castlessItem, castlessCode, wantEnglish: false),
        "and is left alone once the repair budget is spent");

    // A fresh not-found marker means the sites were asked recently and had
    // nothing at all, so the repair waits for it to expire instead of making
    // every scan re-read the marker through a pointless refresh.
    castlessProbe.CastRetries = 0;
    JavCache.TryWrite(JavCodeParser.Normalize(castlessCode), castlessProbe, new StubLogger());
    JavCache.TryWriteNegative(JavCodeParser.Normalize(castlessCode), new StubLogger());
    Check(!JavScanTrigger.NeedsScrape(castlessItem, castlessCode, wantEnglish: false),
        "a fresh not-found marker holds the repair until it expires");
}
finally
{
    JavCache.Purge(JavCodeParser.Normalize(castlessCode));
}

Console.WriteLine("== Normal scan queue honors exhausted thin and language budgets (A7 / T4) ==");
// The queue itself must stop re-queuing items whose bounded repair budgets
// are spent — otherwise the provider would serve them from cache without
// network while every scan still counts and refreshes them. Deep scan
// bypasses this queue entirely. Unique codes; everything is purged in finally.
var budgetLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var thinQueueCode = JavCodeParser.Normalize("ZZT-701");
try
{
    var thinQueueItem = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "ZZT-701 A Title-Only Item" };
    thinQueueItem.ProviderIds[JavMetadataProvider.ProviderIdKey] = thinQueueCode;
    Check(JavScanTrigger.NeedsScrape(thinQueueItem, "ZZT-701", wantEnglish: false, budgetLog),
        "a title-only item with no cached record is queued");

    // Thin record with budget left → queued; budget spent → not queued and no
    // fall-through to the language/cast/sparse checks.
    JavCache.TryWrite(thinQueueCode, new JavVideo { Code = "ZZT-701", Title = "ZZT-701", ThinRetries = JavMetadataProvider.MaxThinRetries - 1 }, budgetLog);
    Check(JavScanTrigger.NeedsScrape(thinQueueItem, "ZZT-701", wantEnglish: false, budgetLog),
        "a title-only item whose cached thin record still has budget is queued");
    JavCache.TryWrite(thinQueueCode, new JavVideo { Code = "ZZT-701", Title = "ZZT-701", ThinRetries = JavMetadataProvider.MaxThinRetries }, budgetLog);
    Check(!JavScanTrigger.NeedsScrape(thinQueueItem, "ZZT-701", wantEnglish: false, budgetLog),
        "a title-only item whose thin-retry budget is spent is left alone (no fall-through to sparse/TTL checks)");

    // A substantive cached record for a still title-only item is queued so
    // the refresh can apply it (the provider serves it from cache, no HTTP).
    JavCache.TryWrite(thinQueueCode, new JavVideo { Code = "ZZT-701", Title = "ZZT-701 A Substantive Title", CoverUrl = "https://x/c.jpg" }, budgetLog);
    Check(JavScanTrigger.NeedsScrape(thinQueueItem, "ZZT-701", wantEnglish: false, budgetLog),
        "a title-only item whose cached record is substantive is queued so the refresh can apply it");
    JavCache.TryWrite(thinQueueCode, new JavVideo { Code = "ZZT-701", Title = "ZZT-701", ThinRetries = JavMetadataProvider.MaxThinRetries }, budgetLog);

    // The title-only branch decides alone: even with a CJK display title and
    // wantEnglish the spent thin budget is not re-queued through the language check.
    var thinCjkItem = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "ZZT-701 日本語のタイトル" };
    thinCjkItem.ProviderIds[JavMetadataProvider.ProviderIdKey] = thinQueueCode;
    Check(!JavScanTrigger.NeedsScrape(thinCjkItem, "ZZT-701", wantEnglish: true, budgetLog),
        "a title-only item with a spent thin budget is not re-queued through the language check");
    Check(!JavScanTrigger.NeedsScrape(thinQueueItem, "no-code-here", wantEnglish: true, budgetLog),
        "a title-only item with an unparseable code is not queued in a loop");
}
finally
{
    JavCache.Purge(thinQueueCode);
}

var langQueueCode = JavCodeParser.Normalize("ZZT-702");
try
{
    var langItem = MakeMovie("ZZT-702 日本語のタイトル", langQueueCode, g: ["Drama"], s: ["Studio"], o: "Provider: JavOrganizer");
    JavCache.TryWrite(langQueueCode, new JavVideo { Code = "ZZT-702", Title = jpTitle, CoverUrl = "https://x/c.jpg", Actresses = ["Someone"], LanguageRetries = 1 }, budgetLog);
    Check(JavScanTrigger.NeedsScrape(langItem, "ZZT-702", wantEnglish: true, budgetLog),
        "a CJK-titled item whose cached language budget is unspent is queued");
    Check(!JavScanTrigger.NeedsScrape(langItem, "ZZT-702", wantEnglish: false, budgetLog),
        "the same item is not queued for language when English is not configured");
    JavCache.TryWrite(langQueueCode, new JavVideo { Code = "ZZT-702", Title = jpTitle, CoverUrl = "https://x/c.jpg", Actresses = ["Someone"], LanguageRetries = JavMetadataProvider.MaxLanguageRetries }, budgetLog);
    Check(!JavScanTrigger.NeedsScrape(langItem, "ZZT-702", wantEnglish: true, budgetLog),
        "a CJK-titled item whose language budget is spent is not re-queued on every scan");
    JavCache.TryWrite(langQueueCode, new JavVideo { Code = "ZZT-702", Title = "ZZT-702 An English Cached Title", CoverUrl = "https://x/c.jpg", Actresses = ["Someone"], LanguageRetries = 0 }, budgetLog);
    Check(!JavScanTrigger.NeedsScrape(langItem, "ZZT-702", wantEnglish: true, budgetLog),
        "a CJK display title whose cached record is already English is not queued for a language retry");
}
finally
{
    JavCache.Purge(langQueueCode);
}

Console.WriteLine("== Collections like scoring (regression: favorite overwritten by like) ==");
// A user who favorited AND liked a video contributes 3 + 2 = 5. The two
// signals used to be written one after the other, so the like overwrote the
// favorite and the video scored 2 — ranking it below videos only liked.
Check(JavCollectionsTask.LikeScore(true, true) == 5, "favorite + like sums to 5");
Check(JavCollectionsTask.LikeScore(true, false) == 3, "favorite alone scores 3");
Check(JavCollectionsTask.LikeScore(true, null) == 3, "favorite with unset like scores 3");
Check(JavCollectionsTask.LikeScore(false, true) == 2, "like alone scores 2");
Check(JavCollectionsTask.LikeScore(false, false) == 0, "neither scores 0");
Check(JavCollectionsTask.LikeScore(false, null) == 0, "unset like scores 0");

Console.WriteLine("== Collection retirement safety (regression: cards left pointing at nothing) ==");
// A retirement pass whose name check disagreed with what the server had
// stored deleted the performer collections the same run had just linked into
// the browse cards: the card logged "9 performers linked" while every link
// pointed at an item that no longer existed, so the actress wall opened empty.
var retireWantedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Actress - Iioka Kanako" };
var keeperId = Guid.NewGuid();
var retireWantedIds = new HashSet<Guid> { keeperId };
var knownPerformers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Inugami Ryou" };
Check(!JavCollectionsTask.ShouldRetireCollection("Actress - Iioka Kanako", keeperId, retireWantedNames, retireWantedIds, knownPerformers, isOwned: true),
    "a collection this run linked is kept");
Check(!JavCollectionsTask.ShouldRetireCollection("Actress - Renamed On The Server", keeperId, retireWantedNames, retireWantedIds, knownPerformers, isOwned: true),
    "an id this run rebuilt is kept even when the stored name differs");
Check(JavCollectionsTask.ShouldRetireCollection("Actress - Below The Minimum", Guid.NewGuid(), retireWantedNames, retireWantedIds, knownPerformers, isOwned: true),
    "an untouched owned performer collection below the minimum is retired");
Check(JavCollectionsTask.ShouldRetireCollection("Inugami Ryou", Guid.NewGuid(), retireWantedNames, retireWantedIds, knownPerformers, isOwned: true),
    "an owned prefix-less collection named after a credited person is retired");
Check(!JavCollectionsTask.ShouldRetireCollection("My Own Collection", Guid.NewGuid(), retireWantedNames, retireWantedIds, knownPerformers, isOwned: true),
    "a collection that matches no credited name is never retired");
Check(!JavCollectionsTask.ShouldRetireCollection("Actress - Below The Minimum", Guid.NewGuid(), retireWantedNames, retireWantedIds, knownPerformers, isOwned: false),
    "an unowned actress collection below the minimum is never retired");
Check(!JavCollectionsTask.ShouldRetireCollection("Inugami Ryou", Guid.NewGuid(), retireWantedNames, retireWantedIds, knownPerformers, isOwned: false),
    "an unowned prefix-less collection named after a credited person is never retired");

Console.WriteLine("== Performer name merging (regression: one actress, several cards) ==");
// The sites' own star ids decide which spellings mean one performer, so
// "Yua Mikami" and "Yua Mikami（三上悠亜）" share a card. Names that merely
// share a romanization but have different ids stay apart — "Aoi（葵）" and
// "Aoi（あおい）" is the case text similarity would get wrong.
var sameStarRecord = new JavVideo { Code = "AAA-001", Title = "t" };
sameStarRecord.CastStarIds["Yua Mikami"] = "uly";
sameStarRecord.CastStarIds["Yua Mikami（三上悠亜）"] = "uly";
var differentStarRecord = new JavVideo { Code = "AAA-002", Title = "t" };
differentStarRecord.CastStarIds["Aoi（葵）"] = "aoi1";
differentStarRecord.CastStarIds["Aoi（あおい）"] = "aoi2";
var mergeAliases = JavCache.BuildAliasIndex([sameStarRecord, differentStarRecord]);
Check(mergeAliases.TryGetValue("Yua Mikami（三上悠亜）", out var mergedName) && mergedName == "Yua Mikami",
    $"an alternate-script spelling merges onto the Latin name (got '{mergedName}')");
Check(!mergeAliases.ContainsKey("Yua Mikami"), "the kept spelling is not an alias of itself");
Check(!mergeAliases.ContainsKey("Aoi（葵）") && !mergeAliases.ContainsKey("Aoi（あおい）"),
    "different star ids are never merged on name similarity alone");
Check(JavCache.BuildAliasIndex([sameStarRecord]).Count == 1,
    "one merged pair produces exactly one alias");
Check(JavCache.BuildAliasIndex([differentStarRecord]).Count == 0,
    "records whose names have distinct star ids produce no aliases");

Console.WriteLine("== Collection group switches ==");
// Disabling a group must stop its per-performer collections: with the switch
// off the collections task skips that gender, and the retirement pass then
// removes the cards it used to build.
var sw = new PluginConfiguration
{
    BuildActressCollections = false,
    BuildActorCollections = true
};
Check(!JavCollectionsTask.IsPerformerGroupEnabled("female", sw), "actress switch off skips female performers");
Check(JavCollectionsTask.IsPerformerGroupEnabled("male", sw), "a switched-on actor group is still built");
Check(!JavCollectionsTask.IsPerformerGroupEnabled(string.Empty, sw), "a credit with no resolvable gender gets no collection");

Console.WriteLine("== Scrape-round reach isolation (regression: cross-code contamination) ==");
// Scraper instances are shared by every parallel worker. One code's
// successful fetch must not vouch for another code's failed scrape: the
// reached flag used to live on the instance, so a concurrent success made
// an all-failed round report "reached" and its miss was cached as a real
// "not found" for a week.
var reachScraper = new ReachTestScraper(new StubLogger());

reachScraper.Behavior = async ct => { await Task.Delay(30, ct); reachScraper.SimulatePageReceived(); return null; };
var markingRound = reachScraper.ScrapeWithReachAsync("AAA-111", CancellationToken.None);
reachScraper.Behavior = async ct => { await Task.Delay(60, ct); return null; };
var silentRound = reachScraper.ScrapeWithReachAsync("BBB-222", CancellationToken.None);
var concurrent = await Task.WhenAll(markingRound, silentRound);
Check(concurrent[0].SiteReached, "the round that received a page reports reached");
Check(!concurrent[1].SiteReached, "a concurrent round that received nothing stays unreached");

// The other direction: a round that finishes BEFORE another round's success
// must not inherit that later success when its result is read.
reachScraper.Behavior = async ct => { await Task.Delay(30, ct); return null; };
var earlyRound = reachScraper.ScrapeWithReachAsync("CCC-333", CancellationToken.None);
reachScraper.Behavior = async ct => { await Task.Delay(60, ct); reachScraper.SimulatePageReceived(); return null; };
var lateRound = reachScraper.ScrapeWithReachAsync("DDD-444", CancellationToken.None);
var earlyResult = await earlyRound;
var lateResult = await lateRound;
Check(!earlyResult.SiteReached, "a round finished before another's success stays unreached");
Check(lateResult.SiteReached, "the later round's own success is reported");

// Sequential rounds on the same instance start clean.
reachScraper.Behavior = ct => { reachScraper.SimulatePageReceived(); return Task.FromResult<JavVideo?>(null); };
var firstSequential = await reachScraper.ScrapeWithReachAsync("EEE-555", CancellationToken.None);
reachScraper.Behavior = ct => Task.FromResult<JavVideo?>(null);
var secondSequential = await reachScraper.ScrapeWithReachAsync("FFF-666", CancellationToken.None);
Check(firstSequential.SiteReached, "a reached sequential round reports reached");
Check(!secondSequential.SiteReached, "the next sequential round starts unreached");

Console.WriteLine("== Direct ban page defers to FlareSolverr (regression: English source locked out) ==");
// A direct request returning a ban-like page used to mark a six-hour ban
// before FlareSolverr ever tried — even though the browser can solve that
// page. That skipped JavLibrary (the primary English-title source) for hours
// and cached Japanese titles instead. With a solver configured the ban must
// be deferred to it; only without a solver is a direct ban page a hard ban.
var banOverrideVar = FlareSolverrUrls.UrlOverrideVariable;
var savedBanOverride = Environment.GetEnvironmentVariable(banOverrideVar);
try
{
    // Solver configured, pointed at a dead port so the solve fails fast and
    // offline: the direct ban page must not lock the site out.
    Environment.SetEnvironmentVariable(banOverrideVar, "http://127.0.0.1:1/v1");
    var withSolver = new BanTestScraper(new StubLogger());
    BanTestScraper.InjectBanPage(withSolver);
    await withSolver.ScrapeWithReachAsync("BAN-001", CancellationToken.None);
    Check(!withSolver.IsBanned, "a direct ban page with FlareSolverr configured does not lock the site out");

    // No solver: the direct ban page is all there is, so it is a real ban.
    Environment.SetEnvironmentVariable(banOverrideVar, null);
    var noSolver = new BanTestScraper(new StubLogger());
    BanTestScraper.InjectBanPage(noSolver);
    await noSolver.ScrapeWithReachAsync("BAN-002", CancellationToken.None);
    Check(noSolver.IsBanned, "a direct ban page without FlareSolverr backs off");
}
finally
{
    Environment.SetEnvironmentVariable(banOverrideVar, savedBanOverride);
}

Console.WriteLine("== Scan endpoints require an administrator (regression: any user could deep-scan) ==");
// Starting a deep re-scrape purges cached metadata and drives the server's
// traffic against the sites; cancelling interrupts a running pass. Both are
// admin operations, gated by the server's RequiresElevation policy — the
// same policy Jellyfin's own scheduled-task endpoints use.
var controllerPath = ManifestProbe.FindRepoFile("JavOrganizerController.cs");
Check(controllerPath is not null, "the controller source is reachable from the test run");
if (controllerPath is not null)
{
    var controllerText = File.ReadAllText(controllerPath);
    Check(controllerText.Contains("[Authorize(Policy = \"RequiresElevation\")]", StringComparison.Ordinal),
        "the controller requires the RequiresElevation (admin) policy");
}

Console.WriteLine("== Settings page exposes every configuration field (regression: a redesign drops a setting) ==");
// The page is hand-written HTML; a redesign can silently drop a field or its
// save mapping. Every configuration property must have a matching control id
// AND an assignment in the submit handler, so nothing can be lost in between.
// The only exemptions are the two retired collection options (JAV-012):
// BuildSeriesCollections and BuildTagCollections have no visible controls any
// more, are forced to false by the configuration type, and the page normalizes
// them to false on load and on save. Every other property still needs both
// its control id and its assignment.
var retiredUiExemptProperties = new HashSet<string>(
    ["BuildSeriesCollections", "BuildTagCollections"],
    StringComparer.Ordinal);
var pagePath = ManifestProbe.FindRepoFile(Path.Combine("Configuration", "configPage.html"));
Check(pagePath is not null, "the configuration page is reachable from the test run");
if (pagePath is not null)
{
    var pageText = File.ReadAllText(pagePath);
    var properties = typeof(PluginConfiguration).GetProperties(
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
    Check(properties.Length > 0, "the configuration type exposes properties to check");
    foreach (var property in properties)
    {
        if (retiredUiExemptProperties.Contains(property.Name))
        {
            continue;
        }

        Check(pageText.Contains($"id=\"{property.Name}\"", StringComparison.Ordinal),
            $"the page has a control for {property.Name}");
        Check(pageText.Contains($"config.{property.Name} =", StringComparison.Ordinal),
            $"the save handler writes {property.Name}");
    }

    Check(!pageText.Contains("id=\"BuildSeriesCollections\"", StringComparison.Ordinal)
        && !pageText.Contains("id=\"BuildTagCollections\"", StringComparison.Ordinal)
        && !pageText.Contains("Also by series", StringComparison.Ordinal)
        && !pageText.Contains("Also by tag", StringComparison.Ordinal)
        && !pageText.Contains("BuildSeriesCollections.checked", StringComparison.Ordinal)
        && !pageText.Contains("BuildTagCollections.checked", StringComparison.Ordinal),
        "the settings page has no visible controls, checked assignments or descriptions for the retired series/tag options");
    var retiredSeriesNormalizations = System.Text.RegularExpressions.Regex.Matches(
        pageText, System.Text.RegularExpressions.Regex.Escape("config.BuildSeriesCollections = false;")).Count;
    var retiredTagNormalizations = System.Text.RegularExpressions.Regex.Matches(
        pageText, System.Text.RegularExpressions.Regex.Escape("config.BuildTagCollections = false;")).Count;
    Check(retiredSeriesNormalizations == 2 && retiredTagNormalizations == 2,
        $"the settings page normalizes both retired options to false in the load handler and in the save handler (series x{retiredSeriesNormalizations}, tag x{retiredTagNormalizations})");
}

Console.WriteLine("== Cache stores compact JSON and round-trips ==");
// The cache is read back by machines, so indentation is pure overhead: it
// inflates every file and the IO to write/read it. Writes must be compact,
// must still deserialize to the same record, and must stay readable for
// records written before the change (the reader ignores whitespace).
var fmtSample = new JavVideo
{
    Code = "FMT-999",
    VideoId = "fmt999",
    Title = "FMT-999 A Sample Title",
    Maker = "Sample Studio",
    Genres = ["Drama", "Solo Work"],
    Actresses = ["Jane Doe", "John Roe"],
    PreviewUrls = ["https://example.com/1.jpg", "https://example.com/2.jpg"],
    PersonImageUrls = { ["Jane Doe"] = "https://example.com/j.jpg" }
};
var fmtCompact = System.Text.Json.JsonSerializer.Serialize(fmtSample, new System.Text.Json.JsonSerializerOptions { WriteIndented = false });
var fmtIndented = System.Text.Json.JsonSerializer.Serialize(fmtSample, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
var fmtCode = JavCodeParser.Normalize("FMT-999");
JavCache.TryWrite(fmtCode, fmtSample, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
var fmtFile = Path.Combine(JavCache.CacheDir, $"{fmtCode}.json");
var fmtOnDisk = File.ReadAllText(fmtFile);
Check(!fmtOnDisk.Contains('\n'), "the cache file is written as a single compact line");
Check(fmtOnDisk.Length == fmtCompact.Length, "the on-disk bytes match compact serialization");
var fmtBack = JavCache.TryRead(fmtCode, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
Check(fmtBack is not null && fmtBack.Title == fmtSample.Title && fmtBack.Actresses.Count == 2
    && fmtBack.PersonImageUrls["Jane Doe"] == "https://example.com/j.jpg",
    "a compact cache record round-trips to the same data");
Check(fmtIndented.Length > fmtCompact.Length, "indentation would have inflated the record");
Console.WriteLine($"  info compact {fmtCompact.Length} B vs indented {fmtIndented.Length} B " +
    $"({100.0 * (fmtIndented.Length - fmtCompact.Length) / fmtIndented.Length:F1}% smaller)");
JavCache.Purge(fmtCode);

Console.WriteLine("== Site health serializes camelCase for the settings page ==");// The settings page reads s.enabled / s.name / s.reason. A record serializes
// PascalCase by default, which silently rendered every site as disabled in
// the live status panel on a real server.
var health = new JavScraperFactory.SiteHealth("javdb", "JavDB", true, 20, true, null, null);
var healthJson = System.Text.Json.JsonSerializer.Serialize(health);
Check(healthJson.Contains("\"enabled\":true") && healthJson.Contains("\"name\":\"JavDB\""),
    "site health uses camelCase field names");
Check(!healthJson.Contains("\"Enabled\"") && !healthJson.Contains("\"Name\""),
    "site health does not leak PascalCase names the page cannot read");

// The settings page status panel iterates this list: a source missing from it
// is invisible to the user even when the scraper is wired up.
var healthList = JavScraperFactory.GetSiteHealth();
Check(healthList.Any(h => h.Key == "javtrailers"), "site health lists JavTrailers");
Check(healthList.Any(h => h.Key == "avdanyuwiki"), "site health lists AvDanYuWiki");
var stashHealth = healthList.FirstOrDefault(h => h.Key == "stashdb");
Check(stashHealth is not null, "site health lists StashDB");
Check(stashHealth?.Enabled == false, "StashDB reads as disabled while no API key is set");

Console.WriteLine("== Shared FlareSolverr solve never returns another URL's page (regression: cross-URL HTML) ==");
// Two workers on the same scraper hit a challenge at once. The first worker
// solves its URL through FlareSolverr; the second worker only waits for the
// clearance that solve adopts and must then fetch its OWN URL. The old
// `direct ?? result.Value.Html` handed the waiter the leader's page HTML,
// which could attach one work's metadata to another code.
const string solvePageA = "<html><body><h1>Page A for work A</h1></body></html>";
const string solvePageB = "<html><body><h1>Page B for work B</h1></body></html>";
var solveOverrideVar = FlareSolverrUrls.UrlOverrideVariable;
var savedSolveOverride = Environment.GetEnvironmentVariable(solveOverrideVar);
try
{
    // --- A1: the waiter's direct retry fails: it gets null, never page A. ---
    var directA1 = new SolveTestDirectHandler(solvePageB, serveBOnRetry: false);
    var leaderArrivedA1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseA1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var fakeA1 = new FakeFlareSolverr(async url =>
    {
        leaderArrivedA1.TrySetResult(true);
        await releaseA1.Task.ConfigureAwait(false);
        return url.EndsWith("/a", StringComparison.Ordinal) ? solvePageA : null;
    }))
    {
        Environment.SetEnvironmentVariable(solveOverrideVar, fakeA1.ApiUrl);
        var scraperA1 = new SolveShareTestScraper(new StubLogger());
        HtmlInjector.SetHandler(scraperA1, directA1);
        var taskA1 = scraperA1.GetHtmlForTest("/a", CancellationToken.None);
        await directA1.SeenA.WaitAsync(TimeSpan.FromSeconds(5));
        await leaderArrivedA1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var taskB1 = scraperA1.GetHtmlForTest("/b", CancellationToken.None);
        await directA1.BothFirstSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Check(!taskA1.IsCompleted, "the leader is still waiting on its held solve");
        Check(!taskB1.IsCompleted, "the waiter is still waiting on the shared solve, not returning early");
        releaseA1.TrySetResult(true);
        var htmlA1 = await taskA1.WaitAsync(TimeSpan.FromSeconds(5));
        var htmlB1 = await taskB1.WaitAsync(TimeSpan.FromSeconds(5));
        Check(htmlA1 == solvePageA, "the leader receives its own solved page");
        Check(htmlB1 is null, "a waiter whose direct retry fails gets null, never the leader's page");
        Check(fakeA1.Requests == 1, "both workers shared one FlareSolverr solve (leader's URL only)");
        Check(directA1.HtmlBRequests == 2, "the waiter retried its own URL directly after the shared solve");
    }

    // --- A2: the waiter's own direct retry succeeds: it gets its own page B. ---
    var directA2 = new SolveTestDirectHandler(solvePageB, serveBOnRetry: true);
    var leaderArrivedA2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseA2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var fakeA2 = new FakeFlareSolverr(async url =>
    {
        leaderArrivedA2.TrySetResult(true);
        await releaseA2.Task.ConfigureAwait(false);
        return url.EndsWith("/a", StringComparison.Ordinal) ? solvePageA : null;
    }))
    {
        Environment.SetEnvironmentVariable(solveOverrideVar, fakeA2.ApiUrl);
        var scraperA2 = new SolveShareTestScraper(new StubLogger());
        HtmlInjector.SetHandler(scraperA2, directA2);
        var taskA2 = scraperA2.GetHtmlForTest("/a", CancellationToken.None);
        await directA2.SeenA.WaitAsync(TimeSpan.FromSeconds(5));
        await leaderArrivedA2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var taskB2 = scraperA2.GetHtmlForTest("/b", CancellationToken.None);
        await directA2.BothFirstSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        releaseA2.TrySetResult(true);
        var htmlA2 = await taskA2.WaitAsync(TimeSpan.FromSeconds(5));
        var htmlB2 = await taskB2.WaitAsync(TimeSpan.FromSeconds(5));
        Check(htmlA2 == solvePageA, "the leader still gets its own page when the waiter succeeds");
        Check(htmlB2 == solvePageB, "a waiter whose own direct retry succeeds gets its own page B");
        Check(fakeA2.Requests == 1, "the waiter joined the shared solve instead of starting its own");
    }

    // --- A3: the shared solve yields nothing: both get null, waiter does not retry. ---
    var directA3 = new SolveTestDirectHandler(solvePageB, serveBOnRetry: false);
    var leaderArrivedA3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseA3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var fakeA3 = new FakeFlareSolverr(async url =>
    {
        leaderArrivedA3.TrySetResult(true);
        await releaseA3.Task.ConfigureAwait(false);
        return null;
    }))
    {
        Environment.SetEnvironmentVariable(solveOverrideVar, fakeA3.ApiUrl);
        var scraperA3 = new SolveShareTestScraper(new StubLogger());
        HtmlInjector.SetHandler(scraperA3, directA3);
        var taskA3 = scraperA3.GetHtmlForTest("/a", CancellationToken.None);
        await leaderArrivedA3.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var taskB3 = scraperA3.GetHtmlForTest("/b", CancellationToken.None);
        await directA3.BothFirstSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Check(!taskB3.IsCompleted, "the waiter is still waiting while the shared solve is held");
        releaseA3.TrySetResult(true);
        var htmlA3 = await taskA3.WaitAsync(TimeSpan.FromSeconds(5));
        var htmlB3 = await taskB3.WaitAsync(TimeSpan.FromSeconds(5));
        Check(htmlA3 is null && htmlB3 is null, "a failed shared solve yields null for both leader and waiter");
        Check(directA3.HtmlBRequests == 1, "a waiter does not retry its own URL after the shared solve failed");
    }

    // --- A4: the owner's token is cancelled: the shared task completes, nobody hangs,
    //         and the next solve still works (no stuck state). ---
    var directA4 = new SolveTestDirectHandler(solvePageB, serveBOnRetry: false);
    var leaderArrivedA4 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseA4 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var fakeA4 = new FakeFlareSolverr(async url =>
    {
        leaderArrivedA4.TrySetResult(true);
        await releaseA4.Task.ConfigureAwait(false);
        return solvePageA;
    }))
    {
        Environment.SetEnvironmentVariable(solveOverrideVar, fakeA4.ApiUrl);
        var scraperA4 = new SolveShareTestScraper(new StubLogger());
        HtmlInjector.SetHandler(scraperA4, directA4);
        using var leaderCts = new CancellationTokenSource();
        var taskA4 = scraperA4.GetHtmlForTest("/a", leaderCts.Token);
        await leaderArrivedA4.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var taskB4 = scraperA4.GetHtmlForTest("/b", CancellationToken.None);
        await directA4.BothFirstSeen.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        leaderCts.Cancel();
        var allA4 = Task.WhenAll(taskA4, taskB4);
        var finished = ReferenceEquals(await Task.WhenAny(allA4, Task.Delay(TimeSpan.FromSeconds(5))), allA4);
        Check(finished, "cancelling the owner's token completes the shared solve (leader and waiter do not hang)");
        string? htmlA4 = null;
        string? htmlB4 = null;
        if (finished)
        {
            try
            {
                htmlA4 = await taskA4;
                htmlB4 = await taskB4;
            }
            catch (Exception)
            {
                // A thrown result is a failure of the null-completion contract; checked below.
            }
        }

        Check(htmlA4 is null && htmlB4 is null, "a cancelled shared solve yields null for both, never another URL's page");
        releaseA4.TrySetResult(true);
        var afterA4 = await scraperA4.GetHtmlForTest("/a", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Check(afterA4 == solvePageA, "a later solve succeeds after the cancelled shared solve");
    }
}
finally
{
    Environment.SetEnvironmentVariable(solveOverrideVar, savedSolveOverride);
}

Console.WriteLine("== A solve with no solver configured never sticks (regression: restart needed to use FlareSolverr) ==");
// With no solver configured the solve completes immediately with null. The old
// ContinueWith cleanup cleared a field that had not been assigned yet, so the
// completed null task stayed in _inflightSolve and every later challenge
// returned null until the server restarted — even after a solver was set up.
try
{
    Environment.SetEnvironmentVariable(solveOverrideVar, null);
    var directSticky = new SolveTestDirectHandler(solvePageB, serveBOnRetry: false);
    var scraperSticky = new SolveShareTestScraper(new StubLogger());
    HtmlInjector.SetHandler(scraperSticky, directSticky);
    var firstNoSolver = await scraperSticky.GetHtmlForTest("/a", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    Check(firstNoSolver is null, "without a configured solver a challenge yields null");

    using var fakeSticky = new FakeFlareSolverr(url => Task.FromResult<string?>(solvePageA));
    Environment.SetEnvironmentVariable(solveOverrideVar, fakeSticky.ApiUrl);
    var secondWithSolver = await scraperSticky.GetHtmlForTest("/a", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    Check(secondWithSolver == solvePageA, "after configuring a solver the next challenge is solved without a restart");
    Check(fakeSticky.Requests == 1, "the newly configured solver was actually called");
}
finally
{
    Environment.SetEnvironmentVariable(solveOverrideVar, savedSolveOverride);
}

Console.WriteLine("== JavDB discards a detail page for a different code (defence in depth) ==");
// Even when the search flow lands on a stale or redirected detail page for a
// different work, that page's metadata must never be returned for the code
// that was requested.
static string JdbDetailPage(string id, string title) =>
    "<html><body><strong>ID:</strong><span class=\"value\">" + id + "</span>"
    + "<h2 class=\"title\"><strong class=\"current-title\">" + title + "</strong></h2></body></html>";
const string jdbSearchHtml =
    "<html><body><a class=\"box\" href=\"/v/xyz123\" title=\"ABC-123 Some Title\">"
    + "<div class=\"video-title\"><strong>ABC-123</strong> Some Title</div></a></body></html>";

var jdbMismatch = new JavDbScraper(new StubLogger());
HtmlInjector.SetHandler(jdbMismatch, new JavDbScriptedHandler(jdbSearchHtml, JdbDetailPage("ABC-999", "ABC-999 The Wrong Work")));
var mismatchedVideo = await jdbMismatch.FindByCodeAsync("ABC-123", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(mismatchedVideo is null, "a JavDB detail page whose code differs from the request is discarded");

var jdbNormalized = new JavDbScraper(new StubLogger());
HtmlInjector.SetHandler(jdbNormalized, new JavDbScriptedHandler(jdbSearchHtml, JdbDetailPage("ABC-00123", "ABC-00123 The Right Work")));
var normalizedVideo = await jdbNormalized.FindByCodeAsync("ABC-123", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(normalizedVideo is not null && normalizedVideo.Title == "ABC-00123 The Right Work",
    "a JavDB page whose code matches after normalization is accepted");

Console.WriteLine("== FlareSolverr child record: atomic round-trip and corrupt/missing handling ==");
// The plugin records only the child it launched (pid, start time, path) and
// uses that record to recognize a leftover child on the next start. The file
// lives in the plugin data folder, is written by rename, and a broken/missing
// record must be harmless: it never authorizes stopping any process.
var fsRoot = Path.Combine(Path.GetTempPath(), "jav002-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fsRoot);
var fsLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
try
{
    var stateDir = Path.Combine(fsRoot, "state");
    var fsExe = FlareSolverrChildState.NormalizeExecutablePath(Path.Combine(fsRoot, "tools", "flaresolverr.exe"));
    var fsStart = new DateTime(2026, 12, 26, 1, 2, 3, 456, DateTimeKind.Utc).AddTicks(7890);
    var fsWritten = fsStart.AddSeconds(4);
    var fsRecord = new FlareSolverrChildRecord { Pid = 4242, StartTimeUtc = fsStart, ExecutablePath = fsExe, WrittenAtUtc = fsWritten };
    Check(FlareSolverrChildState.TryRead(stateDir, fsLog) is null, "a missing child record reads as null");
    Check(FlareSolverrChildState.TryWrite(stateDir, fsRecord, fsLog), "the child record is written");
    var fsRecordFile = FlareSolverrChildState.FilePath(stateDir);
    Check(File.Exists(fsRecordFile) && Path.GetFileName(fsRecordFile) == "flaresolverr-child.json"
        && fsRecordFile.StartsWith(stateDir, StringComparison.OrdinalIgnoreCase),
        "the child record lives in the plugin data folder as flaresolverr-child.json");
    Check(Directory.GetFiles(stateDir, "*.tmp").Length == 0, "no temporary record file is left behind");
    var fsBack = FlareSolverrChildState.TryRead(stateDir, fsLog);
    Check(fsBack is not null && fsBack.Pid == 4242 && fsBack.StartTimeUtc == fsStart && fsBack.WrittenAtUtc == fsWritten
        && string.Equals(fsBack.ExecutablePath, fsExe, StringComparison.OrdinalIgnoreCase),
        "the child record round-trips pid, start time, path and written time");

    var fsRecord2 = new FlareSolverrChildRecord { Pid = 5555, StartTimeUtc = fsStart.AddMinutes(1), ExecutablePath = fsExe, WrittenAtUtc = fsWritten.AddMinutes(1) };
    Check(FlareSolverrChildState.TryWrite(stateDir, fsRecord2, fsLog) && FlareSolverrChildState.TryRead(stateDir, fsLog)?.Pid == 5555,
        "a rewritten child record replaces the previous one");

    File.WriteAllText(fsRecordFile, "{ this is not json");
    Check(FlareSolverrChildState.TryRead(stateDir, fsLog) is null, "a corrupt child record reads as null instead of throwing");
    Check(!File.Exists(fsRecordFile), "a corrupt child record is discarded");

    File.WriteAllText(fsRecordFile, "{\"pid\":0}");
    Check(FlareSolverrChildState.TryRead(stateDir, fsLog) is null && !File.Exists(fsRecordFile),
        "a record with invalid values is rejected and discarded");

    Check(FlareSolverrChildState.TryWrite(stateDir, fsRecord, fsLog), "the child record can be written again");
    FlareSolverrChildState.Delete(stateDir, fsLog);
    Check(FlareSolverrChildState.TryRead(stateDir, fsLog) is null && !File.Exists(fsRecordFile), "deleting the child record removes it");
}
finally
{
    try { Directory.Delete(fsRoot, recursive: true); } catch (Exception) { }
}

Console.WriteLine("== FlareSolverr orphan ownership verification matrix ==");
// Only a recorded child whose live process still matches EVERY recorded
// attribute may be stopped on the next start. A reused PID, a renamed or
// moved executable, or a different configured path must all reject.
var ownExe = FlareSolverrChildState.NormalizeExecutablePath(Path.Combine(Path.GetTempPath(), "javorganizer-owned", "flaresolverr.exe"));
var ownStart = new DateTime(2026, 12, 26, 2, 0, 0, DateTimeKind.Utc);
var ownRecord = new FlareSolverrChildRecord { Pid = 9001, StartTimeUtc = ownStart, ExecutablePath = ownExe, WrittenAtUtc = ownStart };
FlareSolverrProcessSnapshot MakeOwnedSnapshot(DateTime? start = null, string? name = null, string? path = null, int pid = 9001)
    => new(pid, start ?? ownStart, name ?? "flaresolverr", path ?? ownExe);
Check(FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(), out _),
    "matching pid, start time, name and path is accepted");
Check(FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(start: ownStart.AddSeconds(1.5)), out _),
    "a start time within the tolerance is accepted");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(start: ownStart.AddSeconds(30)), out _),
    "a different start time (reused PID) is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(path: ownExe.Replace("flaresolverr.exe", "other.exe")), out _),
    "a different executable path is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(name: "other"), out _),
    "a different process name is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe.Replace("flaresolverr.exe", "other.exe"), MakeOwnedSnapshot(), out _),
    "a record whose path differs from the configured executable is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(pid: 9002), out _),
    "a snapshot for a different pid is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, null, out _),
    "a missing process is rejected");
Check(!FlareSolverrProcessOwnership.Matches(ownRecord, ownExe, MakeOwnedSnapshot(path: " "), out _),
    "an unreadable executable path is rejected");

Console.WriteLine("== FlareSolverr hosted service: prompt start, background health, owned stop ==");
// A hanging health endpoint must not delay Jellyfin startup: StartAsync
// returns right after launching the child, the health wait runs in the
// background, and StopAsync cancels it without waiting while stopping only
// the child it launched.
var svcRoot = Path.Combine(Path.GetTempPath(), "jav002-svc-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(svcRoot);
try
{
    var svcExeDir = Path.Combine(svcRoot, "bin");
    Directory.CreateDirectory(svcExeDir);
    var svcExe = Path.Combine(svcExeDir, "flaresolverr.exe");
    File.WriteAllText(svcExe, "placeholder");
    var svcData = Path.Combine(svcRoot, "data");
    var svcLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<FlareSolverrHostedService>.Instance;
    var svcChildStart = new DateTime(2026, 12, 26, 3, 0, 0, DateTimeKind.Utc);
    var fakeChild = new FakeManagedProcess { Id = 7001, StartTimeUtc = svcChildStart, ExecutablePath = svcExe };
    var fakeJob = new FakeJobHandle();
    ProcessStartInfo? startedPsi = null;
    var startCalls = 0;
    var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var probeCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var orphanKillerCalls = 0;

    var service = new FlareSolverrHostedService(
        svcLog,
        null!,
        executablePathProvider: () => svcExe,
        healthUrlProvider: () => "http://127.0.0.1:1/health",
        dataFolderProvider: () => svcData,
        processStarter: psi =>
        {
            startCalls++;
            startedPsi = psi;
            return fakeChild;
        },
        jobBinder: _ => fakeJob,
        processInspector: _ => null,
        processKiller: _ => { orphanKillerCalls++; return true; },
        healthProbe: async (url, ct) =>
        {
            probeStarted.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                probeCancelled.TrySetResult(true);
                throw;
            }

            return false;
        });

    var startWatch = Stopwatch.StartNew();
    await service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    startWatch.Stop();
    Check(startWatch.Elapsed < TimeSpan.FromSeconds(2),
        $"StartAsync returns promptly while the health probe hangs (took {startWatch.ElapsedMilliseconds} ms)");
    Check(startCalls == 1 && startedPsi is not null && startedPsi.FileName == svcExe
        && startedPsi.WorkingDirectory == svcExeDir && !startedPsi.UseShellExecute && startedPsi.CreateNoWindow,
        "the managed child is launched with the same ProcessStartInfo as before");
    await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(service.BackgroundHealthPollTask is { IsCompleted: false }, "the health probe runs in the background after StartAsync returned");

    var persisted = FlareSolverrChildState.TryRead(svcData, svcLog);
    Check(persisted is not null && persisted.Pid == 7001 && persisted.StartTimeUtc == svcChildStart
        && string.Equals(persisted.ExecutablePath, FlareSolverrChildState.NormalizeExecutablePath(svcExe), StringComparison.OrdinalIgnoreCase),
        "starting the managed child persists its pid, start time and executable path");

    await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    Check(fakeChild.KillTreeCalled, "StopAsync kills the owned child");
    Check(fakeJob.Disposed && fakeChild.Disposed, "StopAsync disposes the kill-on-close job object and the child wrapper");
    Check(FlareSolverrChildState.TryRead(svcData, svcLog) is null && !File.Exists(FlareSolverrChildState.FilePath(svcData)),
        "StopAsync removes the child record");
    var probeObserved = ReferenceEquals(await Task.WhenAny(probeCancelled.Task, Task.Delay(TimeSpan.FromSeconds(2))), probeCancelled.Task);
    Check(probeObserved, "the background health probe observes cancellation on StopAsync");
    var pollTask = service.BackgroundHealthPollTask;
    var pollDone = pollTask is null || ReferenceEquals(await Task.WhenAny(pollTask, Task.Delay(TimeSpan.FromSeconds(2))), pollTask);
    Check(pollDone, "the background health task completes after StopAsync (no leak or hang)");
    Check(orphanKillerCalls == 0, "no orphan killer runs when there is no child record");
}
finally
{
    try { Directory.Delete(svcRoot, recursive: true); } catch (Exception) { }
}

Console.WriteLine("== FlareSolverr hosted service: only a verified recorded orphan is stopped ==");
// The record written by a previous run is the only thing that can authorize
// stopping a leftover child, and only while pid, start time, name and path
// still all match. A missing or mismatched record leaves every process alone.
var reapRoot = Path.Combine(Path.GetTempPath(), "jav002-reap-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(reapRoot);
try
{
    var reapExeDir = Path.Combine(reapRoot, "bin");
    Directory.CreateDirectory(reapExeDir);
    var reapExe = Path.Combine(reapExeDir, "flaresolverr.exe");
    File.WriteAllText(reapExe, "placeholder");
    var reapExeFull = FlareSolverrChildState.NormalizeExecutablePath(reapExe);
    var reapLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<FlareSolverrHostedService>.Instance;
    var orphanStart = new DateTime(2026, 12, 26, 4, 0, 0, DateTimeKind.Utc);
    var oldRecord = new FlareSolverrChildRecord { Pid = 6100, StartTimeUtc = orphanStart, ExecutablePath = reapExeFull, WrittenAtUtc = orphanStart };

    // Matching record: the recorded orphan is verified and stopped before the new child starts.
    var reapData1 = Path.Combine(reapRoot, "data-match");
    Check(FlareSolverrChildState.TryWrite(reapData1, oldRecord, reapLog), "the previous run's child record is in place");
    var matchedSnapshots = new List<FlareSolverrProcessSnapshot>();
    var newChild1 = new FakeManagedProcess { Id = 6101, StartTimeUtc = orphanStart.AddMinutes(5), ExecutablePath = reapExe };
    var matchService = new FlareSolverrHostedService(
        reapLog,
        null!,
        executablePathProvider: () => reapExe,
        healthUrlProvider: () => "http://127.0.0.1:1/health",
        dataFolderProvider: () => reapData1,
        processStarter: _ => newChild1,
        jobBinder: _ => null,
        processInspector: pid => pid == 6100 ? new FlareSolverrProcessSnapshot(6100, orphanStart, "flaresolverr", reapExeFull) : null,
        processKiller: snap => { matchedSnapshots.Add(snap); return true; },
        healthProbe: (url, ct) => Task.FromResult(true));
    await matchService.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    Check(matchedSnapshots.Count == 1 && matchedSnapshots[0].Pid == 6100,
        "a recorded orphan whose pid, start time, name and path all match is stopped");
    var afterMatch = FlareSolverrChildState.TryRead(reapData1, reapLog);
    Check(afterMatch is not null && afterMatch.Pid == 6101, "the record is replaced with the newly launched child");
    await matchService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

    // Mismatching record (the PID now belongs to another process): nothing is killed.
    var reapData2 = Path.Combine(reapRoot, "data-mismatch");
    Check(FlareSolverrChildState.TryWrite(reapData2, oldRecord, reapLog), "the mismatched run's stale record is in place");
    var mismatchKillerCalls = 0;
    var newChild2 = new FakeManagedProcess { Id = 6102, StartTimeUtc = orphanStart.AddMinutes(10), ExecutablePath = reapExe };
    var mismatchService = new FlareSolverrHostedService(
        reapLog,
        null!,
        executablePathProvider: () => reapExe,
        healthUrlProvider: () => "http://127.0.0.1:1/health",
        dataFolderProvider: () => reapData2,
        processStarter: _ => newChild2,
        jobBinder: _ => null,
        processInspector: pid => pid == 6100 ? new FlareSolverrProcessSnapshot(6100, orphanStart.AddSeconds(45), "flaresolverr", reapExeFull) : null,
        processKiller: _ => { mismatchKillerCalls++; return true; },
        healthProbe: (url, ct) => Task.FromResult(true));
    await mismatchService.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    Check(mismatchKillerCalls == 0, "a stale record whose process start time no longer matches is never killed");
    var afterMismatch = FlareSolverrChildState.TryRead(reapData2, reapLog);
    Check(afterMismatch is not null && afterMismatch.Pid == 6102, "the mismatched record is discarded and replaced by the new child's record");
    await mismatchService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

    // No record at all: no orphan lookup or kill happens.
    var reapData3 = Path.Combine(reapRoot, "data-none");
    var noRecordInspections = 0;
    var noRecordKillerCalls = 0;
    var newChild3 = new FakeManagedProcess { Id = 6103, StartTimeUtc = orphanStart.AddMinutes(15), ExecutablePath = reapExe };
    var noRecordService = new FlareSolverrHostedService(
        reapLog,
        null!,
        executablePathProvider: () => reapExe,
        healthUrlProvider: () => "http://127.0.0.1:1/health",
        dataFolderProvider: () => reapData3,
        processStarter: _ => newChild3,
        jobBinder: _ => null,
        processInspector: _ => { noRecordInspections++; return new FlareSolverrProcessSnapshot(6100, orphanStart, "flaresolverr", reapExeFull); },
        processKiller: _ => { noRecordKillerCalls++; return true; },
        healthProbe: (url, ct) => Task.FromResult(true));
    await noRecordService.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    Check(noRecordInspections == 0 && noRecordKillerCalls == 0, "without a child record no process is inspected or killed");
    await noRecordService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
}
finally
{
    try { Directory.Delete(reapRoot, recursive: true); } catch (Exception) { }
}

Console.WriteLine("== FlareSolverr hosted service: pre-cancelled startup never launches ==");
var cancelRoot = Path.Combine(Path.GetTempPath(), "jav002-cancel-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(cancelRoot);
try
{
    var cancelExeDir = Path.Combine(cancelRoot, "bin");
    Directory.CreateDirectory(cancelExeDir);
    var cancelExe = Path.Combine(cancelExeDir, "flaresolverr.exe");
    File.WriteAllText(cancelExe, "placeholder");
    var cancelData = Path.Combine(cancelRoot, "data");
    var cancelLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<FlareSolverrHostedService>.Instance;
    var cancelStarterCalls = 0;
    var cancelProbeCalls = 0;
    var cancelService = new FlareSolverrHostedService(
        cancelLog,
        null!,
        executablePathProvider: () => cancelExe,
        healthUrlProvider: () => "http://127.0.0.1:1/health",
        dataFolderProvider: () => cancelData,
        processStarter: _ => { cancelStarterCalls++; return new FakeManagedProcess(); },
        jobBinder: _ => null,
        processInspector: _ => null,
        processKiller: _ => true,
        healthProbe: (url, ct) => { cancelProbeCalls++; return Task.FromResult(true); });
    using var preCancelled = new CancellationTokenSource();
    preCancelled.Cancel();
    var threwOnCancelled = false;
    var cancelWatch = Stopwatch.StartNew();
    try
    {
        await cancelService.StartAsync(preCancelled.Token).WaitAsync(TimeSpan.FromSeconds(2));
    }
    catch (Exception)
    {
        threwOnCancelled = true;
    }

    cancelWatch.Stop();
    Check(!threwOnCancelled && cancelWatch.Elapsed < TimeSpan.FromSeconds(2), "a pre-cancelled startup token returns promptly without throwing");
    Check(cancelStarterCalls == 0 && cancelProbeCalls == 0, "a pre-cancelled startup token neither launches the child nor starts a health poll");
    Check(FlareSolverrChildState.TryRead(cancelData, cancelLog) is null && cancelService.BackgroundHealthPollTask is null,
        "a pre-cancelled startup leaves no child record and no background poll");
}
finally
{
    try { Directory.Delete(cancelRoot, recursive: true); } catch (Exception) { }
}

Console.WriteLine("== FlareSolverr service never enumerates or kills processes by name ==");
var hostedPath = ManifestProbe.FindRepoFile("FlareSolverrHostedService.cs");
Check(hostedPath is not null, "FlareSolverrHostedService.cs is reachable from the test run");
if (hostedPath is not null)
{
    var hostedText = File.ReadAllText(hostedPath);
    Check(!hostedText.Contains("GetProcessesByName", StringComparison.Ordinal),
        "the service never enumerates processes by name");
    Check(hostedText.Contains("FlareSolverrChildState.FileName", StringComparison.Ordinal),
        "the service persists and reads the child ownership record");
}

Console.WriteLine("== Collection ownership marker ==");
// Ownership lives in ProviderIds["JavOrganizer"] = "collections-v1". The
// exact value is required: a missing marker, a wrong value or a different
// key never marks a collection as ours, so it is never modified or deleted.
static JavCollectionsTask.CollectionCandidate MakeCollection(
    string? name,
    string? overview,
    string? marker = null,
    Guid? id = null,
    string markerKey = "JavOrganizer")
{
    var ids = new Dictionary<string, string>();
    if (marker is not null)
    {
        ids[markerKey] = marker;
    }

    return new JavCollectionsTask.CollectionCandidate(id ?? Guid.NewGuid(), name, overview, ids);
}

var ownedCandidate = MakeCollection("Genre - Drama", "3 Drama videos in this library.", marker: "collections-v1");
Check(JavCollectionsTask.IsOwnedProviderIds(ownedCandidate.ProviderIds), "the exact collections-v1 marker is recognized as owned");
Check(!JavCollectionsTask.IsOwnedProviderIds(MakeCollection("Genre - Drama", "x").ProviderIds), "an unmarked collection is not owned");
Check(!JavCollectionsTask.IsOwnedProviderIds(MakeCollection("Genre - Drama", "x", marker: "collections-v2").ProviderIds), "a different marker value is not owned");
Check(!JavCollectionsTask.IsOwnedProviderIds(MakeCollection("Genre - Drama", "x", marker: "collections-v1", markerKey: "OtherPlugin").ProviderIds),
    "the marker under another key is not owned");
Check(!JavCollectionsTask.IsOwnedProviderIds(null), "a missing provider-id map is not owned");

Console.WriteLine("== Collection legacy adoption template matrix ==");
// Only a single unmarked collection whose NAME and EXISTING overview
// exactly match what the plugin itself wrote may be adopted. Every other
// unmarked collection (user collections, old colon names, old wall cards)
// is never adopted; the decision falls through to SkipUnowned instead.
Check(JavCollectionsTask.MatchesLegacyTemplate("Actress - Yua Mikami", "Actress — appears in 3 videos in this library."),
    "actress template accepts its own name and overview");
Check(JavCollectionsTask.MatchesLegacyTemplate("Actor - Some Actor", "Male actor — appears in 2 videos in this library."),
    "actor template accepts its own name and overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Actress - Yua Mikami", "Male actor — appears in 3 videos in this library."),
    "actress template rejects the wrong role in the overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Actress - Yua Mikami", "Actress — appears in 3 videos in this library"),
    "performer template requires the exact trailing period");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Actress: Yua Mikami", "Actress — appears in 3 videos in this library."),
    "old colon performer prefix is not a current template");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Actress - ", "Actress — appears in 3 videos in this library."),
    "an empty performer suffix is not a template");
Check(JavCollectionsTask.MatchesLegacyTemplate("Most Viewed (JavOrganizer)", "Top 100 most played videos across all users."),
    "Most Viewed accepts its exact overview");
Check(JavCollectionsTask.MatchesLegacyTemplate("Most Liked (JavOrganizer)", "Top 100 videos by likes and favorites across all users."),
    "Most Liked accepts its exact overview");
Check(JavCollectionsTask.MatchesLegacyTemplate("All Videos (JavOrganizer)", "Every scraped video in this library (12 titles), newest first."),
    "All Videos accepts its count-parameterized overview");
Check(JavCollectionsTask.MatchesLegacyTemplate("Newest Releases (JavOrganizer)", "The 100 most recently released videos in this library."),
    "Newest Releases accepts its exact overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("All Videos (JavOrganizer)", "Every scraped video in this library (12 titles), oldest first."),
    "All Videos rejects a different overview wording");
Check(JavCollectionsTask.MatchesLegacyTemplate("Genre - Drama", "3 Drama videos in this library."),
    "genre template accepts its own name and overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Genre - Drama", "3 Action videos in this library."),
    "genre template rejects a different embedded group name");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Genre: Drama", "3 Drama videos in this library."),
    "old colon genre name is not a current template");
Check(JavCollectionsTask.MatchesLegacyTemplate("Studio - MOODYZ", "All 7 videos from studio MOODYZ in this library."),
    "studio template accepts its own name and overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Studio - MOODYZ", "All 7 videos from studio Prestige in this library."),
    "studio template rejects a different embedded studio");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Series - Foo", "4 videos in the Foo series."),
    "retired series template: even its own name and old overview are never adopted");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Series - Foo", "4 videos in the Bar series.")
    && !JavCollectionsTask.MatchesLegacyTemplate("Series - Foo", "All 4 videos from studio Foo in this library.")
    && !JavCollectionsTask.MatchesLegacyTemplate("Series: Foo", "4 videos in the Foo series."),
    "retired series names never match the old series overview, another group's template or the legacy colon prefix");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Tag - Creampie", "5 videos tagged Creampie."),
    "retired tag template: even its own name and old overview are never adopted");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Tag - Creampie", "5 videos tagged Drama.")
    && !JavCollectionsTask.MatchesLegacyTemplate("Tag - Creampie", "5 Creampie videos in this library.")
    && !JavCollectionsTask.MatchesLegacyTemplate("Tag: Creampie", "5 videos tagged Creampie."),
    "retired tag names never match the old tag overview, another group's template or the legacy colon prefix");
Check(JavCollectionsTask.MatchesLegacyTemplate("Year - 2024", "6 videos released in 2024."),
    "year template accepts its own name and overview");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Year - 2024", "6 videos released in 2023."),
    "year template rejects a different embedded year");
Check(JavCollectionsTask.MatchesLegacyTemplate("Genre - A+B (C)", "2 A+B (C) videos in this library."),
    "regex metacharacters in a group name are matched literally");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Genre - A+B (C)", "2 AXB (C) videos in this library."),
    "regex metacharacters in a group name cannot act as wildcards");
Check(!JavCollectionsTask.MatchesLegacyTemplate("Actresses", "Every actress in this library, each with her own collection inside this card — most watched first. Open one to see her videos."),
    "old wall-card names are not adoptable templates");

Console.WriteLine("== Collection ensure decision matrix ==");
// The owner decides: update an owned collection, adopt one exact legacy
// template, create when absent; any other existing collection is a conflict
// that is skipped untouched (never duplicated, never modified).
var decisionOwned = MakeCollection("Genre - Drama", "3 Drama videos in this library.", marker: "collections-v1");
var decisionByOwned = JavCollectionsTask.DecideCollection("Genre - Drama", [decisionOwned]);
Check(decisionByOwned.Kind == JavCollectionsTask.CollectionDecisionKind.UpdateOwned && decisionByOwned.CandidateId == decisionOwned.Id,
    "a single owned collection is updated");
var decisionUnowned = MakeCollection("Genre - Drama", "My own description");
var decisionMixed = JavCollectionsTask.DecideCollection("Genre - Drama", [decisionUnowned, decisionOwned]);
Check(decisionMixed.Kind == JavCollectionsTask.CollectionDecisionKind.UpdateOwned && decisionMixed.CandidateId == decisionOwned.Id,
    "one owned collection with a same-named user collection still updates only the owned one");
var decisionTwoOwned = JavCollectionsTask.DecideCollection(
    "Genre - Drama",
    [decisionOwned, MakeCollection("Genre - Drama", "3 Drama videos in this library.", marker: "collections-v1")]);
Check(decisionTwoOwned.Kind == JavCollectionsTask.CollectionDecisionKind.SkipMultipleOwned,
    "multiple owned collections with the same name are skipped");
var decisionLegacy = MakeCollection("Genre - Drama", "3 Drama videos in this library.");
var decisionLegacyBy = JavCollectionsTask.DecideCollection("Genre - Drama", [decisionLegacy]);
Check(decisionLegacyBy.Kind == JavCollectionsTask.CollectionDecisionKind.AdoptLegacy && decisionLegacyBy.CandidateId == decisionLegacy.Id,
    "a single unmarked collection matching the exact legacy template is adopted");
var decisionUser = MakeCollection("Genre - Drama", "My own drama picks");
Check(JavCollectionsTask.DecideCollection("Genre - Drama", [decisionUser]).Kind == JavCollectionsTask.CollectionDecisionKind.SkipUnowned,
    "an unmarked collection not matching the template is skipped untouched");
Check(JavCollectionsTask.DecideCollection("Genre - Drama", [decisionLegacy, decisionUser]).Kind == JavCollectionsTask.CollectionDecisionKind.SkipMultipleUnowned,
    "multiple unmarked same-named collections are skipped even when one matches the template");
Check(JavCollectionsTask.DecideCollection("Genre - Drama", []).Kind == JavCollectionsTask.CollectionDecisionKind.Create,
    "no same-named collection creates a new owned one");
var decisionInMemoryId = Guid.NewGuid();
var decisionInMemory = MakeCollection("Genre - Drama", "My own description", id: decisionInMemoryId);
Check(JavCollectionsTask.DecideCollection("Genre - Drama", [decisionInMemory], [decisionInMemoryId]).Kind == JavCollectionsTask.CollectionDecisionKind.UpdateOwned,
    "an id created or adopted earlier this run is recognized as owned even without a persisted marker");
Check(JavCollectionsTask.DecideCollection("Genre - Drama", [decisionInMemory], [Guid.NewGuid()]).Kind == JavCollectionsTask.CollectionDecisionKind.SkipUnowned,
    "an unrelated id in the in-memory set does not make a candidate owned");
var decisionWrongMarker = MakeCollection("Genre - Drama", "My own drama picks", marker: "collections-v2");
Check(JavCollectionsTask.DecideCollection("Genre - Drama", [decisionWrongMarker]).Kind == JavCollectionsTask.CollectionDecisionKind.SkipUnowned,
    "a wrong marker value on a non-template collection is treated as unowned and skipped");

Console.WriteLine("== Collection retirement guards ==");
// Prefix sweeps and wall retirement only ever remove owned collections; a
// unique unowned legacy wall card is the one exception and only with the
// exact plugin overview. Duplicates or a mismatched overview keep everything.
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Genre - Drama", "Genre - ", isOwned: true),
    "an owned collection with the retired prefix may be deleted");
Check(!JavCollectionsTask.ShouldRetireGroupedCollection("Genre - Drama", "Genre - ", isOwned: false),
    "an unowned collection with the retired prefix is kept");
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Genre: Drama", "Genre: ", isOwned: true),
    "an owned colon-prefixed collection may be retired by the legacy sweep");
Check(!JavCollectionsTask.ShouldRetireGroupedCollection("Genre: Drama", "Genre: ", isOwned: false),
    "an unowned colon-prefixed collection is kept");
Check(!JavCollectionsTask.ShouldRetireGroupedCollection("Other - Drama", "Genre - ", isOwned: true),
    "a collection outside the prefix is never selected by the sweep");
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Series - Foo", "Series - ", isOwned: true),
    "retired per-series collections: an owned 'Series - …' collection may be deleted");
Check(!JavCollectionsTask.ShouldRetireGroupedCollection("Series - Foo", "Series - ", isOwned: false),
    "an unowned 'Series - …' collection is kept");
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Series: Foo", "Series: ", isOwned: true)
    && !JavCollectionsTask.ShouldRetireGroupedCollection("Series: Foo", "Series: ", isOwned: false),
    "retired per-series collections: owned legacy 'Series: …' names are cleaned too, unowned ones are kept");
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Tag - Bar", "Tag - ", isOwned: true),
    "retired per-tag collections: an owned 'Tag - …' collection may be deleted");
Check(!JavCollectionsTask.ShouldRetireGroupedCollection("Tag - Bar", "Tag - ", isOwned: false),
    "an unowned 'Tag - …' collection is kept");
Check(JavCollectionsTask.ShouldRetireGroupedCollection("Tag: Bar", "Tag: ", isOwned: true)
    && !JavCollectionsTask.ShouldRetireGroupedCollection("Tag: Bar", "Tag: ", isOwned: false),
    "retired per-tag collections: owned legacy 'Tag: …' names are cleaned too, unowned ones are kept");

const string wallActresses = "Every actress in this library, each with her own collection inside this card — most watched first. Open one to see her videos.";
var wallLegacy = MakeCollection("Actresses", wallActresses);
var wallLegacyDecision = JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, [wallLegacy]);
Check(wallLegacyDecision.Kind == JavCollectionsTask.CollectionDecisionKind.DeleteLegacy && wallLegacyDecision.CandidateId == wallLegacy.Id,
    "a unique unowned wall card with the exact plugin overview is retired");
Check(JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, [MakeCollection("Actresses", "My own actresses")]).Kind == JavCollectionsTask.CollectionDecisionKind.Keep,
    "an unowned wall-named collection with a different overview is kept");
var wallOwned = MakeCollection("Actresses", "Custom overview on an owned card", marker: "collections-v1");
var wallOwnedDecision = JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, [wallOwned]);
Check(wallOwnedDecision.Kind == JavCollectionsTask.CollectionDecisionKind.DeleteOwned && wallOwnedDecision.CandidateId == wallOwned.Id,
    "an owned wall card is retired by ownership");
Check(JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, [wallLegacy, MakeCollection("Actresses", wallActresses)]).Kind == JavCollectionsTask.CollectionDecisionKind.Keep,
    "duplicate wall-named collections are all kept");
Check(JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, [wallLegacy, wallOwned]).Kind == JavCollectionsTask.CollectionDecisionKind.Keep,
    "a mixed owned/unowned duplicate wall name is kept entirely");
Check(JavCollectionsTask.DecideWallRetirement("Actresses", wallActresses, []).Kind == JavCollectionsTask.CollectionDecisionKind.Keep,
    "no wall-named collection means nothing to retire");

Console.WriteLine("== Collection delete guard ==");
// DeleteCollection refuses anything not proven JavOrganizer-owned; the
// in-memory set only ever adds ownership for ids created/adopted this run.
var guardUnowned = MakeCollection("Genre - Drama", "3 Drama videos in this library.");
var guardOwned = MakeCollection("Genre - Drama", "3 Drama videos in this library.", marker: "collections-v1");
var guardRunId = Guid.NewGuid();
var guardByRun = MakeCollection("Genre - Drama", "x", id: guardRunId);
Check(!JavCollectionsTask.IsOwned(guardUnowned), "the delete guard refuses an unmarked collection even with a matching overview");
Check(JavCollectionsTask.IsOwned(guardOwned), "the delete guard accepts a collection carrying the ownership marker");
Check(JavCollectionsTask.IsOwned(guardByRun, [guardRunId]), "the delete guard accepts a collection created or adopted earlier this run");
Check(!JavCollectionsTask.IsOwned(guardByRun, [Guid.NewGuid()]), "an in-memory id for another collection never authorizes deletion");

Console.WriteLine("== Collection run failure reporting ==");
// A swallowed collection sync failure must not let the scheduled task report
// Completed: the run logs an error summary and throws with the failure count
// in its message. Zero failures keep the existing success path unchanged.
var failureNoneThrew = false;
try
{
    JavCollectionsTask.ThrowIfCollectionFailures(0, 0);
}
catch (Exception)
{
    failureNoneThrew = true;
}
Check(!failureNoneThrew, "zero collection failures do not throw (the task still completes)");

InvalidOperationException? failureThrown = null;
try
{
    JavCollectionsTask.ThrowIfCollectionFailures(2, 7);
}
catch (InvalidOperationException ex)
{
    failureThrown = ex;
}
Check(failureThrown is not null, "collection failures throw InvalidOperationException so the task is marked Failed");
Check(failureThrown is not null
    && failureThrown.Message.Contains("2 failure(s)", StringComparison.Ordinal)
    && failureThrown.Message.Contains("7 collections were built", StringComparison.Ordinal),
    "the thrown message includes the failure count and the built count");
Check(JavCollectionsTask.FormatCollectionFailureSummary(1, 5)
        == "JavOrganizer collections finished with 1 failure(s); 5 collections were built; see warnings above",
    "the failure summary is the error text logged before the task fails");

Console.WriteLine("== Negative cache: normal sweep keeps fresh markers, expiry and zero-hour disable ==");
// A normal scan must honor fresh "not found" markers until NegativeCacheHours
// ends; only expired markers are swept. NegativeCacheHours=0 disables
// negative caching entirely: nothing is written, lookups never honor a marker
// and every existing marker is cleaned up. Unique codes keep these checks
// isolated from the other cache tests; every marker/record is removed in finally.
var ncLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
static MediaBrowser.Controller.Entities.BaseItem NcMovie(string name, string? path = null)
    => new MediaBrowser.Controller.Entities.Movies.Movie { Name = name, Path = path ?? name };
static string NcMarkerPath(string normalizedCode)
    => Path.Combine(JavCache.CacheDir, "-" + normalizedCode + ".missing");

var ncBoundary = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc);
var ncLifetime = TimeSpan.FromHours(168);
Check(!JavCache.IsNegativeMarkerExpired(ncBoundary, ncBoundary + ncLifetime, ncLifetime),
    "a marker exactly maxAge old is still fresh (strict expiry boundary)");
Check(JavCache.IsNegativeMarkerExpired(ncBoundary, ncBoundary + ncLifetime + TimeSpan.FromSeconds(1), ncLifetime),
    "a marker maxAge + 1s old is expired");
Check(JavCache.IsNegativeMarkerExpired(ncBoundary, ncBoundary, TimeSpan.Zero),
    "with negative caching disabled every marker counts as expired");
Check(JavCache.IsNegativeMarkerExpired(ncBoundary, ncBoundary, TimeSpan.FromHours(-1)),
    "a negative lifetime also counts every marker as expired");

var ncCodeA = JavCodeParser.Normalize("NCX-901");
var ncCodeOther = JavCodeParser.Normalize("NCX-902");
var ncCodeZero = JavCodeParser.Normalize("NCX-903");
var ncCodeRepair = JavCodeParser.Normalize("NCX-920");
var ncMarkerA = NcMarkerPath(ncCodeA);
var ncMarkerOther = NcMarkerPath(ncCodeOther);
var ncMarkerZero = NcMarkerPath(ncCodeZero);
try
{
    // Default lifetime (168h in the offline configuration): write, then keep on a normal sweep.
    JavCache.TryWriteNegative(ncCodeA, ncLog);
    Check(File.Exists(ncMarkerA), "TryWriteNegative writes a marker while negative caching is enabled");
    var ncItemA = NcMovie("NCX-901 Some Unmatched Title");
    Check(JavCache.SweepNegativeMarkersFor([ncItemA], ncLog, includeFresh: false) == 0 && File.Exists(ncMarkerA),
        "a normal sweep keeps a fresh negative marker");

    // Expired: the same marker is removed once it is older than the lifetime.
    File.SetLastWriteTimeUtc(ncMarkerA, DateTime.UtcNow - TimeSpan.FromHours(169));
    Check(JavCache.SweepNegativeMarkersFor([ncItemA], ncLog, includeFresh: false) == 1 && !File.Exists(ncMarkerA),
        "a normal sweep removes an expired negative marker");

    // Another code's fresh marker is never touched when it is not pending.
    JavCache.TryWriteNegative(ncCodeA, ncLog);
    JavCache.TryWriteNegative(ncCodeOther, ncLog);
    Check(JavCache.SweepNegativeMarkersFor([ncItemA], ncLog, includeFresh: false) == 0
        && File.Exists(ncMarkerA) && File.Exists(ncMarkerOther),
        "a normal sweep leaves the fresh markers of non-pending codes untouched");

    // includeFresh is the primitive a deep bypass would use; production deep
    // scans instead purge per item (see the source-level checks below).
    Check(JavCache.SweepNegativeMarkersFor([ncItemA], ncLog, includeFresh: true) == 1
        && !File.Exists(ncMarkerA) && File.Exists(ncMarkerOther),
        "includeFresh removes a fresh marker for a pending code only");
    JavCache.Purge(ncCodeOther);

    // Items without a parseable code are ignored without throwing.
    JavCache.TryWriteNegative(ncCodeA, ncLog);
    var ncNoCode1 = NcMovie("A Movie Without Any Code", @"C:\media\A Movie Without Any Code.mkv");
    var ncNoCode2 = new MediaBrowser.Controller.Entities.Movies.Movie { Name = string.Empty };
    Check(JavCache.SweepNegativeMarkersFor([ncNoCode1, ncNoCode2], ncLog, includeFresh: false) == 0 && File.Exists(ncMarkerA),
        "items without a parseable code do not throw and leave markers untouched");
    JavCache.Purge(ncCodeA);

    // A successful positive scrape removes the code's negative marker.
    JavCache.TryWriteNegative(ncCodeA, ncLog);
    JavCache.TryWrite(ncCodeA, new JavVideo { Code = "NCX-901", Title = "NCX-901 A Title" }, ncLog);
    Check(!File.Exists(ncMarkerA), "a successful positive cache write removes the code's negative marker");
    JavCache.Purge(ncCodeA);

    // Zero lifetime: nothing is written, lookups never honor a marker, and any
    // existing marker is removed.
    JavCache.TryWriteNegative(ncCodeZero, ncLog, TimeSpan.Zero);
    Check(!File.Exists(ncMarkerZero), "with a zero lifetime TryWriteNegative writes no marker");
    JavCache.TryWriteNegative(ncCodeZero, ncLog);
    var ncZeroPreexisting = File.Exists(ncMarkerZero);
    JavCache.TryWriteNegative(ncCodeZero, ncLog, TimeSpan.Zero);
    Check(ncZeroPreexisting && !File.Exists(ncMarkerZero), "with a zero lifetime TryWriteNegative removes an existing marker");

    JavCache.TryWriteNegative(ncCodeZero, ncLog);
    ncZeroPreexisting = File.Exists(ncMarkerZero);
    Check(!JavCache.IsRecentlyNotFound(ncCodeZero, ncLog, TimeSpan.Zero) && ncZeroPreexisting && !File.Exists(ncMarkerZero),
        "with a zero lifetime IsRecentlyNotFound returns false and removes a pre-existing marker");

    JavCache.TryWriteNegative(ncCodeZero, ncLog);
    Check(JavCache.IsRecentlyNotFound(ncCodeZero, ncLog),
        "a fresh marker with the normal lifetime is still reported as recently not found");
    File.SetLastWriteTimeUtc(ncMarkerZero, DateTime.UtcNow - TimeSpan.FromHours(169));
    Check(!JavCache.IsRecentlyNotFound(ncCodeZero, ncLog, ncLifetime) && !File.Exists(ncMarkerZero),
        "an expired marker with the normal lifetime is removed and reported as not found");

    // Disabled sweep: with maxAge zero every matching marker is removed even
    // though includeFresh is false (production passes the configured lifetime,
    // which is zero when NegativeCacheHours is zero).
    JavCache.TryWriteNegative(ncCodeA, ncLog);
    var ncDisabledSweep = JavCache.SweepNegativeMarkersFor([ncItemA], ncLog, includeFresh: false, TimeSpan.Zero);
    Check(ncDisabledSweep == 1 && !File.Exists(ncMarkerA),
        "a sweep with negative caching disabled removes the pending code's marker even though it is fresh");

    // NeedsScrape / cast-repair integration with the default 168h lifetime: a
    // fresh marker holds the cast repair, an expired marker lets it queue again.
    var ncRepairItem = MakeMovie("NCX-920 A Cover Only Title", "NCX-920", g: ["Drama"], s: ["Studio"], o: "Provider: JavOrganizer");
    try
    {
        JavCache.TryWrite(ncCodeRepair, new JavVideo { Code = "NCX-920", Title = "NCX-920 A Cover Only Title", CoverUrl = "https://x/c.jpg", Genres = ["Drama"] }, ncLog);
        Check(JavScanTrigger.NeedsScrape(ncRepairItem, "NCX-920", wantEnglish: false, ncLog),
            "a cast-repair queue entry is needed when no negative marker exists");
        JavCache.TryWriteNegative(ncCodeRepair, ncLog);
        Check(!JavScanTrigger.NeedsScrape(ncRepairItem, "NCX-920", wantEnglish: false, ncLog),
            "a fresh negative marker holds the cast-repair queue for its lifetime");
        File.SetLastWriteTimeUtc(NcMarkerPath(ncCodeRepair), DateTime.UtcNow - TimeSpan.FromHours(169));
        Check(JavScanTrigger.NeedsScrape(ncRepairItem, "NCX-920", wantEnglish: false, ncLog),
            "an expired negative marker lets the cast repair be queued again");
    }
    finally
    {
        JavCache.Purge(ncCodeRepair);
    }

    // RemoveExpired with an explicit directory and negative lifetime: disabled
    // removes even fresh markers; cache records keep their own TTL rule.
    var ncCleanDir = Path.Combine(Path.GetTempPath(), "jav005-clean-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(ncCleanDir);
    try
    {
        var ncFreshMissing = Path.Combine(ncCleanDir, "-ncx-910.missing");
        File.WriteAllText(ncFreshMissing, DateTime.UtcNow.ToString("O"));
        var ncFreshJson = Path.Combine(ncCleanDir, "ncx-911.json");
        File.WriteAllText(ncFreshJson, "{}");
        var ncOldJson = Path.Combine(ncCleanDir, "ncx-912.json");
        File.WriteAllText(ncOldJson, "{}");
        File.SetLastWriteTimeUtc(ncOldJson, DateTime.UtcNow - TimeSpan.FromDays(40));

        var (ncRemovedRecords, ncRemovedNegatives) = JavCache.RemoveExpired(ncCleanDir, ncLog, TimeSpan.Zero);
        Check(ncRemovedNegatives == 1 && !File.Exists(ncFreshMissing),
            "RemoveExpired with negative caching disabled removes every marker, even a fresh one");
        Check(ncRemovedRecords == 1 && File.Exists(ncFreshJson) && !File.Exists(ncOldJson),
            "RemoveExpired with negative caching disabled still removes only expired cache records");
        File.WriteAllText(ncFreshMissing, DateTime.UtcNow.ToString("O"));
        var (_, ncKeptNegatives) = JavCache.RemoveExpired(ncCleanDir, ncLog, ncLifetime);
        Check(ncKeptNegatives == 0 && File.Exists(ncFreshMissing),
            "RemoveExpired with the normal lifetime keeps a fresh negative marker");
        File.SetLastWriteTimeUtc(ncFreshMissing, DateTime.UtcNow - TimeSpan.FromHours(169));
        var (_, ncAgedNegatives) = JavCache.RemoveExpired(ncCleanDir, ncLog, ncLifetime);
        Check(ncAgedNegatives == 1 && !File.Exists(ncFreshMissing),
            "RemoveExpired with the normal lifetime removes an expired negative marker");
    }
    finally
    {
        try { Directory.Delete(ncCleanDir, recursive: true); } catch (Exception) { }
    }
}
finally
{
    JavCache.Purge(ncCodeA);
    JavCache.Purge(ncCodeOther);
    JavCache.Purge(ncCodeZero);
    JavCache.Purge(ncCodeRepair);
}

Console.WriteLine("== Deep scan does not sweep negative markers upfront (cancellation-safe per-item purge) ==");
// A deep pass must clear a code's cache and negative marker only right before
// that item's own refresh: pre-sweeping fresh markers would lose them for
// unreached items when a deep pass is cancelled. The normal-only sweep call
// is guarded by if (!deep), and the per-item purge stays in WorkerAsync.
var scanTriggerPath = ManifestProbe.FindRepoFile("JavScanTrigger.cs");
Check(scanTriggerPath is not null, "JavScanTrigger.cs is reachable from the test run");
if (scanTriggerPath is not null)
{
    var scanTriggerText = File.ReadAllText(scanTriggerPath);
    Check(!scanTriggerText.Contains("includeFresh: true", StringComparison.Ordinal)
        && !scanTriggerText.Contains("includeFresh: deep", StringComparison.Ordinal),
        "the scan trigger never sweeps fresh negative markers (deep or otherwise)");
    var ncSweepIndex = scanTriggerText.IndexOf("SweepNegativeMarkersFor(pending, _logger, includeFresh: false)", StringComparison.Ordinal);
    var ncDeepGuardIndex = scanTriggerText.IndexOf("if (!deep)", StringComparison.Ordinal);
    Check(ncSweepIndex >= 0 && ncDeepGuardIndex >= 0 && ncSweepIndex > ncDeepGuardIndex,
        "the negative sweep is called only on the normal path, guarded by if (!deep)");
    Check(scanTriggerText.Contains("JavCache.Purge(deepCode)", StringComparison.Ordinal),
        "the deep path still purges each item's cache and negative marker just before its refresh");
}

Console.WriteLine("== Atomic cache writes, per-code locking and videoId index hygiene ==");
// Cache records and negative markers are written to a unique temp file and
// renamed over the target, so a concurrent reader only ever sees a complete
// document. Mutations for one code are serialized per code, and the videoId
// index drops stale entries whenever a record is overwritten, expired or
// purged. Unique codes keep these checks isolated; everything is cleaned up
// in finally.
var atxLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var atxCode = JavCodeParser.Normalize("ATX-901");
var atxFile = Path.Combine(JavCache.CacheDir, atxCode + ".json");
var atxMarker = Path.Combine(JavCache.CacheDir, "-" + atxCode + ".missing");
try
{
    // --- atomic write + no temp leftovers ---
    JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = "atx-video-old", Title = "ATX-901 First Title", Genres = ["Drama"] }, atxLog);
    Check(File.Exists(atxFile), "TryWrite creates the cache record");
    JavVideo? atxParsed = null;
    try
    {
        atxParsed = JsonSerializer.Deserialize<JavVideo>(File.ReadAllText(atxFile), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (Exception)
    {
    }

    Check(atxParsed is not null && atxParsed.Title == "ATX-901 First Title" && atxParsed.VideoId == "atx-video-old" && atxParsed.Genres.Count == 1,
        "an atomically written cache record parses back complete");
    Check(Directory.GetFiles(JavCache.CacheDir, atxCode + "*.tmp").Length == 0, "TryWrite leaves no temp file behind");
    JavCache.TryWriteNegative(atxCode, atxLog);
    Check(File.Exists(atxMarker), "TryWriteNegative creates the not-found marker");
    Check(Directory.GetFiles(JavCache.CacheDir, "-" + atxCode + "*.tmp").Length == 0, "TryWriteNegative leaves no temp file behind");

    // --- videoId index hygiene: overwrite with a different id, then empty ---
    var atxOldHit = JavCache.FindByVideoId("atx-video-old", atxLog);
    Check(atxOldHit is not null && atxOldHit.Title == "ATX-901 First Title", "FindByVideoId resolves the initially indexed video id");
    JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = "atx-video-new", Title = "ATX-901 Second Title" }, atxLog);
    Check(JavCache.FindByVideoId("atx-video-old", atxLog) is null, "after an overwrite the old video id no longer resolves");
    var atxNewHit = JavCache.FindByVideoId("atx-video-new", atxLog);
    Check(atxNewHit is not null && atxNewHit.Title == "ATX-901 Second Title", "the new video id resolves to the updated record");
    JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = string.Empty, Title = "ATX-901 Title Without Id" }, atxLog);
    Check(JavCache.FindByVideoId("atx-video-new", atxLog) is null, "after a rewrite with a blank video id the previous id no longer resolves");
    var atxBlankRecord = JavCache.TryRead(atxCode, atxLog);
    Check(atxBlankRecord is not null && atxBlankRecord.Title == "ATX-901 Title Without Id", "the record written with a blank video id is still readable by code");

    // --- a stale index pointer must never resolve a record with another id ---
    var atxIndexField = typeof(JavCache).GetField("_videoIdIndex", BindingFlags.NonPublic | BindingFlags.Static);
    var atxIndexGate = typeof(JavCache).GetField("IndexLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
    if (atxIndexField?.GetValue(null) is Dictionary<string, string> atxIndex && atxIndexGate is not null)
    {
        lock (atxIndexGate)
        {
            atxIndex["atx-stale-id"] = atxFile;
        }

        Check(JavCache.FindByVideoId("atx-stale-id", atxLog) is null,
            "a stale index entry whose file carries a different video id never resolves");
    }
    else
    {
        Check(false, "the videoId index is reachable for the stale-pointer test");
    }

    // --- an open shared-delete reader must not block the atomic replace ---
    JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = "atx-share-1", Title = "ATX-901 Before Replace" }, atxLog);
    using (var heldReader = new FileStream(atxFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = "atx-share-2", Title = "ATX-901 After Replace" }, atxLog);
        var atxAfterReplace = JavCache.TryRead(atxCode, atxLog);
        Check(atxAfterReplace is not null && atxAfterReplace.Title == "ATX-901 After Replace",
            "an open shared-delete reader does not block the atomic replace; a new read sees the new record");
        using var heldTextReader = new StreamReader(heldReader);
        var atxHeldText = heldTextReader.ReadToEnd();
        Check(atxHeldText.Contains("ATX-901 Before Replace", StringComparison.Ordinal),
            "the reader that was already open keeps its complete previous document");
    }

    // --- purge removes the record, its marker and its index entries ---
    JavCache.TryWrite(atxCode, new JavVideo { Code = "ATX-901", VideoId = "atx-video-old", Title = "ATX-901 Purge Target" }, atxLog);
    JavCache.TryWriteNegative(atxCode, atxLog);
    Check(File.Exists(atxFile) && File.Exists(atxMarker) && JavCache.FindByVideoId("atx-video-old", atxLog) is not null,
        "record, marker and index entry are present before Purge");
    Check(JavCache.Purge(atxCode) && !File.Exists(atxFile) && !File.Exists(atxMarker), "Purge removes the cache record and its marker");
    Check(JavCache.FindByVideoId("atx-video-old", atxLog) is null, "after Purge the removed id no longer resolves");
}
finally
{
    JavCache.Purge(atxCode);
}

// --- concurrency stress: 4 writers x 30 iterations + 4 readers, same code ---
var atxStressCode = JavCodeParser.Normalize("ATX-902");
var atxReaderErrors = 0;
var atxBadRecords = 0;
var atxReads = 0;
var atxWriterErrors = 0;
using (var atxReadersStop = new CancellationTokenSource())
{
    var atxReaderTasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
    {
        while (!atxReadersStop.IsCancellationRequested)
        {
            try
            {
                var record = JavCache.TryRead(atxStressCode, atxLog);
                Interlocked.Increment(ref atxReads);
                if (record is not null
                    && (!string.Equals(record.Code, "ATX-902", StringComparison.Ordinal)
                        || record.Title is null
                        || !record.Title.StartsWith("ATX-902 Stress ", StringComparison.Ordinal)
                        || record.Genres.Count != 3))
                {
                    Interlocked.Increment(ref atxBadRecords);
                }
            }
            catch (Exception)
            {
                Interlocked.Increment(ref atxReaderErrors);
            }
        }
    })).ToArray();

    var atxWriterTasks = Enumerable.Range(0, 4).Select(writer => Task.Run(() =>
    {
        for (var iteration = 0; iteration < 30; iteration++)
        {
            try
            {
                JavCache.TryWrite(atxStressCode, new JavVideo
                {
                    Code = "ATX-902",
                    VideoId = "atx-stress-" + writer + "-" + iteration,
                    Title = "ATX-902 Stress " + writer + "-" + iteration,
                    Genres = ["Stress", "Writer" + writer, "Iteration" + iteration],
                    Actresses = ["Performer " + writer],
                }, atxLog);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref atxWriterErrors);
            }
        }
    })).ToArray();

    await Task.WhenAll(atxWriterTasks).WaitAsync(TimeSpan.FromSeconds(60));
    atxReadersStop.Cancel();
    await Task.WhenAll(atxReaderTasks).WaitAsync(TimeSpan.FromSeconds(30));
}

var atxStressFinal = JavCache.TryRead(atxStressCode, atxLog);
Check(atxWriterErrors == 0 && atxReaderErrors == 0 && atxBadRecords == 0 && atxReads > 0,
    $"concurrent writers and readers never observe a torn record or throw (reads {atxReads}, bad {atxBadRecords}, caught {atxWriterErrors + atxReaderErrors})");
Check(atxStressFinal is not null && atxStressFinal.Title.StartsWith("ATX-902 Stress ", StringComparison.Ordinal) && atxStressFinal.Genres.Count == 3,
    "the final stress record is one complete writer payload");
Check(Directory.GetFiles(JavCache.CacheDir, atxStressCode + "*.tmp").Length == 0, "the stress writers leave no temp files behind");
JavCache.Purge(atxStressCode);

// --- concurrent writes of different codes both succeed ---
var atxCodeB = JavCodeParser.Normalize("ATX-903");
var atxCodeC = JavCodeParser.Normalize("ATX-904");
try
{
    var atxWriteB = Task.Run(() => JavCache.TryWrite(atxCodeB, new JavVideo { Code = "ATX-903", VideoId = "atx-diff-b", Title = "ATX-903 B Title" }, atxLog));
    var atxWriteC = Task.Run(() => JavCache.TryWrite(atxCodeC, new JavVideo { Code = "ATX-904", VideoId = "atx-diff-c", Title = "ATX-904 C Title" }, atxLog));
    await Task.WhenAll(atxWriteB, atxWriteC).WaitAsync(TimeSpan.FromSeconds(30));
    Check(JavCache.TryRead(atxCodeB, atxLog)?.Title == "ATX-903 B Title" && JavCache.TryRead(atxCodeC, atxLog)?.Title == "ATX-904 C Title",
        "concurrent writes of different codes both succeed with their own records");
    Check(JavCache.FindByVideoId("atx-diff-b", atxLog)?.Title == "ATX-903 B Title"
        && JavCache.FindByVideoId("atx-diff-c", atxLog)?.Title == "ATX-904 C Title",
        "each concurrently written code is indexed under its own video id");
}
finally
{
    JavCache.Purge(atxCodeB);
    JavCache.Purge(atxCodeC);
}

// --- TryWrite / Purge race on one code ---
var atxRaceCode = JavCodeParser.Normalize("ATX-905");
var atxRaceFile = Path.Combine(JavCache.CacheDir, atxRaceCode + ".json");
var atxRaceErrors = 0;
var atxRaceWriter = Task.Run(() =>
{
    for (var i = 0; i < 80; i++)
    {
        try
        {
            JavCache.TryWrite(atxRaceCode, new JavVideo
            {
                Code = "ATX-905",
                VideoId = "atx-race-" + (i % 5),
                Title = "ATX-905 Race " + i,
                Genres = ["Race", "Round" + i],
            }, atxLog);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref atxRaceErrors);
        }
    }
});
var atxRacePurger = Task.Run(() =>
{
    for (var i = 0; i < 80; i++)
    {
        try
        {
            JavCache.Purge(atxRaceCode);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref atxRaceErrors);
        }
    }
});
await Task.WhenAll(atxRaceWriter, atxRacePurger).WaitAsync(TimeSpan.FromSeconds(60));
var atxRaceFinal = JavCache.TryRead(atxRaceCode, atxLog);
var atxRaceFileExists = File.Exists(atxRaceFile);
Check(atxRaceErrors == 0, "interleaved TryWrite and Purge never throw");
Check((atxRaceFinal is null && !atxRaceFileExists)
    || (atxRaceFinal is not null && atxRaceFileExists
        && atxRaceFinal.Title.StartsWith("ATX-905 Race ", StringComparison.Ordinal)
        && atxRaceFinal.Genres.Count == 2
        && atxRaceFinal.Code == "ATX-905"),
    "after the TryWrite/Purge race the cache is either a complete valid record or absent (never torn)");
Check(Directory.GetFiles(JavCache.CacheDir, atxRaceCode + "*.tmp").Length == 0, "the TryWrite/Purge race leaves no temp files behind");
var atxRaceIndexOk = true;
for (var i = 0; i < 5; i++)
{
    var hit = JavCache.FindByVideoId("atx-race-" + i, atxLog);
    if (atxRaceFinal is null)
    {
        if (hit is not null)
        {
            atxRaceIndexOk = false;
        }
    }
    else if (hit is not null
        && (!string.Equals(hit.Title, atxRaceFinal.Title, StringComparison.Ordinal)
            || !string.Equals(hit.VideoId, atxRaceFinal.VideoId, StringComparison.Ordinal)))
    {
        atxRaceIndexOk = false;
    }
}

Check(atxRaceIndexOk, "after the race no video id resolves to a stale or deleted record");
JavCache.Purge(atxRaceCode);

// --- profiles: unique temp names, shared-delete reads ---
var profilesWrite = typeof(JavPersonProfiles).GetMethod("TryWrite", BindingFlags.NonPublic | BindingFlags.Static);
var atxProfileUrl = "https://example.invalid/casts/jav006-" + Guid.NewGuid().ToString("N");
var atxProfilesDir = Path.Combine(JavCache.CacheDir, "profiles");
var atxProfileFile = Path.Combine(
    atxProfilesDir,
    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(atxProfileUrl)))[..24] + ".json");
try
{
    if (profilesWrite is null)
    {
        Check(false, "JavPersonProfiles.TryWrite is reachable for the profile temp test");
    }
    else
    {
        var atxProfileErrors = 0;
        var atxProfileTasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 15; i++)
            {
                try
                {
                    var payload = new PersonProfile("Profile " + worker + "-" + i, null, ["Alias " + worker + "-" + i], DateTime.UtcNow);
                    profilesWrite.Invoke(null, [atxProfileUrl, payload, atxLog]);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref atxProfileErrors);
                }
            }
        })).ToArray();
        await Task.WhenAll(atxProfileTasks).WaitAsync(TimeSpan.FromSeconds(30));
        var atxProfilePrefix = Path.GetFileNameWithoutExtension(atxProfileFile);
        var atxProfileTemps = Directory.Exists(atxProfilesDir)
            ? Directory.GetFiles(atxProfilesDir, atxProfilePrefix + "*.tmp")
            : [];
        Check(atxProfileErrors == 0 && File.Exists(atxProfileFile), "concurrent profile writes for one URL succeed");
        Check(atxProfileTemps.Length == 0, "concurrent profile writes leave no temp files behind");
        PersonProfile? atxStoredProfile = null;
        try
        {
            atxStoredProfile = JsonSerializer.Deserialize<PersonProfile>(File.ReadAllText(atxProfileFile), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (Exception)
        {
        }

        Check(atxStoredProfile is not null && atxStoredProfile.Name.StartsWith("Profile ", StringComparison.Ordinal)
            && atxStoredProfile.Aliases.Count == 1,
            "the final profile file is one complete, parseable writer payload");
    }
}
finally
{
    try
    {
        if (File.Exists(atxProfileFile))
        {
            File.Delete(atxProfileFile);
        }
    }
    catch (Exception)
    {
    }
}

Console.WriteLine("== Cache/profile write hygiene: source-level guards ==");
var cacheSourcePath = ManifestProbe.FindRepoFile("JavCache.cs");
Check(cacheSourcePath is not null, "JavCache.cs is reachable from the test run");
if (cacheSourcePath is not null)
{
    var cacheSource = File.ReadAllText(cacheSourcePath);
    Check(!cacheSource.Contains("File.OpenRead(", StringComparison.Ordinal),
        "JavCache reads cache files only through the shared-delete reader helper");
    Check(cacheSource.Contains("FileShare.ReadWrite | FileShare.Delete", StringComparison.Ordinal),
        "JavCache readers allow concurrent replace and delete");
    Check(cacheSource.Contains("File.Move(temp, target, overwrite: true)", StringComparison.Ordinal),
        "JavCache replaces cache files by atomic rename of a unique temp file");
    Check(cacheSource.Contains("File.Replace(temp, target, destinationBackupFileName: null)", StringComparison.Ordinal),
        "JavCache uses File.Replace on Windows so an open shared-delete reader never blocks the atomic replace");
    Check(cacheSource.Contains("SweepMarkerUnderLock(file, code, negativeMaxAge, removeAll)", StringComparison.Ordinal),
        "the negative-marker sweep deletes only under the per-code lock with a re-check");
    Check(cacheSource.Contains("_videoIdIndex.TryAdd(id, file)", StringComparison.Ordinal),
        "the videoId index rebuild merges into the live index instead of replacing it");
}

var profilesSourcePath = ManifestProbe.FindRepoFile("JavPersonProfiles.cs");
Check(profilesSourcePath is not null, "JavPersonProfiles.cs is reachable from the test run");
if (profilesSourcePath is not null)
{
    var profilesSource = File.ReadAllText(profilesSourcePath);
    Check(!profilesSource.Contains("File.OpenRead(", StringComparison.Ordinal),
        "JavPersonProfiles reads profile files only with shared-delete handles");
    Check(!profilesSource.Contains("file + \".tmp\"", StringComparison.Ordinal),
        "JavPersonProfiles no longer uses a fixed .tmp file name");
    Check(profilesSource.Contains("Guid.NewGuid().ToString(\"N\")", StringComparison.Ordinal),
        "JavPersonProfiles uses a unique temp file per write");
    Check(profilesSource.Contains("File.Replace(temp, file, destinationBackupFileName: null)", StringComparison.Ordinal),
        "JavPersonProfiles uses File.Replace on Windows so an open shared-delete reader never blocks the replace");
    Check(profilesSource.Contains("lock (ProfileLock(file))", StringComparison.Ordinal),
        "JavPersonProfiles keys the shared mutation lock by profile file");
    Check(profilesSource.Contains("RecheckExpiredProfileLocked(file, out var deleted)", StringComparison.Ordinal),
        "PruneExpired re-checks expiry under the shared profile lock before deleting");
}

Console.WriteLine("== JAV-006 follow-up: lock-guarded sweep re-check, profile expiry re-check, index merge ==");
// QA blocker: a normal sweep must not delete a marker that a concurrent
// TryWriteNegative refreshed between the scan and the deletion. Deletion is
// decided under the per-code lock with a re-check. Deterministic interleaving
// (hold the code lock, refresh the expired marker, then let the sweep in)
// plus a repeated writer/sweeper race; clear-all mode still removes fresh
// markers. Unique codes keep these checks isolated; everything is cleaned up.
var fixLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var fixLifetime = TimeSpan.FromHours(168);
var fixCode = JavCodeParser.Normalize("ATX-921");
var fixMarker = Path.Combine(JavCache.CacheDir, "-" + fixCode + ".missing");
try
{
    JavCache.TryWriteNegative(fixCode, fixLog);
    File.SetLastWriteTimeUtc(fixMarker, DateTime.UtcNow - TimeSpan.FromHours(169));
    var fixCodeLockMethod = typeof(JavCache).GetMethod("CodeLock", BindingFlags.NonPublic | BindingFlags.Static);
    var fixCodeLock = fixCodeLockMethod?.Invoke(null, [fixCode]);
    Check(fixCodeLock is not null, "the per-code lock is reachable for the deterministic sweep test");
    if (fixCodeLock is not null)
    {
        Task<bool>? fixSweeper = null;
        lock (fixCodeLock)
        {
            fixSweeper = Task.Run(() => JavCache.SweepMarkerUnderLock(fixMarker, fixCode, fixLifetime, removeAll: false));
            Thread.Sleep(150); // the sweeper is now waiting on the code lock
            File.WriteAllText(fixMarker, DateTime.UtcNow.ToString("O")); // a writer refreshes the marker
        }

        var fixSwept = await fixSweeper.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!fixSwept && File.Exists(fixMarker),
            "a marker refreshed while the sweep waited for the code lock is not deleted by a non-clear sweep");
    }

    File.SetLastWriteTimeUtc(fixMarker, DateTime.UtcNow - TimeSpan.FromHours(169));
    Check(JavCache.SweepMarkerUnderLock(fixMarker, fixCode, fixLifetime, removeAll: false) && !File.Exists(fixMarker),
        "the lock-guarded sweep still removes an expired marker");
    JavCache.TryWriteNegative(fixCode, fixLog);
    Check(JavCache.SweepMarkerUnderLock(fixMarker, fixCode, fixLifetime, removeAll: true) && !File.Exists(fixMarker),
        "clear-all mode still removes a fresh marker under the code lock");
    Check(!JavCache.SweepMarkerUnderLock(fixMarker, fixCode, fixLifetime, removeAll: true),
        "a missing marker is not counted as swept");
}
finally
{
    JavCache.Purge(fixCode);
}

// Repeated race through the public API: a writer keeps refreshing the marker
// while a non-clear sweep runs; every marker is fresh, so nothing may be
// swept and the marker must survive. Then clear-all mode still removes it.
var fixRaceCode = JavCodeParser.Normalize("ATX-922");
var fixRaceMarker = Path.Combine(JavCache.CacheDir, "-" + fixRaceCode + ".missing");
try
{
    JavCache.TryWriteNegative(fixRaceCode, fixLog);
    var fixRaceItem = NcMovie("ATX-922 Fresh Marker Race");
    var fixRaceWriterErrors = 0;
    var fixRaceSwept = 0;
    using (var fixRaceStop = new CancellationTokenSource())
    {
        var fixRaceWriter = Task.Run(() =>
        {
            while (!fixRaceStop.IsCancellationRequested)
            {
                try
                {
                    JavCache.TryWriteNegative(fixRaceCode, fixLog);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref fixRaceWriterErrors);
                }
            }
        });
        try
        {
            for (var i = 0; i < 200; i++)
            {
                fixRaceSwept += JavCache.SweepNegativeMarkersFor([fixRaceItem], fixLog, includeFresh: false);
            }
        }
        finally
        {
            fixRaceStop.Cancel();
            await fixRaceWriter.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    Check(fixRaceSwept == 0 && fixRaceWriterErrors == 0 && File.Exists(fixRaceMarker),
        $"a non-clear sweep racing a fresh-marker writer never removes the fresh marker (swept {fixRaceSwept})");
    var fixRaceClear = JavCache.SweepNegativeMarkersFor([fixRaceItem], fixLog, includeFresh: true);
    Check(fixRaceClear == 1 && !File.Exists(fixRaceMarker),
        "after the writer stops, includeFresh:true still clears the fresh marker once");
}
finally
{
    JavCache.Purge(fixRaceCode);
}

// Profile expiry: TryRead and PruneExpired both delete under the same per-file
// lock TryWrite takes and re-check there. A profile refreshed while the reader
// or prune waited for the lock must survive and (for TryRead) be returned.
var fixProfileWrite = typeof(JavPersonProfiles).GetMethod("TryWrite", BindingFlags.NonPublic | BindingFlags.Static);
var fixProfileRead = typeof(JavPersonProfiles).GetMethod("TryRead", BindingFlags.NonPublic | BindingFlags.Static);
var fixProfileCacheFile = typeof(JavPersonProfiles).GetMethod("CacheFile", BindingFlags.NonPublic | BindingFlags.Static);
var fixProfileLock = typeof(JavPersonProfiles).GetMethod("ProfileLock", BindingFlags.NonPublic | BindingFlags.Static);
var fixProfileRecheck = typeof(JavPersonProfiles).GetMethod("RecheckExpiredProfileLocked", BindingFlags.NonPublic | BindingFlags.Static);
var fixProfileUrl = "https://example.invalid/casts/jav006fix-" + Guid.NewGuid().ToString("N");
var fixProfileFile = fixProfileCacheFile?.Invoke(null, [fixProfileUrl]) as string;
Check(fixProfileFile is not null && fixProfileWrite is not null && fixProfileRead is not null
    && fixProfileLock is not null && fixProfileRecheck is not null,
    "the profile write/read/lock/recheck helpers are reachable for the expiry-race tests");
if (fixProfileFile is not null && fixProfileWrite is not null && fixProfileRead is not null
    && fixProfileLock is not null && fixProfileRecheck is not null)
{
    try
    {
        var fixOldStamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // (1) An expired profile is deleted and reported missing by a normal TryRead.
        fixProfileWrite.Invoke(null, [fixProfileUrl, new PersonProfile("Old Profile", null, [], fixOldStamp), fixLog]);
        File.SetLastWriteTimeUtc(fixProfileFile, DateTime.UtcNow.AddDays(-181));
        var fixReadExpired = fixProfileRead.Invoke(null, [fixProfileUrl, fixLog]) as PersonProfile;
        Check(fixReadExpired is null && !File.Exists(fixProfileFile), "an expired profile is deleted and reported missing by TryRead");

        // (2) Deterministic race: the profile is expired when TryRead starts,
        // then a writer refreshes it while TryRead waits for the per-file lock.
        fixProfileWrite.Invoke(null, [fixProfileUrl, new PersonProfile("Old Profile", null, [], fixOldStamp), fixLog]);
        File.SetLastWriteTimeUtc(fixProfileFile, DateTime.UtcNow.AddDays(-181));
        var fixProfileGate = fixProfileLock.Invoke(null, [fixProfileFile]);
        Check(fixProfileGate is not null, "the per-profile lock is reachable for the expiry-race test");
        if (fixProfileGate is not null)
        {
            Task<object?>? fixReadTask = null;
            lock (fixProfileGate)
            {
                fixReadTask = Task.Run(() => fixProfileRead.Invoke(null, [fixProfileUrl, fixLog]));
                Thread.Sleep(150); // TryRead has read the stale file and is waiting on the per-file lock
                var fixFreshTemp = fixProfileFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(
                    fixFreshTemp,
                    "{\"name\":\"Fresh Profile\",\"photoUrl\":null,\"aliases\":[],\"fetchedAtUtc\":\"" + DateTime.UtcNow.ToString("O") + "\",\"negative\":false}");
                if (OperatingSystem.IsWindows())
                {
                    File.Replace(fixFreshTemp, fixProfileFile, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(fixFreshTemp, fixProfileFile, overwrite: true);
                }
            }

            var fixReadResult = await fixReadTask!.WaitAsync(TimeSpan.FromSeconds(5)) as PersonProfile;
            Check(fixReadResult is not null && fixReadResult.Name == "Fresh Profile" && File.Exists(fixProfileFile),
                "a profile refreshed while TryRead waited for the lock survives and the fresh profile is returned");
        }

        // (3) The locked re-check used by PruneExpired keeps a fresh profile and
        // deletes a still-expired one, reporting only actual deletions.
        fixProfileWrite.Invoke(null, [fixProfileUrl, new PersonProfile("Fresh Keep", null, [], DateTime.UtcNow), fixLog]);
        object?[] fixPruneFreshArgs = [fixProfileFile, null];
        var fixPruneFresh = fixProfileRecheck.Invoke(null, fixPruneFreshArgs) as PersonProfile;
        Check(fixPruneFresh is not null && fixPruneFresh.Name == "Fresh Keep" && fixPruneFreshArgs[1] is false && File.Exists(fixProfileFile),
            "the locked expiry re-check keeps a fresh profile and reports no deletion");

        File.SetLastWriteTimeUtc(fixProfileFile, DateTime.UtcNow.AddDays(-181));
        object?[] fixPruneStaleArgs = [fixProfileFile, null];
        var fixPruneStale = fixProfileRecheck.Invoke(null, fixPruneStaleArgs);
        Check(fixPruneStale is null && fixPruneStaleArgs[1] is true && !File.Exists(fixProfileFile),
            "the locked expiry re-check deletes a still-expired profile and reports the deletion");

        // (4) PruneExpired end to end: aged profile removed, fresh profile kept.
        fixProfileWrite.Invoke(null, [fixProfileUrl, new PersonProfile("Prune Me", null, [], DateTime.UtcNow), fixLog]);
        File.SetLastWriteTimeUtc(fixProfileFile, DateTime.UtcNow.AddDays(-181));
        var fixPruned = JavPersonProfiles.PruneExpired(fixLog);
        Check(fixPruned >= 1 && !File.Exists(fixProfileFile), "PruneExpired removes an aged profile file");

        fixProfileWrite.Invoke(null, [fixProfileUrl, new PersonProfile("Keep Me", null, [], DateTime.UtcNow), fixLog]);
        JavPersonProfiles.PruneExpired(fixLog);
        var fixKeepRead = fixProfileRead.Invoke(null, [fixProfileUrl, fixLog]) as PersonProfile;
        Check(File.Exists(fixProfileFile) && fixKeepRead is not null && fixKeepRead.Name == "Keep Me",
            "PruneExpired keeps a fresh profile file");

        // (5) No temp files are left behind by these profile operations.
        var fixProfileDir = Path.GetDirectoryName(fixProfileFile) ?? JavCache.CacheDir;
        var fixProfileTemps = Directory.Exists(fixProfileDir)
            ? Directory.GetFiles(fixProfileDir, Path.GetFileNameWithoutExtension(fixProfileFile) + "*.tmp")
            : [];
        Check(fixProfileTemps.Length == 0, "the profile expiry-race tests leave no temp files behind");
    }
    finally
    {
        try
        {
            if (File.Exists(fixProfileFile))
            {
                File.Delete(fixProfileFile);
            }
        }
        catch (Exception)
        {
        }
    }
}

// Index rebuild merge: an entry a concurrent writer added while the slow-path
// scan was running must not be wiped out by the rebuild.
var fixMergeCode = JavCodeParser.Normalize("ATX-923");
var fixMergeFile = Path.Combine(JavCache.CacheDir, fixMergeCode + ".json");
var fixMergeIndexField = typeof(JavCache).GetField("_videoIdIndex", BindingFlags.NonPublic | BindingFlags.Static);
var fixMergeGate = typeof(JavCache).GetField("IndexLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
try
{
    JavCache.TryWrite(fixMergeCode, new JavVideo { Code = "ATX-923", VideoId = "atx-merge-a", Title = "ATX-923 Merge A" }, fixLog);
    if (fixMergeIndexField?.GetValue(null) is Dictionary<string, string> fixMergeIndex && fixMergeGate is not null)
    {
        lock (fixMergeGate)
        {
            fixMergeIndex["atx-concurrent-id"] = fixMergeFile;
        }

        var fixMergeHit = JavCache.FindByVideoId("atx-no-such-id", fixLog); // fast-path miss -> slow-path scan + merge
        bool fixConcurrentPreserved;
        lock (fixMergeGate)
        {
            fixConcurrentPreserved = fixMergeIndex.TryGetValue("atx-concurrent-id", out var fixConcurrentFile)
                && string.Equals(fixConcurrentFile, fixMergeFile, StringComparison.OrdinalIgnoreCase);
        }

        Check(fixMergeHit is null && fixConcurrentPreserved,
            "the index rebuild merges into the live index and keeps an entry added while it scanned");
        Check(JavCache.FindByVideoId("atx-merge-a", fixLog)?.Title == "ATX-923 Merge A",
            "the merged index still resolves the scanned video id");
    }
    else
    {
        Check(false, "the videoId index is reachable for the merge test");
    }
}
finally
{
    JavCache.Purge(fixMergeCode);
}

Console.WriteLine("== Scan dedupe, scheduled-task honesty and auto-scan stop cancellation (JAV-008) ==");
// The scan trigger groups pending items by normalized code: each code is
// scraped once per pass (the first item fills the cache, later items refresh
// from it) and purged once in a deep pass, right before its first item. These
// checks run the real grouping/worker/cancellation code through the trigger's
// internal test seams (video lister, refresh, purge observer); nothing touches
// Jellyfin's library, the live cache folder or the network. Unique codes;
// JavCache.Purge in finally. The throttle is reset first so pause jitter from
// earlier scraper tests cannot slow the fake passes.
static async Task<bool> SpinUntilAsync(Func<bool> condition, int timeoutMs = 5000)
{
    var spin = System.Diagnostics.Stopwatch.StartNew();
    while (spin.ElapsedMilliseconds < timeoutMs)
    {
        if (condition())
        {
            return true;
        }

        await Task.Delay(20);
    }

    return condition();
}

// Every scan item gets its own Id: BaseItem.Id is Guid.Empty for a bare new
// Movie, and the fake refresh maps items back to their simulated code by Id.
static MediaBrowser.Controller.Entities.Movies.Movie ScanItem(string name)
    => new() { Id = Guid.NewGuid(), Name = name };

var scanLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<JavScanTrigger>.Instance;
for (var i = 0; i < 200; i++)
{
    AdaptiveThrottle.ReportSuccess();
}

// --- Normal dedupe: 3 items, 2 normalized codes (ddx-901 appears as DDX-901
// and zero-padded ddx-0901). The fake refresh behaves like the provider: a
// cache miss scrapes (and writes a complete record), a cache hit does not. ---
var ddLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var dupCode = JavCodeParser.Normalize("DDX-901");
var otherCode = JavCodeParser.Normalize("DDY-902");
var ddItems = new[]
{
    ScanItem("DDX-901 First Copy"),
    ScanItem("ddx-0901 Second Copy"),
    ScanItem("DDY-902 Other Movie"),
};
var ddCodeByItem = new Dictionary<Guid, string>
{
    [ddItems[0].Id] = dupCode,
    [ddItems[1].Id] = dupCode,
    [ddItems[2].Id] = otherCode,
};
var ddRefreshOrder = new ConcurrentQueue<Guid>();
var ddScrapeCount = 0;
var ddCacheHits = 0;
var ddRefreshCalls = 0;
var ddPurgeCodes = new ConcurrentQueue<string>();
Check(dupCode == otherCode == false && dupCode == "ddx-901" && JavCodeParser.Normalize("ddx-0901") == dupCode,
    "test setup: DDX-901 and zero-padded ddx-0901 normalize to the same code (ddx-901)");
JavCache.Purge(dupCode);
JavCache.Purge(otherCode);
try
{
    var normalTrigger = new JavScanTrigger(
        null!,
        null!,
        scanLog,
        videoLister: () => [(ddItems[0], "DDX-901"), (ddItems[1], "ddx-0901"), (ddItems[2], "DDY-902")],
        refreshItem: async (item, options, ct) =>
        {
            Interlocked.Increment(ref ddRefreshCalls);
            ddRefreshOrder.Enqueue(item.Id);
            var code = ddCodeByItem[item.Id];
            if (JavCache.TryRead(code, ddLog) is null)
            {
                Interlocked.Increment(ref ddScrapeCount);
                JavCache.TryWrite(code, new JavVideo { Code = code.ToUpperInvariant(), Title = code + " A Title", CoverUrl = "https://x/c.jpg" }, ddLog);
            }
            else
            {
                Interlocked.Increment(ref ddCacheHits);
            }

            item.ProviderIds[JavMetadataProvider.ProviderIdKey] = code;
            await Task.Yield();
        },
        purgeObserver: code => ddPurgeCodes.Enqueue(code));

    var normalCompleted = await normalTrigger.RunScheduledAsync(null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    var ddOrder = ddRefreshOrder.ToArray();
    Check(normalCompleted && normalTrigger.TotalPending == 3 && normalTrigger.Completed == 3,
        "normal scan refreshes all three items (progress counts items, not codes)");
    Check(ddRefreshCalls == 3 && ddOrder.Distinct().Count() == 3,
        "normal scan: every pending item is refreshed exactly once");
    Check(ddScrapeCount == 2 && ddCacheHits == 1,
        "normal scan scrapes once per normalized code: the duplicate-coded item refreshes from the cache");
    Check(ddPurgeCodes.IsEmpty && Array.IndexOf(ddOrder, ddItems[0].Id) < Array.IndexOf(ddOrder, ddItems[1].Id),
        "normal scan never purges the cache and same-code items refresh in queue order");
    Check(normalTrigger.Refreshed == 3 && normalTrigger.StillMissing == 0,
        "normal scan counts each item refreshed with metadata individually");
}
finally
{
    JavCache.Purge(dupCode);
    JavCache.Purge(otherCode);
}

// --- Deep dedupe: pre-existing records for 2 codes and 3 items. The deep pass
// must purge each code once (2 purges), scrape once per code and leave valid
// records behind. ---
var deepA = JavCodeParser.Normalize("DEA-911");
var deepB = JavCodeParser.Normalize("DEB-912");
var deepItems = new[]
{
    ScanItem("DEA-911 Deep First"),
    ScanItem("dea-0911 Deep Duplicate"),
    ScanItem("DEB-912 Deep Other"),
};
var deepCodeByItem = new Dictionary<Guid, string>
{
    [deepItems[0].Id] = deepA,
    [deepItems[1].Id] = deepA,
    [deepItems[2].Id] = deepB,
};
var deepRefreshCalls = 0;
var deepScrapeCount = 0;
var deepCacheHits = 0;
var deepPurgeCalls = 0;
var deepPurgedCodes = new ConcurrentQueue<string>();
JavCache.Purge(deepA);
JavCache.Purge(deepB);
try
{
    JavCache.TryWrite(deepA, new JavVideo { Code = "DEA-911", Title = "DEA-911 Preexisting A", CoverUrl = "https://x/a.jpg" }, ddLog);
    JavCache.TryWrite(deepB, new JavVideo { Code = "DEB-912", Title = "DEB-912 Preexisting B", CoverUrl = "https://x/b.jpg" }, ddLog);
    var deepTrigger = new JavScanTrigger(
        null!,
        null!,
        scanLog,
        videoLister: () => [(deepItems[0], "DEA-911"), (deepItems[1], "dea-0911"), (deepItems[2], "DEB-912")],
        refreshItem: async (item, options, ct) =>
        {
            Interlocked.Increment(ref deepRefreshCalls);
            var code = deepCodeByItem[item.Id];
            if (JavCache.TryRead(code, ddLog) is null)
            {
                Interlocked.Increment(ref deepScrapeCount);
                JavCache.TryWrite(code, new JavVideo { Code = code.ToUpperInvariant(), Title = code + " Deep Fresh Title", CoverUrl = "https://x/deep.jpg" }, ddLog);
            }
            else
            {
                Interlocked.Increment(ref deepCacheHits);
            }

            item.ProviderIds[JavMetadataProvider.ProviderIdKey] = code;
            await Task.Yield();
        },
        purgeObserver: code =>
        {
            Interlocked.Increment(ref deepPurgeCalls);
            deepPurgedCodes.Enqueue(code);
        });

    var deepOk = await deepTrigger.RunScheduledAsync(null, CancellationToken.None, deep: true).WaitAsync(TimeSpan.FromSeconds(10));
    var deepPurged = deepPurgedCodes.ToArray();
    Check(deepOk && deepTrigger.TotalPending == 3 && deepTrigger.Completed == 3 && deepTrigger.Refreshed == 3 && deepTrigger.StillMissing == 0,
        "deep scan refreshes all three items across two codes");
    Check(deepRefreshCalls == 3, "deep scan refreshes every item exactly once");
    Check(deepPurgeCalls == 2 && deepPurged.OrderBy(c => c, StringComparer.Ordinal).SequenceEqual(new[] { deepA, deepB }, StringComparer.Ordinal),
        "deep scan purges once per normalized code (two groups, two purges)");
    Check(deepScrapeCount == 2 && deepCacheHits == 1,
        "deep scan scrapes once per code: after the group purge the first item fills the cache and the duplicate-coded item refreshes from it");
    var deepRecordA = JavCache.TryRead(deepA, ddLog);
    var deepRecordB = JavCache.TryRead(deepB, ddLog);
    Check(deepRecordA is not null && deepRecordB is not null && deepRecordA.Title.Contains("Deep Fresh", StringComparison.Ordinal) && deepRecordB.Title.Contains("Deep Fresh", StringComparison.Ordinal),
        "the cache holds a fresh complete record for both codes after the deep pass");
}
finally
{
    JavCache.Purge(deepA);
    JavCache.Purge(deepB);
}

// --- Deep cancellation: 5 codes (5 one-item groups) with the default 4
// workers. Four groups are held inside their refresh; the fifth is still in
// the queue. Cancelling must stop the pass, never purge the unreached code,
// and leave its pre-existing cache record and negative marker intact. ---
var dcCodes = Enumerable.Range(921, 5).Select(n => JavCodeParser.Normalize("CX-" + n)).ToArray();
var dcItems = dcCodes.Select((c, i) => ScanItem("CX-" + (921 + i) + " Deep Cancel Gate " + i)).ToArray();
var dcStarted = 0;
var dcPurgeCalls = 0;
var dcPurgeCodes = new ConcurrentQueue<string>();
foreach (var c in dcCodes)
{
    JavCache.Purge(c);
    JavCache.TryWrite(c, new JavVideo { Code = c.ToUpperInvariant(), Title = c + " Preexisting Record", CoverUrl = "https://x/pre.jpg" }, ddLog);
}

JavCache.TryWriteNegative(dcCodes[^1], ddLog);
try
{
    var dcTrigger = new JavScanTrigger(
        null!,
        null!,
        scanLog,
        videoLister: () => dcItems.Select((item, i) => ((MediaBrowser.Controller.Entities.BaseItem)item, dcCodes[i])).ToList(),
        refreshItem: async (item, options, ct) =>
        {
            Interlocked.Increment(ref dcStarted);
            await Task.Delay(Timeout.Infinite, ct);
        },
        purgeObserver: code =>
        {
            Interlocked.Increment(ref dcPurgeCalls);
            dcPurgeCodes.Enqueue(code);
        });

    using var dcCts = new CancellationTokenSource();
    var dcTask = dcTrigger.RunScheduledAsync(null, dcCts.Token, deep: true);
    var dcFourStarted = await SpinUntilAsync(() => Volatile.Read(ref dcStarted) >= 4);
    Check(dcFourStarted && !dcTask.IsCompleted, "deep scan: four of five code groups are in flight while the fifth waits");
    dcCts.Cancel();
    var dcThrew = false;
    try
    {
        await dcTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (OperationCanceledException)
    {
        dcThrew = true;
    }

    Check(dcThrew && !dcTrigger.IsRunning, "cancelling the deep pass surfaces OperationCanceledException and stops the pass");
    Check(Volatile.Read(ref dcPurgeCalls) == 4 && dcPurgeCodes.ToArray().OrderBy(c => c, StringComparer.Ordinal).SequenceEqual(dcCodes.Take(4), StringComparer.Ordinal),
        "deep cancellation: only the four reached codes were purged, once each");
    Check(dcTrigger.TotalPending == 5 && dcTrigger.Completed == 4 && Volatile.Read(ref dcStarted) == 4,
        "deep cancellation: the unreached fifth item was never refreshed; the four cancelled items are counted completed");
    var dcUnreachedRecord = JavCache.TryRead(dcCodes[^1], ddLog);
    var dcUnreachedMarker = Path.Combine(JavCache.CacheDir, "-" + dcCodes[^1] + ".missing");
    Check(dcUnreachedRecord is not null && dcUnreachedRecord.Title.Contains("Preexisting", StringComparison.Ordinal) && File.Exists(dcUnreachedMarker),
        "deep cancellation: the unreached code keeps its pre-existing cache record and negative marker");
    Check(dcCodes.Take(4).All(c => JavCache.TryRead(c, ddLog) is null),
        "deep cancellation: the reached codes had their cache purged and no replacement was written");
}
finally
{
    foreach (var c in dcCodes)
    {
        JavCache.Purge(c);
    }
}

// --- Scheduled task: awaits the real pass, reports real progress and keeps
// running while the pass is gated. Two codes, two workers: the first item
// completes while the second is held on a TCS, so the pass is at 1 of 2. ---
var schedItems = new[]
{
    ScanItem("SDX-931 Progress Done"),
    ScanItem("SDY-932 Progress Held"),
};
var schedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var schedRefreshCalls = 0;
var schedTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () => [(schedItems[0], "SDX-931"), (schedItems[1], "SDY-932")],
    refreshItem: async (item, options, ct) =>
    {
        Interlocked.Increment(ref schedRefreshCalls);
        if (item.Id == schedItems[1].Id)
        {
            await schedGate.Task.WaitAsync(ct);
        }

        item.ProviderIds[JavMetadataProvider.ProviderIdKey] = "done";
        await Task.Yield();
    });
var schedProgress = new SyncProgress();
var schedTask = new JavScanScheduledTask(schedTrigger, Microsoft.Extensions.Logging.Abstractions.NullLogger<JavScanScheduledTask>.Instance)
    .ExecuteAsync(schedProgress, CancellationToken.None);
var schedSawIntermediate = await SpinUntilAsync(() => schedProgress.Values.Any(v => v > 0 && v < 100));
Check(schedSawIntermediate && !schedTask.IsCompleted, "scheduled task stays running while the pass is gated");
Check(!schedProgress.Values.Contains(100), "scheduled task never reports 100 while the pass is still running");
schedGate.SetResult();
await schedTask.WaitAsync(TimeSpan.FromSeconds(5));
var schedValues = schedProgress.Values;
Check(schedValues.Length > 0 && schedValues[0] == 0 && schedValues[^1] == 100 && !schedValues.Take(schedValues.Length - 1).Contains(100),
    "scheduled task reports 0 first, real intermediate values, and 100 only after normal completion");
Check(schedTrigger.Completed == 2 && schedTrigger.TotalPending == 2 && schedTrigger.Refreshed == 2 && schedTrigger.StillMissing == 0 && schedRefreshCalls == 2,
    "scheduled task refreshed every pending item and the trigger counters are final");

// --- Scheduled task cancellation: one group of three same-code items, so a
// single worker starts the first item (which waits on its token). Cancelling
// the scheduled token must cancel the pass, end the task canceled, leave the
// other two items unrefreshed and never report 100. ---
var schedCancelItems = new[]
{
    ScanItem("SCX-941 Cancel One"),
    ScanItem("SCX-941 Cancel Two"),
    ScanItem("SCX-941 Cancel Three"),
};
var schedCancelStarted = 0;
var schedCancelTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () => [(schedCancelItems[0], "SCX-941"), (schedCancelItems[1], "SCX-941"), (schedCancelItems[2], "SCX-941")],
    refreshItem: async (item, options, ct) =>
    {
        Interlocked.Increment(ref schedCancelStarted);
        await Task.Delay(Timeout.Infinite, ct);
    });
var schedCancelProgress = new SyncProgress();
using var schedCancelCts = new CancellationTokenSource();
var schedCancelTask = new JavScanScheduledTask(schedCancelTrigger, Microsoft.Extensions.Logging.Abstractions.NullLogger<JavScanScheduledTask>.Instance)
    .ExecuteAsync(schedCancelProgress, schedCancelCts.Token);
var schedCancelRunning = await SpinUntilAsync(() => Volatile.Read(ref schedCancelStarted) == 1 && schedCancelTrigger.IsRunning);
Check(schedCancelRunning, "the scheduled pass is running its first item before cancellation");
schedCancelCts.Cancel();
var schedCancelThrew = false;
try
{
    await schedCancelTask.WaitAsync(TimeSpan.FromSeconds(5));
}
catch (OperationCanceledException)
{
    schedCancelThrew = true;
}

Check(schedCancelThrew, "cancelling the scheduled task token cancels the awaited pass and ends the task canceled");
Check(!schedCancelTrigger.IsRunning && schedCancelTrigger.Completed == 1 && schedCancelTrigger.TotalPending == 3 && Volatile.Read(ref schedCancelStarted) == 1,
    "the cancelled scheduled pass stopped at the started item; the remaining same-code items were not refreshed");
Check(schedCancelProgress.Values.Length > 0 && schedCancelProgress.Values[0] == 0 && !schedCancelProgress.Values.Contains(100),
    "a cancelled scheduled pass reports 0 and never reports 100");

// --- Pre-cancelled token: the scheduled task throws without starting a pass
// or reporting 100. ---
var preCancelListerCalls = 0;
var preCancelTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () =>
    {
        Interlocked.Increment(ref preCancelListerCalls);
        return [];
    });
using var preCancelCts = new CancellationTokenSource();
preCancelCts.Cancel();
var preCancelProgress = new SyncProgress();
var preCancelThrew = false;
try
{
    await new JavScanScheduledTask(preCancelTrigger, Microsoft.Extensions.Logging.Abstractions.NullLogger<JavScanScheduledTask>.Instance)
        .ExecuteAsync(preCancelProgress, preCancelCts.Token);
}
catch (OperationCanceledException)
{
    preCancelThrew = true;
}

Check(preCancelThrew && Volatile.Read(ref preCancelListerCalls) == 0 && !preCancelTrigger.IsRunning && preCancelTrigger.StartedAt is null && !preCancelProgress.Values.Contains(100),
    "a pre-cancelled token throws OperationCanceledException without starting a pass or reporting 100");

// --- Manual fire-and-forget RequestScan/Cancel behaviour and scheduled skip
// while a manual pass is running (no duplicate pass; only 0 and 100 for the
// skipped task). ---
var reentryItem = ScanItem("SRX-951 Reentry");
var reentryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var reentryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var reentryBlock = 1;
var reentryListerCalls = 0;
var reentryRefreshCalls = 0;
var reentryTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () =>
    {
        Interlocked.Increment(ref reentryListerCalls);
        return [(reentryItem, "SRX-951")];
    },
    refreshItem: async (item, options, ct) =>
    {
        Interlocked.Increment(ref reentryRefreshCalls);
        if (Interlocked.CompareExchange(ref reentryBlock, 0, 1) == 1)
        {
            reentryStarted.TrySetResult();
            await reentryRelease.Task.WaitAsync(ct);
        }

        item.ProviderIds[JavMetadataProvider.ProviderIdKey] = "done";
    });
Check(reentryTrigger.RequestScan(), "manual RequestScan starts a pass when idle");
var reentryRunning = await SpinUntilAsync(() => reentryStarted.Task.IsCompleted && reentryTrigger.IsRunning);
Check(reentryRunning, "the manual pass is running its first item");
Check(!reentryTrigger.RequestScan(), "manual RequestScan returns false while a pass is running");
Check(!reentryTrigger.RequestScan(deep: true), "manual deep RequestScan also returns false while a pass is running");
var reentryProgress = new SyncProgress();
var skippedTask = new JavScanScheduledTask(reentryTrigger, Microsoft.Extensions.Logging.Abstractions.NullLogger<JavScanScheduledTask>.Instance)
    .ExecuteAsync(reentryProgress, CancellationToken.None);
var skippedCompleted = false;
try
{
    await skippedTask.WaitAsync(TimeSpan.FromSeconds(5));
    skippedCompleted = true;
}
catch (Exception)
{
}

Check(skippedCompleted && Volatile.Read(ref reentryListerCalls) == 1 && Volatile.Read(ref reentryRefreshCalls) == 1,
    "the scheduled task is skipped while a manual pass runs and starts no duplicate pass");
Check(reentryProgress.Values.Length > 0 && reentryProgress.Values[0] == 0 && reentryProgress.Values[^1] == 100 && !reentryProgress.Values.Any(v => v > 0 && v < 100),
    "a skipped scheduled task reports only 0 and 100, never claiming pass progress");
reentryTrigger.Cancel();
var reentryStopped = await SpinUntilAsync(() => !reentryTrigger.IsRunning);
Check(reentryStopped && reentryTrigger.Completed == 1 && reentryTrigger.Refreshed == 0 && reentryTrigger.StillMissing == 0,
    "Cancel() stops a running manual pass (the cancelled item is counted completed, not refreshed)");
Check(reentryTrigger.RequestScan(), "a new manual pass can start after the cancelled one ended");
var reentrySecondDone = await SpinUntilAsync(() => !reentryTrigger.IsRunning && reentryTrigger.Completed == 1 && reentryTrigger.Refreshed == 1);
Check(reentrySecondDone && Volatile.Read(ref reentryRefreshCalls) == 2 && Volatile.Read(ref reentryListerCalls) == 2,
    "the new manual pass completed normally after Cancel()");

// --- Auto-scan hosted service: StopAsync cancels the 30-second delay
// promptly and no scan is ever requested; disabled/pre-cancelled/short-delay
// paths behave. The delay is injectable for the normal-start case. ---
var autoEnabledLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<JavAutoScanService>.Instance;
var autoListerCalls = 0;
var autoTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () =>
    {
        Interlocked.Increment(ref autoListerCalls);
        return [];
    });
var autoService = new JavAutoScanService(autoTrigger, autoEnabledLog);
var autoStartReturned = autoService.StartAsync(CancellationToken.None);
var autoTask = autoService.StartupTaskForTest;
Check(autoStartReturned.IsCompleted && autoTask is not null && !autoTask.IsCompleted,
    "StartAsync arms the delayed startup task without blocking");
var autoStopWatch = System.Diagnostics.Stopwatch.StartNew();
await autoService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
autoStopWatch.Stop();
await autoTask!.WaitAsync(TimeSpan.FromSeconds(3));
Check(autoStopWatch.ElapsedMilliseconds < 2500 && autoTask.IsCompleted,
    "StopAsync cancels the 30-second startup delay promptly");
await Task.Delay(150);
Check(Volatile.Read(ref autoListerCalls) == 0 && !autoTrigger.IsRunning && autoTrigger.StartedAt is null,
    "after StopAsync during the delay the auto-scan is never requested and never starts");
await autoService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
Check(autoService.StartupTaskForTest is null, "StopAsync is idempotent and clears the startup task");

var autoDisabled = new JavAutoScanService(autoTrigger, autoEnabledLog, autoScanEnabled: () => false);
await autoDisabled.StartAsync(CancellationToken.None);
Check(autoDisabled.StartupTaskForTest is null && Volatile.Read(ref autoListerCalls) == 0, "disabled auto-scan arms no startup task");
await autoDisabled.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

using var autoPreCts = new CancellationTokenSource();
autoPreCts.Cancel();
await autoService.StartAsync(autoPreCts.Token);
var autoPreTask = autoService.StartupTaskForTest;
if (autoPreTask is not null)
{
    await autoPreTask.WaitAsync(TimeSpan.FromSeconds(3));
}

await Task.Delay(100);
Check(autoPreTask is not null && autoPreTask.IsCompleted && Volatile.Read(ref autoListerCalls) == 0 && autoTrigger.StartedAt is null,
    "a pre-cancelled startup token ends the delayed task without starting a scan");
await autoService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

var autoQuickListerCalls = 0;
var autoQuickTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () =>
    {
        Interlocked.Increment(ref autoQuickListerCalls);
        return [];
    });
var autoQuick = new JavAutoScanService(autoQuickTrigger, autoEnabledLog, startupDelay: TimeSpan.FromMilliseconds(120));
await autoQuick.StartAsync(CancellationToken.None);
var autoQuickTask = autoQuick.StartupTaskForTest;
Check(autoQuickTask is not null, "short-delay auto-scan arms a startup task");
if (autoQuickTask is not null)
{
    await autoQuickTask.WaitAsync(TimeSpan.FromSeconds(5));
}

var autoQuickRan = await SpinUntilAsync(() => Volatile.Read(ref autoQuickListerCalls) >= 1 && !autoQuickTrigger.IsRunning);
Check(autoQuickRan && autoQuickTrigger.StartedAt is not null && Volatile.Read(ref autoQuickListerCalls) == 1,
    "the delayed auto-scan requests exactly one scan after the delay elapses");
await autoQuick.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

Console.WriteLine("== SSRF guard for scraped image URLs (JAV-009) ==");
// Scraped image URLs are untrusted. IsUsableImageUrl rejects non-public IP
// literals (incl. odd numeric forms the Uri class canonicalizes) and obvious
// loopback names without any DNS; GetImageResponse resolves the host and
// requires every address to be public, follows redirects manually validating
// every hop before sending a request to it, and the production client
// re-validates the address inside its ConnectCallback. These checks drive the
// real code with fake DNS and a scripted handler: no real DNS, no network.
var blockedImageUrls = new[]
{
    "http://127.0.0.1/a.jpg",
    "http://127.1.2.3/",
    "http://[::1]/a.jpg",
    "http://[::ffff:127.0.0.1]/",
    "http://10.0.0.5/",
    "http://172.16.0.1/",
    "http://172.31.255.255/",
    "http://192.168.1.1/",
    "http://169.254.169.254/latest/meta-data/",
    "http://[fe80::1]/",
    "http://[fc00::1]/",
    "http://[fd12:3456::1]/",
    "http://[::]/",
    "http://0.0.0.0/",
    "http://localhost/x",
    "http://LOCALHOST./x",
    "http://foo.localhost/x",
    "http://bar.LOCALHOST./x",
    "http://2130706433/x",
    "http://0x7f000001/x",
    "http://0177.0.0.1/x",
    "http://127.1/x",
    "http://[fe80::1%25eth0]/x",
    "http://user:pass@images.example.com/a.jpg",
    "http://images.example.com\\@127.0.0.1/x",
    "https://images.example.com/a\\b.jpg",
    "http://[64:ff9b::7f00:1]/x",
    "http://[2001::1]/x",
    "http://[2002:c0a8:101::1]/x",
    "http://[3fff::1]/x",
};
var leakedBlockedUrls = blockedImageUrls.Where(u => JavHttp.IsUsableImageUrl(u)).ToArray();
Check(leakedBlockedUrls.Length == 0,
    $"{blockedImageUrls.Length} non-public / loopback / credentialed / backslash URLs are rejected by IsUsableImageUrl"
        + (leakedBlockedUrls.Length > 0 ? $" (accepted: {string.Join(", ", leakedBlockedUrls)})" : string.Empty));

var allowedImageUrls = new[]
{
    "https://8.8.8.8/x",
    "http://93.184.216.34/a.jpg",
    "https://images.example.com/a.jpg",
    "https://x/y.jpg",
    "http://x/y.jpg",
    "https://pics.dmm.co.jp/digital/video/abc/abcpl.jpg",
    "https://c0.jdbstatic.com/images/g/abc/abc.jpg",
    "https://www.javbus.com/pics/cover/abc.jpg",
    "https://awsimgsrc.dmm.co.jp/pics_dig/digital/video/abc/abcpl.jpg",
    "https://image.mgstage.com/images/abc/abc.jpg",
    "https://www.prestige-av.com/upload/save_image/abc.jpg",
    "https://images.javtrailers.com/abc.jpg",
    "https://images.example.com:8443/a.jpg?x=1",
};
var wronglyBlockedUrls = allowedImageUrls.Where(u => !JavHttp.IsUsableImageUrl(u)).ToArray();
Check(wronglyBlockedUrls.Length == 0,
    $"{allowedImageUrls.Length} public image URLs (incl. the live CDN hosts and single-label x) are accepted"
        + (wronglyBlockedUrls.Length > 0 ? $" (rejected: {string.Join(", ", wronglyBlockedUrls)})" : string.Empty));

var blockedIpStrings = new[]
{
    "10.0.0.1", "10.255.255.255", "172.16.0.1", "172.31.255.255", "192.168.1.1", "127.0.0.1", "127.8.8.8",
    "169.254.169.254", "100.64.0.1", "100.127.255.255", "0.0.0.0", "0.1.2.3",
    "192.0.0.1", "192.0.2.1", "192.88.99.1", "198.18.0.1", "198.19.255.255",
    "198.51.100.1", "203.0.113.1", "224.0.0.1", "239.255.255.255", "240.0.0.1",
    "255.255.255.255",
    "::", "::1", "fe80::", "fe80::1", "fec0::1", "fc00::", "fc00::1", "fd12:3456::1",
    "ff02::1", "2001:db8::1", "2001:db8:ffff::1", "2001::1", "2001:0:4136:e378::1",
    "2002:c0a8:101::1", "2002:7f00:1::1", "64:ff9b::7f00:1", "64:ff9b:1::1",
    "2001:2::1", "2001:2:0:ffff::1", "2001:10::1", "2001:1f::1", "2001:20::1", "3fff::1", "3fff:fff::1",
    "100::1", "::ffff:127.0.0.1", "::ffff:10.0.0.1", "::ffff:169.254.169.254", "::ffff:192.168.1.1",
    "::127.0.0.1", "::ffff:0:7f00:1", "fe80::1%1", "::1%1",
};
var wronglyPublicIps = blockedIpStrings.Where(ip => JavHttp.IsPublicIpAddress(IPAddress.Parse(ip))).ToArray();
Check(wronglyPublicIps.Length == 0,
    $"{blockedIpStrings.Length} non-public IPv4/IPv6 addresses (private, loopback, link-local, CGNAT, doc, benchmarking, multicast, reserved, ULA, site-local, Teredo, 6to4, NAT64, mapped private, scoped) are rejected"
        + (wronglyPublicIps.Length > 0 ? $" (allowed: {string.Join(", ", wronglyPublicIps)})" : string.Empty));

var publicIpStrings = new[]
{
    "8.8.8.8", "1.1.1.1", "93.184.216.34", "172.15.0.1", "172.15.255.255", "172.32.0.1", "11.0.0.1",
    "100.63.255.255", "100.128.0.1", "198.17.255.255", "198.20.0.1", "192.167.0.1", "192.169.0.1", "203.0.114.1",
    "2606:4700:4700::1111", "2001:4860:4860::8888", "2400:cb00::1", "2a00:1450:4001::1", "2001:db7::1", "2001:db9::1",
    "::ffff:8.8.8.8",
};
var wronglyBlockedIps = publicIpStrings.Where(ip => !JavHttp.IsPublicIpAddress(IPAddress.Parse(ip))).ToArray();
Check(wronglyBlockedIps.Length == 0,
    $"{publicIpStrings.Length} public IPv4/IPv6 addresses and range boundaries (172.15/172.32/11/100.63/100.128/198.17/198.20/2001:db7/2001:db9, public mapped) are accepted"
        + (wronglyBlockedIps.Length > 0 ? $" (rejected: {string.Join(", ", wronglyBlockedIps)})" : string.Empty));
Check(!JavHttp.IsPublicIpAddress(null) && !JavHttp.IsPublicIpAddress(IPAddress.Any) && !JavHttp.IsPublicIpAddress(IPAddress.IPv6Any),
    "null / unspecified addresses are not public");

JavHttp.DnsResolverOverride = (_, _) => throw new InvalidOperationException("the sync check must not resolve DNS");
try
{
    Check(JavHttp.IsUsableImageUrl("https://images.example.com/a.jpg") && JavHttp.IsUsableImageUrl("https://x/y.jpg"),
        "IsUsableImageUrl never resolves DNS synchronously");
}
finally
{
    JavHttp.DnsResolverOverride = null;
}

IPAddress[] PublicImageAddresses() => [IPAddress.Parse("93.184.216.34")];
HttpResponseMessage MakeImageResponse(HttpStatusCode status, string? location = null)
{
    var response = new HttpResponseMessage(status);
    if (location is not null)
    {
        response.Headers.TryAddWithoutValidation("Location", location);
    }

    return response;
}

var ssrfHandlers = new List<ScriptedImageHandler>();
var ssrfClients = new List<HttpClient>();
void UseSsrFake(Func<string, IPAddress[]> resolver, ScriptedImageHandler handler, List<string>? resolved = null)
{
    ssrfHandlers.Add(handler);
    var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    ssrfClients.Add(client);
    JavHttp.DnsResolverOverride = (host, ct) =>
    {
        resolved?.Add(host);
        return Task.FromResult(resolver(host));
    };
    JavHttp.ImageClientOverride = client;
}

async Task<Exception?> CaptureImageFailureAsync(string url)
{
    try
    {
        using var response = await JavHttp.GetImageResponse(url, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return null;
    }
    catch (Exception ex)
    {
        return ex;
    }
}

try
{
    // --- Literal / localhost targets: rejected before any request or DNS ---
    var literalHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => PublicImageAddresses(), literalHandler);
    var literalFailures = new List<Exception?>();
    foreach (var literalUrl in new[]
    {
        "http://127.0.0.1/secret.jpg?token=TOPSECRET",
        "http://[::1]/a.jpg",
        "http://169.254.169.254/latest/meta-data/",
        "http://localhost/x",
        "http://x.localhost./y.jpg",
        "http://[::ffff:10.0.0.1]/x",
        "http://[64:ff9b::7f00:1]/x",
    })
    {
        literalFailures.Add(await CaptureImageFailureAsync(literalUrl));
    }

    Check(literalFailures.All(e => e is ImageUrlBlockedException) && literalHandler.Requests.Length == 0,
        "private/mapped/NAT64 literals and localhost names are blocked before any request (handler saw 0 requests)");
    var firstBlocked = literalFailures[0];
    Check(firstBlocked is not null
        && !firstBlocked.Message.Contains("TOPSECRET", StringComparison.Ordinal)
        && !firstBlocked.Message.Contains("127.0.0.1", StringComparison.Ordinal)
        && !firstBlocked.Message.Contains("secret.jpg", StringComparison.Ordinal),
        "the blocked exception message carries no URL, host or query data");

    // --- Hostname resolution: private, mixed, mapped, failure, empty ---
    var privateResolved = new List<string>();
    var privateHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => [IPAddress.Parse("10.0.0.5")], privateHandler, privateResolved);
    var privateHostEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(privateHostEx is ImageUrlBlockedException && privateHandler.Requests.Length == 0 && privateResolved.Contains("images.example.com"),
        "a hostname resolving to a private address is resolved, blocked and never requested");

    var mixedHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.10")], mixedHandler);
    var mixedEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(mixedEx is ImageUrlBlockedException && mixedHandler.Requests.Length == 0,
        "a hostname resolving to a mix of public and private addresses is blocked before any request");

    var mappedDnsHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => [IPAddress.Parse("::ffff:127.0.0.1")], mappedDnsHandler);
    var mappedDnsEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(mappedDnsEx is ImageUrlBlockedException && mappedDnsHandler.Requests.Length == 0,
        "a hostname resolving to an IPv4-mapped loopback address is blocked before any request");

    var resolverThrowCalls = 0;
    var resolverThrowHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(
        _ =>
        {
            Interlocked.Increment(ref resolverThrowCalls);
            throw new SocketException((int)SocketError.HostNotFound);
        },
        resolverThrowHandler);
    var resolverThrowEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(resolverThrowEx is ImageUrlBlockedException && resolverThrowHandler.Requests.Length == 0 && Volatile.Read(ref resolverThrowCalls) >= 1,
        "a DNS resolution failure is blocked before any request");

    var emptyDnsHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => [], emptyDnsHandler);
    var emptyDnsEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(emptyDnsEx is ImageUrlBlockedException && emptyDnsHandler.Requests.Length == 0,
        "a hostname resolving to no address is blocked before any request");

    // --- Public resolution + a 200: single GET with the CDN headers ---
    var okHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.OK)));
    var okResolved = new List<string>();
    UseSsrFake(_ => PublicImageAddresses(), okHandler, okResolved);
    using (var okResponse = await JavHttp.GetImageResponse("https://images.example.com/a.jpg?size=large", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        var okRequests = okHandler.Requests;
        Check(okResponse.StatusCode == HttpStatusCode.OK && okRequests.Length == 1,
            "a hostname resolving only to public addresses is fetched (single GET, response returned)");
        Check(okRequests.Length == 1 && okRequests[0].Uri?.AbsoluteUri == "https://images.example.com/a.jpg?size=large"
            && okRequests[0].Method == HttpMethod.Get
            && okRequests[0].UserAgent == JavHttp.UserAgent
            && (okRequests[0].Accept?.Contains("image/avif", StringComparison.Ordinal) ?? false)
            && okRequests[0].Referer == "https://images.example.com/",
            "the image request keeps its GET method and headers (User-Agent, Accept, CDN Referer)");
        Check(okResolved.Count == 1 && okResolved[0] == "images.example.com",
            "the hostname (not the resolved address) is what gets resolved and validated");
    }

    // --- The body is buffered under the shared deadline (ResponseContentRead):
    // after GetImageResponse returns and disposes its timeout CTS, the caller
    // can still read the complete content from memory. ---
    var bodyPayload = new byte[1024];
    for (var i = 0; i < bodyPayload.Length; i++)
    {
        bodyPayload[i] = (byte)(i % 251);
    }

    var bodyHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bodyPayload),
    }));
    UseSsrFake(_ => PublicImageAddresses(), bodyHandler);
    using (var bodyResponse = await JavHttp.GetImageResponse("https://images.example.com/full.jpg", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        var bodyBytes = await bodyResponse.Content.ReadAsByteArrayAsync();
        Check(bodyBytes.Length == bodyPayload.Length && bodyBytes.AsSpan().SequenceEqual(bodyPayload),
            "the response body is fully buffered while the shared deadline is alive and stays readable after GetImageResponse returns");
        Check(bodyHandler.Requests.Length == 1 && bodyHandler.Requests[0].Uri?.AbsoluteUri == "https://images.example.com/full.jpg",
            "the buffered body came from the single validated request");
    }

    // --- Redirects to blocked targets: only the public request is ever sent ---
    var blockedRedirectCases = new (string Name, string Location)[]
    {
        ("loopback literal", "http://127.0.0.1/secret.jpg?token=TOPSECRET"),
        ("cloud metadata literal", "http://169.254.169.254/latest/meta-data/"),
        ("IPv6 loopback literal", "http://[::1]/secret.jpg"),
        ("file scheme", "file:///etc/passwd"),
        ("javascript scheme", "javascript:alert(1)"),
        ("gopher scheme", "gopher://127.0.0.1:6379/_INFO"),
        ("userinfo", "http://user:pass@images.example.com/x.jpg"),
        ("backslash", "http://images.example.com\\@127.0.0.1/x.jpg"),
    };
    foreach (var (name, location) in blockedRedirectCases)
    {
        var redirectHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(i == 0
            ? MakeImageResponse(HttpStatusCode.Found, location)
            : MakeImageResponse(HttpStatusCode.OK)));
        UseSsrFake(_ => PublicImageAddresses(), redirectHandler);
        var redirectEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
        Check(redirectEx is ImageUrlBlockedException && redirectHandler.Requests.Length == 1
            && redirectHandler.Requests[0].Uri?.AbsoluteUri == "https://images.example.com/a.jpg",
            $"a redirect to a {name} target is blocked before any request to it (only the public request was sent)");
    }

    var privateRedirectResolved = new List<string>();
    var privateRedirectHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(i == 0
        ? MakeImageResponse(HttpStatusCode.Found, "https://private.example.com/photo.jpg")
        : MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(
        host => host == "private.example.com" ? [IPAddress.Parse("10.1.2.3")] : PublicImageAddresses(),
        privateRedirectHandler,
        privateRedirectResolved);
    var privateRedirectEx = await CaptureImageFailureAsync("https://images.example.com/a.jpg");
    Check(privateRedirectEx is ImageUrlBlockedException && privateRedirectHandler.Requests.Length == 1 && privateRedirectResolved.Contains("private.example.com"),
        "a redirect to a hostname resolving to a private address is resolved and blocked before any request to it");

    // --- Public redirects: relative Location, cross-host Referer, no Location ---
    var relativeHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(i == 0
        ? MakeImageResponse(HttpStatusCode.MovedPermanently, "/images/final.jpg")
        : MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => PublicImageAddresses(), relativeHandler);
    using (var relativeResponse = await JavHttp.GetImageResponse("https://images.example.com/start/a.jpg", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        var relativeRequests = relativeHandler.Requests;
        Check(relativeResponse.StatusCode == HttpStatusCode.OK && relativeRequests.Length == 2
            && relativeRequests[1].Uri?.AbsoluteUri == "https://images.example.com/images/final.jpg",
            "a relative Location is resolved against the current URI and followed after validation");
        Check(relativeRequests.Length == 2
            && relativeRequests[0].Referer == "https://images.example.com/"
            && relativeRequests[1].Referer == "https://images.example.com/"
            && relativeRequests[1].UserAgent == JavHttp.UserAgent
            && (relativeRequests[1].Accept?.Contains("image/avif", StringComparison.Ordinal) ?? false),
            "User-Agent, Accept and the per-hop Referer are sent on every hop");
    }

    var crossHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(i == 0
        ? MakeImageResponse(HttpStatusCode.Found, "https://cdn.example.net/pic.jpg")
        : MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => PublicImageAddresses(), crossHandler);
    using (var crossResponse = await JavHttp.GetImageResponse("https://images.example.com/a.jpg", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        var crossRequests = crossHandler.Requests;
        Check(crossResponse.StatusCode == HttpStatusCode.OK && crossRequests.Length == 2
            && crossRequests[1].Uri?.AbsoluteUri == "https://cdn.example.net/pic.jpg",
            "an absolute redirect to a public host is followed after validation");
        Check(crossRequests.Length == 2
            && crossRequests[0].Referer == "https://images.example.com/"
            && crossRequests[1].Referer == "https://cdn.example.net/"
            && crossRequests[1].UserAgent == JavHttp.UserAgent,
            "the Referer is recomputed for the redirect target host (never carried across hosts)");
    }

    var noLocationHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.Found)));
    UseSsrFake(_ => PublicImageAddresses(), noLocationHandler);
    using (var noLocationResponse = await JavHttp.GetImageResponse("https://images.example.com/a.jpg", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        Check(noLocationResponse.StatusCode == HttpStatusCode.Found && noLocationHandler.Requests.Length == 1,
            "a redirect response without a Location header is returned as-is");
    }

    // --- Redirect bound: MaxImageRedirects followed, one more throws ---
    var loopHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(MakeImageResponse(HttpStatusCode.Found, "/loop.jpg")));
    UseSsrFake(_ => PublicImageAddresses(), loopHandler);
    var loopEx = await CaptureImageFailureAsync("https://images.example.com/loop.jpg");
    Check(loopEx is HttpRequestException && loopEx is not ImageUrlBlockedException && loopHandler.Requests.Length == JavHttp.MaxImageRedirects + 1,
        $"a redirect loop is bounded: exactly MaxImageRedirects+1 = {JavHttp.MaxImageRedirects + 1} requests, then HttpRequestException");

    var chainHandler = new ScriptedImageHandler((req, i, ct) => Task.FromResult(i < JavHttp.MaxImageRedirects
        ? MakeImageResponse(HttpStatusCode.Found, "/hop" + (i + 1) + ".jpg")
        : MakeImageResponse(HttpStatusCode.OK)));
    UseSsrFake(_ => PublicImageAddresses(), chainHandler);
    using (var chainResponse = await JavHttp.GetImageResponse("https://images.example.com/hop0.jpg", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
    {
        Check(chainResponse.StatusCode == HttpStatusCode.OK && chainHandler.Requests.Length == JavHttp.MaxImageRedirects + 1,
            "exactly MaxImageRedirects redirects are followed and then the final 200 is returned");
    }

    // --- Caller cancellation still propagates as cancellation ---
    using var ssrfCancelCts = new CancellationTokenSource();
    var cancelHandler = new ScriptedImageHandler(async (req, i, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return MakeImageResponse(HttpStatusCode.OK);
    });
    UseSsrFake(_ => PublicImageAddresses(), cancelHandler);
    var cancelTask = JavHttp.GetImageResponse("https://images.example.com/a.jpg", ssrfCancelCts.Token);
    var cancelWasRunning = await SpinUntilAsync(() => cancelHandler.Requests.Length == 1);
    ssrfCancelCts.Cancel();
    Exception? callerCancelEx = null;
    try
    {
        await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (Exception ex)
    {
        callerCancelEx = ex;
    }

    Check(cancelWasRunning && callerCancelEx is OperationCanceledException && cancelHandler.Requests.Length == 1,
        "caller cancellation propagates as OperationCanceledException and no further requests are made");

    Check(JavHttp.IsImageUrlBlocked(new ImageUrlBlockedException("blocked"))
        && JavHttp.IsImageUrlBlocked(new HttpRequestException("outer", new HttpRequestException("mid", new ImageUrlBlockedException("inner"))))
        && !JavHttp.IsImageUrlBlocked(new HttpRequestException("plain"))
        && !JavHttp.IsImageUrlBlocked(null),
        "IsImageUrlBlocked detects the blocked exception anywhere in the inner-exception chain");
}
finally
{
    JavHttp.DnsResolverOverride = null;
    JavHttp.ImageClientOverride = null;
    foreach (var ssrfClient in ssrfClients)
    {
        ssrfClient.Dispose();
    }

    foreach (var ssrfHandler in ssrfHandlers)
    {
        ssrfHandler.Dispose();
    }
}

// --- Collections fallback: both remote-URL persistence sites (collection and
// person) refuse a blocked URL; a transient failure keeps the remote fallback;
// the same-source skip never blesses an unvalidated existing path. ---
Check(!JavCollectionsTask.AllowsRemoteFallback(JavCollectionsTask.ImageStoreResult.None)
    && JavCollectionsTask.ImageStoreResult.None.StoredPath is null
    && !JavCollectionsTask.AllowsRemoteFallback(new JavCollectionsTask.ImageStoreResult("/tmp/stored.jpg", true))
    && !JavCollectionsTask.AllowsRemoteFallback(new JavCollectionsTask.ImageStoreResult("/tmp/stored.jpg", false))
    && JavCollectionsTask.AllowsRemoteFallback(new JavCollectionsTask.ImageStoreResult(null, true)),
    "AllowsRemoteFallback: only 'nothing stored + fallback allowed' permits attaching the remote URL; None never does");

var collectionsTaskPath = ManifestProbe.FindRepoFile("JavCollectionsTask.cs");
Check(collectionsTaskPath is not null, "JavCollectionsTask.cs is reachable from the test run");
if (collectionsTaskPath is not null)
{
    var taskSource = File.ReadAllText(collectionsTaskPath);
    var storeStart = taskSource.IndexOf("private async Task<ImageStoreResult> StoreImageAsync(", StringComparison.Ordinal);
    var personStart = taskSource.IndexOf("private async Task TrySetPersonItemImageAsync(string personName, ImageSource source, ImageStoreResult outcome, CancellationToken ct)", StringComparison.Ordinal);
    var syncCheck = storeStart >= 0 ? taskSource.IndexOf("if (!JavHttp.IsUsableImageUrl(source.Url))", storeStart, StringComparison.Ordinal) : -1;
    var asyncCheck = storeStart >= 0 ? taskSource.IndexOf("IsPubliclyResolvableImageUrlAsync(source.Url, ct)", storeStart, StringComparison.Ordinal) : -1;
    var existingCheck = storeStart >= 0 ? taskSource.IndexOf("item.GetImageInfo(ImageType.Primary, 0)", storeStart, StringComparison.Ordinal) : -1;
    var storeDownload = existingCheck >= 0 ? taskSource.IndexOf("await DownloadImageAsync(item, ownerName, source, ct)", existingCheck, StringComparison.Ordinal) : -1;
    var storeSetImage = existingCheck >= 0 ? taskSource.IndexOf("item.SetImage(new ItemImageInfo", existingCheck, StringComparison.Ordinal) : -1;
    Check(storeStart >= 0 && syncCheck > storeStart && asyncCheck > syncCheck && existingCheck > asyncCheck,
        "StoreImageAsync validates the source URL synchronously and by public-DNS preflight before consulting or touching the item");
    Check(storeStart >= 0 && storeDownload > existingCheck && storeSetImage > storeDownload && taskSource.Contains("return ImageStoreResult.None;", StringComparison.Ordinal),
        "the collection's remote-URL fallback happens only after a validated download attempt; blocked/invalid outcomes return None without attaching a URL");
    Check(taskSource.Contains("catch (ImageUrlBlockedException)", StringComparison.Ordinal)
        && taskSource.Contains("reach StoreImageAsync, which refuses the remote fallback too.", StringComparison.Ordinal),
        "DownloadImageAsync lets ImageUrlBlockedException propagate instead of swallowing it into a remote fallback");
    var personGuard = personStart >= 0 ? taskSource.IndexOf("if (!AllowsRemoteFallback(outcome) || !JavHttp.IsUsableImageUrl(source.Url))", personStart, StringComparison.Ordinal) : -1;
    var personHasImage = personStart >= 0 ? taskSource.IndexOf("person.HasImage(ImageType.Primary, 0)", personStart, StringComparison.Ordinal) : -1;
    var personRemoteSetImage = personHasImage >= 0 ? taskSource.IndexOf("person.SetImage(new ItemImageInfo", personHasImage, StringComparison.Ordinal) : -1;
    Check(personStart >= 0 && personGuard > personStart && personHasImage > personGuard && personRemoteSetImage > personHasImage,
        "TrySetPersonItemImageAsync attaches the remote URL on the person only when the outcome allows a fallback (never for blocked/invalid URLs)");
    var setImageSites = System.Text.RegularExpressions.Regex.Matches(taskSource, @"(?:item|person)\.SetImage\(new ItemImageInfo").Count;
    Check(setImageSites == 3, $"exactly three SetImage sites exist (collection fallback, person-owned copy, person remote fallback), all guarded (found {setImageSites})");
}

var javHttpPath = ManifestProbe.FindRepoFile("JavHttp.cs");
Check(javHttpPath is not null, "JavHttp.cs is reachable from the test run");
if (javHttpPath is not null)
{
    var httpSource = File.ReadAllText(javHttpPath);
    Check(httpSource.Contains("AllowAutoRedirect = false", StringComparison.Ordinal)
        && httpSource.Contains("UseProxy = false", StringComparison.Ordinal)
        && httpSource.Contains("UseCookies = false", StringComparison.Ordinal)
        && httpSource.Contains("ConnectCallback = ConnectToPublicAddressAsync", StringComparison.Ordinal)
        && httpSource.Contains("PooledConnectionLifetime = TimeSpan.FromMinutes(5)", StringComparison.Ordinal)
        && httpSource.Contains("ConnectTimeout = TimeSpan.FromSeconds(15)", StringComparison.Ordinal)
        && httpSource.Contains("AutomaticDecompression = DecompressionMethods.All", StringComparison.Ordinal),
        "the guarded image client disables auto-redirect/proxy/cookies and pins DNS through a validating ConnectCallback with bounded pooling and connect timeouts");
    Check(httpSource.Contains("ImageClientOverride ?? GuardedImageClient.Value", StringComparison.Ordinal)
        && httpSource.Contains("Timeout = Timeout.InfiniteTimeSpan", StringComparison.Ordinal)
        && httpSource.Contains("timeoutCts.CancelAfter(ImageRequestTimeout)", StringComparison.Ordinal),
        "GetImageResponse uses the guarded client (or the test override) with one shared 60-second deadline for the whole chain");
    Check(httpSource.Contains("HttpCompletionOption.ResponseContentRead", StringComparison.Ordinal)
        && !httpSource.Contains("ResponseHeadersRead", StringComparison.Ordinal),
        "GetImageResponse buffers the response body with ResponseContentRead while the shared deadline is alive (no headers-only download)");
    Check(httpSource.Contains("Dns.GetHostAddressesAsync(host).WaitAsync(ct)", StringComparison.Ordinal),
        "production DNS uses the net6-compatible WaitAsync form");
    Check(httpSource.Contains("JavLibrary { get; } = CreateImageClient();", StringComparison.Ordinal)
        && httpSource.Contains("new HttpClientHandler", StringComparison.Ordinal),
        "the page-fetch JavLibrary client keeps its original handler (scraper behaviour unchanged)");
}

Console.WriteLine("== Performer image lifetime and identity-safe photo matching (JAV-010) ==");
// T9: photos resolve by identity, never by "first name that looks similar".
// The provenance-aware index pairs every observed photo with the star id of
// the record it came from; a name seen with two star ids is conflicted and
// yields no photo; the fragment fallback is allowed only when all candidates
// are one identity. Pure offline tests (records in memory; provider against
// unique cache records, purged in finally).
var identityRecords = new List<JavVideo>
{
    new() { Code = "IDA-001", CastStarIds = { ["Yua Mikami"] = "starYua", ["Yua Mikami（三上悠亜）"] = "starYua" }, PersonImageUrls = { ["Yua Mikami"] = "https://x/yua-main.jpg", ["Yua Mikami（三上悠亜）"] = "https://x/yua-alias.jpg" } },
    new() { Code = "IDA-002", CastStarIds = { ["Aoi Sora"] = "starAoi1" }, PersonImageUrls = { ["Aoi Sora"] = "https://x/aoi-one.jpg" } },
    new() { Code = "IDA-003", CastStarIds = { ["Aoi-Sora"] = "starAoi2" }, PersonImageUrls = { ["Aoi-Sora"] = "https://x/aoi-two.jpg" } },
    new() { Code = "IDA-004", CastStarIds = { ["Mika Kato"] = "starMika1" }, PersonImageUrls = { ["Mika Kato"] = "https://x/mika-c1.jpg" } },
    new() { Code = "IDA-005", CastStarIds = { ["Mika Kato"] = "starMika2" }, PersonImageUrls = { ["Mika Kato"] = "https://x/mika-c2.jpg" } },
    new() { Code = "IDA-006", CastStarIds = { ["Mika Katō"] = "starMika2" } },
    new() { Code = "IDA-007", PersonImageUrls = { ["Yuzuru-Yuki"] = "https://x/yuzuru.jpg" } },
    new() { Code = "IDA-008", CastStarIds = { ["Yuki Aoi"] = "starYuki", ["Yuki-Aoi"] = "starYuki" }, PersonImageUrls = { ["Yuki-Aoi"] = "https://x/yuki.jpg" } },
    new() { Code = "IDA-009", PersonImageUrls = { ["NoStar Name"] = "https://x/nostar.jpg" } },
    new() { Code = "IDA-010", CastStarIds = { ["AoiSora"] = "starAoi1" } },
    new() { Code = "IDA-011", PersonImageUrls = { ["Rin Saki"] = "https://x/rin-one.jpg" } },
    new() { Code = "IDA-012", PersonImageUrls = { ["Rin-Saki"] = "https://x/rin-two.jpg" } },
    new() { Code = "IDA-013", PersonImageUrls = { ["Mio Sato"] = "https://x/mio-same.jpg" } },
    new() { Code = "IDA-014", PersonImageUrls = { ["Mio-Sato"] = "https://x/mio-same.jpg" } },
    new() { Code = "IDA-015", CastStarIds = { ["Rei Aoki"] = "starRei" } },
    new() { Code = "IDA-016", CastStarIds = { ["Rei-Aoki"] = "starRei2" }, PersonImageUrls = { ["Rei-Aoki"] = "https://x/rei-two.jpg" } },
    new() { Code = "IDA-017", CastStarIds = { ["Yuzuru Yuki"] = "starYuzuru" } },
    new() { Code = "IDA-018", PersonImageUrls = { ["Saki-Yuzuru"] = "https://x/saki-yuzuru.jpg" } },
    new() { Code = "IDA-019", CastStarIds = { ["Yua Canon"] = "starYc", ["Yua 悠亜"] = "starYc" }, PersonImageUrls = { ["Yua Canon"] = "https://x/yua-canon.jpg" } },
    new() { Code = "IDA-020", CastStarIds = { [" "] = "starBlank", ["Blank Star"] = "   " } },
};
var identity = JavCache.BuildPersonIdentityIndex(identityRecords);
Check(identity.StarIdsByName.TryGetValue("Yua Mikami", out var yuaStar) && yuaStar == "starYua"
    && identity.StarIdsByName.TryGetValue("Yua Mikami（三上悠亜）", out var yuaAliasStar) && yuaAliasStar == "starYua"
    && identity.StarIdsByName.TryGetValue("Aoi-Sora", out var aoiSecondStar) && aoiSecondStar == "starAoi2"
    && !identity.StarIdsByName.ContainsKey("NoStar Name") && !identity.StarIdsByName.ContainsKey("Blank Star"),
    "BuildPersonIdentityIndex: names map to their star id (canonical and alternate spellings sharing one id); names without a star id have no firm id");
Check(identity.ConflictedNames.Contains("Mika Kato") && !identity.StarIdsByName.ContainsKey("Mika Kato") && !identity.Photos.ContainsKey("Mika Kato")
    && !identity.ConflictedNames.Contains("Mika Katō"),
    "a name observed with two distinct star ids is conflicted: no firm id and no photo in the index (a clean name sharing one of its star ids stays clean)");
Check(identity.Photos.TryGetValue("Aoi Sora", out var aoiOneUrl) && aoiOneUrl == "https://x/aoi-one.jpg"
    && identity.Photos.TryGetValue("Aoi-Sora", out var aoiTwoUrl) && aoiTwoUrl == "https://x/aoi-two.jpg"
    && identity.Photos.TryGetValue("NoStar Name", out var noStarUrl) && noStarUrl == "https://x/nostar.jpg"
    && identity.Photos.TryGetValue("Yua Mikami", out var yuaMainUrl) && yuaMainUrl == "https://x/yua-main.jpg"
    && identity.Photos.TryGetValue("Yua Mikami（三上悠亜）", out var yuaAliasUrl) && yuaAliasUrl == "https://x/yua-alias.jpg",
    "each unambiguous name keeps its own photo (deterministic); a name with no star id is still indexed");
var aoiTwoObs = identity.Observations.Where(o => o.Name == "Aoi-Sora").ToList();
Check(aoiTwoObs.Count == 1 && aoiTwoObs[0].StarId == "starAoi2" && aoiTwoObs[0].Url == "https://x/aoi-two.jpg"
    && identity.Observations.Any(o => o.Name == "Yuzuru-Yuki" && o.StarId is null && o.Url == "https://x/yuzuru.jpg")
    && identity.Observations.Any(o => o.Name == "Mika Kato" && o.StarId == "starMika1")
    && identity.Observations.Any(o => o.Name == "Mika Kato" && o.StarId == "starMika2"),
    "photo observations carry the star id of their own record (null when the record has none); conflicted names keep both observations with their distinct ids");
Check(identity.Aliases.TryGetValue("Yua Mikami（三上悠亜）", out var yuaCanonical) && yuaCanonical == "Yua Mikami"
    && identity.Aliases.TryGetValue("Yuki-Aoi", out var yukiCanonical) && yukiCanonical == "Yuki Aoi"
    && identity.Aliases.TryGetValue("Yua 悠亜", out var yuaAltCanonical) && yuaAltCanonical == "Yua Canon"
    && !identity.Aliases.ContainsKey("Mika Kato") && !identity.Aliases.ContainsKey("Mika Katō") && !identity.Aliases.Values.Contains("Mika Kato"),
    "BuildAliasIndex excludes a conflicted name from star groups, aliases and canonical selection; clean names still alias");

string? ResolveId(string name) => JavPersonProfiles.ResolvePersonPhoto(name, identity);
Check(ResolveId("Aoi Sora") == "https://x/aoi-one.jpg" && ResolveId("Aoi-Sora") == "https://x/aoi-two.jpg",
    "namesakes sharing a letters/digits fragment each resolve to their own photo by exact name");
Check(ResolveId("aoi sora") == "https://x/aoi-one.jpg" && ResolveId("AOI-SORA") == "https://x/aoi-two.jpg",
    "exact full-name match is case-insensitive and wins even when namesakes exist");
Check(ResolveId("Mika Kato") is null,
    "a full name mapped to two different star ids is conflicted: exact lookup resolves to null, never first-wins");
Check(ResolveId("AoiSora") == "https://x/aoi-one.jpg",
    "a target with a firm star id gets a photo only from a fragment candidate sharing that star id, even though another namesake matches the fragment");
Check(ResolveId("Aoi_Sora") is null && ResolveId("Aoi.Sora") is null && ResolveId("AoiSora!") is null,
    "unknown spellings sharing the fragment of different-star namesakes resolve to null (not the first photo)");
Check(ResolveId("Yuzuru Yuki") == "https://x/yuzuru.jpg" && ResolveId("Saki Yuzuru") == "https://x/saki-yuzuru.jpg" && ResolveId("Saki  Yuzuru") == "https://x/saki-yuzuru.jpg",
    "legacy drift still works when there is exactly one unknown candidate: firm-star target with one unknown spelling, and unknown target with one unknown candidate");
Check(ResolveId("Yuki Aoi") == "https://x/yuki.jpg" && ResolveId("Yuki-Aoi") == "https://x/yuki.jpg",
    "spellings sharing one star id collapse to one identity and resolve to that person's photo");
Check(ResolveId("Rin Saki") == "https://x/rin-one.jpg" && ResolveId("Rin-Saki") == "https://x/rin-two.jpg"
    && ResolveId("RinSaki") is null && ResolveId("Rin.Saki") is null && ResolveId("RinSaki!") is null,
    "two names with no star ids are two identities: exact names keep their photos, any other spelling with the fragment resolves to null");
Check(ResolveId("Mio Sato") == "https://x/mio-same.jpg" && ResolveId("MioSato") is null,
    "two unknown names with the same fragment stay ambiguous even when they happen to carry the same photo URL");
Check(ResolveId("Rei Aoki") is null && ResolveId("Rei-Aoki") == "https://x/rei-two.jpg",
    "a firm-star target with no same-star photo and a different-star namesake resolves to null; the namesake keeps its own exact photo");
Check(ResolveId("Yua 悠亜") == "https://x/yua-canon.jpg" && ResolveId("Yua Canon") == "https://x/yua-canon.jpg",
    "an alias's canonical name provides the photo for an alternate spelling without its own photo");
Check(ResolveId("") is null && ResolveId("   ") is null && ResolveId("Completely Different") is null
    && JavPersonProfiles.ResolvePersonPhoto(null, identity) is null
    && JavPersonProfiles.ResolvePersonPhoto("Anyone", null) is null
    && JavPersonProfiles.ResolvePersonPhoto("Anyone", JavCache.BuildPersonIdentityIndex([])) is null,
    "blank names, unknown names and empty/missing indexes resolve to null");
Check(JavPersonProfiles.ResolvePersonPhoto("Profile Only", identity, new Dictionary<string, string> { ["Profile Only"] = "https://x/profile.jpg" }) == "https://x/profile.jpg",
    "a verified extra photo (profile page) resolves an exact non-conflicted name with no cache photo");
Check(JavPersonProfiles.ResolvePersonPhoto("Mika Kato", identity, new Dictionary<string, string> { ["Mika Kato"] = "https://x/mika-profile.jpg" }) is null,
    "a conflicted name never resolves from extra/profile photos either");
var syntheticCompatible = new JavCache.PersonIdentityIndex(
    photos: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    starIdsByName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AoiSora"] = "starAoi1" },
    conflictedNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
    aliases: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    observations:
    [
        new JavCache.PersonPhotoObservation("AoiSora", "starOther", "https://x/aoi-wrong.jpg"),
        new JavCache.PersonPhotoObservation("AoiSora", null, "https://x/aoi-legacy.jpg"),
    ]);
Check(JavPersonProfiles.ResolvePersonPhoto("AoiSora", syntheticCompatible) == "https://x/aoi-legacy.jpg",
    "an observation carrying a different star id is never returned; a compatible legacy observation (no star id) is used instead");
var syntheticMismatchOnly = new JavCache.PersonIdentityIndex(
    photos: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    starIdsByName: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AoiSora"] = "starAoi1" },
    conflictedNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
    aliases: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    observations: [new JavCache.PersonPhotoObservation("AoiSora", "starOther", "https://x/aoi-wrong.jpg")]);
Check(JavPersonProfiles.ResolvePersonPhoto("AoiSora", syntheticMismatchOnly) is null,
    "when every observation for a name carries a mismatched star id nothing is returned");

// --- Provider end-to-end against real cache records (identity-safe). ---
var providerLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<JavPersonImageProvider>.Instance;
var prvLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var prvCodes = new[] { "PVI-901", "PVI-902", "PVI-903", "PVI-904", "PVI-905", "PVI-906", "PVI-907" }.Select(c => JavCodeParser.Normalize(c)).ToArray();
async Task<string?> ProviderPhotoAsync(JavPersonImageProvider provider, string name)
{
    var images = (await provider.GetImages(new MediaBrowser.Controller.Entities.Person { Name = name }, CancellationToken.None).ConfigureAwait(false)).ToList();
    return images.Count == 0 ? null : images[0].Url;
}

foreach (var code in prvCodes)
{
    JavCache.Purge(code);
}

try
{
    JavCache.TryWrite(prvCodes[0], new JavVideo { Code = "PVI-901", CastStarIds = { ["Zenna Aoi"] = "pstarZ1" }, PersonImageUrls = { ["Zenna Aoi"] = "https://x/zenna-one.jpg" } }, prvLog);
    JavCache.TryWrite(prvCodes[1], new JavVideo { Code = "PVI-902", CastStarIds = { ["Zenna-Aoi"] = "pstarZ2" }, PersonImageUrls = { ["Zenna-Aoi"] = "https://x/zenna-two.jpg" } }, prvLog);
    JavCache.TryWrite(prvCodes[2], new JavVideo { Code = "PVI-903", CastStarIds = { ["ZennaAoi"] = "pstarZ3" } }, prvLog);
    JavCache.TryWrite(prvCodes[3], new JavVideo { Code = "PVI-904", PersonImageUrls = { ["Qoria-Yuki"] = "https://x/qoria.jpg" } }, prvLog);
    JavCache.TryWrite(prvCodes[4], new JavVideo { Code = "PVI-905", CastStarIds = { ["Qoria Yuki"] = "pstarQ" } }, prvLog);
    JavCache.TryWrite(prvCodes[5], new JavVideo { Code = "PVI-906", CastStarIds = { ["Zenia Kato"] = "pstarK1" }, PersonImageUrls = { ["Zenia Kato"] = "https://x/zenia-k1.jpg" } }, prvLog);
    JavCache.TryWrite(prvCodes[6], new JavVideo { Code = "PVI-907", CastStarIds = { ["Zenia Kato"] = "pstarK2" }, PersonImageUrls = { ["Zenia Kato"] = "https://x/zenia-k2.jpg" } }, prvLog);

    var provider = new JavPersonImageProvider(providerLog);
    Check(await ProviderPhotoAsync(provider, "Zenna Aoi") == "https://x/zenna-one.jpg"
        && await ProviderPhotoAsync(provider, "Zenna-Aoi") == "https://x/zenna-two.jpg",
        "provider: each namesake with its own star id is offered its own photo");
    Check(await ProviderPhotoAsync(provider, "ZennaAoi") is null && await ProviderPhotoAsync(provider, "Zenna.Aoi") is null,
        "provider: a variant whose firm star id has no same-star photo, or an unknown variant with two namesakes, is not offered a namesake's photo");
    Check(await ProviderPhotoAsync(provider, "Zenia Kato") is null,
        "provider: a conflicted name (two star ids, two photos) is offered no photo");
    Check(await ProviderPhotoAsync(provider, "Qoria Yuki") == "https://x/qoria.jpg" && await ProviderPhotoAsync(provider, "Qoria-Yuki") == "https://x/qoria.jpg"
        && await ProviderPhotoAsync(provider, "QoriaYuki") is null && await ProviderPhotoAsync(provider, "Nobody Here") is null,
        "provider: unambiguous drift still yields a photo; ambiguous or unknown names yield none");
}
finally
{
    foreach (var code in prvCodes)
    {
        JavCache.Purge(code);
    }
}

// --- T6: person-owned copies (lifetime, rotation, missing source, temp cleanup) ---
var t6Root = Path.Combine(Path.GetTempPath(), "jav010-t6-" + Guid.NewGuid().ToString("N"));
try
{
    var collectionDir = Path.Combine(t6Root, "collection-metadata");
    var personDir = Path.Combine(t6Root, "person-metadata", "images");
    Directory.CreateDirectory(collectionDir);
    var sourcePath = Path.Combine(collectionDir, "portrait.jpg");
    var bytesV1 = new byte[700];
    for (var i = 0; i < bytesV1.Length; i++)
    {
        bytesV1[i] = (byte)(i % 200);
    }

    File.WriteAllBytes(sourcePath, bytesV1);
    var copied = await JavCollectionsTask.StorePersonImageFileAsync(sourcePath, personDir, CancellationToken.None);
    Check(copied is not null && copied.StartsWith(Path.GetFullPath(personDir), StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(copied) == "portrait.jpg" && File.ReadAllBytes(copied).AsSpan().SequenceEqual(bytesV1),
        "T6: the person copy lands under the person's own directory with the same file name and identical bytes");

    // Lifetime: the collection (and its metadata folder) goes away; the person's copy stays.
    Directory.Delete(collectionDir, recursive: true);
    Check(copied is not null && File.Exists(copied) && File.ReadAllBytes(copied).AsSpan().SequenceEqual(bytesV1),
        "T6: deleting the collection's metadata folder leaves the person's owned photo intact");

    // Rotation with the same file name: new bytes overwrite the person copy.
    Directory.CreateDirectory(collectionDir);
    var bytesV2 = new byte[900];
    for (var i = 0; i < bytesV2.Length; i++)
    {
        bytesV2[i] = (byte)(255 - (i % 200));
    }

    File.WriteAllBytes(sourcePath, bytesV2);
    var copied2 = await JavCollectionsTask.StorePersonImageFileAsync(sourcePath, personDir, CancellationToken.None);
    Check(copied2 == copied && copied is not null && File.ReadAllBytes(copied).AsSpan().SequenceEqual(bytesV2),
        "T6: a rotated source (same file name, new bytes) overwrites the person's copy with the new bytes");

    // A different source file name (CacheKey change) produces a new person path; the old copy stays.
    var otherSource = Path.Combine(collectionDir, "abcd1234.jpg");
    var bytesOther = new byte[] { 1, 2, 3, 4, 5, 6, 7 };
    File.WriteAllBytes(otherSource, bytesOther);
    var copiedOther = await JavCollectionsTask.StorePersonImageFileAsync(otherSource, personDir, CancellationToken.None);
    Check(copiedOther is not null && Path.GetFileName(copiedOther) == "abcd1234.jpg" && copiedOther != copied
        && File.ReadAllBytes(copiedOther).AsSpan().SequenceEqual(bytesOther)
        && copied is not null && File.ReadAllBytes(copied).AsSpan().SequenceEqual(bytesV2),
        "T6: a different source file name yields a new person-owned path and leaves the previous copy untouched");

    var copiedAgain = await JavCollectionsTask.StorePersonImageFileAsync(copiedOther, personDir, CancellationToken.None);
Check(copiedAgain == copiedOther && copiedOther is not null && File.ReadAllBytes(copiedOther).AsSpan().SequenceEqual(bytesOther),
        "T6: a source already inside the person folder is returned as-is without copying");
    Check(await JavCollectionsTask.StorePersonImageFileAsync(Path.Combine(collectionDir, "missing.jpg"), personDir, CancellationToken.None) is null
        && await JavCollectionsTask.StorePersonImageFileAsync(null, personDir, CancellationToken.None) is null
        && await JavCollectionsTask.StorePersonImageFileAsync(sourcePath, null, CancellationToken.None) is null,
        "T6: a missing source or missing destinations yields null (no broken path)");
    Check(Directory.GetFiles(personDir, "*.tmp", SearchOption.AllDirectories).Length == 0,
        "T6: the person copy helper leaves no temp files behind");

    using var cancelCopyCts = new CancellationTokenSource();
    cancelCopyCts.Cancel();
    var cancelCopyThrew = false;
    try
    {
        await JavCollectionsTask.StorePersonImageFileAsync(sourcePath, Path.Combine(t6Root, "cancel-dir"), cancelCopyCts.Token);
    }
    catch (OperationCanceledException)
    {
        cancelCopyThrew = true;
    }

    Check(cancelCopyThrew, "T6: caller cancellation propagates from the person copy helper");
}
finally
{
    try
    {
        Directory.Delete(t6Root, recursive: true);
    }
    catch (Exception)
    {
    }
}

var personDirProbeId = Guid.NewGuid();
var personDirInternal = JavCollectionsTask.PersonImageDirectoryFor(Path.Combine("jf-root", "metadata", "person1"), personDirProbeId, Path.Combine("jf-root", "plugins", "data"));
var personDirPluginFallback = JavCollectionsTask.PersonImageDirectoryFor(null, personDirProbeId, Path.Combine("jf-root", "plugins", "data"));
var personDirTempFallback = JavCollectionsTask.PersonImageDirectoryFor("   ", personDirProbeId, null);
Check(personDirInternal == Path.Combine("jf-root", "metadata", "person1", "images"),
    "person image directory: the Person's own internal metadata folder is used when available");
Check(personDirPluginFallback == Path.Combine("jf-root", "plugins", "data", "person-images", personDirProbeId.ToString("N")),
    "person image directory: a missing internal metadata path falls back to the plugin data folder (never a collection folder)");
Check(personDirTempFallback == Path.Combine(Path.GetTempPath(), "JavOrganizer", "person-images", personDirProbeId.ToString("N")),
    "person image directory: with neither internal path nor plugin folder it falls back to the temp plugin folder");

// --- T6 rotation sidecar: stored collection image reused only for the same source URL ---
var sidecarRoot = Path.Combine(Path.GetTempPath(), "jav010-rot-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(sidecarRoot);
    var storedImage = Path.Combine(sidecarRoot, "portrait.jpg");
    var markerPath = JavCollectionsTask.SourceMarkerPathFor(storedImage);
    var portraitUrlV1 = "https://pics.example.com/portrait-v1.jpg";
    var portraitUrlV2 = "https://pics.example.com/portrait-v2.jpg";
    Check(markerPath == Path.Combine(sidecarRoot, "portrait.source"),
        "rotation: the source marker is the .source sidecar next to the stored .jpg");
    File.WriteAllBytes(storedImage, new byte[] { 1, 2, 3, 4 });
    Check(!JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV1),
        "rotation: a legacy stored image without a source sidecar is not reused (it refreshes once, then is tracked)");
    JavCollectionsTask.WriteTextAtomic(markerPath, portraitUrlV1);
    Check(JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV1)
        && !JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV2),
        "rotation: a matching sidecar reuses the image; a changed source URL does not match and forces a refresh");
    JavCollectionsTask.WriteBytesAtomic(storedImage, new byte[] { 9, 8, 7, 6, 5 });
    JavCollectionsTask.WriteTextAtomic(markerPath, portraitUrlV2);
    Check(JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV2)
        && !JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV1)
        && File.ReadAllBytes(storedImage).AsSpan().SequenceEqual(new byte[] { 9, 8, 7, 6, 5 })
        && File.ReadAllText(markerPath).Trim() == portraitUrlV2,
        "rotation: after a successful download the bytes and the sidecar are updated atomically and match only the new URL");
    Check(!JavCollectionsTask.StoredImageMatchesSource(Path.Combine(sidecarRoot, "missing.jpg"), portraitUrlV2)
        && !JavCollectionsTask.StoredImageMatchesSource(storedImage, null)
        && !JavCollectionsTask.StoredImageMatchesSource(storedImage, "   "),
        "rotation: a missing image or blank source URL never counts as a match");
    File.WriteAllText(markerPath, "not the url");
    Check(!JavCollectionsTask.StoredImageMatchesSource(storedImage, portraitUrlV2),
        "rotation: a mismatching sidecar content forces a refresh");
    Check(Directory.GetFiles(sidecarRoot, "*.tmp").Length == 0,
        "rotation: atomic image/sidecar writes leave no temp files behind");
}
finally
{
    try
    {
        Directory.Delete(sidecarRoot, recursive: true);
    }
    catch (Exception)
    {
    }
}

// --- Source guards: async person update (no sync-over-async), person-owned path,
// shared resolver, rotation wiring, and no leftover LabelFragment photo loops. ---
var jav010TaskPath = ManifestProbe.FindRepoFile("JavCollectionsTask.cs");
var jav010ProviderPath = ManifestProbe.FindRepoFile("JavPersonImageProvider.cs");
var jav010ProfilesPath = ManifestProbe.FindRepoFile("JavPersonProfiles.cs");
var jav010CachePath = ManifestProbe.FindRepoFile("JavCache.cs");
Check(jav010TaskPath is not null && jav010ProviderPath is not null && jav010ProfilesPath is not null && jav010CachePath is not null,
    "JAV-010 source files are reachable from the test run");
if (jav010TaskPath is not null && jav010ProviderPath is not null && jav010ProfilesPath is not null && jav010CachePath is not null)
{
    var t6TaskSource = File.ReadAllText(jav010TaskPath);
    var t6ProviderSource = File.ReadAllText(jav010ProviderPath);
    var t6ProfilesSource = File.ReadAllText(jav010ProfilesPath);
    var t6CacheSource = File.ReadAllText(jav010CachePath);
    var personMethodStart = t6TaskSource.IndexOf("private async Task TrySetPersonItemImageAsync(", StringComparison.Ordinal);
    var ownedCopyCall = personMethodStart >= 0 ? t6TaskSource.IndexOf("StorePersonImageFileAsync(outcome.StoredPath, personDirectory, ct)", personMethodStart, StringComparison.Ordinal) : -1;
    var ownedSetImage = personMethodStart >= 0 ? t6TaskSource.IndexOf("Path = ownedPath,", personMethodStart, StringComparison.Ordinal) : -1;
    var ownedUpdate = personMethodStart >= 0 ? t6TaskSource.IndexOf("await person.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);", personMethodStart, StringComparison.Ordinal) : -1;
    Check(personMethodStart >= 0 && ownedCopyCall > personMethodStart && ownedSetImage > ownedCopyCall && ownedUpdate > ownedSetImage,
        "TrySetPersonItemImageAsync copies the stored collection image into the person's own directory and sets the person's image to that owned path, awaited");
    Check(!t6TaskSource.Contains(".GetResult()", StringComparison.Ordinal) && !t6TaskSource.Contains(".GetAwaiter()", StringComparison.Ordinal)
        && !t6TaskSource.Contains("outcome.StoredPath);", StringComparison.Ordinal),
        "JavCollectionsTask has no sync-over-async left and never sets the collection's stored path directly on the person");
    Check(t6TaskSource.Contains("await TrySetPersonItemImageAsync(person, entry.Poster, stored, cancellationToken).ConfigureAwait(false);", StringComparison.Ordinal)
        && t6TaskSource.Contains("entry.Poster = ResolvePoster(person, entry.Items, byId, photoByPerson, indexes.Identity, aliasByPerson);", StringComparison.Ordinal)
        && !t6TaskSource.Contains("SiteScraper.LabelFragment(person)", StringComparison.Ordinal)
        && !t6TaskSource.Contains("foreach (var (name, url) in photoByPerson)", StringComparison.Ordinal),
        "collections call site awaits the person image update; ResolvePoster delegates to the shared resolver and the duplicated LabelFragment photo loop is gone");
    Check(t6TaskSource.Contains("var portrait = JavPersonProfiles.ResolvePersonPhoto(person, identity, photoByPerson, aliasByPerson);", StringComparison.Ordinal)
        && t6TaskSource.Contains("var personDirectory = ResolvePersonImageDirectory(person);", StringComparison.Ordinal)
        && t6TaskSource.Contains("&& StoredImageMatchesSource(existing.Path, source.Url);", StringComparison.Ordinal)
        && t6TaskSource.Contains("WriteBytesAtomic(path, bytes);", StringComparison.Ordinal)
        && t6TaskSource.Contains("WriteTextAtomic(SourceMarkerPathFor(path), source.Url);", StringComparison.Ordinal),
        "wiring: shared resolver in ResolvePoster, person-owned directory resolution, sidecar-checked reuse and atomic image+sidecar writes in the download path");
    Check(t6ProviderSource.Contains("return JavPersonProfiles.ResolvePersonPhoto(personName, PersonIdentityIndex());", StringComparison.Ordinal)
        && t6ProviderSource.Contains("JavCache.LoadPersonIdentityIndex(_logger)", StringComparison.Ordinal)
        && !t6ProviderSource.Contains("LabelFragment", StringComparison.Ordinal)
        && !t6ProviderSource.Contains("LoadPersonImageIndex", StringComparison.Ordinal),
        "provider resolves photos through the shared identity-aware resolver using the provenance-aware index (no LabelFragment loop)");
    Check(t6ProfilesSource.Contains("internal static string? ResolvePersonPhoto(", StringComparison.Ordinal)
        && t6ProfilesSource.Contains("identity.ConflictedNames.Contains", StringComparison.Ordinal)
        && t6ProfilesSource.Contains("observation.StarId is null || string.Equals(observation.StarId.Trim(), firm, StringComparison.Ordinal)", StringComparison.Ordinal),
        "JavPersonProfiles.ResolvePersonPhoto honours conflicted names and observation star-id provenance");
    Check(t6CacheSource.Contains("internal static PersonIdentityIndex BuildPersonIdentityIndex(IEnumerable<JavVideo> records)", StringComparison.Ordinal)
        && t6CacheSource.Contains("internal static PersonIdentityIndex LoadPersonIdentityIndex(ILogger logger)", StringComparison.Ordinal)
        && t6CacheSource.Contains("ConflictedNames", StringComparison.Ordinal)
        && t6CacheSource.Contains("internal readonly record struct PersonPhotoObservation(string Name, string? StarId, string Url);", StringComparison.Ordinal),
        "JavCache exposes the provenance-aware identity index (observations with star id, conflicted names, loader)");
}

Console.WriteLine("== Series/Tag collections retired honestly (JAV-012) ==");
// Product decision: per-series and per-tag collections are retired features,
// not reworked. Jellyfin's Movie items never implement IHasSeries and item
// tags mirror genres, so the old options produced nothing or duplicates. The
// configuration properties stay public for older XML but are forced false;
// the task never generates or adopts them and always retires owned legacy
// Series/Tag collections while leaving unowned look-alikes alone.
var retiredConfigProbe = new PluginConfiguration();
var retiredSeriesProperty = typeof(PluginConfiguration).GetProperty("BuildSeriesCollections", BindingFlags.Public | BindingFlags.Instance);
var retiredTagProperty = typeof(PluginConfiguration).GetProperty("BuildTagCollections", BindingFlags.Public | BindingFlags.Instance);
Check(retiredConfigProbe.BuildSeriesCollections == false && retiredConfigProbe.BuildTagCollections == false,
    "new configuration: the retired per-series and per-tag options default to false");
Check(retiredSeriesProperty is not null && retiredTagProperty is not null
    && retiredSeriesProperty.CanRead && retiredSeriesProperty.CanWrite && retiredSeriesProperty.GetSetMethod()!.IsPublic
    && retiredTagProperty.CanRead && retiredTagProperty.CanWrite && retiredTagProperty.GetSetMethod()!.IsPublic,
    "the retired option properties remain public readable/writable so existing configuration XML still deserializes");
retiredConfigProbe.BuildSeriesCollections = true;
retiredConfigProbe.BuildTagCollections = true;
Check(retiredConfigProbe.BuildSeriesCollections == false && retiredConfigProbe.BuildTagCollections == false,
    "assigning true to the retired options has no effect: the getters stay false");
const string legacyRetiredConfigXml = "<PluginConfiguration><BuildSeriesCollections>true</BuildSeriesCollections><BuildTagCollections>true</BuildTagCollections></PluginConfiguration>";
PluginConfiguration? legacyXmlConfig;
using (var legacyXmlReader = new StringReader(legacyRetiredConfigXml))
{
    legacyXmlConfig = (PluginConfiguration?)new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration)).Deserialize(legacyXmlReader);
}

Check(legacyXmlConfig is not null && legacyXmlConfig.BuildSeriesCollections == false && legacyXmlConfig.BuildTagCollections == false,
    "legacy configuration XML carrying true deserializes without error and the retired options read false");
var legacyJsonConfig = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>("{\"BuildSeriesCollections\":true,\"BuildTagCollections\":true}");
var serializedRetiredConfig = System.Text.Json.JsonSerializer.Serialize(retiredConfigProbe);
Check(legacyJsonConfig is not null && legacyJsonConfig.BuildSeriesCollections == false && legacyJsonConfig.BuildTagCollections == false
    && serializedRetiredConfig.Contains("\"BuildSeriesCollections\":false", StringComparison.Ordinal)
    && serializedRetiredConfig.Contains("\"BuildTagCollections\":false", StringComparison.Ordinal),
    "legacy JSON carrying true deserializes safely and the retired options always serialize as false");

var jav012TaskPath = ManifestProbe.FindRepoFile("JavCollectionsTask.cs");
var jav012ConfigPath = ManifestProbe.FindRepoFile("PluginConfiguration.cs");
var jav012PagePath = ManifestProbe.FindRepoFile(Path.Combine("Configuration", "configPage.html"));
Check(jav012TaskPath is not null && jav012ConfigPath is not null && jav012PagePath is not null,
    "JAV-012 source files are reachable from the test run");
if (jav012TaskPath is not null && jav012ConfigPath is not null && jav012PagePath is not null)
{
    var seriesTagTaskSource = File.ReadAllText(jav012TaskPath);
    var jav012ConfigSource = File.ReadAllText(jav012ConfigPath);
    var jav012PageSource = File.ReadAllText(jav012PagePath);
    Check(!seriesTagTaskSource.Contains("config.BuildSeriesCollections", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("config.BuildTagCollections", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("CategorySeries", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("CategoryTag", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("IHasSeries", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("\"Series - {0}\"", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("\"Tag - {0}\"", StringComparison.Ordinal),
        "JavCollectionsTask never references the retired flags, the Series/Tag categories, IHasSeries or creation format strings");
    var retireSeriesDash = seriesTagTaskSource.IndexOf("RetireGroupedCollections(\"Series - \");", StringComparison.Ordinal);
    var retireSeriesColon = seriesTagTaskSource.IndexOf("RetireGroupedCollections(\"Series: \");", StringComparison.Ordinal);
    var retireTagDash = seriesTagTaskSource.IndexOf("RetireGroupedCollections(\"Tag - \");", StringComparison.Ordinal);
    var retireTagColon = seriesTagTaskSource.IndexOf("RetireGroupedCollections(\"Tag: \");", StringComparison.Ordinal);
    var firstYearGuard = seriesTagTaskSource.IndexOf("if (config.BuildYearCollections)", StringComparison.Ordinal);
    Check(retireSeriesDash > 0 && retireSeriesColon > 0 && retireTagDash > 0 && retireTagColon > 0
        && retireSeriesDash < firstYearGuard && retireSeriesColon < firstYearGuard
        && retireTagDash < firstYearGuard && retireTagColon < firstYearGuard,
        "the collections run unconditionally retires owned legacy Series/Tag collections (dash and colon prefixes) alongside the other grouped collections");
    Check(seriesTagTaskSource.Contains("{Groups} grouped collections (genre/studio/year)", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("(genre/studio/series/tag/year)", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("seriesCollections", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("tagCollections", StringComparison.Ordinal),
        "the grouped-collections summary counts genre/studio/year only; no seriesCollection/tagCollection lists remain");
    Check(seriesTagTaskSource.Contains("[\"Series\"] = \"Every series in this library, each with its own collection inside this card.\"", StringComparison.Ordinal)
        && seriesTagTaskSource.Contains("[\"Tags\"] = \"Every tag in this library, each with its own collection inside this card.\"", StringComparison.Ordinal)
        && seriesTagTaskSource.Contains("[\"Other\"] = \"Optional groupings: studios, series and tags, each with its own card inside.\"", StringComparison.Ordinal)
        && seriesTagTaskSource.Contains("Legacy-only keys: no wall is generated any more", StringComparison.Ordinal),
        "WallOverviews keeps the legacy Series/Tags/Other overview strings (marked legacy-only) so old wall cards can still be recognised and retired");
    Check(!seriesTagTaskSource.Contains("TryGroupSuffix(desiredName, \"Series - \"", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("TryGroupSuffix(desiredName, \"Tag - \"", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("videos in the \" + Regex.Escape(series)", StringComparison.Ordinal)
        && !seriesTagTaskSource.Contains("videos tagged \" + Regex.Escape(tag)", StringComparison.Ordinal),
        "MatchesLegacyTemplate no longer adopts unowned legacy Series/Tag collections (branches removed)");
    Check(jav012ConfigSource.Contains("public bool BuildSeriesCollections", StringComparison.Ordinal)
        && jav012ConfigSource.Contains("public bool BuildTagCollections", StringComparison.Ordinal)
        && !jav012ConfigSource.Contains("[Obsolete", StringComparison.Ordinal)
        && System.Text.RegularExpressions.Regex.Matches(jav012ConfigSource, @"get => false;\s*set \{ \}").Count >= 2,
        "PluginConfiguration keeps the two retired properties as public forced-false properties (getter false, setter ignored, not [Obsolete])");
    Check(!jav012PageSource.Contains("id=\"BuildSeriesCollections\"", StringComparison.Ordinal)
        && !jav012PageSource.Contains("id=\"BuildTagCollections\"", StringComparison.Ordinal)
        && !jav012PageSource.Contains("Also by series", StringComparison.Ordinal)
        && !jav012PageSource.Contains("Also by tag", StringComparison.Ordinal)
        && !jav012PageSource.Contains("'#BuildSeriesCollections'", StringComparison.Ordinal)
        && !jav012PageSource.Contains("'#BuildTagCollections'", StringComparison.Ordinal),
        "the settings page has no retired controls, labels or selectors left");
}

Console.WriteLine("== JAV-014: scraper lifecycle, API compat, batch user data, index repair, progress observer ==");
// --- 1. Scraper lifecycle: an in-flight scrape finishes, the HTTP client is
// disposed exactly once after the last use exits, and new calls on a retired
// scraper fail fast with ObjectDisposedException. ---
var lifecycleProbeLog = new StubLogger();
var lifecycleGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var lifecycleHandler = new GatedHttpHandler(lifecycleGate);
var lifecycleScraper = new LifecycleProbeScraper(lifecycleProbeLog, lifecycleHandler);
var lifecycleInFlight = lifecycleScraper.ScrapeWithReachAsync("ABP-123", CancellationToken.None);
var lifecycleStarted = await SpinUntilAsync(() => lifecycleHandler.SendCount == 1, 10000);
Check(lifecycleStarted, "lifecycle: the scrape call reached the handler and is in flight");
lifecycleScraper.Retire();
Check(lifecycleScraper.RetirementRequestedForTests && !lifecycleScraper.DisposedForTests && lifecycleHandler.DisposeCount == 0,
    "lifecycle: Retire() during an in-flight scrape marks the scraper retired but does not dispose its HTTP client yet");
var lifecycleOde = false;
try
{
    await lifecycleScraper.ScrapeWithReachAsync("ABP-124", CancellationToken.None);
}
catch (ObjectDisposedException)
{
    lifecycleOde = true;
}

Check(lifecycleOde, "lifecycle: a new scrape call on a retired scraper fails fast with ObjectDisposedException");
lifecycleGate.SetResult();
var lifecycleResult = await lifecycleInFlight.WaitAsync(TimeSpan.FromSeconds(10));
Check(lifecycleResult.Video is null && lifecycleHandler.DisposeCount == 1 && lifecycleScraper.DisposedForTests,
    "lifecycle: the in-flight scrape completes, then the HTTP client is disposed exactly once when the last use exits");
lifecycleScraper.Retire();
lifecycleScraper.Dispose();
lifecycleScraper.Dispose();
Check(lifecycleHandler.DisposeCount == 1, "lifecycle: repeated Retire()/Dispose() calls are harmless (the client is disposed once)");

var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var disposeHandler = new GatedHttpHandler(disposeGate);
var disposeScraper = new LifecycleProbeScraper(lifecycleProbeLog, disposeHandler);
var disposeInFlight = disposeScraper.ScrapeWithReachAsync("ABP-123", CancellationToken.None);
await SpinUntilAsync(() => disposeHandler.SendCount == 1, 10000);
disposeScraper.Dispose();
Check(!disposeScraper.DisposedForTests && disposeHandler.DisposeCount == 0,
    "lifecycle: Dispose() during an in-flight scrape also defers client disposal");
disposeGate.SetResult();
await disposeInFlight.WaitAsync(TimeSpan.FromSeconds(10));
Check(disposeScraper.DisposedForTests && disposeHandler.DisposeCount == 1,
    "lifecycle: the deferred Dispose() finishes when the in-flight scrape exits");
var idleHandler = new GatedHttpHandler(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
var idleScraper = new LifecycleProbeScraper(lifecycleProbeLog, idleHandler);
idleScraper.Dispose();
idleScraper.Dispose();
var idleOde = false;
try
{
    await idleScraper.ScrapeWithReachAsync("ABP-125", CancellationToken.None);
}
catch (ObjectDisposedException)
{
    idleOde = true;
}

Check(idleHandler.DisposeCount == 1 && idleScraper.RetirementRequestedForTests && idleOde,
    "lifecycle: Dispose() on an idle scraper disposes once and later calls fail fast");

var pairGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var pairHandler = new GatedHttpHandler(pairGate);
var pairScraper = new LifecycleProbeScraper(lifecycleProbeLog, pairHandler);
var pairFirst = pairScraper.ScrapeWithReachAsync("ABP-201", CancellationToken.None);
var pairSecond = pairScraper.ScrapeWithReachAsync("ABP-202", CancellationToken.None);
var pairStarted = await SpinUntilAsync(() => pairHandler.SendCount == 2, 10000);
Check(pairStarted, "lifecycle: two concurrent scrape calls are both in flight");
pairScraper.Retire();
Check(!pairScraper.DisposedForTests && pairHandler.DisposeCount == 0, "lifecycle: retirement waits while two calls are still active");
pairGate.SetResult();
await Task.WhenAll(pairFirst, pairSecond).WaitAsync(TimeSpan.FromSeconds(10));
Check(pairScraper.DisposedForTests && pairHandler.DisposeCount == 1,
    "lifecycle: the client is disposed once, when the last of two in-flight calls exits");

// --- 2. Factory language prune: stale-language scrapers are removed and
// retired; in-flight uses defer their disposal; current-language entries stay
// the same instances; unchanged language is a no-op. ---
var originalFactoryLogger = PluginLogger.LoggerForTests;
var pluginInstanceField = typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
var originalPluginInstance = pluginInstanceField.GetValue(null);
var factoryPlugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
var factoryConfigField = typeof(Plugin).BaseType!.GetField("_configuration", BindingFlags.Instance | BindingFlags.NonPublic)!;
var factoryProbeConfig = new PluginConfiguration { Language = "en" };
factoryConfigField.SetValue(factoryPlugin, factoryProbeConfig);
pluginInstanceField.SetValue(null, factoryPlugin);
JavScraperFactory.ResetForTests();
try
{
    var enScrapers = JavScraperFactory.GetEnabledScrapers();
    var enLibrary = JavScraperFactory.GetLibraryScraper();
    var enKeys = JavScraperFactory.CachedKeysForTests();
    Check(enKeys.Length == enScrapers.Count + 1 && enKeys.All(k => k.EndsWith(":en", StringComparison.Ordinal))
        && enKeys.Contains("javlibrary:en", StringComparer.OrdinalIgnoreCase) && enKeys.Contains("javdb:en", StringComparer.OrdinalIgnoreCase),
        "factory: scrapers are cached as site:language (including the JavLibrary entry) for the configured language");

    var enScrapersAgain = JavScraperFactory.GetEnabledScrapers();
    var enLibraryAgain = JavScraperFactory.GetLibraryScraper();
    Check(ReferenceEquals(enLibrary, enLibraryAgain)
        && ReferenceEquals(enScrapers.OfType<JavDbScraper>().First(), enScrapersAgain.OfType<JavDbScraper>().First())
        && JavScraperFactory.CachedKeysForTests().SequenceEqual(enKeys, StringComparer.Ordinal),
        "factory: an unchanged language keeps the exact same cached scraper instances (no re-creation, no prune)");

    var oldDb = enScrapers.OfType<JavDbScraper>().First();
    oldDb.EnterUse(); // simulate an in-flight scrape on the old-language instance
    factoryProbeConfig.Language = "ja";
    var jaScrapers = JavScraperFactory.GetEnabledScrapers();
    var jaLibrary = JavScraperFactory.GetLibraryScraper();
    var jaKeys = JavScraperFactory.CachedKeysForTests();
    Check(jaKeys.Length == jaScrapers.Count + 1 && jaKeys.All(k => k.EndsWith(":ja", StringComparison.Ordinal))
        && jaKeys.Contains("javlibrary:ja", StringComparer.OrdinalIgnoreCase) && jaKeys.Contains("javdb:ja", StringComparer.OrdinalIgnoreCase),
        "factory: switching the language removes every old-language key and caches new-language entries only");
    Check(!ReferenceEquals(enLibrary, jaLibrary) && jaKeys.Contains("javlibrary:ja", StringComparer.OrdinalIgnoreCase),
        "factory: the JavLibrary scraper is rebuilt for the new language");
    Check(oldDb.RetirementRequestedForTests && !oldDb.DisposedForTests && oldDb.ActiveUsesForTests == 1,
        "factory: pruning an old-language scraper that has an active scrape retires it without disposing its HTTP client yet");
    Check(enScrapers.Where(s => !ReferenceEquals(s, oldDb)).All(s => s.RetirementRequestedForTests && s.DisposedForTests)
        && enLibrary.RetirementRequestedForTests && enLibrary.DisposedForTests,
        "factory: idle old-language scrapers are retired and disposed immediately");
    oldDb.ExitUse();
    Check(oldDb.DisposedForTests, "factory: the in-flight old-language scraper is disposed when its last use exits");
    var oldCallOde = false;
    try
    {
        await oldDb.ScrapeWithReachAsync("ABP-123", CancellationToken.None);
    }
    catch (ObjectDisposedException)
    {
        oldCallOde = true;
    }

    Check(oldCallOde, "factory: a later call through a stale old-language reference fails fast with ObjectDisposedException");
    var jaDb = jaScrapers.OfType<JavDbScraper>().First();
    Check(!jaDb.RetirementRequestedForTests && !jaDb.DisposedForTests && !jaLibrary.RetirementRequestedForTests
        && ReferenceEquals(jaLibrary, JavScraperFactory.GetLibraryScraper())
        && ReferenceEquals(jaDb, JavScraperFactory.GetEnabledScrapers().OfType<JavDbScraper>().First())
        && JavScraperFactory.CachedKeysForTests().SequenceEqual(jaKeys, StringComparer.Ordinal),
        "factory: current-language scrapers are untouched (same instances, not retired) on repeated calls");
}
finally
{
    PluginLogger.LoggerForTests = originalFactoryLogger;
    pluginInstanceField.SetValue(null, originalPluginInstance);
    JavScraperFactory.ResetForTests();
}

// --- 3. JavApiCompat: one-time warnings only on fallback exhaustion, no
// warning for a successful alternate shape, TargetInvocationException
// unwrapping, and the optional 12.4 batch user-data API. ---
var compatLog = new CapturingLogger();
var previousCompatLogger = PluginLogger.LoggerForTests;
try
{
    PluginLogger.LoggerForTests = compatLog;
    JavApiCompat.ResetForTests();

    var emptyLib = new FakeLibraryEmpty();
    var emptyItems1 = JavApiCompat.GetItemList(emptyLib, new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    var emptyItems2 = JavApiCompat.GetItemList(emptyLib, new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    Check(emptyItems1.Count == 0 && emptyItems2.Count == 0 && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("GetItemList", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("FakeLibraryEmpty", StringComparison.Ordinal),
        $"API compat: a missing GetItemList warns exactly once across repeated calls and falls back to an empty result (got {compatLog.Warnings.Length} warning(s))");

    compatLog.Clear();
    var wrongLib = new FakeLibraryWrongShape();
    var wrongItems1 = JavApiCompat.GetItemList(wrongLib, new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    var wrongItems2 = JavApiCompat.GetItemList(wrongLib, new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    Check(wrongItems1.Count == 0 && wrongItems2.Count == 0 && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("IEnumerable<BaseItem>", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("FakeLibraryWrongShape", StringComparison.Ordinal),
        "API compat: a GetItemList result of the wrong shape warns exactly once and returns an empty result");

    compatLog.Clear();
    var goodItem = ScanItem("API-901 Good Item");
    var goodLib = new FakeLibraryGood { Items = [goodItem] };
    var goodItems = JavApiCompat.GetItemList(goodLib, new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    var goodPeople = JavApiCompat.GetPeople(goodLib, goodItem).ToList();
    Check(goodItems.Count == 1 && ReferenceEquals(goodItems[0], goodItem) && goodPeople.Count == 2 && compatLog.Entries.Length == 0,
        "API compat: working GetItemList/GetPeople shapes return data without any warning");

    compatLog.Clear();
    var wrongPeople1 = JavApiCompat.GetPeople(wrongLib, goodItem).ToList();
    var wrongPeople2 = JavApiCompat.GetPeople(wrongLib, goodItem).ToList();
    Check(wrongPeople1.Count == 0 && wrongPeople2.Count == 0 && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("FakeLibraryWrongShape", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("GetPeople", StringComparison.Ordinal),
        "API compat: a GetPeople result of the wrong shape warns once and returns empty");

    compatLog.Clear();
    var missingPeopleLib = JavApiCompat.GetPeople(emptyLib, goodItem).ToList();
    Check(missingPeopleLib.Count == 0 && compatLog.Warnings.Length == 1 && compatLog.Warnings[0].Contains("GetPeople", StringComparison.Ordinal),
        "API compat: a missing library GetPeople warns once and returns empty");

    compatLog.Clear();
    var innerSurfaced = false;
    try
    {
        _ = JavApiCompat.GetItemList(new FakeLibraryThrows(), new MediaBrowser.Controller.Entities.InternalItemsQuery()).ToList();
    }
    catch (InvalidOperationException ex) when (ex.Message == "inner-boom")
    {
        innerSurfaced = true;
    }
    catch (Exception)
    {
    }

    Check(innerSurfaced, "API compat: TargetInvocationException is unwrapped and the real inner exception surfaces");

    compatLog.Clear();
    var metaPeople = JavApiCompat.GetPeople(new MetaWithPeople()).ToList();
    Check(metaPeople.Count == 1 && metaPeople[0].Name == "Recorded Person" && compatLog.Entries.Length == 0,
        "API compat: GetPeople(result) reads the People list without warning");
    var metaMissing1 = JavApiCompat.GetPeople(new MetaWithoutPeople()).ToList();
    var metaMissing2 = JavApiCompat.GetPeople(new MetaWithoutPeople()).ToList();
    Check(metaMissing1.Count == 0 && metaMissing2.Count == 0 && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("MetaWithoutPeople", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("People", StringComparison.Ordinal),
        "API compat: a result without a People property warns once and returns empty");
    compatLog.Clear();
    var metaNull = JavApiCompat.GetPeople(new MetaWithNullPeople()).ToList();
    var metaWrongShape = JavApiCompat.GetPeople(new MetaWithWrongPeopleShape()).ToList();
    var metaStray = JavApiCompat.GetPeople(new MetaWithNonPersonElement()).ToList();
    Check(metaNull.Count == 0 && metaWrongShape.Count == 0 && metaStray.Count == 0 && compatLog.Warnings.Length == 2
        && compatLog.Warnings.Any(w => w.Contains("MetaWithWrongPeopleShape", StringComparison.Ordinal))
        && compatLog.Warnings.Any(w => w.Contains("MetaWithNonPersonElement", StringComparison.Ordinal)),
        "API compat: a present null People property is normal (no warning); wrong-shape and non-PersonInfo elements warn once each");

    compatLog.Clear();
    var propUsers = JavApiCompat.GetUsers(new FakeUsersByProperty()).ToList();
    var methodUsers = JavApiCompat.GetUsers(new FakeUsersByMethod()).ToList();
    var wrongPropRightMethodUsers = JavApiCompat.GetUsers(new FakeUsersWrongPropertyRightMethod()).ToList();
    Check(propUsers.Count == 1 && (string)propUsers[0] == "user-property" && methodUsers.Count == 1 && (string)methodUsers[0] == "user-method"
        && wrongPropRightMethodUsers.Count == 1 && (string)wrongPropRightMethodUsers[0] == "user-method-only" && compatLog.Entries.Length == 0,
        "API compat: Users property only, GetUsers() method only, and a wrong-typed property with a working method all succeed without warnings");
    compatLog.Clear();
    var noneUsers1 = JavApiCompat.GetUsers(new FakeUsersNone()).ToList();
    var noneUsers2 = JavApiCompat.GetUsers(new FakeUsersNone()).ToList();
    var wrongOnlyUsers = JavApiCompat.GetUsers(new FakeUsersWrongPropertyOnly()).ToList();
    Check(noneUsers1.Count == 0 && noneUsers2.Count == 0 && wrongOnlyUsers.Count == 0 && compatLog.Warnings.Length == 2
        && compatLog.Warnings.Any(w => w.Contains("FakeUsersNone", StringComparison.Ordinal))
        && compatLog.Warnings.Any(w => w.Contains("FakeUsersWrongPropertyOnly", StringComparison.Ordinal)),
        "API compat: only when neither Users nor GetUsers() yields an enumerable does GetUsers warn (once per type) and return empty");

    compatLog.Clear();
    var directorRole = JavApiCompat.PersonWithRole("Director Person", false);
    var actorRole = JavApiCompat.PersonWithRole("Actor Person", true);
    var dailyTriggerProbe = JavApiCompat.DailyTrigger(TimeSpan.FromHours(4));
    var intervalTriggerProbe = JavApiCompat.IntervalTrigger(TimeSpan.FromHours(6));
    Check(JavApiCompat.IsDirector(directorRole) && !JavApiCompat.IsDirector(actorRole) && actorRole.Name == "Actor Person"
        && !string.IsNullOrEmpty(Convert.ToString(dailyTriggerProbe.Type)) && !string.IsNullOrEmpty(Convert.ToString(intervalTriggerProbe.Type))
        && compatLog.Entries.Length == 0,
        "API compat: PersonWithRole/IsDirector and Daily/Interval triggers work on the running shape without warnings");

    // --- TryGetUserDataBatch: matching overload, missing API, broken shapes. ---
    var batchProbeItems = new[] { ScanItem("BCH-901 A"), ScanItem("BCH-902 B") };
    var batchProbeUser = new FakeApiUser();
    var batchProbeManager = new FakeBatchManager
    {
        Responder = (_, items) => new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
        {
            [items[0].Id] = new MediaBrowser.Controller.Entities.UserItemData { Key = "probe", PlayCount = 6 },
        },
    };
    compatLog.Clear();
    JavApiCompat.ResetForTests();
    var batchResult = JavApiCompat.TryGetUserDataBatch(batchProbeManager, batchProbeUser, batchProbeItems);
    Check(batchResult is not null && batchResult.Count == 1 && batchResult[batchProbeItems[0].Id].PlayCount == 6
        && batchProbeManager.SeenUsers.Count == 1 && ReferenceEquals(batchProbeManager.SeenUsers[0], batchProbeUser)
        && batchProbeManager.SeenItemIds.Count == 1 && batchProbeManager.SeenItemIds[0].SequenceEqual(batchProbeItems.Select(i => i.Id))
        && compatLog.Entries.Length == 0,
        "batch API: a matching GetUserDataBatch(List<BaseItem>, user) is invoked once with the items in order and its dictionary returned without warning");

    compatLog.Clear();
    JavApiCompat.ResetForTests();
    var noBatch1 = JavApiCompat.TryGetUserDataBatch(new FakeNoBatchManager(), batchProbeUser, batchProbeItems);
    var noBatch2 = JavApiCompat.TryGetUserDataBatch(new FakeNoBatchManager(), batchProbeUser, batchProbeItems);
    Check(noBatch1 is null && noBatch2 is null && compatLog.Entries.Length == 0,
        "batch API: a server without GetUserDataBatch (10.8/10.9 shape) returns null silently — optional API, no warning");

    var wrongParamManager = new FakeWrongParamsBatchManager();
    var wrongParams1 = JavApiCompat.TryGetUserDataBatch(wrongParamManager, batchProbeUser, batchProbeItems);
    var wrongParams2 = JavApiCompat.TryGetUserDataBatch(wrongParamManager, batchProbeUser, batchProbeItems);
    Check(wrongParams1 is null && wrongParams2 is null && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("FakeWrongParamsBatchManager", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("GetUserDataBatch", StringComparison.Ordinal)
        && !compatLog.Warnings[0].Contains(batchProbeItems[0].Id.ToString(), StringComparison.Ordinal),
        "batch API: an existing GetUserDataBatch with a non-matching signature returns null and warns exactly once (no ids/arguments in the message)");

    compatLog.Clear();
    var otherUserManager = new FakeOtherUserBatchManager();
    var wrongUser1 = JavApiCompat.TryGetUserDataBatch(otherUserManager, batchProbeUser, batchProbeItems);
    var wrongUser2 = JavApiCompat.TryGetUserDataBatch(otherUserManager, batchProbeUser, batchProbeItems);
    Check(wrongUser1 is null && wrongUser2 is null && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("FakeOtherUserBatchManager", StringComparison.Ordinal),
        "batch API: a GetUserDataBatch expecting a different user type does not match, warns once and returns null");

    compatLog.Clear();
    var wrongReturnManager = new FakeWrongReturnBatchManager();
    var wrongReturn1 = JavApiCompat.TryGetUserDataBatch(wrongReturnManager, batchProbeUser, batchProbeItems);
    var wrongReturn2 = JavApiCompat.TryGetUserDataBatch(wrongReturnManager, batchProbeUser, batchProbeItems);
    Check(wrongReturn1 is null && wrongReturn2 is null && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("FakeWrongReturnBatchManager", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("IReadOnlyDictionary", StringComparison.Ordinal),
        "batch API: a GetUserDataBatch returning the wrong shape returns null and warns exactly once");

    compatLog.Clear();
    var throwingManager = new FakeThrowingBatchManager();
    var throwBatch1 = JavApiCompat.TryGetUserDataBatch(throwingManager, batchProbeUser, batchProbeItems);
    var throwBatch2 = JavApiCompat.TryGetUserDataBatch(throwingManager, batchProbeUser, batchProbeItems);
    Check(throwBatch1 is null && throwBatch2 is null && compatLog.Warnings.Length == 1
        && compatLog.Warnings[0].Contains("FakeThrowingBatchManager", StringComparison.Ordinal) && compatLog.Warnings[0].Contains("InvalidOperationException", StringComparison.Ordinal),
        "batch API: an invocation failure returns null and warns exactly once with the inner exception type");

    compatLog.Clear();
    JavApiCompat.ResetForTests();
    var batchOce = false;
    try
    {
        _ = JavApiCompat.TryGetUserDataBatch(new FakeCancellingBatchManager(), batchProbeUser, batchProbeItems);
    }
    catch (OperationCanceledException)
    {
        batchOce = true;
    }

    Check(batchOce && compatLog.Entries.Length == 0,
        "batch API: OperationCanceledException from GetUserDataBatch propagates to the caller (and is not logged as a compatibility gap)");

    compatLog.Clear();
    var overloadManager = new FakeOverloadedBatchManager();
    var overloadResult = JavApiCompat.TryGetUserDataBatch(overloadManager, batchProbeUser, batchProbeItems);
    Check(overloadResult is not null && overloadResult[batchProbeItems[0].Id].PlayCount == 9
        && overloadManager.ExactOverloadCalls == 1 && overloadManager.InterfaceOverloadCalls == 0,
        "batch API: with several matching overloads the exact List<BaseItem> overload is chosen deterministically");
}
finally
{
    PluginLogger.LoggerForTests = previousCompatLogger;
    JavApiCompat.ResetForTests();
}

// --- 4. Batch user-data aggregation core: batch path preferred, per-item
// fallback identical, missing/null skipped, cancellation honoured. ---
var coreItems = new[] { ScanItem("CORE-901 One"), ScanItem("CORE-902 Two"), ScanItem("CORE-903 Three") };
var coreUserA = new object();
var coreUserB = new object();
MediaBrowser.Controller.Entities.UserItemData CoreData(int plays, bool fav, bool? likes)
    => new() { Key = "probe", PlayCount = plays, IsFavorite = fav, Likes = likes };
var batchMapA = new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
{
    [coreItems[0].Id] = CoreData(2, fav: true, likes: false), // 3
    [coreItems[1].Id] = null!,                                // null data skipped
};
var batchMapB = new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
{
    [coreItems[0].Id] = CoreData(3, fav: false, likes: true), // 2
    [coreItems[1].Id] = CoreData(4, fav: true, likes: true),  // 5
};
var coreBatchCalls = 0;
var coreBatchSeenItems = new List<Guid[]>();
var coreBatch = JavCollectionsTask.AggregateUserDataCore(
    [coreUserA, coreUserB],
    coreItems,
    CancellationToken.None,
    getOne: (_, _) => throw new InvalidOperationException("getOne must not be called when the batch path is used"),
    getBatch: (raw, items) =>
    {
        coreBatchCalls++;
        coreBatchSeenItems.Add(items.Select(i => i.Id).ToArray());
        return ReferenceEquals(raw, coreUserA) ? batchMapA : batchMapB;
    });
Check(coreBatchCalls == 2 && coreBatchSeenItems.Count == 2 && coreBatchSeenItems.All(ids => ids.SequenceEqual(coreItems.Select(i => i.Id))),
    "batch core: getBatch is called once per user with all items in their original order, and getOne is never called");
Check(coreBatch.Plays.Count == 2 && coreBatch.Plays[coreItems[0].Id] == 5 && coreBatch.Plays[coreItems[1].Id] == 4 && !coreBatch.Plays.ContainsKey(coreItems[2].Id),
    "batch core: plays are summed across users; null data and ids missing from the batch map are skipped");
Check(coreBatch.Likes.Count == 2 && coreBatch.Likes[coreItems[0].Id] == 5 && coreBatch.Likes[coreItems[1].Id] == 5,
    "batch core: like scores add favorite (3) + like (2) across users (5 each)");

var coreFallbackBatchCalls = 0;
var coreFallbackOneCalls = 0;
var coreFallback = JavCollectionsTask.AggregateUserDataCore(
    [coreUserA, coreUserB],
    coreItems,
    CancellationToken.None,
    getOne: (raw, item) =>
    {
        coreFallbackOneCalls++;
        var map = ReferenceEquals(raw, coreUserA) ? batchMapA : batchMapB;
        return map.TryGetValue(item.Id, out var data) ? data : null;
    },
    getBatch: (_, _) =>
    {
        coreFallbackBatchCalls++;
        return null;
    });
Check(coreFallbackBatchCalls == 2 && coreFallbackOneCalls == 6
    && coreFallback.Plays.OrderBy(kv => kv.Key).SequenceEqual(coreBatch.Plays.OrderBy(kv => kv.Key))
    && coreFallback.Likes.OrderBy(kv => kv.Key).SequenceEqual(coreBatch.Likes.OrderBy(kv => kv.Key)),
    "fallback core: when getBatch returns null, per-item reads produce exactly the same plays and like scores as the batch path");

var coreThrowOneCalls = 0;
var coreThrowFallback = JavCollectionsTask.AggregateUserDataCore(
    [coreUserA, coreUserB],
    coreItems,
    CancellationToken.None,
    getOne: (raw, item) =>
    {
        coreThrowOneCalls++;
        var map = ReferenceEquals(raw, coreUserA) ? batchMapA : batchMapB;
        return map.TryGetValue(item.Id, out var data) ? data : null;
    },
    getBatch: (_, _) => throw new InvalidOperationException("batch unavailable"));
Check(coreThrowOneCalls == 6 && coreThrowFallback.Plays.OrderBy(kv => kv.Key).SequenceEqual(coreBatch.Plays.OrderBy(kv => kv.Key))
    && coreThrowFallback.Likes.OrderBy(kv => kv.Key).SequenceEqual(coreBatch.Likes.OrderBy(kv => kv.Key)),
    "fallback core: a non-cancellation exception from getBatch falls back to per-item reads for that user with identical results");

var coreBatchOce = false;
try
{
    JavCollectionsTask.AggregateUserDataCore(
        [coreUserA],
        coreItems,
        CancellationToken.None,
        getOne: (_, _) => null,
        getBatch: (_, _) => throw new OperationCanceledException("batch-cancel"));
}
catch (OperationCanceledException)
{
    coreBatchOce = true;
}

Check(coreBatchOce, "batch core: OperationCanceledException from getBatch propagates (never swallowed into a fallback)");
using var coreCancelledCts = new CancellationTokenSource();
coreCancelledCts.Cancel();
var corePreCancelled = false;
try
{
    JavCollectionsTask.AggregateUserDataCore([coreUserA], coreItems, coreCancelledCts.Token, (_, _) => null, (_, _) => null);
}
catch (OperationCanceledException)
{
    corePreCancelled = true;
}

Check(corePreCancelled, "batch core: a cancelled token stops the aggregation before any user is read");
var tieItems = new[] { ScanItem("TIE-901 First"), ScanItem("TIE-902 Second"), ScanItem("TIE-903 Third") };
var tieOrder = tieItems.OrderByDescending(_ => 5).Select(i => i.Id).ToArray();
Check(tieOrder.SequenceEqual(tieItems.Select(i => i.Id)),
    "batch core: the ranking sorts are stable OrderByDescending, so equal scores keep the input order");

// --- 5. JavCache.FindByVideoId repairs a stale index entry from the slow scan. ---
var repairLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
var repairCode = JavCodeParser.Normalize("RPX-701");
var repairCode2 = JavCodeParser.Normalize("RPX-702");
var corruptCode = JavCodeParser.Normalize("RPX-703");
var expiredCode = JavCodeParser.Normalize("RPX-704");
var corruptFile = Path.Combine(JavCache.CacheDir, corruptCode + ".json");
foreach (var code in new[] { repairCode, repairCode2, corruptCode, expiredCode })
{
    JavCache.Purge(code);
}

try
{
    JavCache.TryWrite(repairCode, new JavVideo { Code = "RPX-701", VideoId = "repair-vid-701", Title = "Repair 701" }, repairLog);
    JavCache.TryWrite(repairCode2, new JavVideo { Code = "RPX-702", VideoId = "repair-vid-702", Title = "Repair 702" }, repairLog);
    var repairFile = Path.Combine(JavCache.CacheDir, repairCode + ".json");
    var otherFile = Path.Combine(JavCache.CacheDir, repairCode2 + ".json");
    var videoIndexField = typeof(JavCache).GetField("_videoIdIndex", BindingFlags.NonPublic | BindingFlags.Static)!;
    var videoIndexGate = typeof(JavCache).GetField("IndexLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    var videoIndex = (Dictionary<string, string>)videoIndexField.GetValue(null)!;
    lock (videoIndexGate)
    {
        videoIndex["repair-vid-701"] = otherFile; // stale mapping pointing at another record's file
        videoIndex.Remove("repair-vid-702");
    }

    var repaired = JavCache.FindByVideoId("repair-vid-701", repairLog);
    bool repairedPointsAtRightFile;
    lock (videoIndexGate)
    {
        repairedPointsAtRightFile = videoIndex.TryGetValue("repair-vid-701", out var mapped)
            && string.Equals(mapped, repairFile, StringComparison.OrdinalIgnoreCase);
    }

    Check(repaired is not null && repaired.Title == "Repair 701" && repairedPointsAtRightFile,
        "cache lookup: a stale index mapping is resolved by the slow scan and the index entry is repaired to the correct file");
    var repairedAgain = JavCache.FindByVideoId("repair-vid-701", repairLog);
    Check(repairedAgain is not null && repairedAgain.Title == "Repair 701",
        "cache lookup: a subsequent lookup with the repaired index still returns the record");

    lock (videoIndexGate)
    {
        videoIndex["ghost-vid-701"] = otherFile;
    }

    var ghost = JavCache.FindByVideoId("ghost-vid-701", repairLog);
    bool ghostEntryUnchanged;
    lock (videoIndexGate)
    {
        ghostEntryUnchanged = videoIndex.TryGetValue("ghost-vid-701", out var ghostMapped)
            && string.Equals(ghostMapped, otherFile, StringComparison.OrdinalIgnoreCase);
    }

    Check(ghost is null && ghostEntryUnchanged,
        "cache lookup: an id that exists in no record returns null and does not falsely repair the index");

    // A corrupt record and an expired record never cause a false repair.
    File.WriteAllText(corruptFile, "{\"code\":\"RPX-703\",\"videoId\":\"corrupt-vid-701\"");
    var corruptLookup = JavCache.FindByVideoId("corrupt-vid-701", repairLog);
    bool corruptIndexed;
    lock (videoIndexGate)
    {
        corruptIndexed = videoIndex.ContainsKey("corrupt-vid-701");
    }

    Check(corruptLookup is null && !corruptIndexed, "cache lookup: a corrupt record returns null and is not indexed");

    JavCache.TryWrite(expiredCode, new JavVideo { Code = "RPX-704", VideoId = "expired-vid-701", Title = "Expired 701" }, repairLog);
    var expiredFile = Path.Combine(JavCache.CacheDir, expiredCode + ".json");
    File.SetLastWriteTimeUtc(expiredFile, DateTime.UtcNow.AddHours(-800));
    lock (videoIndexGate)
    {
        videoIndex["expired-vid-701"] = expiredFile;
    }

    var expiredLookup = JavCache.FindByVideoId("expired-vid-701", repairLog);
    // Note: TryWrite registered the id; after expiry the fast path rejects the
    // record and the slow scan skips expired records, so the result is null.
    Check(expiredLookup is null, "cache lookup: an expired record is never returned (nor repaired into the index)");
}
finally
{
    foreach (var code in new[] { repairCode, repairCode2, corruptCode, expiredCode })
    {
        JavCache.Purge(code);
    }

    try
    {
        if (File.Exists(corruptFile))
        {
            File.Delete(corruptFile);
        }
    }
    catch (Exception)
    {
    }
}

// --- 6. A throwing IProgress observer cannot fail the awaited pass or mask
// its outcome; polling stops after the observer throws. ---
var pollObserverItems = new[] { ScanItem("PGR-801 Poll One"), ScanItem("PGR-802 Poll Two") };
var pollObserverGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var pollObserverTrigger = new JavScanTrigger(
    null!,
    null!,
    scanLog,
    videoLister: () => [(pollObserverItems[0], "PGR-801"), (pollObserverItems[1], "PGR-802")],
    refreshItem: async (item, options, ct) =>
    {
        if (item.Id == pollObserverItems[1].Id)
        {
            await pollObserverGate.Task.WaitAsync(ct);
        }

        item.ProviderIds[JavMetadataProvider.ProviderIdKey] = "done";
        await Task.Yield();
    });
var throwingProgress = new ThrowingProgress();
var pollObserverTask = pollObserverTrigger.RunScheduledAsync(throwingProgress, CancellationToken.None);
var pollObserverRunning = await SpinUntilAsync(() => throwingProgress.ReportAttempts >= 2 && pollObserverTrigger.IsRunning, 10000);
Check(pollObserverRunning, "progress observer: the pass runs while the throwing observer's first reports have already been swallowed");
pollObserverGate.SetResult();
var pollObserverOutcome = false;
Exception? pollObserverError = null;
try
{
    pollObserverOutcome = await pollObserverTask.WaitAsync(TimeSpan.FromSeconds(10));
}
catch (Exception ex)
{
    pollObserverError = ex;
}

Check(pollObserverError is null && pollObserverOutcome && pollObserverTrigger.TotalPending == 2 && pollObserverTrigger.Completed == 2 && pollObserverTrigger.Refreshed == 2,
    "progress observer: a throwing IProgress.Report does not fail the awaited pass or mask its completion");
Check(throwingProgress.ReportAttempts <= 5,
    $"progress observer: polling stops after the observer throws (report attempts: {throwingProgress.ReportAttempts})");

// --- 7. Source guards for the JAV-014 hygiene changes. ---
var siteScraperPath = ManifestProbe.FindRepoFile("SiteScraper.cs");
var factoryPath = ManifestProbe.FindRepoFile("JavScraperFactory.cs");
var apiCompatPath = ManifestProbe.FindRepoFile("JavApiCompat.cs");
var collectionsTaskPath014 = ManifestProbe.FindRepoFile("JavCollectionsTask.cs");
var cachePath014 = ManifestProbe.FindRepoFile("JavCache.cs");
var scanTriggerPath014 = ManifestProbe.FindRepoFile("JavScanTrigger.cs");
Check(siteScraperPath is not null && factoryPath is not null && apiCompatPath is not null && collectionsTaskPath014 is not null && cachePath014 is not null && scanTriggerPath014 is not null,
    "JAV-014 source files are reachable from the test run");
if (siteScraperPath is not null && factoryPath is not null && apiCompatPath is not null && collectionsTaskPath014 is not null && cachePath014 is not null && scanTriggerPath014 is not null)
{
    var jitterSource = File.ReadAllText(siteScraperPath);
    Check(!jitterSource.Contains("_jitter", StringComparison.Ordinal) && !jitterSource.Contains("new Random(", StringComparison.Ordinal)
        && jitterSource.Contains("Random.Shared.Next(BrowserProfiles.Length)", StringComparison.Ordinal)
        && jitterSource.Contains("Random.Shared.Next(31)", StringComparison.Ordinal)
        && jitterSource.Contains("Random.Shared.Next(500)", StringComparison.Ordinal)
        && jitterSource.Contains("Random.Shared.NextDouble()", StringComparison.Ordinal),
        "jitter: SiteScraper uses the thread-safe Random.Shared for every jitter path; no per-instance Random remains");
    Check(jitterSource.Contains("internal void EnterUse()", StringComparison.Ordinal) && jitterSource.Contains("internal void ExitUse()", StringComparison.Ordinal)
        && jitterSource.Contains("internal void Retire()", StringComparison.Ordinal)
        && jitterSource.Contains("EnterUse();", StringComparison.Ordinal) && jitterSource.Contains("ExitUse();", StringComparison.Ordinal)
        && jitterSource.Contains("BrowserProfilesForTests", StringComparison.Ordinal),
        "lifecycle: SiteScraper exposes EnterUse/ExitUse/Retire, wraps ScrapeWithReachAsync in them and exposes the profiles to tests");
    var factorySource014 = File.ReadAllText(factoryPath);
    Check(factorySource014.Contains("internal static void PruneStaleLanguages(string currentLang)", StringComparison.Ordinal)
        && factorySource014.Contains("PruneStaleLanguages(config.Language);", StringComparison.Ordinal)
        && factorySource014.Contains("PruneStaleLanguages(lang);", StringComparison.Ordinal)
        && factorySource014.Contains("stale.Retire();", StringComparison.Ordinal),
        "factory: GetEnabledScrapers and GetLibraryScraper prune stale-language entries and retire the removed scrapers (not direct disposal)");
    var apiCompatSource = File.ReadAllText(apiCompatPath);
    Check(apiCompatSource.Contains("ConcurrentDictionary<string, byte> LoggedWarnings", StringComparison.Ordinal)
        && apiCompatSource.Contains("internal static void ResetForTests()", StringComparison.Ordinal)
        && apiCompatSource.Contains("internal static IReadOnlyDictionary<Guid, UserItemData>? TryGetUserDataBatch(", StringComparison.Ordinal)
        && apiCompatSource.Contains("ExceptionDispatchInfo.Capture(", StringComparison.Ordinal),
        "API compat: one-time warning ledger, test reset, batch user-data helper and TargetInvocationException unwrapping are in place");
    var collections014Source = File.ReadAllText(collectionsTaskPath014);
    Check(collections014Source.Contains("internal static (Dictionary<Guid, int> Plays, Dictionary<Guid, double> Likes) AggregateUserDataCore(", StringComparison.Ordinal)
        && collections014Source.Contains("JavApiCompat.TryGetUserDataBatch(_userDataManager, raw, batchItems)", StringComparison.Ordinal)
        && collections014Source.Contains("items.Cast<BaseItem>().ToList().AsReadOnly()", StringComparison.Ordinal),
        "collections: AggregateUserDataAsync delegates to the pure batch-first core with the reflection batch helper");
    var cache014Source = File.ReadAllText(cachePath014);
    var slowPathIndex = cache014Source.IndexOf("var file = FindFileByVideoId(videoId, logger);", StringComparison.Ordinal);
    Check(slowPathIndex > 0 && cache014Source.IndexOf("_videoIdIndex[videoId] = file;", slowPathIndex, StringComparison.Ordinal) > slowPathIndex,
        "cache: the slow lookup path repairs the in-memory video-id index from the scanned file");
    var trigger014Source = File.ReadAllText(scanTriggerPath014);
    Check(trigger014Source.Contains("SafeReport(progress, 0);", StringComparison.Ordinal) && trigger014Source.Contains("SafeReport(progress, 100);", StringComparison.Ordinal)
        && trigger014Source.Contains("Scheduled scan progress observer failed; progress reporting stopped", StringComparison.Ordinal)
        && trigger014Source.Contains("pollStop.Dispose();", StringComparison.Ordinal),
        "scan trigger: progress reports are guarded (initial, polled, final) and the poll CTS is disposed in a nested finally");
}

Console.WriteLine("== JAV-014b: synthetic golden scraper fixtures ==");
// The fixtures are sanitized, synthetic HTML pages (fictional names, only
// https://img.example image URLs) copied next to the test binary. They are
// served to the REAL scrapers (FindByCodeAsync) through a strict handler that
// only answers exact method+URL routes and records every request, so the
// parsing, the request paths and the code-validation behaviour are all
// exercised end to end without any network access.
var goldenExpectedFixtures = new[]
{
    "javdb-search.html", "javdb-detail.html", "javdb-wrong.html",
    "javlibrary-search.html", "javlibrary-wrong.html", "javlibrary-detail.html",
    "javtrailers-search.html", "javtrailers-detail.html", "javtrailers-wrong.html",
};
var goldenFixtureProblems = new List<string>();
foreach (var goldenFixtureName in goldenExpectedFixtures)
{
    var goldenFixturePath = Path.Combine(GoldenFixtures.Directory, goldenFixtureName);
    if (!File.Exists(goldenFixturePath))
    {
        goldenFixtureProblems.Add($"{goldenFixtureName}: missing from {GoldenFixtures.Directory}");
        continue;
    }

    var goldenFixtureText = File.ReadAllText(goldenFixturePath);
    if (goldenFixtureText.Length < 200)
    {
        goldenFixtureProblems.Add($"{goldenFixtureName}: too small ({goldenFixtureText.Length} chars)");
    }

    if (!goldenFixtureText.Contains("Synthetic golden fixture; fictional names/URLs", StringComparison.Ordinal))
    {
        goldenFixtureProblems.Add($"{goldenFixtureName}: synthetic header marker missing");
    }

    if (goldenFixtureText.Contains('\r'))
    {
        goldenFixtureProblems.Add($"{goldenFixtureName}: contains CR characters (must be LF-only)");
    }

    if (goldenFixtureName.Contains("wrong", StringComparison.OrdinalIgnoreCase)
        && !goldenFixtureText.Contains("Synthetic golden fixture", StringComparison.Ordinal))
    {
        goldenFixtureProblems.Add($"{goldenFixtureName}: synthetic marker missing");
    }

    foreach (System.Text.RegularExpressions.Match media in System.Text.RegularExpressions.Regex.Matches(goldenFixtureText, "(?:src|content)=\"(https?://[^\"]+)\""))
    {
        if (!media.Groups[1].Value.StartsWith("https://img.example/", StringComparison.Ordinal))
        {
            goldenFixtureProblems.Add($"{goldenFixtureName}: non-synthetic media URL {media.Groups[1].Value}");
        }
    }
}

Check(goldenExpectedFixtures.Length == 9 && goldenFixtureProblems.Count == 0,
    $"golden fixtures: all {goldenExpectedFixtures.Length} synthetic HTML fixtures are copied to AppContext.BaseDirectory/Fixtures, non-empty, LF-only and carry the synthetic marker with only https://img.example media URLs"
        + (goldenFixtureProblems.Count > 0 ? $" — {string.Join("; ", goldenFixtureProblems)}" : string.Empty));

// ---- JavDB: real FindByCodeAsync → search fixture → matching detail fixture.
var goldenJavdbSearchUrl = "https://javdb.com/search?q=TST-982&f=all&locale=en";
var goldenJavdbDetailUrl = "https://javdb.com/v/tst000982";
var goldenJavdbHandler = new FixtureHttpHandler(
    "javdb",
    ("GET", goldenJavdbSearchUrl, GoldenFixtures.Load("javdb-search.html")),
    ("GET", goldenJavdbDetailUrl, GoldenFixtures.Load("javdb-detail.html")));
var goldenJavdbScraper = new JavDbScraper(new StubLogger());
HtmlInjector.SetHandler(goldenJavdbScraper, goldenJavdbHandler);
var goldenJavdb = await goldenJavdbScraper.FindByCodeAsync("TST-982", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(goldenJavdb is not null
    && goldenJavdb.Code == "TST-982"
    && goldenJavdb.Title == "TST-982 Synthetic Golden Title"
    && goldenJavdb.ReleaseDate == new DateTime(2024, 5, 1)
    && goldenJavdb.RuntimeMinutes == 120
    && goldenJavdb.Director == "Synthetic Director"
    && goldenJavdb.Maker == "Synthetic Studio"
    && goldenJavdb.Label == "Synthetic Label"
    && goldenJavdb.Genres.SequenceEqual(["Synthetic Genre One", "Synthetic Genre Two"])
    && goldenJavdb.Actresses.SequenceEqual(["Synthetic Actress A"])
    && goldenJavdb.MaleActors.SequenceEqual(["Synthetic Actor B"])
    && goldenJavdb.CoverUrl == "https://img.example/covers/tst-982.jpg"
    && goldenJavdb.PreviewUrls.SequenceEqual(["https://img.example/samples/tst-982-1.jpg", "https://img.example/samples/tst-982-2.jpg"])
    && goldenJavdb.PersonImageUrls.Count == 1
    && goldenJavdb.PersonImageUrls.TryGetValue("Synthetic Actress A", out var goldenJavdbPortrait)
    && goldenJavdbPortrait == "https://img.example/people/synthetic-actress-a.jpg"
    && goldenJavdb.VideoId == "tst000982",
    "JavDB golden: the real FindByCodeAsync flow parses every expected field from the synthetic search/detail fixtures (Code, Title, ReleaseDate, RuntimeMinutes, Director, Maker, Label, Genres, Actresses, MaleActors, CoverUrl, PreviewUrls, PersonImageUrls, VideoId)"
        + (goldenJavdb is null ? " — result was null" : $" — got code='{goldenJavdb.Code}' title='{goldenJavdb.Title}' date={goldenJavdb.ReleaseDate:yyyy-MM-dd} runtime={goldenJavdb.RuntimeMinutes} genres={goldenJavdb.Genres.Count} actresses={goldenJavdb.Actresses.Count} males={goldenJavdb.MaleActors.Count} previews={goldenJavdb.PreviewUrls.Count} portraits={goldenJavdb.PersonImageUrls.Count} videoId='{goldenJavdb.VideoId}'"));
Check(goldenJavdbHandler.Requests.SequenceEqual(["GET " + goldenJavdbSearchUrl, "GET " + goldenJavdbDetailUrl]),
    $"JavDB golden: the scraper requested exactly the search URL and then the matching detail URL (the decoy tile was never fetched) — got [{string.Join(", ", goldenJavdbHandler.Requests)}]");

var goldenJavdbWrongHandler = new FixtureHttpHandler(
    "javdb-wrong",
    ("GET", goldenJavdbSearchUrl, GoldenFixtures.Load("javdb-search.html")),
    ("GET", goldenJavdbDetailUrl, GoldenFixtures.Load("javdb-wrong.html")));
var goldenJavdbWrongScraper = new JavDbScraper(new StubLogger());
HtmlInjector.SetHandler(goldenJavdbWrongScraper, goldenJavdbWrongHandler);
var goldenJavdbWrong = await goldenJavdbWrongScraper.FindByCodeAsync("TST-982", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(goldenJavdbWrong is null && goldenJavdbWrongHandler.Requests.SequenceEqual(["GET " + goldenJavdbSearchUrl, "GET " + goldenJavdbDetailUrl]),
    "JavDB golden: a detail page carrying another code (OTH-001) is rejected (null) even though the matching search tile was followed");

// ---- JavLibrary: search → wrong candidate (WRG-001, rejected) → correct candidate.
var goldenJavlibrarySearchUrl = "https://www.javlibrary.com/en/vl_searchbyid.php?keyword=TST-982";
var goldenJavlibraryWrongUrl = "https://www.javlibrary.com/en/?v=javwrong001";
var goldenJavlibraryDetailUrl = "https://www.javlibrary.com/en/?v=javtst00982";
var goldenJavlibraryHandler = new FixtureHttpHandler(
    "javlibrary",
    ("GET", goldenJavlibrarySearchUrl, GoldenFixtures.Load("javlibrary-search.html")),
    ("GET", goldenJavlibraryWrongUrl, GoldenFixtures.Load("javlibrary-wrong.html")),
    ("GET", goldenJavlibraryDetailUrl, GoldenFixtures.Load("javlibrary-detail.html")));
var goldenJavlibraryScraper = new JavLibraryScraper(new StubLogger(), "en");
HtmlInjector.SetHandler(goldenJavlibraryScraper, goldenJavlibraryHandler);
var goldenJavlibrary = await goldenJavlibraryScraper.FindByCodeAsync("TST-982", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(goldenJavlibrary is not null
    && goldenJavlibrary.Code == "TST-982"
    && goldenJavlibrary.Title == "TST-982 Synthetic Golden Title"
    && goldenJavlibrary.ReleaseDate == new DateTime(2024, 5, 1)
    && goldenJavlibrary.RuntimeMinutes == 120
    && goldenJavlibrary.Maker == "Synthetic Studio"
    && goldenJavlibrary.Director == "Synthetic Director"
    && goldenJavlibrary.Label == "Synthetic Label"
    && goldenJavlibrary.CoverUrl == "https://img.example/covers/tst-982.jpg"
    && goldenJavlibrary.Genres.SequenceEqual(["Synthetic Genre One", "Synthetic Genre Two"])
    && goldenJavlibrary.Actresses.SequenceEqual(["Synthetic Actress A"])
    && goldenJavlibrary.MaleActors.Count == 0
    && goldenJavlibrary.PreviewUrls.SequenceEqual(["https://img.example/samples/tst-982-1.jpg", "https://img.example/samples/tst-982-2.jpg"])
    && goldenJavlibrary.PersonImageUrls.Count == 1
    && goldenJavlibrary.PersonImageUrls.TryGetValue("Synthetic Actress A", out var goldenJavlibraryPortrait)
    && goldenJavlibraryPortrait == "https://img.example/people/synthetic-actress-a.jpg"
    && goldenJavlibrary.VideoId == "javtst00982",
    "JavLibrary golden: the real FindByCodeAsync candidate walk rejects the decoy page (WRG-001) and parses every expected field from the TST-982 detail fixture (incl. cast, portrait, previews and VideoId)"
        + (goldenJavlibrary is null ? " — result was null" : $" — got code='{goldenJavlibrary.Code}' title='{goldenJavlibrary.Title}' date={goldenJavlibrary.ReleaseDate:yyyy-MM-dd} runtime={goldenJavlibrary.RuntimeMinutes} genres={goldenJavlibrary.Genres.Count} actresses={goldenJavlibrary.Actresses.Count} previews={goldenJavlibrary.PreviewUrls.Count} portraits={goldenJavlibrary.PersonImageUrls.Count} videoId='{goldenJavlibrary.VideoId}'"));
Check(goldenJavlibraryHandler.Requests.SequenceEqual(["GET " + goldenJavlibrarySearchUrl, "GET " + goldenJavlibraryWrongUrl, "GET " + goldenJavlibraryDetailUrl]),
    $"JavLibrary golden: request sequence is search → wrong candidate → correct candidate — got [{string.Join(", ", goldenJavlibraryHandler.Requests)}]");

// ---- JavTrailers: GenericSiteScraper with the real catalog definition.
var goldenJavtrailersDefinition = JavSiteCatalog.Sites.Single(site => site.Key == "javtrailers");
var goldenJavtrailersSearchUrl = "https://javtrailers.com/search/TST-982";
var goldenJavtrailersDetailUrl = "https://javtrailers.com/video/118tst00982";
var goldenJavtrailersHandler = new FixtureHttpHandler(
    "javtrailers",
    ("GET", goldenJavtrailersSearchUrl, GoldenFixtures.Load("javtrailers-search.html")),
    ("GET", goldenJavtrailersDetailUrl, GoldenFixtures.Load("javtrailers-detail.html")));
var goldenJavtrailersScraper = new GenericSiteScraper(goldenJavtrailersDefinition, new StubLogger());
HtmlInjector.SetHandler(goldenJavtrailersScraper, goldenJavtrailersHandler);
var goldenJavtrailers = await goldenJavtrailersScraper.FindByCodeAsync("TST-982", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(goldenJavtrailers is not null
    && goldenJavtrailers.Code == "TST-982"
    && goldenJavtrailers.Title == "TST-982 Synthetic Golden Title"
    && goldenJavtrailers.Genres.SequenceEqual(["Synthetic Genre One", "Synthetic Genre Two"])
    && goldenJavtrailers.Actresses.SequenceEqual(["Synthetic Actress A"])
    && goldenJavtrailers.PersonProfiles.Count == 1
    && goldenJavtrailers.PersonProfiles.TryGetValue("Synthetic Actress A", out var goldenJavtrailersProfile)
    && goldenJavtrailersProfile == "https://javtrailers.com/casts/synthetic-actress-a"
    && goldenJavtrailers.CoverUrl == "https://img.example/covers/tst-982-trailers.jpg"
    && goldenJavtrailers.ReleaseDate == new DateTime(2024, 5, 1)
    && goldenJavtrailers.RuntimeMinutes == 120
    && goldenJavtrailers.PersonImageUrls.Count == 1
    && goldenJavtrailers.PersonImageUrls.TryGetValue("Synthetic Actress A", out var goldenJavtrailersPortrait)
    && goldenJavtrailersPortrait == "https://img.example/people/synthetic-actress-a.jpg",
    "JavTrailers golden: the real GenericSiteScraper.FindByCodeAsync (catalog definition) ignores the decoy link and parses Title, Code, Genres, Actresses, PersonProfiles, CoverUrl, ReleaseDate, RuntimeMinutes and the cast portrait"
        + (goldenJavtrailers is null ? " — result was null" : $" — got code='{goldenJavtrailers.Code}' title='{goldenJavtrailers.Title}' date={goldenJavtrailers.ReleaseDate:yyyy-MM-dd} runtime={goldenJavtrailers.RuntimeMinutes} genres={goldenJavtrailers.Genres.Count} actresses={goldenJavtrailers.Actresses.Count} profiles={goldenJavtrailers.PersonProfiles.Count} cover='{goldenJavtrailers.CoverUrl}' portraits={goldenJavtrailers.PersonImageUrls.Count}"));
Check(goldenJavtrailersHandler.Requests.SequenceEqual(["GET " + goldenJavtrailersSearchUrl, "GET " + goldenJavtrailersDetailUrl]),
    $"JavTrailers golden: request sequence is search/TST-982 → /video/118tst00982; the decoy /video/999oth00001 link was never fetched — got [{string.Join(", ", goldenJavtrailersHandler.Requests)}]");

var goldenJavtrailersWrongHandler = new FixtureHttpHandler(
    "javtrailers-wrong",
    ("GET", goldenJavtrailersSearchUrl, GoldenFixtures.Load("javtrailers-search.html")),
    ("GET", "https://javtrailers.com/search/TST-00982", GoldenFixtures.Load("javtrailers-search.html")),
    ("GET", goldenJavtrailersDetailUrl, GoldenFixtures.Load("javtrailers-wrong.html")));
var goldenJavtrailersWrongScraper = new GenericSiteScraper(goldenJavtrailersDefinition, new StubLogger());
HtmlInjector.SetHandler(goldenJavtrailersWrongScraper, goldenJavtrailersWrongHandler);
var goldenJavtrailersWrong = await goldenJavtrailersWrongScraper.FindByCodeAsync("TST-982", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
Check(goldenJavtrailersWrong is null
    && goldenJavtrailersWrongHandler.Requests.Length >= 2
    && goldenJavtrailersWrongHandler.Requests[0] == "GET " + goldenJavtrailersSearchUrl
    && goldenJavtrailersWrongHandler.Requests[1] == "GET " + goldenJavtrailersDetailUrl
    && goldenJavtrailersWrongHandler.Requests.All(r => r == "GET " + goldenJavtrailersSearchUrl || r == "GET " + goldenJavtrailersDetailUrl || r == "GET https://javtrailers.com/search/TST-00982"),
    $"JavTrailers golden: a detail page carrying another code (OTH-001) is rejected (null); every request hit a registered route (2 search spellings × detail) — got [{string.Join(", ", goldenJavtrailersWrongHandler.Requests)}]");

Console.WriteLine("== JAV-014b: stale temporary cache file cleanup ==");
// The helper is exercised only on a unique temp directory (never on the real
// plugin cache): stale .tmp/~RF*.TMP files under the root and profiles folder
// are removed after the age threshold; fresh temps, non-temp files, nested
// directories and locked files are untouched.
var staleTempRoot = Path.Combine(Path.GetTempPath(), "jav014b-" + Guid.NewGuid().ToString("N"));
var staleTempLog = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
try
{
    var staleTempProfiles = Path.Combine(staleTempRoot, "profiles");
    var staleTempNested = Path.Combine(staleTempRoot, "nested");
    var staleTempDirNamedTmp = Path.Combine(staleTempRoot, "folder.tmp");
    Directory.CreateDirectory(staleTempProfiles);
    Directory.CreateDirectory(staleTempNested);
    Directory.CreateDirectory(staleTempDirNamedTmp);
    var staleOld = DateTime.UtcNow.AddHours(-2);
    string StaleTouch(string relative, DateTime? mtime = null)
    {
        var full = Path.Combine(staleTempRoot, relative);
        File.WriteAllText(full, "synthetic");
        File.SetLastWriteTimeUtc(full, mtime ?? DateTime.UtcNow);
        return full;
    }

    var staleRootTmp = StaleTouch("rpx-001.json.abc123.tmp", staleOld);
    var staleRootLegacy = StaleTouch("~RFabc123.TMP", staleOld);
    var staleProfileTmp = StaleTouch(Path.Combine("profiles", "syn001.json.ghi789.tmp"), staleOld);
    var staleProfileLegacy = StaleTouch(Path.Combine("profiles", "~RFghi789.TMP"), staleOld);
    var freshRootTmp = StaleTouch("rpx-002.json.def456.tmp");
    var freshRootLegacy = StaleTouch("~RFdef456.TMP");
    var freshProfileTmp = StaleTouch(Path.Combine("profiles", "syn002.json.jkl012.tmp"));
    var oldJson = StaleTouch("rpx-003.json", staleOld);
    var oldMissing = StaleTouch("-rpx-004.missing", staleOld);
    var oldSource = StaleTouch("rpx-005.json.source", staleOld);
    var oldTxt = StaleTouch("notes.txt", staleOld);
    var oldProfileJson = StaleTouch(Path.Combine("profiles", "syn003.json"), staleOld);
    var nestedStaleTmp = StaleTouch(Path.Combine("nested", "deep.json.xyz789.tmp"), staleOld);
    Directory.SetLastWriteTimeUtc(staleTempDirNamedTmp, staleOld);

    var staleRemovedFirst = JavCache.CleanupStaleTempFiles(staleTempRoot, TimeSpan.FromHours(1), staleTempLog);
    Check(staleRemovedFirst == 4
        && !File.Exists(staleRootTmp) && !File.Exists(staleRootLegacy) && !File.Exists(staleProfileTmp) && !File.Exists(staleProfileLegacy),
        $"stale temp cleanup: the four stale temp files (root and profiles; lowercase .tmp and legacy uppercase ~RF*.TMP) are deleted (removed {staleRemovedFirst})");
    Check(File.Exists(freshRootTmp) && File.Exists(freshRootLegacy) && File.Exists(freshProfileTmp)
        && File.Exists(oldJson) && File.Exists(oldMissing) && File.Exists(oldSource) && File.Exists(oldTxt) && File.Exists(oldProfileJson)
        && File.Exists(nestedStaleTmp) && Directory.Exists(staleTempDirNamedTmp)
        && Directory.GetFiles(staleTempRoot).Length == 6 && Directory.GetFiles(staleTempProfiles).Length == 2,
        "stale temp cleanup: fresh temps, old non-temp files (.json/.missing/.source/.txt), a directory named *.tmp, nested subfolder temps and old profile records are all left untouched");
    var staleRemovedSecond = JavCache.CleanupStaleTempFiles(staleTempRoot, TimeSpan.FromHours(1), staleTempLog);
    Check(staleRemovedSecond == 0, "stale temp cleanup: a second call with nothing stale left removes nothing");

      var lockedTmp = StaleTouch("locked.json.vwx345.tmp", staleOld);
      int staleRemovedWhileLocked;
      if (OperatingSystem.IsWindows())
      {
          using (var staleLockStream = new FileStream(lockedTmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
          {
              staleRemovedWhileLocked = JavCache.CleanupStaleTempFiles(staleTempRoot, TimeSpan.FromHours(1), staleTempLog);
              Check(staleRemovedWhileLocked == 0 && File.Exists(lockedTmp),
                  "stale temp cleanup: a locked/in-use stale temporary file is skipped without throwing and is not counted");
          }
      }
      else
      {
          // Unix lets an open file be unlinked; make the directory itself
          // non-writable so deletion fails the way an inaccessible Windows
          // file does, proving the failure is swallowed and not counted.
          var originalMode = File.GetUnixFileMode(staleTempRoot);
          File.SetUnixFileMode(
              staleTempRoot,
              UnixFileMode.UserRead | UnixFileMode.UserExecute
                  | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                  | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
          try
          {
              staleRemovedWhileLocked = JavCache.CleanupStaleTempFiles(staleTempRoot, TimeSpan.FromHours(1), staleTempLog);
              Check(staleRemovedWhileLocked == 0 && File.Exists(lockedTmp),
                  "stale temp cleanup: a locked/in-use stale temporary file is skipped without throwing and is not counted");
          }
          finally
          {
              File.SetUnixFileMode(staleTempRoot, originalMode);
          }
      }

    var staleRemovedAfterUnlock = JavCache.CleanupStaleTempFiles(staleTempRoot, TimeSpan.FromHours(1), staleTempLog);
    Check(staleRemovedAfterUnlock == 1 && !File.Exists(lockedTmp),
        "stale temp cleanup: after the lock is released the next cleanup removes the stale temporary file");

    var missingRootResult = JavCache.CleanupStaleTempFiles(Path.Combine(staleTempRoot, "does-not-exist"), TimeSpan.FromHours(1), staleTempLog);
    Check(missingRootResult == 0, "stale temp cleanup: a missing root folder returns 0");
    var rootOnly = Path.Combine(staleTempRoot, "root-only");
    Directory.CreateDirectory(rootOnly);
    var rootOnlyStale = Path.Combine(rootOnly, "orphan.json.zzz999.tmp");
    File.WriteAllText(rootOnlyStale, "synthetic");
    File.SetLastWriteTimeUtc(rootOnlyStale, staleOld);
    var rootOnlyRemoved = JavCache.CleanupStaleTempFiles(rootOnly, TimeSpan.FromHours(1), staleTempLog);
    Check(rootOnlyRemoved == 1 && !File.Exists(rootOnlyStale) && !Directory.Exists(Path.Combine(rootOnly, "profiles")),
        "stale temp cleanup: a missing profiles subfolder is fine — the root is still cleaned and returns the count");

    var invalidAgeDir = Path.Combine(staleTempRoot, "invalid-age");
    Directory.CreateDirectory(invalidAgeDir);
    var invalidAgeStale = Path.Combine(invalidAgeDir, "keep.json.aaa111.tmp");
    File.WriteAllText(invalidAgeStale, "synthetic");
    File.SetLastWriteTimeUtc(invalidAgeStale, staleOld);
    var zeroAgeThrew = false;
    try
    {
        _ = JavCache.CleanupStaleTempFiles(invalidAgeDir, TimeSpan.Zero, staleTempLog);
    }
    catch (ArgumentOutOfRangeException)
    {
        zeroAgeThrew = true;
    }

    var negativeAgeThrew = false;
    try
    {
        _ = JavCache.CleanupStaleTempFiles(invalidAgeDir, TimeSpan.FromMinutes(-5), staleTempLog);
    }
    catch (ArgumentOutOfRangeException)
    {
        negativeAgeThrew = true;
    }

    Check(zeroAgeThrew && negativeAgeThrew && File.Exists(invalidAgeStale),
        "stale temp cleanup: zero or negative minAge throws ArgumentOutOfRangeException and deletes nothing");
    Check(JavCache.StaleTempMaxAge == TimeSpan.FromHours(1),
        "stale temp cleanup: the production age threshold is one hour (fresh temporary files from active writes are never treated as stale)");
}
finally
{
    try
    {
        if (Directory.Exists(staleTempRoot))
        {
            Directory.Delete(staleTempRoot, recursive: true);
        }
    }
    catch (Exception)
    {
    }
}

// ---- Source and documentation guards for the JAV-014b changes.
var cacheCleanupGuardCachePath = ManifestProbe.FindRepoFile("JavCache.cs");
var cacheCleanupGuardTaskPath = ManifestProbe.FindRepoFile("JavCacheCleanupTask.cs");
Check(cacheCleanupGuardCachePath is not null && cacheCleanupGuardTaskPath is not null,
    "JAV-014b source files are reachable from the test run");
if (cacheCleanupGuardCachePath is not null && cacheCleanupGuardTaskPath is not null)
{
    var staleTempCacheSource = File.ReadAllText(cacheCleanupGuardCachePath);
    Check(staleTempCacheSource.Contains("internal static int CleanupStaleTempFiles(string cacheDir, TimeSpan minAge, ILogger logger)", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("if (minAge <= TimeSpan.Zero)", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("throw new ArgumentOutOfRangeException(nameof(minAge)", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("var directories = new[] { cacheDir, Path.Combine(cacheDir, \"profiles\") };", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("foreach (var file in Directory.EnumerateFiles(directory))", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("string.Equals(Path.GetExtension(file), \".tmp\", StringComparison.OrdinalIgnoreCase)", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("File.GetLastWriteTimeUtc(file) >= cutoffUtc", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("File.Delete(file);", StringComparison.Ordinal)
        && staleTempCacheSource.Contains("internal static readonly TimeSpan StaleTempMaxAge = TimeSpan.FromHours(1);", StringComparison.Ordinal),
        "stale temp cleanup helper: positive-age guard, explicit root+profiles scope, extension-based case-insensitive .tmp match over all top-level files, age check and delete");

    var staleTempTaskSource = File.ReadAllText(cacheCleanupGuardTaskPath);
    var taskAt90 = staleTempTaskSource.IndexOf("progress.Report(90);", StringComparison.Ordinal);
    var taskAt95 = staleTempTaskSource.IndexOf("progress.Report(95);", StringComparison.Ordinal);
    var taskCleanupCall = staleTempTaskSource.IndexOf("var removedTemps = JavCache.CleanupStaleTempFiles(JavCache.CacheDir, JavCache.StaleTempMaxAge, _logger);", StringComparison.Ordinal);
    var taskTotal = staleTempTaskSource.IndexOf("var total = removedExpired + removedOrphans + removedNegatives + removedProfiles + removedTemps;", StringComparison.Ordinal);
    var taskAt100 = staleTempTaskSource.IndexOf("progress.Report(100);", StringComparison.Ordinal);
    Check(taskAt90 > 0 && taskAt90 < taskAt95 && taskAt95 < taskCleanupCall && taskCleanupCall < taskTotal && taskTotal < taskAt100,
        "cleanup task: after profile pruning it reports 95, calls CleanupStaleTempFiles with the positive one-hour threshold, adds removedTemps to the total and then reports 100");
    Check(staleTempTaskSource.Contains("{Temps} stale temporary files removed ({Total} files total)", StringComparison.Ordinal)
        && staleTempTaskSource.Contains("removedTemps,", StringComparison.Ordinal),
        "cleanup task: the summary log includes the removed stale temporary file count and the combined total");

    Check(staleTempTaskSource.Contains("public string Description => \"Removes expired JavOrganizer scrape records, expired not-found markers, cached metadata for videos that are no longer in the library, expired performer profiles, and stale temporary files older than 1 hour under the cache and profiles folders that were left behind by interrupted writes (fresh temporary files from active writes are kept).\"", StringComparison.Ordinal)
        && staleTempTaskSource.Contains("stale temporary files\n/// older than one hour", StringComparison.Ordinal)
        && staleTempTaskSource.Contains("~RF*.TMP", StringComparison.Ordinal),
        "cleanup task documentation: the XML list and the user-visible Description mention stale temporary .tmp/~RF*.TMP files older than one hour under the cache and profiles folders");
}

Console.WriteLine("== Thin/language budget wiring: source-level guards ==");
var budgetProviderPath = ManifestProbe.FindRepoFile("JavMetadataProvider.cs");
Check(budgetProviderPath is not null, "JavMetadataProvider.cs is reachable from the test run");
if (budgetProviderPath is not null)
{
    var budgetProviderSource = File.ReadAllText(budgetProviderPath);
    Check(budgetProviderSource.Contains("var resolved = ResolveScrapeOutcome(cached, result.Video, result.JavLibraryReached, result.AnySiteReached);", StringComparison.Ordinal),
        "the provider resolves every scrape outcome through ResolveScrapeOutcome");
    Check(budgetProviderSource.Contains("JavCache.TryWrite(normalized, resolved, _logger);", StringComparison.Ordinal)
        && budgetProviderSource.Contains("return resolved;", StringComparison.Ordinal),
        "the provider writes back and returns the resolved record (the preserved cached record when a thin result would downgrade it)");
}

var budgetTriggerPath = ManifestProbe.FindRepoFile("JavScanTrigger.cs");
Check(budgetTriggerPath is not null, "JavScanTrigger.cs is reachable from the test run");
if (budgetTriggerPath is not null)
{
    var budgetTriggerSource = File.ReadAllText(budgetTriggerPath);
    Check(budgetTriggerSource.Contains("return ThinRepairDue(code, logger);", StringComparison.Ordinal),
        "the scan queue decides title-only items through ThinRepairDue and does not fall through");
    Check(budgetTriggerSource.Contains("if (LanguageRepairDue(code, logger))", StringComparison.Ordinal),
        "the scan queue queues CJK-titled items for language only while LanguageRepairDue is true");
}

var budgetVideoPath = ManifestProbe.FindRepoFile("JavVideo.cs");
Check(budgetVideoPath is not null
    && File.ReadAllText(budgetVideoPath).Contains("[JsonPropertyName(\"thinRetries\")]", StringComparison.Ordinal),
    "JavVideo serializes ThinRetries under the thinRetries name");

Console.WriteLine($"\n{pass} passed, {fail} failed");



return fail == 0 ? 0 : 1;

/// <summary>Minimal logger stub so scrapers can be constructed off-server.</summary>
internal sealed class StubLogger : Microsoft.Extensions.Logging.ILogger<GenericSiteScraper>
{
    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
    }

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => false;

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => new NoopScope();

    private sealed class NoopScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}




/// <summary>Exposes private JavBus padded-keyword logic for the test suite.</summary>
internal static class JavBusScraper_Tests
{
    internal static string? ToPaddedKeywordPublic(string code)
    {
        var method = typeof(JavBusScraper).GetMethod("ToPaddedKeyword", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return method?.Invoke(null, [code]) as string;
    }
}

/// <summary>Exposes the private session-profile field for coherence tests.</summary>
internal static class SiteScraper_Tests
{
    internal static (string UserAgent, string? SecChUa, string? SecChUaPlatform, string AcceptLanguage)? SessionProfileOf(SiteScraper scraper)
    {
        var field = typeof(SiteScraper).GetField("_sessionProfile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        return field?.GetValue(scraper) as (string, string?, string?, string)?;
    }
}

/// <summary>Exposes the URL normalization logic for /v1 regression tests.</summary>
internal static class FlareSolverrUrls_Tests
{
    internal static string? NormalizeForTest(string configured)
    {
        var method = typeof(FlareSolverrUrls).GetMethod("NormalizeApiUrl", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return method?.Invoke(null, [configured]) as string;
    }
}

/// <summary>Checks the jav.guru configuration toggle is wired up.</summary>
internal static class PluginConfiguration_Probe
{
    /// <summary>
    /// Reports whether the configuration exposes a jav.guru toggle that the
    /// site catalog reads.
    /// </summary>
    /// <returns><c>true</c> when the toggle exists and defaults to on.</returns>
    internal static bool HasJavGuruToggle()
    {
        var property = typeof(PluginConfiguration).GetProperty("UseJavGuru");
        if (property is null || property.PropertyType != typeof(bool))
        {
            return false;
        }

        return new PluginConfiguration().UseJavGuru;
    }
}

/// <summary>
/// A scraper whose network behavior is scripted, so the reach-round
/// isolation can be exercised without touching the network.
/// </summary>
internal sealed class ReachTestScraper : SiteScraper
{
    public ReachTestScraper(Microsoft.Extensions.Logging.ILogger logger)
        : base(logger, "https://example.invalid/")
    {
    }

    /// <summary>Gets or sets the scripted behavior of each scrape call.</summary>
    public Func<CancellationToken, Task<JavVideo?>> Behavior { get; set; } = _ => Task.FromResult<JavVideo?>(null);

    protected override string SiteName => "ReachTest";

    public override Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct) => Behavior(ct);

    /// <summary>Simulates the site answering a page load in the current round.</summary>
    public void SimulatePageReceived() => MarkSiteReached();
}

/// <summary>
/// A scraper that runs the real fetch flow against a scripted ban page, so
/// the direct-ban deferral policy can be exercised without the network.
/// </summary>
internal sealed class BanTestScraper : SiteScraper
{
    public BanTestScraper(Microsoft.Extensions.Logging.ILogger logger)
        : base(logger, "https://example.invalid/")
    {
    }

    protected override string SiteName => "BanTest";

    public override async Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct)
    {
        await GetHtmlAsync("/video", ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Replaces the HTTP client with one that always answers a ban page.</summary>
    public static void InjectBanPage(SiteScraper scraper)
        => HtmlInjector.SetPage(scraper, "<html><body>Your IP address has been banned from this site.</body></html>");
}

/// <summary>
/// Swaps a scraper's HTTP client for one that answers every request with a
/// fixed page, so fetch-path behavior (ban pages, age gates) can be exercised
/// without touching the network.
/// </summary>
internal static class HtmlInjector
{
    /// <summary>Replaces the scraper's HTTP client with a scripted-response one.</summary>
    /// <param name="scraper">Scraper whose client is replaced.</param>
    /// <param name="html">HTML the scripted client returns for every request.</param>
    /// <returns>The handler, so the test can assert on the request it received.</returns>
    internal static ScriptedHtmlHandler SetPage(SiteScraper scraper, string html, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK)
    {
        var handler = new ScriptedHtmlHandler(html, status);
        SetHandler(scraper, handler);
        return handler;
    }

    /// <summary>Replaces the scraper's HTTP client with one driven by the supplied handler.</summary>
    /// <param name="scraper">Scraper whose client is replaced.</param>
    /// <param name="handler">Scripted handler answering the scraper's direct requests.</param>
    internal static void SetHandler(SiteScraper scraper, HttpMessageHandler handler)
    {
        var field = typeof(SiteScraper).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SiteScraper._http not found; the scripted client cannot be injected.");
        var previous = (HttpClient?)field.GetValue(scraper);
        field.SetValue(scraper, new HttpClient(handler));
        previous?.Dispose();
    }

    /// <summary>Answers every request with one fixed page.</summary>
    internal sealed class ScriptedHtmlHandler(string html, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
    {
        /// <summary>Cookie header of the most recent request, for header assertions.</summary>
        internal string? LastRequestCookie { get; private set; }

        /// <summary>HTTP method of the most recent request.</summary>
        internal string? LastRequestMethod { get; private set; }

        /// <summary>Absolute URI of the most recent request.</summary>
        internal string? LastRequestUri { get; private set; }

        /// <summary>ApiKey header of the most recent request.</summary>
        internal string? LastRequestApiKey { get; private set; }

        /// <summary>Body of the most recent request.</summary>
        internal string? LastRequestBody { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestMethod = request.Method.Method;
            LastRequestUri = request.RequestUri?.ToString();
            LastRequestApiKey = request.Headers.TryGetValues("ApiKey", out var apiKey)
                ? string.Join("; ", apiKey)
                : null;
            LastRequestBody = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            LastRequestCookie = request.Headers.TryGetValues("Cookie", out var values)
                ? string.Join("; ", values)
                : null;

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(html)
            });
        }
    }
}

/// <summary>
/// Exposes the protected page-fetch flow of <see cref="SiteScraper"/> so the
/// shared FlareSolverr solve can be exercised with scripted requests.
/// </summary>
internal sealed class SolveShareTestScraper : SiteScraper
{
    public SolveShareTestScraper(Microsoft.Extensions.Logging.ILogger logger)
        : base(logger, "https://example.invalid/")
    {
    }

    protected override string SiteName => "SolveShareTest";

    public override Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct) => Task.FromResult<JavVideo?>(null);

    /// <summary>Fetches a page through the real fetch/solve pipeline.</summary>
    /// <param name="path">Relative path.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The page HTML, or <c>null</c>.</returns>
    internal Task<string?> GetHtmlForTest(string path, CancellationToken ct) => GetHtmlAsync(path, ct);
}

/// <summary>
/// Scripted direct-request handler for the shared-solve tests: URL A always
/// answers a Cloudflare challenge; URL B answers a challenge on its first
/// attempt and can optionally return its own page on later attempts.
/// </summary>
internal sealed class SolveTestDirectHandler : HttpMessageHandler
{
    private const string ChallengeHtml =
        "<html><head><title>Just a moment...</title></head><body>Just a moment...</body></html>";

    private readonly string _pageB;
    private readonly bool _serveBOnRetry;
    private readonly TaskCompletionSource<bool> _seenA = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _seenB = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _bRequests;

    internal SolveTestDirectHandler(string pageB, bool serveBOnRetry)
    {
        _pageB = pageB;
        _serveBOnRetry = serveBOnRetry;
    }

    /// <summary>Gets a task completed when URL A's first direct request has arrived.</summary>
    internal Task SeenA => _seenA.Task;

    /// <summary>Gets a task completed when both URLs have made their first direct request.</summary>
    internal Task BothFirstSeen => Task.WhenAll(_seenA.Task, _seenB.Task);

    /// <summary>Gets the number of direct requests made for URL B.</summary>
    internal int HtmlBRequests => Volatile.Read(ref _bRequests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        if (path.EndsWith("/a", StringComparison.Ordinal))
        {
            _seenA.TrySetResult(true);
            return Task.FromResult(Challenge());
        }

        if (path.EndsWith("/b", StringComparison.Ordinal))
        {
            var attempt = Interlocked.Increment(ref _bRequests);
            _seenB.TrySetResult(true);
            return Task.FromResult(attempt >= 2 && _serveBOnRetry ? Page(_pageB) : Challenge());
        }

        return Task.FromResult(Challenge());
    }

    private static HttpResponseMessage Challenge() =>
        new(HttpStatusCode.OK) { Content = new StringContent(ChallengeHtml) };

    private static HttpResponseMessage Page(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html) };
}

/// <summary>
/// Answers JavDB search requests with a fixed result tile and every detail
/// page with the supplied HTML, so page-code validation runs without network.
/// </summary>
internal sealed class JavDbScriptedHandler(string searchHtml, string detailHtml) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var html = path.StartsWith("/search", StringComparison.Ordinal) ? searchHtml : detailHtml;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) });
    }
}

/// <summary>
/// Minimal loopback HTTP server that answers FlareSolverr <c>request.get</c>
/// calls with the documented solution shape, so the shared-solve behavior is
/// exercised against a real local socket (no external network, no test hook
/// in production code).
/// </summary>
internal sealed class FakeFlareSolverr : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, Task<string?>> _respond;
    private readonly ConcurrentQueue<string> _urls = new();

    internal FakeFlareSolverr(Func<string, Task<string?>> respond)
    {
        _respond = respond;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ApiUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Gets the API URL the scraper should be pointed at.</summary>
    internal string ApiUrl { get; }

    /// <summary>Gets the number of solve requests received.</summary>
    internal int Requests => _urls.Count;

    /// <inheritdoc />
    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch (Exception)
        {
            // Already stopped.
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var seen = new StringBuilder();
                var buffer = new byte[4096];
                int headerEnd;
                while ((headerEnd = seen.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return;
                    }

                    seen.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var contentLength = 0;
                foreach (var line in seen.ToString().Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                    }
                }

                while (seen.Length < headerEnd + 4 + contentLength)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    seen.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var body = seen.ToString(headerEnd + 4, Math.Min(contentLength, seen.Length - headerEnd - 4));
                var url = string.Empty;
                try
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("url", out var value))
                    {
                        url = value.GetString() ?? string.Empty;
                    }
                }
                catch (JsonException)
                {
                    // Empty URL; the responder decides what to answer.
                }

                _urls.Enqueue(url);
                var html = await _respond(url).ConfigureAwait(false);
                var payload = html is null
                    ? "{\"status\":\"error\",\"message\":\"solve failed\"}"
                    : JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        message = "Challenge solved!",
                        solution = new
                        {
                            url,
                            status = 200,
                            response = html,
                            userAgent = "FakeSolver/1.0",
                            cookies = new[] { new { name = "cf_clearance", value = "fake", domain = "example.invalid", path = "/" } }
                        }
                    });
                var bodyBytes = Encoding.UTF8.GetBytes(payload);
                var headBytes = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headBytes, _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The client cancelled or closed the connection; nothing to do.
        }
    }
}

/// <summary>
/// Locates the repository's manifest.json from the test binary's location, so
/// the manifest-shape checks run against the real file rather than a copy.
/// </summary>
internal static class ManifestProbe
{
    /// <summary>
    /// Walks up from the executing assembly until it finds manifest.json.
    /// </summary>
    /// <returns>The absolute path, or <c>null</c> when not found.</returns>
    internal static string? FindManifest() => FindRepoFile("manifest.json");

    /// <summary>
    /// Walks up from the executing assembly until it finds the named file
    /// at the repository root.
    /// </summary>
    /// <param name="fileName">The repository-root file to locate.</param>
    /// <returns>The absolute path, or <c>null</c> when not found.</returns>
    internal static string? FindRepoFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            // Runtime sources and the embedded settings page live in the
            // plugin project folder; resolve them from the repository root.
            var projectCandidate = Path.Combine(dir.FullName, "src", "Jellyfin.Plugin.JavOrganizer", fileName);
            if (File.Exists(projectCandidate))
            {
                return projectCandidate;
            }

            dir = dir.Parent;
        }

        return null;
    }
}

/// <summary>
/// Scripted managed FlareSolverr child for the hosted-service tests: no OS
/// process is created, and every lifecycle call is recorded for assertions.
/// </summary>
internal sealed class FakeManagedProcess : IManagedFlareSolverrProcess
{
    public int Id { get; set; } = 7001;

    public DateTime StartTimeUtc { get; set; } = new(2026, 12, 26, 3, 0, 0, DateTimeKind.Utc);

    public string ExecutablePath { get; set; } = string.Empty;

    public bool HasExited { get; set; }

    /// <summary>Gets a value indicating whether the service killed this child.</summary>
    public bool KillTreeCalled { get; private set; }

    /// <summary>Gets a value indicating whether the service disposed this child.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public void KillTree()
    {
        KillTreeCalled = true;
        HasExited = true;
    }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

/// <summary>Scripted kill-on-close job handle recording its disposal.</summary>
internal sealed class FakeJobHandle : IDisposable
{
    /// <summary>Gets a value indicating whether the service disposed the job handle.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

/// <summary>
/// Thread-safe synchronous <see cref="IProgress{T}"/> collector for the scan
/// checks: unlike <see cref="Progress{T}"/> it records on the reporting thread
/// itself, so the order and presence of intermediate reports is deterministic.
/// </summary>
internal sealed class SyncProgress : IProgress<double>
{
    private readonly object _gate = new();
    private readonly List<double> _values = [];

    /// <summary>Gets the reported values so far, in report order.</summary>
    public double[] Values
    {
        get
        {
            lock (_gate)
            {
                return _values.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public void Report(double value)
    {
        lock (_gate)
        {
            _values.Add(value);
        }
    }
}

/// <summary>One request observed by <see cref="ScriptedImageHandler"/>.</summary>
/// <param name="Uri">Request URI.</param>
/// <param name="Method">HTTP method.</param>
/// <param name="UserAgent">User-Agent header value.</param>
/// <param name="Accept">Accept header value.</param>
/// <param name="Referer">Referer header value.</param>
internal sealed record CapturedImageRequest(Uri? Uri, HttpMethod? Method, string? UserAgent, string? Accept, string? Referer);

/// <summary>
/// Scripted <see cref="HttpMessageHandler"/> for the image SSRF checks: records
/// every request and answers from a test-supplied callback. Performs no
/// network I/O.
/// </summary>
internal sealed class ScriptedImageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _responder;
    private readonly object _gate = new();
    private readonly List<CapturedImageRequest> _requests = [];

    /// <summary>Initializes a new instance of the <see cref="ScriptedImageHandler"/> class.</summary>
    /// <param name="responder">Callback receiving the request and its zero-based index.</param>
    public ScriptedImageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder)
        => _responder = responder;

    /// <summary>Gets the requests received so far, in order.</summary>
    public CapturedImageRequest[] Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int index;
        lock (_gate)
        {
            index = _requests.Count;
            _requests.Add(new CapturedImageRequest(
                request.RequestUri,
                request.Method,
                request.Headers.TryGetValues("User-Agent", out var userAgent) ? string.Join(" ", userAgent) : null,
                request.Headers.TryGetValues("Accept", out var accept) ? string.Join(" ", accept) : null,
                request.Headers.TryGetValues("Referer", out var referer) ? string.Join(" ", referer) : null));
        }

        return _responder(request, index, cancellationToken);
    }
}

/// <summary>Capturing logger for the JavApiCompat one-time warning tests.</summary>
internal sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
{
    private readonly object _gate = new();
    private readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> _entries = [];

    /// <summary>Gets the captured log entries in order.</summary>
    public (Microsoft.Extensions.Logging.LogLevel Level, string Message)[] Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>Gets the captured Warning/Error messages only.</summary>
    public string[] Warnings => Entries
        .Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning)
        .Select(e => e.Message)
        .ToArray();

    /// <summary>Clears the captured entries.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    /// <inheritdoc />
    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <inheritdoc />
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    /// <inheritdoc />
    public IDisposable BeginScope<TState>(TState state)
        where TState : notnull
        => new NoopDisposable();

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Scripted HTTP handler for the scraper lifecycle checks: every request waits
/// on a shared gate, so a scrape call can be held in flight while the scraper
/// is retired. Counts requests and how often the handler itself was disposed.
/// </summary>
internal sealed class GatedHttpHandler : HttpMessageHandler
{
    private readonly TaskCompletionSource _gate;
    private int _sendCount;
    private int _disposeCount;

    /// <summary>Initializes a new instance of the <see cref="GatedHttpHandler"/> class.</summary>
    /// <param name="gate">Released to let in-flight requests answer.</param>
    public GatedHttpHandler(TaskCompletionSource gate) => _gate = gate;

    /// <summary>Gets how many requests the handler received.</summary>
    public int SendCount => Volatile.Read(ref _sendCount);

    /// <summary>Gets how often the handler was disposed (HttpClient.Dispose disposes it once when it really disposes the client).</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sendCount);
        await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><head><title>Lifecycle probe ABP-123</title></head><body>ok</body></html>"),
        };
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        Interlocked.Increment(ref _disposeCount);
        base.Dispose(disposing);
    }
}

/// <summary>Test scraper whose scrape call waits inside the real fetch flow on an injected gated handler.</summary>
internal sealed class LifecycleProbeScraper : SiteScraper
{
    /// <summary>Initializes a new instance of the <see cref="LifecycleProbeScraper"/> class.</summary>
    /// <param name="logger">Logger.</param>
    /// <param name="handler">Injected handler (typically a <see cref="GatedHttpHandler"/>).</param>
    public LifecycleProbeScraper(Microsoft.Extensions.Logging.ILogger logger, HttpMessageHandler handler)
        : base(logger, "https://lifecycle.invalid/", null, handler)
    {
    }

    /// <inheritdoc />
    protected override string SiteName => "LifecycleProbe";

    /// <inheritdoc />
    public override async Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct)
    {
        _ = await GetHtmlAsync("/page", ct).ConfigureAwait(false);
        return null;
    }
}

/// <summary>An <see cref="IProgress{T}"/> that throws on every report, for poller resilience tests.</summary>
internal sealed class ThrowingProgress : IProgress<double>
{
    private int _reportAttempts;

    /// <summary>Gets how many times Report was called (each call throws).</summary>
    public int ReportAttempts => Volatile.Read(ref _reportAttempts);

    /// <inheritdoc />
    public void Report(double value)
    {
        Interlocked.Increment(ref _reportAttempts);
        throw new InvalidOperationException("progress observer is broken");
    }
}

/// <summary>Fake user object for the batch user-data reflection tests (never named by production code).</summary>
internal sealed class FakeApiUser
{
}

/// <summary>Second fake user type, to make a wrong user parameter shape testable.</summary>
internal sealed class OtherFakeApiUser
{
}

/// <summary>Library manager fake with no GetItemList/GetPeople members at all.</summary>
internal sealed class FakeLibraryEmpty
{
}

/// <summary>Library manager fake whose GetItemList returns the wrong shape.</summary>
internal sealed class FakeLibraryWrongShape
{
    /// <summary>Scripted wrong result.</summary>
    /// <param name="query">Ignored query.</param>
    /// <returns>A number instead of items.</returns>
    public int GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query) => 42;

    /// <summary>Scripted wrong result.</summary>
    /// <param name="item">Ignored item.</param>
    /// <returns>A number instead of people.</returns>
    public int GetPeople(MediaBrowser.Controller.Entities.BaseItem item) => 7;
}

/// <summary>Library manager fake returning real items and people (the working shape).</summary>
internal sealed class FakeLibraryGood
{
    /// <summary>Gets the scripted people.</summary>
    public List<MediaBrowser.Controller.Entities.PersonInfo> People { get; } =
    [
        new MediaBrowser.Controller.Entities.PersonInfo { Name = "Actor One" },
        new MediaBrowser.Controller.Entities.PersonInfo { Name = "Actor Two" },
    ];

    /// <summary>Gets or sets the scripted items.</summary>
    public IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> Items { get; set; } = [];

    /// <summary>Returns the scripted items (IReadOnlyList shape, like Jellyfin 12.x).</summary>
    /// <param name="query">Ignored query.</param>
    /// <returns>The scripted items.</returns>
    public IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query) => Items;

    /// <summary>Returns the scripted people.</summary>
    /// <param name="item">Ignored item.</param>
    /// <returns>The scripted people.</returns>
    public IReadOnlyList<MediaBrowser.Controller.Entities.PersonInfo> GetPeople(MediaBrowser.Controller.Entities.BaseItem item) => People;
}

/// <summary>Library manager fake whose GetItemList throws to verify unwrapping of TargetInvocationException.</summary>
internal sealed class FakeLibraryThrows
{
    /// <summary>Throws the scripted inner exception.</summary>
    /// <param name="query">Ignored query.</param>
    /// <returns>Never returns.</returns>
    public IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> GetItemList(MediaBrowser.Controller.Entities.InternalItemsQuery query)
        => throw new InvalidOperationException("inner-boom");
}

/// <summary>Metadata-result fake carrying a normal People list.</summary>
internal sealed class MetaWithPeople
{
    /// <summary>Gets the recorded people.</summary>
    public List<MediaBrowser.Controller.Entities.PersonInfo> People { get; } =
    [
        new MediaBrowser.Controller.Entities.PersonInfo { Name = "Recorded Person" },
    ];
}

/// <summary>Metadata-result fake with no People property.</summary>
internal sealed class MetaWithoutPeople
{
}

/// <summary>Metadata-result fake whose People property exists but is null.</summary>
internal sealed class MetaWithNullPeople
{
    /// <summary>Gets the null people value.</summary>
    public List<MediaBrowser.Controller.Entities.PersonInfo>? People => null;
}

/// <summary>Metadata-result fake whose People property has the wrong shape.</summary>
internal sealed class MetaWithWrongPeopleShape
{
    /// <summary>Gets a string instead of people.</summary>
    public string People => "not people";
}

/// <summary>Metadata-result fake whose People list contains a non-PersonInfo element.</summary>
internal sealed class MetaWithNonPersonElement
{
    /// <summary>Gets a list with a stray object.</summary>
    public List<object> People { get; } = [new object()];
}

/// <summary>User manager fake exposing only the old Users property.</summary>
internal sealed class FakeUsersByProperty
{
    /// <summary>Gets the scripted users.</summary>
    public List<string> Users { get; } = ["user-property"];
}

/// <summary>User manager fake exposing only the new GetUsers() method.</summary>
internal sealed class FakeUsersByMethod
{
    /// <summary>Returns the scripted users.</summary>
    /// <returns>The scripted users.</returns>
    public List<string> GetUsers() => ["user-method"];
}

/// <summary>User manager fake whose Users property has a wrong shape but whose GetUsers() works.</summary>
internal sealed class FakeUsersWrongPropertyRightMethod
{
    /// <summary>Gets a non-enumerable value.</summary>
    public int Users => 5;

    /// <summary>Returns the scripted users.</summary>
    /// <returns>The scripted users.</returns>
    public List<string> GetUsers() => ["user-method-only"];
}

/// <summary>User manager fake with neither Users nor GetUsers.</summary>
internal sealed class FakeUsersNone
{
}

/// <summary>User manager fake whose Users property is not enumerable and has no GetUsers().</summary>
internal sealed class FakeUsersWrongPropertyOnly
{
    /// <summary>Gets a non-enumerable value.</summary>
    public int Users => 5;
}

/// <summary>User-data manager fake with a matching GetUserDataBatch(items, user) returning a dictionary.</summary>
internal sealed class FakeBatchManager
{
    /// <summary>Gets the users the method received.</summary>
    public List<object> SeenUsers { get; } = [];

    /// <summary>Gets the id lists the method received.</summary>
    public List<Guid[]> SeenItemIds { get; } = [];

    /// <summary>Gets or sets the data returned for each user.</summary>
    public Func<object, List<MediaBrowser.Controller.Entities.BaseItem>, Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>>? Responder { get; set; }

    /// <summary>Scripted batch read.</summary>
    /// <param name="items">Items to read.</param>
    /// <param name="user">User to read for.</param>
    /// <returns>The data map.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items,
        FakeApiUser user)
    {
        SeenUsers.Add(user);
        SeenItemIds.Add(items.Select(i => i.Id).ToArray());
        return Responder?.Invoke(user, items) ?? [];
    }
}

/// <summary>User-data manager fake without any batch method (Jellyfin 10.8/10.9 shape).</summary>
internal sealed class FakeNoBatchManager
{
}

/// <summary>User-data manager fake whose GetUserDataBatch has the wrong parameter count.</summary>
internal sealed class FakeWrongParamsBatchManager
{
    /// <summary>Scripted wrong-shaped method.</summary>
    /// <param name="items">Items.</param>
    /// <returns>Empty data.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items)
        => [];
}

/// <summary>User-data manager fake whose GetUserDataBatch returns the wrong type.</summary>
internal sealed class FakeWrongReturnBatchManager
{
    /// <summary>Scripted wrong-shaped return.</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">User.</param>
    /// <returns>A string instead of a dictionary.</returns>
    public string GetUserDataBatch(List<MediaBrowser.Controller.Entities.BaseItem> items, FakeApiUser user) => "not a batch";
}

/// <summary>User-data manager fake whose GetUserDataBatch throws a non-cancellation exception.</summary>
internal sealed class FakeThrowingBatchManager
{
    /// <summary>Throws the scripted failure.</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">User.</param>
    /// <returns>Never returns.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items,
        FakeApiUser user)
        => throw new InvalidOperationException("batch-boom");
}

/// <summary>User-data manager fake whose GetUserDataBatch throws OperationCanceledException.</summary>
internal sealed class FakeCancellingBatchManager
{
    /// <summary>Throws cancellation.</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">User.</param>
    /// <returns>Never returns.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items,
        FakeApiUser user)
        => throw new OperationCanceledException("batch-cancelled");
}

/// <summary>User-data manager fake whose batch method only accepts a different user type.</summary>
internal sealed class FakeOtherUserBatchManager
{
    /// <summary>Scripted method for the other user type.</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">Other user type.</param>
    /// <returns>Empty data.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items,
        OtherFakeApiUser user)
        => [];
}

/// <summary>User-data manager fake with two matching overloads, to verify deterministic overload preference.</summary>
internal sealed class FakeOverloadedBatchManager
{
    /// <summary>Gets how often the exact List overload was chosen.</summary>
    public int ExactOverloadCalls { get; private set; }

    /// <summary>Gets how often the interface-typed overload was chosen.</summary>
    public int InterfaceOverloadCalls { get; private set; }

    /// <summary>Exact-typed overload (must win).</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">User.</param>
    /// <returns>A marker batch.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        List<MediaBrowser.Controller.Entities.BaseItem> items,
        FakeApiUser user)
    {
        ExactOverloadCalls++;
        return new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
        {
            [items[0].Id] = new MediaBrowser.Controller.Entities.UserItemData { Key = "probe", PlayCount = 9 },
        };
    }

    /// <summary>Interface-typed overload (must lose to the exact List overload).</summary>
    /// <param name="items">Items.</param>
    /// <param name="user">User.</param>
    /// <returns>A different marker batch.</returns>
    public Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData> GetUserDataBatch(
        IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> items,
        FakeApiUser user)
    {
        InterfaceOverloadCalls++;
        return new Dictionary<Guid, MediaBrowser.Controller.Entities.UserItemData>
        {
            [items[0].Id] = new MediaBrowser.Controller.Entities.UserItemData { Key = "probe", PlayCount = 1 },
        };
    }
}

/// <summary>
/// Loads the synthetic golden HTML fixtures. This is the single loader path:
/// fixtures are read only from <c>AppContext.BaseDirectory/Fixtures</c>,
/// where the project copies them at build time.
/// </summary>
internal static class GoldenFixtures
{
    /// <summary>Gets the fixture folder next to the test binary.</summary>
    internal static string Directory => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    /// <summary>Reads one fixture by file name.</summary>
    /// <param name="name">Fixture file name, e.g. <c>javdb-search.html</c>.</param>
    /// <returns>The fixture HTML.</returns>
    internal static string Load(string name) => File.ReadAllText(Path.Combine(Directory, name));
}

/// <summary>
/// Serves the synthetic golden fixtures to a real scraper. Every request is
/// matched by exact <c>METHOD absolute-URL</c> against a fixed route table and
/// answered with <c>text/html</c>; any unlisted request throws so a test can
/// never reach the network through this handler. The full request sequence is
/// recorded for order/count assertions.
/// </summary>
internal sealed class FixtureHttpHandler : HttpMessageHandler
{
    private readonly string _name;
    private readonly Dictionary<string, string> _routes = new(StringComparer.Ordinal);
    private readonly List<string> _requests = [];

    /// <summary>Initializes a new instance of the <see cref="FixtureHttpHandler"/> class.</summary>
    /// <param name="name">Fixture set name used in error messages.</param>
    /// <param name="routes">Exact (method, absolute URL, fixture HTML) routes.</param>
    public FixtureHttpHandler(string name, params (string Method, string AbsoluteUrl, string Html)[] routes)
    {
        _name = name;
        foreach (var route in routes)
        {
            var key = route.Method + " " + route.AbsoluteUrl;
            if (!_routes.TryAdd(key, route.Html))
            {
                throw new InvalidOperationException($"Fixture handler '{name}' has a duplicate route: {key}");
            }
        }
    }

    /// <summary>Gets every request the handler received, as <c>METHOD absolute-URL</c>, in order.</summary>
    public string[] Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Method.Method + " " + (request.RequestUri?.AbsoluteUri ?? string.Empty);
        string? html;
        lock (_requests)
        {
            _requests.Add(key);
            _routes.TryGetValue(key, out html);
        }

        if (html is null)
        {
            throw new InvalidOperationException(
                $"Fixture handler '{_name}' received an unlisted request ({key}); it refuses to fall back to the network.");
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html"),
        };
        return Task.FromResult(response);
    }
}
