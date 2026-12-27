using System.Reflection;
using Gelato.ScheduledTasks;
using Gelato.Services;
using Gelato.Tests.Fakes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Gelato.Tests.Fakes.TestManager;

namespace Gelato.Tests;

/// <summary>
/// The stream purge keeps every version of a title that is being played: the one played, and the
/// others the viewer can switch to.
/// </summary>
[Collection(PluginTests.Name)]
public class PurgeStreamsTests
{
    private readonly Movie _played = Film("tt1");
    private readonly Movie _other = Film("tt2");
    private readonly Movie[] _playedRows;
    private readonly Movie[] _otherRows;
    private readonly List<Guid> _deleted = [];
    private readonly CancellationTokenSource _cancel = new();
    private Action _onDelete = () => { };
    private GelatoManager _manager = null!;
    private readonly TestClock _clock = new();
    private readonly OfferedVersions _offered;

    public PurgeStreamsTests()
    {
        _offered = new OfferedVersions(_clock);
        _playedRows = [Row(_played), Row(_played)];
        _otherRows = [Row(_other), Row(_other)];
    }

    private static Movie Film(string stremioId) =>
        new()
        {
            Id = Guid.NewGuid(),
            Path = $"gelato://stub/{stremioId}",
            ProviderIds = new Dictionary<string, string> { ["Stremio"] = stremioId },
        };

    private static Movie Row(Movie? film)
    {
        var row = new Movie
        {
            Id = Guid.NewGuid(),
            Path = "http://example.invalid/a.mkv",
            ProviderIds =
                film?.ProviderIds ?? new Dictionary<string, string> { ["Stremio"] = "tt3" },
            Tags = [GelatoManager.StreamTag],
        };
        row.SetPrimaryVersionId(film?.Id);
        return row;
    }

    private Task Purge(params SessionInfo[] sessions) => Purge(() => sessions);

    private Task Purge(Func<IEnumerable<SessionInfo>> sessions, params Video[] more)
    {
        BaseItem[] items = [.. _playedRows, .. _otherRows, .. more];
        var library = Fake.Of<ILibraryManager>(
            (method, args) =>
            {
                switch (method)
                {
                    case nameof(ILibraryManager.GetItemList):
                        return items;
                    case nameof(ILibraryManager.GetItemById):
                        return items
                            .Concat([_played, _other])
                            .FirstOrDefault(f => f.Id.Equals(args[0]));
                    case nameof(ILibraryManager.RerouteLinkedChildReferencesAsync):
                        return Task.FromResult(0);
                    case nameof(ILibraryManager.DeleteItem):
                        _deleted.Add(((BaseItem)args[0]!).Id);
                        _onDelete();
                        return null;
                    default:
                        throw new NotSupportedException(method);
                }
            }
        );
        _manager = TestManager.Create(library, sessions, offered: _offered);
        // Both films were synced just now.
        foreach (var film in new[] { _played, _other })
            _manager.SetStreamSync(film.Id.ToString(), new StreamSyncResult(2));
        return new PurgeGelatoStreamsTask(
            library,
            Fake.Of<IItemPersistenceService>((_, _) => null),
            NullLogger<PurgeGelatoStreamsTask>.Instance,
            _manager
        ).ExecuteAsync(new Progress<double>(), _cancel.Token);
    }

    private StreamSyncState Mark(Movie film) => _manager.GetStreamSync(film.Id.ToString(), film.Id);

    private static IEnumerable<Guid> Ids(params IEnumerable<Movie>[] rows) =>
        rows.SelectMany(r => r).Select(r => r.Id).Order();

