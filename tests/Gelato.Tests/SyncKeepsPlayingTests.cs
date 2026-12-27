using System.Security.Claims;
using System.Text.Json;
using Gelato.Decorators;
using Gelato.Services;
using Gelato.Tests.Fakes;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Gelato.Tests.Fakes.TestManager;

namespace Gelato.Tests;

/// <summary>
/// A stream lookup and the series tree sync delete nothing that is being played, or that was just
/// offered to someone who may press Play.
/// </summary>
[Collection(PluginTests.Name)]
public sealed class SyncKeepsPlayingTests : IDisposable
{
    private static readonly Guid Player = Guid.NewGuid();
    private static readonly Guid Viewer = Guid.NewGuid();

    private readonly DirectoryInfo _addonFolder = Directory.CreateTempSubdirectory("gelato-test-");
    private readonly FakeAddon _addon;
    private readonly Movie _film = new()
    {
        Id = Guid.NewGuid(),
        Path = "gelato://stub/tt1",
        ProviderIds = new Dictionary<string, string> { ["Stremio"] = "tt1" },
    };
    private readonly Dictionary<Guid, BaseItem> _library = [];
    private readonly ILibraryManager _libraryManager;
    private readonly LogList _logs = new();
    private Func<IEnumerable<SessionInfo>> _sessions = () => [];
    private readonly TestClock _clock = new();
    private readonly OfferedVersions _offered;

    public SyncKeepsPlayingTests()
    {
        _addon = new FakeAddon(_addonFolder.FullName);
        _offered = new OfferedVersions(_clock);
        _library[_film.Id] = _film;
        _libraryManager = Fake.Of<ILibraryManager>(
            (method, args) =>
            {
                switch (method)
                {
                    case nameof(ILibraryManager.GetItemById):
                        return _library.GetValueOrDefault((Guid)args[0]!);
                    case nameof(ILibraryManager.GetItemList):
                        var types = ((InternalItemsQuery)args[0]!).IncludeItemTypes;
                        // As Jellyfin does by default, without the versions of another item.
                        return _library
                            .Values.Where(i =>
                                types.Contains(i.GetBaseItemKind())
                                && i is not Video { PrimaryVersionId: not null }
                            )
                            .ToList();
                    case nameof(ILibraryManager.GetLinkedAlternateVersions):
                        return ((Video)args[0]!)
                            .LinkedAlternateVersions.Select(l => _library[l.ItemId!.Value])
                            .OfType<Video>()
                            .ToList();
                    case nameof(ILibraryManager.GetNewItemId):
                        return Guid.NewGuid();
                    case nameof(ILibraryManager.GetLibraryOptions):
                        return new LibraryOptions();
                    case nameof(ILibraryManager.RegisterItem):
                        var item = (BaseItem)args[0]!;
                        _library[item.Id] = item;
                        return null;
                    case nameof(ILibraryManager.RerouteLinkedChildReferencesAsync):
                        return Task.FromResult(0);
                    case nameof(ILibraryManager.DeleteItem):
                        _library.Remove(((BaseItem)args[0]!).Id);
                        return null;
                    default:
                        throw new NotSupportedException(method);
                }
            }
        );
    }

    public void Dispose()
    {
        _addon.Dispose();
        _addonFolder.Delete(true);
    }

    private GelatoManager Manager() =>
        Create(
            _libraryManager,
            () => _sessions(),
            Fake.Of<IItemRepository>(
                // Not in the order they were added: the database doesn't promise one.
                (_, _) =>
                    _library.Values.OfType<Movie>().Where(m => m.IsStream()).Reverse().ToList()
            ),
            _addon.BaseUrl,
            _logs,
            _offered
        );

    /// <summary>A lookup by the user, for which the add-on lists these streams.</summary>
    private async Task Lookup(Guid user, params string[] streams)
    {
        await AddonLists(streams);
        await Manager().SyncStreams(_film, user, CancellationToken.None);
    }

