using System.Text.Json;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// A name for a catalogue entry that came without one. Anime catalogues hand out some entries
/// (mostly Chinese and Korean ones known by a MAL id only) with the placeholder name "Unknown" and
/// no IMDb, TMDB or TVDB id. Jellyfin's TMDB and TVDB providers then look the entry up by that name
/// and year, match a real show called "Unknown", and replace the entry's name, poster, story and
/// episode titles with that show's. Such an entry takes the canonical title Kitsu gives it, and
/// <see cref="StremioMeta.NoNameSearch"/> keeps Jellyfin's providers away from it.
/// </summary>
public sealed class KitsuTitles(IHttpClientFactory http, ILogger<KitsuTitles> log)
{
    /// <summary>Kitsu's public API.</summary>
    public const string DefaultUrl = "https://kitsu.app/api/edge";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly string[] Placeholders = ["Unknown", "Untitled", "TBA", "N/A"];

    // Kitsu's names for the other catalogues' ids, for its mappings resource.
    private static readonly (string Prefix, string Site)[] MappingSites =
    [
        ("mal:", "myanimelist/anime"),
        ("anilist:", "anilist/anime"),
        ("anidb:", "anidb"),
    ];

    /// <summary>Whether a name is empty or a placeholder such as "Unknown".</summary>
    public static bool IsPlaceholder(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || Placeholders.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the entry is a film or show with a placeholder name and no IMDb, TMDB or TVDB id, so
    /// that Jellyfin could only find it by that name.
    /// </summary>
    public static bool NeedsTitle(StremioMeta meta)
    {
        if (meta.Type is not (StremioMediaType.Movie or StremioMediaType.Series))
            return false;
        var ids = meta.GetProviderIds();
        if (
            ids.ContainsKey(nameof(MetadataProvider.Imdb))
            || ids.ContainsKey(nameof(MetadataProvider.Tmdb))
            || ids.ContainsKey(nameof(MetadataProvider.Tvdb))
            || meta.Id.StartsWith("tvdb:", StringComparison.OrdinalIgnoreCase)
        )
            return false;
        return IsPlaceholder(meta.GetName());
    }

    /// <summary>
    /// The entry's Kitsu id: its own id, its default video (a film) or the one most of its
    /// episodes carry (<c>kitsu:49158:1</c>).
    /// </summary>
    public static string? KitsuId(StremioMeta meta)
    {
        static string? Of(string? id)
        {
            var parts = id?.Split(':');
            return
                parts is { Length: >= 2 }
                && parts[0].Equals("kitsu", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(parts[1], out _)
                ? parts[1]
                : null;
        }

        return Of(meta.Id)
            ?? Of(meta.BehaviorHints?.DefaultVideoId)
            ?? (meta.Videos ?? [])
                .Select(v => Of(v.Id))
                .OfType<string>()
                .GroupBy(id => id)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();
    }

    /// <summary>
    /// For an entry <see cref="NeedsTitle"/> names: sets <see cref="StremioMeta.NoNameSearch"/>
    /// and, when Kitsu answers, its canonical title. The rest of the entry (poster, episodes) is the
    /// catalogue's. Without an answer the entry keeps the catalogue's name, and still isn't looked up
    /// by it. Other entries are left as they are.
    /// </summary>
    public async Task NameAsync(StremioMeta meta, string? baseUrl, CancellationToken ct)
    {
        if (!NeedsTitle(meta))
            return;
        meta.NoNameSearch = true;

        var title = await LookupAsync(
                meta,
                string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl.TrimEnd('/'),
                ct
            )
            .ConfigureAwait(false);
        if (IsPlaceholder(title))
        {
            log.LogWarning(
                "{Id} has the placeholder name {Name} and Kitsu gave no title for it; it keeps that name and isn't looked up by it",
                meta.Id,
                meta.GetName()
            );
            return;
        }

        log.LogInformation(
            "{Id} has the placeholder name {Name}; named {Title} from Kitsu",
            meta.Id,
            meta.GetName(),
            title
        );
        meta.Name = title;
        meta.Title = null;
    }

    private async Task<string?> LookupAsync(StremioMeta meta, string baseUrl, CancellationToken ct)
    {
        if (KitsuId(meta) is { } kitsuId)
        {
            using var doc = await GetAsync($"{baseUrl}/anime/{kitsuId}", ct).ConfigureAwait(false);
            return doc is not null && doc.RootElement.TryGetProperty("data", out var data)
                ? Title(data)
                : null;
        }

        foreach (var (prefix, site) in MappingSites)
        {
            if (!meta.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var id = Uri.EscapeDataString(meta.Id[prefix.Length..]);
            using var doc = await GetAsync(
                    $"{baseUrl}/mappings?filter%5BexternalSite%5D={Uri.EscapeDataString(site)}&filter%5BexternalId%5D={id}&include=item",
                    ct
                )
                .ConfigureAwait(false);
            if (
                doc is null
                || !doc.RootElement.TryGetProperty("included", out var included)
                || included.ValueKind != JsonValueKind.Array
            )
                return null;
            return included
                .EnumerateArray()
                .Where(i => i.TryGetProperty("type", out var t) && t.GetString() == "anime")
                .Select(Title)
                .FirstOrDefault(t => t is not null);
        }

        return null;
    }

    private static string? Title(JsonElement anime) =>
        anime.ValueKind == JsonValueKind.Object
        && anime.TryGetProperty("attributes", out var attributes)
        && attributes.ValueKind == JsonValueKind.Object
        && attributes.TryGetProperty("canonicalTitle", out var title)
        && title.ValueKind == JsonValueKind.String
            ? title.GetString()?.Trim()
            : null;

    private async Task<JsonDocument?> GetAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/vnd.api+json");
            request.Headers.UserAgent.TryParseAdd(GelatoPlugin.UserAgent);
            using var response = await http.CreateClient(NamedClient.Default)
                .SendAsync(request, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                log.LogDebug("Kitsu answered {Status} for {Url}", (int)response.StatusCode, url);
                return null;
            }
            await using var body = await response
                .Content.ReadAsStreamAsync(timeout.Token)
                .ConfigureAwait(false);
            return await JsonDocument
                .ParseAsync(body, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is HttpRequestException or JsonException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested)
            )
        {
            log.LogDebug(ex, "Kitsu not reachable for {Url}", url);
            return null;
        }
    }
}