    [Fact]
    public async Task Without_a_player_every_version_goes()
    {
        await Purge(Session(null));
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_playing_or_paused_keeps_all_versions_of_its_title(bool paused)
    {
        await Purge(Session(_playedRows[0].Id, paused: paused));
        Assert.Equal(Ids(_otherRows), _deleted.Order());
        Assert.All(_playedRows, r => Assert.Equal(_played.Id, r.PrimaryVersionId));
    }

    [Fact]
    public async Task A_player_that_reports_the_movie_keeps_its_versions()
    {
        await Purge(Session(null), Session(_played.Id, _playedRows[1].Id.ToString("N")));
        Assert.Equal(Ids(_otherRows), _deleted.Order());
    }

    [Fact]
    public async Task A_version_known_only_by_its_media_source_is_kept()
    {
        // Not linked to a movie yet, so only the media source names it.
        var unlinked = Row(null);
        await Purge(() => [Session(Guid.NewGuid(), unlinked.Id.ToString("N"))], unlinked);
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());
    }

    [Fact]
    public async Task A_title_that_starts_playing_during_the_purge_is_kept()
    {
        await Purge(() => _deleted.Count == 0 ? [] : [Session(_other.Id)]);
        Assert.Equal(Ids(_playedRows), _deleted.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_episode_being_played_keeps_its_versions(bool reportsTheEpisode)
    {
        var episode = new Episode { Id = Guid.NewGuid() };
        Episode[] rows = [EpisodeRow(episode), EpisodeRow(episode)];
        await Purge(() => [Session(reportsTheEpisode ? episode.Id : rows[1].Id)], rows);
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());

        static Episode EpisodeRow(Episode of)
        {
            var row = new Episode
            {
                Id = Guid.NewGuid(),
                Path = "http://example.invalid/e.mkv",
                ProviderIds = new Dictionary<string, string> { ["Stremio"] = "tt4:1:1" },
                Tags = [GelatoManager.StreamTag],
            };
            row.SetPrimaryVersionId(of.Id);
            return row;
        }
    }

    [Fact]
    public async Task A_title_whose_versions_were_just_offered_is_kept_until_the_next_purge()
    {
        _offered.OfferToPlay(_played.Id, Guid.NewGuid(), _playedRows[0].Id, asFirst: true);
        await Purge();
        Assert.Equal(Ids(_otherRows), _deleted.Order());
        Assert.Equal(StreamSyncState.Synced, Mark(_played));

        // Nobody opened it again: no lookup removes the versions, the purge does.
        _deleted.Clear();
        _clock.Now += TimeSpan.FromMinutes(31);
        await Purge();
        Assert.Equal(Ids(_playedRows, _otherRows), _deleted.Order());
    }

    [Fact]
    public async Task Only_a_purged_title_is_looked_up_again_on_its_next_visit()
    {
        await Purge(Session(_played.Id));
        Assert.Equal(StreamSyncState.Synced, Mark(_played));
        Assert.Equal(StreamSyncState.Due, Mark(_other));
    }

    [Fact]
    public async Task A_cancelled_purge_still_forgets_the_lookup_of_what_it_purged()
    {
        _onDelete = _cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Purge(Session(_played.Id)));
        Assert.Single(_deleted);
        Assert.Equal(StreamSyncState.Due, Mark(_other));
        Assert.Equal(StreamSyncState.Synced, Mark(_played));
    }

    [Fact]
    public async Task A_purge_that_ends_with_an_error_still_forgets_the_lookup_of_what_it_purged()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Purge(() =>
                _deleted.Count == 0 ? [] : throw new InvalidOperationException("no sessions")
            )
        );
        Assert.Equal(Ids(_playedRows), _deleted.Order());
        Assert.Equal(StreamSyncState.Due, Mark(_played));
        Assert.Equal(StreamSyncState.Synced, Mark(_other));
    }

    [Fact]
    public async Task Sessions_that_cannot_be_read_stop_the_purge_before_it_deletes_anything()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Purge(() => throw new InvalidOperationException("no sessions"))
        );
        Assert.Empty(_deleted);
    }
}

/// <summary>A Jellyfin interface answered by one function: method name and arguments in.</summary>
public class Fake : DispatchProxy
{
    private Func<string, object?[], object?> _answer = null!;

    public static T Of<T>(Func<string, object?[], object?> answer)
        where T : class
    {
        var proxy = Create<T, Fake>();
        ((Fake)(object)proxy)._answer = answer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        _answer(method!.Name, args ?? []);
}