    private async Task AddonLists(params string[] streams)
    {
        var folder = _addonFolder.CreateSubdirectory("stream/movie");
        await File.WriteAllTextAsync(
            Path.Combine(folder.FullName, "tt1.json"),
            JsonSerializer.Serialize(
                new
                {
                    streams = streams.Select(s => new
                    {
                        name = s,
                        url = $"http://example.invalid/{s}.mkv",
                    }),
                }
            )
        );
    }

    /// <summary>The versions the user is offered, in order.</summary>
    private string[] Versions(Guid user) =>
        [
            .. _libraryManager
                .GetLinkedAlternateVersions(_film)
                .Where(r => r.GelatoData<List<Guid>>("userIds")!.Contains(user))
                .Select(r => r.GelatoData<string>("name")!),
        ];

    /// <summary>The versions a page (or, not offering, a player's request) lists, in order.</summary>
    private string[] Page(Guid user, bool offer = true) =>
        [
            .. Manager()
                .ArrangeVersions(
                    _film.Id,
                    user,
                    [
                        .. _libraryManager
                            .GetLinkedAlternateVersions(_film)
                            .Where(r => r.GelatoData<List<Guid>>("userIds")!.Contains(user)),
                    ],
                    offer
                )
                .Select(r => r.GelatoData<string>("name")!),
        ];

    /// <summary>
    /// The versions this Jellyfin action gets for the film, in order. Without a user: a stream
    /// request without a token.
    /// </summary>
    private string[] Sources(string action, Guid user = default, string? playSession = null)
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(
            new Endpoint(
                null,
                new EndpointMetadataCollection(
                    new ControllerActionDescriptor { ActionName = action }
                ),
                action
            )
        );
        if (user != Guid.Empty)
            context.User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", $"{user:N}")]));
        if (playSession is not null)
            context.Request.QueryString = QueryString.Create("playSessionId", playSession);

