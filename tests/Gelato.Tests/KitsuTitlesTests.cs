using System.Text.Json;
using Gelato.Services;
using Gelato.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Gelato.Tests;

/// <summary>
/// A catalogue entry with no IMDb, TMDB or TVDB id and a placeholder name ("Unknown") takes its
/// Kitsu title and is marked so Jellyfin's providers don't look it up by name: they matched real
/// shows called "Unknown" and replaced the entry's name, poster and story with theirs.
/// </summary>
public sealed class KitsuTitlesTests : IDisposable
{
    private readonly FakeAddon _kitsu = new(FakeAddon.Fixture("kitsu"));

    private KitsuTitles NewTitles() =>
        new(new PlainHttpClientFactory(), NullLogger<KitsuTitles>.Instance);

    public void Dispose() => _kitsu.Dispose();

    private static StremioMeta Meta(string json) =>
        JsonSerializer.Deserialize<StremioMeta>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        )!;

    private static StremioMeta UnknownShow(string kitsuId = "91011") =>
        Meta(
            $$"""
            {"id": "mal:91001", "type": "series", "name": "Unknown", "poster": "https://example.invalid/p.jpg",
             "videos": [{"id": "kitsu:{{kitsuId}}:1", "season": 1, "episode": 1, "title": "Episode 1"},
                        {"id": "kitsu:{{kitsuId}}:2", "season": 1, "episode": 2, "title": "Episode 2"}]}
            """
        );

    [Fact]
    public async Task Show_named_Unknown_with_only_a_mal_id_takes_the_kitsu_title_of_its_episodes()
    {
        var meta = UnknownShow();

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Kitsu Show Title", meta.GetName());
        Assert.True(meta.NoNameSearch);
        Assert.Equal("https://example.invalid/p.jpg", meta.Poster);
        Assert.Equal(["kitsu:91011:1", "kitsu:91011:2"], meta.Videos!.Select(v => v.Id));
    }

    [Fact]
    public async Task Film_named_Unknown_takes_the_kitsu_title_of_its_default_video()
    {
        var meta = Meta(
            """
            {"id": "mal:91004", "type": "movie", "name": "Unknown", "poster": "https://example.invalid/f.jpg",
             "behaviorHints": {"defaultVideoId": "kitsu:91014"}}
            """
        );

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Kitsu Film Title", meta.GetName());
        Assert.True(meta.NoNameSearch);
        Assert.Equal("https://example.invalid/f.jpg", meta.Poster);
    }

    [Fact]
    public async Task Film_without_a_kitsu_id_is_found_on_kitsu_by_its_mal_id()
    {
        var meta = Meta("""{"id": "mal:91005", "type": "movie", "title": "", "name": ""}""");

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Kitsu Mapped Film", meta.GetName());
        Assert.True(meta.NoNameSearch);
        Assert.Contains(_kitsu.Requests, r => r.Path == "/mappings");
    }

    [Fact]
    public async Task Entry_with_a_real_name_is_left_as_it_is()
    {
        var meta = UnknownShow();
        meta.Name = "Real Donghua";

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Real Donghua", meta.GetName());
        Assert.False(meta.NoNameSearch);
        Assert.Empty(_kitsu.Requests);
    }

    [Theory]
    [InlineData("imdb_id", "tt1234567")]
    [InlineData("_tmdbId", "222371")]
    [InlineData("_tvdbId", "432038")]
    public async Task Entry_named_Unknown_with_a_real_id_is_left_as_it_is(
        string field,
        string value
    )
    {
        var meta = Meta(
            $$"""{"id": "mal:91001", "type": "series", "name": "Unknown", "{{field}}": "{{value}}"}"""
        );

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Unknown", meta.GetName());
        Assert.False(meta.NoNameSearch);
        Assert.Empty(_kitsu.Requests);
    }

    [Fact]
    public async Task Kitsu_unreachable_keeps_the_catalogue_data_and_still_blocks_the_name_search()
    {
        var meta = UnknownShow();

        // Nothing listens on port 1.
        await NewTitles().NameAsync(meta, "http://127.0.0.1:1", CancellationToken.None);

        Assert.Equal("Unknown", meta.GetName());
        Assert.True(meta.NoNameSearch);
        Assert.Equal("https://example.invalid/p.jpg", meta.Poster);
        Assert.Equal(2, meta.Videos!.Count);
    }

    [Fact]
    public async Task Kitsu_without_the_id_keeps_the_catalogue_name()
    {
        var meta = UnknownShow(kitsuId: "91099");

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Unknown", meta.GetName());
        Assert.True(meta.NoNameSearch);
    }

    [Fact]
    public async Task A_placeholder_kitsu_title_is_not_taken()
    {
        var meta = UnknownShow(kitsuId: "91015");
        meta.Name = "Untitled";

        await NewTitles().NameAsync(meta, _kitsu.BaseUrl, CancellationToken.None);

        Assert.Equal("Untitled", meta.GetName());
        Assert.True(meta.NoNameSearch);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("Unknown", true)]
    [InlineData(" unknown ", true)]
    [InlineData("Untitled", true)]
    [InlineData("TBA", true)]
    [InlineData("N/A", true)]
    [InlineData("The Unknown Story", false)]
    [InlineData("Unknown Number", false)]
    [InlineData("Yao Shen Ji 7", false)]
    public void Placeholder_names(string? name, bool placeholder) =>
        Assert.Equal(placeholder, KitsuTitles.IsPlaceholder(name));
}
