using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JavOrganizer;

/// <summary>
/// Queries a stash-box instance (StashDB by default, or any other instance
/// such as a JAV-focused one) over its GraphQL API by product code.
/// </summary>
/// <remarks>
/// <para>
/// stash-box has no per-code URL; the free-text <c>searchScene(term)</c>
/// query is what matches a product code, and every returned scene is then
/// verified against its own code so a fuzzy hit for a different title never
/// becomes a record. The instance is curated, so the record is rich: studio,
/// performers with gender (which is what makes the actresses / male actors
/// split possible), tags, date, runtime and a cover image.
/// </para>
/// <para>
/// The endpoint and API key are settings: the key is required (the API
/// answers 200 with a GraphQL "not authorized" error without it), and the
/// endpoint is configurable so the same scraper works with another stash-box
/// catalogue.
/// </para>
/// </remarks>
public sealed class StashDbScraper(ILogger logger) : SiteScraper(logger, "https://stashdb.org/graphql")
{
    /// <summary>Default stash-box GraphQL endpoint.</summary>
    internal const string DefaultEndpoint = "https://stashdb.org/graphql";

    /// <summary>
    /// Environment variable holding the API key, for headless setups where
    /// nobody opens the settings page (Docker, CI). The settings value wins.
    /// </summary>
    internal const string ApiKeyVariable = "JAVORGANIZER_STASHDB_API_KEY";

    /// <summary>
    /// The lookup query: free-text search, then only the fields the plugin
    /// maps. Kept as one constant so the request shape is reviewable at a
    /// glance.
    /// </summary>
    private const string SearchQuery = """
        query JavOrganizerSearch($term: String!) {
          searchScene(term: $term, limit: 10) {
            id
            code
            title
            release_date
            duration
            director
            studio { name }
            performers { performer { name gender } }
            tags { name }
            images { url }
            urls { url }
          }
        }
        """;

    /// <inheritdoc />
    protected override string SiteName => "StashDB";

    /// <summary>
    /// Resolves the stash-box API key: the saved setting wins, the environment
    /// variable is the headless fallback. The factory uses this too, so the
    /// site is registered and healthy exactly when a key exists — no matter
    /// where it came from.
    /// </summary>
    /// <param name="config">Effective plugin configuration.</param>
    /// <returns>The key, or an empty string when none is configured.</returns>
    internal static string ResolveApiKey(PluginConfiguration config)
    {
        var configured = config.StashDbApiKey?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return Environment.GetEnvironmentVariable(ApiKeyVariable)?.Trim() ?? string.Empty;
    }

    /// <inheritdoc />
    public override async Task<JavVideo?> FindByCodeAsync(string code, CancellationToken ct)
    {
        var config = Plugin.EffectiveConfiguration;
        var apiKey = ResolveApiKey(config);
        if (apiKey.Length == 0)
        {
            Logger.LogDebug("{Site}: no API key configured; skipping", SiteName);
            return null;
        }

        var keyword = JavCodeParser.ToSearchKeyword(code);
        if (keyword.Length == 0)
        {
            return null;
        }

        var normalized = JavCodeParser.Normalize(code);
        var endpoint = string.IsNullOrWhiteSpace(config.StashDbUrl)
            ? DefaultEndpoint
            : config.StashDbUrl.Trim();
        var payload = JsonSerializer.Serialize(new
        {
            query = SearchQuery,
            variables = new { term = keyword }
        });

        var body = await PostJsonAsync(endpoint, payload, "ApiKey", apiKey, ct).ConfigureAwait(false);
        if (body is null)
        {
            return null;
        }

        if (body.Contains("\"errors\"", StringComparison.Ordinal))
        {
            // GraphQL answers 200 with an errors array for query-level
            // problems; surface it instead of silently reporting "no match".
            Logger.LogWarning(
                "{Site}: query returned errors for '{Code}': {Body}",
                SiteName,
                normalized,
                body.Length > 240 ? body[..240] : body);
            return null;
        }

        return ParseSearchJson(body, normalized);
    }