        // Where Jellyfin would keep subtitle files: there are none.
        BaseItem.ConfigurationManager = Fake.Of<IServerConfigurationManager>(
            (_, _) => Fake.Of<IServerApplicationPaths>((_, _) => _addonFolder.FullName)
        );
        Video.RecordingsManager = Fake.Of<IRecordingsManager>((_, _) => null);
        var manager = Manager();
        var decorator = new MediaSourceManagerDecorator(
            Fake.Of<IMediaSourceManager>(
                (method, _) =>
                    method == nameof(IMediaSourceManager.GetMediaStreams)
                        ? Array.Empty<MediaStream>()
                        : Array.Empty<MediaAttachment>()
            ),
            _libraryManager,
            NullLogger<MediaSourceManagerDecorator>.Instance,
            new HttpContextAccessor { HttpContext = context },
            null!,
            null!,
            BaseItem.ConfigurationManager,
            new Lazy<GelatoManager>(manager),
            null!,
            Fake.Of<IMediaSegmentManager>((_, _) => null),
            null!,
            null!
        );
        return [.. decorator.GetStaticMediaSources(_film, false).Select(s => s.Name ?? "")];
    }

    private void Wait(double minutes) => _clock.Now += TimeSpan.FromMinutes(minutes);

    private Video Row(string name) =>
        _library.Values.OfType<Video>().Single(r => r.GelatoData<string>("name") == name);

    private string[] Rows() =>
        [.. _library.Values.Select(r => r.GelatoData<string>("name")).OfType<string>().Order()];

    [Fact]
    public async Task Without_a_player_a_lookup_removes_the_versions_no_longer_listed()
    {
        await Lookup(Player, "A", "B", "C");
        _sessions = () => [Session(null, userId: Player)];
        await Lookup(Player, "B", "D");
        Assert.Equal(["B", "D"], Versions(Player));
        Assert.Equal(["B", "D"], Rows());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lookup_keeps_every_version_while_the_user_plays_the_first(bool paused)
    {
        // The first version is listed with the movie's id, so the session doesn't name the row.
        await Lookup(Player, "A", "B", "C");
        _sessions = () =>
            [Session(_film.Id, _film.Id.ToString("N"), paused: paused, userId: Player)];
        await Lookup(Player, "B", "D");

        // The one played stays the first: the player's next request by the movie's id gets it.
        // The new one goes last.
        Assert.Equal(["A", "B", "C", "D"], Versions(Player));
        Assert.All(["A", "C"], name => Assert.Equal(_film.Id, Row(name).PrimaryVersionId));

        _sessions = () => [];
        await Lookup(Player, "B", "D");
        Assert.Equal(["B", "D"], Versions(Player));
        Assert.Equal(["B", "D"], Rows());
    }

    [Fact]
    public async Task A_lookup_keeps_the_versions_of_a_title_played_by_its_media_source()
    {
        await Lookup(Player, "A", "B");
        _sessions = () => [Session(Guid.NewGuid(), Row("B").Id.ToString("N"), userId: Player)];
        await Lookup(Player, "A");
        Assert.Equal(["A", "B"], Versions(Player));
    }

    [Fact]
    public async Task A_version_listed_again_with_another_address_is_updated_while_it_plays()
    {
        await Lookup(Player, "A", "B");
        _sessions = () => [Session(Row("B").Id, userId: Player)];
        Row("B").Path = "http://example.invalid/old.mkv";
        await Lookup(Player, "B");
        Assert.Equal("http://example.invalid/B.mkv", Row("B").Path);
        Assert.Equal(["A", "B"], Rows());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("B")]
    public async Task A_new_order_waits_until_the_title_no_longer_plays(string? picked)
    {
        // By the movie's id, which is the first version, or by the id of a version picked by hand.
        await Lookup(Player, "A", "B", "C");
        var id = picked is null ? _film.Id : Row(picked).Id;
        _sessions = () => [Session(id, id.ToString("N"), userId: Player)];
        await Lookup(Player, "D", "C", "B", "A");
        Assert.Equal(["A", "B", "C", "D"], Versions(Player));
        await Lookup(Player, "E", "D", "C", "B", "A");
        Assert.Equal(["A", "B", "C", "D", "E"], Versions(Player));

        _sessions = () => [];
        await Lookup(Player, "E", "D", "C", "B", "A");
        Assert.Equal(["E", "D", "C", "B", "A"], Versions(Player));
    }

    [Fact]
    public async Task A_title_that_starts_playing_during_the_lookup_keeps_its_versions_in_place()
    {
        await Lookup(Player, "A", "B", "C");
        var asked = _addon.Requests.Count;
        _sessions = () => _addon.Requests.Count > asked ? [Session(_film.Id, userId: Player)] : [];
        await Lookup(Player, "B", "A");
        Assert.Equal(["A", "B", "C"], Versions(Player));
    }

    [Fact]
    public async Task Another_viewers_lookup_does_not_reorder_the_versions_of_the_player()
    {
        await Lookup(Player, "A", "B");
        _sessions = () => [Session(_film.Id, userId: Player)];
        await Lookup(Viewer, "D", "B", "A");
        Assert.Equal(["A", "B"], Versions(Player));
        Assert.Equal(["A", "B", "D"], Versions(Viewer));
    }

    [Fact]
    public async Task A_version_only_another_viewer_had_comes_after_the_players_own()
    {
        await Lookup(Viewer, "X", "A");
        await Lookup(Player, "A", "B");
        _sessions = () => [Session(_film.Id, userId: Player)];
        await Lookup(Player, "X", "A", "B");
        Assert.Equal(["A", "B", "X"], Versions(Player));
    }

    [Fact]
    public async Task Versions_that_share_a_place_stay_in_order_while_the_title_plays()
    {
        // The other viewer's answer gives B the place A still has.
        await Lookup(Player, "A", "B");
        await Lookup(Viewer, "B");
        var before = Versions(Player);
        _sessions = () => [Session(_film.Id, userId: Player)];
        await Lookup(Player, "A", "B");
        Assert.Equal(before, Versions(Player));
        await Lookup(Player, "B", "A");
        Assert.Equal(before, Versions(Player));
    }

    [Fact]
    public async Task Another_viewer_is_not_offered_the_versions_kept_for_the_player()
    {
        await Lookup(Player, "A", "B", "C");
        await Lookup(Viewer, "A", "B", "C");
        _sessions = () => [Session(_film.Id, userId: Player)];
        await Lookup(Viewer, "B", "D");
        Assert.Equal(["B", "D"], Versions(Viewer));
        Assert.Equal(["A", "B", "C"], Versions(Player));
    }

    [Fact]
    public async Task Another_viewers_lookup_deletes_no_version_while_the_title_plays()
    {
        // Rows only the viewer has, and a session that doesn't say whose it is.
        await Lookup(Viewer, "A", "B");
        _sessions = () => [Session(Row("A").Id)];
        await Lookup(Viewer, "B");
        Assert.Equal(["A", "B"], Rows());

        _sessions = () => [];
        await Lookup(Viewer, "B");
        Assert.Equal(["B"], Rows());
    }

    [Fact]
    public async Task A_double_of_a_version_stays_while_the_title_plays()
    {
        await Lookup(Player, "A");
        var copy = new Movie
        {
            Id = Guid.NewGuid(),
            Path = "http://example.invalid/A.mkv",
            ProviderIds = _film.ProviderIds,
            Tags = [GelatoManager.StreamTag],
            ExternalId = Row("A").ExternalId,
        };
        copy.SetPrimaryVersionId(_film.Id);
        _library[copy.Id] = copy;
        _sessions = () => [Session(copy.Id, userId: Player)];
        await Lookup(Player, "A");
        // Both rows: which of the two is the double depends on the order the database gives.
        Assert.Equal(["A", "A"], Rows());
        Assert.Contains(copy.Id, _library.Keys);
        Assert.Contains(_film.LinkedAlternateVersions, l => l.ItemId == copy.Id);
        Assert.DoesNotContain(_logs.From(LogLevel.Information), l => l.Contains("eleting"));

        _sessions = () => [];
        await Lookup(Player, "A");
        Assert.Equal(["A"], Rows());
        Assert.Single(_logs.From(LogLevel.Information), l => l.Contains("eleting"));
    }

    [Fact]
    public async Task A_lookup_that_cannot_read_the_sessions_works_and_keeps_every_version()
    {
        await Lookup(Player, "A", "B");
        _sessions = () => throw new InvalidOperationException("no sessions");
        await Lookup(Player, "B", "C");
        Assert.Equal(["A", "B", "C"], Rows());
        Assert.Equal(["A", "B", "C"], Versions(Player));
    }

    [Fact]
    public async Task A_version_just_offered_stays_when_the_next_lookup_no_longer_lists_it()
    {
        await Lookup(Player, "B", "A", "C");
        Assert.Equal(["B", "A", "C"], Page(Player));
        await Lookup(Player, "D", "B");

        // The first version is played by the movie's id: it stays the one that was offered so.
        // Then the listed ones, the kept ones last.
        Assert.Equal(["B", "D", "A", "C"], Page(Player, offer: false));
        Assert.Contains(
            _logs.From(LogLevel.Information),
            l => l.Contains("unlistedKept=2") && l.Contains("playing=False")
        );
    }

    [Fact]
    public async Task The_first_version_offered_stays_first_when_it_is_no_longer_listed()
    {
        await Lookup(Player, "A", "B", "C");
        Page(Player);
        await Lookup(Player, "D", "B");
        Assert.Equal(["A", "D", "B", "C"], Page(Player, offer: false));
        Assert.Equal(["A", "D", "B", "C"], Page(Player));

        // Nobody pressed Play: the order the add-on lists, and not the kept ones.
        Wait(31);
        Assert.Equal(["D", "B"], Page(Player));
    }

    [Fact]
    public async Task A_version_offered_long_ago_goes_at_the_next_lookup()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        Wait(31);
        await Lookup(Player, "B");
        Assert.Equal(["B"], Rows());
    }

    [Fact]
    public async Task A_kept_version_goes_although_the_page_is_opened_before_every_lookup()
    {
        // As with a refresh in the background: the page is answered first, then the lookup runs.
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player, "B");
        Wait(20);
        Assert.Equal(["A", "B"], Page(Player));
        await Lookup(Player, "B");
        Assert.Equal(["A", "B"], Rows());
        Wait(20);
        Assert.Equal(["B"], Page(Player));
        await Lookup(Player, "B");
        Assert.Equal(["B"], Rows());
    }

    [Fact]
    public async Task A_version_listed_again_is_a_normal_one_again()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player, "B");
        await Lookup(Player, "A", "B");
        Wait(31);
        Assert.Equal(["A", "B"], Page(Player));
        await Lookup(Player, "B");
        Assert.Equal(["A", "B"], Rows());
    }

    [Fact]
    public async Task Another_viewers_lookup_leaves_the_versions_offered_to_someone()
    {
        await Lookup(Player, "A", "B", "C");
        await Lookup(Viewer, "A", "B", "C");
        Page(Player);
        await Lookup(Viewer, "D", "B");
        Assert.Equal(["D", "B"], Page(Viewer));
        // The rows are shared, and so is their order: A is still first for whom it was offered to.
        Assert.Equal("A", Page(Player, offer: false)[0]);
        Assert.Equal(["A", "B", "C"], Page(Player, offer: false).Order());
    }

    [Fact]
    public async Task What_was_offered_to_one_viewer_is_not_kept_for_another()
    {
        await Lookup(Viewer, "A", "B");
        await Lookup(Player, "B");
        Page(Player);
        await Lookup(Viewer, "B");
        Assert.Equal(["B"], Rows());
    }

    [Fact]
    public async Task Playback_info_keeps_the_version_it_hands_out_only()
    {
        await Lookup(Player, "A", "B", "C");
        Manager().OfferToPlay(_film.Id, Player, Row("C").Id, asFirst: false);
        await Lookup(Player, "B");
        Assert.Equal(["B", "C"], Page(Player, offer: false));
        Assert.Equal(["B", "C"], Rows());
    }

    [Fact]
    public async Task Playback_info_of_a_kept_version_keeps_it_longer()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player, "B");
        Wait(29);
        Manager().OfferToPlay(_film.Id, Player, Row("A").Id, asFirst: true);
        Wait(29);
        await Lookup(Player, "B");
        Assert.Equal(["A", "B"], Page(Player, offer: false));
    }

    [Fact]
    public async Task The_first_version_offered_stays_first_while_it_plays()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player, "D", "B");
        _sessions = () => [Session(_film.Id, _film.Id.ToString("N"), userId: Player)];
        Wait(90);
        await Lookup(Player, "D", "B");
        Assert.Equal("A", Page(Player, offer: false)[0]);
        Assert.Equal("A", Page(Player)[0]);

        _sessions = () => [];
        Assert.Equal(["D", "B"], Page(Player));
        await Lookup(Player, "D", "B");
        Assert.Equal(["B", "D"], Rows());
    }

    [Fact]
    public async Task A_stream_request_without_a_user_gets_the_first_version_offered()
    {
        // The film's id plays the first version: playback info described A.
        await Lookup(Player, "A", "B", "C");
        Page(Player);
        await Lookup(Player, "B", "A", "C");
        Assert.Equal(["A", "B", "C"], Sources("GetVideoStream", Player));
        Assert.Equal(["A", "B", "C"], Sources("GetVideoStream"));
    }

    [Fact]
    public async Task A_stream_request_without_a_user_gets_what_the_play_session_was_offered()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Viewer, "B", "A");
        Page(Viewer);
        _offered.SetPlaySession(_film.Id, Player, "player");
        _offered.SetPlaySession(_film.Id, Viewer, "viewer");
        Assert.Equal(["A", "B"], Sources("GetVideoStream", playSession: "player"));
        Assert.Equal(["B", "A"], Sources("GetVideoStream", playSession: "viewer"));

        // Nothing says whose it is, and theirs differ: the order the add-on lists.
        Assert.Equal(["B", "A"], Sources("GetVideoStream", playSession: "unknown"));
        Assert.Equal(["B", "A"], Sources("GetVideoStream"));
        await Lookup(Viewer, "C", "B", "A");
        Assert.Equal("C", Sources("GetVideoStream")[0]);

        // A file that is still being read keeps its version, also when no session shows it.
        Wait(90);
        Assert.Equal("A", Sources("GetVideoStream", playSession: "player")[0]);
        Assert.Equal("C", Sources("GetVideoStream")[0]);
    }

    [Fact]
    public async Task Without_a_user_only_what_was_offered_lately_or_plays_counts()
    {
        await Lookup(Viewer, "B", "A");
        Page(Viewer);
        Wait(31);
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player, "B", "A");
        Assert.Equal("A", Sources("GetVideoStream")[0]);

        _sessions = () => [Session(_film.Id, _film.Id.ToString("N"), userId: Player)];
        Wait(90);
        Assert.Equal("A", Sources("GetVideoStream")[0]);

        _sessions = () => throw new InvalidOperationException("no sessions");
        Assert.Equal("B", Sources("GetVideoStream")[0]);
    }

    [Fact]
    public async Task A_page_waits_for_the_lookup_when_every_version_is_only_kept_and_over()
    {
        await Lookup(Player, "A", "B");
        Page(Player);
        await Lookup(Player);
        Assert.Equal(["A", "B"], Page(Player, offer: false));

        Wait(31);
        await AddonLists("D");
        Assert.Equal(["D"], Sources("GetItem", Player));
        Assert.Equal(["D"], Rows());
    }

    [Fact]
    public async Task A_double_that_was_offered_stays()
    {
        await Lookup(Player, "A");
        var copy = new Movie
        {
            Id = Guid.NewGuid(),
            Path = "http://example.invalid/A.mkv",
            ProviderIds = _film.ProviderIds,
            Tags = [GelatoManager.StreamTag],
            ExternalId = Row("A").ExternalId,
        };
        copy.SetPrimaryVersionId(_film.Id);
        _library[copy.Id] = copy;
        foreach (var row in _library.Values.OfType<Movie>().Where(m => m.IsStream()))
            Manager().OfferToPlay(_film.Id, Player, row.Id, asFirst: false);
        await Lookup(Player, "A");
        Assert.Equal(["A", "A"], Rows());

        Wait(31);
        await Lookup(Player, "A");
        Assert.Equal(["A"], Rows());
    }

    [Fact]
    public void Only_the_titles_offered_last_are_remembered()
    {
        var titles = Enumerable
            .Range(0, OfferedVersions.MaxTitles + 1)
            .Select(_ => Guid.NewGuid())
            .ToList();
        foreach (var title in titles)
        {
            Wait(0.001);
            _offered.OfferToPlay(title, Player, Row1, asFirst: true);
        }
        Assert.False(_offered.IsOffered(titles[0]));
        Assert.All(titles[1..], t => Assert.True(_offered.IsOffered(t)));
    }

    private static readonly Guid Row1 = Guid.NewGuid();

    private readonly Series _series = new() { Id = Guid.NewGuid(), Name = "Local Show" };
    private Season[] _seasons = [];
    private Episode[] _episodes = [];

    /// <summary>Two seasons of two episodes each, all added by Gelato to a local series.</summary>
    private void AddTree()
    {
        BaseItem.MediaSourceManager = Fake.Of<IMediaSourceManager>((_, _) => MediaProtocol.Http);
        var ids = new Dictionary<string, string> { ["Stremio"] = "tt2" };
        _seasons = [NewSeason(), NewSeason()];
        _episodes =
        [
            NewEpisode(_seasons[0]),
            NewEpisode(_seasons[0]),
            NewEpisode(_seasons[1]),
            NewEpisode(_seasons[1]),
        ];
        foreach (var item in _seasons.Concat<BaseItem>(_episodes))
            _library[item.Id] = item;

        Season NewSeason() => new() { Id = Guid.NewGuid(), ProviderIds = ids };
        Episode NewEpisode(Season season) =>
            new()
            {
                Id = Guid.NewGuid(),
                SeasonId = season.Id,
                Path = "gelato://stub/tt2",
                ProviderIds = ids,
            };
    }

    private void CleanTree() => Manager().CleanVirtualTreeItem(_series, CancellationToken.None);

    private IEnumerable<BaseItem> Left(IEnumerable<BaseItem> items) =>
        items.Where(i => _library.ContainsKey(i.Id));

    [Fact]
    public void Without_a_player_the_tree_clean_up_removes_the_added_episodes_and_seasons()
    {
        AddTree();
        CleanTree();
        Assert.Empty(Left(_episodes));
        Assert.Empty(Left(_seasons));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_tree_clean_up_keeps_the_episode_played_and_its_season(bool playsARow)
    {
        AddTree();
        var row = new Episode { Id = Guid.NewGuid() };
        row.SetPrimaryVersionId(_episodes[1].Id);
        _library[row.Id] = row;
        _sessions = () => [Session(playsARow ? row.Id : _episodes[1].Id, paused: true)];
        CleanTree();
        Assert.Equal([_episodes[1]], Left(_episodes));
        Assert.Equal([_seasons[0]], Left(_seasons));

        _sessions = () => [];
        CleanTree();
        Assert.Empty(Left(_episodes));
        Assert.Empty(Left(_seasons));
    }

    [Fact]
    public void The_tree_clean_up_keeps_an_episode_whose_versions_were_just_offered()
    {
        AddTree();
        Manager().OfferToPlay(_episodes[1].Id, Player, Guid.NewGuid(), asFirst: true);
        CleanTree();
        Assert.Equal([_episodes[1]], Left(_episodes));
        Assert.Equal([_seasons[0]], Left(_seasons));

        Wait(31);
        CleanTree();
        Assert.Empty(Left(_episodes));
    }

    [Fact]
    public void The_tree_clean_up_removes_nothing_when_the_sessions_cannot_be_read()
    {
        AddTree();
        _sessions = () => throw new InvalidOperationException("no sessions");
        CleanTree();
        Assert.Equal(_episodes, Left(_episodes));
        Assert.Equal(_seasons, Left(_seasons));
        Assert.Single(_logs.From(LogLevel.Warning));
    }

    [Fact]
    public async Task A_tree_sync_that_cannot_read_the_sessions_warns_once_for_all_series()
    {
        AddTree();
        foreach (var name in new[] { "Local Show", "Other Show" })
        {
            var series = new Series { Id = Guid.NewGuid(), Name = name };
            _library[series.Id] = series;
        }
        _sessions = () => throw new InvalidOperationException("no sessions");
        await Manager().SyncSeriesTrees(Guid.Empty, CancellationToken.None);
        Assert.Equal(_episodes, Left(_episodes));
        Assert.Single(_logs.From(LogLevel.Warning), l => l.Contains("CleanVirtualTreeItem"));
    }

    [Fact]
    public void Sessions_that_fail_halfway_the_tree_clean_up_keep_only_the_episodes_not_asked_yet()
    {
        AddTree();
        var reads = 0;
        _sessions = () => ++reads <= 2 ? [] : throw new InvalidOperationException("no sessions");
        CleanTree();
        Assert.Equal(_episodes[2..], Left(_episodes));
        Assert.Equal([_seasons[1]], Left(_seasons));
        Assert.Single(_logs.From(LogLevel.Warning));
    }
}
