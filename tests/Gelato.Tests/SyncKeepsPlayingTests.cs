using System.Text.Json;
using Gelato.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using Xunit;
using static Gelato.Tests.Fakes.TestManager;

namespace Gelato.Tests;

/// <summary>A stream lookup and the series tree sync delete nothing that is being played.</summary>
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

    public SyncKeepsPlayingTests()
    {
        _addon = new FakeAddon(_addonFolder.FullName);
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
            _logs
        );

    /// <summary>A lookup by the user, for which the add-on lists these streams.</summary>
    private async Task Lookup(Guid user, params string[] streams)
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
        await Manager().SyncStreams(_film, user, CancellationToken.None);
    }

    /// <summary>The versions the user is offered, in order.</summary>
    private string[] Versions(Guid user) =>
        [
            .. _libraryManager
                .GetLinkedAlternateVersions(_film)
                .Where(r => r.GelatoData<List<Guid>>("userIds")!.Contains(user))
                .Select(r => r.GelatoData<string>("name")!),
        ];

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