    /// <summary>
    /// Picks the scene whose own code matches the request and maps it onto a
    /// <see cref="JavVideo"/>. Split out as a pure function so the mapping is
    /// testable against a recorded response without any network access.
    /// </summary>
    /// <param name="json">GraphQL response body.</param>
    /// <param name="normalized">Canonical requested code.</param>
    /// <returns>The mapped record, or <c>null</c> when no scene matches.</returns>
    internal static JavVideo? ParseSearchJson(string json, string normalized)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("searchScene", out var scenes)
            || scenes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var scene in scenes.EnumerateArray())
        {
            var title = String(scene, "title");
            var sceneCode = SceneCode(scene, title);

            if (sceneCode.Length == 0 || !GenericSiteScraper.CodesAgree(sceneCode, normalized))
            {
                continue;
            }

            var video = new JavVideo
            {
                Code = normalized,
                Title = title.Length > 0 ? title : sceneCode,
                Director = String(scene, "director"),
                Maker = String(scene, "studio", "name"),
                CoverUrl = FirstImageUrl(scene),
            };

            var date = String(scene, "release_date");
            if (date.Length >= 10
                && DateTime.TryParseExact(
                    date[..10],
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var released))
            {
                video.ReleaseDate = released;
            }

            if (scene.TryGetProperty("duration", out var duration)
                && duration.ValueKind == JsonValueKind.Number
                && duration.TryGetInt32(out var seconds)
                && seconds > 0)
            {
                video.RuntimeMinutes = Math.Max(1, seconds / 60);
            }

            ReadPerformers(scene, video);
            video.Genres = ArrayOfStrings(scene, "tags", "name");

            return video;
        }

        return null;
    }

    /// <summary>
    /// Resolves the code a scene names. stash-box fills <c>code</c> for most
    /// scenes, but JAV entries often leave it empty and carry the code only in
    /// a source URL (javbus/javdb links), so the URLs are the last resort.
    /// </summary>
    /// <param name="scene">Scene JSON element.</param>
    /// <param name="title">Already-read title.</param>
    /// <returns>Canonical code, or an empty string.</returns>
    private static string SceneCode(JsonElement scene, string title)
    {
        var code = JavCodeParser.Normalize(String(scene, "code"));
        if (code.Length == 0)
        {
            code = JavCodeParser.Normalize(JavCodeParser.ExtractCode(title) ?? string.Empty);
        }

        if (code.Length == 0
            && scene.TryGetProperty("urls", out var urls)
            && urls.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in urls.EnumerateArray())
            {
                // stash-box serialises urls as objects ({ url, site }); a bare
                // string is tolerated so older/other instances still match.
                var url = entry.ValueKind == JsonValueKind.String
                    ? entry.GetString()
                    : String(entry, "url");
                code = JavCodeParser.Normalize(JavCodeParser.ExtractCode(url) ?? string.Empty);
                if (code.Length > 0)
                {
                    break;
                }
            }
        }

        return code;
    }

    /// <summary>
    /// Reads the scene's performers into the gender-separated lists, which is
    /// the whole point of this source: stash-box records each performer's
    /// gender, where the streaming sites list one unseparated cast.
    /// </summary>
    /// <param name="scene">Scene JSON element.</param>
    /// <param name="video">Record being built.</param>
    private static void ReadPerformers(JsonElement scene, JavVideo video)
    {
        if (!scene.TryGetProperty("performers", out var performers)
            || performers.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var credit in performers.EnumerateArray())
        {
            if (!credit.TryGetProperty("performer", out var performer)
                || performer.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = String(performer, "name");
            if (name.Length == 0)
            {
                continue;
            }

            var gender = String(performer, "gender");
            if (gender is "FEMALE" or "TRANSGENDER_FEMALE")
            {
                video.Actresses.Add(name);
            }
            else if (gender is "MALE" or "TRANSGENDER_MALE")
            {
                video.MaleActors.Add(name);
            }
        }

        video.Actresses = video.Actresses.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        video.MaleActors = video.MaleActors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Reads a nested string property defensively.</summary>
    /// <param name="element">Parent element.</param>
    /// <param name="path">Property names, outermost first.</param>
    /// <returns>The string, or an empty string when absent.</returns>
    private static string String(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return string.Empty;
            }
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : string.Empty;
    }

    /// <summary>Reads an array of objects into one string property each.</summary>
    /// <param name="element">Parent element.</param>
    /// <param name="arrayName">Array property name.</param>
    /// <param name="valueName">String property inside each item.</param>
    /// <returns>The non-empty values.</returns>
    private static List<string> ArrayOfStrings(JsonElement element, string arrayName, string valueName)
    {
        var values = new List<string>();
        if (!element.TryGetProperty(arrayName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return values;
        }

        foreach (var item in array.EnumerateArray())
        {
            var value = String(item, valueName);
            if (value.Length > 0 && !values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }

        return values;
    }

    /// <summary>Reads the first image URL of a scene.</summary>
    /// <param name="scene">Scene JSON element.</param>
    /// <returns>The URL, or <c>null</c> when the scene has no image.</returns>
    private static string? FirstImageUrl(JsonElement scene)
    {
        if (!scene.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var image in images.EnumerateArray())
        {
            var url = String(image, "url");
            if (url.Length > 0)
            {
                return url;
            }
        }

        return null;
    }
}
